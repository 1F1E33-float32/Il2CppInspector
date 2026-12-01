using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Ssa;

/// <summary>
/// Lowers block-parameter SSA into local variable reads and writes while coalescing non-interfering
/// phi webs, splitting critical edges when required and decomposing simultaneous parallel copies.
/// </summary>
public static class SsaLowerer
{
    /// <summary>Lowers an intermediate method body out of block-parameter SSA while preserving simultaneous edge semantics.</summary>
    public static IrMethodBody Lower(IrMethodBody body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        cancellationToken.ThrowIfCancellationRequested();

        if (
            body.Blocks.All(static b => b.Parameters.IsEmpty)
            && body.Blocks.SelectMany(static b => IrSemantics.GetEdges(b.Terminator)).All(static e => e.Arguments.IsEmpty)
        )
            return CfgSimplifier.Simplify(body, cancellationToken: cancellationToken);

        var ssaBody = SsaBuilder.IsInSsaForm(body) ? body : SsaBuilder.Build(body, cancellationToken);
        var cfg = new ControlFlowGraph(ssaBody);
        var defUse = new DefUseIndex(ssaBody);
        var paramCount = ssaBody.Signature.Parameters.Length;

        var hasNonEntryBlockParams = false;
        for (var b = 1; b < cfg.BlockCount; b++)
        {
            if (!cfg.Blocks[b].Parameters.IsEmpty)
            {
                hasNonEntryBlockParams = true;
                break;
            }
        }

        if (paramCount == 0 && !hasNonEntryBlockParams)
            return ssaBody;

        // Collect all candidate SSA values that map to local slots:
        // indices 0..paramCount-1 are entry parameters (pinned to local slots 0..paramCount-1);
        // indices paramCount..candidateCount-1 are non-entry block parameters in deterministic RPO order.
        var candidates = new List<(IrValue Value, int BlockIndex, bool IsEntryParam)>();
        var candidateIndexByValueId = new Dictionary<int, int>();
        var entryBlock = cfg.EntryBlock;
        for (var p = 0; p < paramCount; p++)
        {
            var val = entryBlock.Parameters[p];
            candidateIndexByValueId.Add(val.Id, candidates.Count);
            candidates.Add((val, 0, true));
        }

        foreach (var blockId in cfg.ReversePostOrder)
        {
            var blockIndex = cfg.GetBlockIndex(blockId);
            if (blockIndex == 0)
                continue;
            foreach (var param in cfg.Blocks[blockIndex].Parameters)
            {
                candidateIndexByValueId.Add(param.Id, candidates.Count);
                candidates.Add((param, blockIndex, false));
            }
        }

        // Compute exact SSA LiveIn bitsets per candidate value: candidate c is LiveIn at block B
        // iff c is used inside B or downstream from B without passing through c's defining block.
        // Note: edge arguments on P -> S are evaluated at the end of P, so an edge argument makes c
        // live in P (if P != defBlock(c)), NOT LiveIn(S).
        var liveInByCandidate = ComputeCandidateLiveInBitsets(cfg, defUse, candidates);

        // Union-find equivalence classes for non-interfering connected block parameters.
        // Entry parameters 0..paramCount-1 cannot union with each other because each owns ABI local slot 0..paramCount-1.
        var parent = new int[candidates.Count];
        var pinnedSlot = new int[candidates.Count];
        var classMembers = new List<int>[candidates.Count];
        var classBlocks = new HashSet<int>[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            parent[i] = i;
            pinnedSlot[i] = i < paramCount ? i : -1;
            classMembers[i] = [i];
            classBlocks[i] = [candidates[i].BlockIndex];
        }

        int Find(int x)
        {
            while (parent[x] != x)
                x = parent[x] = parent[parent[x]];
            return x;
        }

        // Walk edges in deterministic RPO order and coalesce phi copy pairs (targetParam <- sourceCandidate)
        // whenever their equivalence classes have disjoint block definitions and non-interfering LiveIn ranges.
        foreach (var blockId in cfg.ReversePostOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var edge in cfg.GetOutgoingEdges(blockId))
            {
                var targetBlock = cfg.GetBlock(edge.TargetBlockId);
                for (var i = 0; i < targetBlock.Parameters.Length; i++)
                {
                    var arg = edge.Edge.Arguments[i];
                    if (!candidateIndexByValueId.TryGetValue(arg.Id, out var srcCand))
                        continue;
                    var dstCand = candidateIndexByValueId[targetBlock.Parameters[i].Id];
                    var rootA = Find(dstCand);
                    var rootB = Find(srcCand);
                    if (rootA == rootB)
                        continue;
                    if (pinnedSlot[rootA] >= 0 && pinnedSlot[rootB] >= 0)
                        continue;
                    if (!CanCoalesceClasses(rootA, rootB, candidates, classMembers, classBlocks, liveInByCandidate))
                        continue;

                    // Keep pinned slot leader if one class owns an entry parameter slot; otherwise keep lower index.
                    var (keep, drop) = pinnedSlot[rootA] >= 0 || (pinnedSlot[rootB] < 0 && rootA < rootB) ? (rootA, rootB) : (rootB, rootA);
                    parent[drop] = keep;
                    classMembers[keep].AddRange(classMembers[drop]);
                    classBlocks[keep].UnionWith(classBlocks[drop]);
                    classMembers[drop] = null;
                    classBlocks[drop] = null;
                }
            }
        }

