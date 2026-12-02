using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Simplification;

/// <summary>
/// Linear-time mark-and-sweep dead-code and unused block-parameter eliminator that preserves side effects,
/// memory accesses, bounds checks and potentially trapping operations while pruning dead loop-carried cycles.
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
            }
        }

        var liveInstructions = new bool[cfg.BlockCount][];
        var liveParameters = new bool[cfg.BlockCount][];
        for (var b = 0; b < cfg.BlockCount; b++)
        {
            liveInstructions[b] = new bool[cfg.Blocks[b].Instructions.Length];
            liveParameters[b] = new bool[cfg.Blocks[b].Parameters.Length];
        }

        ulong? ResolveConstant(IrValue v) => ((uint)v.Id < (uint)inlineConstants.Length ? inlineConstants[v.Id] : null) ?? tryGetConstant?.Invoke(v);

        var worklist = new Queue<int>();
        void MarkLiveValue(IrValue operand)
        {
            var id = operand.Id;
            if ((uint)id >= (uint)valueCount)
                return;
            var kind = defKind[id];
            if (kind == 1)
            {
                var db = defBlockIdx[id];
                var di = defSlotIdx[id];
                if (!liveInstructions[db][di])
                {
                    liveInstructions[db][di] = true;
                    worklist.Enqueue(id);
                }
            }
            else if (kind == 2)
            {
                var db = defBlockIdx[id];
                var dp = defSlotIdx[id];
                if (!liveParameters[db][dp])
                {
                    liveParameters[db][dp] = true;
                    worklist.Enqueue(id);
                }
            }
        }

        for (var b = 0; b < cfg.BlockCount; b++)
        {
            var block = cfg.Blocks[b];
            if (!cfg.IsReachable(block.Id))
                continue;

            for (var i = 0; i < block.Instructions.Length; i++)
            {
                var inst = block.Instructions[i];
                // A local slot with neither reads nor an address cannot expose its stores.
                // The value's producer is still retained if it can throw or has side effects.
                if (inst is IrSlotStore store && !observedSlots.Contains(store.SlotIndex))
                    continue;

                var results = IrSemantics.GetResults(inst);
                if (!results.IsEmpty && IrSemantics.IsRemovableWhenUnused(inst, ResolveConstant))
                    continue;

                liveInstructions[b][i] = true;
                foreach (var op in IrSemantics.GetOperands(inst))
                    MarkLiveValue(op);
            }

            foreach (var op in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                MarkLiveValue(op);
        }

        while (worklist.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = worklist.Dequeue();
            if (defKind[id] == 1)
            {
                foreach (var op in IrSemantics.GetOperands(cfg.Blocks[defBlockIdx[id]].Instructions[defSlotIdx[id]]))
                    MarkLiveValue(op);
            }
            else if (defKind[id] == 2)
            {
                var db = defBlockIdx[id];
                var dp = defSlotIdx[id];
                foreach (var incoming in cfg.GetIncomingEdges(cfg.Blocks[db].Id))
                {
                    if (cfg.IsReachable(incoming.SourceBlockId))
                        MarkLiveValue(incoming.Edge.Arguments[dp]);
                }
            }
        }

        var anyRemoved = false;
        for (var b = 0; b < cfg.BlockCount && !anyRemoved; b++)
        {
            if (!cfg.IsReachable(cfg.Blocks[b].Id))
                continue;
            if (b > 0 && liveParameters[b].Contains(false))
            {
                anyRemoved = true;
                break;
            }
            if (liveInstructions[b].Contains(false))
                anyRemoved = true;
        }

        if (!anyRemoved)
            return body;

        var updatedBlocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.ReversePostOrder.Length);
        foreach (var blockId in cfg.ReversePostOrder)
        {
            var b = cfg.GetBlockIndex(blockId);
            var block = cfg.Blocks[b];
            var liveInstFlags = liveInstructions[b];
            var liveParamFlags = liveParameters[b];

            ImmutableArray<IrValue> newParams;
            if (b == 0 || !liveParamFlags.Contains(false))
            {
                newParams = block.Parameters;
            }
            else
            {
                var paramBuilder = ImmutableArray.CreateBuilder<IrValue>(block.Parameters.Length);
                for (var p = 0; p < block.Parameters.Length; p++)
                {
                    if (liveParamFlags[p])
                        paramBuilder.Add(block.Parameters[p]);
                }
                newParams = paramBuilder.ToImmutable();
            }

            ImmutableArray<IrInstruction> newInsts;
            if (!liveInstFlags.Contains(false))
            {
                newInsts = block.Instructions;
            }
            else
            {
                var instBuilder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
                for (var i = 0; i < block.Instructions.Length; i++)
                {
                    if (liveInstFlags[i])
                        instBuilder.Add(block.Instructions[i]);
                }
                newInsts = instBuilder.ToImmutable();
            }

            var newTerminator = RewriteTerminatorKeepingLiveParameters(block.Terminator, cfg, liveParameters);
            updatedBlocks.Add(new(block.Id, newParams, newInsts, newTerminator));
        }

        return SsaBuilder.CompactValueIds(body with { Blocks = updatedBlocks.MoveToImmutable() });
    }

    private static IrTerminator RewriteTerminatorKeepingLiveParameters(IrTerminator terminator, ControlFlowGraph cfg, bool[][] liveParameters)
    {
        IrEdge TrimEdge(IrEdge edge)
        {
            var targetIdx = cfg.GetBlockIndex(edge.Target);
            var liveFlags = liveParameters[targetIdx];
            if (targetIdx == 0 || !liveFlags.Contains(false))
                return edge;
            var builder = ImmutableArray.CreateBuilder<IrValue>(edge.Arguments.Length);
            for (var i = 0; i < edge.Arguments.Length; i++)
            {
                if (liveFlags[i])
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
                OriginalTerminator = RewriteTerminatorKeepingLiveParameters(u.OriginalTerminator, cfg, liveParameters),
            },
            _ => terminator,
        };
    }
}
