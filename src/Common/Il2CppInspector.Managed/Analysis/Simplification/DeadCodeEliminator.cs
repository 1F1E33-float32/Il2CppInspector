using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Simplification;

/// <summary>
/// Linear-time worklist dead-code and unused block-parameter eliminator that preserves side effects,
/// memory accesses, bounds checks and potentially trapping operations.
/// </summary>
public static class DeadCodeEliminator
{
    /// <summary>Eliminates unused side-effect-free, non-trapping instructions and unused non-entry block parameters.</summary>
    public static IrMethodBody Eliminate(
        IrMethodBody body,
        Func<IrValue, ulong?> tryGetConstant = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(body);
        cancellationToken.ThrowIfCancellationRequested();

        var cfg = new ControlFlowGraph(body);
        var valueCount = body.ValueCount;
        var useCounts = new int[valueCount];

        // Track definition owners: either an instruction (blockIndex, instIndex) or a non-entry block parameter (blockIndex, paramIndex).
        var defKind = new byte[valueCount]; // 0 = none/entryParam, 1 = instruction, 2 = non-entry block parameter
        var defBlockIdx = new int[valueCount];
        var defSlotIdx = new int[valueCount];
        var inlineConstants = new ulong?[valueCount];
        var observedSlots = new HashSet<int>();

        for (var b = 0; b < cfg.BlockCount; b++)
        {
            var block = cfg.Blocks[b];
            if (!cfg.IsReachable(block.Id))
                continue;

            if (b > 0)
            {
                for (var p = 0; p < block.Parameters.Length; p++)
                {
                    var param = block.Parameters[p];
                    defKind[param.Id] = 2;
                    defBlockIdx[param.Id] = b;
                    defSlotIdx[param.Id] = p;
                }
            }

            for (var i = 0; i < block.Instructions.Length; i++)
            {
                var inst = block.Instructions[i];
                if (inst is IrSlotLoad slotLoad)
                    observedSlots.Add(slotLoad.SlotIndex);
                else if (inst is IrSlotAddress slotAddress)
                    observedSlots.Add(slotAddress.SlotIndex);
                if (inst is IrConstant c)
                    inlineConstants[c.Result.Id] = IrSemantics.MaskBits(c.Bits, c.Result.Type);
                foreach (var res in IrSemantics.GetResults(inst))
                {
                    defKind[res.Id] = 1;
                    defBlockIdx[res.Id] = b;
                    defSlotIdx[res.Id] = i;
                }
                foreach (var op in IrSemantics.GetOperands(inst))
                    useCounts[op.Id]++;
            }

            foreach (var op in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                useCounts[op.Id]++;

            foreach (var edge in IrSemantics.GetEdges(block.Terminator))
            {
                var target = cfg.GetBlock(edge.Target);
                for (var a = 0; a < edge.Arguments.Length; a++)
                {
                    var arg = edge.Arguments[a];
                    // Ignore direct self-feedback (param -> same param) so dead loop-carried phis can be collected.
                    if (a < target.Parameters.Length && arg.Id == target.Parameters[a].Id)
                        continue;
                    useCounts[arg.Id]++;
                }
            }
        }

        var deadInstructions = new bool[cfg.BlockCount][];
        var deadParameters = new bool[cfg.BlockCount][];
        for (var b = 0; b < cfg.BlockCount; b++)
        {
            deadInstructions[b] = new bool[cfg.Blocks[b].Instructions.Length];
            deadParameters[b] = new bool[cfg.Blocks[b].Parameters.Length];
        }

        var instQueue = new Queue<(int BlockIndex, int InstIndex)>();
        var paramQueue = new Queue<(int BlockIndex, int ParamIndex)>();

        ulong? ResolveConstant(IrValue v) => ((uint)v.Id < (uint)inlineConstants.Length ? inlineConstants[v.Id] : null) ?? tryGetConstant?.Invoke(v);

        void TryEnqueueInstruction(int b, int i)
        {
            if (deadInstructions[b][i])
                return;
            var inst = cfg.Blocks[b].Instructions[i];
            // A local slot with neither reads nor an address cannot expose its stores.
            // The value's producer is still retained if it can throw or has side effects.
            if (inst is IrSlotStore store && !observedSlots.Contains(store.SlotIndex))
            {
                deadInstructions[b][i] = true;
                instQueue.Enqueue((b, i));
                return;
            }
            var results = IrSemantics.GetResults(inst);
            if (results.IsEmpty || !IrSemantics.IsRemovableWhenUnused(inst, ResolveConstant))
                return;
            foreach (var r in results)
            {
                if (useCounts[r.Id] > 0)
                    return;
            }
            deadInstructions[b][i] = true;
            instQueue.Enqueue((b, i));
        }

        void TryEnqueueParameter(int b, int p)
        {
            if (b == 0 || deadParameters[b][p])
                return;
            var param = cfg.Blocks[b].Parameters[p];
            if (useCounts[param.Id] > 0)
                return;
            deadParameters[b][p] = true;
            paramQueue.Enqueue((b, p));
        }

        void DecrementUse(IrValue operand)
        {
            if (--useCounts[operand.Id] > 0)
                return;
            var kind = defKind[operand.Id];
            if (kind == 1)
                TryEnqueueInstruction(defBlockIdx[operand.Id], defSlotIdx[operand.Id]);
            else if (kind == 2)
                TryEnqueueParameter(defBlockIdx[operand.Id], defSlotIdx[operand.Id]);
        }

        for (var b = 0; b < cfg.BlockCount; b++)
        {
            if (!cfg.IsReachable(cfg.Blocks[b].Id))
                continue;
            if (b > 0)
            {
                for (var p = 0; p < cfg.Blocks[b].Parameters.Length; p++)
                    TryEnqueueParameter(b, p);
            }
            for (var i = 0; i < cfg.Blocks[b].Instructions.Length; i++)
                TryEnqueueInstruction(b, i);
        }

        if (instQueue.Count == 0 && paramQueue.Count == 0)
            return body;

        while (instQueue.Count > 0 || paramQueue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (instQueue.Count > 0)
            {
                var (b, i) = instQueue.Dequeue();
                foreach (var operand in IrSemantics.GetOperands(cfg.Blocks[b].Instructions[i]))
                    DecrementUse(operand);
            }

            while (paramQueue.Count > 0)
            {
                var (b, p) = paramQueue.Dequeue();
                var targetBlock = cfg.Blocks[b];
                var deadParam = targetBlock.Parameters[p];
                foreach (var incoming in cfg.GetIncomingEdges(targetBlock.Id))
                {
                    if (!cfg.IsReachable(incoming.SourceBlockId))
                        continue;
                    var arg = incoming.Edge.Arguments[p];
                    if (arg.Id != deadParam.Id)
                        DecrementUse(arg);
                }
            }
        }

        var updatedBlocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.ReversePostOrder.Length);
        foreach (var blockId in cfg.ReversePostOrder)
        {
            var b = cfg.GetBlockIndex(blockId);
            var block = cfg.Blocks[b];
            var deadInstFlags = deadInstructions[b];
            var deadParamFlags = deadParameters[b];

            ImmutableArray<IrValue> newParams;
            if (b == 0 || !deadParamFlags.Contains(true))
            {
                newParams = block.Parameters;
            }
            else
            {
                var paramBuilder = ImmutableArray.CreateBuilder<IrValue>(block.Parameters.Length);
                for (var p = 0; p < block.Parameters.Length; p++)
                {
                    if (!deadParamFlags[p])
                        paramBuilder.Add(block.Parameters[p]);
                }
                newParams = paramBuilder.ToImmutable();
            }

            ImmutableArray<IrInstruction> newInsts;
            if (!deadInstFlags.Contains(true))
            {
                newInsts = block.Instructions;
            }
            else
            {
                var instBuilder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
                for (var i = 0; i < block.Instructions.Length; i++)
                {
                    if (!deadInstFlags[i])
                        instBuilder.Add(block.Instructions[i]);
                }
                newInsts = instBuilder.ToImmutable();
            }

            var newTerminator = RewriteTerminatorRemovingDeadParameters(block.Terminator, cfg, deadParameters);
            updatedBlocks.Add(new(block.Id, newParams, newInsts, newTerminator));
        }

        return SsaBuilder.CompactValueIds(body with { Blocks = updatedBlocks.MoveToImmutable() });
    }

