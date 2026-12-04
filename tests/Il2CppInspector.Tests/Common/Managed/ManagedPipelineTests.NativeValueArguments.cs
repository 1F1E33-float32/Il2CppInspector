using System.Collections.Immutable;
using System.Runtime.Loader;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyNativeValueArgumentJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(fieldRvaFixture: true, spanFixture: true);
        var pair = fixture.Model.TypesByFullName["Demo.InnerPair"];
        var method = fixture.Methods["Widget.MakePair"];
        var helper = fixture.Methods["Widget.AcceptFieldToken"];
        var signature = fixture.Frontend.BindMethodSignature(method);
        var arguments = signature.Parameters.Select((p, i) => new IrValue(i, p.NativeType)).ToImmutableArray();
        var input = arguments[
            signature.Parameters.IndexOf(signature.Parameters.Single(static p => p.Role == AbiParameterRole.Parameter && p.ParameterIndex == 0))
        ];
        var buffer = arguments[signature.Parameters.IndexOf(signature.Parameters.Single(static p => p.Role == AbiParameterRole.ReturnBuffer))];
        var loaded = new IrValue(arguments.Length, IrType.Aggregate);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, [method]),
            new([.. arguments.Select(static a => a.Type)], []),
            [],
            [
                new(
                    0,
                    arguments,
                    [
                        new IrManagedCall(1, IrManagedCallKind.Static, helper, null, [input], null, false),
                        new IrManagedCall(2, IrManagedCallKind.Static, helper, null, [input], null, false),
                        new IrIndirectLoad(3, input, pair, loaded),
                        new IrIndirectStore(4, buffer, pair, loaded),
                    ],
                    new IrReturn(5, [])
                ),
            ],
            arguments.Length + 1
        );
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, body);
        Check(
            recovered.Status == RecoveryStatus.Complete && recovered.Body.LocalSlots.Any(s => s.SlotType == pair),
            "A native by-value aggregate passed to void* retains a local address for both calls and subsequent reads"
        );
        var module = new ModuleDefUser(
            "NativeValueArguments.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("NativeValueArguments", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "Kernels", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        var definition = new TypeDefUser("Demo", "Pair", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
        };
        foreach (var name in new[] { "X", "Y" })
            definition.Fields.Add(new FieldDefUser(name, new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        module.Types.Add(owner);
        module.Types.Add(definition);
        var calls = new FieldDefUser("Calls", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public | FieldAttributes.Static);
        var last = new FieldDefUser("Address", new FieldSig(module.CorLibTypes.IntPtr), FieldAttributes.Public | FieldAttributes.Static);
        var mismatch = new FieldDefUser("Mismatch", new FieldSig(module.CorLibTypes.Boolean), FieldAttributes.Public | FieldAttributes.Static);
        owner.Fields.Add(calls);
        owner.Fields.Add(last);
        owner.Fields.Add(mismatch);
        var mutate = new MethodDefUser(
            "Mutate",
            MethodSig.CreateStatic(module.CorLibTypes.Void, new PtrSig(module.CorLibTypes.Void)),
            MethodAttributes.Public | MethodAttributes.Static
        )
        {
            Body = new CilBody(),
        };
        owner.Methods.Add(mutate);
        var storeAddress = OpCodes.Ldarg_0.ToInstruction();
        foreach (
            var instruction in new[]
            {
                OpCodes.Ldsfld.ToInstruction(calls),
                OpCodes.Brfalse.ToInstruction(storeAddress),
                OpCodes.Ldsfld.ToInstruction(last),
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ceq.ToInstruction(),
                OpCodes.Ldc_I4_0.ToInstruction(),
                OpCodes.Ceq.ToInstruction(),
                OpCodes.Stsfld.ToInstruction(mismatch),
                storeAddress,
                OpCodes.Stsfld.ToInstruction(last),
                OpCodes.Ldsfld.ToInstruction(calls),
                OpCodes.Ldc_I4_1.ToInstruction(),
                OpCodes.Add.ToInstruction(),
                OpCodes.Stsfld.ToInstruction(calls),
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Dup.ToInstruction(),
                OpCodes.Ldind_I4.ToInstruction(),
                OpCodes.Ldc_I4_1.ToInstruction(),
                OpCodes.Add.ToInstruction(),
                OpCodes.Stind_I4.ToInstruction(),
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldc_I4_4.ToInstruction(),
                OpCodes.Conv_I.ToInstruction(),
                OpCodes.Add.ToInstruction(),
                OpCodes.Dup.ToInstruction(),
                OpCodes.Ldind_I4.ToInstruction(),
                Instruction.CreateLdcI4(0x11223344),
                OpCodes.Xor.ToInstruction(),
                OpCodes.Stind_I4.ToInstruction(),
                OpCodes.Ret.ToInstruction(),
            }
        )
            mutate.Body.Instructions.Add(instruction);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Definitions.Add(pair, definition);
        resolver.Methods.Add(helper, mutate);
        var run = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(new ValueTypeSig(definition), new ValueTypeSig(definition), module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static
        );
        owner.Methods.Add(run);
        var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(recovered.Body, run, resolver);
        Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Addressed value arguments emit validated CIL", emitted));
        run.Body = emitted.Body;
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("NativeValueArguments", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var runtime = assembly.GetType(owner.FullName);
            var runtimePair = assembly.GetType(definition.FullName);
            foreach (var x in new[] { 0, -1, 17, int.MinValue, int.MaxValue })
            foreach (var y in new[] { 0, -1, 0x12345678, int.MinValue, int.MaxValue })
            {
                var value = Activator.CreateInstance(runtimePair);
                runtimePair.GetField("X").SetValue(value, x);
                runtimePair.GetField("Y").SetValue(value, y);
                runtime.GetField("Calls").SetValue(null, 0);
                runtime.GetField("Mismatch").SetValue(null, false);
                var result = runtime.GetMethod("Run").Invoke(null, [value, 0]);
                Check(
                    (int)runtimePair.GetField("X").GetValue(result) == unchecked(x + 2)
                        && (int)runtimePair.GetField("Y").GetValue(result) == y
                        && (int)runtimePair.GetField("X").GetValue(value) == x
                        && (int)runtimePair.GetField("Y").GetValue(value) == y
                        && (int)runtime.GetField("Calls").GetValue(null) == 2
                        && !(bool)runtime.GetField("Mismatch").GetValue(null),
                    "Repeated void* calls mutate one stable local copy while preserving the caller's original value argument"
                );
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
