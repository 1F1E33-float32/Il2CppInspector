using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.ControlFlow;

/// <summary>
/// Simplifies control-flow structure: folds constant branches and switches, trims redundant switch cases,
/// removes unreachable blocks, threads empty jump blocks, merges single-predecessor chains and orders blocks in RPO.
/// </summary>
public static class CfgSimplifier
{
    /// <summary>Canonicalizes the control-flow graph of a method body while preserving side effects, traps and edge value flow.</summary>
    public static IrMethodBody Simplify(IrMethodBody body, Func<IrValue, ulong?> tryGetConstant = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        cancellationToken.ThrowIfCancellationRequested();

        var blocks = new Dictionary<int, IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
            blocks.Add(block.Id, block);
        var entryId = body.Blocks[0].Id;

        var changed = true;
        while (changed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            changed = false;

            foreach (var id in blocks.Keys.ToArray())
            {
                var block = blocks[id];
                var folded = FoldTerminator(block.Terminator, tryGetConstant);
                if (!ReferenceEquals(folded, block.Terminator))
                {
                    blocks[id] = block with { Terminator = folded };
                    changed = true;
                }
            }

            var current = body with { Blocks = [blocks[entryId], .. blocks.Values.Where(b => b.Id != entryId)] };
            var cfg = new ControlFlowGraph(current);
            var dominators = DominatorTree.Compute(cfg);
            foreach (var block in current.Blocks)
            {
                if (!cfg.IsReachable(block.Id) || block.Terminator is not IrConditionalBranch branch)
                    continue;
                for (
                    var ancestor = dominators.GetImmediateDominator(block.Id);
                    ancestor is { } parentId;
                    ancestor = dominators.GetImmediateDominator(parentId)
                )
                {
                    if (
                        cfg.GetBlock(parentId).Terminator is not IrConditionalBranch parent
                        || parent.Condition != branch.Condition
                        || parent.WhenTrue.Target == parent.WhenFalse.Target
                    )
                        continue;
                    bool DominatesEdge(IrEdge edge) =>
                        edge.Target != entryId
                        && cfg.GetIncomingEdges(edge.Target) is [{ SourceBlockId: var source }]
                        && source == parentId
                        && dominators.Dominates(edge.Target, block.Id);
                    var onTrue = DominatesEdge(parent.WhenTrue);
                    var onFalse = DominatesEdge(parent.WhenFalse);
                    if (!onTrue && !onFalse)
                        continue;
                    // The same SSA condition cannot change along a dominated
                    // edge. Keep block side effects, only prune the impossible exit.
                    blocks[block.Id] = block with
                    {
                        Terminator = new IrBranch(branch.Address, onTrue ? branch.WhenTrue : branch.WhenFalse),
                    };
                    changed = true;
                    break;
                }
            }

            var reachable = ComputeReachableOrder(blocks, entryId);
            if (reachable.Count != blocks.Count)
            {
                var reachableSet = new HashSet<int>(reachable);
                foreach (var id in blocks.Keys.ToArray())
                {
                    if (!reachableSet.Contains(id))
                        blocks.Remove(id);
                }
                changed = true;
            }

            changed |= ThreadEmptyBlocks(blocks, entryId, reachable);
            if (changed)
                reachable = ComputeReachableOrder(blocks, entryId);

            changed |= MergeSinglePredecessorBlocks(blocks, entryId, reachable);
        }

        var finalOrder = ComputeReachableOrder(blocks, entryId);
        var resultBlocks = ImmutableArray.CreateBuilder<IrBlock>(finalOrder.Count);
        foreach (var id in finalOrder)
            resultBlocks.Add(blocks[id]);
        return body with { Blocks = resultBlocks.MoveToImmutable() };
    }

