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
// 글씨를 키우면 줄 사이가 붙어 보이므로, 아래 큰 대화창(Box)만 줄 간격도 함께 넓힌다.
// 게임은 DrawTalkLines 안에서 줄 위치를 「(줄 번호 × 16 − 올림량) × 창.Scale」 로 정한다. 이 16 을 「TalkTextScale.LinePx(...)」 로,
// 올리는 중 움직임(ScrollPx, 0~16)은 「TalkTextScale.Scroll(...)」 로 바꿔서, 한 줄 올리는 거리와 줄 간격이 어긋나지 않게 한다.
// 줄 간격은 큰 대화창(600) 에만 적용한다 — 카드(609)는 열 줄이 틀 안에 빠듯하게 들어가고, 띠(603)는 한 줄이라 그대로 둔다.
//
// 큰 대화창(Box) 위쪽 이름표의 캐릭터 이름 글씨도 키운다. 이름은 DrawTalkWindow 의 「IsBox 이면」 갈래 안에서
// 크기 12.0 으로 그려지고(크기를 재는 TxtSize 와 그리는 Txt, 두 곳), 이 12.0 을 「TalkTextScale.NameSize()」 로 바꾼다.
// 띠 · 카드는 그 갈래 앞에서 끝나고 작은 말풍선은 다른 갈래라서 영향이 없다.
//
// 배율은 앱 쪽 TalkTextScale 에 있어서, 숫자를 고쳐 다시 빌드하면 이미 패치된 게임 파일에도 바로 반영된다.
// 여러 번 실행해도 안전하다(이미 바뀌어 있으면 아무것도 하지 않는다).
public static class TalkTextScale
{
    // 큰 대화창 글씨 배율 (1.0 = 원본).
    public const double BoxFactor = 1.35;

    // 작은 말풍선 글씨 배율 (1.0 = 원본). 말풍선은 「설정 > 전투 말풍선 크기」 로도 조절된다.
    public const double BubbleFactor = 1.2;

    // 큰 대화창 이름표(캐릭터 이름) 글씨 배율 (1.0 = 원본). 이름표 틀은 높이 25px · 폭 약 122px 로 고정이라
    // 1.7 을 넘기면 틀 밖으로 나갈 수 있다.
    public const double NameFactor = 1.35;

    // 원본 게임이 쓰는 기본 크기
    public const double BaseSize = 12.0;

    // 큰 대화창(600) 줄 간격(픽셀). 원본은 16. 글씨를 1.35 배로 키운 높이(약 19px)에 맞춰 20 으로 둔다.
    // 4 줄이 상자(높이 100) 안에 들어가려면 21 이하여야 한다. 더 띄우려면 이 숫자만 키우면 된다.
    public const int BoxLinePx = 20;

    // 원본 게임의 줄 간격(DrawTalkLines 안에 16 으로 박혀 있다)
    public const int GameLinePx = 16;

    // 패치된 게임 코드가 부른다 (public 이어야 한다)
    public static double Base(bool bigBox) => BaseSize * (bigBox ? BoxFactor : BubbleFactor);

    // 큰 대화창 이름표 글씨 크기 (패치된 게임 코드가 부른다)
    public static float NameSize() => (float)(BaseSize * NameFactor);

    static bool PlainBox(bool isBox, bool isBand, bool isCard) => isBox && !isBand && !isCard;

    // 줄 간격
    public static int LinePx(bool isBox, bool isBand, bool isCard) => PlainBox(isBox, isBand, isCard) ? BoxLinePx : GameLinePx;

    // 줄 올리는 중 움직임(0~16)을 줄 간격에 맞춰 늘린다 — 한 줄 올림이 끝나는 자리가 다음 줄 자리와 같아진다
    public static int Scroll(int scrollPx, bool isBox, bool isBand, bool isCard) =>
        PlainBox(isBox, isBand, isCard) ? scrollPx * BoxLinePx / GameLinePx : scrollPx;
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
            var lineRef = new MethodReference("LinePx", module.TypeSystem.Int32, scaleType) { HasThis = false };
            for (int k = 0; k < 3; k++) lineRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            var scrollRef = new MethodReference("Scroll", module.TypeSystem.Int32, scaleType) { HasThis = false };
            scrollRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            for (int k = 0; k < 3; k++) scrollRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            var nameRef = new MethodReference("NameSize", module.TypeSystem.Single, scaleType) { HasThis = false };

