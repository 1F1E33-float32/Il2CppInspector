using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal sealed class NativeControlFlowInliner
{
    private readonly HashSet<(ulong Target, ulong Site)> _expanded = [];
    private int _instructionBudget = 2048;

    public IrMethodBody Rewrite(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref ImmutableArray<ManagedLocalSlot> localSlots,
        bool onlyTraps = false,
        MethodBase callerMethod = null
    )
    {
        if (body.Blocks.Length > 512 || body.Blocks.Sum(static b => b.Instructions.Length) > 4096)
            return body;
        foreach (var block in body.Blocks)
        {
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                if (
                    block.Instructions[index] is not IrDirectCall { IsTailCall: false } call
                    || call.Target.ManagedMethods.Any(static m => m.IsGenericMethod || m.DeclaringType.IsGenericType)
                    || _expanded.Contains((call.Target.Identity, call.Address))
                    || frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out _)
                )
                    continue;
                var beforeTrap = index == block.Instructions.Length - 1 && block.Terminator is IrTrap;
                if (onlyTraps && !beforeTrap)
                    continue;
                if (!beforeTrap && ManagedTypePropagation.TryResolveDirectCallee(call, frontend, types.AsSpan()) is not null)
                    continue;
                if (
                    !frontend.TryGetNativeBody(call.Target, out var native)
                    || native.Blocks.Length > 32
                    || !native.Signature.Parameters.SequenceEqual(call.Signature.Parameters)
                    || !native.Signature.Results.SequenceEqual(call.Signature.Results)
                    || native.Blocks.Any(static b => b.Terminator is not (IrBranch or IrConditionalBranch or IrSwitch or IrReturn or IrTrap))
                    || native
                        .Blocks.SelectMany(static b => b.Instructions)
                        .Any(static i =>
                            i
                                is not (
                                    IrConstant
                                    or IrNumeric
                                    or IrSelect
                                    or IrLoad
                                    or IrStore
                                    or IrDirectCall
                                    or IrIndirectCall
                                    or IrGlobalRead
                                    or IrGlobalWrite
                                )
                        )
                )
                    continue;
                // A known managed call is expanded only at an unreachable continuation and
                // only if its actual native body has no normal return. Preserve its exception
                // construction and throw path instead of inventing a replacement for a trap.
                if (beforeTrap && native.Blocks.Any(static b => b.Terminator is IrReturn))
                    continue;
                var count = native.Blocks.Sum(static b => b.Instructions.Length);
                if (count > 96)
                    continue;
                var constants = ManagedTypePropagation.BuildConstantMap(body);
                native = MethodAnalysis.SpecializeParameters(
                    native,
                    [.. call.Arguments.Select(v => constants.TryGetValue(v.Id, out var c) ? (ulong?)c : null)]
                );
                if (!TryPrepareNativeBody(native, call, frontend, layout, types, callerMethod, out native, out var slots))
                    continue;
                count = native.Blocks.Sum(static b => b.Instructions.Length);
                if (count + 1 > _instructionBudget)
                    continue;
                _instructionBudget -= count + 1;
                _expanded.Add((call.Target.Identity, call.Address));
                var slotBase = localSlots.Length;
                var frame = localSlots.IsEmpty ? 0 : localSlots.Max(static s => s.FrameId) + 1;
                localSlots = localSlots.AddRange(slots.Select(s => s with { SlotIndex = s.SlotIndex + slotBase, FrameId = s.FrameId + frame }));
                return Inline(body, block, index, call, native, slotBase);
            }
        }
        return body;
    }

    private static bool TryPrepareNativeBody(
        IrMethodBody body,
        IrDirectCall call,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> callerTypes,
        MethodBase callerMethod,
        out IrMethodBody segregated,
        out ImmutableArray<ManagedLocalSlot> slots
    )
    {
        // Isolate the callee's frame before joining control flow. Reading the
        // caller's SP twice would merge unrelated lifetimes and local indices.
        var parameters = call
            .Arguments.Select(
                (arg, i) =>
                {
                    var type = callerTypes[arg.Id];
                    var managedType = type.Kind
                        is ManagedValueKind.Scalar
                            or ManagedValueKind.Value
                            or ManagedValueKind.ObjectReference
                            or ManagedValueKind.ByRef
                            or ManagedValueKind.StackSlotAddress
                        ? type.Type
                        : null;
                    return new AbiParameterBinding(
                        AbiParameterRole.Parameter,
                        i,
                        managedType,
                        type.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress,
                        arg.Type
                    );
                }
            )
            .ToImmutableArray();
        var signature = new AbiMethodSignature(parameters, layout.SystemVoidType, null, false);
        var entryTypes = call
            .Arguments.Select(arg =>
                callerTypes[arg.Id] is { Kind: ManagedValueKind.StackSlotAddress } slot ? ManagedValueType.ByRef(slot.Type) : callerTypes[arg.Id]
            )
            .ToImmutableArray();
        segregated = body;
        slots = [];
        for (var iteration = 0; iteration < 16; iteration++)
        {
            var previous = segregated;
            if (callerMethod is not null)
                segregated = GuardAndHelperRewriter.Rewrite(segregated, callerMethod, frontend, layout, signature, entryTypes);
            var types = ManagedTypePropagation.Analyze(segregated, null, frontend, layout, signature, entryTypes: entryTypes);
            if (segregated.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrGlobalRead or IrGlobalWrite))
                (segregated, slots) = StackFrameSegregator.Segregate(
                    segregated,
                    frontend,
                    layout,
                    types,
                    separateLifetimes: true,
                    existingSlots: slots
                );
            if (callerMethod is not null)
            {
                types = ManagedTypePropagation.Analyze(segregated, null, frontend, layout, signature, entryTypes: entryTypes);
                (segregated, _) = MemoryAndCallRecoverer.Recover(segregated, frontend, layout, types);
            }
            if (ReferenceEquals(segregated, previous))
                break;
            segregated = RecoveryFinalizer.SimplifyGraph(segregated);
        }
        // Budget the operations actually inserted, after dead frame traffic and
        // runtime guards have been removed using the call site's argument types.
        return !segregated.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrGlobalRead or IrGlobalWrite);
    }

    private static IrMethodBody Inline(IrMethodBody body, IrBlock caller, int callIndex, IrDirectCall call, IrMethodBody native, int slotBase)
    {
        var nextValue = body.ValueCount;
        var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
        var continuation = nextBlock++;
        var blockIds = native.Blocks.ToDictionary(static b => b.Id, _ => nextBlock++);
        var values = new Dictionary<int, IrValue>();
        foreach (var block in native.Blocks)
        {
            foreach (var value in block.Parameters.Concat(block.Instructions.SelectMany(static i => IrSemantics.GetResults(i))))
                values.Add(value.Id, new(nextValue++, value.Type));
        }
        var blocks = ImmutableArray.CreateBuilder<IrBlock>();
        foreach (var block in body.Blocks)
        {
            blocks.Add(
                block.Id == caller.Id
                    ? block with
                    {
                        Instructions = block.Instructions[..callIndex],
                        Terminator = new IrBranch(call.Address, new(blockIds[native.Blocks[0].Id], call.Arguments)),
                    }
                    : block
            );
        }
        blocks.Add(new(continuation, call.Results, caller.Instructions[(callIndex + 1)..], caller.Terminator));
        foreach (var block in native.Blocks)
        {
            var terminator = IrSemantics.RewriteTerminator(block.Terminator, Map);
            terminator = terminator switch
            {
                IrBranch branch => branch with { Edge = Edge(branch.Edge) },
                IrConditionalBranch branch => branch with { WhenTrue = Edge(branch.WhenTrue), WhenFalse = Edge(branch.WhenFalse) },
                IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Edge)], Default = Edge(branch.Default) },
                IrReturn returned => new IrBranch(returned.Address, new(continuation, returned.Values)),
                _ => terminator,
            };
            blocks.Add(
                new(
                    blockIds[block.Id],
                    [.. block.Parameters.Select(Map)],
                    [.. block.Instructions.Select(i => RemapSlot(IrSemantics.RewriteResults(IrSemantics.RewriteOperands(i, Map), Map)))],
                    terminator
                )
            );
        }
        return RecoveryFinalizer.SimplifyGraph(body with { Blocks = blocks.ToImmutable(), ValueCount = nextValue });

        IrValue Map(IrValue value) => values[value.Id];
        IrEdge Edge(IrEdge edge) => edge with { Target = blockIds[edge.Target] };
        IrInstruction RemapSlot(IrInstruction instruction) =>
            instruction switch
            {
                IrSlotAddress address => address with { SlotIndex = address.SlotIndex + slotBase },
                IrSlotLoad load => load with { SlotIndex = load.SlotIndex + slotBase },
                IrSlotStore store => store with { SlotIndex = store.SlotIndex + slotBase },
                _ => instruction,
            };
    }
}
