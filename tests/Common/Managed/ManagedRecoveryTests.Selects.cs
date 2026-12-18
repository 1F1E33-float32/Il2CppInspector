using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverBooleanSelection(
        RecoveryFixture fixture,
        bool pointer,
        bool observesBits = false,
        bool edgeJoin = false
    )
    {
        var condition = new IrValue(0, IrType.Int32);
        var address = new IrValue(1, IrType.Int32);
        var sentinel = new IrValue(2, IrType.Int32);
        var selected = new IrValue(3, IrType.Int32);
        var yes = new IrValue(4, IrType.Int32);
        var no = new IrValue(5, IrType.Int32);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [condition, address, sentinel],
                    [new IrSelect(1, condition, address, sentinel, selected)],
                    observesBits ? new IrReturn(2, [selected]) : new IrConditionalBranch(2, selected, new(1, []), new(2, []))
                ),
                new(1, [], [new IrConstant(3, yes, 17)], new IrReturn(4, [yes])),
                new(2, [], [new IrConstant(5, no, 29)], new IrReturn(6, [no])),
            ],
            6
        );
        var int32 = fixture.LayoutType("System.Int32");
        if (edgeJoin)
            body = body with
            {
                Blocks =
                [
                    new(0, [condition, address, sentinel], [], new IrConditionalBranch(1, condition, new(1, [address]), new(1, [sentinel]))),
                    new(
                        1,
                        [selected],
                        observesBits ? [] : [new IrNumeric(2, IrNumericOperation.EqualZero, [selected], yes)],
                        new IrReturn(3, [observesBits ? selected : yes])
                    ),
                ],
            };
        var signature = new AbiMethodSignature(
            [
                new(AbiParameterRole.Parameter, 0, int32, false, IrType.Int32),
                new(
                    AbiParameterRole.Parameter,
                    1,
                    pointer ? fixture.LayoutType("System.Void").MakePointerType() : fixture.LayoutType("System.Object"),
                    false,
                    IrType.Int32
                ),
                new(AbiParameterRole.Parameter, 2, int32, false, IrType.Int32),
            ],
            int32,
            IrType.Int32,
            false
        );
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
        body = RecoveryFinalizer.NormalizeBooleanSelects(body, types);
        types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
        IrVerifier.Verify(body, IrVerificationMode.Ssa);
        return (body, types);
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverSlotAddressJoin(RecoveryFixture fixture)
    {
        var int32 = fixture.LayoutType("System.Int32");
        var flag = new IrValue(0, IrType.Int32);
        var left = new IrValue(1, IrType.Int32);
        var right = new IrValue(2, IrType.Int32);
        var first = new IrValue(3, IrType.Int32);
        var second = new IrValue(4, IrType.Int32);
        var joined = new IrValue(5, IrType.Int32);
        var replacement = new IrValue(6, IrType.Int32);
        var readLeft = new IrValue(7, IrType.Int32);
        var readRight = new IrValue(8, IrType.Int32);
        var scale = new IrValue(9, IrType.Int32);
        var scaled = new IrValue(10, IrType.Int32);
        var result = new IrValue(11, IrType.Int32);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [flag],
                    [
                        new IrSlotAddress(1, 0, int32, left),
                        new IrSlotAddress(2, 1, int32, right),
                        new IrConstant(3, first, 11),
                        new IrConstant(4, second, 29),
                        new IrSlotStore(5, 0, int32, first),
                        new IrSlotStore(6, 1, int32, second),
                    ],
                    new IrConditionalBranch(7, flag, new(1, [left]), new(1, [right]))
                ),
                new(
                    1,
                    [joined],
                    [
                        new IrConstant(8, replacement, 71),
                        new IrIndirectStore(9, joined, int32, replacement),
                        new IrSlotLoad(10, 0, int32, readLeft),
                        new IrSlotLoad(11, 1, int32, readRight),
                        new IrConstant(12, scale, 100),
                        new IrNumeric(13, IrNumericOperation.Multiply, [readLeft, scale], scaled),
                        new IrNumeric(14, IrNumericOperation.Add, [scaled, readRight], result),
                    ],
                    new IrReturn(15, [result])
                ),
            ],
            12
        );
        var types = ManagedTypePropagation.Analyze(
            body,
            fixture.Methods["Widget.StandaloneClassInit"],
            fixture.Frontend,
            fixture.Recovery.Layout,
            new([new(AbiParameterRole.Parameter, 0, int32, false, IrType.Int32)], int32, IrType.Int32, false)
        );
        IrVerifier.Verify(body, IrVerificationMode.Ssa);
        return (body, types);
    }

    private static void VerifyBooleanSelections(RecoveryFixture fixture)
    {
        foreach (var pointer in new[] { false, true })
        foreach (var edgeJoin in new[] { false, true })
        {
            var (_, types) = RecoverBooleanSelection(fixture, pointer, observesBits: true, edgeJoin: edgeJoin);
            Check(
                types[3].Kind == ManagedValueKind.Conflict,
                "A mixed pointer/integer select whose bits escape remains unresolved instead of being converted to a predicate"
            );
        }
    }
}
