using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.DataFlow;

/// <summary>
/// Represents a decomposed address expression <c>Base + Index * Scale + Offset</c> for field, vtable,
/// array element and static metadata-usage recovery.
/// </summary>
public readonly record struct AddressExpression(IrValue? Base, long Offset, IrValue? Index, int Scale)
{
    /// <summary>Returns whether this address resolves to an exact constant displacement with no runtime base or index.</summary>
    public bool IsConstant => Base is null && Index is null;
}

/// <summary>Decomposes pointer SSA values and memory accesses into base object, scaled element index and byte displacement.</summary>
public static class AddressAnalysis
{
    /// <summary>Decomposes an integer pointer value across constant additions, subtractions and element shifts/multiplies.</summary>
    public static AddressExpression DecomposePointer(
        IrValue pointer,
        DefUseIndex defUse,
        Func<IrValue, ulong?> tryGetConstant = null,
        Func<IrValue, IrValue, bool> isUnscaledIndex = null
    )
    {
        ArgumentNullException.ThrowIfNull(defUse);
        if (pointer.Type is not (IrType.Int32 or IrType.Int64))
            return new(pointer, 0, null, 0);
        return DecomposeCore(pointer, defUse, tryGetConstant, isUnscaledIndex, depth: 0);
    }

    /// <summary>Decomposes a linear-memory load or store address including its unsigned <see cref="IrMemoryAccess.Offset"/>.</summary>
    public static AddressExpression DecomposeMemoryAccess(
        IrMemoryAccess access,
        IrValue pointer,
        DefUseIndex defUse,
        Func<IrValue, ulong?> tryGetConstant = null,
        Func<IrValue, IrValue, bool> isUnscaledIndex = null
    )
    {
        ArgumentNullException.ThrowIfNull(defUse);
        if (ResolveConstant(pointer, defUse, tryGetConstant) is { } constPtr)
        {
            var rawPtr = pointer.Type == IrType.Int32 ? (uint)constPtr : constPtr;
            return new(null, unchecked((long)(rawPtr + access.Offset)), null, 0);
        }

        var expr = DecomposeCore(pointer, defUse, tryGetConstant, isUnscaledIndex, depth: 0);
        return expr with { Offset = unchecked(expr.Offset + access.Offset) };
    }

