using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private delegate ReadOnlySpan<int> GetRvaSpan();

    private static void VerifyFieldRvaJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(fieldRvaFixture: true, spanFixture: true);
        var context = fixture.Methods["Widget.CallResolvedGeneric"];
        var field = fixture.Model.TypesByFullName["Demo.Widget"].DeclaredFields.Single(static f => f.Name == "SharedTotal");
        var original = ManagedRecoveryTests.CreateFieldRvaBody(fixture);
        var recovered = fixture.Recovery.RecoverTranslatedBody(context, original);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && recovered
                    .Body.Body.Blocks.SelectMany(static b => b.Instructions)
                    .OfType<IrStaticFieldAddress>()
                    .Single()
                    .FieldChain.SequenceEqual([field]),
            "A FieldRva metadata usage restores the initialized static field address through pointer arithmetic"
        );
        foreach (var mode in new[] { 1, 2, 3 })
            Check(
                fixture.Recovery.RecoverTranslatedBody(context, ManagedRecoveryTests.CreateFieldRvaBody(fixture, mode)).Status
                    == RecoveryStatus.Partial,
                "Field-data recovery rejects FieldInfo metadata, another memory and a truncated pointer load"
            );
        using (var missingFlag = ManagedRecoveryTests.BuildFixture())
            Check(
                missingFlag
                    .Recovery.RecoverTranslatedBody(
                        missingFlag.Methods["Widget.CallResolvedGeneric"],
                        ManagedRecoveryTests.CreateFieldRvaBody(missingFlag)
                    )
                    .Status == RecoveryStatus.Partial,
                "A FieldRva usage cannot expose ordinary static storage lacking the HasFieldRVA contract"
            );
        var module = new ModuleDefUser(
            "FieldRva.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("FieldRva", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "Widget", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var data = fixture.Package.Metadata.ReadBytes((long)field.DefaultValueMetadataAddress, 4);
        var initialized = new FieldDefUser(
            "SharedTotal",
            new FieldSig(module.CorLibTypes.Int32),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.HasFieldRVA
        )
        {
            InitialValue = data,
        };
        owner.Fields.Add(initialized);
        var method = new MethodDefUser(
            "Exchange",
            MethodSig.CreateStatic(module.CorLibTypes.Int32, module.CorLibTypes.Int32),
            MethodAttributes.Public | MethodAttributes.Static
        );
        owner.Methods.Add(method);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Definitions.Add(field.DeclaringType, owner);
        var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(recovered.Body, method, resolver);
        Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("RVA field load/store emits validated CIL", emitted));
        method.Body = emitted.Body;
        var span = fixture.Model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(field.FieldType);
        var ctor = span.DeclaredConstructors.Single();
        var slot = new IrValue(8, IrType.Int32);
        var count = new IrValue(9, IrType.Int32);
        var metadata = new IrValue(10, IrType.Int32);
        var value = new IrValue(11, IrType.Aggregate);
        var pointer = new IrValue(5, IrType.Int32);
        var spanBody = original with
        {
            Signature = new([], [IrType.Aggregate]),
            ValueCount = 12,
            Blocks =
            [
                new(
                    0,
                    [],
                    [
                        new IrSlotAddress(1, 0, span, slot),
                        .. original.Blocks[0].Instructions[..4],
                        new IrConstant(5, count, 1),
                        new IrConstant(6, metadata, 0),
                        new IrDirectCall(
                            7,
                            new(0, null, null, null, [ctor]),
                            new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], []),
                            [slot, pointer, count, metadata],
                            [],
                            false
                        ),
                        new IrSlotLoad(8, 0, span, value),
                    ],
                    new IrReturn(9, [value])
                ),
            ],
        };
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var types = ManagedTypePropagation.Analyze(spanBody, null, fixture.Frontend, fixture.Recovery.Layout);
            var (rewritten, changed) = MemoryAndCallRecoverer.Recover(spanBody, fixture.Frontend, fixture.Recovery.Layout, types, context);
            if (!changed)
                break;
            spanBody = RecoveryFinalizer.SimplifyGraph(rewritten);
        }
        var constructed = spanBody.Blocks.SelectMany(static b => b.Instructions).OfType<IrManagedCall>().Single();
        var dataAddress = spanBody.Blocks.SelectMany(static b => b.Instructions).OfType<IrStaticFieldAddress>().Single().Result;
        Check(
            constructed.Arguments[0] == dataAddress && !spanBody.Blocks.SelectMany(static b => b.Instructions).OfType<IrFieldAddress>().Any(),
            "Passing an RVA primitive byref to void* preserves the address without accessing the primitive's private backing field"
        );
        resolver.Methods[ctor] = new MemberRefUser(
            module,
            ".ctor",
            MethodSig.CreateInstance(module.CorLibTypes.Void, new PtrSig(module.CorLibTypes.Void), module.CorLibTypes.Int32),
            resolver.ResolveType(span)
        );
        var getter = new MethodDefUser(
            "Span",
            MethodSig.CreateStatic(resolver.ResolveTypeSig(span)),
            MethodAttributes.Public | MethodAttributes.Static
        );
        owner.Methods.Add(getter);
        var spanEmission = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
            new(
                context,
                spanBody,
                span,
                [],
                [new(0, 0, 8, span, true)],
                ManagedTypePropagation.Analyze(spanBody, null, fixture.Frontend, fixture.Recovery.Layout)
            ),
            getter,
            resolver
        );
        Check(spanEmission.Status == EmissionStatus.Emitted, FormatEmissionMessage("Span over RVA storage emits validated CIL", spanEmission));
        getter.Body = spanEmission.Body;
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("FieldRva", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var runtime = assembly.GetType(owner.FullName);
            var exchange = runtime.GetMethod("Exchange").CreateDelegate<Func<int, int>>();
            var getSpan = runtime.GetMethod("Span").CreateDelegate<GetRvaSpan>();
            var sharedSpan = getSpan();
            var expected = 0x12345678;
            foreach (var replacement in new[] { 0, -1, int.MinValue, int.MaxValue, 0x76543210 })
            {
                Check(
                    exchange(replacement) == expected
                        && (int)runtime.GetField("SharedTotal").GetValue(null) == replacement
                        && sharedSpan is [var spanValue]
                        && spanValue == replacement,
                    "Recovered RVA pointers and spans read initial bytes and retain aliasing with later static-field writes"
                );
                expected = replacement;
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
