using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Foundation;
using SkiaSharp;
using UIKit;
using UniformTypeIdentifiers;
using WogShim;

namespace WogiOS;

// 설정 > 화면 > 글꼴 의 iOS 판.
//
// PC 판의 글꼴 고르기 창(DuelDx.FontPickDialog)은 WinForms 라서 WogShim 에서 돌릴 수 없다.
// 그래서 패치된 WarOfGenesis.dll 의 FontPickDialog.Pick() 이 이 클래스의 Pick() 을 부르게 바꿔 둔다(FontPickHook).
//
// 동작
//   1) 안내 창: 「파일 앱에서 불러오기」 · 앞서 불러온 글꼴들 · 「기본 글꼴로 되돌리기」 · 「취소」
//   2) 파일 앱에서 고른 ttf / otf / ttc 는 앱 폴더(…/WogFonts)로 복사해 두고 CoreText 에 등록한다.
//   3) WogShim 은 글꼴 이름을 SKTypeface.FromFamilyName 으로 찾으므로, 등록만 되어 있으면
//      게임의 TextRaster 가 이름만으로 그 글꼴을 쓴다(게임 쪽 코드는 건드리지 않는다).
//   4) 등록은 프로세스 안에서만 유지되므로 앱을 켤 때마다 RegisterSaved() 가 다시 등록한다.
// 한글 · 영문 · 숫자 글자가 모두 없는 글꼴은 WogShim 이 조용히 나눔고딕으로 바꿔 버리므로, 고를 때 미리 걸러 안내한다.
//
// 게임 스레드에서 불리며, 창이 닫힐 때까지 기다렸다가 결과를 돌려준다.
//   돌려주는 값: 글꼴 이름 / "" (기본으로) / null (취소 · 실패)
public static class IosFontPicker
{
    const string CoreTextLib = "/System/Library/Frameworks/CoreText.framework/CoreText";
    const int ScopeProcess = 1;   // kCTFontManagerScopeProcess

    [DllImport(CoreTextLib)] static extern bool CTFontManagerRegisterFontsForURL(IntPtr url, int scope, out IntPtr error);
    [DllImport(CoreTextLib)] static extern bool CTFontManagerUnregisterFontsForURL(IntPtr url, int scope, out IntPtr error);

    static readonly string[] Exts = { ".ttf", ".otf", ".ttc" };
    static readonly HashSet<string> Registered = new();
    static PickerDelegate _delegate;   // UIKit 은 델리게이트를 약하게 잡으므로 붙들어 둔다

    static string FontDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WogFonts");

    static bool IsFontFile(string path) => Exts.Contains(Path.GetExtension(path).ToLowerInvariant());

    // ---- 앱을 켤 때: 앞서 불러온 글꼴을 다시 등록 ---------------------------------------------

    public static void RegisterSaved()
    {
        try
        {
            if (!Directory.Exists(FontDir)) return;
            foreach (string f in Directory.EnumerateFiles(FontDir).Where(IsFontFile))
                RegisterFile(f);
        }
        catch (Exception ex) { Host.Log("font: restore failed " + ex.Message); }
    }

    static void RegisterFile(string path)
    {
        if (Registered.Contains(path)) return;
        using NSUrl url = NSUrl.FromFilename(path);
        CTFontManagerRegisterFontsForURL(url.Handle, ScopeProcess, out _);
        Registered.Add(path);   // 이미 등록돼 있어 false 가 와도 상관없다 — 쓸 수 있는지는 Verify 가 직접 확인한다
        GC.KeepAlive(url);
    }

    static void Unregister(string path)
    {
        try
        {
            using NSUrl url = NSUrl.FromFilename(path);
            CTFontManagerUnregisterFontsForURL(url.Handle, ScopeProcess, out _);
            GC.KeepAlive(url);
        }
        catch (Exception) { }
        Registered.Remove(path);
    }

    // ---- 게임이 부르는 입구 -------------------------------------------------------------------

    public static string Pick(IntPtr hwnd, string current)
    {
        try
        {
            if (NSThread.IsMain) return null;   // 메인 스레드에서 기다리면 멈춘다
            string result = null;
            using var done = new ManualResetEventSlim(false);
            int finished = 0;
            void Finish(string r)
            {
                if (Interlocked.Exchange(ref finished, 1) != 0) return;   // 한 번만
                result = r;
                done.Set();
            }
            UIApplication.SharedApplication.InvokeOnMainThread(() =>
            {
                try { ShowMenu(current, Finish); }
                catch (Exception ex) { Host.Log("font: menu failed " + ex); Finish(null); }
            });
            done.Wait();
            return result;
        }
        catch (Exception ex)
        {
            Host.Log("font: pick failed " + ex);
            return null;
        }
    }

    // ---- 안내 창 ------------------------------------------------------------------------------

