using System.Collections.Immutable;
using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyPackedReferenceJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(referencePaddingFixture: true);
        var model = fixture.Model;
        var record = model.TypesByFullName["Demo.PaddedRecord"];
        var obj = model.TypesByFullName["System.Object"];
        var integer = model.TypesByFullName["System.Int32"];
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var source = new IrValue(0, IrType.Int32);
        var input = new IrValue(1, IrType.Int32);
        var zero = new IrValue(2, IrType.Int32);
        var flag = new IrValue(3, IrType.Int32);
        var low = new IrValue(4, IrType.Int64);
        var high = new IrValue(5, IrType.Int64);
        var amount = new IrValue(6, IrType.Int64);
        var shifted = new IrValue(7, IrType.Int64);
        var packed = new IrValue(8, IrType.Int64);
        var slot = new IrValue(9, IrType.Int32);
        var result = new IrValue(10, IrType.Aggregate);
        ImmutableArray<ManagedParameter> parameters = [new(0, false, obj, source), new(1, false, integer, input)];
        IrMethodBody Recover(int mode)
        {
            var body = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32, IrType.Int32], [IrType.Aggregate]),
                [],
                [
                    new(
                        0,
                        [source, input],
                        [
                            new IrSlotAddress(1, 0, record, slot),
                            new IrConstant(2, zero, 0),
                            new IrNumeric(3, IrNumericOperation.NotEqual, [input, zero], flag),
                            new IrNumeric(4, IrNumericOperation.ExtendUnsigned, [source], low),
                            mode == 0 ? new IrConstant(5, high, 0)
                            : mode == 3 ? new IrConstant(5, high, 0x100)
                            : new IrNumeric(5, IrNumericOperation.ExtendUnsigned, [mode == 2 ? input : flag], high),
                            new IrConstant(6, amount, 32),
                            new IrNumeric(7, IrNumericOperation.ShiftLeft, [high, amount], shifted),
                            new IrNumeric(8, IrNumericOperation.Or, [low, shifted], packed),
                            new IrStore(9, new(0, 0, 2, 8, false), slot, packed),
                            new IrSlotLoad(10, 0, record, result),
                        ],
                        new IrReturn(11, [result])
                    ),
                ],
                11
            );
            var types = Analyze(body);
            var (rewritten, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, context);
            return RecoveryFinalizer.SimplifyGraph(rewritten);
        }
        foreach (var mode in new[] { 2, 3 })
            Check(
                Recover(mode).Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any(),
                "A reference plus padded Boolean store rejects an unproven integer flag and nonzero padding"
            );
        var module = new ModuleDefUser(
            "PackedReferences.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("PackedReferences", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "PackedReferences", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        var definition = new TypeDefUser("Demo", "Record", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
        };
        definition.Fields.Add(new FieldDefUser("Value", new FieldSig(module.CorLibTypes.Object), FieldAttributes.Public));
        definition.Fields.Add(new FieldDefUser("Flag", new FieldSig(module.CorLibTypes.Boolean), FieldAttributes.Public));
        module.Types.Add(owner);
        module.Types.Add(definition);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Definitions.Add(record, definition);
        foreach (var mode in new[] { 0, 1 })
        {
            var body = Recover(mode);
            Check(
                body.Blocks.SelectMany(static b => b.Instructions).OfType<IrFieldStore>().Count() == 2
                    && !body.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any(),
                "A native word writes its original object reference and complete Boolean field while omitting only padding"
            );
            var method = new MethodDefUser(
                "Store" + mode,
                MethodSig.CreateStatic(new ValueTypeSig(definition), module.CorLibTypes.Object, module.CorLibTypes.Int32),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
                new(context, body, record, parameters, [new(0, 0, 8, record, true)], Analyze(body)),
                method,
                resolver
            );
            Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Packed reference/Boolean kernel emits valid CIL", emitted));
            method.Body = emitted.Body;
        }
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("PackedReferences", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var kernels = assembly.GetType(owner.FullName);
            var runtimeRecord = assembly.GetType(definition.FullName);
            foreach (var mode in new[] { 0, 1 })
            foreach (var value in new[] { null, new object() })
            foreach (var inputFlag in new[] { 0, -1, 17 })
            {
                var returned = kernels.GetMethod("Store" + mode).Invoke(null, [value, inputFlag]);
                Check(
                    ReferenceEquals(runtimeRecord.GetField("Value").GetValue(returned), value)
                        && (bool)runtimeRecord.GetField("Flag").GetValue(returned) == (mode == 1 && inputFlag != 0),
                    "Packed reference and flag writes preserve null/object identity and Boolean values across native/CLR layout sizes"
                );
            }
        }
        finally
        {
            loadContext.Unload();
        }

        ImmutableArray<ManagedValueType> Analyze(IrMethodBody body) =>
            ManagedTypePropagation.Analyze(body, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
    }
}
