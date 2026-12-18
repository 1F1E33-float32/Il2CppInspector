using System.Collections.Immutable;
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
    private static void VerifyFrameJoinJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture();
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var model = fixture.Model;
        var pair = model.TypesByFullName["Demo.InnerPair"];
        var integer = model.TypesByFullName["System.Int32"];
        var longType = model.TypesByFullName["System.Int64"];
        var widget = model.TypesByFullName["Demo.Widget"];
        var state = widget.DeclaredFields.Single(static f => f.Name == "SharedTotal");
        var choose = new IrValue(0, IrType.Int32);
        var external = new IrValue(1, IrType.Int32);
        var input = new IrValue(2, IrType.Int64);
        var oldSp = new IrValue(3, IrType.Int32);
        var size = new IrValue(4, IrType.Int32);
        var frame = new IrValue(5, IrType.Int32);
        var localState = new IrValue(6, IrType.Int32);
        var externalState = new IrValue(7, IrType.Int32);
        var address = new IrValue(8, IrType.Int32);
        var raw = new IrValue(9, IrType.Int64);
        var destination = new IrValue(10, IrType.Int32);
        var result = new IrValue(11, IrType.Aggregate);
        var low = new IrValue(12, IrType.Int32);
        var amount = new IrValue(13, IrType.Int64);
        var shifted = new IrValue(14, IrType.Int64);
        var high = new IrValue(15, IrType.Int32);
        ImmutableArray<ManagedParameter> parameters =
        [
            new(0, false, integer, choose),
            new(1, false, pair.MakeByRefType(), external),
            new(2, false, longType, input),
        ];
        var original = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32, IrType.Int64], [IrType.Aggregate]),
            [],
            [
                new(
                    0,
                    [choose, external, input],
                    [
                        new IrSlotAddress(1, 0, pair, destination),
                        new IrGlobalRead(2, 0, oldSp),
                        new IrConstant(3, size, 16),
                        new IrNumeric(4, IrNumericOperation.Subtract, [oldSp, size], frame),
                        new IrGlobalWrite(5, 0, frame),
                        new IrStore(6, new(0, 0, 3, 8, false), frame, input),
                    ],
                    new IrConditionalBranch(7, choose, new(1, []), new(2, []))
                ),
                new(1, [], [new IrConstant(8, localState, 11), new IrStaticFieldStore(9, [state], localState)], new IrBranch(10, new(3, [frame]))),
                new(
                    2,
                    [],
                    [new IrConstant(11, externalState, 22), new IrStaticFieldStore(12, [state], externalState)],
                    new IrBranch(13, new(3, [external]))
                ),
                new(
                    3,
                    [address],
                    [
                        new IrLoad(14, new(0, 0, 2, 8, false), address, raw),
                        new IrNumeric(15, IrNumericOperation.Wrap, [raw], low),
                        new IrConstant(15, amount, 32),
                        new IrNumeric(15, IrNumericOperation.ShiftRightUnsigned, [raw, amount], shifted),
                        new IrNumeric(15, IrNumericOperation.Wrap, [shifted], high),
                        new IrFieldStore(15, destination, [pair.DeclaredFields[0]], low),
                        new IrFieldStore(15, destination, [pair.DeclaredFields[1]], high),
                        new IrSlotLoad(16, 0, pair, result),
                        new IrGlobalWrite(17, 0, oldSp),
                    ],
                    new IrReturn(18, [result])
                ),
            ],
            16
        );
        foreach (
            var effect in new IrInstruction[]
            {
                new IrStaticFieldStore(13, [state], choose),
                new IrIndirectLoad(13, external, pair, new(16, IrType.Aggregate)),
            }
        )
        {
            var blocked = original with
            {
                ValueCount = 17,
                Blocks = original.Blocks.SetItem(3, original.Blocks[3] with { Instructions = original.Blocks[3].Instructions.Insert(0, effect) }),
            };
            Check(
                ReferenceEquals(blocked, MemoryAccessNormalizer.NormalizeMergedAddresses(blocked, fixture.Recovery.Layout, Analyze(blocked))),
                "Merged frame reads cannot move before effects or potentially throwing reads at the join"
            );
        }
        var body = MemoryAccessNormalizer.NormalizeMergedAddresses(original, fixture.Recovery.Layout, Analyze(original));
        Check(!ReferenceEquals(body, original), "A native wide read on a frame/external-address join executes on the selected incoming edge");
        ImmutableArray<ManagedLocalSlot> slots = [new(0, 0, 8, pair, true, 1)];
        for (var iteration = 0; iteration < 16; iteration++)
        {
            var before = body;
            (body, slots) = StackFrameSegregator.Segregate(
                body,
                fixture.Frontend,
                fixture.Recovery.Layout,
                Analyze(body),
                separateLifetimes: true,
                existingSlots: slots
            );
            if (!ReferenceEquals(before, body))
            {
                body = RecoveryFinalizer.SimplifyGraph(body);
                continue;
            }
            var (rewritten, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, Analyze(body), context);
            body = changed ? RecoveryFinalizer.SimplifyGraph(rewritten) : body;
            body = RecoveryFinalizer.NormalizePackedValueJoins(body, Analyze(body), fixture.Recovery.Layout, ref slots);
            if (ReferenceEquals(body, before))
                break;
        }
        Check(
            !body.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrGlobalRead or IrGlobalWrite or IrLoad or IrStore),
            "Distributing a selected read lets the local frame segregate while preserving the external aggregate type"
        );
        var module = new ModuleDefUser(
            "FrameJoins.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("FrameJoins", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "Widget", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        var definition = new TypeDefUser("Demo", "Pair", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
        };
        foreach (var name in new[] { "X", "Y" })
            definition.Fields.Add(new FieldDefUser(name, new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public));
        owner.Fields.Add(new FieldDefUser("SharedTotal", new FieldSig(module.CorLibTypes.Int32), FieldAttributes.Public | FieldAttributes.Static));
        module.Types.Add(owner);
        module.Types.Add(definition);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Definitions.Add(pair, definition);
        resolver.Definitions.Add(widget, owner);
        var run = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(
                new ValueTypeSig(definition),
                module.CorLibTypes.Int32,
                new ByRefSig(new ValueTypeSig(definition)),
                module.CorLibTypes.Int64
            ),
            MethodAttributes.Public | MethodAttributes.Static
        );
        owner.Methods.Add(run);
        var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(new(context, body, pair, parameters, slots, Analyze(body)), run, resolver);
        Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Selected frame load emits validated CIL", emitted));
        run.Body = emitted.Body;
        var bridge = new MethodDefUser(
            "WithNull",
            MethodSig.CreateStatic(module.CorLibTypes.Object, module.CorLibTypes.Int32, module.CorLibTypes.Int64),
            MethodAttributes.Public | MethodAttributes.Static
        )
        {
            Body = new CilBody(),
        };
        owner.Methods.Add(bridge);
        foreach (
            var instruction in new[]
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldc_I4_0.ToInstruction(),
                OpCodes.Conv_U.ToInstruction(),
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Call.ToInstruction(run),
                OpCodes.Box.ToInstruction(definition),
                OpCodes.Ret.ToInstruction(),
            }
        )
            bridge.Body.Instructions.Add(instruction);
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("FrameJoins", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var runtime = assembly.GetType(owner.FullName);
            var runtimePair = assembly.GetType(definition.FullName);
            var withNull = runtime.GetMethod("WithNull").CreateDelegate<Func<int, long, object>>();
            foreach (var bits in new ulong[] { 0, ulong.MaxValue, 0x800000007FFFFFFF, 0x123456789ABCDEF0 })
            {
                var value = withNull(1, unchecked((long)bits));
                Check(
                    (uint)(int)runtimePair.GetField("X").GetValue(value) == (uint)bits
                        && (uint)(int)runtimePair.GetField("Y").GetValue(value) == (uint)(bits >> 32)
                        && (int)runtime.GetField("SharedTotal").GetValue(null) == 11,
                    "The local path reads its saved bits without touching the unselected null external address"
                );
                Check(
                    TestAssert.Throws<NullReferenceException>(() => withNull(0, unchecked((long)bits)))
                        && (int)runtime.GetField("SharedTotal").GetValue(null) == 22,
                    "The selected null path throws only after its predecessor's observable write"
                );
                var externalValue = Activator.CreateInstance(runtimePair);
                runtimePair.GetField("X").SetValue(externalValue, -17);
                runtimePair.GetField("Y").SetValue(externalValue, 91);
                value = runtime.GetMethod("Run").Invoke(null, [0, externalValue, unchecked((long)bits)]);
                Check(
                    (int)runtimePair.GetField("X").GetValue(value) == -17 && (int)runtimePair.GetField("Y").GetValue(value) == 91,
                    "The external path reads its own aggregate instead of the coexisting frame value"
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
