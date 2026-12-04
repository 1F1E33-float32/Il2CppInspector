using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis;

/// <summary>Architecture-independent operand, result and side-effect queries over intermediate instructions and terminators.</summary>
public static class IrSemantics
{
    /// <summary>Returns the bit width of a scalar or vector value type, or 0 for opaque references.</summary>
    public static int GetBitWidth(IrType type) =>
        type switch
        {
            IrType.Int32 or IrType.Float32 => 32,
            IrType.Int64 or IrType.Float64 => 64,
            IrType.Vector128 => 128,
            _ => 0,
        };

    /// <summary>Masks raw bits to the width of an integer or floating-point value type.</summary>
    public static ulong MaskBits(ulong bits, IrType type) =>
        type switch
        {
            IrType.Int32 or IrType.Float32 => bits & uint.MaxValue,
            IrType.Int64 or IrType.Float64 => bits,
            _ => 0,
        };

    /// <summary>Sign-extends a masked 32-bit value to 64 bits and leaves 64-bit values unchanged.</summary>
    public static long SignExtendToInt64(ulong bits, IrType type) =>
        type switch
        {
            IrType.Int32 => (int)(uint)bits,
            IrType.Int64 => (long)bits,
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

    /// <summary>Returns the values defined by an instruction in declaration order.</summary>
    public static ImmutableArray<IrValue> GetResults(IrInstruction instruction) =>
        instruction switch
        {
            IrConstant c => [c.Result],
            IrNumeric n => [n.Result],
            IrSelect s => [s.Result],
            IrLocalRead l => [l.Result],
            IrGlobalRead g => [g.Result],
            IrLoad l => [l.Result],
            IrDirectCall c => c.Results,
            IrIndirectCall c => c.Results,
            IrFunctionAddress f => [f.Result],
            IrIsNull n => [n.Result],
            IrStorage s => s.Results,
            IrNullConstant n => [n.Result],
            IrStringLiteral s => [s.Result],
            IrTypeToken t => [t.Result],
            IrMethodToken m => [m.Result],
            IrFieldToken f => [f.Result],
            IrSlotAddress s => [s.Result],
            IrSlotLoad s => [s.Result],
            IrFieldLoad f => [f.Result],
            IrFieldAddress f => [f.Result],
            IrStaticFieldLoad f => [f.Result],
            IrStaticFieldAddress f => [f.Result],
            IrIndirectLoad l => [l.Result],
            IrNewArray a => [a.Result],
            IrArrayLength a => [a.Result],
            IrArrayLoad a => [a.Result],
            IrArrayElementAddress a => [a.Result],
            IrPointerOffset p => [p.Result],
            IrNewObject o => [o.Result],
            IrNewDelegate d => [d.Result],
            IrBox b => [b.Result],
            IrUnbox u => [u.Result],
            IrTypeCheck t => [t.Result],
            IrManagedCall c => c.Result is { } r ? [r] : [],
            IrUnresolvedInstruction u => u.Results,
            _ => [],
        };

    /// <summary>Returns the input values consumed by an instruction.</summary>
    public static ImmutableArray<IrValue> GetOperands(IrInstruction instruction) =>
        instruction switch
        {
            IrNumeric n => n.Inputs,
            IrSelect s => [s.Condition, s.WhenTrue, s.WhenFalse],
            IrLocalWrite l => [l.Value],
            IrGlobalWrite g => [g.Value],
            IrLoad l => [l.Pointer],
            IrStore s => [s.Pointer, s.Value],
            IrDirectCall c => c.Arguments,
            IrIndirectCall c => [.. c.Arguments, c.Slot],
            IrIsNull n => [n.Reference],
            IrStorage s => s.Arguments,
            IrSlotStore s => [s.Value],
            IrInitValue i => [i.TargetAddress],
            IrMemoryFill f => [f.TargetAddress, f.ByteValue, f.ByteCount],
            IrMemoryCopy c => [c.TargetAddress, c.SourceAddress, c.ByteCount],
            IrFieldLoad f => [f.Instance],
            IrFieldStore f => [f.Instance, f.Value],
            IrFieldAddress f => [f.Instance],
            IrStaticFieldStore f => [f.Value],
            IrIndirectLoad l => [l.AddressOperand],
            IrIndirectStore s => [s.AddressOperand, s.Value],
            IrNewArray a => a.Lengths,
            IrArrayLength a => [a.Array],
            IrArrayLoad a => [a.Array, a.Index],
            IrArrayStore a => [a.Array, a.Index, a.Value],
            IrArrayElementAddress a => [a.Array, a.Index],
            IrPointerOffset p => [p.Pointer, p.Offset],
            IrNewObject o => o.Arguments,
            IrNewDelegate d => [d.TargetObject],
            IrBox b => [b.Value],
            IrUnbox u => [u.Object],
            IrTypeCheck t => [t.Object],
            IrManagedCall c => c.Receiver is { } recv ? [recv, .. c.Arguments] : c.Arguments,
            IrUnresolvedInstruction u => u.Operands,
            _ => [],
        };

    /// <summary>Returns the outgoing control-flow edges of a terminator in execution slot order.</summary>
    public static ImmutableArray<IrEdge> GetEdges(IrTerminator terminator) =>
        terminator switch
        {
            IrBranch b => [b.Edge],
            IrConditionalBranch b => [b.WhenTrue, b.WhenFalse],
            IrSwitch s => [.. s.Cases, s.Default],
            IrUnresolvedTerminator u => GetEdges(u.OriginalTerminator),
            _ => [],
        };

    /// <summary>Returns the non-edge values directly consumed by a terminator (branch condition, switch selector, return or thrown values).</summary>
    public static ImmutableArray<IrValue> GetDirectTerminatorOperands(IrTerminator terminator) =>
        terminator switch
        {
            IrConditionalBranch b => [b.Condition],
            IrSwitch s => [s.Selector],
            IrReturn r => r.Values,
            IrThrow t => [t.Exception],
            IrUnresolvedTerminator u => GetDirectTerminatorOperands(u.OriginalTerminator),
            _ => [],
        };

    /// <summary>Rewrites the result values defined by an instruction using the supplied value mapping.</summary>
    public static IrInstruction RewriteResults(IrInstruction instruction, Func<IrValue, IrValue> map) =>
        instruction switch
        {
            IrConstant c => c with { Result = map(c.Result) },
            IrNumeric n => n with { Result = map(n.Result) },
            IrSelect s => s with { Result = map(s.Result) },
            IrLocalRead l => l with { Result = map(l.Result) },
            IrGlobalRead g => g with { Result = map(g.Result) },
            IrLoad l => l with { Result = map(l.Result) },
            IrDirectCall c => c with { Results = MapArray(c.Results, map) },
            IrIndirectCall c => c with { Results = MapArray(c.Results, map) },
            IrFunctionAddress f => f with { Result = map(f.Result) },
            IrIsNull n => n with { Result = map(n.Result) },
            IrStorage s => s with { Results = MapArray(s.Results, map) },
            IrNullConstant n => n with { Result = map(n.Result) },
            IrStringLiteral s => s with { Result = map(s.Result) },
            IrTypeToken t => t with { Result = map(t.Result) },
            IrMethodToken m => m with { Result = map(m.Result) },
            IrFieldToken f => f with { Result = map(f.Result) },
            IrSlotAddress s => s with { Result = map(s.Result) },
            IrSlotLoad s => s with { Result = map(s.Result) },
            IrFieldLoad f => f with { Result = map(f.Result) },
            IrFieldAddress f => f with { Result = map(f.Result) },
            IrStaticFieldLoad f => f with { Result = map(f.Result) },
            IrStaticFieldAddress f => f with { Result = map(f.Result) },
            IrIndirectLoad l => l with { Result = map(l.Result) },
            IrNewArray a => a with { Result = map(a.Result) },
            IrArrayLength a => a with { Result = map(a.Result) },
            IrArrayLoad a => a with { Result = map(a.Result) },
            IrArrayElementAddress a => a with { Result = map(a.Result) },
            IrPointerOffset p => p with { Result = map(p.Result) },
            IrNewObject o => o with { Result = map(o.Result) },
            IrNewDelegate d => d with { Result = map(d.Result) },
            IrBox b => b with { Result = map(b.Result) },
            IrUnbox u => u with { Result = map(u.Result) },
            IrTypeCheck t => t with { Result = map(t.Result) },
            IrManagedCall { Result: { } r } c => c with { Result = map(r) },
            IrUnresolvedInstruction u => u with
            {
                OriginalInstruction = RewriteResults(u.OriginalInstruction, map),
                Results = MapArray(u.Results, map),
            },
            _ => instruction,
        };

    /// <summary>Rewrites an instruction's input operands using the supplied value mapping.</summary>
    public static IrInstruction RewriteOperands(IrInstruction instruction, Func<IrValue, IrValue> map) =>
        instruction switch
        {
            IrNumeric n => n with { Inputs = MapArray(n.Inputs, map) },
            IrSelect s => s with { Condition = map(s.Condition), WhenTrue = map(s.WhenTrue), WhenFalse = map(s.WhenFalse) },
            IrLocalWrite l => l with { Value = map(l.Value) },
            IrGlobalWrite g => g with { Value = map(g.Value) },
            IrLoad l => l with { Pointer = map(l.Pointer) },
            IrStore s => s with { Pointer = map(s.Pointer), Value = map(s.Value) },
            IrDirectCall c => c with { Arguments = MapArray(c.Arguments, map) },
            IrIndirectCall c => c with { Slot = map(c.Slot), Arguments = MapArray(c.Arguments, map) },
            IrIsNull n => n with { Reference = map(n.Reference) },
            IrStorage s => s with { Arguments = MapArray(s.Arguments, map) },
            IrSlotStore s => s with { Value = map(s.Value) },
            IrInitValue i => i with { TargetAddress = map(i.TargetAddress) },
            IrMemoryFill f => f with { TargetAddress = map(f.TargetAddress), ByteValue = map(f.ByteValue), ByteCount = map(f.ByteCount) },
            IrMemoryCopy c => c with { TargetAddress = map(c.TargetAddress), SourceAddress = map(c.SourceAddress), ByteCount = map(c.ByteCount) },
            IrFieldLoad f => f with { Instance = map(f.Instance) },
            IrFieldStore f => f with { Instance = map(f.Instance), Value = map(f.Value) },
            IrFieldAddress f => f with { Instance = map(f.Instance) },
            IrStaticFieldStore f => f with { Value = map(f.Value) },
            IrIndirectLoad l => l with { AddressOperand = map(l.AddressOperand) },
            IrIndirectStore s => s with { AddressOperand = map(s.AddressOperand), Value = map(s.Value) },
            IrNewArray a => a with { Lengths = MapArray(a.Lengths, map) },
            IrArrayLength a => a with { Array = map(a.Array) },
            IrArrayLoad a => a with { Array = map(a.Array), Index = map(a.Index) },
            IrArrayStore a => a with { Array = map(a.Array), Index = map(a.Index), Value = map(a.Value) },
            IrArrayElementAddress a => a with { Array = map(a.Array), Index = map(a.Index) },
            IrPointerOffset p => p with { Pointer = map(p.Pointer), Offset = map(p.Offset) },
            IrNewObject o => o with { Arguments = MapArray(o.Arguments, map) },
            IrNewDelegate d => d with { TargetObject = map(d.TargetObject) },
            IrBox b => b with { Value = map(b.Value) },
            IrUnbox u => u with { Object = map(u.Object) },
            IrTypeCheck t => t with { Object = map(t.Object) },
            IrManagedCall c => c with { Receiver = c.Receiver is { } recv ? map(recv) : null, Arguments = MapArray(c.Arguments, map) },
            IrUnresolvedInstruction u => u with
            {
                OriginalInstruction = RewriteOperands(u.OriginalInstruction, map),
                Operands = MapArray(u.Operands, map),
            },
            _ => instruction,
        };

    /// <summary>Rewrites a terminator's direct operands and outgoing edge arguments using the supplied value mapping.</summary>
    public static IrTerminator RewriteTerminator(IrTerminator terminator, Func<IrValue, IrValue> map) =>
        terminator switch
        {
            IrBranch b => b with { Edge = RewriteEdge(b.Edge, map) },
            IrConditionalBranch b => b with
            {
                Condition = map(b.Condition),
                WhenTrue = RewriteEdge(b.WhenTrue, map),
                WhenFalse = RewriteEdge(b.WhenFalse, map),
            },
            IrSwitch s => s with
            {
                Selector = map(s.Selector),
                Cases = [.. s.Cases.Select(e => RewriteEdge(e, map))],
                Default = RewriteEdge(s.Default, map),
            },
            IrReturn r => r with { Values = MapArray(r.Values, map) },
            IrThrow t => t with { Exception = map(t.Exception) },
            IrUnresolvedTerminator u => u with { OriginalTerminator = RewriteTerminator(u.OriginalTerminator, map) },
            _ => terminator,
        };

    /// <summary>Returns whether an instruction mutates locals, globals, linear memory, tables, managed fields/arrays or external state.</summary>
    public static bool HasSideEffects(IrInstruction instruction) =>
        instruction switch
        {
            IrLocalWrite
            or IrGlobalWrite
            or IrStore
            or IrDirectCall
            or IrIndirectCall
            or IrSlotStore
            or IrInitValue
            or IrMemoryFill
            or IrMemoryCopy
            or IrFieldStore
            or IrStaticFieldStore
            or IrIndirectStore
            or IrArrayStore
            or IrRuntimeClassInit
            or IrManagedCall
            or IrUnresolvedInstruction => true,
            IrNewObject { Constructor: not null } => true,
            IrStorage { Operation: not (IrStorageOperation.MemorySize or IrStorageOperation.TableSize or IrStorageOperation.TableGet) } => true,
            _ => false,
        };

    /// <summary>Returns whether executing an instruction can trap or throw, optionally consulting known constant values.</summary>
    public static bool MayTrap(IrInstruction instruction, Func<IrValue, ulong?> tryGetConstant = null) =>
        instruction switch
        {
            IrLoad
            or IrStore
            or IrDirectCall
            or IrIndirectCall
            or IrInitValue
            or IrMemoryFill
            or IrMemoryCopy
            or IrFieldLoad
            or IrFieldStore
            or IrStaticFieldLoad
            or IrStaticFieldStore
            or IrStaticFieldAddress
            or IrIndirectLoad
            or IrIndirectStore
            or IrNewArray
            or IrArrayLength
            or IrArrayLoad
            or IrArrayStore
            or IrArrayElementAddress
            or IrNewObject
            or IrNewDelegate
            or IrBox
            or IrUnbox
            or IrRuntimeClassInit
            or IrManagedCall
            or IrUnresolvedInstruction => true,
            IrTypeCheck { Kind: IrTypeCheckKind.CastClass } => true,
            IrStorage
            {
                Operation: IrStorageOperation.MemoryInit
                    or IrStorageOperation.MemoryCopy
                    or IrStorageOperation.MemoryFill
                    or IrStorageOperation.TableGet
                    or IrStorageOperation.TableSet
                    or IrStorageOperation.TableInit
                    or IrStorageOperation.TableCopy
                    or IrStorageOperation.TableFill,
            } => true,
            IrNumeric n => NumericMayTrap(n, tryGetConstant),
            _ => false,
        };

    /// <summary>Returns whether an instruction can be deleted when none of its results are used.</summary>
    public static bool IsRemovableWhenUnused(IrInstruction instruction, Func<IrValue, ulong?> tryGetConstant = null) =>
        !HasSideEffects(instruction) && !MayTrap(instruction, tryGetConstant);

    /// <summary>Returns whether an instruction computes a deterministic value solely from its SSA inputs without reading mutable storage or trapping.</summary>
    public static bool IsPureExpression(IrInstruction instruction, Func<IrValue, ulong?> tryGetConstant = null) =>
        instruction switch
        {
            IrConstant
            or IrSelect
            or IrFunctionAddress
            or IrIsNull
            or IrNullConstant
            or IrStringLiteral
            or IrTypeToken
            or IrMethodToken
            or IrFieldToken
            or IrSlotAddress
            or IrFieldAddress
            or IrPointerOffset => true,
            IrTypeCheck { Kind: IrTypeCheckKind.IsInst } => true,
            IrNumeric n => !NumericMayTrap(n, tryGetConstant),
            _ => false,
        };

    /// <summary>Checks whether a trapping floating-point truncation produces an in-range integer without trapping.</summary>
    public static bool CanTruncateFloatWithoutTrap(bool signed, IrType inputType, IrType resultType, ulong inputBits)
    {
        if (inputType == IrType.Float32)
        {
            var value = BitConverter.UInt32BitsToSingle((uint)inputBits);
            if (!float.IsFinite(value))
                return false;
            var truncated = MathF.Truncate(value);
            return (signed, resultType) switch
            {
                (true, IrType.Int32) => (double)truncated >= int.MinValue && (double)truncated <= int.MaxValue,
                (false, IrType.Int32) => truncated >= 0f && (double)truncated <= uint.MaxValue,
                (true, IrType.Int64) => truncated >= -9223372036854775808f && truncated < 9223372036854775808f,
                (false, IrType.Int64) => truncated >= 0f && truncated < 18446744073709551616f,
                _ => false,
            };
        }
        if (inputType == IrType.Float64)
        {
            var value = BitConverter.UInt64BitsToDouble(inputBits);
            if (!double.IsFinite(value))
                return false;
            var truncated = Math.Truncate(value);
            return (signed, resultType) switch
            {
                (true, IrType.Int32) => truncated >= int.MinValue && truncated <= int.MaxValue,
                (false, IrType.Int32) => truncated >= 0.0 && truncated <= uint.MaxValue,
                (true, IrType.Int64) => truncated >= -9223372036854775808.0 && truncated < 9223372036854775808.0,
                (false, IrType.Int64) => truncated >= 0.0 && truncated < 18446744073709551616.0,
                _ => false,
            };
        }
        return false;
    }

    private static bool NumericMayTrap(IrNumeric numeric, Func<IrValue, ulong?> tryGetConstant)
    {
        switch (numeric.Operation)
        {
            case IrNumericOperation.DivideUnsigned:
            case IrNumericOperation.RemainderUnsigned:
            case IrNumericOperation.RemainderSigned:
                return tryGetConstant?.Invoke(numeric.Inputs[1]) is not { } divisor || MaskBits(divisor, numeric.Inputs[1].Type) == 0;
            case IrNumericOperation.DivideSigned:
                if (tryGetConstant?.Invoke(numeric.Inputs[1]) is not { } signedDivisor)
                    return true;
                var type = numeric.Inputs[1].Type;
                var maskedDivisor = MaskBits(signedDivisor, type);
                if (maskedDivisor == 0)
                    return true;
                var minusOne = type == IrType.Int32 ? uint.MaxValue : ulong.MaxValue;
                if (maskedDivisor != minusOne)
                    return false;
                var minSigned = type == IrType.Int32 ? 0x80000000UL : 0x8000000000000000UL;
                return tryGetConstant.Invoke(numeric.Inputs[0]) is not { } dividend || MaskBits(dividend, type) == minSigned;
            case IrNumericOperation.TruncateSigned:
            case IrNumericOperation.TruncateUnsigned:
                return tryGetConstant?.Invoke(numeric.Inputs[0]) is not { } floatBits
                    || !CanTruncateFloatWithoutTrap(
                        numeric.Operation == IrNumericOperation.TruncateSigned,
                        numeric.Inputs[0].Type,
                        numeric.Result.Type,
                        floatBits
                    );
            default:
                return false;
        }
    }

    /// <summary>Adds every SSA value id read by instructions, terminators or branch edge arguments in <paramref name="body"/> to <paramref name="used"/>.</summary>
    public static void CollectUsedValueIds(IrMethodBody body, HashSet<int> used)
    {
        foreach (var block in body.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                foreach (var op in GetOperands(inst))
                    used.Add(op.Id);
            }
            foreach (var op in GetDirectTerminatorOperands(block.Terminator))
                used.Add(op.Id);
            foreach (var edge in GetEdges(block.Terminator))
            {
                foreach (var arg in edge.Arguments)
                    used.Add(arg.Id);
            }
        }
    }

    private static IrEdge RewriteEdge(IrEdge edge, Func<IrValue, IrValue> map) =>
        edge.Arguments.IsEmpty ? edge : edge with { Arguments = MapArray(edge.Arguments, map) };

    private static ImmutableArray<IrValue> MapArray(ImmutableArray<IrValue> values, Func<IrValue, IrValue> map)
    {
        if (values.IsEmpty)
            return values;
        ImmutableArray<IrValue>.Builder builder = null;
        for (var i = 0; i < values.Length; i++)
        {
            var mapped = map(values[i]);
            if (mapped != values[i] && builder is null)
            {
                builder = ImmutableArray.CreateBuilder<IrValue>(values.Length);
                for (var j = 0; j < i; j++)
                    builder.Add(values[j]);
            }
            builder?.Add(mapped);
        }
        return builder is null ? values : builder.MoveToImmutable();
    }
}
