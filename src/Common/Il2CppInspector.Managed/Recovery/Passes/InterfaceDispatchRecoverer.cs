using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static class InterfaceDispatchRecoverer
{
    public static IrMethodBody Rewrite(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        var fields = layout.InterfaceDispatchLayout;
        if (fields.Table < 0 || fields.Count < 0 || fields.EntrySize <= 0 || fields.Interface < 0 || fields.Offset < 0 || fields.VTable < 0)
            return body;
        var cfg = new ControlFlowGraph(body);
        var defs = new DefUseIndex(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        foreach (var fallback in body.Blocks)
        {
            var calls = fallback.Instructions.OfType<IrDirectCall>().ToArray();
            if (
                calls is not [{ Arguments: [var instance, var iface, var slot], Results: [var result] } helperCall]
                || types[instance.Id].Kind is not (ManagedValueKind.ObjectReference or ManagedValueKind.Conflict or ManagedValueKind.Unresolved)
                || types[iface.Id] is not { Kind: ManagedValueKind.ClassPointer, IsExactClassPointer: true, Type.IsInterface: true }
                || !constants.TryGetValue(slot.Id, out var slotIndex)
                || slotIndex > ushort.MaxValue
                || !frontend.TryIdentifyHelper(helperCall.Target, layout.HelperHints, out var helper)
                || helper.Kind != RuntimeHelperKind.InterfaceLookup
                || fallback.Instructions.Any(static i => i is not IrConstant and not IrDirectCall)
                || fallback.Terminator is not IrBranch slowBranch
            )
                continue;
            var arguments = slowBranch.Edge.Arguments;
            var position = arguments.IndexOf(result);
            if (position < 0)
                continue;
            // Different interface searches can share one invocation block. Match
            // the corresponding lookup result and every other incoming operand.
            foreach (var incoming in cfg.GetIncomingEdges(slowBranch.Edge.Target))
            {
                var success = cfg.GetBlock(incoming.SourceBlockId);
                if (
                    success.Id == fallback.Id
                    || success.Terminator is not IrBranch fastBranch
                    || !arguments.Where((_, i) => i != position).SequenceEqual(fastBranch.Edge.Arguments.Where((_, i) => i != position))
                )
                    continue;
                var fastResult = fastBranch.Edge.Arguments[position];
                var address = AddressAnalysis.DecomposePointer(fastResult, defs);
                if (
                    address.Base is not { } klass
                    || address.Index is not { } interfaceOffset
                    || address.Scale != fields.VTableEntry
                    || address.Offset != fields.VTable + (long)slotIndex * fields.VTableEntry
                    || !Load(klass, 0, layout.PointerSize, out var classReceiver)
                    || classReceiver != instance
                    || !Load(interfaceOffset, fields.Offset, 4, out var entryAddress)
                )
                    continue;
                var entry = AddressAnalysis.DecomposePointer(entryAddress, defs);
                if (
                    entry.Base is not { } table
                    || entry.Index is not { } index
                    || entry.Scale != fields.EntrySize
                    || entry.Offset != 0
                    || !Load(table, fields.Table, layout.PointerSize, out var tableClass)
                    || tableClass != klass
                    || defs.GetDefinition(index).Kind != ValueDefinitionKind.BlockParameter
                )
                    continue;
                var search = cfg.GetBlock(defs.GetDefinition(index).BlockId);
                if (
                    search.Parameters is not [var loopIndex]
                    || loopIndex != index
                    || search.Terminator is not IrConditionalBranch compareBranch
                    || defs.GetDefinition(compareBranch.Condition).Instruction
                        is not IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var a, var b] } compare
                )
                    continue;
                var typeValue =
                    a == iface ? b
                    : b == iface ? a
                    : default;
                if (
                    typeValue == default
                    || !Load(typeValue, fields.Interface, layout.PointerSize, out var matchedAddress)
                    || matchedAddress != entryAddress
                )
                    continue;
                var found = compare.Operation == IrNumericOperation.Equal ? compareBranch.WhenTrue : compareBranch.WhenFalse;
                var missed = compare.Operation == IrNumericOperation.Equal ? compareBranch.WhenFalse : compareBranch.WhenTrue;
                if (found.Target != success.Id)
                    continue;
                var latch = cfg.GetBlock(missed.Target);
                if (
                    latch.Terminator is not IrConditionalBranch limitBranch
                    || defs.GetDefinition(limitBranch.Condition).Instruction
                        is not IrNumeric
                        {
                            Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual,
                            Inputs: [var limitLeft, var limitRight]
                        } limit
                )
                    continue;
                var again = limit.Operation == IrNumericOperation.Equal ? limitBranch.WhenFalse : limitBranch.WhenTrue;
                var exhausted = limit.Operation == IrNumericOperation.Equal ? limitBranch.WhenTrue : limitBranch.WhenFalse;
                if (
                    again.Target != search.Id
                    || exhausted.Target != fallback.Id
                    || again.Arguments is not [var next]
                    || defs.GetDefinition(next).Instruction is not IrNumeric { Operation: IrNumericOperation.Add, Inputs: [var indexInput, var one] }
                    || indexInput != index
                    || constants.GetValueOrDefault(one.Id) != 1
                )
                    continue;
                var count =
                    limitLeft == next ? limitRight
                    : limitRight == next ? limitLeft
                    : default;
                if (count == default || !Load(count, fields.Count, 2, out var countClass) || countClass != klass)
                    continue;
                var start = cfg.GetBlock(defs.GetDefinition(count).BlockId);
                if (
                    start.Terminator is not IrConditionalBranch { Condition: var hasEntries, WhenTrue: var nonempty, WhenFalse: var empty }
                    || hasEntries != count
                    || empty.Target != fallback.Id
                    || !empty.Arguments.IsEmpty
                )
                    continue;
                var preheader = cfg.GetBlock(nonempty.Target);
                if (
                    preheader.Terminator is not IrBranch { Edge: { Target: var header, Arguments: [var zero] } }
                    || header != search.Id
                    || !constants.TryGetValue(zero.Id, out var zeroBits)
                    || zeroBits != 0
                )
                    continue;
                var region = new HashSet<int> { preheader.Id, search.Id, latch.Id, success.Id };
                if (
                    region.Count != 4
                    || region.Contains(start.Id)
                    || region.Contains(fallback.Id)
                    || !Predecessors(preheader.Id, [start.Id])
                    || !Predecessors(search.Id, [preheader.Id, latch.Id])
                    || !Predecessors(latch.Id, [search.Id])
                    || !Predecessors(success.Id, [search.Id])
                )
                    continue;
                var expectedLoads = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance)
                {
                    defs.GetDefinition(table).Instruction,
                    defs.GetDefinition(typeValue).Instruction,
                    defs.GetDefinition(interfaceOffset).Instruction,
                };
                var valid = true;
                foreach (var blockId in region)
                {
                    foreach (var instruction in cfg.GetBlock(blockId).Instructions)
                    {
                        if (
                            instruction is not IrConstant
                            && !(instruction is IrNumeric numeric && !IrSemantics.MayTrap(numeric))
                            && !expectedLoads.Contains(instruction)
                        )
                            valid = false;
                        foreach (var value in IrSemantics.GetResults(instruction).Concat(cfg.GetBlock(blockId).Parameters))
                            if (defs.GetUses(value).Any(u => !region.Contains(u.BlockId)))
                                valid = false;
                    }
                }
                if (!valid)
                    continue;
                // The fast path is exactly an interface-offset table search. Dispatch
                // through its existing semantic fallback; subsequent recovery emits
                // callvirt and removes the now-unused native lookup bookkeeping.
                var blocks = body.Blocks.SetItem(
                    cfg.GetBlockIndex(start.Id),
                    start with
                    {
                        Terminator = new IrBranch(start.Terminator.Address, empty),
                    }
                );
                var rewritten = body with { Blocks = blocks };
                var reachable = new ControlFlowGraph(rewritten);
                return rewritten with { Blocks = [.. blocks.Where(b => reachable.IsReachable(b.Id))] };
            }
        }
        return body;

        bool Predecessors(int block, int[] expected) => cfg.GetPredecessorIds(block).Order().SequenceEqual(expected.Order());

        bool Load(IrValue value, int offset, int width, out IrValue pointer)
        {
            pointer = default;
            if (
                defs.GetDefinition(value).Instruction is not IrLoad { Access.MemoryIndex: 0 } load
                || load.Access.Offset != offset
                || load.Access.Width != width
            )
                return false;
            pointer = load.Pointer;
            return true;
        }
    }
}
