using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class WasmFrontendTests
{
    private static void VerifyNumeric(string wabt)
    {
        // Opcode, parameter type, result type, arity, expected semantic operation.
        (byte Opcode, byte Input, byte Output, int Arity, IrNumericOperation Operation)[] cases =
        [
            (0x45, 0x7F, 0x7F, 1, IrNumericOperation.EqualZero),
            (0x50, 0x7E, 0x7F, 1, IrNumericOperation.EqualZero),
            (0x48, 0x7F, 0x7F, 2, IrNumericOperation.LessSigned),
            (0x49, 0x7F, 0x7F, 2, IrNumericOperation.LessUnsigned),
            (0x5F, 0x7D, 0x7F, 2, IrNumericOperation.LessOrEqualFloat),
            (0x66, 0x7C, 0x7F, 2, IrNumericOperation.GreaterOrEqualFloat),
            (0x67, 0x7F, 0x7F, 1, IrNumericOperation.CountLeadingZeros),
            (0x7A, 0x7E, 0x7E, 1, IrNumericOperation.CountTrailingZeros),
            (0x7B, 0x7E, 0x7E, 1, IrNumericOperation.PopulationCount),
            (0x6D, 0x7F, 0x7F, 2, IrNumericOperation.DivideSigned),
            (0x6E, 0x7F, 0x7F, 2, IrNumericOperation.DivideUnsigned),
            (0x81, 0x7E, 0x7E, 2, IrNumericOperation.RemainderSigned),
            (0x82, 0x7E, 0x7E, 2, IrNumericOperation.RemainderUnsigned),
            (0x75, 0x7F, 0x7F, 2, IrNumericOperation.ShiftRightSigned),
            (0x76, 0x7F, 0x7F, 2, IrNumericOperation.ShiftRightUnsigned),
            (0x89, 0x7E, 0x7E, 2, IrNumericOperation.RotateLeft),
            (0x8A, 0x7E, 0x7E, 2, IrNumericOperation.RotateRight),
            (0x90, 0x7D, 0x7D, 1, IrNumericOperation.NearestEven),
            (0x96, 0x7D, 0x7D, 2, IrNumericOperation.Minimum),
            (0xA6, 0x7C, 0x7C, 2, IrNumericOperation.CopySign),
            (0xA7, 0x7E, 0x7F, 1, IrNumericOperation.Wrap),
            (0xAA, 0x7C, 0x7F, 1, IrNumericOperation.TruncateSigned),
            (0xAF, 0x7D, 0x7E, 1, IrNumericOperation.TruncateUnsigned),
            (0xAC, 0x7F, 0x7E, 1, IrNumericOperation.ExtendSigned),
            (0xAD, 0x7F, 0x7E, 1, IrNumericOperation.ExtendUnsigned),
            (0xB2, 0x7F, 0x7D, 1, IrNumericOperation.ConvertSigned),
            (0xBA, 0x7E, 0x7C, 1, IrNumericOperation.ConvertUnsigned),
            (0xB6, 0x7C, 0x7D, 1, IrNumericOperation.Demote),
            (0xBB, 0x7D, 0x7C, 1, IrNumericOperation.Promote),
            (0xBC, 0x7D, 0x7F, 1, IrNumericOperation.Reinterpret),
            (0xBF, 0x7E, 0x7C, 1, IrNumericOperation.Reinterpret),
            (0xC0, 0x7F, 0x7F, 1, IrNumericOperation.SignExtend8),
            (0xC3, 0x7E, 0x7E, 1, IrNumericOperation.SignExtend16),
            (0xC4, 0x7E, 0x7E, 1, IrNumericOperation.SignExtend32),
        ];
        var module = new WasmFixture();
        foreach (var (opcode, input, output, arity, operation) in cases)
        {
            var parameters = Enumerable.Repeat(input, arity).ToArray();
            var code = new List<byte>();
            for (byte i = 0; i < arity; i++)
                code.AddRange([0x20, i]);
            code.AddRange([opcode, 0x0B]);
            module.Types.Add((parameters, [output]));
            module.Functions.Add(((uint)module.Types.Count - 1, [.. code], null));
            var translated = Instructions(Translate(WasmFixture.Single([.. code], parameters, [output]))).OfType<IrNumeric>().Single();
            Check(
                translated.Operation == operation
                    && translated.Inputs.Length == arity
                    && translated.Inputs[0].Type == NativeType(input)
                    && translated.Result.Type == NativeType(output),
                $"Wasm opcode 0x{opcode:X2} retains {operation}, operand width and result width"
            );
        }
        ValidateWithWabt(wabt, module.Build(), "scalar-signatures");
        for (byte opcode = 0; opcode < 8; opcode++)
        {
            var input = (opcode & 2) == 0 ? (byte)0x7D : (byte)0x7C;
            var output = opcode < 4 ? (byte)0x7F : (byte)0x7E;
            var bytes = WasmFixture.Single([0x20, 0, 0xFC, opcode, 0x0B], [input], [output]);
            var numeric = Instructions(Translate(bytes)).OfType<IrNumeric>().Single();
            Check(
                numeric.Operation == ((opcode & 1) == 0 ? IrNumericOperation.SaturatingTruncateSigned : IrNumericOperation.SaturatingTruncateUnsigned)
                    && numeric.Result.Type == NativeType(output),
                $"Wasm saturating conversion {opcode} remains distinct from trapping truncation"
            );
            ValidateWithWabt(wabt, bytes, "saturating-" + opcode);
        }
        var bits = Translate(WasmFixture.Single([0x43, 0x45, 0x23, 0xC1, 0xFF, 0xBC, 0x0B], results: [0x7F]));
        Check(Instructions(bits).OfType<IrConstant>().Single().Bits == 0xFFC12345, "Wasm float literal preserves a negative NaN's payload bits");
        ExecuteProbe(wabt, "unsigned-divide", [0x41, 0x7F, 0x41, 2, 0x6E, 0x0B], 0x7FFFFFFF);
        ExecuteProbe(wabt, "signed-shift", [0x41, 0x7F, 0x41, 1, 0x75, 0x0B], uint.MaxValue);
        ExecuteProbe(wabt, "unsigned-shift", [0x41, 0x7F, 0x41, 1, 0x76, 0x0B], 0x7FFFFFFF);
        ExecuteProbe(wabt, "signed-rem-overflow-pair", [0x41, 0x80, 0x80, 0x80, 0x80, 0x78, 0x41, 0x7F, 0x6F, 0x0B], 0);
        ExecuteProbe(wabt, "sign-extension", [0x41, 0xFF, 1, 0xC0, 0x0B], uint.MaxValue);
        ExecuteProbe(wabt, "negative-zero-bits", [0x43, 0, 0, 0, 0x80, 0xBC, 0x0B], 0x80000000);
    }

    private static IrType NativeType(byte type) =>
        type switch
        {
            0x7F => IrType.Int32,
            0x7E => IrType.Int64,
            0x7D => IrType.Float32,
            0x7C => IrType.Float64,
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
}
