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
    private static void VerifyTrailingReturnBufferCalls()
    {
        using var fixture = BuildFixture(runtimeTypeFixture: true, spanFixture: true);
        var identity = fixture.Methods["GenericUtil.Identity"];
        var parameter = identity.GetGenericArguments()[0];
        var wrapper = fixture.LayoutType("Demo.GenericValue`1");
        var placeholder = fixture.LayoutType("Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericType");
        var other = fixture.LayoutType("Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericStructType");
        var methods = new[] { placeholder, other }.Select(t => wrapper.MakeGenericType(t).DeclaredMethods.Single(m => m.Name == "Copy")).ToArray();
        using var scope = GenericSubstitutionScope.Enter(identity, identity.MakeGenericMethod(placeholder));
        Check(
            fixture.Frontend.TryDescribeCallSignature(methods[0], out var abi),
            "A value wrapper with a runtime-sized T field has a describable native ABI"
        );
        var arguments = abi.Parameters.Select((p, i) => new IrValue(i, p.NativeType)).ToImmutableArray();
        var openWrapper = wrapper.MakeGenericType(parameter);
        var types = new ManagedValueType[arguments.Length];
        types[0] = ManagedValueType.ByRef(openWrapper);
        types[1] = ManagedValueType.Scalar(fixture.LayoutType("System.Int32"));
        types[^2] = ManagedValueType.ByRef(openWrapper);
        var call = new IrDirectCall(1, new(0, 0x1000, null, null, [.. methods]), new([.. arguments.Select(v => v.Type)], []), arguments, [], false);
        Check(
            abi.Parameters[0].Role == AbiParameterRole.This
                && abi.Parameters[^2].Role == AbiParameterRole.ReturnBuffer
                && ManagedTypePropagation.TryResolveDirectCallee(call, fixture.Frontend, types)?.DeclaringType == openWrapper,
            "Shared instance calls bind the receiver before a trailing return buffer instead of treating the first explicit argument as this"
        );
        types[0] = ManagedValueType.Scalar(fixture.LayoutType("System.Int32"));
        Check(
            ManagedTypePropagation.TryResolveDirectCallee(call, fixture.Frontend, types) is null,
            "A trailing return buffer cannot substitute for an incompatible instance receiver"
        );

        foreach (var element in new[] { placeholder, other })
        {
            var fixedSpan = fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(element);
            var fixedIdentity = identity.MakeGenericMethod(fixedSpan);
            Check(
                fixture.Frontend.TryDescribeCallSignature(fixedSpan.DeclaredMethods.Single(m => m.Name == "Slice"), out var fixedAbi)
                    && fixedAbi.Parameters[0].Role == AbiParameterRole.ReturnBuffer
                    && fixedAbi.Parameters[1].Role == AbiParameterRole.This
                    && fixture.Frontend.TryDescribeCallSignature(fixedIdentity, out var identityAbi)
                    && identityAbi.Parameters[0].Role == AbiParameterRole.ReturnBuffer,
                "Nested fixed-width reference and pointer fields keep a shared generic struct's return buffer at the leading ABI position"
            );
            var pointerWrapper = fixture.LayoutType("System.ByReference`1").MakeGenericType(element);
            Check(
                fixture.Frontend.TryDescribeCallSignature(identity.MakeGenericMethod(pointerWrapper), out var scalarAbi)
                    && !scalarAbi.UsesReturnBuffer
                    && scalarAbi.NativeReturnType == IrType.Int32,
                "A single pointer field retains the scalar ABI even when the struct's generic argument is fully shared"
            );
        }

        var pair = fixture.LayoutType("Demo.InnerPair");
        var source = new IrValue(0, IrType.Int32);
        var destination = new IrValue(1, IrType.Int32);
        var low = new IrValue(2, IrType.Int32);
        var high = new IrValue(3, IrType.Int32);
        var body = new IrMethodBody(
            call.Target,
            new([IrType.Int32, IrType.Int32], []),
            [],
            [
                new(
                    0,
                    [source, destination],
                    [
                        new IrLoad(1, new(0, 0, 2, 4, false), source, low),
                        new IrStore(2, new(0, 0, 2, 4, false), destination, low),
                        new IrLoad(3, new(0, 4, 2, 4, false), source, high),
                        new IrStore(4, new(0, 4, 2, 4, false), destination, high),
                    ],
                    new IrReturn(5, [])
                ),
            ],
            4
        );
        var signature = new AbiMethodSignature(
            [
                new(AbiParameterRole.Parameter, 0, pair.MakeByRefType(), true, IrType.Int32),
                new(AbiParameterRole.ReturnBuffer, -1, pair, true, IrType.Int32),
            ],
            pair,
            null,
            true
        );
        ImmutableArray<ManagedValueType> copyTypes = [ManagedValueType.ByRef(pair), ManagedValueType.ByRef(pair), default, default];
        var copied = AggregateCopyRecoverer.Rewrite(body, fixture.Recovery.Layout, copyTypes, signature);
        IrVerifier.Verify(copied, IrVerificationMode.Ssa);
        Check(
            copied.Blocks[0].Instructions.OfType<IrIndirectStore>().Single().AddressOperand == destination,
            "Aggregate copies recognize a trailing return buffer as separate from caller-owned input storage"
        );
        var aliased = AggregateCopyRecoverer.Rewrite(
            body,
            fixture.Recovery.Layout,
            copyTypes,
            signature with
            {
                Parameters = [signature.Parameters[0], signature.Parameters[0]],
            }
        );
        Check(
            !aliased.Blocks[0].Instructions.OfType<IrIndirectStore>().Any(),
            "Two ordinary byrefs do not inherit the return buffer's nonaliasing guarantee"
        );
    }

    private static void VerifyRuntimeTypeShapes()
    {
        using var fixture = BuildFixture(runtimeTypeFixture: true);
        var model = fixture.Model;
        foreach (var name in new[] { "__Il2CppFullySharedGenericType", "__Il2CppFullySharedGenericStructType" })
        {
            var placeholder = model.TypesByFullName["Unity.IL2CPP.Metadata." + name];
            var array = placeholder.MakeArrayType(1);
            var identity = fixture.Methods["GenericUtil.Identity"];
            Check(
                GenericSubstitutionScope.IsFullySharedGenericPlaceholder(placeholder)
                    && new[] { array, placeholder.MakePointerType(), placeholder.MakeByRefType() }.All(t =>
                        !GenericSubstitutionScope.IsFullySharedGenericPlaceholder(t)
                        && GenericSubstitutionScope.ContainsFullySharedGenericPlaceholder(t)
                    )
                    && fixture.Frontend.TryDescribeCallSignature(identity.MakeGenericMethod(array), out var arraySignature)
                    && !arraySignature.UsesReturnBuffer
                    && arraySignature.NativeReturnType == IrType.Int32
                    && !arraySignature.Parameters.Single(p => p.Role == AbiParameterRole.Parameter).PassedByAddress
                    && fixture.Frontend.TryDescribeCallSignature(identity.MakeGenericMethod(placeholder), out var scalarSignature)
                    && scalarSignature.UsesReturnBuffer
                    && scalarSignature.Parameters.Single(p => p.Role == AbiParameterRole.Parameter).PassedByAddress,
                $"Shared placeholder {name} has an indirect ABI while its array remains an ordinary object reference"
            );
        }
        var iface = fixture.LayoutType("Demo.ICompute");
        var inherited = fixture.LayoutType("Demo.InheritedWidget");
        var implementation = fixture.LayoutType("Demo.InheritedImplementation");
        Check(
            ManagedValueType.IsAssignableToClassOrInterface(inherited, iface)
                && ManagedValueType.IsAssignableToClassOrInterface(implementation, iface)
                && ManagedValueType.Join(
                    ManagedValueType.ObjectReference(inherited),
                    ManagedValueType.ObjectReference(iface),
                    fixture.Recovery.Layout.SystemObjectType
                ) == ManagedValueType.ObjectReference(iface)
                && !ManagedValueType.IsAssignableToClassOrInterface(fixture.LayoutType("System.String"), iface),
            "Interface assignability follows base classes and interface inheritance without widening unrelated types"
        );

        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var int32 = fixture.LayoutType("System.Int32");
        var textType = fixture.LayoutType("System.String");
        var text = new IrValue(0, IrType.Int32);
        var index = new IrValue(1, IrType.Int32);
        var two = new IrValue(2, IrType.Int32);
        var scaled = new IrValue(3, IrType.Int32);
        var pointer = new IrValue(4, IrType.Int32);
        var target = new IrFunctionTarget(0, 0x1000, null, null, []);
        var textParameters = ImmutableArray.Create(new ManagedParameter(0, false, textType, text), new ManagedParameter(1, false, int32, index));
        IrMethodBody ReadString(uint displacement, uint memory, bool signed)
        {
            var value = new IrValue(5, signed ? IrType.Int64 : IrType.Int32);
            var body = new IrMethodBody(
                target,
                new([IrType.Int32, IrType.Int32], [value.Type]),
                [],
                [
                    new(
                        0,
                        [text, index],
                        [
                            new IrConstant(1, two, 2),
                            new IrNumeric(2, IrNumericOperation.Multiply, [index, two], scaled),
                            new IrNumeric(3, IrNumericOperation.Add, [text, scaled], pointer),
                            new IrLoad(4, new(memory, displacement, 1, 2, signed), pointer, value),
                        ],
                        new IrReturn(5, [value])
                    ),
                ],
                6
            );
            var types = ManagedTypePropagation.Analyze(body, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: textParameters);
            var (recovered, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types);
            IrVerifier.Verify(recovered, IrVerificationMode.Ssa);
            return recovered;
        }
        var characters = ReadString(12, 0, false).Blocks[0].Instructions;
        var signedCharacters = ReadString(12, 0, true).Blocks[0].Instructions;
        Check(
            characters.OfType<IrFieldAddress>().Any(a => a.FieldChain[^1].Name == "_firstChar")
                && characters.OfType<IrPointerOffset>().Any(p => !p.Unmanaged && p.InBytes)
                && characters.OfType<IrIndirectLoad>().Single() is { Address: 4, ValueType.FullName: "System.Char" }
                && signedCharacters.OfType<IrIndirectLoad>().Single().ValueType.FullName == "System.Int16"
                && signedCharacters.OfType<IrNumeric>().Any(n => n.Operation == IrNumericOperation.ExtendSigned)
                && ReadString(8, 0, false).Blocks[0].Instructions.OfType<IrLoad>().Any()
                && ReadString(12, 1, false).Blocks[0].Instructions.OfType<IrLoad>().Any(),
            "Inline string reads use GC-tracked character references and preserve signed extension, memory identity and read position"
        );

        var obj = new IrValue(0, IrType.Int32);
        var condition = new IrValue(1, IrType.Int32);
        var cast = new IrValue(2, IrType.Int32);
        var loaded = new IrValue(3, IrType.Int32);
        var widget = fixture.LayoutType("Demo.Widget");
        var countOffset = (uint)widget.DeclaredFields.Single(f => f.Name == "Count").Offset;
        var objectParameters = ImmutableArray.Create(
            new ManagedParameter(0, false, fixture.Recovery.Layout.SystemObjectType, obj),
            new ManagedParameter(1, false, int32, condition)
        );
        IrMethodBody CheckedJoin(bool nullableBypass) =>
            new(
                target,
                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(0, [obj, condition], [], new IrConditionalBranch(1, nullableBypass ? obj : condition, new(1, []), new(2, []))),
                    new(1, [], [new IrTypeCheck(2, IrTypeCheckKind.CastClass, obj, widget, cast)], new IrBranch(3, new(2, []))),
                    new(2, [], [new IrLoad(4, new(0, countOffset, 2, 4, false), obj, loaded)], new IrReturn(5, [loaded])),
                ],
                4
            );
        IrMethodBody Refine(IrMethodBody body)
        {
            var types = ManagedTypePropagation.Analyze(body, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: objectParameters);
            var refined = GuardAndHelperRewriter.RefineCastAliases(body, types);
            IrVerifier.Verify(refined, IrVerificationMode.Ssa);
            return refined;
        }
        var uncheckedJoin = CheckedJoin(false);
        var proven = Refine(CheckedJoin(true));
        Check(
            proven.Blocks[2].Instructions.OfType<IrTypeCheck>().Single() is { Object: var original, Result: var typed }
                && original == obj
                && proven.Blocks[2].Instructions.OfType<IrLoad>().Single().Pointer == typed
                && ReferenceEquals(uncheckedJoin, Refine(uncheckedJoin)),
            "Cast aliases cross a null bypass but never an unchecked non-null path"
        );

        var runtimeType = new IrValue(2, IrType.Int32);
        var token = new IrValue(3, IrType.Int32);
        var equal = new IrValue(4, IrType.Int32);
        var zero = new IrValue(5, IrType.Int32);
        var selected = new IrValue(6, IrType.Int32);
        var result = new IrValue(7, IrType.Int32);
        var selectedBody = new IrMethodBody(
            target,
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [obj, condition],
                    [
                        new IrManagedCall(1, IrManagedCallKind.DirectInstance, fixture.Methods["Object.GetType"], obj, [], runtimeType, false),
                        new IrTypeToken(2, widget, true, token),
                        new IrNumeric(3, IrNumericOperation.Equal, [runtimeType, token], equal),
                        new IrConstant(4, zero, 0),
                        new IrSelect(5, equal, obj, zero, selected),
                        new IrLoad(6, new(0, countOffset, 2, 4, false), selected, result),
                    ],
                    new IrReturn(7, [result])
                ),
            ],
            8
        );
        var selectedRefined = Refine(selectedBody);
        Check(
            selectedRefined.Blocks[0].Instructions.OfType<IrSelect>().Single() == selectedBody.Blocks[0].Instructions.OfType<IrSelect>().Single()
                && selectedRefined.Blocks[0].Instructions.OfType<IrTypeCheck>().Single()
                    is { Kind: IrTypeCheckKind.CastClass, Object: var checkedSelect }
                && checkedSelect == selected,
            "Exact-type selects retain their equality test so derived instances do not become accepted by isinst"
        );
    }
}
