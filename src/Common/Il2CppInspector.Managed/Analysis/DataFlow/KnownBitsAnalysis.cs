using System.Numerics;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.DataFlow;

/// <summary>Tracks per-bit 0 and 1 knowledge for a 32-bit or 64-bit integer SSA value.</summary>
public readonly record struct KnownBits(int BitWidth, ulong KnownZero, ulong KnownOne)
{
    /// <summary>Returns the bitmask covering all valid bit positions of this width (`0` for non-integers).</summary>
    public ulong WidthMask =>
        BitWidth == 32 ? uint.MaxValue
        : BitWidth == 64 ? ulong.MaxValue
        : 0;

    /// <summary>Returns whether every bit is known (`(KnownZero | KnownOne) == WidthMask`).</summary>
    public bool IsConstant => BitWidth is 32 or 64 && (KnownZero | KnownOne) == WidthMask;

    /// <summary>Returns whether all bits above bit 0 are guaranteed to be zero (value is in `{0, 1}`).</summary>
    public bool IsBoolean => BitWidth is 32 or 64 && (KnownZero & (WidthMask & ~1UL)) == (WidthMask & ~1UL);

    /// <summary>Returns whether the sign bit is guaranteed to be zero (`>= 0` when interpreted as signed).</summary>
    public bool IsNonNegativeSigned => BitWidth is 32 or 64 && (KnownZero & (1UL << (BitWidth - 1))) != 0;

    /// <summary>Returns the maximum possible unsigned value permitted by <see cref="KnownZero"/>.</summary>
    public ulong MaxUnsignedValue => WidthMask & ~KnownZero;

    /// <summary>Creates an unknown bit vector of the specified integer width.</summary>
    public static KnownBits Unknown(int bitWidth) => new(bitWidth, 0, 0);

    /// <summary>Creates an exact constant bit vector of the specified integer width.</summary>
    public static KnownBits FromConstant(int bitWidth, ulong bits)
    {
        var mask = bitWidth == 32 ? uint.MaxValue : ulong.MaxValue;
        var masked = bits & mask;
        return new(bitWidth, ~masked & mask, masked);
    }
}

/// <summary>
/// Fixed-point reverse-post-order bit-level data-flow analysis computing guaranteed zero and one bits
/// for integer SSA values across comparisons, masks, shifts, zero-extending loads and phi joins.
/// </summary>
public sealed class KnownBitsAnalysis
{
    private readonly KnownBits[] _bitsByValueId;
    private readonly bool[] _initialized;

    private KnownBitsAnalysis(ControlFlowGraph cfg, SparseConstantPropagation sccp, CancellationToken cancellationToken)
    {
        var count = cfg.Body.ValueCount;
        _bitsByValueId = new KnownBits[count];
        _initialized = new bool[count];

        void SetInitial(IrValue value, KnownBits bits)
        {
            _bitsByValueId[value.Id] = bits;
            _initialized[value.Id] = true;
        }

        // Entry parameters have no known bits.
        foreach (var param in cfg.EntryBlock.Parameters)
        {
            if (IsInteger(param.Type, out var width))
                SetInitial(param, KnownBits.Unknown(width));
        }

        var changed = true;
        var iterations = 0;
        while (changed && iterations++ < 16)
        {
            cancellationToken.ThrowIfCancellationRequested();
            changed = false;

            foreach (var blockId in cfg.ReversePostOrder)
            {
                if (sccp is not null && !sccp.IsBlockExecutable(blockId))
                    continue;
                var block = cfg.GetBlock(blockId);

                if (blockId != cfg.EntryBlock.Id && !block.Parameters.IsEmpty)
                {
                    var incoming = cfg.GetIncomingEdges(blockId);
                    for (var p = 0; p < block.Parameters.Length; p++)
                    {
                        var param = block.Parameters[p];
                        if (!IsInteger(param.Type, out var width))
                            continue;
                        var hasAny = false;
                        ulong zero = width == 32 ? uint.MaxValue : ulong.MaxValue;
                        ulong one = zero;
                        foreach (var edge in incoming)
                        {
                            if (sccp is not null && !sccp.IsEdgeExecutable(edge))
                                continue;
                            var arg = edge.Edge.Arguments[p];
                            if (!_initialized[arg.Id])
                                continue;
                            hasAny = true;
                            var argBits = _bitsByValueId[arg.Id];
                            zero &= argBits.KnownZero;
                            one &= argBits.KnownOne;
                        }
                        if (hasAny)
                        {
                            if (iterations >= 4 && _initialized[param.Id])
                            {
                                var prev = _bitsByValueId[param.Id];
                                if ((zero & prev.KnownZero) != prev.KnownZero || (one & prev.KnownOne) != prev.KnownOne)
                                {
                                    var trailingZeros = BitOperations.TrailingZeroCount(~zero);
                                    var widthMask = width == 32 ? uint.MaxValue : ulong.MaxValue;
                                    zero =
                                        trailingZeros == 0 ? 0UL
                                        : trailingZeros >= width ? widthMask
                                        : (1UL << trailingZeros) - 1;
                                    one = 0;
                                }
                            }
                            changed |= Update(param, new(width, zero, one));
                        }
                    }
                }

                foreach (var instruction in block.Instructions)
                    changed |= EvaluateInstruction(instruction, sccp);
            }
        }

        if (changed)
        {
            Array.Clear(_bitsByValueId);
            Array.Clear(_initialized);
            foreach (var blockId in cfg.ReversePostOrder)
            {
                if (sccp is not null && !sccp.IsBlockExecutable(blockId))
                    continue;
                var block = cfg.GetBlock(blockId);
                foreach (var param in block.Parameters)
                {
                    if (IsInteger(param.Type, out var width))
                    {
                        SetInitial(
                            param,
                            sccp is not null && sccp.TryGetConstant(param, out var c) ? KnownBits.FromConstant(width, c) : KnownBits.Unknown(width)
                        );
                    }
                }
                foreach (var instruction in block.Instructions)
                    _ = EvaluateInstruction(instruction, sccp);
            }
        }
    }