        // Assign concrete local indices: 0..paramCount-1 for entry parameters, then paramCount.. for remaining phi classes.
        var nextLocalIndex = (uint)paramCount;
        var localIndexByLeader = new Dictionary<int, uint>(candidates.Count);
        var localTypes = new List<IrType>(candidates.Count);
        for (var p = 0; p < paramCount; p++)
        {
            var leader = Find(p);
            localIndexByLeader[leader] = (uint)p;
            localTypes.Add(ssaBody.Signature.Parameters[p]);
        }
        for (var c = paramCount; c < candidates.Count; c++)
        {
            var leader = Find(c);
            if (!localIndexByLeader.ContainsKey(leader))
            {
                localIndexByLeader.Add(leader, nextLocalIndex++);
                localTypes.Add(candidates[c].Value.Type);
            }
        }

        var homeLocalByValueId = new Dictionary<int, uint>(candidates.Count);
        var classLeaderByLocal = new Dictionary<uint, int>(localIndexByLeader.Count);
        foreach (var (leader, localIdx) in localIndexByLeader)
            classLeaderByLocal[localIdx] = leader;
        for (var c = 0; c < candidates.Count; c++)
            homeLocalByValueId[candidates[c].Value.Id] = localIndexByLeader[Find(c)];

        // Determine which block parameters still have real uses once internal self-copy edge arguments are dropped.
        var neededParameterReads = new HashSet<int>(candidates.Count);
        foreach (var (candidateVal, _, _) in candidates)
        {
            var candLocal = homeLocalByValueId[candidateVal.Id];
            foreach (var use in defUse.GetUses(candidateVal))
            {
                if (use.Kind != ValueUseKind.EdgeArgument)
                {
                    neededParameterReads.Add(candidateVal.Id);
                    break;
                }
                var outEdge = cfg.GetOutgoingEdges(use.BlockId)[use.EdgeOrdinal];
                var targetParam = cfg.GetBlock(outEdge.TargetBlockId).Parameters[use.OperandIndex];
                if (homeLocalByValueId[targetParam.Id] != candLocal)
                {
                    neededParameterReads.Add(candidateVal.Id);
                    break;
                }
            }
        }

        // Prepare mutable instruction lists per existing block and emit IrLocalRead at the start of each block
        // only for parameters that still have at least one non-eliminated use.
        var blockInstructions = new List<IrInstruction>[cfg.BlockCount];
        for (var b = 0; b < cfg.BlockCount; b++)
        {
            var block = cfg.Blocks[b];
            var list = new List<IrInstruction>(block.Parameters.Length + block.Instructions.Length + 4);
            var readAddress = GetBlockStartAddress(block);
            foreach (var param in block.Parameters)
            {
                if (neededParameterReads.Contains(param.Id))
                    list.Add(new IrLocalRead(readAddress, homeLocalByValueId[param.Id], param));
            }
            list.AddRange(block.Instructions);
            blockInstructions[b] = list;
        }