    static void ShowMenu(string current, Action<string> finish)
    {
        UIViewController top = BugReportBridge.TopController();
        if (top == null) { finish(null); return; }

        string now = string.IsNullOrEmpty(current) ? "지금: 기본 글꼴" : "지금: " + current;
        // 경고창 모양을 쓴다 — 바깥을 눌러 닫는 시트와 달리 반드시 단추로 끝나서, 기다리는 게임 스레드가 멈출 일이 없다
        var alert = UIAlertController.Create("글꼴", now + "\n한글 · 영문 · 숫자가 모두 들어 있는 글꼴 파일만 쓸 수 있습니다.", UIAlertControllerStyle.Alert);

        alert.AddAction(UIAlertAction.Create("파일 앱에서 불러오기 (ttf · otf)", UIAlertActionStyle.Default, _ => ImportFromFiles(finish)));
        var saved = SavedFonts();
        foreach (var (name, path) in saved)
        {
            string n = name, p = path;
            alert.AddAction(UIAlertAction.Create((n == current ? "✓ " : "") + n, UIAlertActionStyle.Default, _ => UseSaved(p, finish)));
        }
        if (saved.Count > 0)
            alert.AddAction(UIAlertAction.Create("저장한 글꼴 지우기…", UIAlertActionStyle.Default, _ => ShowDelete(current, finish)));
        alert.AddAction(UIAlertAction.Create("기본 글꼴로 되돌리기", UIAlertActionStyle.Default, _ => finish("")));
        alert.AddAction(UIAlertAction.Create("취소", UIAlertActionStyle.Cancel, _ => finish(null)));
        top.PresentViewController(alert, true, null);
    }

    // 불러와 둔 글꼴 파일을 앱에서 지운다 (앱 폴더는 파일 앱에 보이지 않으므로 여기서 지운다)
    static void ShowDelete(string current, Action<string> finish)
    {
        UIViewController top = BugReportBridge.TopController();
        if (top == null) { finish(null); return; }
        var alert = UIAlertController.Create("저장한 글꼴 지우기", "고른 글꼴 파일을 앱에서 지웁니다.", UIAlertControllerStyle.Alert);
        foreach (var (name, _) in SavedFonts())
        {
            string n = name;
            alert.AddAction(UIAlertAction.Create(n, UIAlertActionStyle.Destructive, _ => ConfirmDelete(n, current, finish)));
        }
        alert.AddAction(UIAlertAction.Create("뒤로", UIAlertActionStyle.Cancel, _ => ShowMenu(current, finish)));
        top.PresentViewController(alert, true, null);
    }

    // 지우기 전에 한 번 더 묻는다
    static void ConfirmDelete(string name, string current, Action<string> finish)
    {
        UIViewController top = BugReportBridge.TopController();
        if (top == null) { finish(null); return; }
        string msg = "「" + name + "」 글꼴 파일을 앱에서 지웁니다."
            + (name == current ? "\n지금 쓰는 글꼴이라 기본 글꼴로 돌아갑니다." : "");
        var alert = UIAlertController.Create("글꼴을 지울까요?", msg, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("지우기", UIAlertActionStyle.Destructive, _ =>
        {
            DeleteFamily(name);
            if (name == current) { finish(""); return; }   // 쓰던 글꼴을 지웠으면 기본 글꼴로
            ShowMenu(current, finish);
        }));
        alert.AddAction(UIAlertAction.Create("취소", UIAlertActionStyle.Cancel, _ => ShowDelete(current, finish)));
        top.PresentViewController(alert, true, null);
    }

    static void DeleteFamily(string name)
    {
        try
        {
            var hits = new List<string>();
            if (Directory.Exists(FontDir))
            {
                foreach (string f in Directory.EnumerateFiles(FontDir).Where(IsFontFile))
                {
                    using SKTypeface tf = SKTypeface.FromFile(f, 0);
                    if (tf != null && tf.FamilyName == name) hits.Add(f);
                }
            }
            foreach (string f in hits)
            {
                Unregister(f);
                try { File.Delete(f); } catch (Exception) { }
            }
            Host.Log("font: deleted '" + name + "' (" + hits.Count + " file)");
        }
        catch (Exception ex) { Host.Log("font: delete failed " + ex.Message); }
    }

    static List<(string Name, string Path)> SavedFonts()
    {
        var list = new List<(string, string)>();
        try
        {
            if (!Directory.Exists(FontDir)) return list;
            foreach (string f in Directory.EnumerateFiles(FontDir).Where(IsFontFile).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                using SKTypeface tf = SKTypeface.FromFile(f, 0);
                if (tf == null) continue;
                if (list.Any(x => x.Item1 == tf.FamilyName)) continue;
                list.Add((tf.FamilyName, f));
            }
        }
        catch (Exception ex) { Host.Log("font: list failed " + ex.Message); }
        return list;
    }

    static void UseSaved(string path, Action<string> finish)
    {
        string name = Verify(path, out string why);
        if (name != null) { finish(name); return; }
        Notice("글꼴을 쓸 수 없습니다", why, () => finish(null));
    }