    /// <summary>Computes known zero and one bitmasks for all integer values in a control-flow graph.</summary>
    public static KnownBitsAnalysis Analyze(
        ControlFlowGraph cfg,
        SparseConstantPropagation sccp = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new(cfg, sccp, cancellationToken);
    }

    /// <summary>Returns the computed known-bits lattice value for an integer <see cref="IrValue"/>.</summary>
    public KnownBits GetKnownBits(IrValue value)
    {
        if (!IsInteger(value.Type, out var width))
            return default;
        return (uint)value.Id < (uint)_bitsByValueId.Length && _initialized[value.Id] ? _bitsByValueId[value.Id] : KnownBits.Unknown(width);
    }

    /// <summary>Returns whether an <see cref="IrValue"/> is proven to hold only `0` or `1`.</summary>
    public bool IsBoolean(IrValue value) => GetKnownBits(value).IsBoolean;

    private bool EvaluateInstruction(IrInstruction instruction, SparseConstantPropagation sccp)
    {
        var results = IrSemantics.GetResults(instruction);
        if (results.IsEmpty)
            return false;

        if (results.Length > 1)
        {
            var anyChanged = false;
            foreach (var r in results)
            {
                if (IsInteger(r.Type, out var w))
                    anyChanged |= Update(r, KnownBits.Unknown(w));
            }
            return anyChanged;
        }

        var result = results[0];
        if (!IsInteger(result.Type, out var width))
            return false;

        if (sccp is not null && sccp.TryGetConstant(result, out var sccpConst))
            return Update(result, KnownBits.FromConstant(width, sccpConst));

        var mask = width == 32 ? uint.MaxValue : ulong.MaxValue;
        KnownBits computed = instruction switch
        {
            IrConstant c => KnownBits.FromConstant(width, c.Bits),
            IrIsNull => new(32, uint.MaxValue & ~1UL, 0),
            IrLoad { Access: { SignExtend: false, Width: var byteWidth } } when byteWidth * 8 < width => new(
                width,
                mask & ~((1UL << (byteWidth * 8)) - 1),
                0
            ),
            IrSelect s => MeetPair(width, GetKnownBits(s.WhenTrue), GetKnownBits(s.WhenFalse)),
            IrNumeric n => ComputeNumericKnownBits(n, width, mask),
            _ => KnownBits.Unknown(width),
        };
        return Update(result, computed);
    }

