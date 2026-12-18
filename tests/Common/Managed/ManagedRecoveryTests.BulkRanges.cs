using System.Collections.Immutable;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverReferenceWrite(RecoveryFixture fixture)
    {
        var pointer = new IrValue(0, IrType.Int32);
        var value = new IrValue(1, IrType.Int32);
        var result = new IrValue(2, IrType.Int32);
        var obj = fixture.LayoutType("System.Object");
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [pointer, value],
                    [new IrStore(1, new(0, 0, 2, 4, true), pointer, value), new IrIndirectLoad(2, pointer, obj, result)],
                    new IrReturn(3, [result])
                ),
            ],
            3
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new(
                [
                    new(AbiParameterRole.Parameter, 0, fixture.LayoutType("System.IntPtr"), false, IrType.Int32),
                    new(AbiParameterRole.Parameter, 1, obj, false, IrType.Int32),
                ],
                obj,
                IrType.Int32,
                false
            )
        );
    }

    private static void VerifyArrayStrides(RecoveryFixture fixture)
    {
        var pointer = new IrValue(0, IrType.Int32);
        var reference = new IrValue(1, IrType.Int32);
        var rawWrite = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], []),
            [],
            [new(0, [pointer, reference], [new IrStore(1, new(0, 0, 1, 2, false), pointer, reference)], new IrReturn(2, []))],
            2
        );
        var (unrecovered, _) = RecoverBulkFixture(
            fixture,
            rawWrite,
            new(
                [
                    new(AbiParameterRole.Parameter, 0, fixture.LayoutType("System.IntPtr"), false, IrType.Int32),
                    new(AbiParameterRole.Parameter, 1, fixture.LayoutType("System.Object"), false, IrType.Int32),
                ],
                fixture.LayoutType("System.Void"),
                null,
                false
            )
        );
        Check(
            unrecovered.Blocks[0].Instructions is [IrStore],
            "A partial object reference cannot become a raw integer store through an opaque native pointer"
        );
        foreach (
            var element in new[]
            {
                fixture.LayoutType("System.Object"),
                fixture.LayoutType("System.IntPtr"),
                fixture.Methods["GenericUtil.Identity"].GetGenericArguments()[0],
            }
        )
        {
            var (body, _) = RecoverArrayStride(fixture, element);
            Check(
                body.Blocks.SelectMany(b => b.Instructions).OfType<IrLoad>().Any(),
                "Reference, native-width and open generic arrays do not acquire a fixed primitive element size"
            );
        }
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverGenericFieldClear(RecoveryFixture fixture)
    {
        var span = fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(fixture.LayoutType("System.Int32"));
        var field = span.DeclaredFields.Single(f => f.Name == "_byteOffset");
        var receiver = new IrValue(0, IrType.Int32);
        var address = new IrValue(1, IrType.Int32);
        var zero = new IrValue(2, IrType.Int32);
        var count = new IrValue(3, IrType.Int32);
        var result = new IrValue(4, IrType.Aggregate);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [receiver],
                    [
                        new IrFieldAddress(1, receiver, [field], address),
                        new IrConstant(2, zero, 0),
                        new IrConstant(3, count, 8),
                        new IrStorage(4, IrStorageOperation.MemoryFill, 0, 0, [address, zero, count], []),
                        new IrIndirectLoad(5, receiver, span, result),
                    ],
                    new IrReturn(6, [result])
                ),
            ],
            5
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new([new(AbiParameterRole.Parameter, 0, span.MakeByRefType(), false, IrType.Int32)], span, IrType.Aggregate, false)
        );
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverArrayStride(RecoveryFixture fixture, TypeInfo element)
    {
        var array = new IrValue(0, IrType.Int32);
        var klass = new IrValue(1, IrType.Int32);
        var stride = new IrValue(2, IrType.Int32);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [array],
                    [
                        new IrLoad(1, new(0, 0, 2, 4, false), array, klass),
                        new IrLoad(2, new(0, (uint)fixture.Recovery.Layout.HelperHints.ClassElementSizeOffset, 2, 4, false), klass, stride),
                    ],
                    new IrReturn(3, [stride])
                ),
            ],
            3
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new(
                [new(AbiParameterRole.Parameter, 0, element.MakeArrayType(1), false, IrType.Int32)],
                fixture.LayoutType("System.Int32"),
                IrType.Int32,
                false
            )
        );
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverZeroFields(RecoveryFixture fixture, bool nested)
    {
        var outer = fixture.LayoutType("Demo.OuterBox");
        var inner = fixture.LayoutType("Demo.InnerPair");
        var receiver = new IrValue(0, IrType.Int32);
        var zero = new IrValue(1, IrType.Int32);
        var count = new IrValue(2, IrType.Int32);
        var pointer = new IrValue(3, IrType.Int32);
        var result = new IrValue(4, IrType.Aggregate);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [receiver],
                    [
                        new IrConstant(1, zero, 0),
                        new IrConstant(2, count, 8),
                        .. nested
                            ? new IrInstruction[] { new IrFieldAddress(3, receiver, [outer.DeclaredFields[0], inner.DeclaredFields[1]], pointer) }
                            : [],
                        new IrStorage(4, IrStorageOperation.MemoryFill, 0, 0, [nested ? pointer : receiver, zero, count], []),
                        new IrIndirectLoad(5, receiver, outer, result),
                    ],
                    new IrReturn(6, [result])
                ),
            ],
            5
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new([new(AbiParameterRole.Parameter, 0, outer.MakeByRefType(), false, IrType.Int32)], outer, IrType.Aggregate, false)
        );
    }

    internal static (IrMethodBody Body, ImmutableArray<ManagedValueType> Types) RecoverStaticCopy(RecoveryFixture fixture)
    {
        var destination = new IrValue(0, IrType.Int32);
        var usage = new IrValue(1, IrType.Int32);
        var klass = new IrValue(2, IrType.Int32);
        var fields = new IrValue(3, IrType.Int32);
        var count = new IrValue(4, IrType.Int32);
        var result = new IrValue(5, IrType.Int32);
        var int32 = fixture.LayoutType("System.Int32");
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [destination],
                    [
                        new IrConstant(1, usage, UsageTypeWidget),
                        new IrLoad(2, new(0, 0, 2, 4, false), usage, klass),
                        new IrLoad(3, new(0, (uint)fixture.Recovery.Layout.ClassStaticFieldsOffset, 2, 4, false), klass, fields),
                        new IrConstant(4, count, 4),
                        new IrStorage(5, IrStorageOperation.MemoryCopy, 0, 0, [destination, fields, count], []),
                        new IrIndirectLoad(6, destination, int32, result),
                    ],
                    new IrReturn(7, [result])
                ),
            ],
            6
        );
        return RecoverBulkFixture(
            fixture,
            body,
            new([new(AbiParameterRole.Parameter, 0, int32.MakeByRefType(), false, IrType.Int32)], int32, IrType.Int32, false)
        );
    }
}
