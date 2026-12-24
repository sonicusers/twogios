using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using WogShim;

namespace WogiOS;

// 버전 1.1.18 의 「설정 > 화면 > 글꼴」 단추는 Windows 전용 글꼴 고르기 창(WinForms ListBox)을 연다.
// WogShim 에는 ListBox 가 없어서, iOS 에서 누르면 TypeLoadException 으로 게임이 죽었다.
//
// 이 훅은 패치된 WarOfGenesis.dll 에서 「WogShim 에 없는 형식」을 쓰는 메서드를 찾아
// 몸통을 아래처럼 바꾼다.
//     WogiOS.IosNotice.Unsupported("형식.메서드");   // "iOS 에서는 이 기능을 지원하지 않습니다" 창
//     return default;                                // null · 0 · false → 게임은 「취소했다」로 받아들인다
// 그 형식을 필드로 들고 있는 클래스는 필드도 지운다(클래스를 불러오는 것만으로 죽던 경우).
//
// 없는 형식은 이름을 적어 두지 않고, 실행 중인 WogShim 에 실제로 있는지 보고 가린다.
// 그래서 글꼴 창뿐 아니라 같은 이유로 죽던 다른 PC 전용 창도 같은 방식으로 안내 창이 뜬다.
// 여러 번 실행해도 안전하다(이미 바뀌어 있으면 아무것도 하지 않는다).
internal static class UnsupportedFeatureHook
{
    public static void Apply(string gameDllPath, Action<string> log)
    {
        try
        {
            if (!File.Exists(gameDllPath)) { log("unsupported hook: file missing " + gameDllPath); return; }

            using var asm = AssemblyDefinition.ReadAssembly(gameDllPath, new ReaderParameters { ReadWrite = true });
            ModuleDefinition module = asm.MainModule;

            // 매 프레임 그리기를 감싸는 DeviceLoss.Guard 는 안내 창으로 막으면 안 된다 (먼저 처리)
            bool guardFixed = FixDeviceLossGuard(module, log);

            // WogShim 에 없는 D3D 컨텍스트 정리 호출 (GameWindow.ReleaseDevice)
            bool releaseFixed = RemoveMissingContextCalls(module, log);
            guardFixed |= releaseFixed;

            HashSet<string> missing = FindMissingTypes(module, log);
            if (missing.Count == 0)
            {
                if (guardFixed) asm.Write();
                log("unsupported hook: no missing types");
                return;
            }

            // 앱 본체 어셈블리를 참조로 추가 (BinkHook · NotesHook 과 같은 길)
            var self = typeof(UnsupportedFeatureHook).Assembly.GetName();
            AssemblyNameReference hostRef = module.AssemblyReferences.FirstOrDefault(r => r.Name == self.Name);
            if (hostRef == null)
            {
                hostRef = new AssemblyNameReference(self.Name, self.Version);
                module.AssemblyReferences.Add(hostRef);
            }
            TypeSystem ts = module.TypeSystem;
            var noticeType = new TypeReference("WogiOS", "IosNotice", module, hostRef);
            var unsupported = new MethodReference("Unsupported", ts.Void, noticeType) { HasThis = false };
            unsupported.Parameters.Add(new ParameterDefinition(ts.String));

            int stubbed = 0, fieldsRemoved = 0;
            foreach (TypeDefinition type in module.GetTypes().ToList())
            {
                if (IsMissing(type.BaseType, missing))
                    log("unsupported hook: " + type.FullName + " derives from a missing type (cannot patch)");

                foreach (MethodDefinition m in type.Methods.ToList())
                {
                    if (!m.HasBody || !Touches(m, missing)) continue;
                    Stub(m, type, unsupported, ts, log);
                    stubbed++;
                }

                foreach (FieldDefinition f in type.Fields.ToList())
                {
                    if (!IsMissing(f.FieldType, missing)) continue;
                    type.Fields.Remove(f);
                    fieldsRemoved++;
                }
            }

            if (guardFixed || stubbed > 0 || fieldsRemoved > 0)
            {
                asm.Write();
                log("unsupported hook: applied (methods " + stubbed + ", fields " + fieldsRemoved + ", types: " + string.Join(", ", missing.OrderBy(x => x)) + ")");
            }
            else log("unsupported hook: already applied");
        }
        catch (Exception ex)
        {
            // 실패해도 원래 상태 그대로 둔다
            log("unsupported hook FAILED (game stays unpatched here): " + ex);
        }
    }

