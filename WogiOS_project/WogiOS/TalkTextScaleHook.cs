using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WogiOS;

// iOS 에서 대화 장면(대사창) 글씨가 PC 보다 작게 보이는 문제 —
// 설정 > 글자 크기를 올리면 메뉴·저장 목록 글씨까지 커져서 겹치므로, 대화 글씨만 따로 키운다.
//
// 게임은 대사 글씨 크기를 TalkBox 안에서 「12.0 * 창.Scale」 로 정한다. 그 12.0 이 두 곳에 있다.
//   · TalkBox.EnsureTalkLayout  — 줄바꿈(어디서 줄을 나눌지) 계산
//   · TalkBox.DrawTalkLines     — 실제로 글자를 그리는 곳
// 이 12.0 을 「TalkTextScale.Base(큰 대화창인가)」 호출로 바꾼다. 두 곳이 같은 값을 받아야 줄바꿈과 그림이 어긋나지 않는다.
//   · 큰 대화창(Box · Band · Card: 전신 일러스트 대화, 화면 아래 띠 · 카드 대사) → BoxFactor 배
//   · 작은 말풍선(전투 중 얼굴 초상이 붙은 대화 등) → BubbleFactor 배
// 메뉴·저장 목록 같은 다른 화면은 TalkBox 를 쓰지 않으므로 그대로다.
//
// 배율은 앱 쪽 TalkTextScale 에 있어서, 숫자를 고쳐 다시 빌드하면 이미 패치된 게임 파일에도 바로 반영된다.
// 여러 번 실행해도 안전하다(이미 바뀌어 있으면 아무것도 하지 않는다).
public static class TalkTextScale
{
    // 큰 대화창 글씨 배율 (1.0 = 원본). 줄 간격이 게임 안에서 16px 로 고정이라 1.3 을 넘기면 줄이 붙는다.
    // (1.5 로 쓰면 글자 높이 18px 가 16px 줄 간격 안에 들어가야 해서 줄끼리 닿아 보일 수 있다)
    public const double BoxFactor = 1.35;

    // 작은 말풍선 글씨 배율 (1.0 = 원본). 말풍선은 「설정 > 전투 말풍선 크기」 로도 조절된다.
    public const double BubbleFactor = 1.2;

    // 원본 게임이 쓰는 기본 크기
    public const double BaseSize = 12.0;

    // 패치된 게임 코드가 부른다 (public 이어야 한다)
    public static double Base(bool bigBox) => BaseSize * (bigBox ? BoxFactor : BubbleFactor);
}