        // Fresh scratch locals allocated on demand to break parallel-copy permutation cycles without aliasing distinct types.
        uint GetScratchLocal(IrType type)
        {
            var scratch = nextLocalIndex++;
            localTypes.Add(type);
            return scratch;
        }

        var nextValueId = ssaBody.ValueCount;
        var maxBlockId = cfg.Blocks.Max(static b => b.Id);
        var splitBlocks = new List<IrBlock>();
        var updatedTerminators = new IrTerminator[cfg.BlockCount];

        for (var b = 0; b < cfg.BlockCount; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = cfg.Blocks[b];
            var outgoing = cfg.GetOutgoingEdges(block.Id);
            if (outgoing.IsEmpty)
            {
                updatedTerminators[b] = block.Terminator;
                continue;
            }

            if (outgoing.Length == 1)
            {
                var copies = CollectEdgeCopies(outgoing[0].Edge, cfg, homeLocalByValueId);
                if (copies.Count > 0)
                    EmitParallelCopies(blockInstructions[b], block.Terminator.Address, copies, GetScratchLocal, ref nextValueId);
                updatedTerminators[b] = new IrBranch(block.Terminator.Address, new(outgoing[0].TargetBlockId, []));
                continue;
            }

            // Multi-edge terminator (IrConditionalBranch or IrSwitch):
            // Check if all edges requiring copies can safely run in-block (only when every outgoing edge
            // executes identical copies, no written local clobbers the terminator condition/selector, and
            // no written local is live-in on an edge that does not assign it). Otherwise split only edges
            // that actually have non-empty copies, deduplicating identical (TargetBlockId, Copies) trampolines.
            var copiesPerEdge = new List<(uint DestLocal, IrValue SourceValue, uint? SourceHomeLocal)>[outgoing.Length];
            var anyCopies = false;
            for (var e = 0; e < outgoing.Length; e++)
            {
                copiesPerEdge[e] = CollectEdgeCopies(outgoing[e].Edge, cfg, homeLocalByValueId);
                if (copiesPerEdge[e].Count > 0)
                    anyCopies = true;
            }

            if (!anyCopies)
            {
                updatedTerminators[b] = StripEdgeArguments(block.Terminator);
                continue;
            }

            if (
                CanEmitMultiEdgeCopiesInBlock(
                    block.Terminator,
                    outgoing,
                    copiesPerEdge,
                    homeLocalByValueId,
                    classLeaderByLocal,
                    classMembers,
                    liveInByCandidate,
                    cfg
                )
            )
            {
                EmitParallelCopies(blockInstructions[b], block.Terminator.Address, copiesPerEdge[0], GetScratchLocal, ref nextValueId);
                updatedTerminators[b] = StripEdgeArguments(block.Terminator);
                continue;
            }

            var splitTargetBySignature = new Dictionary<string, int>();
            var newTargets = new int[outgoing.Length];
            for (var e = 0; e < outgoing.Length; e++)
            {
                var copies = copiesPerEdge[e];
                var originalTarget = outgoing[e].TargetBlockId;
                if (copies.Count == 0)
                {
                    newTargets[e] = originalTarget;
                    continue;
                }

                var key = BuildSplitEdgeKey(originalTarget, copies);
                if (!splitTargetBySignature.TryGetValue(key, out var trampolineId))
                {
                    trampolineId = ++maxBlockId;
                    splitTargetBySignature.Add(key, trampolineId);
                    var trampolineInsts = new List<IrInstruction>(copies.Count + 2);
                    EmitParallelCopies(trampolineInsts, block.Terminator.Address, copies, GetScratchLocal, ref nextValueId);
                    splitBlocks.Add(new(trampolineId, [], [.. trampolineInsts], new IrBranch(block.Terminator.Address, new(originalTarget, []))));
                }
                newTargets[e] = trampolineId;
            }

            updatedTerminators[b] = RewriteMultiEdgeTargets(block.Terminator, newTargets);
        }

