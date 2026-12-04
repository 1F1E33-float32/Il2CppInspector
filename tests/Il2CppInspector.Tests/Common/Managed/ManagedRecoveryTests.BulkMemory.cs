using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverNestedCopy(
        RecoveryFixture fixture,
        bool sourceIsOuter,
        bool prefixOnly = false
    )
    {
        var outer = fixture.LayoutType("Demo.OuterBox");
        var inner = fixture.LayoutType("Demo.InnerPair");
        var destinationType = sourceIsOuter ? inner : outer;
        var sourceType = sourceIsOuter || prefixOnly ? outer : inner;
        var destination = new IrValue(0, IrType.Int32);
        var source = new IrValue(1, IrType.Int32);
        var count = new IrValue(2, IrType.Int32);
        var result = new IrValue(3, IrType.Int32);
        var tag = new IrValue(4, IrType.Int32);
        var value = new IrValue(5, IrType.Aggregate);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [destination, source],
                    [
                        new IrConstant(1, count, (ulong)fixture.Recovery.Layout.GetValueStorageSize(inner)),
                        new IrDirectCall(
                            2,
                            fixture.Frontend.Translate(8).Body.Function,
                            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [destination, source, count],
                            [result],
                            false
                        ),
                        new IrConstant(3, tag, 91),
                        .. prefixOnly ? Array.Empty<IrInstruction>() : [new IrStore(4, new(0, sourceIsOuter ? 4u : 8u, 2, 4, false), result, tag)],
                        new IrIndirectLoad(5, destination, destinationType, value),
                    ],
                    new IrReturn(6, [value])
                ),
            ],
            6
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new(
                [
                    new(AbiParameterRole.Parameter, 0, destinationType.MakeByRefType(), false, IrType.Int32),
                    new(AbiParameterRole.Parameter, 1, sourceType.MakeByRefType(), false, IrType.Int32),
                ],
                destinationType,
                IrType.Aggregate,
                false
            )
        );
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverVoidPointerLoop(RecoveryFixture fixture)
    {
        var pointer = new IrValue(0, IrType.Int32);
        var count = new IrValue(1, IrType.Int32);
        var current = new IrValue(2, IrType.Int32);
        var remaining = new IrValue(3, IrType.Int32);
        var one = new IrValue(4, IrType.Int32);
        var fill = new IrValue(5, IrType.Int32);
        var next = new IrValue(6, IrType.Int32);
        var rest = new IrValue(7, IrType.Int32);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], []),
            [],
            [
                new(0, [pointer, count], [], new IrBranch(1, new(1, [pointer, count]))),
                new(1, [current, remaining], [], new IrConditionalBranch(2, remaining, new(2, []), new(3, []))),
                new(
                    2,
                    [],
                    [
                        new IrConstant(3, one, 1),
                        new IrConstant(4, fill, 0x5A),
                        new IrStore(5, new(0, 0, 0, 1, false), current, fill),
                        new IrNumeric(6, IrNumericOperation.Add, [current, one], next),
                        new IrNumeric(7, IrNumericOperation.Subtract, [remaining, one], rest),
                    ],
                    new IrBranch(8, new(1, [next, rest]))
                ),
                new(3, [], [], new IrReturn(9, [])),
            ],
            8
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new(
                [
                    new(AbiParameterRole.Parameter, 0, fixture.LayoutType("System.Void").MakePointerType(), false, IrType.Int32),
                    new(AbiParameterRole.Parameter, 1, fixture.LayoutType("System.Int32"), false, IrType.Int32),
                ],
                fixture.LayoutType("System.Void"),
                null,
                false
            )
        );
    }

    private static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverBulkFixture(
        RecoveryFixture fixture,
        IrMethodBody body,
        AbiMethodSignature signature
    )
    {
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        ImmutableArray<ManagedValueType> types;
        while (true)
        {
            var before = body;
            body = GuardAndHelperRewriter.Rewrite(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
            types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
            (body, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, method);
            if (ReferenceEquals(before, body))
                break;
            body = RecoveryFinalizer.SimplifyGraph(body);
        }
        body = RecoveryFinalizer.SweepDeadRuntimePointerLoads(body, method, fixture.Frontend, fixture.Recovery.Layout, signature, out _);
        types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
        IrVerifier.Verify(body, IrVerificationMode.Ssa);
        return (body, types);
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverArrayCopy(
        RecoveryFixture fixture,
        TypeInfo element,
        bool nativeCall = false,
        uint memory = 0
    )
    {
        var destination = new IrValue(0, IrType.Int32);
        var source = new IrValue(1, IrType.Int32);
        var destinationIndex = new IrValue(2, IrType.Int32);
        var sourceIndex = new IrValue(3, IrType.Int32);
        var count = new IrValue(4, IrType.Int32);
        var destinationPointer = new IrValue(5, IrType.Int32);
        var sourcePointer = new IrValue(6, IrType.Int32);
        var result = new IrValue(7, IrType.Int32);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [destination, source, destinationIndex, sourceIndex, count],
                    [
                        new IrArrayElementAddress(1, destination, destinationIndex, element, destinationPointer),
                        new IrArrayElementAddress(2, source, sourceIndex, element, sourcePointer),
                        nativeCall
                            ? new IrDirectCall(
                                3,
                                fixture.Frontend.Translate(8).Body.Function,
                                new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                                [destinationPointer, sourcePointer, count],
                                [result],
                                false
                            )
                            : new IrStorage(3, IrStorageOperation.MemoryCopy, memory, 0, [destinationPointer, sourcePointer, count], []),
                    ],
                    new IrReturn(4, [destination])
                ),
            ],
            8
        );
        var int32 = fixture.LayoutType("System.Int32");
        var signature = new AbiMethodSignature(
            [
                new(AbiParameterRole.Parameter, 0, element.MakeArrayType(1), false, IrType.Int32),
                new(AbiParameterRole.Parameter, 1, element.MakeArrayType(1), false, IrType.Int32),
                new(AbiParameterRole.Parameter, 2, int32, false, IrType.Int32),
                new(AbiParameterRole.Parameter, 3, int32, false, IrType.Int32),
                new(AbiParameterRole.Parameter, 4, int32, false, IrType.Int32),
            ],
            element.MakeArrayType(1),
            IrType.Int32,
            false
        );
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        body = GuardAndHelperRewriter.Rewrite(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
        var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, signature);
        IrVerifier.Verify(body, IrVerificationMode.Ssa);
        return (body, types);
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverArrayFill(
        RecoveryFixture fixture,
        TypeInfo element,
        bool nativeCall = false,
        bool wideZeroStore = false,
        uint memory = 0,
        bool displacedAddress = false
    )
    {
        var array = new IrValue(0, IrType.Int32);
        var index = new IrValue(1, IrType.Int32);
        var fill = new IrValue(2, IrType.Int32);
        var count = new IrValue(3, IrType.Int32);
        var pointer = new IrValue(4, IrType.Int32);
        var result = new IrValue(5, IrType.Int32);
        var zero = new IrValue(6, IrType.Int64);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [array, index, fill, count],
                    [
                        .. displacedAddress
                            ? new IrInstruction[]
                            {
                                new IrConstant(1, new(7, IrType.Int32), (ulong)fixture.Recovery.Layout.GetArrayElementStride(element)),
                                new IrNumeric(1, IrNumericOperation.Multiply, [index, new(7, IrType.Int32)], new(8, IrType.Int32)),
                                new IrNumeric(1, IrNumericOperation.Add, [array, new(8, IrType.Int32)], new(9, IrType.Int32)),
                                new IrConstant(
                                    1,
                                    new(10, IrType.Int32),
                                    (ulong)(fixture.Recovery.Layout.ArrayHeaderSize + fixture.Recovery.Layout.GetArrayElementStride(element))
                                ),
                                new IrNumeric(1, IrNumericOperation.Add, [new(9, IrType.Int32), new(10, IrType.Int32)], pointer),
                            }
                            : [new IrArrayElementAddress(1, array, index, element, pointer)],
                        .. wideZeroStore
                            ? new IrInstruction[] { new IrConstant(2, zero, 0), new IrStore(3, new(memory, 0, 0, 8, false), pointer, zero) }
                        : nativeCall
                            ? new IrInstruction[]
                            {
                                new IrDirectCall(
                                    3,
                                    fixture.Frontend.Translate(9).Body.Function,
                                    new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                                    [pointer, fill, count],
                                    [result],
                                    false
                                ),
                            }
                        : [new IrStorage(3, IrStorageOperation.MemoryFill, memory, 0, [pointer, fill, count], [])],
                    ],
                    new IrReturn(4, [array])
                ),
            ],
            displacedAddress ? 11 : 7
        );
        var int32 = fixture.LayoutType("System.Int32");
        var signature = new AbiMethodSignature(
            [
                new(AbiParameterRole.Parameter, 0, element.MakeArrayType(1), false, IrType.Int32),
                new(AbiParameterRole.Parameter, 1, int32, false, IrType.Int32),
                new(AbiParameterRole.Parameter, 2, int32, false, IrType.Int32),
                new(AbiParameterRole.Parameter, 3, int32, false, IrType.Int32),
            ],
            element.MakeArrayType(1),
            IrType.Int32,
            false
        );
        return RecoverBulkFixture(fixture, body, signature);
    }

    private static void VerifyRawMemoryFills(RecoveryFixture fixture)
    {
        foreach (var native in new[] { false, true })
        {
            var (body, _) = RecoverArrayFill(fixture, fixture.LayoutType("System.Int32"), nativeCall: native);
            Check(
                body.Blocks.SelectMany(b => b.Instructions).OfType<IrMemoryFill>().Single() is { ByteValue.Id: 2, ByteCount.Id: 3 },
                "Native memset and bulk memory.fill preserve the dynamic byte value and unsigned byte count"
            );
        }
        foreach (var name in new[] { "System.Object", "Demo.PaddedRecord", "System.IntPtr" })
        {
            var (body, _) = RecoverArrayFill(fixture, fixture.LayoutType(name));
            Check(
                !body.Blocks.SelectMany(b => b.Instructions).OfType<IrMemoryFill>().Any(),
                "Byte fills reject reference, aggregate and host-width-dependent array elements"
            );
        }
        Check(
            !RecoverArrayFill(fixture, fixture.LayoutType("System.Byte"), memory: 1)
                .Body.Blocks.SelectMany(b => b.Instructions)
                .OfType<IrMemoryFill>()
                .Any(),
            "Bulk fill recovery does not reinterpret another linear memory as managed storage"
        );
        using var primitive = BuildFixture(runtimeTypeFixture: true);
        var int32 = primitive.LayoutType("System.Int32");
        var layout = primitive.Recovery.Layout;
        Check(
            layout.TryResolveCoveredFields(int32, false, true, 0, 4, out _) && !layout.TryResolveCoveredFields(int32, false, true, 0, 8, out _),
            "A primitive's backing field cannot cover bytes beyond the primitive storage width"
        );
        var (wide, _) = RecoverArrayFill(primitive, int32, wideZeroStore: true);
        Check(
            wide.Blocks.SelectMany(b => b.Instructions).OfType<IrIndirectStore>().Single().ValueType.FullName == "System.Int64"
                && !wide.Blocks.SelectMany(b => b.Instructions).OfType<IrFieldStore>().Any(),
            "An eight-byte zero store through an Int32 byref retains all eight bytes instead of clearing only m_value"
        );
    }

    private static void VerifyRawMemoryCopies(RecoveryFixture fixture)
    {
        foreach (var name in new[] { "System.Object", "Demo.PaddedRecord", "System.IntPtr" })
        {
            var (body, _) = RecoverArrayCopy(fixture, fixture.LayoutType(name));
            Check(
                !body.Blocks.SelectMany(b => b.Instructions).OfType<IrMemoryCopy>().Any(),
                "Raw byte copies reject references, aggregates and host-width-dependent array storage"
            );
        }
        Check(
            !RecoverArrayCopy(fixture, fixture.LayoutType("System.Byte"), memory: 1)
                .Body.Blocks.SelectMany(b => b.Instructions)
                .OfType<IrMemoryCopy>()
                .Any(),
            "Bulk copy recovery preserves the identity of each linear memory"
        );
    }
}