internal static class TalkTextScaleHook
{
    public static void Apply(string gameDllPath, Action<string> log)
    {
        try
        {
            if (!File.Exists(gameDllPath)) { log("talk scale hook: file missing " + gameDllPath); return; }

            using var asm = AssemblyDefinition.ReadAssembly(gameDllPath, new ReaderParameters { ReadWrite = true });
            ModuleDefinition module = asm.MainModule;

            TypeDefinition talk = module.GetTypes().FirstOrDefault(t => t.FullName == "DuelDx.TalkBox");
            // TalkWindow 는 TalkBox 안에 들어 있는 형식이라 전체 이름이 「DuelDx.TalkBox/TalkWindow」 다
            TypeDefinition window = talk?.NestedTypes.FirstOrDefault(t => t.Name == "TalkWindow")
                                    ?? module.GetTypes().FirstOrDefault(t => t.Name == "TalkWindow");
            if (talk == null || window == null) { log("talk scale hook: TalkBox " + (talk == null ? "missing" : "ok") + ", TalkWindow " + (window == null ? "missing" : "ok") + " (skipped)"); return; }

            MethodDefinition isBox = window.Methods.FirstOrDefault(x => x.Name == "get_IsBox");
            MethodDefinition isBand = window.Methods.FirstOrDefault(x => x.Name == "get_IsBand");
            MethodDefinition isCard = window.Methods.FirstOrDefault(x => x.Name == "get_IsCard");
            if (isBox == null || isBand == null || isCard == null) { log("talk scale hook: TalkWindow.IsBox/IsBand/IsCard not found (skipped)"); return; }

            // 앱 본체 어셈블리를 참조로 추가 (UnsupportedFeatureHook 과 같은 길)
            var self = typeof(TalkTextScaleHook).Assembly.GetName();
            AssemblyNameReference hostRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == self.Name);
            if (hostRef == null)
            {
                hostRef = new AssemblyNameReference(self.Name, self.Version);
                module.AssemblyReferences.Add(hostRef);
            }
            var scaleType = new TypeReference("WogiOS", "TalkTextScale", module, hostRef);
            var baseRef = new MethodReference("Base", module.TypeSystem.Double, scaleType) { HasThis = false };
            baseRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            int changed = 0, already = 0;
            foreach (string name in new[] { "EnsureTalkLayout", "DrawTalkLines" })
            {
                MethodDefinition m = talk.Methods.FirstOrDefault(x => x.Name == name && x.HasBody);
                if (m == null) { log("talk scale hook: TalkBox::" + name + " not found"); continue; }
                // 두 메서드 모두 첫 인자가 TalkWindow (ldarg.1)
                if (m.Parameters.Count == 0 || m.Parameters[0].ParameterType.Name != "TalkWindow")
                { log("talk scale hook: TalkBox::" + name + " has an unexpected signature"); continue; }

                var il = m.Body.GetILProcessor();
                var ins = m.Body.Instructions;

                if (ins.Any(x => x.OpCode == OpCodes.Call && x.Operand is MethodReference mr
                                 && mr.Name == "Base" && mr.DeclaringType.Name == "TalkTextScale"))
                { already++; continue; }

                for (int i = 0; i + 3 < ins.Count; i++)
                {
                    // 「ldc.r8 12.0 · ldarg · ldfld Scale · mul」 모양만 찾는다 (다른 12.0 은 건드리지 않는다)
                    if (ins[i].OpCode != OpCodes.Ldc_R8 || !(ins[i].Operand is double v)) continue;
                    if (Math.Abs(v - TalkTextScale.BaseSize) > 1e-9) continue;
                    if (!(ins[i + 2].Operand is FieldReference fr) || fr.Name != "Scale") continue;
                    if (ins[i + 3].OpCode != OpCodes.Mul) continue;

                    // 12.0 을 「Base(창.IsBox || 창.IsBand || 창.IsCard)」 로 바꾼다.
                    // 원래 명령을 첫 줄(ldarg.1)로 재사용해서, 거기로 건너뛰던 분기가 그대로 맞는다.
                    Instruction first = ins[i];
                    first.OpCode = OpCodes.Ldarg_1;
                    first.Operand = null;

                    Instruction cur = first;
                    void Add(Instruction x) { il.InsertAfter(cur, x); cur = x; }
                    Add(il.Create(OpCodes.Callvirt, isBox));
                    Add(il.Create(OpCodes.Ldarg_1));
                    Add(il.Create(OpCodes.Callvirt, isBand));
                    Add(il.Create(OpCodes.Or));
                    Add(il.Create(OpCodes.Ldarg_1));
                    Add(il.Create(OpCodes.Callvirt, isCard));
                    Add(il.Create(OpCodes.Or));
                    Add(il.Create(OpCodes.Call, baseRef));
                    changed++;
                    break;   // 메서드마다 한 곳
                }
            }

            if (changed > 0)
            {
                asm.Write();
                log("talk scale hook: applied (box x" + TalkTextScale.BoxFactor + ", bubble x" + TalkTextScale.BubbleFactor + ", sites " + changed + ")");
            }
            else if (already > 0) log("talk scale hook: already applied");
            else log("talk scale hook: pattern not found (game version changed? skipped)");
        }
        catch (Exception ex)
        {
            // 실패해도 원래 상태 그대로 둔다
            log("talk scale hook FAILED (game stays unpatched here): " + ex);
        }
    }
}
