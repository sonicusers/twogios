using System;
using System.Threading;
using Foundation;
using UIKit;
using WogShim;

namespace WogiOS;

// iOS 에서 돌릴 수 없는 PC 전용 기능(WinForms 창 등)을 눌렀을 때 뜨는 안내 창.
// 패치된 WarOfGenesis.dll 에서 WogShim 에 없는 부품(ListBox 등)을 쓰는 메서드의 몸통을
// 이 클래스의 Unsupported() 호출로 바꿔 둔다 (UnsupportedFeatureHook).
// 게임 스레드에서 불리며, 창이 닫힐 때까지 기다리지 않는다(게임은 계속 돈다).
public static class IosNotice
{
    const string Title = "지원하지 않는 기능";
    const string Body = "iOS 에서는 이 기능을 지원하지 않습니다.";

    static int _showing;        // 1 이면 안내 창이 떠 있다
    static long _lastDismissTicks;

    public static void Unsupported(string where)
    {
        try
        {
            Host.Log("unsupported feature: " + where);
            // 한 번 누를 때 여러 메서드가 잇달아 불려도 창은 하나만, 닫은 직후에 다시 뜨지도 않게
            if (Interlocked.CompareExchange(ref _showing, 1, 0) != 0) return;
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastDismissTicks) < TimeSpan.TicksPerSecond * 2)
            {
                Volatile.Write(ref _showing, 0);
                return;
            }

            UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    UIViewController top = BugReportBridge.TopController();
                    if (top == null) { Done(); return; }
                    var a = UIAlertController.Create(Title, Body, UIAlertControllerStyle.Alert);
                    a.AddAction(UIAlertAction.Create("확인", UIAlertActionStyle.Default, _ => Done()));
                    top.PresentViewController(a, true, null);
                }
                catch (Exception ex) { Host.Log("notice failed " + ex.Message); Done(); }
            });
        }
        catch (Exception) { Volatile.Write(ref _showing, 0); }
    }

    static void Done()
    {
        Interlocked.Exchange(ref _lastDismissTicks, DateTime.UtcNow.Ticks);
        Volatile.Write(ref _showing, 0);
    }
}
