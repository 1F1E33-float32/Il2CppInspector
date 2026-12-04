using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyPinnableSpanJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(pinnableSpanFixture: true, spanElementsFixture: true);
        var integer = fixture.Model.TypesByFullName["System.Int32"];
        var span = fixture.Model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(integer);
        var pinnable = span.DeclaredFields.Single(static f => f.Name == "_pinnable").FieldType;
        var module = new ModuleDefUser(
            "PinnableKernels.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("PinnableKernels", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "PinnableKernels", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var resolver = new RuntimeCorLibResolver(module);
        var backingType = new TypeDefUser("Demo", "Backing", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout,
        };
        backingType.Fields.Add(new FieldDefUser("Data", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        backingType.Fields.Add(new FieldDefUser("Second", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        module.Types.Add(backingType);
        resolver.Definitions.Add(pinnable, backingType);
        var spanType = new TypeDefUser("Demo", "LegacySpan", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout,
        };
        foreach (var field in span.DeclaredFields)
            spanType.Fields.Add(new FieldDefUser(field.Name, new FieldSig(resolver.ResolveTypeSig(field.FieldType)), FieldAttributes.Public));
        module.Types.Add(spanType);
        resolver.Definitions.Add(span, spanType);
        var backingField = spanType.Fields.Single(static f => f.Name == "_pinnable");
        var offsetField = spanType.Fields.Single(static f => f.Name == "_byteOffset");
        var accessor = new MethodDefUser(
            "Reference",
            MethodSig.CreateStatic(new ByRefSig(module.CorLibTypes.Int32), new ValueTypeSig(spanType)),
            MethodAttributes.Public | MethodAttributes.Static
        )
        {
            Body = new CilBody(),
        };
        owner.Methods.Add(accessor);
        var raw = OpCodes.Ldarga_S.ToInstruction(accessor.Parameters[0]);
        foreach (
            var instruction in new[]
            {
                OpCodes.Ldarga_S.ToInstruction(accessor.Parameters[0]),
                OpCodes.Ldfld.ToInstruction(backingField),
                OpCodes.Brfalse_S.ToInstruction(raw),
                OpCodes.Ldarga_S.ToInstruction(accessor.Parameters[0]),
                OpCodes.Ldfld.ToInstruction(backingField),
                OpCodes.Ldflda.ToInstruction(backingType.Fields[0]),
                OpCodes.Ldarga_S.ToInstruction(accessor.Parameters[0]),
                OpCodes.Ldfld.ToInstruction(offsetField),
                OpCodes.Add.ToInstruction(),
                OpCodes.Ret.ToInstruction(),
                raw,
                OpCodes.Ldfld.ToInstruction(offsetField),
                OpCodes.Ret.ToInstruction(),
            }
        )
            accessor.Body.Instructions.Add(instruction);
        var collect = new MethodDefUser(
            "Collect",
            MethodSig.CreateStatic(module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static
        )
        {
            Body = new CilBody(),
        };
        owner.Methods.Add(collect);
        collect.Body.Instructions.Add(OpCodes.Call.ToInstruction(module.Import(typeof(GC).GetMethod("Collect", Type.EmptyTypes))));
        collect.Body.Instructions.Add(OpCodes.Ldc_I4_0.ToInstruction());
        collect.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
        resolver.Methods[fixture.Methods["Widget.StandaloneClassInit"]] = collect;
        foreach (var mode in new[] { 0, 1, 3, 4, 5 })
        {
            var recovered = ManagedRecoveryTests.RecoverPinnableReference(
                fixture,
                mode is 4 or 5 ? 0 : mode,
                sliceOffset: mode == 4 ? 4
                    : mode == 5 ? -4
                    : 0
            );
            var calls = recovered.Body.Blocks.SelectMany(static b => b.Instructions).OfType<IrManagedCall>().ToArray();
            Check(
                calls is [{ Method.Name: "GetReference" }],
                "Both selected and guarded legacy span addresses recover through their typed reference accessor"
            );
            resolver.Methods[calls[0].Method] = accessor;
            var effect = new IrValue(recovered.Body.ValueCount, IrType.Int32);
            var body = recovered.Body with
            {
                ValueCount = recovered.Body.ValueCount + 1,
                Blocks =
                [
                    .. recovered.Body.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b.Instructions.SelectMany(i =>
                                    i == calls[0]
                                        ? new IrInstruction[]
                                        {
                                            i,
                                            new IrManagedCall(
                                                i.Address,
                                                IrManagedCallKind.Static,
                                                fixture.Methods["Widget.StandaloneClassInit"],
                                                null,
                                                [],
                                                effect,
                                                false
                                            ),
                                        }
                                        : new[] { i }
                                ),
                            ],
                        }
                    ),
                ],
            };
            var types = ManagedTypePropagation.Analyze(
                body,
                recovered.Method,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: recovered.Parameters
            );
            var method = new MethodDefUser(
                "Read" + mode,
                MethodSig.CreateStatic(
                    module.CorLibTypes.Int32,
                    mode == 3 ? new ByRefSig(new ValueTypeSig(spanType)) : new ValueTypeSig(spanType),
                    new ValueTypeSig(spanType),
                    module.CorLibTypes.Int32
                ),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(recovered with { Body = body, ValueTypes = types }, method, resolver);
            Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Legacy span reference kernel emits valid CIL", emitted));
            method.Body = emitted.Body;
        }
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("PinnableKernels", isCollectible: true);
        var memory = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.WriteInt32(memory, 17);
            Marshal.WriteInt32(memory, 4, -91);
            var assembly = loadContext.LoadFromStream(bytes);
            var runtimeSpan = assembly.GetType(spanType.FullName);
            var runtimeBacking = assembly.GetType(backingType.FullName);
            var kernels = assembly.GetType(owner.FullName);
            var backing = RuntimeHelpers.GetUninitializedObject(runtimeBacking);
            runtimeBacking.GetField("Data").SetValue(backing, 17);
            runtimeBacking.GetField("Second").SetValue(backing, -91);
            foreach (var mode in new[] { 0, 1, 3, 4, 5 })
            foreach (var managed in new[] { false, true })
            foreach (var offset in new[] { 0, 4 })
            {
                if (mode == 4 && offset != 0 || mode == 5 && offset != 4)
                    continue;
                var sliceOffset =
                    mode == 4 ? 4
                    : mode == 5 ? -4
                    : 0;
                var value = Activator.CreateInstance(runtimeSpan);
                runtimeSpan.GetField("_pinnable").SetValue(value, managed ? backing : null);
                runtimeSpan.GetField("_byteOffset").SetValue(value, managed ? (nint)offset : memory + offset);
                runtimeSpan.GetField("_length").SetValue(value, offset == 0 ? 2 : 1);
                var correct = true;
                for (
                    var index = 0;
                    index
                        < (
                            mode is 4 or 5 ? 1
                            : offset == 0 ? 2
                            : 1
                        );
                    index++
                )
                {
                    object[] arguments = [value, value, index];
                    correct &= (int)kernels.GetMethod("Read" + mode).Invoke(null, arguments) == (offset + sliceOffset + index * 4 == 0 ? 17 : -91);
                    if (mode == 3)
                        correct &=
                            runtimeSpan.GetField("_pinnable").GetValue(arguments[0]) is null
                            && (nint)runtimeSpan.GetField("_byteOffset").GetValue(arguments[0]) == 0;
                }
                Check(correct, "Legacy span references preserve managed or unmanaged storage and byte displacement across a collection");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
            loadContext.Unload();
        }
    }
}
