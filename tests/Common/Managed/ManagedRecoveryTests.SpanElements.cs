using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static RecoveredMethodBody RecoverSpanElements(
        RecoveryFixture fixture,
        bool fill,
        bool wrongStride = false,
        bool narrow = false,
        bool recursive = false,
        bool signedByteRead = false
    )
    {
        var method = fixture.Methods["GenericUtil.Identity"];
        var element = signedByteRead ? fixture.Model.TypesByFullName["System.Byte"] : method.GetGenericArguments()[0];
        var span = fixture.Model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(element);
        var pointerField = span.DeclaredFields.Single(f => f.Name == "_pointer");
        var valueField = pointerField.FieldType.DeclaredFields.Single();
        var source = new IrValue(0, IrType.Int32);
        var index = new IrValue(1, IrType.Int32);
        var value = new IrValue(2, IrType.Int32);
        var pointer = new IrValue(3, IrType.Int32);
        var shift = new IrValue(4, IrType.Int32);
        var scaled = new IrValue(5, IrType.Int32);
        var address = new IrValue(6, IrType.Int32);
        var read = new IrValue(7, IrType.Int32);
        var zero = new IrValue(8, IrType.Int32);
        var one = new IrValue(9, IrType.Int32);
        var length = new IrValue(10, IrType.Int32);
        var next = new IrValue(11, IrType.Int32);
        var more = new IrValue(12, IrType.Int32);
        ImmutableArray<IrInstruction> access =
        [
            new IrConstant(
                3,
                shift,
                signedByteRead ? 0UL
                    : wrongStride ? 1UL
                    : 2UL
            ),
            new IrNumeric(4, IrNumericOperation.ShiftLeft, [index, shift], scaled),
            new IrNumeric(5, IrNumericOperation.Add, [pointer, scaled], address),
            new IrStore(
                6,
                new(
                    0,
                    fill ? 0u : 4u,
                    0,
                    signedByteRead ? 1
                        : narrow ? 2
                        : 4,
                    false
                ),
                address,
                value
            ),
        ];
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32], fill ? [] : [IrType.Int32]),
            [],
            fill
                ?
                [
                    new(
                        0,
                        [source, length, value],
                        [new IrFieldLoad(1, source, [pointerField, valueField], pointer), new IrConstant(2, zero, 0), new IrConstant(2, one, 1)],
                        new IrConditionalBranch(2, length, new(1, [zero]), new(2, []))
                    ),
                    new(
                        1,
                        [index],
                        [
                            .. access,
                            new IrNumeric(7, IrNumericOperation.Add, [index, one], next),
                            new IrNumeric(8, IrNumericOperation.LessUnsigned, [next, length], more),
                        ],
                        new IrConditionalBranch(9, more, new(1, [next]), new(2, []))
                    ),
                    new(2, [], [], new IrReturn(10, [])),
                ]
                :
                [
                    new(
                        0,
                        [source, index, value],
                        [
                            new IrFieldLoad(1, source, [pointerField, valueField], pointer),
                            .. access,
                            new IrLoad(7, new(0, 4, 0, signedByteRead ? 1 : 4, signedByteRead), address, read),
                        ],
                        new IrReturn(8, [read])
                    ),
                ],
            14
        );
        var parameters = ImmutableArray.Create(
            new ManagedParameter(0, false, span, source),
            new ManagedParameter(1, false, fixture.Model.TypesByFullName["System.Int32"], body.Blocks[0].Parameters[1]),
            new ManagedParameter(2, false, element, value)
        );
        using var scope = GenericSubstitutionScope.Enter(method, fixture.GenericIdentityObject);
        var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
        body = MemoryAndCallRecoverer.RecoverSpanElementAccesses(
            body,
            types,
            fixture.Recovery.Layout,
            recursive ? fixture.Methods["GenericUtil.Uninstantiated"] : method
        );
        types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
        IrVerifier.Verify(body, IrVerificationMode.Ssa);
        return new(method, body, fill ? fixture.Model.TypesByFullName["System.Void"] : element, parameters, [], types);
    }

    private static void VerifySpanElements()
    {
        using var fixture = BuildFixture(spanElementsFixture: true);
        var signed = RecoverSpanElements(fixture, false, signedByteRead: true);
        Check(
            signed.Body.Blocks.SelectMany(b => b.Instructions).OfType<IrLoad>().Single().Access.SignExtend,
            "A signed byte read from an unsigned span retains its sign extension instead of becoming a byte-valued load"
        );
        foreach (var (wrongStride, narrow, recursive) in new[] { (true, false, false), (false, true, false), (false, false, true) })
        {
            var recovered = RecoverSpanElements(fixture, true, wrongStride, narrow, recursive);
            Check(
                recovered.Body.Blocks.SelectMany(b => b.Instructions).Any(i => i is IrStore)
                    && !recovered.Body.Blocks.SelectMany(b => b.Instructions).OfType<IrManagedCall>().Any(),
                "Span element recovery rejects the wrong stride, partial elements and a recursive reference accessor"
            );
        }
    }
}
