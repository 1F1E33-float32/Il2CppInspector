using System.Numerics;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.DataFlow;

/// <summary>
/// Evaluates constant intermediate scalar operations while preserving bit widths, signedness,
/// negative zero, NaN payload bits on bitwise operations and native trap conditions.
/// </summary>
public static class ConstantEvaluator
{
    /// <summary>Attempts to fold a numeric operation when all inputs are known constants and the operation does not trap.</summary>
    public static ulong? TryEvaluateNumeric(IrNumericOperation operation, IrType inputType, IrType resultType, ReadOnlySpan<ulong> inputs)
    {
        var a = inputs.Length > 0 ? IrSemantics.MaskBits(inputs[0], inputType) : 0;
        var b = inputs.Length > 1 ? IrSemantics.MaskBits(inputs[1], inputType) : 0;

        return inputType switch
        {
            IrType.Int32 => EvaluateInt32(operation, resultType, (uint)a, (uint)b),
            IrType.Int64 => EvaluateInt64(operation, resultType, a, b),
            IrType.Float32 => EvaluateFloat32(operation, resultType, (uint)a, (uint)b),
            IrType.Float64 => EvaluateFloat64(operation, resultType, a, b),
            _ => null,
        };
    }

    private static ulong? EvaluateInt32(IrNumericOperation op, IrType resultType, uint a, uint b) =>
        op switch
        {
            IrNumericOperation.EqualZero => a == 0 ? 1UL : 0UL,
            IrNumericOperation.Equal => a == b ? 1UL : 0UL,
            IrNumericOperation.NotEqual => a != b ? 1UL : 0UL,
            IrNumericOperation.LessSigned => (int)a < (int)b ? 1UL : 0UL,
            IrNumericOperation.LessUnsigned => a < b ? 1UL : 0UL,
            IrNumericOperation.GreaterSigned => (int)a > (int)b ? 1UL : 0UL,
            IrNumericOperation.GreaterUnsigned => a > b ? 1UL : 0UL,
            IrNumericOperation.LessOrEqualSigned => (int)a <= (int)b ? 1UL : 0UL,
            IrNumericOperation.LessOrEqualUnsigned => a <= b ? 1UL : 0UL,
            IrNumericOperation.GreaterOrEqualSigned => (int)a >= (int)b ? 1UL : 0UL,
            IrNumericOperation.GreaterOrEqualUnsigned => a >= b ? 1UL : 0UL,
            IrNumericOperation.CountLeadingZeros => (uint)BitOperations.LeadingZeroCount(a),
            IrNumericOperation.CountTrailingZeros => (uint)BitOperations.TrailingZeroCount(a),
            IrNumericOperation.PopulationCount => (uint)BitOperations.PopCount(a),
            IrNumericOperation.Add => unchecked(a + b),
            IrNumericOperation.Subtract => unchecked(a - b),
            IrNumericOperation.Multiply => unchecked(a * b),
            IrNumericOperation.DivideSigned => b == 0 || ((int)a == int.MinValue && (int)b == -1) ? null : unchecked((uint)((int)a / (int)b)),
            IrNumericOperation.DivideUnsigned => b == 0 ? null : a / b,
            IrNumericOperation.RemainderSigned => b == 0 ? null
            : (int)b == -1 ? 0UL
            : unchecked((uint)((int)a % (int)b)),
            IrNumericOperation.RemainderUnsigned => b == 0 ? null : a % b,
            IrNumericOperation.And => a & b,
            IrNumericOperation.Or => a | b,
            IrNumericOperation.Xor => a ^ b,
            IrNumericOperation.ShiftLeft => a << (int)(b & 31),
            IrNumericOperation.ShiftRightSigned => unchecked((uint)((int)a >> (int)(b & 31))),
            IrNumericOperation.ShiftRightUnsigned => a >> (int)(b & 31),
            IrNumericOperation.RotateLeft => BitOperations.RotateLeft(a, (int)(b & 31)),
            IrNumericOperation.RotateRight => BitOperations.RotateRight(a, (int)(b & 31)),
            IrNumericOperation.ExtendSigned => unchecked((ulong)(long)(int)a),
            IrNumericOperation.ExtendUnsigned => a,
            IrNumericOperation.ConvertSigned => resultType == IrType.Float32
                ? BitConverter.SingleToUInt32Bits((int)a)
                : BitConverter.DoubleToUInt64Bits((int)a),
            IrNumericOperation.ConvertUnsigned => resultType == IrType.Float32
                ? BitConverter.SingleToUInt32Bits(a)
                : BitConverter.DoubleToUInt64Bits(a),
            IrNumericOperation.Reinterpret => a,
            IrNumericOperation.SignExtend8 => unchecked((uint)(sbyte)a),
            IrNumericOperation.SignExtend16 => unchecked((uint)(short)a),
            _ => null,
        };