    private static IrTerminator FoldTerminator(IrTerminator terminator, Func<IrValue, ulong?> tryGetConstant)
    {
        switch (terminator)
        {
            case IrConditionalBranch conditional:
                if (tryGetConstant?.Invoke(conditional.Condition) is { } condBits)
                    return new IrBranch(conditional.Address, (uint)condBits != 0 ? conditional.WhenTrue : conditional.WhenFalse);
                if (
                    conditional.WhenTrue.Target == conditional.WhenFalse.Target
                    && conditional.WhenTrue.Arguments.SequenceEqual(conditional.WhenFalse.Arguments)
                )
                    return new IrBranch(conditional.Address, conditional.WhenTrue);
                return terminator;

            case IrSwitch sw:
                if (tryGetConstant?.Invoke(sw.Selector) is { } selectorBits)
                {
                    var index = (uint)selectorBits;
                    var selected = index < (uint)sw.Cases.Length ? sw.Cases[(int)index] : sw.Default;
                    return new IrBranch(sw.Address, selected);
                }
                var trimCount = sw.Cases.Length;
                while (trimCount > 0 && SameEdge(sw.Cases[trimCount - 1], sw.Default))
                    trimCount--;
                if (trimCount == 0)
                    return new IrBranch(sw.Address, sw.Default);
                if (trimCount != sw.Cases.Length)
                    return sw with { Cases = sw.Cases[..trimCount] };
                return terminator;

            default:
                return terminator;
        }
    }

    private static bool ThreadEmptyBlocks(Dictionary<int, IrBlock> blocks, int entryId, List<int> rpoOrder)
    {
        var changed = false;
        foreach (var blockId in rpoOrder)
        {
            if (blockId == entryId || !blocks.TryGetValue(blockId, out var block) || !block.Instructions.IsEmpty)
                continue;
            if (block.Terminator is not IrBranch { Edge: var outgoing } || outgoing.Target == blockId)
                continue;
            if (!block.Parameters.IsEmpty && AreParametersUsedOutsideBlock(blocks, blockId, block.Parameters, rpoOrder))
                continue;

            var anyRedirected = false;
            foreach (var sourceId in rpoOrder)
            {
                if (sourceId == blockId || !blocks.TryGetValue(sourceId, out var source))
                    continue;
                var redirected = RedirectEdgesThroughEmptyBlock(source.Terminator, block, outgoing, out var edgeChanged);
                if (edgeChanged)
                {
                    blocks[sourceId] = source with { Terminator = redirected };
                    anyRedirected = true;
                }
            }
            if (anyRedirected)
            {
                blocks.Remove(blockId);
                changed = true;
            }
        }
        return changed;
    }

    private static bool AreParametersUsedOutsideBlock(
        Dictionary<int, IrBlock> blocks,
        int ownerBlockId,
        ImmutableArray<IrValue> parameters,
        List<int> rpoOrder
    )
    {
        foreach (var otherId in rpoOrder)
        {
            if (otherId == ownerBlockId || !blocks.TryGetValue(otherId, out var other))
                continue;
            foreach (var inst in other.Instructions)
            {
                foreach (var operand in IrSemantics.GetOperands(inst))
                {
                    if (IndexOfParameter(parameters, operand) >= 0)
                        return true;
                }
            }
            foreach (var operand in IrSemantics.GetDirectTerminatorOperands(other.Terminator))
            {
                if (IndexOfParameter(parameters, operand) >= 0)
                    return true;
            }
            foreach (var edge in IrSemantics.GetEdges(other.Terminator))
            {
                foreach (var arg in edge.Arguments)
                {
                    if (IndexOfParameter(parameters, arg) >= 0)
                        return true;
                }
            }
        }
        return false;
    }

    private static IrTerminator RedirectEdgesThroughEmptyBlock(IrTerminator terminator, IrBlock emptyBlock, IrEdge emptyOutgoing, out bool changed)
    {
        var anyChanged = false;
        IrEdge Redirect(IrEdge edge)
        {
            if (edge.Target != emptyBlock.Id)
                return edge;
            anyChanged = true;
            if (emptyOutgoing.Arguments.IsEmpty)
                return new(emptyOutgoing.Target, []);
            var mapped = ImmutableArray.CreateBuilder<IrValue>(emptyOutgoing.Arguments.Length);
            foreach (var arg in emptyOutgoing.Arguments)
            {
                var paramIndex = IndexOfParameter(emptyBlock.Parameters, arg);
                mapped.Add(paramIndex >= 0 ? edge.Arguments[paramIndex] : arg);
            }
            return new(emptyOutgoing.Target, mapped.MoveToImmutable());
        }

        var updated = terminator switch
        {
            IrBranch b => b with { Edge = Redirect(b.Edge) },
            IrConditionalBranch b => b with { WhenTrue = Redirect(b.WhenTrue), WhenFalse = Redirect(b.WhenFalse) },
            IrSwitch s => s with { Cases = [.. s.Cases.Select(Redirect)], Default = Redirect(s.Default) },
            _ => terminator,
        };
        changed = anyChanged;
        return anyChanged ? updated : terminator;
    }

