using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    private readonly record struct FrameAccessNode(StackMemoryAccess Access, int FirstCell, int EndCell);

    private static bool TryPartitionLifetimes(
        IrMethodBody body,
        Dictionary<IrInstruction, ImmutableArray<StackMemoryAccess>> memoryUses,
        Dictionary<IrInstruction, ImmutableArray<TypedAccessHint>> memoryHints,
        int frameSize,
        Il2CppRuntimeLayout layout,
        out ImmutableArray<ManagedLocalSlot> slots,
        out Dictionary<IrInstruction, ImmutableArray<ManagedLocalSlot>> instructionSlots
    )
    {
        slots = [];
        instructionSlots = null;
        var defUse = new DefUseIndex(body);
        foreach (var instruction in memoryUses.Keys)
        {
            if (!IrSemantics.GetResults(instruction).Any(result => !defUse.GetUses(result).IsEmpty))
                continue;
            // Derived addresses can outlive this access. Until their consumers are
            // indexed as frame accesses, splitting would lose physical aliasing.
            if (
                instruction is IrFieldAddress or IrIndirectCall
                || instruction is IrManagedCall { Method: MethodInfo managed } && ReturnsAddress(managed)
                || instruction is IrDirectCall call
                    && (call.Target.ManagedMethods.IsEmpty || call.Target.ManagedMethods.OfType<MethodInfo>().Any(ReturnsAddress))
            )
                return false;
        }
        var boundaries = memoryUses
            .Values.SelectMany(static uses => uses)
            .SelectMany(static use => new[] { use.Offset, use.Offset + use.Width })
            .Distinct()
            .Order()
            .ToArray();
        var indices = boundaries.Select(static (offset, index) => (offset, index)).ToDictionary(static x => x.offset, static x => x.index);
        var nodes = new List<FrameAccessNode>();
        var accesses = new Dictionary<IrInstruction, int[]>(ReferenceEqualityComparer.Instance);
        foreach (var block in body.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (!memoryUses.TryGetValue(instruction, out var uses))
                    continue;
                var ids = new int[uses.Length];
                for (var i = 0; i < uses.Length; i++)
                {
                    ids[i] = nodes.Count;
                    var use = uses[i];
                    nodes.Add(new(use, indices[use.Offset], indices[use.Offset + use.Width]));
                }
                accesses.Add(instruction, ids);
            }
        }
        if (nodes.Count == 0)
            return false;

        var cellCount = boundaries.Length - 1;
        var parents = Enumerable.Range(0, nodes.Count + cellCount).ToArray();
        var cfg = new ControlFlowGraph(body);
        var outgoing = body.Blocks.ToDictionary(static b => b.Id, static _ => new Dictionary<int, HashSet<int>>());
        bool changed;
        do
        {
            changed = false;
            foreach (var id in cfg.ReversePostOrder)
            {
                var state = Incoming(id);
                foreach (var instruction in cfg.GetBlock(id).Instructions)
                    Transfer(instruction, state, connect: false);
                var previous = outgoing[id];
                if (state.Count != previous.Count || state.Any(kv => !previous.TryGetValue(kv.Key, out var defs) || !kv.Value.SetEquals(defs)))
                {
                    outgoing[id] = state;
                    changed = true;
                }
            }
        } while (changed);

        // Reads connect all reaching definitions, including loop-carried and
        // branch-merged stores. A write without a read starts a new lifetime.
        foreach (var id in cfg.ReversePostOrder)
        {
            var state = Incoming(id);
            foreach (var instruction in cfg.GetBlock(id).Instructions)
                Transfer(instruction, state, connect: true);
        }

        var groupedHints = new Dictionary<int, List<TypedAccessHint>>();
        var groupedRaw = new Dictionary<int, List<(int Offset, int Width, TypeInfo ValueHint)>>();
        foreach (var (instruction, ids) in accesses)
        {
            foreach (var hint in memoryHints[instruction])
            {
                var node = ids.First(i =>
                    nodes[i].Access.Offset <= hint.Offset && nodes[i].Access.Offset + nodes[i].Access.Width >= hint.Offset + hint.Size
                );
                var root = Find(node);
                if (instruction is IrLoad or IrStore)
                {
                    if (!groupedRaw.TryGetValue(root, out var raw))
                        groupedRaw.Add(root, raw = []);
                    raw.Add((hint.Offset, hint.Size, hint.Type));
                }
                else
                {
                    if (!groupedHints.TryGetValue(root, out var hints))
                        groupedHints.Add(root, hints = []);
                    hints.Add(hint);
                }
            }
        }
        var allSlots = ImmutableArray.CreateBuilder<ManagedLocalSlot>();
        var slotsByRoot = new Dictionary<int, ImmutableArray<ManagedLocalSlot>>();
        foreach (var root in Enumerable.Range(0, nodes.Count).Select(Find).Distinct())
        {
            if (
                !TryPartitionSlots(
                    groupedHints.GetValueOrDefault(root, []),
                    groupedRaw.GetValueOrDefault(root, []),
                    frameSize,
                    layout,
                    out var groupSlots
                )
            )
                return false;
            var first = allSlots.Count;
            // Adjacent cells within one lifetime retain their physical relation;
            // another lifetime at the same offsets must not make rebasing ambiguous.
            var assigned = groupSlots.Select(s => s with { SlotIndex = first + s.SlotIndex, FrameId = slotsByRoot.Count }).ToImmutableArray();
            slotsByRoot.Add(root, assigned);
            allSlots.AddRange(assigned);
        }

        instructionSlots = new(ReferenceEqualityComparer.Instance);
        foreach (var (instruction, ids) in accesses)
            instructionSlots.Add(instruction, [.. ids.Select(Find).Distinct().SelectMany(id => slotsByRoot[id]).OrderBy(static s => s.FrameOffset)]);
        slots = allSlots.ToImmutable();
        return true;

        Dictionary<int, HashSet<int>> Incoming(int id)
        {
            var state = new Dictionary<int, HashSet<int>>();
            if (id == cfg.EntryBlock.Id)
                for (var cell = 0; cell < cellCount; cell++)
                    state.Add(cell, [nodes.Count + cell]);
            foreach (var predecessor in cfg.GetPredecessorIds(id).Where(cfg.IsReachable))
            {
                foreach (var (cell, definitions) in outgoing[predecessor])
                {
                    if (!state.TryGetValue(cell, out var reaching))
                        state.Add(cell, reaching = []);
                    reaching.UnionWith(definitions);
                }
            }
            return state;
        }

        void Transfer(IrInstruction instruction, Dictionary<int, HashSet<int>> state, bool connect)
        {
            if (!accesses.TryGetValue(instruction, out var ids))
                return;
            if (connect)
            {
                for (var i = 0; i < ids.Length; i++)
                {
                    var node = nodes[ids[i]];
                    // Aliasing arguments at one call must still address one local.
                    for (var j = 0; j < i; j++)
                    {
                        var other = nodes[ids[j]];
                        if (node.FirstCell < other.EndCell && other.FirstCell < node.EndCell)
                            Union(ids[i], ids[j]);
                    }
                    if (!node.Access.Reads)
                        continue;
                    for (var cell = node.FirstCell; cell < node.EndCell; cell++)
                        if (state.TryGetValue(cell, out var definitions))
                            foreach (var definition in definitions)
                                Union(ids[i], definition);
                }
            }
            foreach (var id in ids)
            {
                var node = nodes[id];
                if (!node.Access.Writes)
                    continue;
                for (var cell = node.FirstCell; cell < node.EndCell; cell++)
                    state[cell] = [id];
            }
        }

        int Find(int id)
        {
            while (parents[id] != id)
            {
                parents[id] = parents[parents[id]];
                id = parents[id];
            }
            return id;
        }

        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right)
                parents[Math.Max(left, right)] = Math.Min(left, right);
        }

        static bool ReturnsAddress(MethodInfo method) =>
            method.ReturnType.IsByRef || method.ReturnType.IsPointer || method.ReturnType.FullName is "System.IntPtr" or "System.UIntPtr";
    }
}