    // ---- DeviceLoss.Guard ----------------------------------------------------------------------

    // v1.1.35 의 DeviceLoss.Guard(Action) 은 화면 그리기를 try/catch 로 감싸서 실행한다.
    // catch 형식(SharpGenException)이 WogShim 에 없어 몸통이 통째로 안내 창으로 바뀌면
    // 그리기가 한 번도 실행되지 않는다(검은 화면 + 「지원하지 않는 기능」 창).
    // iOS 에는 Direct3D 장치 분실이 없으므로 「받은 Action 을 그대로 실행」만 남긴다.
    // 이미 안내 창 몸통으로 바뀐 patched 폴더도 다시 고쳐진다.
    static bool FixDeviceLossGuard(ModuleDefinition module, Action<string> log)
    {
        MethodDefinition guard = module.GetType("DuelDx.DeviceLoss")?.Methods
            .FirstOrDefault(m => m.Name == "Guard" && m.HasBody && m.Parameters.Count == 1
                                 && m.Parameters[0].ParameterType.FullName == "System.Action");
        if (guard == null) return false;

        MethodBody body = guard.Body;
        if (body.Instructions.Count == 3 && body.Instructions[1].Operand is MethodReference done && done.Name == "Invoke")
            return false;   // 이미 고쳐짐

        var invoke = new MethodReference("Invoke", module.TypeSystem.Void, guard.Parameters[0].ParameterType) { HasThis = true };
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        ILProcessor il = body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, invoke);
        il.Emit(OpCodes.Ret);
        log("unsupported hook: DeviceLoss.Guard -> run action directly");
        return true;
    }

    // ---- ID3D11DeviceContext.ClearState / Flush ------------------------------------------------

    // v1.1.36 의 GameWindow.ReleaseDevice 가 부르는 ClearState()/Flush() 는 WogShim 에 없어서
    // MissingMethodException 이 난다. 둘 다 인자·반환값이 없으므로 호출만 pop(컨텍스트 버리기)으로
    // 바꾼다. 명령 객체를 그대로 써서 분기 대상은 깨지지 않는다. 여러 번 실행해도 안전하다.
    static bool RemoveMissingContextCalls(ModuleDefinition module, Action<string> log)
    {
        bool changed = false;
        foreach (MethodDefinition method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
        {
            foreach (Instruction ins in method.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                    && ins.Operand is MethodReference called
                    && called.DeclaringType.FullName == "Vortice.Direct3D11.ID3D11DeviceContext"
                    && (called.Name == "ClearState" || called.Name == "Flush")
                    && called.Parameters.Count == 0)
                {
                    ins.OpCode = OpCodes.Pop;
                    ins.Operand = null;
                    changed = true;
                    log($"unsupported hook: removed {called.Name} in {method.DeclaringType.Name}::{method.Name}");
                }
            }
        }
        return changed;
    }

    // ---- 없는 형식 찾기 ------------------------------------------------------------------------

    // 게임이 WogShim 을 가리키는 형식 참조 중, 실행 중인 WogShim 에 실제로 없는 것
    static HashSet<string> FindMissingTypes(ModuleDefinition module, Action<string> log)
    {
        var result = new HashSet<string>();
        var shim = typeof(Host).Assembly;
        foreach (TypeReference tr in module.GetTypeReferences())
        {
            if (!(tr.Scope is AssemblyNameReference an) || an.Name != shim.GetName().Name) continue;
            string full = tr.FullName.Replace('/', '+');
            if (full.Contains('<')) continue;   // 컴파일러가 만든 이름은 건너뜀
            try
            {
                if (shim.GetType(full, false) == null) result.Add(tr.FullName);
            }
            catch (Exception ex) { log("unsupported hook: could not check " + full + " " + ex.Message); }
        }
        return result;
    }

    static bool IsMissing(TypeReference t, HashSet<string> missing)
    {
        if (t == null) return false;
        if (t is GenericInstanceType git && git.GenericArguments.Any(a => IsMissing(a, missing))) return true;
        if (t is FunctionPointerType) return false;
        if (t is TypeSpecification spec) return IsMissing(spec.ElementType, missing);   // ref · 배열 · 포인터 · 제네릭 틀
        return t.Scope is AssemblyNameReference && missing.Contains(t.FullName);
    }

    static bool Touches(MethodDefinition m, HashSet<string> missing)
    {
        if (IsMissing(m.ReturnType, missing) || m.Parameters.Any(p => IsMissing(p.ParameterType, missing))) return true;
        MethodBody body = m.Body;
        if (body.Variables.Any(v => IsMissing(v.VariableType, missing))) return true;
        if (body.ExceptionHandlers.Any(h => h.CatchType != null && IsMissing(h.CatchType, missing))) return true;
        return body.Instructions.Any(i => i.Operand switch
        {
            TypeReference tr => IsMissing(tr, missing),
            MethodReference mr => IsMissing(mr.DeclaringType, missing) || IsMissing(mr.ReturnType, missing)
                                  || mr.Parameters.Any(p => IsMissing(p.ParameterType, missing)),
            FieldReference fr => IsMissing(fr.DeclaringType, missing) || IsMissing(fr.FieldType, missing),
            _ => false,
        });
    }

    // ---- 몸통 바꾸기 ---------------------------------------------------------------------------

    static void Stub(MethodDefinition m, TypeDefinition owner, MethodReference unsupported, TypeSystem ts, Action<string> log)
    {
        // 생성자는 부모 생성자 호출을 남겨야 한다 (원래 몸통의 첫 번째 인자 없는 .ctor 호출을 재사용)
        MethodReference baseCtor = null;
        if (m.IsConstructor && !m.IsStatic)
        {
            baseCtor = m.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == ".ctor" && mr.Parameters.Count == 0 && mr.HasThis)
                .Select(i => (MethodReference)i.Operand)
                .FirstOrDefault();
        }

        MethodBody body = m.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        body.InitLocals = true;
        ILProcessor il = body.GetILProcessor();

        if (baseCtor != null) { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, baseCtor); }

        il.Emit(OpCodes.Ldstr, owner.Name + "." + m.Name);
        il.Emit(OpCodes.Call, unsupported);
        EmitDefaultReturn(il, body, m.ReturnType, ts);
        log("unsupported hook: stubbed " + owner.FullName + "::" + m.Name);
    }

    static void EmitDefaultReturn(ILProcessor il, MethodBody body, TypeReference rt, TypeSystem ts)
    {
        switch (rt.MetadataType)
        {
            case MetadataType.Void: break;
            case MetadataType.Boolean: case MetadataType.Char:
            case MetadataType.SByte: case MetadataType.Byte:
            case MetadataType.Int16: case MetadataType.UInt16:
            case MetadataType.Int32: case MetadataType.UInt32:
                il.Emit(OpCodes.Ldc_I4_0); break;
            case MetadataType.Int64: case MetadataType.UInt64: il.Emit(OpCodes.Ldc_I8, 0L); break;
            case MetadataType.Single: il.Emit(OpCodes.Ldc_R4, 0f); break;
            case MetadataType.Double: il.Emit(OpCodes.Ldc_R8, 0d); break;
            case MetadataType.IntPtr: case MetadataType.UIntPtr:
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Conv_I); break;
            case MetadataType.String: case MetadataType.Object: case MetadataType.Class:
            case MetadataType.Array:
                il.Emit(OpCodes.Ldnull); break;
            default:
                if (rt.IsValueType || rt.IsGenericParameter || rt is GenericInstanceType)
                {
                    // 구조체 · 제네릭: default(T)
                    var tmp = new VariableDefinition(rt);
                    body.Variables.Add(tmp);
                    il.Emit(OpCodes.Ldloca, tmp);
                    il.Emit(OpCodes.Initobj, rt);
                    il.Emit(OpCodes.Ldloc, tmp);
                }
                else il.Emit(OpCodes.Ldnull);
                break;
        }
        il.Emit(OpCodes.Ret);
    }
}