    private static bool MergeSinglePredecessorBlocks(Dictionary<int, IrBlock> blocks, int entryId, List<int> rpoOrder)
    {
        var incomingCounts = new Dictionary<int, int>(blocks.Count);
        foreach (var id in rpoOrder)
        {
            if (!blocks.TryGetValue(id, out var block))
                continue;
            foreach (var edge in IrSemantics.GetEdges(block.Terminator))
                incomingCounts[edge.Target] = incomingCounts.GetValueOrDefault(edge.Target) + 1;
        }

        var substitutions = new Dictionary<int, IrValue>();
        IrValue Resolve(IrValue value)
        {
            while (substitutions.TryGetValue(value.Id, out var mapped))
                value = mapped;
            return value;
        }

        var changed = false;
        foreach (var id in rpoOrder)
        {
            if (!blocks.TryGetValue(id, out var current))
                continue;
            while (
                current.Terminator is IrBranch { Edge: var edge }
                && edge.Target != current.Id
                && edge.Target != entryId
                && incomingCounts.GetValueOrDefault(edge.Target) == 1
                && blocks.TryGetValue(edge.Target, out var successor)
            )
            {
                for (var p = 0; p < successor.Parameters.Length; p++)
                    substitutions[successor.Parameters[p].Id] = Resolve(edge.Arguments[p]);

                var combined = ImmutableArray.CreateBuilder<IrInstruction>(current.Instructions.Length + successor.Instructions.Length);
                combined.AddRange(current.Instructions);
                foreach (var inst in successor.Instructions)
                    combined.Add(substitutions.Count == 0 ? inst : IrSemantics.RewriteOperands(inst, Resolve));

                var mergedTerminator = substitutions.Count == 0 ? successor.Terminator : IrSemantics.RewriteTerminator(successor.Terminator, Resolve);

                current = current with { Instructions = combined.MoveToImmutable(), Terminator = mergedTerminator };
                blocks[id] = current;
                blocks.Remove(successor.Id);
                incomingCounts.Remove(successor.Id);
                changed = true;
            }
        }

        if (substitutions.Count > 0)
        {
            foreach (var id in blocks.Keys.ToArray())
            {
                var block = blocks[id];
                var updatedInsts = block.Instructions.Select(i => IrSemantics.RewriteOperands(i, Resolve)).ToImmutableArray();
                var updatedTerm = IrSemantics.RewriteTerminator(block.Terminator, Resolve);
                blocks[id] = block with { Instructions = updatedInsts, Terminator = updatedTerm };
            }
        }

        return changed;
    }

    private static List<int> ComputeReachableOrder(Dictionary<int, IrBlock> blocks, int entryId)
    {
        var visited = new HashSet<int>(blocks.Count) { entryId };
        var postOrder = new List<int>(blocks.Count);
        var stack = new Stack<(IrBlock Block, ImmutableArray<IrEdge> Edges, int Cursor)>();
        var entry = blocks[entryId];
        var entryEdges = IrSemantics.GetEdges(entry.Terminator);
        stack.Push((entry, entryEdges, entryEdges.Length - 1));

        while (stack.Count > 0)
        {
            var (block, edges, cursor) = stack.Pop();
            if (cursor >= 0)
            {
                stack.Push((block, edges, cursor - 1));
                var targetId = edges[cursor].Target;
                if (blocks.TryGetValue(targetId, out var target) && visited.Add(targetId))
                {
                    var targetEdges = IrSemantics.GetEdges(target.Terminator);
                    stack.Push((target, targetEdges, targetEdges.Length - 1));
                }
            }
            else
            {
                postOrder.Add(block.Id);
            }
        }

        postOrder.Reverse();
        return postOrder;
    }

    private static int IndexOfParameter(ImmutableArray<IrValue> parameters, IrValue value)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            if (parameters[i].Id == value.Id)
                return i;
        }
        return -1;
    }

    private static bool SameEdge(IrEdge left, IrEdge right) => left.Target == right.Target && left.Arguments.SequenceEqual(right.Arguments);
}
