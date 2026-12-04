using System.Buffers;
using System.Collections.Immutable;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Il2CppInspector.Outputs;

namespace Il2CppInspector.Managed.Emission;

/// <summary>Validates CIL instruction operands, branch targets, exception-region boundaries, returns and evaluation-stack consistency.</summary>
public static class CilBodyValidator
{
    internal enum StackSlotKind
    {
        I4,
        I8,
        NativeInt,
        Float,
        Object,
        Null,
        ByRef,
        ValueType,
        GenericParam,
    }

    internal readonly record struct StackSlot(StackSlotKind Kind, TypeSig Type = null)
    {
        public static StackSlot I4 => new(StackSlotKind.I4);
        public static StackSlot I8 => new(StackSlotKind.I8);
        public static StackSlot NativeInt => new(StackSlotKind.NativeInt);
        public static StackSlot Float => new(StackSlotKind.Float);
        public static StackSlot Object => new(StackSlotKind.Object);
        public static StackSlot Null => new(StackSlotKind.Null);
        public static StackSlot ByRef => new(StackSlotKind.ByRef);
    }

    [ThreadStatic]
    private static ValidatorWorkspace s_threadWorkspace;

    private sealed class ValidatorWorkspace
    {
        public readonly Dictionary<Instruction, int> IndexByInstruction = new(128);
        public readonly HashSet<Local> LocalSet = new(32);
        public readonly HashSet<Parameter> ParamSet = new(16);
        public readonly HashSet<int> RegionBoundaries = new(8);
        public readonly Queue<int> Worklist = new(64);
        public readonly List<StackSlot> Stack = new(16);
        public bool InUse;

        public void Reset()
        {
            IndexByInstruction.Clear();
            LocalSet.Clear();
            ParamSet.Clear();
            RegionBoundaries.Clear();
            Worklist.Clear();
            Stack.Clear();
        }
    }

    private static ValidatorWorkspace RentWorkspace()
    {
        var ws = s_threadWorkspace ??= new();
        if (ws.InUse)
            return new();
        ws.InUse = true;
        return ws;
    }

    private static void ReturnWorkspace(ValidatorWorkspace ws)
    {
        ws.Reset();
        if (ReferenceEquals(ws, s_threadWorkspace))
            ws.InUse = false;
    }

    /// <summary>Verifies <paramref name="body"/> against <paramref name="method"/> and updates <see cref="CilBody.MaxStack"/> when valid.</summary>
    public static bool Validate(MethodDef method, CilBody body, IAssemblyModuleResolver resolver, out ImmutableArray<EmissionDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(method);
        var errors = ImmutableArray.CreateBuilder<EmissionDiagnostic>();

        if (body is null || body.Instructions.Count == 0)
        {
            errors.Add(new(0, $"Method '{method.FullName}' has an empty CIL body."));
            diagnostics = errors.ToImmutable();
            return false;
        }

        var instructions = body.Instructions;
        var count = instructions.Count;
        var workspace = RentWorkspace();
        var inStates = ArrayPool<ImmutableArray<StackSlot>>.Shared.Rent(count);
        var visited = ArrayPool<bool>.Shared.Rent(count);
        Array.Clear(inStates, 0, count);
        Array.Clear(visited, 0, count);

        try
        {
            var indexByInstruction = workspace.IndexByInstruction;
            for (var i = 0; i < count; i++)
            {
                var inst = instructions[i];
                if (inst is null || inst.OpCode is null)
                {
                    errors.Add(new((ulong)i, $"Instruction #{i} in '{method.FullName}' is null."));
                    diagnostics = errors.ToImmutable();
                    return false;
                }
                indexByInstruction[inst] = i;
            }

            var localSet = workspace.LocalSet;
            foreach (var v in body.Variables)
                localSet.Add(v);

            var paramSet = workspace.ParamSet;
            foreach (var p in method.Parameters)
                paramSet.Add(p);

            if (!ValidateExceptionHandlers(method, body, indexByInstruction, workspace.RegionBoundaries, errors))
            {
                diagnostics = errors.ToImmutable();
                return false;
            }

            var worklist = workspace.Worklist;

            bool TryMergeState(int targetIndex, ImmutableArray<StackSlot> incoming, int sourceIndex)
            {
                if ((uint)targetIndex >= (uint)count)
                {
                    errors.Add(new((ulong)sourceIndex, $"Branch from #{sourceIndex} targets out-of-range instruction #{targetIndex}."));
                    return false;
                }

                if (!visited[targetIndex])
                {
                    visited[targetIndex] = true;
                    inStates[targetIndex] = incoming;
                    worklist.Enqueue(targetIndex);
                    return true;
                }

                var existing = inStates[targetIndex];
                if (existing.Length != incoming.Length)
                {
                    errors.Add(
                        new(
                            (ulong)sourceIndex,
                            $"Evaluation-stack height mismatch at instruction #{targetIndex} in '{method.FullName}': expected {existing.Length}, incoming {incoming.Length} from #{sourceIndex}."
                        )
                    );
                    return false;
                }

                var changed = false;
                var merged = ImmutableArray.CreateBuilder<StackSlot>(existing.Length);
                for (var s = 0; s < existing.Length; s++)
                {
                    if (!TryJoinSlots(existing[s], incoming[s], out var joined))
                    {
                        errors.Add(
                            new(
                                (ulong)sourceIndex,
                                $"Evaluation-stack type mismatch at instruction #{targetIndex} slot {s} in '{method.FullName}': '{existing[s].Kind}' vs '{incoming[s].Kind}'."
                            )
                        );
                        return false;
                    }
                    if (joined != existing[s])
                        changed = true;
                    merged.Add(joined);
                }

                if (changed)
                {
                    inStates[targetIndex] = merged.MoveToImmutable();
                    worklist.Enqueue(targetIndex);
                }
                return true;
            }

            _ = TryMergeState(0, [], 0);
            foreach (var eh in body.ExceptionHandlers)
            {
                var tryIdx = indexByInstruction[eh.TryStart];
                if (!TryMergeState(tryIdx, [], tryIdx))
                {
                    diagnostics = errors.ToImmutable();
                    return false;
                }

                var handlerIdx = indexByInstruction[eh.HandlerStart];
                var handlerEntryStack = eh.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter
                    ? ImmutableArray.Create(StackSlot.Object)
                    : ImmutableArray<StackSlot>.Empty;
                if (!TryMergeState(handlerIdx, handlerEntryStack, handlerIdx))
                {
                    diagnostics = errors.ToImmutable();
                    return false;
                }

                if (eh.HandlerType == ExceptionHandlerType.Filter && eh.FilterStart is not null)
                {
                    var filterIdx = indexByInstruction[eh.FilterStart];
                    if (!TryMergeState(filterIdx, [StackSlot.Object], filterIdx))
                    {
                        diagnostics = errors.ToImmutable();
                        return false;
                    }
                }
            }

            var maxStack = 0;
            var returnSig = method.ReturnType.RemovePinnedAndModifiers();
            var returnsVoid = returnSig.ElementType == ElementType.Void;
            var stack = workspace.Stack;

            bool Pop(out StackSlot slot)
            {
                if (stack.Count == 0)
                {
                    slot = default;
                    return false;
                }
                slot = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return true;
            }

            void Push(StackSlot slot)
            {
                stack.Add(slot);
                if (stack.Count > maxStack)
                    maxStack = stack.Count;
            }

            while (worklist.Count > 0)
            {
                var idx = worklist.Dequeue();
                var inst = instructions[idx];
                stack.Clear();
                foreach (var item in inStates[idx])
                    stack.Add(item);
                maxStack = Math.Max(maxStack, stack.Count);

                bool PopAtCurrent(out StackSlot slot)
                {
                    if (!Pop(out slot))
                    {
                        errors.Add(new((ulong)idx, $"Evaluation-stack underflow at #{idx} ({inst.OpCode}) in '{method.FullName}'."));
                        return false;
                    }
                    return true;
                }

                if (
                    !StepInstruction(
                        method,
                        body,
                        resolver,
                        instructions,
                        idx,
                        indexByInstruction,
                        localSet,
                        paramSet,
                        returnsVoid,
                        returnSig,
                        stack,
                        PopAtCurrent,
                        Push,
                        TryMergeState,
                        errors
                    )
                )
                {
                    diagnostics = errors.ToImmutable();
                    return false;
                }
            }

            body.MaxStack = (ushort)Math.Min(ushort.MaxValue, Math.Max(maxStack, 8));
            if (maxStack > 8)
                body.KeepOldMaxStack = true;

            diagnostics = [];
            return true;
        }
        finally
        {
            Array.Clear(inStates, 0, count);
            ArrayPool<ImmutableArray<StackSlot>>.Shared.Return(inStates);
            ArrayPool<bool>.Shared.Return(visited);
            ReturnWorkspace(workspace);
        }
    }

