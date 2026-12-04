using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyFieldCopyJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture();
        var model = fixture.Model;
        var widget = model.TypesByFullName["Demo.Widget"];
        var baseWidget = model.TypesByFullName["Demo.BaseWidget"];
        var pair = model.TypesByFullName["Demo.InnerPair"];
        var packed = model.TypesByFullName["Demo.PackedQuad"];
        var int32 = model.TypesByFullName["System.Int32"];
        var int64 = model.TypesByFullName["System.Int64"];
        var systemVoid = model.TypesByFullName["System.Void"];
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var layout = fixture.Recovery.Layout;
        var module = new ModuleDefUser(
            "FieldCopyKernels.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("FieldCopyKernels", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "FieldCopies", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var resolver = new RuntimeCorLibResolver(module);
        foreach (var type in new[] { pair, packed, baseWidget, widget })
        {
            var definition = new TypeDefUser(
                type.Namespace,
                type.Name,
                type.IsValueType ? module.Import(typeof(ValueType))
                    : type == widget ? resolver.ResolveType(baseWidget)
                    : module.CorLibTypes.Object.TypeDefOrRef
            )
            {
                Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout,
            };
            foreach (var field in type.DeclaredFields.Where(static f => !f.IsStatic))
                definition.Fields.Add(
                    new FieldDefUser(field.Name, new FieldSig(resolver.ResolveTypeSig(field.FieldType)), dnlib.DotNet.FieldAttributes.Public)
                );
            module.Types.Add(definition);
            resolver.Definitions.Add(type, definition);
        }
        var count = widget.DeclaredFields.Single(static f => f.Name == "Count");
        var label = widget.DeclaredFields.Single(static f => f.Name == "Label");
        var source = new IrValue(0, IrType.Int32);
        var destination = new IrValue(1, IrType.Int32);
        var condition = new IrValue(2, IrType.Int32);
        var bits = new IrValue(3, IrType.Int64);
        var changedCount = new IrValue(4, IrType.Int32);
        var changedLabel = new IrValue(5, IrType.Int32);
        ImmutableArray<ManagedParameter> copyParameters =
        [
            new(0, false, widget, source),
            new(1, false, widget, destination),
            new(2, false, int32, condition),
        ];
        IrMethodBody CopyBody(uint sourceOffset = 12, uint destinationOffset = 12, uint memory = 0) =>
            new(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32, IrType.Int32, IrType.Int32], []),
                [],
                [
                    new(
                        0,
                        [source, destination, condition],
                        [
                            new IrLoad(1, new(memory, sourceOffset, 2, 8, false), source, bits),
                            new IrConstant(2, changedCount, 999),
                            new IrNullConstant(3, label.FieldType, changedLabel),
                            new IrFieldStore(4, source, [count], changedCount),
                            new IrFieldStore(5, source, [label], changedLabel),
                        ],
                        new IrConditionalBranch(6, condition, new(1, []), new(2, []))
                    ),
                    new(
                        1,
                        [],
                        [
                            new IrStore(7, new(memory, destinationOffset, 2, 8, false), destination, bits),
                            new IrStore(8, new(memory, sourceOffset, 2, 8, false), source, bits),
                        ],
                        new IrBranch(9, new(2, []))
                    ),
                    new(2, [], [], new IrReturn(10, [])),
                ],
                6
            );

        var original = CopyBody();
        var copyTypes = Analyze(original, copyParameters);
        var rewritten = AggregateCopyRecoverer.Rewrite(original, layout, copyTypes);
        Check(
            !ReferenceEquals(original, rewritten),
            "A combined object-field load snapshots adjacent scalar and reference fields across a conditional store"
        );
        Emit("Copy", rewritten, systemVoid, copyParameters, []);
        foreach (var rejected in new[] { CopyBody(sourceOffset: 13), CopyBody(destinationOffset: 8), CopyBody(memory: 1) })
            Check(
                ReferenceEquals(rejected, AggregateCopyRecoverer.Rewrite(rejected, layout, Analyze(rejected, copyParameters))),
                "Object-field copies reject partial fields, mismatched relative field types and a different linear memory"
            );

        foreach (var width in new[] { 2, 4 })
        {
            var input = new IrValue(0, IrType.Int64);
            var storage = new IrValue(1, IrType.Int32);
            var value = new IrValue(2, IrType.Aggregate);
            var body = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int64], [IrType.Aggregate]),
                [],
                [
                    new(
                        0,
                        [input],
                        [
                            new IrSlotAddress(1, 0, packed, storage),
                            new IrInitValue(2, storage, packed),
                            new IrStore(3, new(0, 0, 0, width, false), storage, input),
                            new IrSlotLoad(4, 0, packed, value),
                        ],
                        new IrReturn(5, [value])
                    ),
                ],
                3
            );
            ImmutableArray<ManagedParameter> parameters = [new(0, false, int64, input)];
            var (recovered, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, layout, Analyze(body, parameters));
            Check(
                changed && !recovered.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrStore),
                "Truncating i64 stores split only the low bytes into their covered scalar fields"
            );
            Emit("Store" + width, RecoveryFinalizer.SimplifyGraph(recovered), packed, parameters, [new(0, 0, 4, packed, true)]);
        }

        using var bytes = new MemoryStream();
        module.Write(bytes);
        var loadContext = new AssemblyLoadContext("FieldCopyKernels", isCollectible: true);
        try
        {
            bytes.Position = 0;
            var assembly = loadContext.LoadFromStream(bytes);
            var kernels = assembly.GetType(owner.FullName);
            var objectType = assembly.GetType(widget.FullName);
            var countField = objectType.GetField("Count");
            var labelField = objectType.GetField("Label");
            foreach (var enabled in new[] { 0, 1 })
            foreach (var alias in new[] { false, true })
            {
                var from = RuntimeHelpers.GetUninitializedObject(objectType);
                var to = alias ? from : RuntimeHelpers.GetUninitializedObject(objectType);
                var text = new string(['a', 'b', 'c']);
                countField.SetValue(from, -123456);
                labelField.SetValue(from, text);
                kernels.GetMethod("Copy").Invoke(null, [from, to, enabled]);
                Check(
                    (int)countField.GetValue(from) == (enabled == 1 ? -123456 : 999)
                        && ReferenceEquals(labelField.GetValue(from), enabled == 1 ? text : null)
                        && (int)countField.GetValue(to)
                            == (
                                enabled == 1 ? -123456
                                : alias ? 999
                                : 0
                            )
                        && ReferenceEquals(labelField.GetValue(to), enabled == 1 ? text : null),
                    "Object copies preserve the original reference and scalar snapshot, including aliased destinations and an untaken store path"
                );
            }
            var packedType = assembly.GetType(packed.FullName);
            foreach (var width in new[] { 2, 4 })
            foreach (var input in new[] { 0L, -1L, long.MinValue, 0x12345678FEDCBA98L })
            {
                var result = kernels.GetMethod("Store" + width).Invoke(null, [input]);
                Check(
                    (byte)packedType.GetField("Low").GetValue(result) == unchecked((byte)input)
                        && (byte)packedType.GetField("Mid").GetValue(result) == unchecked((byte)(input >> 8))
                        && (short)packedType.GetField("High").GetValue(result) == (width == 4 ? unchecked((short)(input >> 16)) : 0),
                    "i64.store16/store32 discard high bits and preserve narrow signed-field bit patterns when executed by the CLR"
                );
            }
        }
        finally
        {
            loadContext.Unload();
        }

        ImmutableArray<ManagedValueType> Analyze(IrMethodBody body, ImmutableArray<ManagedParameter> parameters) =>
            ManagedTypePropagation.Analyze(body, context, fixture.Frontend, layout, managedParameters: parameters);

        void Emit(
            string name,
            IrMethodBody body,
            TypeInfo returnType,
            ImmutableArray<ManagedParameter> parameters,
            ImmutableArray<ManagedLocalSlot> slots
        )
        {
            var method = new MethodDefUser(
                name,
                MethodSig.CreateStatic(
                    resolver.ResolveTypeSig(returnType),
                    parameters.Select(p => resolver.ResolveTypeSig(p.ParameterType)).ToArray()
                ),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(layout).Emit(
                new(context, body, returnType, parameters, slots, Analyze(body, parameters)),
                method,
                resolver
            );
            Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage($"Recovered field kernel {name} emits validated CIL", emitted));
            method.Body = emitted.Body;
        }
    }
}