    private KnownBits ComputeNumericKnownBits(IrNumeric numeric, int width, ulong mask)
    {
        switch (numeric.Operation)
        {
            case IrNumericOperation.EqualZero:
            case IrNumericOperation.Equal:
            case IrNumericOperation.NotEqual:
            case IrNumericOperation.LessSigned:
            case IrNumericOperation.LessUnsigned:
            case IrNumericOperation.LessFloat:
            case IrNumericOperation.GreaterSigned:
            case IrNumericOperation.GreaterUnsigned:
            case IrNumericOperation.GreaterFloat:
            case IrNumericOperation.LessOrEqualSigned:
            case IrNumericOperation.LessOrEqualUnsigned:
            case IrNumericOperation.LessOrEqualFloat:
            case IrNumericOperation.GreaterOrEqualSigned:
            case IrNumericOperation.GreaterOrEqualUnsigned:
            case IrNumericOperation.GreaterOrEqualFloat:
                return new(32, uint.MaxValue & ~1UL, 0);

            case IrNumericOperation.Add:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                var aMax = ~a.KnownZero & mask;
                var aMin = a.KnownOne & aMax;
                var bMax = ~b.KnownZero & mask;
                var bMin = b.KnownOne & bMax;
                var carryMin = (unchecked(aMin + bMin) ^ aMin ^ bMin) & mask;
                var carryMax = (unchecked(aMax + bMax) ^ aMax ^ bMax) & mask;
                var unknown = (~(a.KnownZero | a.KnownOne) | ~(b.KnownZero | b.KnownOne) | (carryMax ^ carryMin)) & mask;
                var known = ~unknown & mask;
                var sum = unchecked(aMin + bMin) & mask;
                return new(width, ~sum & known, sum & known);
            }
            case IrNumericOperation.And:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                return new(width, (a.KnownZero | b.KnownZero) & mask, (a.KnownOne & b.KnownOne) & mask);
            }
            case IrNumericOperation.Or:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                return new(width, (a.KnownZero & b.KnownZero) & mask, (a.KnownOne | b.KnownOne) & mask);
            }
            case IrNumericOperation.Xor:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                return new(
                    width,
                    ((a.KnownZero & b.KnownZero) | (a.KnownOne & b.KnownOne)) & mask,
                    ((a.KnownZero & b.KnownOne) | (a.KnownOne & b.KnownZero)) & mask
                );
            }
            case IrNumericOperation.ShiftLeft:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                if (!b.IsConstant)
                    return KnownBits.Unknown(width);
                var shift = (int)(b.KnownOne & (uint)(width - 1));
                var lowZeros = shift == 0 ? 0UL : (1UL << shift) - 1;
                return new(width, ((a.KnownZero << shift) | lowZeros) & mask, (a.KnownOne << shift) & mask);
            }
            case IrNumericOperation.ShiftRightUnsigned:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                if (!b.IsConstant)
                    return KnownBits.Unknown(width);
                var shift = (int)(b.KnownOne & (uint)(width - 1));
                var highZeros = shift == 0 ? 0UL : mask & ~(mask >> shift);
                return new(width, ((a.KnownZero >> shift) | highZeros) & mask, (a.KnownOne >> shift) & mask);
            }
            case IrNumericOperation.ShiftRightSigned:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                var b = GetKnownBits(numeric.Inputs[1]);
                if (!b.IsConstant)
                    return KnownBits.Unknown(width);
                var shift = (int)(b.KnownOne & (uint)(width - 1));
                var signBit = 1UL << (width - 1);
                var spread = shift == 0 ? 0UL : mask & ~(mask >> shift);
                var zero = (a.KnownZero >> shift) | ((a.KnownZero & signBit) != 0 ? spread : 0UL);
                var one = (a.KnownOne >> shift) | ((a.KnownOne & signBit) != 0 ? spread : 0UL);
                return new(width, zero & mask, one & mask);
            }
            case IrNumericOperation.ExtendUnsigned:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                return new(64, (a.KnownZero & uint.MaxValue) | 0xFFFFFFFF00000000UL, a.KnownOne & uint.MaxValue);
            }
            case IrNumericOperation.ExtendSigned:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                const ulong signBit = 0x80000000UL;
                const ulong upper = 0xFFFFFFFF00000000UL;
                var zero = (a.KnownZero & uint.MaxValue) | ((a.KnownZero & signBit) != 0 ? upper : 0UL);
                var one = (a.KnownOne & uint.MaxValue) | ((a.KnownOne & signBit) != 0 ? upper : 0UL);
                return new(64, zero, one);
            }
            case IrNumericOperation.Wrap:
            {
                var a = GetKnownBits(numeric.Inputs[0]);
                return new(32, a.KnownZero & uint.MaxValue, a.KnownOne & uint.MaxValue);
            }
            case IrNumericOperation.SignExtend8:
                return PropagateSignExtend(GetKnownBits(numeric.Inputs[0]), 8, width, mask);
            case IrNumericOperation.SignExtend16:
                return PropagateSignExtend(GetKnownBits(numeric.Inputs[0]), 16, width, mask);
            case IrNumericOperation.SignExtend32:
                return PropagateSignExtend(GetKnownBits(numeric.Inputs[0]), 32, width, mask);
            default:
                return KnownBits.Unknown(width);
        }
    }

    private static KnownBits PropagateSignExtend(KnownBits input, int fromBits, int width, ulong mask)
    {
        var lowMask = (1UL << fromBits) - 1;
        var signMask = 1UL << (fromBits - 1);
        var highMask = mask & ~lowMask;
        var zero = (input.KnownZero & lowMask) | ((input.KnownZero & signMask) != 0 ? highMask : 0UL);
        var one = (input.KnownOne & lowMask) | ((input.KnownOne & signMask) != 0 ? highMask : 0UL);
        return new(width, zero, one);
    }

    private static KnownBits MeetPair(int width, KnownBits left, KnownBits right) =>
        new(width, left.KnownZero & right.KnownZero, left.KnownOne & right.KnownOne);

    private bool Update(IrValue value, KnownBits next)
    {
        if (_initialized[value.Id] && _bitsByValueId[value.Id] == next)
            return false;
        _bitsByValueId[value.Id] = next;
        _initialized[value.Id] = true;
        return true;
    }

    private static bool IsInteger(IrType type, out int bitWidth)
    {
        switch (type)
        {
            case IrType.Int32:
                bitWidth = 32;
                return true;
            case IrType.Int64:
                bitWidth = 64;
                return true;
            default:
                bitWidth = 0;
                return false;
        }
    }
}
