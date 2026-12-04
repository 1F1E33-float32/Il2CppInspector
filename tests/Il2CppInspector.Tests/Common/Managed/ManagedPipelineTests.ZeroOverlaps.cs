using System.Collections.Immutable;
using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;
using TypeInfo = Il2CppInspector.Reflection.TypeInfo;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyOverlappingZeroJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(referencePaddingFixture: true);
        var widget = fixture.Model.TypesByFullName["Demo.Widget"];
        var pair = fixture.Model.TypesByFullName["Demo.InnerPair"];
        var record = fixture.Model.TypesByFullName["Demo.PaddedRecord"];
        var integer = fixture.Model.TypesByFullName["System.Int32"];
        var longType = fixture.Model.TypesByFullName["System.Int64"];
        var context = fixture.Methods["Widget.Eval"];
        var label = widget.DeclaredFields.Single(static f => f.Name == "Label");
        var coords = widget.DeclaredFields.Single(static f => f.Name == "Coords");
        var x = pair.DeclaredFields.Single(static f => f.Name == "X");
        var y = pair.DeclaredFields.Single(static f => f.Name == "Y");
        var instance = new IrValue(0, IrType.Int32);
        var other = new IrValue(1, IrType.Int32);
        var nil = new IrValue(2, IrType.Int32);
        var zero = new IrValue(3, IrType.Int64);
        var loaded = new IrValue(4, IrType.Int32);
        var observed = new IrValue(5, IrType.Int32);
        ImmutableArray<ManagedParameter> parameters = [new(0, false, widget, instance), new(1, false, widget, other)];
        IrMethodBody MakeBody(int mode)
        {
            var clear = new IrFieldStore(2, mode == 4 ? other : instance, [label], nil);
            var wide = new IrStore(4, new(0, mode == 6 ? 25U : 17U, 0, 8, false), instance, zero);
            return new(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [instance, other],
                        [
                            new IrNullConstant(1, label.FieldType, nil),
                            new IrConstant(1, zero, 0),
                            .. mode is 0 or 2 or 3 or 4 ? new IrInstruction[] { clear } : [],
                            .. mode == 2
                                ? new IrInstruction[]
                                {
                                    new IrManagedCall(
                                        3,
                                        IrManagedCallKind.Static,
                                        fixture.Methods["Widget.StandaloneClassInit"],
                                        null,
                                        [],
                                        observed,
                                        false
                                    ),
                                }
                                : [],
                            .. mode == 3
                                ? new IrInstruction[]
                                {
                                    new IrFieldLoad(3, other, [label], observed),
                                    new IrFieldStore(3, instance, [label], observed),
                                }
                                : [],
                            wide,
                            .. mode == 5 ? new IrInstruction[] { new IrFieldLoad(5, instance, [label], observed) } : [],
                            .. mode is 1 or 5 ? new IrInstruction[] { clear } : [],
                            new IrFieldStore(5, instance, [coords, y], zero),
                            new IrFieldLoad(6, instance, [coords, x], loaded),
                        ],
                        new IrReturn(7, [loaded])
                    ),
                ],
                6
            );
        }
        IrMethodBody Recover(IrMethodBody body, ImmutableArray<ManagedParameter> args)
        {
            for (var iteration = 0; iteration < 12; iteration++)
            {
                var types = ManagedTypePropagation.Analyze(body, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: args);
                var (rewritten, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, context);
                if (!changed)
                    return body;
                body = RecoveryFinalizer.SimplifyGraph(rewritten);
            }
            throw new InvalidOperationException("Overlapping write recovery did not converge.");
        }
        foreach (var mode in new[] { 2, 3, 4, 5, 6 })
            Check(
                Recover(MakeBody(mode), parameters).Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any(),
                "Partial reference clearing rejects calls, changed references, other receivers, forward reads and writes beyond the container"
            );

        var module = new ModuleDefUser(
            "ZeroOverlaps.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("ZeroOverlaps", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "Kernels", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        var pairDef = new TypeDefUser("Demo", "Pair", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
        };
        pairDef.Fields.Add(new FieldDefUser("X", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        pairDef.Fields.Add(new FieldDefUser("Y", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        var widgetDef = new TypeDefUser("Demo", "Widget", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        widgetDef.Fields.Add(new FieldDefUser("Count", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        widgetDef.Fields.Add(new FieldDefUser("Label", new FieldSig(module.CorLibTypes.String), FieldAttributes.Public));
        widgetDef.Fields.Add(new FieldDefUser("Coords", new FieldSig(new ValueTypeSig(pairDef)), FieldAttributes.Public));
        module.Types.Add(owner);
        module.Types.Add(pairDef);
        module.Types.Add(widgetDef);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Definitions.Add(widget, widgetDef);
        resolver.Definitions.Add(pair, pairDef);
        foreach (var mode in new[] { 0, 1 })
        {
            var body = Recover(MakeBody(mode), parameters);
            Check(
                !body.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any()
                    && body.Blocks.SelectMany(static b => b.Instructions).OfType<IrFieldStore>().Count() == 3,
                "Overlapping clears keep a complete null reference and clear only the remaining whole scalar field"
            );
            Emit("Clear" + mode, body, integer, parameters);
        }
        var packed = new IrValue(0, IrType.Int64);
        var mask = new IrValue(1, IrType.Int64);
        var masked = new IrValue(2, IrType.Int64);
        foreach (var high in new[] { false, true })
        {
            ImmutableArray<ManagedParameter> args = [new(0, false, pair, packed)];
            var body = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int64], [IrType.Int64]),
                [],
                [
                    new(
                        0,
                        [packed],
                        [
                            new IrConstant(1, mask, high ? 0xFFFFFFFF00000000UL : uint.MaxValue),
                            new IrNumeric(2, IrNumericOperation.And, [packed, mask], masked),
                        ],
                        new IrReturn(3, [masked])
                    ),
                ],
                3
            );
            var projected = Recover(body, args);
            Check(
                projected.Blocks.SelectMany(static b => b.Instructions).OfType<IrFieldLoad>().Single().FieldChain[^1].Name == (high ? "Y" : "X"),
                "Whole-word masks select the exact field from the aggregate value snapshot"
            );
            Emit("Mask" + high, projected, longType, args);
            var reference = Recover(body, [new(0, false, record, packed)]);
            Check(
                reference.Blocks.SelectMany(static b => b.Instructions).OfType<IrNumeric>().Any(n => n.Operation == IrNumericOperation.And),
                "Whole-word masks do not turn references or padded Boolean storage into integer fields"
            );
        }
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("ZeroOverlaps", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var kernels = assembly.GetType(owner.FullName);
            var runtimeWidget = assembly.GetType(widgetDef.FullName);
            var runtimePair = assembly.GetType(pairDef.FullName);
            foreach (var a in new[] { 0, -1, int.MinValue, int.MaxValue, 0x12345678 })
            foreach (var b in new[] { 0, -1, int.MinValue, int.MaxValue })
            {
                var pairValue = Activator.CreateInstance(runtimePair);
                runtimePair.GetField("X").SetValue(pairValue, a);
                runtimePair.GetField("Y").SetValue(pairValue, b);
                foreach (var mode in new[] { 0, 1 })
                {
                    var obj = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(runtimeWidget);
                    runtimeWidget.GetField("Label").SetValue(obj, "old");
                    runtimeWidget.GetField("Count").SetValue(obj, b);
                    runtimeWidget.GetField("Coords").SetValue(obj, pairValue);
                    var returned = (int)kernels.GetMethod("Clear" + mode).Invoke(null, [obj, obj]);
                    var fields = runtimeWidget.GetField("Coords").GetValue(obj);
                    Check(
                        returned == 0
                            && runtimeWidget.GetField("Label").GetValue(obj) is null
                            && (int)runtimePair.GetField("Y").GetValue(fields) == 0
                            && (int)runtimeWidget.GetField("Count").GetValue(obj) == b,
                        "Overlapping clears execute with CLR reference widths and retain the untouched adjacent field"
                    );
                }
                Check(
                    (long)kernels.GetMethod("MaskFalse").Invoke(null, [pairValue]) == (uint)a
                        && unchecked((ulong)(long)kernels.GetMethod("MaskTrue").Invoke(null, [pairValue])) == (ulong)(uint)b << 32,
                    "Masked aggregate projections preserve unsigned low bits and signed high-field bit patterns"
                );
            }
        }
        finally
        {
            loadContext.Unload();
        }

        void Emit(string name, IrMethodBody body, TypeInfo returned, ImmutableArray<ManagedParameter> args)
        {
            var method = new MethodDefUser(
                name,
                MethodSig.CreateStatic(resolver.ResolveTypeSig(returned), args.Select(p => resolver.ResolveTypeSig(p.ParameterType)).ToArray()),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var types = ManagedTypePropagation.Analyze(body, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: args);
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(new(context, body, returned, args, [], types), method, resolver);
            Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Overlapping-write and mask kernel emits validated CIL", emitted));
            method.Body = emitted.Body;
        }
    }
}
