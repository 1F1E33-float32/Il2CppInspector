using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private delegate ReadOnlySpan<T> ConstructSpan<T>(ref T first, int length);
    private delegate ReadOnlySpan<int> ConstructArraySpan(int[] array, int unused);

    private static void VerifySpanConstructionJitExecution()
    {
        foreach (var (pattern, packedLength) in new[] { (1, -1), (2, -1), (1, 0), (1, 3) })
        {
            using var fixture = ManagedRecoveryTests.BuildFixture(spanConstructionPattern: pattern);
            var context = fixture.Methods["GenericUtil.Identity"];
            var int32 = fixture.Model.TypesByFullName["System.Int32"];
            var element = pattern == 1 ? context.GetGenericArguments()[0] : int32;
            var span = fixture.Model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(element);
            var layout = fixture.Recovery.Layout;
            var first = new IrValue(0, IrType.Int32);
            var suppliedLength = new IrValue(1, IrType.Int32);
            var destination = new IrValue(2, IrType.Int32);
            var offset = new IrValue(3, IrType.Int32);
            var pointer = new IrValue(4, IrType.Int32);
            var length = new IrValue(5, IrType.Int32);
            var low = new IrValue(6, IrType.Int64);
            var high = new IrValue(7, IrType.Int64);
            var shift = new IrValue(8, IrType.Int64);
            var shifted = new IrValue(9, IrType.Int64);
            var packed = new IrValue(10, IrType.Int64);
            var result = new IrValue(11, IrType.Aggregate);
            ImmutableArray<ManagedParameter> parameters =
            [
                new(0, false, pattern == 1 ? element.MakeByRefType() : element.MakeArrayType(1), first),
                new(1, false, int32, suppliedLength),
            ];
            IrMethodBody MakeBody(bool wrongLength = false, bool interior = false) =>
                new(
                    new(0, 0x1000, null, null, []),
                    new([IrType.Int32, IrType.Int32], [IrType.Aggregate]),
                    [],
                    [
                        new(
                            0,
                            [first, suppliedLength],
                            [
                                new IrSlotAddress(1, 0, span, destination),
                                .. pattern == 2
                                    ? new IrInstruction[]
                                    {
                                        new IrConstant(2, offset, (ulong)layout.ArrayHeaderSize + (interior ? 4UL : 0UL)),
                                        new IrNumeric(3, IrNumericOperation.Add, [first, offset], pointer),
                                        new IrArrayLength(4, first, length),
                                    }
                                    : [],
                                new IrNumeric(5, IrNumericOperation.ExtendUnsigned, [pattern == 1 ? first : pointer], low),
                                new IrNumeric(6, IrNumericOperation.ExtendUnsigned, [pattern == 1 || wrongLength ? suppliedLength : length], high),
                                new IrConstant(7, shift, 32),
                                packedLength >= 0
                                    ? new IrConstant(8, shifted, (ulong)packedLength << 32)
                                    : new IrNumeric(8, IrNumericOperation.ShiftLeft, [high, shift], shifted),
                                new IrNumeric(9, IrNumericOperation.Or, [low, shifted], packed),
                                new IrStore(10, new(0, 0, 2, 8, false), destination, packed),
                                new IrSlotLoad(11, 0, span, result),
                            ],
                            new IrReturn(12, [result])
                        ),
                    ],
                    12
                );

            using var scope = pattern == 1 ? GenericSubstitutionScope.Enter(context, fixture.GenericIdentityObject) : null;
            var original = MakeBody();
            var types = Analyze(original);
            var (body, changed) = MemoryAndCallRecoverer.Recover(original, fixture.Frontend, layout, types, context);
            Check(
                changed && !body.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrStore),
                "Packed spans recover through an accessible public factory or an exact whole-array constructor"
            );
            body = RecoveryFinalizer.SimplifyGraph(body);
            var call = body.Blocks.SelectMany(static b => b.Instructions).OfType<IrManagedCall>().Single();
            if (pattern == 1)
            {
                var (recursive, _) = MemoryAndCallRecoverer.Recover(original, fixture.Frontend, layout, types, call.Method);
                Check(
                    recursive.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrStore),
                    "Span construction does not replace a factory implementation with a recursive call to itself"
                );
            }
            else
                foreach (var rejected in new[] { MakeBody(wrongLength: true), MakeBody(interior: true) })
                {
                    var (unchanged, _) = MemoryAndCallRecoverer.Recover(rejected, fixture.Frontend, layout, Analyze(rejected), context);
                    Check(
                        unchanged.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrStore),
                        "Whole-array span construction rejects an independent length or an interior starting address"
                    );
                }

            var module = new ModuleDefUser(
                "SpanConstruction.dll",
                Guid.NewGuid(),
                new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
            )
            {
                Kind = ModuleKind.Dll,
            };
            new AssemblyDefUser("SpanConstruction", new Version(1, 0)).Modules.Add(module);
            var owner = new TypeDefUser("Demo", "SpanConstruction", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
            module.Types.Add(owner);
            var resolver = new RuntimeCorLibResolver(module);
            var method = new MethodDefUser(
                "Create",
                MethodSig.CreateStatic(resolver.ResolveTypeSig(span), parameters.Select(p => resolver.ResolveTypeSig(p.ParameterType)).ToArray()),
                MethodAttributes.Public | MethodAttributes.Static
            );
            if (pattern == 1)
            {
                method.MethodSig.CallingConvention |= dnlib.DotNet.CallingConvention.Generic;
                method.MethodSig.GenParamCount = 1;
                method.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
                resolver.Methods[call.Method] = new MethodSpecUser(
                    (IMethodDefOrRef)module.Import(typeof(MemoryMarshal).GetMethod("CreateReadOnlySpan")),
                    new GenericInstMethodSig(new GenericMVar(0))
                );
            }
            else
                resolver.Methods[call.Method] = new MemberRefUser(
                    module,
                    ".ctor",
                    MethodSig.CreateInstance(module.CorLibTypes.Void, new SZArraySig(new GenericVar(0))),
                    resolver.ResolveType(span)
                );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(layout).Emit(
                new(context, body, span, parameters, [new(0, 0, 8, span, true)], Analyze(body)),
                method,
                resolver
            );
            Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Accessible span construction emits validated CIL", emitted));
            method.Body = emitted.Body;
            using var bytes = new MemoryStream();
            module.Write(bytes);
            bytes.Position = 0;
            var loadContext = new AssemblyLoadContext("SpanConstruction", isCollectible: true);
            try
            {
                var assembly = loadContext.LoadFromStream(bytes);
                var create = assembly.GetType(owner.FullName).GetMethod("Create");
                if (pattern == 1)
                {
                    Verify<byte>(0x17, 0xAA);
                    Verify<long>(long.MinValue, long.MaxValue);
                    Verify<object>(new object(), new object());
                    Verify<SpanReferencePair>(new(new object(), 17), new(new object(), -91));
                }
                else
                {
                    var construct = create.CreateDelegate<ConstructArraySpan>();
                    var correct = true;
                    foreach (var count in new[] { 0, 1, 7, 16 })
                    {
                        var array = Enumerable.Range(0, count).ToArray();
                        var recovered = construct(array, -123);
                        correct &= recovered.SequenceEqual(array);
                        if (count != 0)
                        {
                            array[0] = -777;
                            correct &= recovered[0] == -777;
                        }
                    }
                    Check(correct, "Recovered whole-array spans preserve empty arrays, runtime length and backing storage identity");
                }
                void Verify<T>(T before, T after)
                {
                    var construct = create.MakeGenericMethod(typeof(T)).CreateDelegate<ConstructSpan<T>>();
                    var correct = true;
                    foreach (var count in new[] { 0, 1, 7, 16 })
                    {
                        var array = Enumerable.Repeat(before, count + 8).ToArray();
                        var recovered = construct(ref array[2], count);
                        GC.Collect();
                        array[2] = after;
                        var expectedLength = packedLength >= 0 ? packedLength : count;
                        correct &=
                            recovered.Length == expectedLength && (expectedLength == 0 || EqualityComparer<T>.Default.Equals(recovered[0], after));
                        correct &= recovered.Length < 2 || EqualityComparer<T>.Default.Equals(recovered[1], before);
                    }
                    Check(correct, $"Span factories preserve GC-tracked references, element size and source displacement for {typeof(T).Name}");
                }
            }
            finally
            {
                loadContext.Unload();
            }

            ImmutableArray<ManagedValueType> Analyze(IrMethodBody body) =>
                ManagedTypePropagation.Analyze(body, context, fixture.Frontend, layout, managedParameters: parameters);
        }
    }
}