    private static IrTerminator RewriteTerminatorRemovingDeadParameters(IrTerminator terminator, ControlFlowGraph cfg, bool[][] deadParameters)
    {
        IrEdge TrimEdge(IrEdge edge)
        {
            var targetIdx = cfg.GetBlockIndex(edge.Target);
            var deadFlags = deadParameters[targetIdx];
            if (targetIdx == 0 || !deadFlags.Contains(true))
                return edge;
            var builder = ImmutableArray.CreateBuilder<IrValue>(edge.Arguments.Length);
            for (var i = 0; i < edge.Arguments.Length; i++)
            {
                if (!deadFlags[i])
                    builder.Add(edge.Arguments[i]);
            }
            return new(edge.Target, builder.ToImmutable());
        }

        return terminator switch
        {
            IrBranch b => b with { Edge = TrimEdge(b.Edge) },
            IrConditionalBranch b => b with { WhenTrue = TrimEdge(b.WhenTrue), WhenFalse = TrimEdge(b.WhenFalse) },
            IrSwitch s => s with { Cases = [.. s.Cases.Select(TrimEdge)], Default = TrimEdge(s.Default) },
            IrUnresolvedTerminator u => u with
            {
                OriginalTerminator = RewriteTerminatorRemovingDeadParameters(u.OriginalTerminator, cfg, deadParameters),
            },
            _ => terminator,
        };
    }
}
