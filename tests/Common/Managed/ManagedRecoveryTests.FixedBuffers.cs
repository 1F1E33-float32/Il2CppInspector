using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyFixedBufferSpans()
    {
        using var fixture = BuildFixture(fixedBufferFixture: true, spanConstructionPattern: 1);
        var buffer = fixture.LayoutType("Demo.InnerPair");
        var element = fixture.LayoutType("System.Int32");
        var span = fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(element);
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var pointer = new IrValue(0, IrType.Int32);
        var target = new IrValue(1, IrType.Int32);
        var low = new IrValue(2, IrType.Int64);
        var high = new IrValue(3, IrType.Int64);
        var packed = new IrValue(4, IrType.Int64);
        foreach (var container in new[] { buffer, fixture.LayoutType("Demo.OuterBox") })
        foreach (var count in new[] { 0, 2, 3 })
        {
            var body = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32], []),
                [],
                [
                    new(
                        0,
                        [pointer],
                        [
                            new IrSlotAddress(1, 0, span, target),
                            new IrNumeric(2, IrNumericOperation.ExtendUnsigned, [pointer], low),
                            new IrConstant(3, high, (ulong)count << 32),
                            new IrNumeric(4, IrNumericOperation.Or, [low, high], packed),
                            new IrStore(5, new(0, 0, 2, 8, false), target, packed),
                        ],
                        new IrReturn(6, [])
                    ),
                ],
                5
            );
            var types = ManagedTypePropagation.Analyze(
                body,
                context,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: [new(0, false, container.MakeByRefType(), pointer)]
            );
            var (rewritten, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, context);
            var instructions = rewritten.Blocks[0].Instructions;
            if (count <= 2)
                Check(
                    instructions.OfType<IrFieldAddress>().Single() is { FieldChain: var fields, Result: var first }
                        && fields[^1].Name == "X"
                        && instructions.OfType<IrManagedCall>().Single().Arguments[0] == first
                        && !instructions.OfType<IrStore>().Any(),
                    "Fixed-buffer spans address the compiler-generated element field within the proven constant capacity"
                );
            else
                Check(
                    instructions.OfType<IrStore>().Any() && !instructions.OfType<IrManagedCall>().Any(),
                    "Fixed-buffer span construction rejects a constant length beyond its native storage capacity"
                );
        }
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverFixedBuffer(
        RecoveryFixture fixture,
        bool clear,
        bool byteIndex = false
    )
    {
        var outer = fixture.LayoutType("Demo.OuterBox");
        var index = new IrValue(0, IrType.Int32);
        var value = new IrValue(1, IrType.Int32);
        var slot = new IrValue(2, IrType.Int32);
        var first = new IrValue(3, IrType.Int32);
        var second = new IrValue(4, IrType.Int32);
        var tag = new IrValue(5, IrType.Int32);
        var shift = new IrValue(6, IrType.Int32);
        var offset = new IrValue(7, IrType.Int32);
        var pointer = new IrValue(8, IrType.Int32);
        var result = new IrValue(9, IrType.Aggregate);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [index, value],
                    [
                        new IrSlotAddress(1, 0, outer, slot),
                        new IrConstant(2, first, 17),
                        new IrConstant(3, second, unchecked((uint)-5)),
                        new IrConstant(4, tag, 99),
                        new IrStore(5, new(0, 0, 2, 4, false), slot, first),
                        new IrStore(6, new(0, 4, 2, 4, false), slot, second),
                        new IrStore(7, new(0, 8, 2, 4, false), slot, tag),
                        new IrConstant(8, shift, 2),
                        new IrNumeric(9, IrNumericOperation.ShiftLeft, [index, shift], offset),
                        new IrNumeric(10, IrNumericOperation.Add, [slot, byteIndex ? index : offset], pointer),
                        .. clear
                            ? new IrInstruction[]
                            {
                                new IrConstant(11, new(10, IrType.Int32), 0),
                                new IrStore(12, new(0, 4, 2, 4, false), slot, new(10, IrType.Int32)),
                            }
                            : [new IrStore(12, new(0, 0, 2, 4, false), pointer, value)],
                        new IrIndirectLoad(13, slot, outer, result),
                    ],
                    new IrReturn(14, [result])
                ),
            ],
            11
        );
        var int32 = fixture.LayoutType("System.Int32");
        return RecoverBulkFixture(
            fixture,
            body,
            new(
                [new(AbiParameterRole.Parameter, 0, int32, false, IrType.Int32), new(AbiParameterRole.Parameter, 1, int32, false, IrType.Int32)],
                outer,
                IrType.Aggregate,
                false
            )
        );
    }

    private static void VerifyFixedBuffers()
    {
        using var fixture = BuildFixture(fixedBufferFixture: true);
        var inner = fixture.LayoutType("Demo.InnerPair");
        var outer = fixture.LayoutType("Demo.OuterBox");
        var layout = fixture.Recovery.Layout;
        Check(
            !layout.IsPureStructPaddingRange(inner, 4, 4) && !layout.IsPureStructPaddingRange(outer, 4, 4),
            "Repeated element storage is not trailing padding, including inside another struct"
        );
        Check(
            layout.TryResolveFixedBufferElement(outer, false, true, 4, 4, out var fields, out var offset)
                && fields.Length == 2
                && offset == 4
                && !layout.TryResolveFixedBufferElement(inner, false, true, 8, 4, out _, out _),
            "Fixed-buffer element addresses remain inside the declared storage extent"
        );
        Check(
            !layout.TryResolveCoveredFields(outer, false, true, 4, 8, out _),
            "A range cannot drop repeated elements while clearing the following field"
        );
        foreach (var clear in new[] { false, true })
        {
            var (body, _) = RecoverFixedBuffer(fixture, clear);
            IrVerifier.Verify(body, IrVerificationMode.Ssa);
            Check(
                !body.Blocks.SelectMany(b => b.Instructions).Any(i => i is IrLoad or IrStore),
                "Both indexed writes and later-element zero stores recover as actual memory operations"
            );
        }
        Check(
            !RecoverFixedBuffer(fixture, false, byteIndex: true)
                .Body.Blocks.SelectMany(static b => b.Instructions)
                .Any(static i => i is IrLoad or IrStore),
            "Fixed-buffer byte displacements recover without requiring an explicit index multiply"
        );
    }
}
