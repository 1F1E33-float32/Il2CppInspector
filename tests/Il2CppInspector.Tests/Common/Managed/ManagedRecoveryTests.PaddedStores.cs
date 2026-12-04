using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverPaddedStoreFixture(
        RecoveryFixture fixture,
        bool narrow = false,
        bool unknownPadding = false,
        bool nonzeroPadding = false,
        bool explicitLayout = false
    )
    {
        var type = fixture.LayoutType(explicitLayout ? "Demo.ExplicitRecord" : "Demo.PaddedRecord");
        var int32 = fixture.LayoutType("System.Int32");
        var flag = new IrValue(0, IrType.Int32);
        var value = new IrValue(1, IrType.Int32);
        var slot = new IrValue(2, IrType.Int32);
        var mask = new IrValue(3, IrType.Int32);
        var masked = new IrValue(4, IrType.Int32);
        var padding = new IrValue(5, IrType.Int32);
        var low = new IrValue(6, IrType.Int32);
        var lowWord = new IrValue(7, IrType.Int64);
        var highWord = new IrValue(8, IrType.Int64);
        var shift = new IrValue(9, IrType.Int64);
        var shifted = new IrValue(10, IrType.Int64);
        var packed = new IrValue(11, IrType.Int64);
        var result = new IrValue(12, IrType.Aggregate);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [flag, value],
                    [
                        new IrSlotAddress(1, 0, type, slot),
                        new IrInitValue(2, slot, type),
                        .. narrow && !explicitLayout ? new IrInstruction[] { new IrFieldStore(3, slot, [type.DeclaredFields[1]], value) } : [],
                        new IrConstant(4, mask, unknownPadding ? uint.MaxValue : 1),
                        new IrNumeric(5, IrNumericOperation.And, [flag, mask], masked),
                        new IrConstant(6, padding, nonzeroPadding ? 256UL : 0UL),
                        new IrNumeric(7, IrNumericOperation.Or, [masked, padding], low),
                        new IrNumeric(8, IrNumericOperation.ExtendUnsigned, [low], lowWord),
                        new IrNumeric(9, IrNumericOperation.ExtendUnsigned, [value], highWord),
                        new IrConstant(10, shift, 32),
                        new IrNumeric(11, IrNumericOperation.ShiftLeft, [highWord, shift], shifted),
                        new IrNumeric(12, IrNumericOperation.Or, [lowWord, shifted], packed),
                        new IrStore(13, new(0, 0, 2, narrow ? 4 : 8, false), slot, narrow ? low : packed),
                        new IrSlotLoad(14, 0, type, result),
                    ],
                    new IrReturn(15, [result])
                ),
            ],
            13
        );
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        ImmutableArray<ManagedParameter> parameters = [new(0, false, int32, flag), new(1, false, int32, value)];
        ImmutableArray<ManagedValueType> types;
        while (true)
        {
            types = ManagedTypePropagation.Analyze(body, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
            var (rewritten, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, context);
            if (!changed)
                break;
            body = RecoveryFinalizer.SimplifyGraph(rewritten);
        }
        return (body, types);
    }

    private static void VerifyPaddedScalarStores()
    {
        using var fixture = BuildFixture(boolPaddingFixture: true);
        foreach (var narrow in new[] { false, true })
        {
            var (body, _) = RecoverPaddedStoreFixture(fixture, narrow);
            Check(
                !body.Blocks.SelectMany(b => b.Instructions).OfType<IrStore>().Any()
                    && body.Blocks.SelectMany(b => b.Instructions)
                        .OfType<IrFieldStore>()
                        .Select(s => s.FieldChain[^1].Name)
                        .ToHashSet()
                        .SetEquals(["Flag", "Value"]),
                "Dynamic padded writes preserve both scalar fields while dropping only known-zero alignment bytes"
            );
        }
        foreach (
            var rejected in new[]
            {
                RecoverPaddedStoreFixture(fixture, narrow: true, unknownPadding: true),
                RecoverPaddedStoreFixture(fixture, narrow: true, nonzeroPadding: true),
                RecoverPaddedStoreFixture(fixture, narrow: true, explicitLayout: true),
            }
        )
            Check(
                rejected.Body.Blocks.SelectMany(b => b.Instructions).OfType<IrStore>().Any(),
                "Padded-store recovery rejects unknown or nonzero padding and explicit-layout storage"
            );
    }
}