    private static AddressExpression DecomposeCore(
        IrValue value,
        DefUseIndex defUse,
        Func<IrValue, ulong?> tryGetConstant,
        Func<IrValue, IrValue, bool> isUnscaledIndex,
        int depth
    )
    {
        if (ResolveConstant(value, defUse, tryGetConstant) is { } constant)
            return new(null, IrSemantics.SignExtendToInt64(constant, value.Type), null, 0);

        if (depth >= 8 || !defUse.IsDefined(value))
            return new(value, 0, null, 0);

        var def = defUse.GetDefinition(value);
        if (def.Instruction is not IrNumeric numeric)
            return new(value, 0, null, 0);

        switch (numeric.Operation)
        {
            case IrNumericOperation.Add:
            {
                var leftVal = numeric.Inputs[0];
                var rightVal = numeric.Inputs[1];
                if (ResolveConstant(rightVal, defUse, tryGetConstant) is { } rightConst)
                {
                    var inner = DecomposeCore(leftVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                    return inner with { Offset = unchecked(inner.Offset + IrSemantics.SignExtendToInt64(rightConst, rightVal.Type)) };
                }
                if (ResolveConstant(leftVal, defUse, tryGetConstant) is { } leftConst)
                {
                    var inner = DecomposeCore(rightVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                    return inner with { Offset = unchecked(inner.Offset + IrSemantics.SignExtendToInt64(leftConst, leftVal.Type)) };
                }
                if (TryExtractScaledIndex(rightVal, defUse, tryGetConstant, out var rightIdx, out var rightScale))
                {
                    var baseExpr = DecomposeCore(leftVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                    if (baseExpr.Index is null)
                        return baseExpr with { Index = rightIdx, Scale = rightScale };
                }
                if (TryExtractScaledIndex(leftVal, defUse, tryGetConstant, out var leftIdx, out var leftScale))
                {
                    var baseExpr = DecomposeCore(rightVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                    if (baseExpr.Index is null)
                        return baseExpr with { Index = leftIdx, Scale = leftScale };
                }
                // Wasm has no multiply/shift for byte-array indexing, and unrolled loops
                // pre-add per-lane displacements to scaled or unscaled indices.
                var left = DecomposeCore(leftVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                var right = DecomposeCore(rightVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                if (left.Index is null && right is { Base: null, Index: not null })
                {
                    return left with { Offset = unchecked(left.Offset + right.Offset), Index = right.Index, Scale = right.Scale };
                }
                if (right.Index is null && left is { Base: null, Index: not null })
                {
                    return right with { Offset = unchecked(right.Offset + left.Offset), Index = left.Index, Scale = left.Scale };
                }
                if (isUnscaledIndex is not null)
                {
                    if (left is { Base: { } leftBase, Index: null } && isUnscaledIndex(leftBase, rightVal))
                        return left with { Index = rightVal, Scale = 1 };
                    if (right is { Base: { } rightBase, Index: null } && isUnscaledIndex(rightBase, leftVal))
                        return right with { Index = leftVal, Scale = 1 };
                }
                break;
            }

            case IrNumericOperation.Subtract:
            {
                var leftVal = numeric.Inputs[0];
                var rightVal = numeric.Inputs[1];
                if (ResolveConstant(rightVal, defUse, tryGetConstant) is { } rightConst)
                {
                    var inner = DecomposeCore(leftVal, defUse, tryGetConstant, isUnscaledIndex, depth + 1);
                    return inner with { Offset = unchecked(inner.Offset - IrSemantics.SignExtendToInt64(rightConst, rightVal.Type)) };
                }
                break;
            }
        }

        if (TryExtractScaledIndex(value, defUse, tryGetConstant, out var standaloneIndex, out var standaloneScale))
            return new(null, 0, standaloneIndex, standaloneScale);

        return new(value, 0, null, 0);
    }

    private static bool TryExtractScaledIndex(
        IrValue candidate,
        DefUseIndex defUse,
        Func<IrValue, ulong?> tryGetConstant,
        out IrValue index,
        out int scale
    )
    {
        index = default;
        scale = 0;
        if (!defUse.IsDefined(candidate) || defUse.GetDefinition(candidate).Instruction is not IrNumeric numeric)
            return false;

        if (numeric.Operation == IrNumericOperation.ShiftLeft && ResolveConstant(numeric.Inputs[1], defUse, tryGetConstant) is { } shiftBits)
        {
            var mask = candidate.Type == IrType.Int32 ? 31UL : 63UL;
            var shift = (int)(shiftBits & mask);
            if (shift < 31)
            {
                index = numeric.Inputs[0];
                scale = 1 << shift;
                return true;
            }
        }
        else if (numeric.Operation == IrNumericOperation.Multiply)
        {
            if (ResolveConstant(numeric.Inputs[1], defUse, tryGetConstant) is { } mulRight && IsPositiveScale(mulRight, candidate.Type, out scale))
            {
                index = numeric.Inputs[0];
                return true;
            }
            if (ResolveConstant(numeric.Inputs[0], defUse, tryGetConstant) is { } mulLeft && IsPositiveScale(mulLeft, candidate.Type, out scale))
            {
                index = numeric.Inputs[1];
                return true;
            }
        }
        return false;
    }

    private static bool IsPositiveScale(ulong rawBits, IrType type, out int scale)
    {
        var signed = IrSemantics.SignExtendToInt64(rawBits, type);
        if (signed is > 0 and <= int.MaxValue)
        {
            scale = (int)signed;
            return true;
        }
        scale = 0;
        return false;
    }

    private static ulong? ResolveConstant(IrValue value, DefUseIndex defUse, Func<IrValue, ulong?> tryGetConstant)
    {
        if (tryGetConstant?.Invoke(value) is { } fromOracle)
            return IrSemantics.MaskBits(fromOracle, value.Type);
        if (defUse.IsDefined(value) && defUse.GetDefinition(value).Instruction is IrConstant constant)
            return IrSemantics.MaskBits(constant.Bits, value.Type);
        return null;
    }
}