            int changed = 0, already = 0, lineChanged = 0;
            foreach (string name in new[] { "EnsureTalkLayout", "DrawTalkLines" })
            {
                MethodDefinition m = talk.Methods.FirstOrDefault(x => x.Name == name && x.HasBody);
                if (m == null) { log("talk scale hook: TalkBox::" + name + " not found"); continue; }
                // 두 메서드 모두 첫 인자가 TalkWindow (ldarg.1)
                if (m.Parameters.Count == 0 || m.Parameters[0].ParameterType.Name != "TalkWindow")
                { log("talk scale hook: TalkBox::" + name + " has an unexpected signature"); continue; }

                var il = m.Body.GetILProcessor();
                var ins = m.Body.Instructions;

                // 명령을 끼워 넣으면 거리가 늘어나므로, 짧은 분기(br.s 등)를 먼저 긴 분기로 바꿔 둔다.
                // (안 그러면 Cecil 이 거리를 1바이트로 잘라 써서 「Invalid instruction target」 VerificationException 이 난다)
                bool needFont = !HasCall(ins, "Base");
                bool needLine = name == "DrawTalkLines" && !HasCall(ins, "LinePx");
                if (needFont || needLine) ExpandShortBranches(ins);

                // 1) 글씨 크기 (12.0 → Base(...))
                if (!needFont) already++;
                else if (PatchFontSize(il, ins, isBox, isBand, isCard, baseRef)) changed++;

                // 2) 줄 간격 (16 → LinePx(...)) — 줄을 그리는 DrawTalkLines 에만
                if (name == "DrawTalkLines")
                {
                    if (!needLine) already++;
                    else if (PatchLineSpacing(il, ins, isBox, isBand, isCard, lineRef, scrollRef)) lineChanged++;
                    else log("talk scale hook: line spacing pattern not found (game version changed? skipped)");
                }
            }

            // 3) 큰 대화창 이름표 글씨 (12.0 → NameSize()) — 이름을 그리는 DrawTalkWindow 안
            int nameChanged = 0;
            MethodDefinition drawWin = talk.Methods.FirstOrDefault(x => x.Name == "DrawTalkWindow" && x.HasBody);
            if (drawWin == null) log("talk scale hook: TalkBox::DrawTalkWindow not found");
            else
            {
                nameChanged = PatchNameSize(drawWin, nameRef, out bool nameAlready);
                if (nameAlready) already++;
                else if (nameChanged == 0) log("talk scale hook: name plate pattern not found (game version changed? skipped)");
            }

