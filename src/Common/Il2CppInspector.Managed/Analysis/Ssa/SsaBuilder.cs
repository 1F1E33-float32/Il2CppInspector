using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Ssa;

/// <summary>
/// Promotes mutable local variables into pruned block-parameter SSA form using backward liveness
/// and iterated dominance frontiers, preserving existing operand-stack block parameters.
/// </summary>
public static class SsaBuilder
{
    /// <summary>Returns whether a method body already satisfies pure SSA invariants.</summary>
    public static bool IsInSsaForm(IrMethodBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!body.Locals.IsEmpty || body.Blocks.IsEmpty)
            return false;
        var entry = body.Blocks[0];
        if (!entry.Parameters.Select(static p => p.Type).SequenceEqual(body.Signature.Parameters))
            return false;
        foreach (var block in body.Blocks)
        {
            if (IrSemantics.GetEdges(block.Terminator).Any(e => e.Target == entry.Id))
                return false;
            if (block.Instructions.Any(static i => i is IrLocalRead or IrLocalWrite))
                return false;
        }
        return true;
    }

    /// <summary>Constructs a pruned SSA method body with dense value numbering and zero mutable local instructions.</summary>
    public static IrMethodBody Build(IrMethodBody body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        cancellationToken.ThrowIfCancellationRequested();

        var prepared = EnsurePureEntryAndReachableBlocks(body);
        if (IsInSsaForm(prepared))
            return CompactValueIds(prepared);

        var cfg = new ControlFlowGraph(prepared);
        var dominators = DominatorTree.Compute(cfg);
        var nextValueId = prepared.ValueCount;

        // Establish entry block parameters matching Signature.Parameters.
        var entryBlock = cfg.EntryBlock;
        ImmutableArray<IrValue> entryParameters;
        if (entryBlock.Parameters.Length == prepared.Signature.Parameters.Length)
        {
            entryParameters = entryBlock.Parameters;
        }
        else if (entryBlock.Parameters.IsEmpty)
        {
            var paramBuilder = ImmutableArray.CreateBuilder<IrValue>(prepared.Signature.Parameters.Length);
            foreach (var paramType in prepared.Signature.Parameters)
                paramBuilder.Add(new(nextValueId++, paramType));
            entryParameters = paramBuilder.MoveToImmutable();
        }
        else
        {
            throw new InvalidDataException("Pre-SSA entry block cannot carry non-signature block parameters.");
        }

        // Discover only the local indices actually referenced in reachable blocks so large zero-initialized
        // IrLocalGroup declarations never allocate proportional to unreferenced slots.
        var referencedIndices = CollectReferencedLocalIndices(cfg);
        if (referencedIndices.Length == 0)
        {
            var updatedBlocks = prepared.Blocks.SetItem(0, entryBlock with { Parameters = entryParameters });
            return CompactValueIds(prepared with { Locals = [], Blocks = updatedBlocks, ValueCount = nextValueId });
        }

        var localTypes = new IrType[referencedIndices.Length];
        var slotByLocalIndex = new Dictionary<uint, int>(referencedIndices.Length);
        for (var s = 0; s < referencedIndices.Length; s++)
        {
            slotByLocalIndex.Add(referencedIndices[s], s);
            localTypes[s] = LookupLocalType(prepared.Locals, prepared.Signature.Parameters, referencedIndices[s]);
        }

        // Compute upward-exposed reads, writes, live-in bitsets and pruned frontier parameters per referenced local.
        var addedParamsByBlockIndex = new List<(int Slot, IrValue Parameter)>[cfg.BlockCount];
        for (var b = 0; b < cfg.BlockCount; b++)
            addedParamsByBlockIndex[b] = [];

        var upwardRead = new bool[cfg.BlockCount];
        var defined = new bool[cfg.BlockCount];
        var liveIn = new bool[cfg.BlockCount];
        var defBlocks = new List<int>();
        var livenessQueue = new Queue<int>();
        var needsEntryZeroConstant = new bool[referencedIndices.Length];

        for (var slot = 0; slot < referencedIndices.Length; slot++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var localIndex = referencedIndices[slot];
            var isParameter = localIndex < (uint)prepared.Signature.Parameters.Length;

            Array.Clear(upwardRead);
            Array.Clear(defined);
            Array.Clear(liveIn);
            defBlocks.Clear();

            for (var b = 0; b < cfg.BlockCount; b++)
            {
                var seenWrite = false;
                foreach (var inst in cfg.Blocks[b].Instructions)
                {
                    if (inst is IrLocalRead read && read.Index == localIndex && !seenWrite)
                        upwardRead[b] = true;
                    else if (inst is IrLocalWrite write && write.Index == localIndex)
                        seenWrite = true;
                }
                if (seenWrite)
                {
                    defined[b] = true;
                    defBlocks.Add(cfg.Blocks[b].Id);
                }
            }

            for (var b = 0; b < cfg.BlockCount; b++)
            {
                if (!upwardRead[b])
                    continue;
                liveIn[b] = true;
                livenessQueue.Enqueue(b);
            }

            while (livenessQueue.Count > 0)
            {
                var currentIdx = livenessQueue.Dequeue();
                foreach (var predId in cfg.GetPredecessorIds(cfg.Blocks[currentIdx].Id))
                {
                    var predIdx = cfg.GetBlockIndex(predId);
                    if (!defined[predIdx] && !liveIn[predIdx])
                    {
                        liveIn[predIdx] = true;
                        livenessQueue.Enqueue(predIdx);
                    }
                }
            }

            if (!isParameter && liveIn[0])
                needsEntryZeroConstant[slot] = true;
            if ((isParameter || liveIn[0]) && !defined[0])
                defBlocks.Add(cfg.EntryBlock.Id);

            // Even a single defining block inside a loop can have itself in its iterated dominance frontier.
            foreach (
                var frontierBlockId in dominators.GetIteratedDominanceFrontier(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(defBlocks))
            )
            {
                var frontierIdx = cfg.GetBlockIndex(frontierBlockId);
                if (frontierIdx == 0 || !liveIn[frontierIdx])
                    continue;
                addedParamsByBlockIndex[frontierIdx].Add((slot, new(nextValueId++, localTypes[slot])));
            }
        }

        // Pre-populate entry initial values (entry signature parameters + zero constants for upward-exposed locals).
        var entryInstructionsPrefix = new List<IrInstruction>();
        var entryAddress = GetEntryAddress(entryBlock);
        var stacks = new Stack<IrValue>[referencedIndices.Length];
        for (var s = 0; s < referencedIndices.Length; s++)
        {
            stacks[s] = new();
            var localIndex = referencedIndices[s];
            if (localIndex < (uint)entryParameters.Length)
            {
                stacks[s].Push(entryParameters[(int)localIndex]);
            }
            else if (needsEntryZeroConstant[s])
            {
                var zeroVal = new IrValue(nextValueId++, localTypes[s]);
                entryInstructionsPrefix.Add(new IrConstant(entryAddress, zeroVal, 0));
                stacks[s].Push(zeroVal);
            }
        }

        // Iterative pre-order walk of the dominator tree to rename local reads/writes and populate incoming edge tuples.
        var replacementByValueId = new IrValue[nextValueId];
        var hasReplacement = new bool[nextValueId];
        IrValue Resolve(IrValue value)
        {
            while ((uint)value.Id < (uint)hasReplacement.Length && hasReplacement[value.Id])
                value = replacementByValueId[value.Id];
            return value;
        }

        var rewrittenInstructions = new ImmutableArray<IrInstruction>[cfg.BlockCount];
        var rewrittenTerminators = new IrTerminator[cfg.BlockCount];
        var rewrittenParameters = new ImmutableArray<IrValue>[cfg.BlockCount];

        var renameStack = new Stack<(int BlockIndex, bool Exiting, List<int> PushedSlots)>();
        renameStack.Push((0, false, null));

        while (renameStack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (blockIndex, exiting, pushedSlots) = renameStack.Pop();
            if (exiting)
            {
                for (var i = pushedSlots.Count - 1; i >= 0; i--)
                    _ = stacks[pushedSlots[i]].Pop();
                continue;
            }

            var block = cfg.Blocks[blockIndex];
            var pushedHere = new List<int>();
            renameStack.Push((blockIndex, true, pushedHere));

            var addedParams = addedParamsByBlockIndex[blockIndex];
            if (blockIndex == 0)
            {
                rewrittenParameters[0] = entryParameters;
            }
            else if (addedParams.Count == 0)
            {
                rewrittenParameters[blockIndex] = block.Parameters;
            }
            else
            {
                var paramBuilder = ImmutableArray.CreateBuilder<IrValue>(block.Parameters.Length + addedParams.Count);
                paramBuilder.AddRange(block.Parameters);
                foreach (var (slot, parameter) in addedParams)
                {
                    paramBuilder.Add(parameter);
                    stacks[slot].Push(parameter);
                    pushedHere.Add(slot);
                }
                rewrittenParameters[blockIndex] = paramBuilder.MoveToImmutable();
            }

            var instBuilder = ImmutableArray.CreateBuilder<IrInstruction>(
                block.Instructions.Length + (blockIndex == 0 ? entryInstructionsPrefix.Count : 0)
            );
            if (blockIndex == 0 && entryInstructionsPrefix.Count > 0)
                instBuilder.AddRange(entryInstructionsPrefix);

            foreach (var instruction in block.Instructions)
            {
                switch (instruction)
                {
                    case IrLocalRead read:
                        var readSlot = slotByLocalIndex[read.Index];
                        replacementByValueId[read.Result.Id] = stacks[readSlot].Peek();
                        hasReplacement[read.Result.Id] = true;
                        break;
                    case IrLocalWrite write:
                        var writeSlot = slotByLocalIndex[write.Index];
                        stacks[writeSlot].Push(Resolve(write.Value));
                        pushedHere.Add(writeSlot);
                        break;
                    default:
                        instBuilder.Add(IrSemantics.RewriteOperands(instruction, Resolve));
                        break;
                }
            }
            rewrittenInstructions[blockIndex] = instBuilder.ToImmutable();

            rewrittenTerminators[blockIndex] = RewriteTerminatorWithPhiArguments(block.Terminator, Resolve, cfg, addedParamsByBlockIndex, stacks);

            var children = dominators.GetChildren(block.Id);
            for (var c = children.Length - 1; c >= 0; c--)
                renameStack.Push((cfg.GetBlockIndex(children[c]), false, null));
        }

        var finalBlocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.BlockCount);
        for (var b = 0; b < cfg.BlockCount; b++)
        {
            var original = cfg.Blocks[b];
            finalBlocks.Add(new(original.Id, rewrittenParameters[b], rewrittenInstructions[b], rewrittenTerminators[b]));
        }

        return CompactValueIds(new(prepared.Function, prepared.Signature, [], finalBlocks.MoveToImmutable(), nextValueId));
    }

    internal static IrMethodBody CompactValueIds(IrMethodBody body)
    {
        var remap = new int[body.ValueCount];
        Array.Fill(remap, -1);
        var nextId = 0;

        IrValue Define(IrValue value)
        {
            var mappedId = nextId++;
            remap[value.Id] = mappedId;
            return new(mappedId, value.Type);
        }

        IrValue MapUse(IrValue value)
        {
            if ((uint)value.Id >= (uint)remap.Length || remap[value.Id] < 0)
                throw new InvalidDataException($"IR operand %{value.Id} has no definition in the method body.");
            return new(remap[value.Id], value.Type);
        }

        // First assign dense IDs to every definition across all blocks, then rewrite all uses.
        var definedBlocks = new (ImmutableArray<IrValue> Parameters, ImmutableArray<IrInstruction> Instructions)[body.Blocks.Length];
        for (var b = 0; b < body.Blocks.Length; b++)
        {
            var block = body.Blocks[b];
            var newParams = block.Parameters.IsEmpty ? [] : block.Parameters.Select(Define).ToImmutableArray();
            var instBuilder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
                instBuilder.Add(IrSemantics.RewriteResults(inst, Define));
            definedBlocks[b] = (newParams, instBuilder.MoveToImmutable());
        }

        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        for (var b = 0; b < body.Blocks.Length; b++)
        {
            var original = body.Blocks[b];
            var (newParams, definedInsts) = definedBlocks[b];
            var mappedInsts = ImmutableArray.CreateBuilder<IrInstruction>(definedInsts.Length);
            foreach (var inst in definedInsts)
                mappedInsts.Add(IrSemantics.RewriteOperands(inst, MapUse));
            var mappedTerm = IrSemantics.RewriteTerminator(original.Terminator, MapUse);
            blocks.Add(new(original.Id, newParams, mappedInsts.MoveToImmutable(), mappedTerm));
        }

        return body with
        {
            Blocks = blocks.MoveToImmutable(),
            ValueCount = nextId,
        };
    }

    private static IrMethodBody EnsurePureEntryAndReachableBlocks(IrMethodBody body)
    {
        var cfg = new ControlFlowGraph(body);
        var entry = cfg.EntryBlock;
        var needsPreheader = !cfg.GetIncomingEdges(entry.Id).IsEmpty || (!body.Locals.IsEmpty && !entry.Parameters.IsEmpty);
        if (!needsPreheader && cfg.ReversePostOrder.Length == body.Blocks.Length)
            return body;

        var blocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.ReversePostOrder.Length + (needsPreheader ? 1 : 0));
        if (needsPreheader)
        {
            if (!entry.Parameters.IsEmpty)
                throw new InvalidDataException("Entry block with incoming edges cannot declare uninitialized entry block parameters.");
            var maxId = body.Blocks.Max(static b => b.Id);
            var addr = GetEntryAddress(entry);
            blocks.Add(new(maxId + 1, [], [], new IrBranch(addr, new(entry.Id, []))));
        }

        foreach (var id in cfg.ReversePostOrder)
            blocks.Add(cfg.GetBlock(id));
        return body with { Blocks = blocks.MoveToImmutable() };
    }

    private static uint[] CollectReferencedLocalIndices(ControlFlowGraph cfg)
    {
        var set = new HashSet<uint>();
        foreach (var block in cfg.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                if (inst is IrLocalRead read)
                    set.Add(read.Index);
                else if (inst is IrLocalWrite write)
                    set.Add(write.Index);
            }
        }
        if (set.Count == 0)
            return [];
        var sorted = set.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    private static IrType LookupLocalType(ImmutableArray<IrLocalGroup> groups, ImmutableArray<IrType> signatureParams, uint index)
    {
        var lo = 0;
        var hi = groups.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var group = groups[mid];
            if (index < group.Start)
                hi = mid - 1;
            else if ((ulong)index >= (ulong)group.Start + group.Count)
                lo = mid + 1;
            else
                return group.Type;
        }
        if (groups.IsEmpty && index < (uint)signatureParams.Length)
            return signatureParams[(int)index];
        throw new InvalidDataException($"Local index {index} is outside the function's local declarations.");
    }

    private static IrTerminator RewriteTerminatorWithPhiArguments(
        IrTerminator terminator,
        Func<IrValue, IrValue> resolve,
        ControlFlowGraph cfg,
        List<(int Slot, IrValue Parameter)>[] addedParamsByBlockIndex,
        Stack<IrValue>[] stacks
    )
    {
        IrEdge RewriteEdge(IrEdge edge)
        {
            var targetIdx = cfg.GetBlockIndex(edge.Target);
            var added = addedParamsByBlockIndex[targetIdx];
            if (edge.Arguments.IsEmpty && added.Count == 0)
                return edge;
            var builder = ImmutableArray.CreateBuilder<IrValue>(edge.Arguments.Length + added.Count);
            foreach (var arg in edge.Arguments)
                builder.Add(resolve(arg));
            foreach (var (slot, _) in added)
                builder.Add(stacks[slot].Peek());
            return new(edge.Target, builder.MoveToImmutable());
        }

        return terminator switch
        {
            IrBranch b => b with { Edge = RewriteEdge(b.Edge) },
            IrConditionalBranch b => b with
            {
                Condition = resolve(b.Condition),
                WhenTrue = RewriteEdge(b.WhenTrue),
                WhenFalse = RewriteEdge(b.WhenFalse),
            },
            IrSwitch s => s with { Selector = resolve(s.Selector), Cases = [.. s.Cases.Select(RewriteEdge)], Default = RewriteEdge(s.Default) },
            IrUnresolvedTerminator u => u with
            {
                OriginalTerminator = RewriteTerminatorWithPhiArguments(u.OriginalTerminator, resolve, cfg, addedParamsByBlockIndex, stacks),
            },
            _ => IrSemantics.RewriteTerminator(terminator, resolve),
        };
    }

    private static ulong GetEntryAddress(IrBlock entry) => !entry.Instructions.IsEmpty ? entry.Instructions[0].Address : entry.Terminator.Address;
}
