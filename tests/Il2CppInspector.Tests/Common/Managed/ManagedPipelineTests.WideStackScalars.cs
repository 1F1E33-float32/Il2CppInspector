using System.Collections.Immutable;
using System.Runtime.InteropServices;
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
    private static void VerifyWideStackScalarJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(spanConstructionPattern: 1);
        var context = fixture.Methods["Widget.StandaloneClassInit"];
        var single = fixture.Model.TypesByFullName["System.Single"];
        var longType = fixture.Model.TypesByFullName["System.Int64"];
        var factory = fixture.Methods["GenericUtil.Uninstantiated"].MakeGenericMethod(single);
        var input = new IrValue(0, IrType.Int64);
        var oldSp = new IrValue(1, IrType.Int32);
        var size = new IrValue(2, IrType.Int32);
        var frame = new IrValue(3, IrType.Int32);
        var delta = new IrValue(4, IrType.Int32);
        var second = new IrValue(5, IrType.Int32);
        var mask = new IrValue(6, IrType.Int32);
        var low = new IrValue(7, IrType.Float32);
        var high = new IrValue(8, IrType.Float32);
        var lowBits = new IrValue(9, IrType.Int32);
        var highBits = new IrValue(10, IrType.Int32);
        var lowWord = new IrValue(11, IrType.Int64);
        var highWord = new IrValue(12, IrType.Int64);
        var shift = new IrValue(13, IrType.Int64);
        var shifted = new IrValue(14, IrType.Int64);
        var packed = new IrValue(15, IrType.Int64);
        ImmutableArray<ManagedParameter> parameters = [new(0, false, longType, input)];
        IrMethodBody MakeBody(int offset = 4, bool reference = false) =>
            new(
                new(0, 0x1000, null, null, []),
                new([IrType.Int64], [IrType.Int64]),
                [],
                [
                    new(
                        0,
                        [input],
                        [
                            new IrGlobalRead(1, 0, oldSp),
                            new IrConstant(2, size, 16),
                            new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, size], frame),
                            new IrGlobalWrite(4, 0, frame),
                            new IrStore(5, new(0, 0, 3, 8, false), frame, input),
                            new IrConstant(6, delta, (ulong)offset),
                            new IrNumeric(7, IrNumericOperation.Add, [frame, delta], second),
                            new IrConstant(8, mask, 0x80000000),
                            new IrManagedCall(
                                9,
                                IrManagedCallKind.Static,
                                reference
                                    ? fixture.Methods["GenericUtil.Uninstantiated"].MakeGenericMethod(fixture.Model.TypesByFullName["System.Object"])
                                    : factory,
                                null,
                                [frame, mask],
                                null,
                                false
                            ),
                            new IrManagedCall(10, IrManagedCallKind.Static, factory, null, [second, mask], null, false),
                            new IrIndirectLoad(11, frame, single, low),
                            new IrIndirectLoad(12, second, single, high),
                            new IrGlobalWrite(13, 0, oldSp),
                            new IrNumeric(14, IrNumericOperation.Reinterpret, [low], lowBits),
                            new IrNumeric(15, IrNumericOperation.Reinterpret, [high], highBits),
                            new IrNumeric(16, IrNumericOperation.ExtendUnsigned, [lowBits], lowWord),
                            new IrNumeric(17, IrNumericOperation.ExtendUnsigned, [highBits], highWord),
                            new IrConstant(18, shift, 32),
                            new IrNumeric(19, IrNumericOperation.ShiftLeft, [highWord, shift], shifted),
                            new IrNumeric(20, IrNumericOperation.Or, [lowWord, shifted], packed),
                        ],
                        new IrReturn(21, [packed])
                    ),
                ],
                16
            );
        foreach (var rejected in new[] { MakeBody(offset: 2), MakeBody(offset: 8), MakeBody(reference: true) })
        {
            var types = ManagedTypePropagation.Analyze(rejected, context, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
            var (unchanged, _) = StackFrameSegregator.Segregate(rejected, fixture.Frontend, fixture.Recovery.Layout, types, separateLifetimes: true);
            Check(
                unchanged.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any(s => s.Access.Width == 8),
                "Wide scalar frame stores reject overlapping hints, uncovered bytes and reference storage"
            );
        }
        var body = MakeBody();
        ImmutableArray<ManagedLocalSlot> slots = [];
        for (var iteration = 0; iteration < 12; iteration++)
        {
            var types = Analyze(body);
            var (segregated, newSlots) = StackFrameSegregator.Segregate(
                body,
                fixture.Frontend,
                fixture.Recovery.Layout,
                types,
                separateLifetimes: true,
                existingSlots: slots
            );
            slots = newSlots;
            if (!ReferenceEquals(segregated, body))
            {
                body = RecoveryFinalizer.SimplifyGraph(segregated);
                continue;
            }
            var (rewritten, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, context);
            if (!changed)
                break;
            body = RecoveryFinalizer.SimplifyGraph(rewritten);
        }
        Check(
            slots.Count(s => s.SlotType == single) == 2
                && !body.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrStore or IrLoad or IrGlobalRead or IrGlobalWrite),
            "A coalesced native write separates into two address-taken float locals without leaving shadow-stack operations"
        );
        var module = new ModuleDefUser(
            "WideStackScalars.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("WideStackScalars", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "WideStackScalars", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var mutate = new MethodDefUser(
            "Mutate",
            MethodSig.CreateStatic(
                module.Import(typeof(ReadOnlySpan<float>)).ToTypeSig(),
                new ByRefSig(module.CorLibTypes.Single),
                module.CorLibTypes.Int32
            ),
            MethodAttributes.Public | MethodAttributes.Static
        )
        {
            Body = new CilBody(),
        };
        owner.Methods.Add(mutate);
        var toBits = module.Import(typeof(BitConverter).GetMethod("SingleToInt32Bits"));
        var fromBits = module.Import(typeof(BitConverter).GetMethod("Int32BitsToSingle"));
        var spanFactory = module.Import(typeof(MemoryMarshal).GetMethod("CreateReadOnlySpan").MakeGenericMethod(typeof(float)));
        foreach (
            var instruction in new[]
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Dup.ToInstruction(),
                OpCodes.Ldind_R4.ToInstruction(),
                OpCodes.Call.ToInstruction(toBits),
                OpCodes.Ldarg_1.ToInstruction(),
                OpCodes.Xor.ToInstruction(),
                OpCodes.Call.ToInstruction(fromBits),
                OpCodes.Stind_R4.ToInstruction(),
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldc_I4_1.ToInstruction(),
                OpCodes.Call.ToInstruction(spanFactory),
                OpCodes.Ret.ToInstruction(),
            }
        )
            mutate.Body.Instructions.Add(instruction);
        var resolver = new RuntimeCorLibResolver(module);
        resolver.Methods.Add(factory, mutate);
        var run = new MethodDefUser(
            "Run",
            MethodSig.CreateStatic(module.CorLibTypes.Int64, module.CorLibTypes.Int64),
            MethodAttributes.Public | MethodAttributes.Static
        );
        owner.Methods.Add(run);
        var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
            new(context, body, longType, parameters, slots, Analyze(body)),
            run,
            resolver
        );
        Check(emitted.Status == EmissionStatus.Emitted, FormatEmissionMessage("Wide scalar frame writes emit validated CIL", emitted));
        run.Body = emitted.Body;
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var loadContext = new AssemblyLoadContext("WideStackScalars", isCollectible: true);
        try
        {
            var assembly = loadContext.LoadFromStream(bytes);
            var execute = assembly.GetType(owner.FullName).GetMethod("Run").CreateDelegate<Func<long, long>>();
            uint[] words = [0, 0x80000000, 0x3F800000, 0xBF800000, 0x7F800000, 0xFF800000, 0x7FC12345, 0xFFC54321, 1, 0x007FFFFF];
            foreach (var a in words)
            foreach (var b in words)
            {
                var bits = (ulong)a | (ulong)b << 32;
                Check(
                    unchecked((ulong)execute((long)bits)) == (bits ^ 0x8000000080000000UL),
                    "Split stack locals preserve float NaN payloads, signed zero and mutations through separate managed byrefs"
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
