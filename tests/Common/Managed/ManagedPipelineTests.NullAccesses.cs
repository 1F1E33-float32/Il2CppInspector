using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyNullAccessJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture();
        var widget = fixture.Model.TypesByFullName["Demo.Widget"];
        var integer = fixture.Model.TypesByFullName["System.Int32"];
        var count = widget.DeclaredFields.Single(static f => f.Name == "Count");
        var shared = widget.DeclaredFields.Single(static f => f.Name == "SharedTotal");
        var context = fixture.Methods["Widget.Eval"];
        var instance = new IrValue(0, IrType.Int32);
        var value = new IrValue(1, IrType.Int32);
        var address = new IrValue(2, IrType.Int32);
        var zero = new IrValue(3, IrType.Int32);
        var result = new IrValue(4, IrType.Int32);
        ImmutableArray<ManagedParameter> parameters = [new(0, false, widget, instance), new(1, false, integer, value)];
        IrMethodBody MakeBody(bool nonNull = false, bool bypass = false, uint offset = 12, uint memory = 0) =>
            new(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(0, [instance, value], [], new IrConditionalBranch(1, instance, new(nonNull ? 1 : 2, []), new(nonNull ? 2 : 1, []))),
                    new(
                        1,
                        [],
                        [
                            new IrStaticFieldStore(2, [shared], value),
                            new IrConstant(3, address, offset),
                            new IrStore(4, new(memory, 0, 2, 4, false), address, value),
                            new IrConstant(5, zero, 0),
                            new IrStaticFieldStore(6, [shared], zero),
                        ],
                        new IrReturn(7, [value])
                    ),
                    new(2, [], [new IrFieldLoad(8, instance, [count], result)], bypass ? new IrBranch(9, new(1, [])) : new IrReturn(9, [result])),
                ],
                5
            );
        var original = MakeBody();
        var body = GuardAndHelperRewriter.RecoverNullAccesses(original, Analyze(original), fixture.Recovery.Layout);
        Check(
            body.Blocks.Any(static b => b.Terminator is IrThrowRuntimeException { Kind: RuntimeExceptionKind.NullReference })
                && body.Blocks.SelectMany(static b => b.Instructions).OfType<IrStaticFieldStore>().Count() == 1,
            "A folded null-field access restores the fault after earlier effects and removes only the unreachable suffix"
        );
        foreach (var rejected in new[] { MakeBody(nonNull: true), MakeBody(bypass: true), MakeBody(offset: 9), MakeBody(memory: 1) })
            Check(
                ReferenceEquals(rejected, GuardAndHelperRewriter.RecoverNullAccesses(rejected, Analyze(rejected), fixture.Recovery.Layout)),
                "Null-address recovery rejects non-null paths, bypass predecessors, an unmatched field offset and another memory"
            );

        var module = new ModuleDefUser(
            "NullAccess.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("NullAccess", new Version(1, 0)).Modules.Add(module);
        var definition = new TypeDefUser("Demo", "Widget", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        definition.Fields.Add(new FieldDefUser("Count", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        definition.Fields.Add(
            new FieldDefUser("SharedTotal", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public | FieldAttributes.Static)
        );
        module.Types.Add(definition);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Definitions.Add(widget, definition);
        var method = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, new ClassSig(definition), module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static
        );
        definition.Methods.Add(method);
        var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
            new(context, body, integer, parameters, [], Analyze(body)),
            method,
            resolver
        );
        Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Null-access kernel emits validated CIL", emitted));
        method.Body = emitted.Body;
        var bridge = new MethodDefUser(
            "Bridge",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Object, module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static
        )
        {
            Body = new CilBody(),
        };
        definition.Methods.Add(bridge);
        foreach (
            var instruction in new[]
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Castclass.ToInstruction(definition),
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Call.ToInstruction(method),
                OpCodes.Ret.ToInstruction(),
            }
        )
            bridge.Body.Instructions.Add(instruction);
        foreach (var indirect in new[] { false, true })
        {
            var candidate = new IrValue(0, IrType.Int32);
            var fallback = new IrValue(1, IrType.Int32);
            var choose = new IrValue(2, IrType.Int32);
            var checkedValue = new IrValue(3, IrType.Int32);
            var joined = new IrValue(4, IrType.Int32);
            var loaded = new IrValue(5, IrType.Int32);
            ImmutableArray<ManagedParameter> args =
            [
                new(0, false, fixture.Model.TypesByFullName["System.Object"], candidate),
                new(1, false, widget, fallback),
                new(2, false, integer, choose),
            ];
            var guarded = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(0, [candidate, fallback, choose], [], new IrConditionalBranch(1, choose, new(1, []), new(2, [fallback]))),
                    new(
                        1,
                        [],
                        [new IrTypeCheck(2, IrTypeCheckKind.IsInst, candidate, widget, checkedValue)],
                        new IrConditionalBranch(3, checkedValue, indirect ? new(4, []) : new(2, [candidate]), new(3, []))
                    ),
                    new(2, [joined], [new IrLoad(4, new(0, 12, 2, 4, false), joined, loaded)], new IrReturn(5, [loaded])),
                    new(3, [], [], new IrThrowRuntimeException(6, RuntimeExceptionKind.InvalidCast)),
                    .. indirect ? new[] { new IrBlock(4, [], [], new IrBranch(7, new(2, [candidate]))) } : [],
                ],
                6
            );
            var refined = GuardAndHelperRewriter.RefineCheckedReceivers(guarded, CastTypes(guarded));
            var (recovered, _) = MemoryAndCallRecoverer.Recover(refined, fixture.Frontend, fixture.Recovery.Layout, CastTypes(refined));
            Check(
                recovered.Blocks.SelectMany(static b => b.Instructions).OfType<IrFieldLoad>().Any(f => f.FieldChain.SequenceEqual([count])),
                "Successful type checks retain the narrowed object through direct and forwarded join arguments"
            );
            var read = new MethodDefUser(
                "Checked" + indirect,
                MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Object, new ClassSig(definition), module.CorLibTypes.Int32),
                MethodAttributes.Public | MethodAttributes.Static
            );
            definition.Methods.Add(read);
            var emission = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
                new(context, recovered, integer, args, [], CastTypes(recovered)),
                read,
                resolver
            );
            Check(emission.Status == EmissionStatus.Emitted, FormatEmissionMessage("Checked join emits valid CIL", emission));
            read.Body = emission.Body;
            var bridgeMethod = new MethodDefUser(
                "CheckedBridge" + indirect,
                MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Object, module.CorLibTypes.Object, module.CorLibTypes.Int32),
                MethodAttributes.Public | MethodAttributes.Static
            )
            {
                Body = new CilBody(),
            };
            definition.Methods.Add(bridgeMethod);
            foreach (
                var instruction in new[]
                {
                    OpCodes.Ldarg_0.ToInstruction(),
                    OpCodes.Ldarg_1.ToInstruction(),
                    OpCodes.Castclass.ToInstruction(definition),
                    OpCodes.Ldarg_2.ToInstruction(),
                    OpCodes.Call.ToInstruction(read),
                    OpCodes.Ret.ToInstruction(),
                }
            )
                bridgeMethod.Body.Instructions.Add(instruction);

            ImmutableArray<ManagedValueType> CastTypes(IrMethodBody candidateBody) =>
                ManagedTypePropagation.Analyze(candidateBody, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: args);
        }
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("NullAccess", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var runtime = assembly.GetType(definition.FullName);
            var run = runtime.GetMethod("Bridge").CreateDelegate<Func<object, int, int>>();
            var target = RuntimeHelpers.GetUninitializedObject(runtime);
            runtime.GetField("Count").SetValue(target, -71);
            runtime.GetField("SharedTotal").SetValue(null, 17);
            Check(
                run(target, 123) == -71 && (int)runtime.GetField("SharedTotal").GetValue(null) == 17,
                "The non-null path retains its field result and does not execute fault-path effects"
            );
            Check(
                TestAssert.Throws<NullReferenceException>(() => run(null, 123)) && (int)runtime.GetField("SharedTotal").GetValue(null) == 123,
                "The null path throws at the folded field access after its first write and before its unreachable second write"
            );
            foreach (var indirect in new[] { false, true })
            {
                var checkedRead = runtime.GetMethod("CheckedBridge" + indirect).CreateDelegate<Func<object, object, int, int>>();
                Check(
                    checkedRead(target, null, 1) == -71 && checkedRead(new object(), target, 0) == -71,
                    "Checked join arguments preserve the successful receiver and allow an unselected object of a different type"
                );
                Check(
                    TestAssert.Throws<InvalidCastException>(() => checkedRead(new object(), target, 1))
                        && TestAssert.Throws<InvalidCastException>(() => checkedRead(null, target, 1)),
                    "Checked join recovery retains the original failure path for incompatible and null receivers"
                );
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
