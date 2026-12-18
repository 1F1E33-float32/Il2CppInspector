using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedAnalysisTests
{
    private static void VerifyPackedWordProjections()
    {
        foreach (var type in new[] { IrType.Int32, IrType.Int64 })
        foreach (var count in new ulong[] { 0, 1, 31, 32, 33, 63, 64, 65, ulong.MaxValue })
        {
            var input = new IrValue(0, type);
            var shift = new IrValue(1, type);
            var shifted = new IrValue(2, type);
            var output = new IrValue(3, type);
            var body = new IrMethodBody(
                DummyTarget(96),
                new([type], [type]),
                [],
                [
                    new(
                        0,
                        [input],
                        [
                            new IrConstant(1, shift, count),
                            new IrNumeric(2, IrNumericOperation.ShiftLeft, [input, shift], shifted),
                            new IrNumeric(3, IrNumericOperation.ShiftRightUnsigned, [shifted, shift], output),
                        ],
                        new IrReturn(4, [output])
                    ),
                ],
                4
            );
            var simplified = MethodAnalysis.Simplify(body).Body;
            Check(
                new ulong[] { 0, 1, 0x80000000, uint.MaxValue, 0x8000000000000000, ulong.MaxValue, 0xFEDCBA9876543210 }.All(bits =>
                    ExecutionEquals(Evaluate(body, [bits]), Evaluate(simplified, [bits]))
                ),
                "Opposite shifts preserve truncated high bits and Wasm's masked shift count at both integer widths"
            );
        }
        foreach (var signed in new[] { false, true })
        foreach (var swapped in new[] { false, true })
        {
            var low = new IrValue(0, IrType.Int32);
            var high = new IrValue(1, IrType.Int32);
            var extendedLow = new IrValue(2, IrType.Int64);
            var extendedHigh = new IrValue(3, IrType.Int64);
            var shift = new IrValue(4, IrType.Int64);
            var shifted = new IrValue(5, IrType.Int64);
            var packed = new IrValue(6, IrType.Int64);
            var lowResult = new IrValue(7, IrType.Int32);
            var highWide = new IrValue(8, IrType.Int64);
            var highResult = new IrValue(9, IrType.Int32);
            var body = new IrMethodBody(
                DummyTarget(97),
                new([IrType.Int32, IrType.Int32], [IrType.Int32, IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [low, high],
                        [
                            new IrNumeric(1, signed ? IrNumericOperation.ExtendSigned : IrNumericOperation.ExtendUnsigned, [low], extendedLow),
                            new IrNumeric(2, IrNumericOperation.ExtendUnsigned, [high], extendedHigh),
                            new IrConstant(3, shift, 32),
                            new IrNumeric(4, IrNumericOperation.ShiftLeft, [extendedHigh, shift], shifted),
                            new IrNumeric(5, IrNumericOperation.Or, swapped ? [shifted, extendedLow] : [extendedLow, shifted], packed),
                            new IrNumeric(6, IrNumericOperation.Wrap, [packed], lowResult),
                            new IrNumeric(7, IrNumericOperation.ShiftRightUnsigned, [packed, shift], highWide),
                            new IrNumeric(8, IrNumericOperation.Wrap, [highWide], highResult),
                        ],
                        new IrReturn(9, [lowResult, highResult])
                    ),
                ],
                10
            );
            var simplified = MethodAnalysis.Simplify(body).Body;
            ulong[] cases = [0, 1, 17, int.MaxValue, 0x80000000, uint.MaxValue, 0x76543210];
            Check(
                cases.All(a => cases.All(b => ExecutionEquals(Evaluate(body, [a, b]), Evaluate(simplified, [a, b])))),
                "Packed projections preserve both words, including sign extension contaminating the upper word"
            );
            if (!signed)
                Check(
                    simplified.Blocks is [{ Instructions: [], Terminator: IrReturn { Values: var values } }] && values.SequenceEqual([low, high]),
                    "Unsigned disjoint words recover their original SSA values without materializing packed integers"
                );
        }
    }
}
