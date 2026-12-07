using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WogiOS;

// 설정 > 화면 > 글꼴 단추가 부르는 DuelDx.FontPickDialog.Pick(IntPtr hwnd, string current) 의 몸통을
//     return WogiOS.IosFontPicker.Pick(hwnd, current);
// 로 바꾼다. 원래 몸통은 WinForms ListBox 를 써서 WogShim 에서 돌릴 수 없다(UnsupportedFeatureHook 이 안내 창으로 막아 두던 곳).
// 게임은 돌려받은 값을 그대로 쓴다 — 이름이면 그 글꼴로, "" 면 기본으로, null 이면 취소로.
//
// UnsupportedFeatureHook 보다 먼저 적용한다. 이미 그 훅이 Pick 을 안내 창 몸통으로 바꿔 놓은 patched 폴더에도
// 몸통을 다시 갈아 끼우므로 업데이트 뒤에도 그대로 된다. 여러 번 실행해도 안전하다.
internal static class FontPickHook
{
    public static void Apply(string gameDllPath, Action<string> log)
    {
        try
        {
            if (!File.Exists(gameDllPath)) { log("font hook: file missing " + gameDllPath); return; }

            using var asm = AssemblyDefinition.ReadAssembly(gameDllPath, new ReaderParameters { ReadWrite = true });
            ModuleDefinition module = asm.MainModule;

            TypeDefinition type = module.GetTypes().FirstOrDefault(t => t.DeclaringType == null && t.Name == "FontPickDialog");
            MethodDefinition pick = type?.Methods.FirstOrDefault(m => m.Name == "Pick" && m.IsStatic && m.Parameters.Count == 2 && m.HasBody);
            if (pick == null) { log("font hook: FontPickDialog.Pick not found (game version changed?) - skipped"); return; }
            if (pick.Parameters[0].ParameterType.FullName != "System.IntPtr" || pick.Parameters[1].ParameterType.FullName != "System.String"
                || pick.ReturnType.FullName != "System.String")
            { log("font hook: FontPickDialog.Pick has a different signature - skipped"); return; }

            if (pick.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.DeclaringType != null && mr.DeclaringType.Name == "IosFontPicker"))
            { log("font hook: already applied"); return; }

            // 앱 본체 어셈블리를 참조로 추가 (BugReportHook 과 같은 길)
            var self = typeof(FontPickHook).Assembly.GetName();
            AssemblyNameReference hostRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == self.Name);
            if (hostRef == null)
            {
                hostRef = new AssemblyNameReference(self.Name, self.Version);
                module.AssemblyReferences.Add(hostRef);
            }
            TypeSystem ts = module.TypeSystem;
            var pickerType = new TypeReference("WogiOS", "IosFontPicker", module, hostRef);
            var pickRef = new MethodReference("Pick", ts.String, pickerType) { HasThis = false };
            pickRef.Parameters.Add(new ParameterDefinition(ts.IntPtr));
            pickRef.Parameters.Add(new ParameterDefinition(ts.String));

            MethodBody body = pick.Body;
            body.Instructions.Clear();
            body.ExceptionHandlers.Clear();
            body.Variables.Clear();
            body.InitLocals = true;
            body.MaxStackSize = 8;
            ILProcessor il = body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, pickRef);
            il.Emit(OpCodes.Ret);

            asm.Write();
            log("font hook: FontPickDialog.Pick -> iOS font picker");
        }
        catch (Exception ex)
        {
            // 실패해도 원래 상태 그대로 둔다
            log("font hook FAILED (game stays unpatched here): " + ex);
        }
    }
}
