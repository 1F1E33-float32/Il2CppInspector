using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    internal static IrMethodBody RecoverMergedSpans(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        MethodBase method,
        ref ImmutableArray<ManagedLocalSlot> slots
    )
    {
        if (layout.PointerSize != 4)
            return body;
        foreach (var join in body.Blocks)
        {
            if (!join.Parameters.Any(static p => p.Type == IrType.Int64))
                continue;
            foreach (var instruction in join.Instructions)
            {
                if (
                    instruction is not IrStore { Access: { MemoryIndex: 0, Width: 8, Offset: 0 }, Value.Type: IrType.Int64 } store
                    || GetType(types, store.Pointer)
                        is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { IsGenericType: true } span }
                    || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
                )
                    continue;
                var parameter = join.Parameters.IndexOf(store.Value);
                if (parameter < 0)
                    continue;
                var cfg = new ControlFlowGraph(body);
                var incoming = cfg.GetIncomingEdges(join.Id);
                var uses = new DefUseIndex(body);
                if (incoming.Length < 2 || join == body.Blocks[0] || uses.GetUses(store.Value).Length != 1)
                    continue;
                var defs = GuardAndHelperRewriter.BuildInstructionMap(body);
                var constants = ManagedTypePropagation.BuildConstantMap(body);
                var next = body.ValueCount;
                var slot = slots.Length;
                var temp = new IrValue(next++, store.Pointer.Type);
                var blocks = body.Blocks.ToBuilder();
                var constructed = false;
                var complete = true;
                foreach (var edge in incoming)
                {
                    var index = cfg.GetBlockIndex(edge.SourceBlockId);
                    var source = blocks[index];
                    if (source.Id == join.Id || source.Terminator is not IrBranch branch)
                    {
                        complete = false;
                        break;
                    }
                    var packed = edge.Edge.Arguments[parameter];
                    var instructions = source.Instructions.ToBuilder();
                    if (constants.TryGetValue(packed.Id, out var bits) && bits == 0)
                        instructions.Add(new IrInitValue(branch.Address, temp, span));
                    else if (
                        TryGetPackedWords(packed, defs, constants, out var pointer, out var length)
                        && TryCreateSpanFromWords(branch.Address, temp, span, pointer, length, types, layout, method, instructions)
                    )
                        constructed = true;
                    else
                    {
                        complete = false;
                        break;
                    }
                    blocks[index] = source with
                    {
                        Instructions = instructions.ToImmutable(),
                        Terminator = branch with { Edge = branch.Edge with { Arguments = branch.Edge.Arguments.RemoveAt(parameter) } },
                    };
                }
                if (!complete || !constructed)
                    continue;
                // Capture the incoming byref and length as a GC-tracked value, but
                // perform the actual destination write after any effects at the join.
                var value = new IrValue(next++, IrType.Aggregate);
                var indexOfStore = join.Instructions.IndexOf(store);
                blocks[cfg.GetBlockIndex(join.Id)] = join with
                {
                    Parameters = join.Parameters.RemoveAt(parameter),
                    Instructions = join
                        .Instructions.SetItem(indexOfStore, new IrSlotLoad(store.Address, slot, span, value))
                        .Insert(indexOfStore + 1, new IrIndirectStore(store.Address, store.Pointer, span, value)),
                };
                var entry = blocks[0];
                blocks[0] = entry with { Instructions = entry.Instructions.Insert(0, new IrSlotAddress(store.Address, slot, span, temp)) };
                slots = slots.Add(new(slot, -1, 8, span, true));
                return RecoveryFinalizer.SimplifyGraph(body with { Blocks = blocks.ToImmutable(), ValueCount = next });
            }
        }
        return body;
    }
}
