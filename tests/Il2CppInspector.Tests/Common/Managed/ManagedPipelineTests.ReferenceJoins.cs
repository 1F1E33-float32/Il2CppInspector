using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private delegate ReadOnlySpan<T> JoinReferenceSpan<T>(ref T first, int length, int selected);

    private static void VerifyReferenceJoinJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(spanConstructionPattern: 1);
        var context = fixture.Methods["GenericUtil.Identity"];
        var element = context.GetGenericArguments()[0];
        var integer = fixture.Model.TypesByFullName["System.Int32"];
        var span = fixture.Model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(element);
        var pointer = new IrValue(0, IrType.Int32);
        var length = new IrValue(1, IrType.Int32);
        var selected = new IrValue(2, IrType.Int32);
        var slot = new IrValue(3, IrType.Int32);
        var extended = new IrValue(4, IrType.Int64);
        var zero = new IrValue(5, IrType.Int64);
        var emptyLength = new IrValue(6, IrType.Int32);
        var joined = new IrValue(7, IrType.Int64);
        var joinedLength = new IrValue(8, IrType.Int32);
        var high = new IrValue(9, IrType.Int64);
        var shift = new IrValue(10, IrType.Int64);
        var shifted = new IrValue(11, IrType.Int64);
        var packed = new IrValue(12, IrType.Int64);
        var result = new IrValue(13, IrType.Aggregate);
        ImmutableArray<ManagedParameter> parameters =
        [
            new(0, false, element.MakeByRefType(), pointer),
            new(1, false, integer, length),
            new(2, false, integer, selected),
        ];
        var original = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [pointer, length, selected],
                    [new IrSlotAddress(1, 0, span, slot)],
                    new IrConditionalBranch(2, selected, new(1, []), new(2, []))
                ),
                new(1, [], [new IrNumeric(3, IrNumericOperation.ExtendUnsigned, [pointer], extended)], new IrBranch(4, new(3, [extended, length]))),
                new(2, [], [new IrConstant(5, zero, 0), new IrConstant(6, emptyLength, 0)], new IrBranch(7, new(3, [zero, emptyLength]))),
                new(
                    3,
                    [joined, joinedLength],
                    [
                        new IrNumeric(8, IrNumericOperation.ExtendUnsigned, [joinedLength], high),
                        new IrConstant(9, shift, 32),
                        new IrNumeric(10, IrNumericOperation.ShiftLeft, [high, shift], shifted),
                        new IrNumeric(11, IrNumericOperation.Or, [joined, shifted], packed),
                        new IrStore(12, new(0, 0, 2, 8, false), slot, packed),
                        new IrSlotLoad(13, 0, span, result),
                    ],
                    new IrReturn(14, [result])
                ),
            ],
            14
        );
        using var scope = GenericSubstitutionScope.Enter(context, fixture.GenericIdentityObject);
        var sharedEdge = new IrEdge(3, [extended, length]);
        var switched = original with
        {
            Blocks =
            [
                original.Blocks[0] with
                {
                    Instructions = original
                        .Blocks[0]
                        .Instructions.AddRange(original.Blocks[1].Instructions)
                        .AddRange(original.Blocks[2].Instructions),
                    Terminator = new IrSwitch(7, selected, [sharedEdge, sharedEdge], new(3, [zero, emptyLength])),
                },
                original.Blocks[3],
            ],
        };
        var switchJoin = MemoryAndCallRecoverer.RecoverExtendedReferenceJoins(switched, Analyze(switched));
        IrVerifier.Verify(switchJoin, IrVerificationMode.Ssa);
        Check(!ReferenceEquals(switched, switchJoin), "Reference joins preserve switch edges even when several cases share the same edge instance");
        foreach (var mode in new[] { 0, 1, 2 })
        {
            var rejected = original with
            {
                Blocks =
                    mode == 2
                        ? original.Blocks.SetItem(
                            2,
                            original.Blocks[2] with
                            {
                                Instructions = original.Blocks[2].Instructions.SetItem(0, new IrConstant(5, zero, 1)),
                            }
                        )
                        : original.Blocks.SetItem(
                            1,
                            original.Blocks[1] with
                            {
                                Instructions =
                                [
                                    new IrNumeric(
                                        3,
                                        mode == 0 ? IrNumericOperation.ExtendSigned : IrNumericOperation.ExtendUnsigned,
                                        [mode == 0 ? pointer : length],
                                        extended
                                    ),
                                ],
                            }
                        ),
            };
            Check(
                ReferenceEquals(rejected, MemoryAndCallRecoverer.RecoverExtendedReferenceJoins(rejected, Analyze(rejected))),
                "Reference join recovery rejects sign extension, scalar arguments and nonzero integer addresses"
            );
        }
        var body = MemoryAndCallRecoverer.RecoverExtendedReferenceJoins(original, Analyze(original));
        var joinedBody = body;
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var (rewritten, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, Analyze(body), context);
            if (!changed)
                break;
            body = RecoveryFinalizer.SimplifyGraph(rewritten);
        }
        var call = body.Blocks.SelectMany(static b => b.Instructions).OfType<IrManagedCall>().Single();
        Check(
            !ReferenceEquals(original, joinedBody)
                && !body
                    .Blocks.SelectMany(static b => b.Instructions)
                    .Any(static i => i is IrStore || i is IrNumeric { Operation: IrNumericOperation.ExtendUnsigned }),
            "A zero-extended reference join restores a typed span factory without any integer pointer encoding"
        );
        var module = new ModuleDefUser(
            "ReferenceJoins.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("ReferenceJoins", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "ReferenceJoins", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Methods[call.Method] = new MethodSpecUser(
            (IMethodDefOrRef)module.Import(typeof(MemoryMarshal).GetMethod("CreateReadOnlySpan")),
            new GenericInstMethodSig(new GenericMVar(0))
        );
        var method = new MethodDefUser(
            "Create",
            MethodSig.CreateStatic(resolver.ResolveTypeSig(span), parameters.Select(p => resolver.ResolveTypeSig(p.ParameterType)).ToArray()),
            MethodAttributes.Public | MethodAttributes.Static
        );
        method.MethodSig.CallingConvention |= dnlib.DotNet.CallingConvention.Generic;
        method.MethodSig.GenParamCount = 1;
        method.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
        owner.Methods.Add(method);
        var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
            new(context, body, span, parameters, [new(0, 0, 8, span, true)], Analyze(body)),
            method,
            resolver
        );
        Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Extended reference join emits validated CIL", emitted));
        method.Body = emitted.Body;
        var construction = method.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && i.Operand is IMethod m && m.Name == "CreateReadOnlySpan");
        var at = method.Body.Instructions.IndexOf(construction) + 1;
        foreach (
            var instruction in new[]
            {
                OpCodes.Call.ToInstruction(module.Import(typeof(GC).GetProperty("MaxGeneration").GetMethod)),
                Instruction.CreateLdcI4((int)GCCollectionMode.Forced),
                OpCodes.Ldc_I4_1.ToInstruction(),
                OpCodes.Ldc_I4_1.ToInstruction(),
                OpCodes.Call.ToInstruction(
                    module.Import(typeof(GC).GetMethod("Collect", [typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool)]))
                ),
            }
        )
            method.Body.Instructions.Insert(at++, instruction);
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("ReferenceJoins", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var factory = assembly.GetType(owner.FullName).GetMethod("Create");
            Verify<byte>(17, 241);
            Verify<long>(long.MinValue, long.MaxValue);
            Verify<object>(new object(), new object());
            Verify<SpanReferencePair>(new(new object(), 17), new(new object(), -91));
            void Verify<T>(T before, T after)
            {
                var create = factory.MakeGenericMethod(typeof(T)).CreateDelegate<JoinReferenceSpan<T>>();
                foreach (var count in new[] { 0, 1, 3 })
                foreach (var select in new[] { 0, 1, -1 })
                {
                    var array = Enumerable.Repeat(before, 3).ToArray();
                    var recovered = create(ref array[0], count, select);
                    var expected = select == 0 ? 0 : count;
                    array[0] = after;
                    Check(
                        recovered.Length == expected && (expected == 0 || EqualityComparer<T>.Default.Equals(recovered[0], after)),
                        "Reference joins preserve null paths, generic element sizes and backing storage identity across a compacting GC"
                    );
                }
            }
        }
        finally
        {
            loadContext.Unload();
        }

        ImmutableArray<ManagedValueType> Analyze(IrMethodBody candidate) =>
            ManagedTypePropagation.Analyze(candidate, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
    }
}