    private static ulong? EvaluateInt64(IrNumericOperation op, IrType resultType, ulong a, ulong b) =>
        op switch
        {
            IrNumericOperation.EqualZero => a == 0 ? 1UL : 0UL,
            IrNumericOperation.Equal => a == b ? 1UL : 0UL,
            IrNumericOperation.NotEqual => a != b ? 1UL : 0UL,
            IrNumericOperation.LessSigned => (long)a < (long)b ? 1UL : 0UL,
            IrNumericOperation.LessUnsigned => a < b ? 1UL : 0UL,
            IrNumericOperation.GreaterSigned => (long)a > (long)b ? 1UL : 0UL,
            IrNumericOperation.GreaterUnsigned => a > b ? 1UL : 0UL,
            IrNumericOperation.LessOrEqualSigned => (long)a <= (long)b ? 1UL : 0UL,
            IrNumericOperation.LessOrEqualUnsigned => a <= b ? 1UL : 0UL,
            IrNumericOperation.GreaterOrEqualSigned => (long)a >= (long)b ? 1UL : 0UL,
            IrNumericOperation.GreaterOrEqualUnsigned => a >= b ? 1UL : 0UL,
            IrNumericOperation.CountLeadingZeros => (ulong)BitOperations.LeadingZeroCount(a),
            IrNumericOperation.CountTrailingZeros => (ulong)BitOperations.TrailingZeroCount(a),
            IrNumericOperation.PopulationCount => (ulong)BitOperations.PopCount(a),
            IrNumericOperation.Add => unchecked(a + b),
            IrNumericOperation.Subtract => unchecked(a - b),
            IrNumericOperation.Multiply => unchecked(a * b),
            IrNumericOperation.DivideSigned => b == 0 || ((long)a == long.MinValue && (long)b == -1) ? null : unchecked((ulong)((long)a / (long)b)),
            IrNumericOperation.DivideUnsigned => b == 0 ? null : a / b,
            IrNumericOperation.RemainderSigned => b == 0 ? null
            : (long)b == -1 ? 0UL
            : unchecked((ulong)((long)a % (long)b)),
            IrNumericOperation.RemainderUnsigned => b == 0 ? null : a % b,
            IrNumericOperation.And => a & b,
            IrNumericOperation.Or => a | b,
            IrNumericOperation.Xor => a ^ b,
            IrNumericOperation.ShiftLeft => a << (int)(b & 63),
            IrNumericOperation.ShiftRightSigned => unchecked((ulong)((long)a >> (int)(b & 63))),
            IrNumericOperation.ShiftRightUnsigned => a >> (int)(b & 63),
            IrNumericOperation.RotateLeft => BitOperations.RotateLeft(a, (int)(b & 63)),
            IrNumericOperation.RotateRight => BitOperations.RotateRight(a, (int)(b & 63)),
            IrNumericOperation.Wrap => (uint)a,
            IrNumericOperation.ConvertSigned => resultType == IrType.Float32
                ? BitConverter.SingleToUInt32Bits((long)a)
                : BitConverter.DoubleToUInt64Bits((long)a),
            IrNumericOperation.ConvertUnsigned => resultType == IrType.Float32
                ? BitConverter.SingleToUInt32Bits(a)
                : BitConverter.DoubleToUInt64Bits(a),
            IrNumericOperation.Reinterpret => a,
            IrNumericOperation.SignExtend8 => unchecked((ulong)(long)(sbyte)a),
            IrNumericOperation.SignExtend16 => unchecked((ulong)(long)(short)a),
            IrNumericOperation.SignExtend32 => unchecked((ulong)(long)(int)a),
            _ => null,
        };

