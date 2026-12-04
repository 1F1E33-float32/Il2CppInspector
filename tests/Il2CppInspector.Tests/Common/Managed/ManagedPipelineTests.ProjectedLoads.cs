using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyProjectedLoadJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(boolPaddingFixture: true);
        using var floatFixture = ManagedRecoveryTests.BuildFixture(joinFixture: true);
        var layout = fixture.Recovery.Layout;
        var model = fixture.Model;
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var widget = model.TypesByFullName["Demo.Widget"];
        var baseWidget = model.TypesByFullName["Demo.BaseWidget"];
        var pair = model.TypesByFullName["Demo.InnerPair"];
        var padded = model.TypesByFullName["Demo.PaddedRecord"];
        var int32 = model.TypesByFullName["System.Int32"];
        var floatPair = floatFixture.Model.TypesByFullName["Demo.InnerPair"];
        var systemVoid = model.TypesByFullName["System.Void"];
        var module = new ModuleDefUser(
            "ProjectedLoads.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("ProjectedLoads", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "ProjectedLoads", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var resolver = new RuntimeCorLibResolver(module);
        foreach (var type in new[] { pair, padded, baseWidget, widget })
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
                definition.Fields.Add(new FieldDefUser(field.Name, new FieldSig(resolver.ResolveTypeSig(field.FieldType)), FieldAttributes.Public));
            module.Types.Add(definition);
            resolver.Definitions.Add(type, definition);
        }
        var floatDefinition = new TypeDefUser("Demo", "FloatPair", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout,
        };
        foreach (var field in floatPair.DeclaredFields)
            floatDefinition.Fields.Add(new FieldDefUser(field.Name, new FieldSig(resolver.ResolveTypeSig(field.FieldType)), FieldAttributes.Public));
        module.Types.Add(floatDefinition);
        resolver.Definitions.Add(floatPair, floatDefinition);
        var source = new IrValue(0, IrType.Int32);
        var target = new IrValue(1, IrType.Int32);
        var raw = new IrValue(2, IrType.Int64);
        var zero = new IrValue(3, IrType.Int32);
        var nil = new IrValue(4, IrType.Int32);
        var low = new IrValue(5, IrType.Int32);
        var shift = new IrValue(6, IrType.Int64);
        var high = new IrValue(7, IrType.Int64);
        var reference = new IrValue(8, IrType.Int32);
        var count = widget.DeclaredFields.Single(static f => f.Name == "Count");
        var label = widget.DeclaredFields.Single(static f => f.Name == "Label");
        ImmutableArray<ManagedParameter> referenceParameters = [new(0, false, widget, source), new(1, false, widget, target)];
        var referenceBody = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [source, target],
                    [
                        new IrLoad(1, new(0, 12, 2, 8, false), source, raw),
                        new IrConstant(2, zero, 0),
                        new IrNullConstant(3, label.FieldType, nil),
                        new IrFieldStore(4, source, [count], zero),
                        new IrFieldStore(5, source, [label], nil),
                        new IrNumeric(6, IrNumericOperation.Wrap, [raw], low),
                        new IrConstant(7, shift, 32),
                        new IrNumeric(8, IrNumericOperation.ShiftRightUnsigned, [raw, shift], high),
                        new IrNumeric(9, IrNumericOperation.Wrap, [high], reference),
                        new IrFieldStore(10, target, [label], reference),
                    ],
                    new IrReturn(11, [low])
                ),
            ],
            9
        );
        var projected = MemoryAndCallRecoverer.RecoverProjectedFieldLoads(referenceBody, Analyze(referenceBody, referenceParameters), layout);
        Check(
            !ReferenceEquals(projected, referenceBody),
            "Packed scalar/reference loads project complete fields at the original read before source mutations"
        );
        Emit("Reference", projected, int32, referenceParameters);
        var whole = referenceBody with
        {
            Blocks = referenceBody.Blocks.SetItem(0, referenceBody.Blocks[0] with { Terminator = new IrReturn(11, [raw]) }),
        };
        Check(
            ReferenceEquals(whole, MemoryAndCallRecoverer.RecoverProjectedFieldLoads(whole, Analyze(whole, referenceParameters), layout)),
            "A packed reference load remains unresolved if its complete native integer representation is observed"
        );
        var numericUse = referenceBody with
        {
            Blocks = referenceBody.Blocks.SetItem(
                0,
                referenceBody.Blocks[0] with
                {
                    Instructions = referenceBody.Blocks[0].Instructions.SetItem(9, new IrFieldStore(10, target, [count], reference)),
                }
            ),
        };
        Check(
            ReferenceEquals(
                numericUse,
                MemoryAndCallRecoverer.RecoverProjectedFieldLoads(numericUse, Analyze(numericUse, referenceParameters), layout)
            ),
            "An earlier reference layout cannot reinterpret a later scalar write in reused native storage"
        );

        var forwarded = new IrValue(9, IrType.Int32);
        var passedAlongEdge = referenceBody with
        {
            ValueCount = 10,
            Blocks =
            [
                referenceBody.Blocks[0] with
                {
                    Terminator = new IrConditionalBranch(11, reference, new(1, [reference]), new(2, [])),
                },
                new(1, [forwarded], [], new IrReturn(12, [forwarded])),
                new(2, [], [], new IrReturn(13, [low])),
            ],
        };
        Check(
            ReferenceEquals(
                passedAlongEdge,
                MemoryAndCallRecoverer.RecoverProjectedFieldLoads(passedAlongEdge, Analyze(passedAlongEdge, referenceParameters), layout)
            ),
            "A reference truth test does not validate an independent use of its raw word as an outgoing block argument"
        );

        var flag = padded.DeclaredFields.Single(static f => f.Name == "Flag");
        var referenceWrapper = floatFixture.Model.TypesByFullName["System.RuntimeFieldHandle"];
        ImmutableArray<ManagedParameter> invalidParameters = [new(0, false, referenceWrapper.MakeByRefType(), source), new(1, false, int32, target)];
        var invalidStore = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], []),
            [],
            [new(0, [source, target], [new IrStore(1, new(0, 0, 2, 4, false), source, target)], new IrReturn(2, []))],
            2
        );
        var (invalidResult, _) = MemoryAndCallRecoverer.Recover(invalidStore, fixture.Frontend, layout, Analyze(invalidStore, invalidParameters));
        Check(
            invalidResult.Blocks[0].Instructions is [IrStore],
            "A scalar write into a previously typed reference field stays native until stack lifetime or destination recovery resolves the mismatch"
        );
        var wrapperDefinition = new TypeDefUser("Demo", "ReferenceWrapper", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout,
        };
        wrapperDefinition.Fields.Add(new FieldDefUser("value", new FieldSig(module.CorLibTypes.Object), FieldAttributes.Public));
        module.Types.Add(wrapperDefinition);
        resolver.Definitions.Add(referenceWrapper, wrapperDefinition);
        ImmutableArray<ManagedParameter> wrapperParameters =
        [
            new(0, false, referenceWrapper.MakeByRefType(), source),
            new(1, false, referenceWrapper, target),
        ];
        var (copiedWrapper, _) = MemoryAndCallRecoverer.Recover(invalidStore, fixture.Frontend, layout, Analyze(invalidStore, wrapperParameters));
        Check(
            copiedWrapper.Blocks[0].Instructions is [IrIndirectStore { ValueType: var copiedType }] && copiedType == referenceWrapper,
            "A complete wrapper transfer retains its value type before resolving its single reference field"
        );
        Emit("Wrapper", copiedWrapper, systemVoid, wrapperParameters);
        ImmutableArray<ManagedParameter> floatParameters = [new(0, false, floatPair.MakeByRefType(), source)];
        var floatBody = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [source],
                    [new IrLoad(1, new(0, 0, 2, 8, false), source, raw), new IrNumeric(2, IrNumericOperation.Wrap, [raw], low)],
                    new IrReturn(3, [low])
                ),
            ],
            9
        );
        projected = MemoryAndCallRecoverer.RecoverProjectedFieldLoads(floatBody, Analyze(floatBody, floatParameters), layout);
        Check(
            !ReferenceEquals(floatBody, projected),
            "A packed floating-point field projects its bit pattern without a same-width integer extension"
        );
        Emit("FloatBits", projected, int32, floatParameters);
        ImmutableArray<ManagedParameter> paddedParameters = [new(0, false, padded.MakeByRefType(), source)];
        foreach (var width in new[] { 4, 8 })
        {
            IrMethodBody Padded(ulong mask) =>
                new(
                    new(0, 0x1000, null, null, []),
                    new([IrType.Int32], [IrType.Int32]),
                    [],
                    [
                        new(
                            0,
                            [source],
                            [
                                new IrLoad(1, new(0, 0, 0, width, false), source, raw),
                                new IrConstant(2, zero, 0),
                                new IrFieldStore(3, source, [flag], zero),
                                new IrNumeric(4, IrNumericOperation.Wrap, [raw], low),
                                new IrConstant(5, target, mask),
                                new IrNumeric(6, IrNumericOperation.And, [low, target], reference),
                            ],
                            new IrReturn(7, [reference])
                        ),
                    ],
                    9
                );
            var body = Padded(255);
            projected = MemoryAndCallRecoverer.RecoverProjectedFieldLoads(body, Analyze(body, paddedParameters), layout);
            Check(!ReferenceEquals(body, projected), "A masked widened flag read excludes unobserved padding and adjacent field bits");
            Emit("Flag" + width, projected, int32, paddedParameters);
            var rejected = Padded(65535);
            Check(
                ReferenceEquals(rejected, MemoryAndCallRecoverer.RecoverProjectedFieldLoads(rejected, Analyze(rejected, paddedParameters), layout)),
                "A projection that still observes padding bytes remains unresolved"
            );
        }

        var condition = new IrValue(2, IrType.Int32);
        var value = new IrValue(3, IrType.Int32);
        var index = new IrValue(4, IrType.Int32);
        var element = new IrValue(5, IrType.Int32);
        var joined = new IrValue(6, IrType.Int32);
        var delta = new IrValue(7, IrType.Int32);
        var computed = new IrValue(8, IrType.Int32);
        ImmutableArray<ManagedParameter> writeParameters =
        [
            new(0, false, pair.MakeByRefType(), source),
            new(1, false, int32.MakeArrayType(1), target),
            new(2, false, int32, condition),
            new(3, false, int32, value),
        ];
        var writeBody = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], []),
            [],
            [
                new(0, [source, target, condition, value], [], new IrConditionalBranch(1, condition, new(1, []), new(2, []))),
                new(
                    1,
                    [],
                    [new IrConstant(2, index, 0), new IrArrayElementAddress(3, target, index, int32, element)],
                    new IrBranch(4, new(3, [element]))
                ),
                new(2, [], [], new IrBranch(5, new(3, [source]))),
                new(
                    3,
                    [joined],
                    [
                        new IrConstant(5, delta, 17),
                        new IrNumeric(5, IrNumericOperation.Add, [value, delta], computed),
                        new IrStore(6, new(0, 0, 2, 4, false), joined, computed),
                    ],
                    new IrReturn(7, [])
                ),
            ],
            9
        );
        var split = MemoryAccessNormalizer.NormalizeMergedAddresses(writeBody, layout, Analyze(writeBody, writeParameters));
        Check(!ReferenceEquals(split, writeBody), "A merged store keeps the struct-field and array-element address on their selected incoming edges");
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var (updated, changed) = MemoryAndCallRecoverer.Recover(split, fixture.Frontend, layout, Analyze(split, writeParameters));
            if (!changed)
                break;
            split = RecoveryFinalizer.SimplifyGraph(updated);
        }
        Emit("Write", split, systemVoid, writeParameters);
        var blocked = writeBody with
        {
            Blocks = writeBody.Blocks.SetItem(
                3,
                writeBody.Blocks[3] with
                {
                    Instructions = writeBody.Blocks[3].Instructions.Insert(0, new IrFieldStore(5, source, [pair.DeclaredFields[1]], value)),
                }
            ),
        };
        var retained = MemoryAccessNormalizer.NormalizeMergedAddresses(blocked, layout, Analyze(blocked, writeParameters));
        Check(
            retained.Blocks.Single(static b => b.Id == 3).Instructions is [IrFieldStore, IrConstant, IrNumeric, IrStore]
                && retained.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Count() == 1,
            "A merged store is not moved across an earlier side effect in its join block"
        );

        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("ProjectedLoads", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var kernels = assembly.GetType(owner.FullName);
            var widgetType = assembly.GetType(widget.FullName);
            var countField = widgetType.GetField("Count");
            var labelField = widgetType.GetField("Label");
            foreach (var alias in new[] { false, true })
            foreach (var text in new[] { null, new string(['s', 'n', 'a', 'p']) })
            {
                var from = RuntimeHelpers.GetUninitializedObject(widgetType);
                var to = alias ? from : RuntimeHelpers.GetUninitializedObject(widgetType);
                countField.SetValue(from, int.MinValue + 37);
                labelField.SetValue(from, text);
                var returned = kernels.GetMethod("Reference").Invoke(null, [from, to]);
                Check(
                    (int)returned == int.MinValue + 37 && (int)countField.GetValue(from) == 0 && ReferenceEquals(labelField.GetValue(to), text),
                    "Projected native words preserve signed bits and reference identity across mutation and aliasing"
                );
            }
            var paddedType = assembly.GetType(padded.FullName);
            var floatType = assembly.GetType(floatDefinition.FullName);
            var wrapperType = assembly.GetType(wrapperDefinition.FullName);
            var oldWrapper = Activator.CreateInstance(wrapperType);
            var newWrapper = Activator.CreateInstance(wrapperType);
            var wrappedReference = new object();
            wrapperType.GetField("value").SetValue(newWrapper, wrappedReference);
            object[] wrapperArgs = [oldWrapper, newWrapper];
            kernels.GetMethod("Wrapper").Invoke(null, wrapperArgs);
            Check(
                ReferenceEquals(wrapperType.GetField("value").GetValue(wrapperArgs[0]), wrappedReference),
                "Whole wrapper stores preserve their contained reference when the native value occupies one word"
            );
            foreach (var bits in new[] { 0, int.MinValue, 0x7FC01234, 0x7F800000 })
            {
                var record = Activator.CreateInstance(floatType);
                floatType.GetField("X").SetValue(record, BitConverter.Int32BitsToSingle(bits));
                var returned = kernels.GetMethod("FloatBits").Invoke(null, [record]);
                Check((int)returned == bits, "Projected floating-point fields preserve signed zero, NaN payloads and infinity as integer bits");
            }
            foreach (var width in new[] { 4, 8 })
            foreach (var initial in new[] { false, true })
            {
                var record = Activator.CreateInstance(paddedType);
                paddedType.GetField("Flag").SetValue(record, initial);
                paddedType.GetField("Value").SetValue(record, int.MinValue);
                object[] args = [record];
                var returned = kernels.GetMethod("Flag" + width).Invoke(null, args);
                Check(
                    (int)returned == (initial ? 1 : 0)
                        && !(bool)paddedType.GetField("Flag").GetValue(args[0])
                        && (int)paddedType.GetField("Value").GetValue(args[0]) == int.MinValue,
                    "Projected flag reads retain the old flag and ignore unobserved neighboring bytes"
                );
            }
            var pairType = assembly.GetType(pair.FullName);
            foreach (var chooseArray in new[] { false, true })
            {
                var record = Activator.CreateInstance(pairType);
                pairType.GetField("X").SetValue(record, 17);
                pairType.GetField("Y").SetValue(record, 29);
                var array = chooseArray ? new[] { 53, 71 } : null;
                object[] args = [record, array, chooseArray ? 1 : 0, int.MinValue];
                kernels.GetMethod("Write").Invoke(null, args);
                Check(
                    (int)pairType.GetField("X").GetValue(args[0]) == (chooseArray ? 17 : int.MinValue + 17)
                        && (int)pairType.GetField("Y").GetValue(args[0]) == 29
                        && (!chooseArray || array.SequenceEqual([int.MinValue + 17, 71])),
                    "Split stores touch only the selected destination, including a null array on the unselected path"
                );
            }
        }
        finally
        {
            loadContext.Unload();
        }

        ImmutableArray<ManagedValueType> Analyze(IrMethodBody body, ImmutableArray<ManagedParameter> parameters) =>
            ManagedTypePropagation.Analyze(body, context, fixture.Frontend, layout, managedParameters: parameters);
        void Emit(string name, IrMethodBody body, TypeInfo resultType, ImmutableArray<ManagedParameter> parameters)
        {
            var method = new MethodDefUser(
                name,
                MethodSig.CreateStatic(
                    resolver.ResolveTypeSig(resultType),
                    parameters.Select(p => resolver.ResolveTypeSig(p.ParameterType)).ToArray()
                ),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(layout).Emit(
                new(context, body, resultType, parameters, [], Analyze(body, parameters)),
                method,
                resolver
            );
            Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage($"Projected memory kernel {name} emits validated CIL", emitted));
            method.Body = emitted.Body;
        }
    }
}