        var finalBlocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.BlockCount + splitBlocks.Count);
        for (var b = 0; b < cfg.BlockCount; b++)
            finalBlocks.Add(new(cfg.Blocks[b].Id, [], [.. blockInstructions[b]], updatedTerminators[b]));
        finalBlocks.AddRange(splitBlocks);

        var localGroups = BuildCompactLocalGroups(localTypes, paramCount);
        var lowered = new IrMethodBody(ssaBody.Function, ssaBody.Signature, localGroups, finalBlocks.MoveToImmutable(), nextValueId);
        lowered = CfgSimplifier.Simplify(lowered, cancellationToken: cancellationToken);
        return SsaBuilder.CompactValueIds(lowered);
    }

    private static ulong[][] ComputeCandidateLiveInBitsets(
        ControlFlowGraph cfg,
        DefUseIndex defUse,
        List<(IrValue Value, int BlockIndex, bool IsEntryParam)> candidates
    )
    {
        var wordCount = (cfg.BlockCount + 63) >> 6;
        var liveIn = new ulong[candidates.Count][];
        var worklist = new Queue<int>();

        for (var c = 0; c < candidates.Count; c++)
        {
            var bits = new ulong[wordCount];
            liveIn[c] = bits;
            var (value, defBlockIdx, _) = candidates[c];
            var uses = defUse.GetUses(value);
            if (uses.IsEmpty)
                continue;

            foreach (var use in uses)
            {
                // An EdgeArgument on P -> S is evaluated in P (use.BlockId == P.Id), so its starting block is P.
                var useBlockIdx = cfg.GetBlockIndex(use.BlockId);
                if (useBlockIdx != defBlockIdx && SetBit(bits, useBlockIdx))
                    worklist.Enqueue(useBlockIdx);
            }

            while (worklist.Count > 0)
            {
                var currentIdx = worklist.Dequeue();
                foreach (var predId in cfg.GetPredecessorIds(cfg.Blocks[currentIdx].Id))
                {
                    var predIdx = cfg.GetBlockIndex(predId);
                    if (predIdx != defBlockIdx && SetBit(bits, predIdx))
                        worklist.Enqueue(predIdx);
                }
            }
        }
        return liveIn;
    }

    private static bool CanCoalesceClasses(
        int rootA,
        int rootB,
        List<(IrValue Value, int BlockIndex, bool IsEntryParam)> candidates,
        List<int>[] classMembers,
        HashSet<int>[] classBlocks,
        ulong[][] liveInByCandidate
    )
    {
        if (candidates[rootA].Value.Type != candidates[rootB].Value.Type)
            return false;

        // Two block parameters in the same basic block cannot share a single local slot.
        foreach (var blockIdx in classBlocks[rootB])
        {
            if (classBlocks[rootA].Contains(blockIdx))
                return false;
        }

        // By the SSA dominance property, two block-parameter definitions in distinct blocks have overlapping
        // live ranges (or clobber a live value at an incoming edge store) iff one is LiveIn at the other's block.
        foreach (var memberA in classMembers[rootA])
        {
            var blockA = candidates[memberA].BlockIndex;
            var liveInA = liveInByCandidate[memberA];
            foreach (var memberB in classMembers[rootB])
            {
                var blockB = candidates[memberB].BlockIndex;
                if (TestBit(liveInA, blockB) || TestBit(liveInByCandidate[memberB], blockA))
                    return false;
            }
        }
        return true;
    }

    private static List<(uint DestLocal, IrValue SourceValue, uint? SourceHomeLocal)> CollectEdgeCopies(
        IrEdge edge,
        ControlFlowGraph cfg,
        Dictionary<int, uint> homeLocalByValueId
    )
    {
        var target = cfg.GetBlock(edge.Target);
        if (target.Parameters.IsEmpty)
            return [];

        var copies = new List<(uint DestLocal, IrValue SourceValue, uint? SourceHomeLocal)>(target.Parameters.Length);
        for (var i = 0; i < target.Parameters.Length; i++)
        {
            var destLocal = homeLocalByValueId[target.Parameters[i].Id];
            var srcVal = edge.Arguments[i];
            uint? srcHome = homeLocalByValueId.TryGetValue(srcVal.Id, out var home) ? home : null;
            if (srcHome == destLocal)
                continue;
            copies.Add((destLocal, srcVal, srcHome));
        }
        return copies;
    }

    private static bool CanEmitMultiEdgeCopiesInBlock(
        IrTerminator terminator,
        ImmutableArray<CfgEdge> outgoing,
        List<(uint DestLocal, IrValue SourceValue, uint? SourceHomeLocal)>[] copiesPerEdge,
        Dictionary<int, uint> homeLocalByValueId,
        Dictionary<uint, int> classLeaderByLocal,
        List<int>[] classMembers,
        ulong[][] liveInByCandidate,
        ControlFlowGraph cfg
    )
    {
        var first = copiesPerEdge[0];
        if (first.Count == 0)
            return false;

        for (var e = 1; e < copiesPerEdge.Length; e++)
        {
            var other = copiesPerEdge[e];
            if (other.Count != first.Count)
                return false;
            for (var i = 0; i < first.Count; i++)
            {
                if (first[i].DestLocal != other[i].DestLocal || first[i].SourceValue != other[i].SourceValue)
                    return false;
            }
        }

        // Ensure no written destination local is the home local of the branch condition or switch selector.
        foreach (var termOperand in IrSemantics.GetDirectTerminatorOperands(terminator))
        {
            if (homeLocalByValueId.TryGetValue(termOperand.Id, out var condHome) && first.Any(c => c.DestLocal == condHome))
                return false;
        }

        // Also ensure every outgoing edge actually targets a block whose parameter owns DestLocal (otherwise
        // an edge might have had identical copies only trivially while another member was live-in).
        for (var e = 0; e < outgoing.Length; e++)
        {
            var targetBlockIdx = cfg.GetBlockIndex(outgoing[e].TargetBlockId);
            var targetParams = cfg.Blocks[targetBlockIdx].Parameters;
            foreach (var (destLocal, _, _) in first)
            {
                var definesDestAtEntry = false;
                foreach (var p in targetParams)
                {
                    if (homeLocalByValueId[p.Id] == destLocal)
                    {
                        definesDestAtEntry = true;
                        break;
                    }
                }
                if (definesDestAtEntry)
                    continue;
                if (classLeaderByLocal.TryGetValue(destLocal, out var leader))
                {
                    foreach (var member in classMembers[leader])
                    {
                        if (TestBit(liveInByCandidate[member], targetBlockIdx))
                            return false;
                    }
                }
            }
        }
        return true;
    }

    private static void EmitParallelCopies(
        List<IrInstruction> instructions,
        ulong address,
        List<(uint DestLocal, IrValue SourceValue, uint? SourceHomeLocal)> copies,
        Func<IrType, uint> getScratchLocal,
        ref int nextValueId
    )
    {
        if (copies.Count == 1)
        {
            instructions.Add(new IrLocalWrite(address, copies[0].DestLocal, copies[0].SourceValue));
            return;
        }

        var remaining = copies.Count;
        var done = new bool[copies.Count];
        var dest = new uint[copies.Count];
        var srcVal = new IrValue[copies.Count];
        var srcHome = new uint?[copies.Count];
        for (var i = 0; i < copies.Count; i++)
        {
            dest[i] = copies[i].DestLocal;
            srcVal[i] = copies[i].SourceValue;
            srcHome[i] = copies[i].SourceHomeLocal;
        }

        while (remaining > 0)
        {
            var progressed = false;
            for (var i = 0; i < copies.Count; i++)
            {
                if (done[i])
                    continue;
                var clobbersPendingSource = false;
                for (var j = 0; j < copies.Count; j++)
                {
                    if (!done[j] && j != i && srcHome[j] == dest[i])
                    {
                        clobbersPendingSource = true;
                        break;
                    }
                }
                if (clobbersPendingSource)
                    continue;

                instructions.Add(new IrLocalWrite(address, dest[i], srcVal[i]));
                done[i] = true;
                remaining--;
                progressed = true;
            }

            if (progressed)
                continue;

            // Break a permutation cycle by saving one source value into a typed scratch local.
            var pivot = Array.IndexOf(done, false);
            var savedLocal = srcHome[pivot].Value;
            var savedValue = srcVal[pivot];
            var scratchLocal = getScratchLocal(savedValue.Type);
            var scratchReadValue = new IrValue(nextValueId++, savedValue.Type);
            instructions.Add(new IrLocalWrite(address, scratchLocal, savedValue));
            instructions.Add(new IrLocalRead(address, scratchLocal, scratchReadValue));

            for (var j = 0; j < copies.Count; j++)
            {
                if (!done[j] && srcHome[j] == savedLocal)
                {
                    srcVal[j] = scratchReadValue;
                    srcHome[j] = scratchLocal;
                }
            }
        }
    }

    private static string BuildSplitEdgeKey(int targetBlockId, List<(uint DestLocal, IrValue SourceValue, uint? SourceHomeLocal)> copies) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{targetBlockId}:{string.Join(',', copies.Select(static c => $"{c.DestLocal}={c.SourceValue.Id}"))}"
        );

    private static IrTerminator StripEdgeArguments(IrTerminator terminator) =>
        terminator switch
        {
            IrBranch b => new IrBranch(b.Address, new(b.Edge.Target, [])),
            IrConditionalBranch b => new IrConditionalBranch(b.Address, b.Condition, new(b.WhenTrue.Target, []), new(b.WhenFalse.Target, [])),
            IrSwitch s => new IrSwitch(s.Address, s.Selector, [.. s.Cases.Select(static c => new IrEdge(c.Target, []))], new(s.Default.Target, [])),
            _ => terminator,
        };

    private static IrTerminator RewriteMultiEdgeTargets(IrTerminator terminator, int[] targets) =>
        terminator switch
        {
            IrConditionalBranch b => new IrConditionalBranch(b.Address, b.Condition, new(targets[0], []), new(targets[1], [])),
            IrSwitch s => new IrSwitch(
                s.Address,
                s.Selector,
                [.. Enumerable.Range(0, s.Cases.Length).Select(i => new IrEdge(targets[i], []))],
                new(targets[s.Cases.Length], [])
            ),
            _ => terminator,
        };

    private static ImmutableArray<IrLocalGroup> BuildCompactLocalGroups(List<IrType> localTypes, int paramCount)
    {
        if (localTypes.Count == 0)
            return [];
        var groups = ImmutableArray.CreateBuilder<IrLocalGroup>();
        var index = 0;
        while (index < localTypes.Count)
        {
            var isParam = index < paramCount;
            var limit = isParam ? paramCount : localTypes.Count;
            var type = localTypes[index];
            var start = (uint)index;
            uint count = 1;
            index++;
            while (index < limit && localTypes[index] == type)
            {
                count++;
                index++;
            }
            groups.Add(new(start, count, type, isParam));
        }
        return groups.ToImmutable();
    }

    private static ulong GetBlockStartAddress(IrBlock block) =>
        !block.Instructions.IsEmpty ? block.Instructions[0].Address : block.Terminator.Address;

    private static bool SetBit(ulong[] bits, int index)
    {
        var word = index >> 6;
        var mask = 1UL << (index & 63);
        if ((bits[word] & mask) != 0)
            return false;
        bits[word] |= mask;
        return true;
    }

    private static bool TestBit(ulong[] bits, int index) => (bits[index >> 6] & (1UL << (index & 63))) != 0;
}
