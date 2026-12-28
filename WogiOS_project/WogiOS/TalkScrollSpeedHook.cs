using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WogiOS;

// 대화창이 꽉 차서 한 줄 올릴 때 글자가 멈추는 시간 줄이기.
// TalkBox.TalkStep 은 3틱(0.1초)마다 ScrollPx 를 1 씩 올려 16 이 되면 한 줄을 넘긴다 (= 1.6초).
// 증가량을 4 로 바꿔 0.4초로 줄인다. 글자가 나오는 속도는 그대로다.
// 여러 번 실행해도 안전하다.
internal static class TalkScrollSpeedHook
{
    public static void Apply(string gameDllPath, Action<string> log)
    {
        try
        {
            if (!File.Exists(gameDllPath)) { log("talk scroll hook: file missing " + gameDllPath); return; }

            using var asm = AssemblyDefinition.ReadAssembly(gameDllPath, new ReaderParameters { ReadWrite = true });
            MethodDefinition step = asm.MainModule.GetType("DuelDx.TalkBox")?.Methods
                .FirstOrDefault(m => m.Name == "TalkStep" && m.HasBody);
            if (step == null) { log("talk scroll hook: TalkBox.TalkStep not found (skipped)"); return; }

            // 「ldfld ScrollPx · ldc.i4.1 · add」 의 1 을 바꾼다
            var ins = step.Body.Instructions;
            for (int i = 0; i + 2 < ins.Count; i++)
            {
                if (ins[i].OpCode != OpCodes.Ldfld || !(ins[i].Operand is FieldReference f) || f.Name != "ScrollPx") continue;
                if (ins[i + 2].OpCode != OpCodes.Add || ins[i + 1].OpCode != OpCodes.Ldc_I4_1) continue;

                ins[i + 1].OpCode = OpCodes.Ldc_I4_4;   // 1바이트 명령이라 분기 거리가 그대로
                asm.Write();
                log("talk scroll hook: applied (4px per step)");
                return;
            }
            log("talk scroll hook: nothing to do (already applied or game version changed)");
        }
        catch (Exception ex)
        {
            // 실패해도 원래 상태 그대로 둔다
            log("talk scroll hook FAILED (game stays unpatched here): " + ex);
        }
    }
}