    internal static StackSlot ClassifyTypeSig(TypeSig sig, IAssemblyModuleResolver resolver)
    {
        sig = sig?.RemovePinnedAndModifiers();
        if (sig is null)
            return StackSlot.Object;

        switch (sig.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.Char:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.I4:
            case ElementType.U4:
                return StackSlot.I4;

            case ElementType.I8:
            case ElementType.U8:
                return StackSlot.I8;

            case ElementType.I:
            case ElementType.U:
            case ElementType.Ptr:
            case ElementType.FnPtr:
                return StackSlot.NativeInt;

            case ElementType.R4:
            case ElementType.R8:
                return StackSlot.Float;

            case ElementType.ByRef:
                return StackSlot.ByRef;

            case ElementType.String:
            case ElementType.Object:
            case ElementType.Class:
            case ElementType.SZArray:
            case ElementType.Array:
                return StackSlot.Object;

            case ElementType.ValueType:
                var vt = (ValueTypeSig)sig;
                var enumUnderlying = resolver?.TryGetEnumUnderlyingTypeSig(vt.TypeDefOrRef) ?? TryGetStandaloneEnumUnderlying(vt.TypeDefOrRef);
                return enumUnderlying is not null ? ClassifyTypeSig(enumUnderlying, resolver) : new(StackSlotKind.ValueType, sig);

            case ElementType.GenericInst:
                var gi = (GenericInstSig)sig;
                if (gi.GenericType is ValueTypeSig gvt)
                {
                    var giEnumUnderlying =
                        resolver?.TryGetEnumUnderlyingTypeSig(gvt.TypeDefOrRef) ?? TryGetStandaloneEnumUnderlying(gvt.TypeDefOrRef);
                    return giEnumUnderlying is not null ? ClassifyTypeSig(giEnumUnderlying, resolver) : new(StackSlotKind.ValueType, sig);
                }
                return StackSlot.Object;

            case ElementType.Var:
            case ElementType.MVar:
                return new(StackSlotKind.GenericParam, sig);

            default:
                return StackSlot.Object;
        }
    }

    internal static bool IsCompatibleWithTarget(StackSlot actual, TypeSig expectedSig, IAssemblyModuleResolver resolver)
    {
        var expected = ClassifyTypeSig(expectedSig, resolver);
        if (actual.Kind == expected.Kind)
        {
            if (expected.Kind is StackSlotKind.ValueType or StackSlotKind.GenericParam)
                return TypesEqual(actual.Type, expected.Type);
            return true;
        }
        if (actual.Kind == StackSlotKind.Null && expected.Kind == StackSlotKind.Object)
            return true;
        if (actual.Kind == StackSlotKind.NativeInt && expected.Kind == StackSlotKind.ByRef)
            return true;
        return false;
    }

    private static bool TypesEqual(TypeSig a, TypeSig b)
    {
        a = a?.RemovePinnedAndModifiers();
        b = b?.RemovePinnedAndModifiers();
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;
        return new SigComparer().Equals(a, b) || a.FullName == b.FullName;
    }

    private static bool TryJoinSlots(StackSlot a, StackSlot b, out StackSlot joined)
    {
        if (a.Kind == b.Kind)
        {
            if (a.Kind is StackSlotKind.ValueType or StackSlotKind.GenericParam)
            {
                if (TypesEqual(a.Type, b.Type))
                {
                    joined = a;
                    return true;
                }
                joined = default;
                return false;
            }
            joined = a;
            return true;
        }

        if ((a.Kind == StackSlotKind.Null && b.Kind == StackSlotKind.Object) || (a.Kind == StackSlotKind.Object && b.Kind == StackSlotKind.Null))
        {
            joined = StackSlot.Object;
            return true;
        }

        if (
            (a.Kind == StackSlotKind.ByRef && b.Kind == StackSlotKind.NativeInt)
            || (a.Kind == StackSlotKind.NativeInt && b.Kind == StackSlotKind.ByRef)
        )
        {
            joined = StackSlot.NativeInt;
            return true;
        }

        joined = default;
        return false;
    }

    private static bool ValidateExceptionHandlers(
        MethodDef method,
        CilBody body,
        Dictionary<Instruction, int> indexByInstruction,
        HashSet<int> regionBoundaries,
        ImmutableArray<EmissionDiagnostic>.Builder errors
    )
    {
        var count = body.Instructions.Count;
        regionBoundaries.Clear();
        foreach (var eh in body.ExceptionHandlers)
        {
            if (eh.TryStart is null || !indexByInstruction.TryGetValue(eh.TryStart, out var tryStart))
            {
                errors.Add(new(0, $"Exception handler in '{method.FullName}' has an invalid TryStart."));
                return false;
            }
            var tryEnd = eh.TryEnd is null ? count : (indexByInstruction.TryGetValue(eh.TryEnd, out var te) ? te : -1);
            if (tryEnd <= tryStart)
            {
                errors.Add(new((ulong)tryStart, $"Exception handler in '{method.FullName}' has invalid TryEnd ({tryEnd} <= {tryStart})."));
                return false;
            }

            if (eh.HandlerStart is null || !indexByInstruction.TryGetValue(eh.HandlerStart, out var handlerStart))
            {
                errors.Add(new((ulong)tryStart, $"Exception handler in '{method.FullName}' has an invalid HandlerStart."));
                return false;
            }
            var handlerEnd = eh.HandlerEnd is null ? count : (indexByInstruction.TryGetValue(eh.HandlerEnd, out var he) ? he : -1);
            if (handlerEnd <= handlerStart || tryEnd > handlerStart)
            {
                errors.Add(new((ulong)handlerStart, $"Exception handler in '{method.FullName}' has overlapping or inverted try/handler bounds."));
                return false;
            }

            if (eh.HandlerType == ExceptionHandlerType.Catch && eh.CatchType is null)
            {
                errors.Add(new((ulong)handlerStart, $"Catch handler in '{method.FullName}' is missing CatchType."));
                return false;
            }

            if (eh.HandlerType == ExceptionHandlerType.Filter)
            {
                if (eh.FilterStart is null || !indexByInstruction.TryGetValue(eh.FilterStart, out var filterStart))
                {
                    errors.Add(new((ulong)handlerStart, $"Filter handler in '{method.FullName}' has an invalid FilterStart."));
                    return false;
                }
                if (filterStart < tryEnd || filterStart >= handlerStart)
                {
                    errors.Add(new((ulong)filterStart, $"Filter region in '{method.FullName}' must lie between TryEnd and HandlerStart."));
                    return false;
                }
                regionBoundaries.Add(filterStart);
            }

            regionBoundaries.Add(tryEnd);
            regionBoundaries.Add(handlerStart);
            regionBoundaries.Add(handlerEnd);
        }

        // Protected try/filter/handler blocks must not fall off their region end without an explicit control transfer.
        foreach (var boundary in regionBoundaries)
        {
            if (boundary <= 0 || boundary > count)
                continue;
            var prev = body.Instructions[boundary - 1].OpCode.FlowControl;
            if (prev is FlowControl.Next or FlowControl.Call or FlowControl.Cond_Branch or FlowControl.Break or FlowControl.Meta)
            {
                errors.Add(
                    new((ulong)(boundary - 1), $"Instruction #{boundary - 1} in '{method.FullName}' falls through an exception-region boundary.")
                );
                return false;
            }
        }

        return true;
    }