            if (changed > 0 || lineChanged > 0 || nameChanged > 0)
            {
                asm.Write();
                log("talk scale hook: applied (box x" + TalkTextScale.BoxFactor + ", bubble x" + TalkTextScale.BubbleFactor
                    + ", box line " + TalkTextScale.BoxLinePx + "px, name x" + TalkTextScale.NameFactor
                    + ", font sites " + changed + ", line sites " + lineChanged + ", name sites " + nameChanged + ")");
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

    // 짧은 분기(1바이트 거리) → 긴 분기(4바이트 거리). 의미는 같고, 명령을 끼워 넣어도 거리가 넘치지 않는다.
    static void ExpandShortBranches(Mono.Collections.Generic.Collection<Instruction> ins)
    {
        foreach (Instruction x in ins)
        {
            OpCode lng;
            if (x.OpCode == OpCodes.Br_S) lng = OpCodes.Br;
            else if (x.OpCode == OpCodes.Brfalse_S) lng = OpCodes.Brfalse;
            else if (x.OpCode == OpCodes.Brtrue_S) lng = OpCodes.Brtrue;
            else if (x.OpCode == OpCodes.Beq_S) lng = OpCodes.Beq;
            else if (x.OpCode == OpCodes.Bge_S) lng = OpCodes.Bge;
            else if (x.OpCode == OpCodes.Bgt_S) lng = OpCodes.Bgt;
            else if (x.OpCode == OpCodes.Ble_S) lng = OpCodes.Ble;
            else if (x.OpCode == OpCodes.Blt_S) lng = OpCodes.Blt;
            else if (x.OpCode == OpCodes.Bne_Un_S) lng = OpCodes.Bne_Un;
            else if (x.OpCode == OpCodes.Bge_Un_S) lng = OpCodes.Bge_Un;
            else if (x.OpCode == OpCodes.Bgt_Un_S) lng = OpCodes.Bgt_Un;
            else if (x.OpCode == OpCodes.Ble_Un_S) lng = OpCodes.Ble_Un;
            else if (x.OpCode == OpCodes.Blt_Un_S) lng = OpCodes.Blt_Un;
            else if (x.OpCode == OpCodes.Leave_S) lng = OpCodes.Leave;
            else continue;
            x.OpCode = lng;
        }
    }

    static bool HasCall(Mono.Collections.Generic.Collection<Instruction> ins, string method) =>
        ins.Any(x => x.OpCode == OpCodes.Call && x.Operand is MethodReference mr
                     && mr.Name == method && mr.DeclaringType.Name == "TalkTextScale");

    // 「ldc.r8 12.0 · ldarg · ldfld Scale · mul」 모양의 12.0 을 「Base(창.IsBox || 창.IsBand || 창.IsCard)」 로 바꾼다.
    // 원래 명령을 첫 줄(ldarg.1)로 재사용해서, 거기로 건너뛰던 분기가 그대로 맞는다. 메서드마다 한 곳.
    static bool PatchFontSize(ILProcessor il, Mono.Collections.Generic.Collection<Instruction> ins,
                              MethodDefinition isBox, MethodDefinition isBand, MethodDefinition isCard, MethodReference baseRef)
    {
        for (int i = 0; i + 3 < ins.Count; i++)
        {
            if (ins[i].OpCode != OpCodes.Ldc_R8 || !(ins[i].Operand is double v)) continue;
            if (Math.Abs(v - TalkTextScale.BaseSize) > 1e-9) continue;
            if (!(ins[i + 2].Operand is FieldReference fr) || fr.Name != "Scale") continue;
            if (ins[i + 3].OpCode != OpCodes.Mul) continue;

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
            return true;
        }
        return false;
    }

    // DrawTalkWindow 의 「창.IsBox 이면」 갈래(callvirt get_IsBox · brfalse 끝자리) 안에서
    // 이름(TalkWindow.Name)을 재고 그리는 두 호출의 글씨 크기 「ldc.r4 12.0」 을 「call NameSize()」 로 바꾼다.
    // 같은 크기의 명령으로 제자리 교체라 분기 거리는 그대로다. 이미 바뀌어 있으면 already = true.
    static int PatchNameSize(MethodDefinition m, MethodReference nameRef, out bool already)
    {
        already = false;
        var ins = m.Body.Instructions;
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            if (ins[i].OpCode != OpCodes.Callvirt || !(ins[i].Operand is MethodReference mr) || mr.Name != "get_IsBox") continue;
            if (ins[i + 1].OpCode != OpCodes.Brfalse && ins[i + 1].OpCode != OpCodes.Brfalse_S) continue;
            if (!(ins[i + 1].Operand is Instruction end)) continue;
            int e = ins.IndexOf(end);
            if (e < i) continue;

            int n = 0;
            for (int k = i + 2; k + 1 < e; k++)
            {
                if (ins[k].OpCode == OpCodes.Call && ins[k].Operand is MethodReference done
                    && done.Name == "NameSize" && done.DeclaringType.Name == "TalkTextScale") already = true;

                if (ins[k].OpCode != OpCodes.Ldc_R4 || !(ins[k].Operand is float v) || Math.Abs(v - 12f) > 1e-6) continue;
                if (!(ins[k + 1].OpCode == OpCodes.Call && ins[k + 1].Operand is MethodReference t
                      && (t.Name == "Txt" || t.Name == "TxtSize"))) continue;

                // 이름(TalkWindow.Name)을 넘기는 호출만 (앞쪽 24 명령 안에 ldfld Name 이 있어야 한다)
                bool isName = false;
                for (int q = Math.Max(i, k - 24); q < k; q++)
                    if (ins[q].OpCode == OpCodes.Ldfld && ins[q].Operand is FieldReference nf && nf.Name == "Name") { isName = true; break; }
                if (!isName) continue;

                ins[k].OpCode = OpCodes.Call;
                ins[k].Operand = nameRef;
                n++;
            }
            return n;   // IsBox 갈래는 한 곳
        }
        return 0;
    }

