using Il2CppInspector.Managed.Intermediate;
using static Il2CppInspector.Managed.Intermediate.IrNumericOperation;

namespace Il2CppInspector.Managed.Frontends.Wasm;

internal sealed partial class WasmTranslator
{
    private readonly record struct NumericDefinition(IrNumericOperation Operation, IrType Input, IrType Result, int Arity);

    private static readonly IReadOnlyDictionary<byte, NumericDefinition> NumericOperations = CreateNumericOperations();

    private bool TryNumeric(byte opcode)
    {
        if (!NumericOperations.TryGetValue(opcode, out var definition))
            return false;
        Numeric(definition);
        return true;
    }

    private void Numeric(NumericDefinition definition)
    {
        var inputs = new IrValue[definition.Arity];
        for (var i = inputs.Length - 1; i >= 0; i--)
            inputs[i] = Pop(definition.Input);
        Emit(new IrNumeric(Address, definition.Operation, [.. inputs], Push(definition.Result)));
    }

    private static IReadOnlyDictionary<byte, NumericDefinition> CreateNumericOperations()
    {
        var operations = new Dictionary<byte, NumericDefinition>();
        // WebAssembly Core numeric opcode ranges. Signed operations remain distinct through CIL recovery.
        operations.Add(0x45, new(EqualZero, IrType.Int32, IrType.Int32, 1));
        operations.Add(0x50, new(EqualZero, IrType.Int64, IrType.Int32, 1));
        IrNumericOperation[] integerComparisons =
        [
            Equal,
            NotEqual,
            LessSigned,
            LessUnsigned,
            GreaterSigned,
            GreaterUnsigned,
            LessOrEqualSigned,
            LessOrEqualUnsigned,
            GreaterOrEqualSigned,
            GreaterOrEqualUnsigned,
        ];
        Add(0x46, IrType.Int32, IrType.Int32, 2, integerComparisons);
        Add(0x51, IrType.Int64, IrType.Int32, 2, integerComparisons);
        IrNumericOperation[] floatComparisons = [Equal, NotEqual, LessFloat, GreaterFloat, LessOrEqualFloat, GreaterOrEqualFloat];
        Add(0x5B, IrType.Float32, IrType.Int32, 2, floatComparisons);
        Add(0x61, IrType.Float64, IrType.Int32, 2, floatComparisons);
        IrNumericOperation[] counts = [CountLeadingZeros, CountTrailingZeros, PopulationCount];
        Add(0x67, IrType.Int32, IrType.Int32, 1, counts);
        Add(0x79, IrType.Int64, IrType.Int64, 1, counts);
        IrNumericOperation[] integerArithmetic =
        [
            IrNumericOperation.Add,
            Subtract,
            Multiply,
            DivideSigned,
            DivideUnsigned,
            RemainderSigned,
            RemainderUnsigned,
            And,
            Or,
            Xor,
            ShiftLeft,
            ShiftRightSigned,
            ShiftRightUnsigned,
            RotateLeft,
            RotateRight,
        ];
        Add(0x6A, IrType.Int32, IrType.Int32, 2, integerArithmetic);
        Add(0x7C, IrType.Int64, IrType.Int64, 2, integerArithmetic);
        IrNumericOperation[] rounding = [Abs, Negate, Ceiling, Floor, TruncateFloat, NearestEven, SquareRoot];
        Add(0x8B, IrType.Float32, IrType.Float32, 1, rounding);
        Add(0x99, IrType.Float64, IrType.Float64, 1, rounding);
        IrNumericOperation[] floatArithmetic = [IrNumericOperation.Add, Subtract, Multiply, DivideFloat, Minimum, Maximum, CopySign];
        Add(0x92, IrType.Float32, IrType.Float32, 2, floatArithmetic);
        Add(0xA0, IrType.Float64, IrType.Float64, 2, floatArithmetic);
        (IrNumericOperation Operation, IrType Input, IrType Result)[] conversions =
        [
            (Wrap, IrType.Int64, IrType.Int32),
            (TruncateSigned, IrType.Float32, IrType.Int32),
            (TruncateUnsigned, IrType.Float32, IrType.Int32),
            (TruncateSigned, IrType.Float64, IrType.Int32),
            (TruncateUnsigned, IrType.Float64, IrType.Int32),
            (ExtendSigned, IrType.Int32, IrType.Int64),
            (ExtendUnsigned, IrType.Int32, IrType.Int64),
            (TruncateSigned, IrType.Float32, IrType.Int64),
            (TruncateUnsigned, IrType.Float32, IrType.Int64),
            (TruncateSigned, IrType.Float64, IrType.Int64),
            (TruncateUnsigned, IrType.Float64, IrType.Int64),
            (ConvertSigned, IrType.Int32, IrType.Float32),
            (ConvertUnsigned, IrType.Int32, IrType.Float32),
            (ConvertSigned, IrType.Int64, IrType.Float32),
            (ConvertUnsigned, IrType.Int64, IrType.Float32),
            (Demote, IrType.Float64, IrType.Float32),
            (ConvertSigned, IrType.Int32, IrType.Float64),
            (ConvertUnsigned, IrType.Int32, IrType.Float64),
            (ConvertSigned, IrType.Int64, IrType.Float64),
            (ConvertUnsigned, IrType.Int64, IrType.Float64),
            (Promote, IrType.Float32, IrType.Float64),
            (Reinterpret, IrType.Float32, IrType.Int32),
            (Reinterpret, IrType.Float64, IrType.Int64),
            (Reinterpret, IrType.Int32, IrType.Float32),
            (Reinterpret, IrType.Int64, IrType.Float64),
            (SignExtend8, IrType.Int32, IrType.Int32),
            (SignExtend16, IrType.Int32, IrType.Int32),
            (SignExtend8, IrType.Int64, IrType.Int64),
            (SignExtend16, IrType.Int64, IrType.Int64),
            (SignExtend32, IrType.Int64, IrType.Int64),
        ];
        for (var i = 0; i < conversions.Length; i++)
        {
            var (operation, input, result) = conversions[i];
            operations.Add((byte)(0xA7 + i), new(operation, input, result, 1));
        }
        return operations;

        void Add(byte first, IrType input, IrType result, int arity, IrNumericOperation[] group)
        {
            for (var i = 0; i < group.Length; i++)
                operations.Add((byte)(first + i), new(group[i], input, result, arity));
        }
    }
}
