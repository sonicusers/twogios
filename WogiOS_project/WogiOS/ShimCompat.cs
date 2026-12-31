using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WogiOS;

// WogShim 에는 있는 형식이지만 「그 생성자 · 메서드」 하나가 빠져 있어서,
// 게임이 시작하자마자 MissingMethodException 으로 죽는 경우를 메우는 곳.
//
// (UnsupportedFeatureHook 은 「형식 자체」 가 없는 Windows 전용 창을 안내 창으로 바꾸고,
//  이쪽은 「형식은 있는데 멤버가 빠진」, 게임 핵심 그리기 경로에서 쓰이는 호출을 동작하는 대체 호출로 바꾼다.)
//
// v1.1.43: new StringFormat(StringFormat)  — 글자 그리기용 서식을 복사해서 쓰는 곳.
//   WogShim.StringFormat 은 FormatFlags 하나만 가지고 있으므로, 「새로 만들어 FormatFlags 를 같게 한다」 가
//   정확한 복사다.
//
// 새 판에서 같은 모양으로 빠진 멤버가 또 나오면 아래 ShimCompat 에 대체 메서드를 하나 더 만들고
// ShimCompatHook.Rules 에 한 줄만 추가하면 된다. 여러 번 실행해도 안전하다.
public static class ShimCompat
{
    // new System.Drawing.StringFormat(System.Drawing.StringFormat) 의 대체 (패치된 게임 코드가 부른다 — public 이어야 한다)
    public static System.Drawing.StringFormat CopyStringFormat(System.Drawing.StringFormat src)
    {
        if (src == null) throw new ArgumentNullException("format");
        var copy = new System.Drawing.StringFormat();
        copy.FormatFlags = src.FormatFlags;
        return copy;
    }

    // Process.Start(ProcessStartInfo) 의 대체. iOS 앱은 다른 프로세스를 켤 수 없어
    // PlatformNotSupportedException 이 난다 (v1.1.44: 파트2 폴더를 이은 뒤 「게임을 다시 켭니다」).
    //  - 자기 자신 다시 켜기: 아무것도 하지 않고 돌아간다. 게임이 이어서 스스로 끝나고 앱도 종료된다.
    //  - 웹 주소: 사파리로 연다.
    //  - 그 밖(탐색기 · 편집기 등): 게임이 이미 잡고 있는 Win32Exception 을 던져 「못 열었습니다」 안내로 보낸다.
    public static System.Diagnostics.Process StartProcess(System.Diagnostics.ProcessStartInfo info)
    {
        string file = info.FileName;
        if (file == Environment.ProcessPath) return null;

        if (file.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || file.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            UIKit.UIApplication.SharedApplication.InvokeOnMainThread(() =>
                UIKit.UIApplication.SharedApplication.OpenUrl(
                    Foundation.NSUrl.FromString(file), new UIKit.UIApplicationOpenUrlOptions(), null));
            return null;
        }

        throw new System.ComponentModel.Win32Exception("iOS 에서는 열 수 없습니다");
    }
}

internal static class ShimCompatHook
{
    // 「생성자 → 같은 형식을 돌려주는 정적 메서드」 규칙 : 형식 전체 이름 → ShimCompat 의 메서드 이름
    // (인자 하나가 그 형식 자신인 「복사 생성자」 만 대상)
    static readonly Dictionary<string, string> CopyCtorRules = new Dictionary<string, string>
    {
        { "System.Drawing.StringFormat", "CopyStringFormat" },
    };

