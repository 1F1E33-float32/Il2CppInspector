using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static RecoveredMethodBody RecoverPinnableReference(
        RecoveryFixture fixture,
        int mode,
        bool mutate = false,
        bool wrongHeader = false,
        bool differentOwner = false,
        bool recursive = false,
        int sliceOffset = 0
    )
    {
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        var integer = fixture.LayoutType("System.Int32");
        var span = fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(integer);
        var source = new IrValue(0, IrType.Int32);
        var other = new IrValue(1, IrType.Int32);
        var index = new IrValue(2, IrType.Int32);
        var backing = new IrValue(3, IrType.Int32);
        var offset = new IrValue(4, IrType.Int32);
        var sum = new IrValue(5, IrType.Int32);
        var header = new IrValue(6, IrType.Int32);
        var combined = new IrValue(7, IrType.Int32);
        var selected = new IrValue(8, IrType.Int32);
        var shift = new IrValue(9, IrType.Int32);
        var bytes = new IrValue(10, IrType.Int32);
        var address = new IrValue(11, IrType.Int32);
        var loaded = new IrValue(12, IrType.Int32);
        var rawAddress = new IrValue(13, IrType.Int32);
        var rawLoaded = new IrValue(14, IrType.Int32);
        var joined = new IrValue(15, IrType.Int32);
        var delta = new IrValue(16, IrType.Int32);
        var adjusted = sliceOffset == 0 ? offset : new IrValue(17, IrType.Int32);
        ImmutableArray<IrInstruction> prefix =
        [
            new IrFieldLoad(1, source, [span.DeclaredFields.Single(f => f.Name == "_pinnable")], backing),
            .. mutate ? new IrInstruction[] { new IrInitValue(2, source, span) } : [],
            new IrFieldLoad(3, differentOwner ? other : source, [span.DeclaredFields.Single(f => f.Name == "_byteOffset")], offset),
            .. sliceOffset == 0
                ? []
                : new IrInstruction[]
                {
                    new IrConstant(4, delta, unchecked((uint)sliceOffset)),
                    new IrNumeric(4, IrNumericOperation.Add, [offset, delta], adjusted),
                },
            new IrNumeric(4, IrNumericOperation.Add, [backing, adjusted], sum),
            new IrConstant(5, header, (ulong)fixture.Recovery.Layout.ObjectHeaderSize + (wrongHeader ? 4UL : 0)),
            new IrNumeric(6, IrNumericOperation.Add, [sum, header], combined),
            new IrConstant(7, shift, 2),
            new IrNumeric(8, IrNumericOperation.ShiftLeft, [index, shift], bytes),
        ];
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            mode is 1 or 3
                ?
                [
                    new(0, [source, other, index], prefix, new IrConditionalBranch(9, backing, new(1, []), new(2, []))),
                    new(
                        1,
                        [],
                        [
                            new IrNumeric(10, IrNumericOperation.Add, [combined, bytes], address),
                            new IrLoad(11, new(0, 0, 2, 4, true), address, loaded),
                        ],
                        new IrBranch(12, new(3, [loaded]))
                    ),
                    new(
                        2,
                        [],
                        [
                            new IrNumeric(13, IrNumericOperation.Add, [adjusted, bytes], rawAddress),
                            new IrLoad(14, new(0, 0, 2, 4, true), rawAddress, rawLoaded),
                        ],
                        new IrBranch(15, new(3, [rawLoaded]))
                    ),
                    new(3, [joined], [], new IrReturn(16, [joined])),
                ]
                :
                [
                    new(
                        0,
                        [source, other, index],
                        [
                            .. prefix,
                            .. mode == 0 ? new IrInstruction[] { new IrSelect(9, backing, combined, adjusted, selected) } : [],
                            new IrNumeric(10, IrNumericOperation.Add, [mode == 0 ? selected : combined, bytes], address),
                            new IrLoad(11, new(0, 0, 2, 4, true), address, loaded),
                        ],
                        new IrReturn(12, [loaded])
                    ),
                ],
            18
        );
        if (mode == 3)
        {
            var entry = body.Blocks[0];
            body = body with
            {
                Blocks =
                [
                    entry with
                    {
                        Instructions = [.. prefix[..3], new IrInitValue(4, source, span)],
                        Terminator = new IrBranch(5, new(4, [])),
                    },
                    new(4, [], prefix[3..], entry.Terminator),
                    .. body.Blocks[1..],
                ],
            };
        }
        ImmutableArray<ManagedParameter> parameters =
        [
            new(0, false, mode == 3 ? span.MakeByRefType() : span, source),
            new(1, false, span, other),
            new(2, false, integer, index),
        ];
        var types = Analyze(body);
        body = MemoryAndCallRecoverer.RecoverPinnableSpanReferences(
            body,
            types,
            fixture.Recovery.Layout,
            recursive ? fixture.Methods["GenericUtil.Uninstantiated"] : method
        );
        for (var iteration = 0; iteration < 8; iteration++)
        {
            types = Analyze(body);
            var (updated, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types);
            if (!changed)
                break;
            body = RecoveryFinalizer.SimplifyGraph(updated);
        }
        return new(method, body, integer, parameters, [], Analyze(body));

        ImmutableArray<ManagedValueType> Analyze(IrMethodBody candidate) =>
            ManagedTypePropagation.Analyze(candidate, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
    }

    private static void VerifyPinnableReferences()
    {
        using var fixture = BuildFixture(pinnableSpanFixture: true, spanElementsFixture: true);
        foreach (
            var rejected in new[]
            {
                RecoverPinnableReference(fixture, 0, mutate: true),
                RecoverPinnableReference(fixture, 0, wrongHeader: true),
                RecoverPinnableReference(fixture, 0, differentOwner: true),
                RecoverPinnableReference(fixture, 0, recursive: true),
                RecoverPinnableReference(fixture, 2),
                RecoverPinnableReference(fixture, 0, sliceOffset: 2),
            }
        )
            Check(
                !rejected.Body.Blocks.SelectMany(static b => b.Instructions).OfType<IrManagedCall>().Any(static c => c.Method.Name == "GetReference"),
                "Legacy span references reject mixed snapshots, wrong layouts, recursive accessors and unguarded backing-object arithmetic"
            );
    }
}