    // ---- 파일 앱 ------------------------------------------------------------------------------

    static void ImportFromFiles(Action<string> finish)
    {
        UIViewController top = BugReportBridge.TopController();
        if (top == null) { finish(null); return; }

        var types = new List<UTType>();
        foreach (string e in new[] { "ttf", "otf", "ttc" })
        {
            UTType t = UTType.CreateFromExtension(e);
            if (t != null) types.Add(t);
        }
        UTType font = UTType.CreateFromIdentifier("public.font");
        if (font != null) types.Add(font);

        // asCopy: true → 파일을 앱 안으로 복사해서 건네 주므로 보안 범위 접근 처리가 필요 없다
        var picker = new UIDocumentPickerViewController(types.ToArray(), true)
        {
            AllowsMultipleSelection = false,
            ModalInPresentation = true,   // 밀어서 닫으면 기다리는 게임 스레드가 풀리지 않을 수 있어 막는다(「취소」 단추로 닫는다)
        };
        _delegate = new PickerDelegate(
            urls =>
            {
                string name = null, why = "글꼴 파일을 가져오지 못했습니다.";
                try
                {
                    if (urls != null && urls.Length > 0) name = ImportFile(urls[0].Path, out why);
                }
                catch (Exception ex) { Host.Log("font: import failed " + ex); }
                if (name != null) { finish(name); return; }
                // 파일 창이 닫히는 동안 바로 안내 창을 띄우면 무시되므로 잠깐 기다린다
                NSTimer.CreateScheduledTimer(0.5, _ => Notice("글꼴을 쓸 수 없습니다", why, () => finish(null)));
            },
            () => finish(null));
        picker.Delegate = _delegate;
        top.PresentViewController(picker, true, null);
    }

    sealed class PickerDelegate : UIDocumentPickerDelegate
    {
        readonly Action<NSUrl[]> _picked;
        readonly Action _cancelled;
        public PickerDelegate(Action<NSUrl[]> picked, Action cancelled) { _picked = picked; _cancelled = cancelled; }
        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls) => _picked(urls);
        public override void WasCancelled(UIDocumentPickerViewController controller) => _cancelled();
    }

    // ---- 복사 · 등록 · 확인 -------------------------------------------------------------------

    static string ImportFile(string src, out string why)
    {
        why = null;
        if (string.IsNullOrEmpty(src) || !IsFontFile(src)) { why = "ttf · otf · ttc 글꼴 파일만 쓸 수 있습니다."; return null; }

        Directory.CreateDirectory(FontDir);
        string dest = Path.Combine(FontDir, Path.GetFileName(src));
        // 이미 등록해 쓰는 파일과 이름이 같으면 덮어쓰지 말고 다른 이름으로 둔다
        if (File.Exists(dest) && Registered.Contains(dest))
            dest = Path.Combine(FontDir, Guid.NewGuid().ToString("N").Substring(0, 6) + "_" + Path.GetFileName(src));
        File.Copy(src, dest, true);

        string name = Verify(dest, out why);
        if (name == null)
        {
            Unregister(dest);
            try { File.Delete(dest); } catch (Exception) { }
        }
        return name;
    }

    // 등록하고, WogShim 이 하는 것과 똑같이 이름으로 찾아 본다 — 여기서 통과한 이름이면 게임이 그대로 받아 쓴다.
    static string Verify(string path, out string why)
    {
        why = null;
        try
        {
            using SKTypeface file = SKTypeface.FromFile(path, 0);
            if (file == null) { why = "글꼴 파일을 읽을 수 없습니다."; return null; }
            string name = file.FamilyName;

            RegisterFile(path);

            using SKTypeface found = SKTypeface.FromFamilyName(name);
            if (found == null || !found.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                Host.Log($"font: '{name}' not found by name after registering (got '{found?.FamilyName}')");
                why = "iOS 에 이 글꼴을 등록하지 못했습니다.";
                return null;
            }
            if (!(found.ContainsGlyph(44032) && found.ContainsGlyph(65) && found.ContainsGlyph(48)))
            {
                Host.Log($"font: '{name}' lacks Hangul/Latin/digit glyphs");
                why = "한글 · 영문 · 숫자가 모두 들어 있는 글꼴이 아닙니다.";
                return null;
            }
            Host.Log($"font: '{name}' ready ({Path.GetFileName(path)})");
            return name;
        }
        catch (Exception ex)
        {
            Host.Log("font: verify failed " + ex.Message);
            why = "글꼴 파일을 읽을 수 없습니다.";
            return null;
        }
    }

    static void Notice(string title, string message, Action done)
    {
        UIViewController top = BugReportBridge.TopController();
        if (top == null) { done(); return; }
        var a = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
        a.AddAction(UIAlertAction.Create("확인", UIAlertActionStyle.Default, _ => done()));
        top.PresentViewController(a, true, null);
    }
}