    public static void Apply(string gameDllPath, Action<string> log)
    {
        try
        {
            if (!File.Exists(gameDllPath)) { log("shim compat hook: file missing " + gameDllPath); return; }

            using var asm = AssemblyDefinition.ReadAssembly(gameDllPath, new ReaderParameters { ReadWrite = true });
            ModuleDefinition module = asm.MainModule;

            // 앱 본체 어셈블리를 참조로 추가 (UnsupportedFeatureHook · TalkTextScaleHook 과 같은 길)
            var self = typeof(ShimCompatHook).Assembly.GetName();
            AssemblyNameReference hostRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == self.Name);
            var compatType = new TypeReference("WogiOS", "ShimCompat", module, hostRef ?? new AssemblyNameReference(self.Name, self.Version));
            bool addedRef = false;

            var helpers = new Dictionary<string, MethodReference>();   // 형식 이름 → 대체 메서드 (필요할 때 한 번만 만든다)
            int replaced = 0;

            foreach (TypeDefinition type in module.GetTypes())
            {
                foreach (MethodDefinition m in type.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (Instruction ins in m.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Newobj || !(ins.Operand is MethodReference ctor)) continue;
                        if (ctor.Name != ".ctor" || ctor.Parameters.Count != 1) continue;
                        TypeReference decl = ctor.DeclaringType;
                        if (decl == null || !CopyCtorRules.TryGetValue(decl.FullName, out string helperName)) continue;
                        if (ctor.Parameters[0].ParameterType.FullName != decl.FullName) continue;   // 복사 생성자만

                        if (!helpers.TryGetValue(decl.FullName, out MethodReference helper))
                        {
                            if (hostRef == null)
                            {
                                hostRef = new AssemblyNameReference(self.Name, self.Version);
                                module.AssemblyReferences.Add(hostRef);
                                addedRef = true;
                                compatType = new TypeReference("WogiOS", "ShimCompat", module, hostRef);
                            }
                            helper = new MethodReference(helperName, decl, compatType) { HasThis = false };
                            helper.Parameters.Add(new ParameterDefinition(decl));
                            helpers[decl.FullName] = helper;
                        }
                        // newobj(인자 1개 → 새 객체) 와 call(인자 1개 → 객체) 는 스택 모양이 같아서 명령만 바꾸면 된다
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = helper;
                        replaced++;
                    }
                }
            }

            // Process.Start(ProcessStartInfo) → ShimCompat.StartProcess, 재시작 안내 문구도 iOS 에 맞게
            int redirected = 0;
            foreach (MethodDefinition m in module.GetTypes().SelectMany(t => t.Methods).Where(x => x.HasBody))
            {
                foreach (Instruction ins in m.Body.Instructions)
                {
                    if (m.Name == "ConnectPart2" && ins.OpCode == OpCodes.Ldstr && ins.Operand is string text
                        && text.Contains("게임을 다시 켭니다"))
                    {
                        ins.Operand = "\n\n확인을 누르면 앱이 종료됩니다. 앱을 다시 열어 주세요.";
                        redirected++;
                        continue;
                    }

                    if (ins.OpCode != OpCodes.Call || !(ins.Operand is MethodReference start)) continue;
                    if (start.Name != "Start" || start.DeclaringType.FullName != "System.Diagnostics.Process") continue;
                    if (start.Parameters.Count != 1 || start.Parameters[0].ParameterType.FullName != "System.Diagnostics.ProcessStartInfo") continue;

                    if (hostRef == null)
                    {
                        hostRef = new AssemblyNameReference(self.Name, self.Version);
                        module.AssemblyReferences.Add(hostRef);
                        compatType = new TypeReference("WogiOS", "ShimCompat", module, hostRef);
                    }
                    var helper = new MethodReference("StartProcess", start.ReturnType, compatType) { HasThis = false };
                    helper.Parameters.Add(new ParameterDefinition(start.Parameters[0].ParameterType));
                    ins.Operand = helper;
                    redirected++;
                }
            }
            if (redirected > 0) log("shim compat hook: process start / restart text patched (" + redirected + ")");

            if (replaced > 0 || redirected > 0)
            {
                asm.Write();
                log("shim compat hook: applied (" + replaced + " call sites: " + string.Join(", ", helpers.Keys) + ")");
            }
            else log("shim compat hook: nothing to do" + (addedRef ? "" : " (already applied or not used in this version)"));
        }
        catch (Exception ex)
        {
            // 실패해도 원래 상태 그대로 둔다
            log("shim compat hook FAILED (game stays unpatched here): " + ex);
        }
    }
}