    private static ulong? EvaluateFloat32(IrNumericOperation op, IrType resultType, uint aBits, uint bBits)
    {
        switch (op)
        {
            case IrNumericOperation.Reinterpret:
                return aBits;
            case IrNumericOperation.Abs:
                return aBits & 0x7FFFFFFFU;
            case IrNumericOperation.Negate:
                return aBits ^ 0x80000000U;
            case IrNumericOperation.CopySign:
                return (aBits & 0x7FFFFFFFU) | (bBits & 0x80000000U);
        }

        var a = BitConverter.UInt32BitsToSingle(aBits);
        var b = BitConverter.UInt32BitsToSingle(bBits);
        return op switch
        {
            IrNumericOperation.Equal => a == b ? 1UL : 0UL,
            IrNumericOperation.NotEqual => a != b ? 1UL : 0UL,
            IrNumericOperation.LessFloat => a < b ? 1UL : 0UL,
            IrNumericOperation.GreaterFloat => a > b ? 1UL : 0UL,
            IrNumericOperation.LessOrEqualFloat => a <= b ? 1UL : 0UL,
            IrNumericOperation.GreaterOrEqualFloat => a >= b ? 1UL : 0UL,
            IrNumericOperation.Ceiling => CanonicalizeFloat32(MathF.Ceiling(a)),
            IrNumericOperation.Floor => CanonicalizeFloat32(MathF.Floor(a)),
            IrNumericOperation.TruncateFloat => CanonicalizeFloat32(MathF.Truncate(a)),
            IrNumericOperation.NearestEven => CanonicalizeFloat32(MathF.Round(a, MidpointRounding.ToEven)),
            IrNumericOperation.SquareRoot => CanonicalizeFloat32(MathF.Sqrt(a)),
            IrNumericOperation.Add => CanonicalizeFloat32(a + b),
            IrNumericOperation.Subtract => CanonicalizeFloat32(a - b),
            IrNumericOperation.Multiply => CanonicalizeFloat32(a * b),
            IrNumericOperation.DivideFloat => CanonicalizeFloat32(a / b),
            IrNumericOperation.Minimum => float.IsNaN(a) || float.IsNaN(b) ? 0x7FC00000UL
            : a == 0f && b == 0f ? (aBits | bBits)
            : CanonicalizeFloat32(MathF.Min(a, b)),
            IrNumericOperation.Maximum => float.IsNaN(a) || float.IsNaN(b) ? 0x7FC00000UL
            : a == 0f && b == 0f ? (aBits & bBits)
            : CanonicalizeFloat32(MathF.Max(a, b)),
            IrNumericOperation.Promote => float.IsNaN(a) ? 0x7FF8000000000000UL : BitConverter.DoubleToUInt64Bits(a),
            IrNumericOperation.TruncateSigned => IrSemantics.CanTruncateFloatWithoutTrap(true, IrType.Float32, resultType, aBits)
                ? TruncateDoubleToInt(Math.Truncate(a), signed: true, resultType)
                : null,
            IrNumericOperation.TruncateUnsigned => IrSemantics.CanTruncateFloatWithoutTrap(false, IrType.Float32, resultType, aBits)
                ? TruncateDoubleToInt(Math.Truncate(a), signed: false, resultType)
                : null,
            IrNumericOperation.SaturatingTruncateSigned => SaturateFloatToInt(a, signed: true, resultType),
            IrNumericOperation.SaturatingTruncateUnsigned => SaturateFloatToInt(a, signed: false, resultType),
            _ => null,
        };
    }