    static bool IsInt(Instruction x, int value)
    {
        if (x.OpCode == OpCodes.Ldc_I4_S) return x.Operand is sbyte sb && sb == value;
        if (x.OpCode == OpCodes.Ldc_I4) return x.Operand is int n && n == value;
        return false;
    }

    // DrawTalkLines 안의 「줄 번호 × 16 − ScrollPx」 를 찾아
    //   16      → LinePx(창.IsBox, 창.IsBand, 창.IsCard)
    //   ScrollPx → Scroll(ScrollPx, 창.IsBox, 창.IsBand, 창.IsCard)
    // 로 바꾼다. 「ScrollPx >= 8 이면 맨 윗줄을 지운다」 같은 다른 ScrollPx 는 건드리지 않는다(바로 뒤에 sub 가 오는 것만).
    static bool PatchLineSpacing(ILProcessor il, Mono.Collections.Generic.Collection<Instruction> ins,
                                 MethodDefinition isBox, MethodDefinition isBand, MethodDefinition isCard,
                                 MethodReference lineRef, MethodReference scrollRef)
    {
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            if (!IsInt(ins[i], TalkTextScale.GameLinePx) || ins[i + 1].OpCode != OpCodes.Mul) continue;

            int s = -1;
            for (int k = i + 2; k < Math.Min(ins.Count - 1, i + 6); k++)
                if (ins[k].OpCode == OpCodes.Ldfld && ins[k].Operand is FieldReference f && f.Name == "ScrollPx") { s = k; break; }
            if (s < 0 || ins[s + 1].OpCode != OpCodes.Sub) continue;

            Instruction cur = null;
            void Add(Instruction x) { il.InsertAfter(cur, x); cur = x; }

            // 뒤쪽(ScrollPx)을 먼저 고쳐야 앞쪽 위치가 밀리지 않는다
            cur = ins[s];
            Add(il.Create(OpCodes.Ldarg_1));
            Add(il.Create(OpCodes.Callvirt, isBox));
            Add(il.Create(OpCodes.Ldarg_1));
            Add(il.Create(OpCodes.Callvirt, isBand));
            Add(il.Create(OpCodes.Ldarg_1));
            Add(il.Create(OpCodes.Callvirt, isCard));
            Add(il.Create(OpCodes.Call, scrollRef));

            // 16 → LinePx(...) : 원래 명령을 첫 줄(ldarg.1)로 재사용해서 분기 대상이 그대로 맞는다
            Instruction first = ins[i];
            first.OpCode = OpCodes.Ldarg_1;
            first.Operand = null;
            cur = first;
            Add(il.Create(OpCodes.Callvirt, isBox));
            Add(il.Create(OpCodes.Ldarg_1));
            Add(il.Create(OpCodes.Callvirt, isBand));
            Add(il.Create(OpCodes.Ldarg_1));
            Add(il.Create(OpCodes.Callvirt, isCard));
            Add(il.Create(OpCodes.Call, lineRef));
            return true;
        }
        return false;
    }
}