    private delegate bool PopDelegate(out StackSlot slot);
    private delegate bool MergeDelegate(int targetIndex, ImmutableArray<StackSlot> incoming, int sourceIndex);

    private static bool StepInstruction(
        MethodDef method,
        CilBody body,
        IAssemblyModuleResolver resolver,
        IList<Instruction> instructions,
        int idx,
        Dictionary<Instruction, int> indexByInstruction,
        HashSet<Local> localSet,
        HashSet<Parameter> paramSet,
        bool returnsVoid,
        TypeSig returnSig,
        List<StackSlot> stack,
        PopDelegate pop,
        Action<StackSlot> push,
        MergeDelegate merge,
        ImmutableArray<EmissionDiagnostic>.Builder errors
    )
    {
        var inst = instructions[idx];
        var code = inst.OpCode.Code;

        bool Fail(string message)
        {
            errors.Add(new((ulong)idx, $"Instruction #{idx} ({inst.OpCode}) in '{method.FullName}': {message}"));
            return false;
        }

        bool ResolveBranchTarget(object operand, out int targetIdx)
        {
            if (operand is Instruction target && indexByInstruction.TryGetValue(target, out targetIdx))
                return true;
            targetIdx = -1;
            return Fail("branch operand does not reference an instruction in the method body.");
        }

        bool AdvanceNext()
        {
            if (idx + 1 >= instructions.Count)
                return Fail("execution falls off the end of the method body.");
            return merge(idx + 1, [.. stack], idx);
        }

        switch (code)
        {
            case Code.Nop:
            case Code.Break:
            case Code.Volatile:
            case Code.Readonly:
                return AdvanceNext();

            case Code.Unaligned:
                return inst.Operand is byte or sbyte ? AdvanceNext() : Fail("unaligned. prefix requires a byte alignment operand.");

            case Code.Constrained:
                if (inst.Operand is not ITypeDefOrRef)
                    return Fail("constrained. prefix requires an ITypeDefOrRef operand.");
                if (idx + 1 >= instructions.Count || instructions[idx + 1].OpCode.Code != Code.Callvirt)
                    return Fail("constrained. prefix must immediately precede callvirt.");
                return AdvanceNext();

            case Code.Tailcall:
                if (
                    idx + 2 >= instructions.Count
                    || instructions[idx + 1].OpCode.Code is not (Code.Call or Code.Callvirt)
                    || instructions[idx + 2].OpCode.Code != Code.Ret
                )
                {
                    return Fail("tail. prefix must immediately precede call/callvirt followed by ret.");
                }
                return AdvanceNext();

            case Code.Dup:
                if (!pop(out var dupVal))
                    return false;
                push(dupVal);
                push(dupVal);
                return AdvanceNext();

            case Code.Pop:
                return pop(out _) && AdvanceNext();

            case Code.Ldnull:
                push(StackSlot.Null);
                return AdvanceNext();

            case Code.Ldstr:
                if (inst.Operand is not string)
                    return Fail("ldstr requires a string operand.");
                push(StackSlot.Object);
                return AdvanceNext();

            case Code.Ldc_I4_M1:
            case Code.Ldc_I4_0:
            case Code.Ldc_I4_1:
            case Code.Ldc_I4_2:
            case Code.Ldc_I4_3:
            case Code.Ldc_I4_4:
            case Code.Ldc_I4_5:
            case Code.Ldc_I4_6:
            case Code.Ldc_I4_7:
            case Code.Ldc_I4_8:
                push(StackSlot.I4);
                return AdvanceNext();

            case Code.Ldc_I4_S:
                if (inst.Operand is not sbyte)
                    return Fail("ldc.i4.s requires an sbyte operand.");
                push(StackSlot.I4);
                return AdvanceNext();

            case Code.Ldc_I4:
                if (inst.Operand is not int)
                    return Fail("ldc.i4 requires an int32 operand.");
                push(StackSlot.I4);
                return AdvanceNext();

            case Code.Ldc_I8:
                if (inst.Operand is not long)
                    return Fail("ldc.i8 requires an int64 operand.");
                push(StackSlot.I8);
                return AdvanceNext();

            case Code.Ldc_R4:
                if (inst.Operand is not float)
                    return Fail("ldc.r4 requires a float32 operand.");
                push(StackSlot.Float);
                return AdvanceNext();

            case Code.Ldc_R8:
                if (inst.Operand is not double)
                    return Fail("ldc.r8 requires a float64 operand.");
                push(StackSlot.Float);
                return AdvanceNext();

            case Code.Ldarg_0:
            case Code.Ldarg_1:
            case Code.Ldarg_2:
            case Code.Ldarg_3:
            {
                var argIdx = code - Code.Ldarg_0;
                if (argIdx >= method.Parameters.Count)
                    return Fail($"argument index {argIdx} is out of range.");
                push(ClassifyTypeSig(method.Parameters[argIdx].Type, resolver));
                return AdvanceNext();
            }

            case Code.Ldarg:
            case Code.Ldarg_S:
            {
                if (inst.Operand is not Parameter p || !paramSet.Contains(p))
                    return Fail("ldarg operand does not belong to method.Parameters.");
                push(ClassifyTypeSig(p.Type, resolver));
                return AdvanceNext();
            }

            case Code.Ldarga:
            case Code.Ldarga_S:
                if (inst.Operand is not Parameter pa || !paramSet.Contains(pa))
                    return Fail("ldarga operand does not belong to method.Parameters.");
                push(StackSlot.ByRef);
                return AdvanceNext();

            case Code.Starg:
            case Code.Starg_S:
            {
                if (inst.Operand is not Parameter sp || !paramSet.Contains(sp))
                    return Fail("starg operand does not belong to method.Parameters.");
                if (!pop(out var val))
                    return false;
                if (!IsCompatibleWithTarget(val, sp.Type, resolver))
                    return Fail($"starg value '{val.Kind}' is incompatible with parameter '{sp.Type}'.");
                return AdvanceNext();
            }

            case Code.Ldloc_0:
            case Code.Ldloc_1:
            case Code.Ldloc_2:
            case Code.Ldloc_3:
            {
                var locIdx = code - Code.Ldloc_0;
                if (locIdx >= body.Variables.Count)
                    return Fail($"local index {locIdx} is out of range.");
                push(ClassifyTypeSig(body.Variables[locIdx].Type, resolver));
                return AdvanceNext();
            }

            case Code.Ldloc:
            case Code.Ldloc_S:
            {
                if (inst.Operand is not Local loc || !localSet.Contains(loc))
                    return Fail("ldloc operand does not belong to body.Variables.");
                push(ClassifyTypeSig(loc.Type, resolver));
                return AdvanceNext();
            }

            case Code.Ldloca:
            case Code.Ldloca_S:
                if (inst.Operand is not Local loca || !localSet.Contains(loca))
                    return Fail("ldloca operand does not belong to body.Variables.");
                push(StackSlot.ByRef);
                return AdvanceNext();

            case Code.Stloc_0:
            case Code.Stloc_1:
            case Code.Stloc_2:
            case Code.Stloc_3:
            {
                var locIdx = code - Code.Stloc_0;
                if (locIdx >= body.Variables.Count)
                    return Fail($"local index {locIdx} is out of range.");
                if (!pop(out var val))
                    return false;
                if (!IsCompatibleWithTarget(val, body.Variables[locIdx].Type, resolver))
                    return Fail($"stloc.{locIdx} value '{val.Kind}' is incompatible with local '{body.Variables[locIdx].Type}'.");
                return AdvanceNext();
            }

            case Code.Stloc:
            case Code.Stloc_S:
            {
                if (inst.Operand is not Local sloc || !localSet.Contains(sloc))
                    return Fail("stloc operand does not belong to body.Variables.");
                if (!pop(out var val))
                    return false;
                if (!IsCompatibleWithTarget(val, sloc.Type, resolver))
                    return Fail($"stloc value '{val.Kind}' is incompatible with local '{sloc.Type}'.");
                return AdvanceNext();
            }

            case Code.Add:
            case Code.Add_Ovf:
            case Code.Add_Ovf_Un:
            case Code.Sub:
            case Code.Sub_Ovf:
            case Code.Sub_Ovf_Un:
            case Code.Mul:
            case Code.Mul_Ovf:
            case Code.Mul_Ovf_Un:
            case Code.Div:
            case Code.Div_Un:
            case Code.Rem:
            case Code.Rem_Un:
            {
                if (!pop(out var rhs) || !pop(out var lhs))
                    return false;
                if (!TryBinaryNumericResult(code, lhs, rhs, out var binRes))
                    return Fail($"incompatible operands '{lhs.Kind}' and '{rhs.Kind}' for arithmetic opcode.");
                push(binRes);
                return AdvanceNext();
            }

            case Code.And:
            case Code.Or:
            case Code.Xor:
            {
                if (!pop(out var rhs) || !pop(out var lhs))
                    return false;
                if (!TryBitwiseResult(lhs, rhs, out var bitRes))
                    return Fail($"incompatible operands '{lhs.Kind}' and '{rhs.Kind}' for bitwise opcode.");
                push(bitRes);
                return AdvanceNext();
            }

            case Code.Shl:
            case Code.Shr:
            case Code.Shr_Un:
            {
                if (!pop(out var shiftAmt) || !pop(out var value))
                    return false;
                if (
                    value.Kind is not (StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.NativeInt)
                    || shiftAmt.Kind is not (StackSlotKind.I4 or StackSlotKind.NativeInt)
                )
                {
                    return Fail($"invalid shift operand types value='{value.Kind}', count='{shiftAmt.Kind}'.");
                }
                push(value);
                return AdvanceNext();
            }

            case Code.Neg:
            {
                if (!pop(out var val))
                    return false;
                if (val.Kind is not (StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.NativeInt or StackSlotKind.Float))
                    return Fail($"neg requires a numeric operand, got '{val.Kind}'.");
                push(val);
                return AdvanceNext();
            }

            case Code.Not:
            {
                if (!pop(out var val))
                    return false;
                if (val.Kind is not (StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.NativeInt))
                    return Fail($"not requires an integer operand, got '{val.Kind}'.");
                push(val);
                return AdvanceNext();
            }

            case Code.Conv_I1:
            case Code.Conv_U1:
            case Code.Conv_I2:
            case Code.Conv_U2:
            case Code.Conv_I4:
            case Code.Conv_U4:
            case Code.Conv_Ovf_I1:
            case Code.Conv_Ovf_U1:
            case Code.Conv_Ovf_I2:
            case Code.Conv_Ovf_U2:
            case Code.Conv_Ovf_I4:
            case Code.Conv_Ovf_U4:
            case Code.Conv_Ovf_I1_Un:
            case Code.Conv_Ovf_U1_Un:
            case Code.Conv_Ovf_I2_Un:
            case Code.Conv_Ovf_U2_Un:
            case Code.Conv_Ovf_I4_Un:
            case Code.Conv_Ovf_U4_Un:
                if (!pop(out var c4) || !IsConvertibleScalar(c4))
                    return c4.Kind == default ? false : Fail($"cannot convert '{c4.Kind}' to int32.");
                push(StackSlot.I4);
                return AdvanceNext();

            case Code.Conv_I8:
            case Code.Conv_U8:
            case Code.Conv_Ovf_I8:
            case Code.Conv_Ovf_U8:
            case Code.Conv_Ovf_I8_Un:
            case Code.Conv_Ovf_U8_Un:
                if (!pop(out var c8) || !IsConvertibleScalar(c8))
                    return c8.Kind == default ? false : Fail($"cannot convert '{c8.Kind}' to int64.");
                push(StackSlot.I8);
                return AdvanceNext();

            case Code.Conv_I:
            case Code.Conv_U:
            case Code.Conv_Ovf_I:
            case Code.Conv_Ovf_U:
            case Code.Conv_Ovf_I_Un:
            case Code.Conv_Ovf_U_Un:
                if (!pop(out var ci) || (!IsConvertibleScalar(ci) && ci.Kind != StackSlotKind.ByRef))
                    return ci.Kind == default ? false : Fail($"cannot convert '{ci.Kind}' to native int.");
                push(StackSlot.NativeInt);
                return AdvanceNext();

            case Code.Conv_R4:
            case Code.Conv_R8:
            case Code.Conv_R_Un:
                if (!pop(out var cf) || !IsConvertibleScalar(cf))
                    return cf.Kind == default ? false : Fail($"cannot convert '{cf.Kind}' to float.");
                push(StackSlot.Float);
                return AdvanceNext();

            case Code.Ckfinite:
                if (!pop(out var ckf) || ckf.Kind != StackSlotKind.Float)
                    return Fail("ckfinite requires a float operand.");
                push(StackSlot.Float);
                return AdvanceNext();

            case Code.Ceq:
            case Code.Cgt:
            case Code.Cgt_Un:
            case Code.Clt:
            case Code.Clt_Un:
            {
                if (!pop(out var rhs) || !pop(out var lhs))
                    return false;
                if (!AreComparable(code, lhs, rhs))
                    return Fail($"incompatible operands '{lhs.Kind}' and '{rhs.Kind}' for comparison '{inst.OpCode}'.");
                push(StackSlot.I4);
                return AdvanceNext();
            }

            case Code.Br:
            case Code.Br_S:
                return ResolveBranchTarget(inst.Operand, out var brTarget) && merge(brTarget, [.. stack], idx);

            case Code.Leave:
            case Code.Leave_S:
                return ResolveBranchTarget(inst.Operand, out var leaveTarget) && merge(leaveTarget, [], idx);

            case Code.Brtrue:
            case Code.Brtrue_S:
            case Code.Brfalse:
            case Code.Brfalse_S:
            {
                if (!ResolveBranchTarget(inst.Operand, out var condTarget))
                    return false;
                if (!pop(out var cond))
                    return false;
                if (
                    cond.Kind
                    is not (
                        StackSlotKind.I4
                        or StackSlotKind.I8
                        or StackSlotKind.NativeInt
                        or StackSlotKind.Object
                        or StackSlotKind.Null
                        or StackSlotKind.ByRef
                    )
                )
                {
                    return Fail($"conditional branch cannot test '{cond.Kind}'.");
                }
                var snap = stack.ToImmutableArray();
                return merge(condTarget, snap, idx) && AdvanceNext();
            }

            case Code.Beq:
            case Code.Beq_S:
            case Code.Bne_Un:
            case Code.Bne_Un_S:
            case Code.Bge:
            case Code.Bge_S:
            case Code.Bge_Un:
            case Code.Bge_Un_S:
            case Code.Bgt:
            case Code.Bgt_S:
            case Code.Bgt_Un:
            case Code.Bgt_Un_S:
            case Code.Ble:
            case Code.Ble_S:
            case Code.Ble_Un:
            case Code.Ble_Un_S:
            case Code.Blt:
            case Code.Blt_S:
            case Code.Blt_Un:
            case Code.Blt_Un_S:
            {
                if (!ResolveBranchTarget(inst.Operand, out var cmpTarget))
                    return false;
                if (!pop(out var rhs) || !pop(out var lhs))
                    return false;
                var eqLike = code is Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S;
                if (!AreComparable(eqLike ? Code.Ceq : Code.Clt, lhs, rhs))
                    return Fail($"incompatible operands '{lhs.Kind}' and '{rhs.Kind}' for branch comparison.");
                var snap = stack.ToImmutableArray();
                return merge(cmpTarget, snap, idx) && AdvanceNext();
            }

            case Code.Switch:
            {
                if (inst.Operand is not Instruction[] targets)
                    return Fail("switch requires an Instruction[] operand.");
                if (!pop(out var sel))
                    return false;
                if (sel.Kind is not (StackSlotKind.I4 or StackSlotKind.NativeInt))
                    return Fail($"switch selector must be int32, got '{sel.Kind}'.");
                var snap = stack.ToImmutableArray();
                foreach (var t in targets)
                {
                    if (t is null || !indexByInstruction.TryGetValue(t, out var tIdx))
                        return Fail("switch target does not belong to body.Instructions.");
                    if (!merge(tIdx, snap, idx))
                        return false;
                }
                return AdvanceNext();
            }

            case Code.Ret:
                if (returnsVoid)
                    return stack.Count == 0 ? true : Fail($"void return requires empty stack, found {stack.Count} value(s).");
                if (stack.Count != 1)
                    return Fail($"non-void return requires exactly 1 stack value, found {stack.Count}.");
                if (!pop(out var retVal) || !IsCompatibleWithTarget(retVal, returnSig, resolver))
                    return Fail($"return value '{retVal.Kind}' is incompatible with method return type '{returnSig}'.");
                return true;

            case Code.Throw:
                if (!pop(out var exVal))
                    return false;
                if (exVal.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail($"throw requires an object reference, got '{exVal.Kind}'.");
                return true;

            case Code.Rethrow:
            case Code.Endfinally:
                return stack.Count == 0 ? true : Fail($"{inst.OpCode} requires an empty evaluation stack.");

            case Code.Endfilter:
                if (stack.Count != 1 || !pop(out var filterRes) || filterRes.Kind != StackSlotKind.I4)
                    return Fail("endfilter requires a single int32 result on the evaluation stack.");
                return true;

            case Code.Ldfld:
            case Code.Ldflda:
            case Code.Stfld:
            {
                if (inst.Operand is not IField field || field.FieldSig?.Type is null)
                    return Fail($"{inst.OpCode} requires a valid IField operand.");
                var resolvedFieldSig = ResolveMemberFieldType(field);
                if (code == Code.Stfld)
                {
                    if (!pop(out var fVal))
                        return false;
                    if (!IsCompatibleWithTarget(fVal, resolvedFieldSig, resolver))
                        return Fail($"stfld value '{fVal.Kind}' is incompatible with field '{field.FullName}' ({resolvedFieldSig}).");
                }
                if (!pop(out var recv))
                    return false;
                var allowVal = code == Code.Ldfld;
                if (
                    recv.Kind is not (StackSlotKind.Object or StackSlotKind.Null or StackSlotKind.ByRef or StackSlotKind.NativeInt)
                    && !(allowVal && recv.Kind is StackSlotKind.ValueType or StackSlotKind.GenericParam)
                )
                {
                    return Fail($"{inst.OpCode} cannot dereference receiver '{recv.Kind}'.");
                }
                if (code == Code.Ldfld)
                    push(ClassifyTypeSig(resolvedFieldSig, resolver));
                else if (code == Code.Ldflda)
                    push(StackSlot.ByRef);
                return AdvanceNext();
            }

            case Code.Ldsfld:
            case Code.Ldsflda:
            case Code.Stsfld:
            {
                if (inst.Operand is not IField sfield || sfield.FieldSig?.Type is null)
                    return Fail($"{inst.OpCode} requires a valid static IField operand.");
                var resolvedStaticSig = ResolveMemberFieldType(sfield);
                if (code == Code.Stsfld)
                {
                    if (!pop(out var sfVal))
                        return false;
                    if (!IsCompatibleWithTarget(sfVal, resolvedStaticSig, resolver))
                        return Fail($"stsfld value '{sfVal.Kind}' is incompatible with static field '{sfield.FullName}'.");
                }
                else if (code == Code.Ldsfld)
                {
                    push(ClassifyTypeSig(resolvedStaticSig, resolver));
                }
                else
                {
                    push(StackSlot.ByRef);
                }
                return AdvanceNext();
            }

            case Code.Ldind_I1:
            case Code.Ldind_U1:
            case Code.Ldind_I2:
            case Code.Ldind_U2:
            case Code.Ldind_I4:
            case Code.Ldind_U4:
                if (!pop(out var p4) || p4.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail($"{inst.OpCode} requires a pointer or byref.");
                push(StackSlot.I4);
                return AdvanceNext();

            case Code.Ldind_I8:
                if (!pop(out var p8) || p8.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("ldind.i8 requires a pointer or byref.");
                push(StackSlot.I8);
                return AdvanceNext();

            case Code.Ldind_I:
                if (!pop(out var pi) || pi.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("ldind.i requires a pointer or byref.");
                push(StackSlot.NativeInt);
                return AdvanceNext();

            case Code.Ldind_R4:
            case Code.Ldind_R8:
                if (!pop(out var pf) || pf.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail($"{inst.OpCode} requires a pointer or byref.");
                push(StackSlot.Float);
                return AdvanceNext();

            case Code.Ldind_Ref:
                if (!pop(out var pr) || pr.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("ldind.ref requires a pointer or byref.");
                push(StackSlot.Object);
                return AdvanceNext();

            case Code.Ldobj:
            {
                if (inst.Operand is not ITypeDefOrRef td)
                    return Fail("ldobj requires an ITypeDefOrRef operand.");
                if (!pop(out var ptr) || ptr.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("ldobj requires a pointer or byref.");
                push(ClassifyTypeSig(ResolveTypeTokenSig(td, method.Module, resolver), resolver));
                return AdvanceNext();
            }

            case Code.Stind_I1:
            case Code.Stind_I2:
            case Code.Stind_I4:
                if (!pop(out var sv4) || sv4.Kind != StackSlotKind.I4)
                    return Fail($"{inst.OpCode} requires an int32 value.");
                if (!pop(out var sp4) || sp4.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail($"{inst.OpCode} requires a pointer or byref.");
                return AdvanceNext();

            case Code.Stind_I8:
                if (!pop(out var sv8) || sv8.Kind != StackSlotKind.I8)
                    return Fail("stind.i8 requires an int64 value.");
                if (!pop(out var sp8) || sp8.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("stind.i8 requires a pointer or byref.");
                return AdvanceNext();

            case Code.Stind_I:
                if (!pop(out var svi) || svi.Kind != StackSlotKind.NativeInt)
                    return Fail("stind.i requires a native int value.");
                if (!pop(out var spi) || spi.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("stind.i requires a pointer or byref.");
                return AdvanceNext();

            case Code.Stind_R4:
            case Code.Stind_R8:
                if (!pop(out var svf) || svf.Kind != StackSlotKind.Float)
                    return Fail($"{inst.OpCode} requires a float value.");
                if (!pop(out var spf) || spf.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail($"{inst.OpCode} requires a pointer or byref.");
                return AdvanceNext();

            case Code.Stind_Ref:
                if (!pop(out var svr) || svr.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail("stind.ref requires an object reference value.");
                if (!pop(out var spr) || spr.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("stind.ref requires a pointer or byref.");
                return AdvanceNext();

            case Code.Stobj:
            {
                if (inst.Operand is not ITypeDefOrRef td)
                    return Fail("stobj requires an ITypeDefOrRef operand.");
                if (!pop(out var val) || !IsCompatibleWithTarget(val, ResolveTypeTokenSig(td, method.Module, resolver), resolver))
                    return Fail($"stobj value '{val.Kind}' is incompatible with '{td.FullName}'.");
                if (!pop(out var ptr) || ptr.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("stobj requires a pointer or byref.");
                return AdvanceNext();
            }

            case Code.Initobj:
                if (inst.Operand is not ITypeDefOrRef)
                    return Fail("initobj requires an ITypeDefOrRef operand.");
                if (!pop(out var initPtr) || initPtr.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("initobj requires a pointer or byref.");
                return AdvanceNext();

            case Code.Initblk:
                if (!pop(out var byteCount) || byteCount.Kind is not (StackSlotKind.I4 or StackSlotKind.NativeInt))
                    return Fail("initblk length must be int32 or native int.");
                if (!pop(out var byteValue) || byteValue.Kind != StackSlotKind.I4)
                    return Fail("initblk fill value must be int32.");
                if (!pop(out var fillPointer) || fillPointer.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                    return Fail("initblk requires a pointer or byref.");
                return AdvanceNext();

            case Code.Sizeof:
                if (inst.Operand is not ITypeDefOrRef)
                    return Fail("sizeof requires an ITypeDefOrRef operand.");
                push(StackSlot.I4);
                return AdvanceNext();

            case Code.Newarr:
                if (inst.Operand is not ITypeDefOrRef)
                    return Fail("newarr requires an ITypeDefOrRef operand.");
                if (!pop(out var arrLen) || arrLen.Kind is not (StackSlotKind.I4 or StackSlotKind.NativeInt))
                    return Fail($"newarr length must be int32 or native int, got '{arrLen.Kind}'.");
                push(StackSlot.Object);
                return AdvanceNext();

            case Code.Ldlen:
                if (!pop(out var arrRef) || arrRef.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail("ldlen requires an array object reference.");
                push(StackSlot.NativeInt);
                return AdvanceNext();

            case Code.Ldelem_I1:
            case Code.Ldelem_U1:
            case Code.Ldelem_I2:
            case Code.Ldelem_U2:
            case Code.Ldelem_I4:
            case Code.Ldelem_U4:
            case Code.Ldelem_I8:
            case Code.Ldelem_I:
            case Code.Ldelem_R4:
            case Code.Ldelem_R8:
            case Code.Ldelem_Ref:
            case Code.Ldelem:
            case Code.Ldelema:
            {
                if (code is Code.Ldelem or Code.Ldelema && inst.Operand is not ITypeDefOrRef)
                    return Fail($"{inst.OpCode} requires an ITypeDefOrRef operand.");
                if (!pop(out var elemIdx) || elemIdx.Kind is not (StackSlotKind.I4 or StackSlotKind.NativeInt))
                    return Fail($"{inst.OpCode} index must be int32 or native int.");
                if (!pop(out var elemArr) || elemArr.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail($"{inst.OpCode} requires an array reference.");
                push(
                    code switch
                    {
                        Code.Ldelem_I8 => StackSlot.I8,
                        Code.Ldelem_I => StackSlot.NativeInt,
                        Code.Ldelem_R4 or Code.Ldelem_R8 => StackSlot.Float,
                        Code.Ldelem_Ref => StackSlot.Object,
                        Code.Ldelema => StackSlot.ByRef,
                        Code.Ldelem => ClassifyTypeSig(ResolveTypeTokenSig((ITypeDefOrRef)inst.Operand, method.Module, resolver), resolver),
                        _ => StackSlot.I4,
                    }
                );
                return AdvanceNext();
            }

            case Code.Stelem_I1:
            case Code.Stelem_I2:
            case Code.Stelem_I4:
            case Code.Stelem_I8:
            case Code.Stelem_I:
            case Code.Stelem_R4:
            case Code.Stelem_R8:
            case Code.Stelem_Ref:
            case Code.Stelem:
            {
                if (code == Code.Stelem && inst.Operand is not ITypeDefOrRef)
                    return Fail("stelem requires an ITypeDefOrRef operand.");
                if (!pop(out var stVal))
                    return false;
                var valOk = code switch
                {
                    Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 => stVal.Kind == StackSlotKind.I4,
                    Code.Stelem_I8 => stVal.Kind == StackSlotKind.I8,
                    Code.Stelem_I => stVal.Kind == StackSlotKind.NativeInt,
                    Code.Stelem_R4 or Code.Stelem_R8 => stVal.Kind == StackSlotKind.Float,
                    Code.Stelem_Ref => stVal.Kind is StackSlotKind.Object or StackSlotKind.Null,
                    Code.Stelem => IsCompatibleWithTarget(stVal, ResolveTypeTokenSig((ITypeDefOrRef)inst.Operand, method.Module, resolver), resolver),
                    _ => false,
                };
                if (!valOk)
                    return Fail($"{inst.OpCode} value '{stVal.Kind}' is incompatible with element type.");
                if (!pop(out var stIdx) || stIdx.Kind is not (StackSlotKind.I4 or StackSlotKind.NativeInt))
                    return Fail($"{inst.OpCode} index must be int32 or native int.");
                if (!pop(out var stArr) || stArr.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail($"{inst.OpCode} requires an array reference.");
                return AdvanceNext();
            }

            case Code.Box:
            {
                if (inst.Operand is not ITypeDefOrRef boxType)
                    return Fail("box requires an ITypeDefOrRef operand.");
                if (!pop(out var boxVal) || !IsCompatibleWithTarget(boxVal, ResolveTypeTokenSig(boxType, method.Module, resolver), resolver))
                    return Fail($"box operand '{boxVal.Kind}' is incompatible with '{boxType.FullName}'.");
                push(StackSlot.Object);
                return AdvanceNext();
            }

            case Code.Unbox:
                if (inst.Operand is not ITypeDefOrRef)
                    return Fail("unbox requires an ITypeDefOrRef operand.");
                if (!pop(out var unboxObj) || unboxObj.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail("unbox requires an object reference.");
                push(StackSlot.ByRef);
                return AdvanceNext();

            case Code.Unbox_Any:
            {
                if (inst.Operand is not ITypeDefOrRef unboxType)
                    return Fail("unbox.any requires an ITypeDefOrRef operand.");
                if (!pop(out var uObj) || uObj.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail("unbox.any requires an object reference.");
                push(ClassifyTypeSig(ResolveTypeTokenSig(unboxType, method.Module, resolver), resolver));
                return AdvanceNext();
            }

            case Code.Isinst:
            case Code.Castclass:
                if (inst.Operand is not ITypeDefOrRef)
                    return Fail($"{inst.OpCode} requires an ITypeDefOrRef operand.");
                if (!pop(out var castObj) || castObj.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail($"{inst.OpCode} requires an object reference.");
                push(StackSlot.Object);
                return AdvanceNext();

            case Code.Ldtoken:
            {
                if (inst.Operand is ITypeDefOrRef)
                    push(MakeHandleSlot(method.Module, "RuntimeTypeHandle"));
                else if (inst.Operand is IField { IsField: true })
                    push(MakeHandleSlot(method.Module, "RuntimeFieldHandle"));
                else if (inst.Operand is IMethod { IsMethod: true })
                    push(MakeHandleSlot(method.Module, "RuntimeMethodHandle"));
                else
                    return Fail("ldtoken requires a type, field or method token.");
                return AdvanceNext();
            }

            case Code.Ldftn:
                if (inst.Operand is not IMethod { IsMethod: true })
                    return Fail("ldftn requires an IMethod operand.");
                push(StackSlot.NativeInt);
                return AdvanceNext();

            case Code.Ldvirtftn:
                if (inst.Operand is not IMethod { IsMethod: true })
                    return Fail("ldvirtftn requires an IMethod operand.");
                if (!pop(out var vftnObj) || vftnObj.Kind is not (StackSlotKind.Object or StackSlotKind.Null))
                    return Fail("ldvirtftn requires an object reference on the stack.");
                push(StackSlot.NativeInt);
                return AdvanceNext();

            case Code.Newobj:
            case Code.Call:
            case Code.Callvirt:
            {
                if (inst.Operand is not IMethod callee || callee.MethodSig is null)
                    return Fail($"{inst.OpCode} requires a valid IMethod operand.");
                var (resolvedParams, resolvedRet) = ResolveCallSignature(callee);
                for (var p = resolvedParams.Length - 1; p >= 0; p--)
                {
                    if (!pop(out var argVal))
                        return false;
                    if (!IsCompatibleWithTarget(argVal, resolvedParams[p], resolver))
                    {
                        return Fail($"argument #{p} ('{argVal.Kind}') of call to '{callee.FullName}' is incompatible with '{resolvedParams[p]}'.");
                    }
                }

                if (code == Code.Newobj)
                {
                    push(ClassifyTypeSig(ResolveTypeTokenSig(callee.DeclaringType, method.Module, resolver), resolver));
                }
                else
                {
                    if (callee.MethodSig.HasThis && !callee.MethodSig.ExplicitThis)
                    {
                        if (!pop(out var thisVal))
                            return false;
                        var constrained = idx > 0 && instructions[idx - 1].OpCode.Code == Code.Constrained;
                        if (constrained)
                        {
                            if (thisVal.Kind is not (StackSlotKind.ByRef or StackSlotKind.NativeInt))
                                return Fail("constrained. callvirt requires a byref receiver.");
                        }
                        else if (thisVal.Kind is not (StackSlotKind.Object or StackSlotKind.Null or StackSlotKind.ByRef or StackSlotKind.NativeInt))
                        {
                            return Fail($"instance call to '{callee.FullName}' cannot use receiver '{thisVal.Kind}'.");
                        }
                    }

                    var isTail = idx > 0 && instructions[idx - 1].OpCode.Code == Code.Tailcall;
                    if (isTail && stack.Count != 0)
                        return Fail("tail. call requires an empty evaluation stack beneath the call arguments.");

                    if (resolvedRet.RemovePinnedAndModifiers().ElementType != ElementType.Void)
                        push(ClassifyTypeSig(resolvedRet, resolver));
                }
                return AdvanceNext();
            }

            default:
                return Fail($"unsupported or unrecognized CIL opcode '{inst.OpCode}'.");
        }
    }

    private static StackSlot MakeHandleSlot(ModuleDef module, string handleTypeName)
    {
        var tr = new TypeRefUser(module, "System", handleTypeName, module.CorLibTypes.AssemblyRef);
        return new(StackSlotKind.ValueType, new ValueTypeSig(tr));
    }

    private static TypeSig TryGetStandaloneEnumUnderlying(ITypeDefOrRef typeToken)
    {
        if (typeToken?.ResolveTypeDef() is not { } td)
            return null;
        if (td.BaseType is not { Namespace: "System", Name.String: "Enum" })
            return null;
        return td.Fields.FirstOrDefault(static f => !f.IsStatic && !f.IsLiteral)?.FieldType;
    }

    private static TypeSig ResolveTypeTokenSig(ITypeDefOrRef typeToken, ModuleDef module, IAssemblyModuleResolver resolver)
    {
        if (typeToken is null)
            return null;
        if (resolver is not null)
            return resolver.ResolveTypeSig(typeToken);
        if (typeToken is TypeSpec ts)
            return ts.TypeSig;
        if (typeToken.DeclaringType is null && typeToken.Namespace == "System")
        {
            var prim = typeToken.Name.String switch
            {
                "Void" => module.CorLibTypes.Void,
                "Boolean" => module.CorLibTypes.Boolean,
                "Char" => module.CorLibTypes.Char,
                "SByte" => module.CorLibTypes.SByte,
                "Byte" => module.CorLibTypes.Byte,
                "Int16" => module.CorLibTypes.Int16,
                "UInt16" => module.CorLibTypes.UInt16,
                "Int32" => module.CorLibTypes.Int32,
                "UInt32" => module.CorLibTypes.UInt32,
                "Int64" => module.CorLibTypes.Int64,
                "UInt64" => module.CorLibTypes.UInt64,
                "Single" => module.CorLibTypes.Single,
                "Double" => module.CorLibTypes.Double,
                "IntPtr" => module.CorLibTypes.IntPtr,
                "UIntPtr" => module.CorLibTypes.UIntPtr,
                "String" => module.CorLibTypes.String,
                "Object" => module.CorLibTypes.Object,
                "TypedReference" => module.CorLibTypes.TypedReference,
                _ => null,
            };
            if (prim is not null)
                return prim;
            if (typeToken.Name.String is "RuntimeTypeHandle" or "RuntimeMethodHandle" or "RuntimeFieldHandle")
                return new ValueTypeSig(typeToken);
        }

        if (typeToken.ResolveTypeDef() is { } td)
        {
            var isVt =
                td.BaseType is { Namespace: "System", Name.String: "ValueType" or "Enum" }
                && !(td.Namespace.String == "System" && td.Name.String == "Enum");
            return isVt ? new ValueTypeSig(typeToken) : new ClassSig(typeToken);
        }

        return typeToken.ToTypeSig();
    }

    internal static TypeSig SubstituteGenericSig(TypeSig sig, IList<TypeSig> typeArgs, IList<TypeSig> methodArgs)
    {
        if (sig is null || (typeArgs is null && methodArgs is null))
            return sig;

        switch (sig)
        {
            case GenericVar gv:
                return typeArgs is not null && (uint)gv.Number < (uint)typeArgs.Count ? typeArgs[(int)gv.Number] : sig;

            case GenericMVar gmv:
                return methodArgs is not null && (uint)gmv.Number < (uint)methodArgs.Count ? methodArgs[(int)gmv.Number] : sig;

            case ByRefSig byRef:
                return new ByRefSig(SubstituteGenericSig(byRef.Next, typeArgs, methodArgs));

            case PtrSig ptr:
                return new PtrSig(SubstituteGenericSig(ptr.Next, typeArgs, methodArgs));

            case SZArraySig sz:
                return new SZArraySig(SubstituteGenericSig(sz.Next, typeArgs, methodArgs));

            case ArraySig md:
                return new ArraySig(SubstituteGenericSig(md.Next, typeArgs, methodArgs), md.Rank, md.Sizes, md.LowerBounds);

            case GenericInstSig gi:
                var args = new List<TypeSig>(gi.GenericArguments.Count);
                foreach (var a in gi.GenericArguments)
                    args.Add(SubstituteGenericSig(a, typeArgs, methodArgs));
                return new GenericInstSig(gi.GenericType, args);

            default:
                return sig;
        }
    }

    private static TypeSig ResolveMemberFieldType(IField field)
    {
        var raw = field.FieldSig.Type;
        if (field.DeclaringType is TypeSpec { TypeSig: GenericInstSig gi })
            return SubstituteGenericSig(raw, gi.GenericArguments, null);
        return raw;
    }

    private static (TypeSig[] Parameters, TypeSig ReturnType) ResolveCallSignature(IMethod method)
    {
        IList<TypeSig> typeArgs = null;
        IList<TypeSig> methodArgs = null;

        if (method is MethodSpec spec)
        {
            methodArgs = spec.GenericInstMethodSig?.GenericArguments;
            if (spec.Method?.DeclaringType is TypeSpec { TypeSig: GenericInstSig dgi })
                typeArgs = dgi.GenericArguments;
        }
        else if (method.DeclaringType is TypeSpec { TypeSig: GenericInstSig gi })
        {
            typeArgs = gi.GenericArguments;
        }

        var rawSig = method.MethodSig;
        if (typeArgs is null && methodArgs is null)
            return ([.. rawSig.Params], rawSig.RetType);

        var resolvedParams = new TypeSig[rawSig.Params.Count];
        for (var i = 0; i < resolvedParams.Length; i++)
            resolvedParams[i] = SubstituteGenericSig(rawSig.Params[i], typeArgs, methodArgs);
        var resolvedRet = SubstituteGenericSig(rawSig.RetType, typeArgs, methodArgs);
        return (resolvedParams, resolvedRet);
    }

    private static bool TryBinaryNumericResult(Code code, StackSlot lhs, StackSlot rhs, out StackSlot result)
    {
        if (lhs.Kind == rhs.Kind && lhs.Kind is StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.Float or StackSlotKind.NativeInt)
        {
            if (
                lhs.Kind == StackSlotKind.Float
                && code
                    is Code.Div_Un
                        or Code.Rem_Un
                        or Code.Add_Ovf
                        or Code.Add_Ovf_Un
                        or Code.Sub_Ovf
                        or Code.Sub_Ovf_Un
                        or Code.Mul_Ovf
                        or Code.Mul_Ovf_Un
            )
            {
                result = default;
                return false;
            }
            result = lhs;
            return true;
        }
        if (
            (lhs.Kind == StackSlotKind.I4 && rhs.Kind == StackSlotKind.NativeInt)
            || (lhs.Kind == StackSlotKind.NativeInt && rhs.Kind == StackSlotKind.I4)
        )
        {
            result = StackSlot.NativeInt;
            return true;
        }
        if (code is Code.Add or Code.Sub && lhs.Kind == StackSlotKind.ByRef && rhs.Kind is StackSlotKind.I4 or StackSlotKind.NativeInt)
        {
            result = StackSlot.ByRef;
            return true;
        }
        if (code == Code.Add && lhs.Kind is StackSlotKind.I4 or StackSlotKind.NativeInt && rhs.Kind == StackSlotKind.ByRef)
        {
            result = StackSlot.ByRef;
            return true;
        }
        if (code == Code.Sub && lhs.Kind == StackSlotKind.ByRef && rhs.Kind == StackSlotKind.ByRef)
        {
            result = StackSlot.NativeInt;
            return true;
        }
        result = default;
        return false;
    }

    private static bool TryBitwiseResult(StackSlot lhs, StackSlot rhs, out StackSlot result)
    {
        if (lhs.Kind == rhs.Kind && lhs.Kind is StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.NativeInt)
        {
            result = lhs;
            return true;
        }
        if (
            (lhs.Kind == StackSlotKind.I4 && rhs.Kind == StackSlotKind.NativeInt)
            || (lhs.Kind == StackSlotKind.NativeInt && rhs.Kind == StackSlotKind.I4)
        )
        {
            result = StackSlot.NativeInt;
            return true;
        }
        result = default;
        return false;
    }

    private static bool IsConvertibleScalar(StackSlot slot) =>
        slot.Kind is StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.NativeInt or StackSlotKind.Float;

    private static bool AreComparable(Code code, StackSlot lhs, StackSlot rhs)
    {
        if (
            lhs.Kind == rhs.Kind
            && lhs.Kind is StackSlotKind.I4 or StackSlotKind.I8 or StackSlotKind.Float or StackSlotKind.NativeInt or StackSlotKind.ByRef
        )
            return true;
        if (
            (lhs.Kind == StackSlotKind.I4 && rhs.Kind == StackSlotKind.NativeInt)
            || (lhs.Kind == StackSlotKind.NativeInt && rhs.Kind == StackSlotKind.I4)
        )
            return true;
        if (
            (lhs.Kind is StackSlotKind.Object or StackSlotKind.Null)
            && (rhs.Kind is StackSlotKind.Object or StackSlotKind.Null)
            && code is Code.Ceq or Code.Cgt_Un
        )
        {
            return true;
        }
        return false;
    }
}