    private static ulong? EvaluateFloat64(IrNumericOperation op, IrType resultType, ulong aBits, ulong bBits)
    {
        switch (op)
        {
            case IrNumericOperation.Reinterpret:
                return aBits;
            case IrNumericOperation.Abs:
                return aBits & 0x7FFFFFFFFFFFFFFFUL;
            case IrNumericOperation.Negate:
                return aBits ^ 0x8000000000000000UL;
            case IrNumericOperation.CopySign:
                return (aBits & 0x7FFFFFFFFFFFFFFFUL) | (bBits & 0x8000000000000000UL);
        }

        var a = BitConverter.UInt64BitsToDouble(aBits);
        var b = BitConverter.UInt64BitsToDouble(bBits);
        return op switch
        {
            IrNumericOperation.Equal => a == b ? 1UL : 0UL,
            IrNumericOperation.NotEqual => a != b ? 1UL : 0UL,
            IrNumericOperation.LessFloat => a < b ? 1UL : 0UL,
            IrNumericOperation.GreaterFloat => a > b ? 1UL : 0UL,
            IrNumericOperation.LessOrEqualFloat => a <= b ? 1UL : 0UL,
            IrNumericOperation.GreaterOrEqualFloat => a >= b ? 1UL : 0UL,
            IrNumericOperation.Ceiling => CanonicalizeFloat64(Math.Ceiling(a)),
            IrNumericOperation.Floor => CanonicalizeFloat64(Math.Floor(a)),
            IrNumericOperation.TruncateFloat => CanonicalizeFloat64(Math.Truncate(a)),
            IrNumericOperation.NearestEven => CanonicalizeFloat64(Math.Round(a, MidpointRounding.ToEven)),
            IrNumericOperation.SquareRoot => CanonicalizeFloat64(Math.Sqrt(a)),
            IrNumericOperation.Add => CanonicalizeFloat64(a + b),
            IrNumericOperation.Subtract => CanonicalizeFloat64(a - b),
            IrNumericOperation.Multiply => CanonicalizeFloat64(a * b),
            IrNumericOperation.DivideFloat => CanonicalizeFloat64(a / b),
            IrNumericOperation.Minimum => double.IsNaN(a) || double.IsNaN(b) ? 0x7FF8000000000000UL
            : a == 0.0 && b == 0.0 ? (aBits | bBits)
            : CanonicalizeFloat64(Math.Min(a, b)),
            IrNumericOperation.Maximum => double.IsNaN(a) || double.IsNaN(b) ? 0x7FF8000000000000UL
            : a == 0.0 && b == 0.0 ? (aBits & bBits)
            : CanonicalizeFloat64(Math.Max(a, b)),
            IrNumericOperation.Demote => CanonicalizeFloat32((float)a),
            IrNumericOperation.TruncateSigned => IrSemantics.CanTruncateFloatWithoutTrap(true, IrType.Float64, resultType, aBits)
                ? TruncateDoubleToInt(Math.Truncate(a), signed: true, resultType)
                : null,
            IrNumericOperation.TruncateUnsigned => IrSemantics.CanTruncateFloatWithoutTrap(false, IrType.Float64, resultType, aBits)
                ? TruncateDoubleToInt(Math.Truncate(a), signed: false, resultType)
                : null,
            IrNumericOperation.SaturatingTruncateSigned => SaturateDoubleToInt(a, signed: true, resultType),
            IrNumericOperation.SaturatingTruncateUnsigned => SaturateDoubleToInt(a, signed: false, resultType),
            _ => null,
        };
    }

    private static ulong CanonicalizeFloat32(float value) => float.IsNaN(value) ? 0x7FC00000UL : BitConverter.SingleToUInt32Bits(value);

    private static ulong CanonicalizeFloat64(double value) => double.IsNaN(value) ? 0x7FF8000000000000UL : BitConverter.DoubleToUInt64Bits(value);

    private static ulong TruncateDoubleToInt(double truncated, bool signed, IrType resultType) =>
        (signed, resultType) switch
        {
            (true, IrType.Int32) => unchecked((uint)(int)truncated),
            (false, IrType.Int32) => (uint)truncated,
            (true, IrType.Int64) => unchecked((ulong)(long)truncated),
            (false, IrType.Int64) => (ulong)truncated,
            _ => 0,
        };

    private static ulong SaturateFloatToInt(float value, bool signed, IrType resultType)
    {
        if (float.IsNaN(value))
            return 0;
        if (resultType == IrType.Int32)
        {
            if (signed)
                return value <= int.MinValue ? unchecked((uint)int.MinValue)
                    : value >= 2147483648f ? int.MaxValue
                    : unchecked((uint)(int)value);
            return value <= 0f ? 0UL
                : value >= 4294967296f ? uint.MaxValue
                : (uint)value;
        }
        if (signed)
            return value <= -9223372036854775808f ? 0x8000000000000000UL
                : value >= 9223372036854775808f ? long.MaxValue
                : unchecked((ulong)(long)value);
        return value <= 0f ? 0UL
            : value >= 18446744073709551616f ? ulong.MaxValue
            : (ulong)value;
    }

    private static ulong SaturateDoubleToInt(double value, bool signed, IrType resultType)
    {
        if (double.IsNaN(value))
            return 0;
        var truncated = Math.Truncate(value);
        if (resultType == IrType.Int32)
        {
            if (signed)
                return truncated <= int.MinValue ? unchecked((uint)int.MinValue)
                    : truncated >= int.MaxValue ? int.MaxValue
                    : unchecked((uint)(int)truncated);
            return truncated <= 0.0 ? 0UL
                : truncated >= uint.MaxValue ? uint.MaxValue
                : (uint)truncated;
        }
        if (signed)
        {
            return truncated <= -9223372036854775808.0 ? 0x8000000000000000UL
                : truncated >= 9223372036854775808.0 ? long.MaxValue
                : unchecked((ulong)(long)truncated);
        }
        return truncated <= 0.0 ? 0UL
            : truncated >= 18446744073709551616.0 ? ulong.MaxValue
            : (ulong)truncated;
    }
}
