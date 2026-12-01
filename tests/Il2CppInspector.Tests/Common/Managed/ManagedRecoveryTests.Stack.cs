using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyAlignedStackOffsets(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var original = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var entry = original.Blocks[0].Parameters;
        var old = new IrValue(3, IrType.Int32);
        var size = new IrValue(4, IrType.Int32);
        var frame = new IrValue(5, IrType.Int32);
        var mask = new IrValue(6, IrType.Int32);
        var pointer = new IrValue(7, IrType.Int32);
        var loaded = new IrValue(8, IrType.Int32);
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        IrMethodBody Body(ulong frameSize) =>
            original with
            {
                ValueCount = 9,
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [
                            new IrGlobalRead(1, global, old),
                            new IrConstant(2, size, frameSize),
                            new IrNumeric(3, IrNumericOperation.Subtract, [old, size], frame),
                            new IrGlobalWrite(4, global, frame),
                            new IrConstant(5, mask, 4),
                            new IrNumeric(6, IrNumericOperation.Or, [frame, mask], pointer),
                            new IrStore(7, new(0, 0, 2, 4, false), pointer, entry[0]),
                            new IrLoad(8, new(0, 0, 2, 4, false), pointer, loaded),
                            new IrGlobalWrite(9, global, old),
                        ],
                        new IrReturn(10, [loaded])
                    ),
                ],
            };
        var valid = fixture.Recovery.RecoverTranslatedBody(method, Body(16));
        var occupied = fixture.Recovery.RecoverTranslatedBody(method, Body(12));
        Check(
            valid.Status == RecoveryStatus.Complete && occupied.Status == RecoveryStatus.Partial,
            "Aligned stack OR offsets become addition only when the selected address bits are proven zero"
        );
    }

    private static void VerifyAggregateCopies(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var next = body.ValueCount;
        var source = new IrValue(next++, IrType.Int32);
        var destination = new IrValue(next++, IrType.Int32);
        var low = new IrValue(next++, IrType.Int32);
        var high = new IrValue(next++, IrType.Int32);
        var pairType = fixture.LayoutType("Demo.InnerPair");
        var copied = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    body.Blocks[0].Parameters,
                    [
                        new IrSlotAddress(1, 0, pairType, source),
                        new IrSlotAddress(2, 1, pairType, destination),
                        new IrInitValue(3, source, pairType),
                        new IrLoad(4, new(0, 0, 2, 4, false), source, low),
                        new IrStore(5, new(0, 0, 2, 4, false), destination, low),
                        new IrLoad(6, new(0, 4, 2, 4, false), source, high),
                        new IrStore(7, new(0, 4, 2, 4, false), destination, high),
                    ],
                    new IrReturn(8, [body.Blocks[0].Parameters[0]])
                ),
            ],
        };
        var types = ManagedTypePropagation.Analyze(
            copied,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        var recovered = AggregateCopyRecoverer.Rewrite(copied, fixture.Recovery.Layout, types);
        IrVerifier.Verify(recovered, IrVerificationMode.Ssa);
        var incomplete = copied with
        {
            Blocks = copied.Blocks.SetItem(0, copied.Blocks[0] with { Instructions = copied.Blocks[0].Instructions.RemoveRange(5, 2) }),
        };
        Check(
            recovered.Blocks[0].Instructions.OfType<IrIndirectStore>().Single().ValueType == pairType
                && !recovered.Blocks[0].Instructions.Any(static i => i is IrLoad or IrStore)
                && ReferenceEquals(incomplete, AggregateCopyRecoverer.Rewrite(incomplete, fixture.Recovery.Layout, types)),
            "Complete non-overlapping struct copies become typed transfers; partial copies retain their original width"
        );
    }

    private static void VerifyStackLifetimes(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var parameters = body.Blocks[0].Parameters;
        var next = body.ValueCount;
        var oldSp = new IrValue(next++, IrType.Int32);
        var size = new IrValue(next++, IrType.Int32);
        var frame = new IrValue(next++, IrType.Int32);
        var doubleValue = new IrValue(next++, IrType.Float64);
        var bits = new IrValue(next++, IrType.Int64);
        var low = new IrValue(next++, IrType.Int32);
        var pair = new IrValue(next++, IrType.Aggregate);
        var fieldValue = new IrValue(next++, IrType.Int32);
        var result = new IrValue(next++, IrType.Int32);
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        var pairType = fixture.LayoutType("Demo.InnerPair");
        var doubleType = fixture.LayoutType("System.Double");
        var rewritten = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    parameters,
                    [
                        new IrGlobalRead(1, global, oldSp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, size], frame),
                        new IrGlobalWrite(4, global, frame),
                        new IrInitValue(5, frame, doubleType),
                        new IrIndirectLoad(6, frame, doubleType, doubleValue),
                        new IrNumeric(7, IrNumericOperation.Reinterpret, [doubleValue], bits),
                        new IrNumeric(8, IrNumericOperation.Wrap, [bits], low),
                    ],
                    new IrBranch(9, new(1, []))
                ),
                new(1, [], [new IrInitValue(10, frame, pairType)], new IrBranch(11, new(2, []))),
                new(
                    2,
                    [],
                    [
                        new IrIndirectLoad(12, frame, pairType, pair),
                        new IrFieldLoad(13, pair, [pairType.DeclaredFields.Single(static f => f.Name == "Y")], fieldValue),
                        new IrNumeric(14, IrNumericOperation.Add, [low, fieldValue], result),
                        new IrGlobalWrite(15, global, oldSp),
                    ],
                    new IrReturn(16, [result])
                ),
            ],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, rewritten);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && recovered.Body.LocalSlots.Length == 2
                && recovered.Body.LocalSlots.Select(static s => s.FrameOffset).Distinct().Count() == 1
                && recovered.Body.LocalSlots.Select(static s => s.SlotType.FullName).ToHashSet().SetEquals(["System.Double", "Demo.InnerPair"]),
            "Distinct typed lifetimes at the same frame address become independent CLR locals across blocks"
        );

        var joined = rewritten with
        {
            Blocks = rewritten.Blocks.SetItem(
                0,
                rewritten.Blocks[0] with
                {
                    Terminator = new IrConditionalBranch(9, parameters[0], new(1, []), new(2, [])),
                }
            ),
        };
        Check(
            fixture.Recovery.RecoverTranslatedBody(method, joined).Status == RecoveryStatus.Partial,
            "A branch retaining bytes from the previous type prevents unsafe lifetime separation at the join"
        );
    }
}
