using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.ControlFlow;

/// <summary>A directed control-flow edge preserving multi-edge slot identity and simultaneous parameter arguments.</summary>
public readonly record struct CfgEdge(int SourceBlockId, int TargetBlockId, int EdgeOrdinal, IrEdge Edge);

/// <summary>A natural loop identified by its dominating header block, member block IDs and back-edges.</summary>
public sealed record NaturalLoop(int HeaderBlockId, ImmutableArray<int> BlockIds, ImmutableArray<CfgEdge> BackEdges)
{
    private readonly HashSet<int> _memberSet = [.. BlockIds];

    /// <summary>Returns whether the specified block belongs to this natural loop.</summary>
    public bool Contains(int blockId) => _memberSet.Contains(blockId);
}

/// <summary>Indexed control-flow graph with multi-edge tracking, reachability and deterministic post-order / reverse-post-order traversals.</summary>
public sealed class ControlFlowGraph
{
    private readonly Dictionary<int, int> _indexById;
    private readonly ImmutableArray<CfgEdge>[] _outgoing;
    private readonly ImmutableArray<CfgEdge>[] _incoming;
    private readonly ImmutableArray<int>[] _predecessors;
    private readonly ImmutableArray<int>[] _successors;
    private readonly int[] _rpoIndexByBlockIndex;

    /// <summary>Constructs a control-flow graph over the blocks of an intermediate method body.</summary>
    public ControlFlowGraph(IrMethodBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.Blocks.IsEmpty)
            throw new InvalidDataException("Method body must contain at least an entry block.");

        Body = body;
        Blocks = body.Blocks;
        _indexById = new(Blocks.Length);
        for (var i = 0; i < Blocks.Length; i++)
        {
            if (!_indexById.TryAdd(Blocks[i].Id, i))
                throw new InvalidDataException($"Duplicate IR block identifier {Blocks[i].Id}.");
        }

        _outgoing = new ImmutableArray<CfgEdge>[Blocks.Length];
        var incomingBuilders = new List<CfgEdge>[Blocks.Length];
        for (var i = 0; i < Blocks.Length; i++)
            incomingBuilders[i] = [];

        for (var i = 0; i < Blocks.Length; i++)
        {
            var block = Blocks[i];
            if (block.Terminator is null)
                throw new InvalidDataException($"IR block {block.Id} has no terminator.");
            var rawEdges = IrSemantics.GetEdges(block.Terminator);
            if (rawEdges.IsEmpty)
            {
                _outgoing[i] = [];
                continue;
            }
            var outBuilder = ImmutableArray.CreateBuilder<CfgEdge>(rawEdges.Length);
            for (var ordinal = 0; ordinal < rawEdges.Length; ordinal++)
            {
                var raw = rawEdges[ordinal];
                if (!_indexById.TryGetValue(raw.Target, out var targetIndex))
                    throw new InvalidDataException($"IR block {block.Id} branches to non-existent block {raw.Target}.");
                var edge = new CfgEdge(block.Id, raw.Target, ordinal, raw);
                outBuilder.Add(edge);
                incomingBuilders[targetIndex].Add(edge);
            }
            _outgoing[i] = outBuilder.MoveToImmutable();
        }

        _incoming = new ImmutableArray<CfgEdge>[Blocks.Length];
        _predecessors = new ImmutableArray<int>[Blocks.Length];
        _successors = new ImmutableArray<int>[Blocks.Length];
        for (var i = 0; i < Blocks.Length; i++)
        {
            _incoming[i] = [.. incomingBuilders[i]];
            _predecessors[i] = DistinctIds(_incoming[i], static e => e.SourceBlockId);
            _successors[i] = DistinctIds(_outgoing[i], static e => e.TargetBlockId);
        }

        var postOrder = ComputeIterativePostOrder();
        PostOrder = [.. postOrder.Select(idx => Blocks[idx].Id)];
        var rpoBuilder = ImmutableArray.CreateBuilder<int>(postOrder.Count);
        _rpoIndexByBlockIndex = new int[Blocks.Length];
        Array.Fill(_rpoIndexByBlockIndex, -1);
        for (var i = postOrder.Count - 1; i >= 0; i--)
        {
            var blockIndex = postOrder[i];
            _rpoIndexByBlockIndex[blockIndex] = rpoBuilder.Count;
            rpoBuilder.Add(Blocks[blockIndex].Id);
        }
        ReversePostOrder = rpoBuilder.MoveToImmutable();

        var exits = ImmutableArray.CreateBuilder<int>();
        foreach (var blockId in ReversePostOrder)
        {
            if (_outgoing[_indexById[blockId]].IsEmpty)
                exits.Add(blockId);
        }
        ExitBlockIds = exits.ToImmutable();
    }

    /// <summary>The underlying method body.</summary>
    public IrMethodBody Body { get; }

    /// <summary>All blocks in method order.</summary>
    public ImmutableArray<IrBlock> Blocks { get; }

    /// <summary>The entry basic block (`Blocks[0]`).</summary>
    public IrBlock EntryBlock => Blocks[0];

    /// <summary>The number of blocks in the method body.</summary>
    public int BlockCount => Blocks.Length;

    /// <summary>Reachable block IDs in deterministic post-order.</summary>
    public ImmutableArray<int> PostOrder { get; }

    /// <summary>Reachable block IDs in deterministic reverse post-order, starting with the entry block.</summary>
    public ImmutableArray<int> ReversePostOrder { get; }

    /// <summary>Reachable block IDs with no outgoing edges (`IrReturn` or `IrTrap`) in reverse post-order.</summary>
    public ImmutableArray<int> ExitBlockIds { get; }

    /// <summary>Returns whether a block ID exists in this graph.</summary>
    public bool HasBlock(int blockId) => _indexById.ContainsKey(blockId);

    /// <summary>Returns the block with the specified ID.</summary>
    public IrBlock GetBlock(int blockId) => Blocks[_indexById[blockId]];

    /// <summary>Returns the dense 0-based block index for the specified block ID.</summary>
    public int GetBlockIndex(int blockId) => _indexById[blockId];

    /// <summary>Returns whether a block is reachable from the entry block.</summary>
    public bool IsReachable(int blockId) => _indexById.TryGetValue(blockId, out var index) && _rpoIndexByBlockIndex[index] >= 0;

    /// <summary>Returns the 0-based reverse-post-order position of a block, or -1 if unreachable.</summary>
    public int GetReversePostOrderIndex(int blockId) => _rpoIndexByBlockIndex[_indexById[blockId]];

    /// <summary>Returns all outgoing edges of a block, preserving duplicate targets with distinct edge ordinals.</summary>
    public ImmutableArray<CfgEdge> GetOutgoingEdges(int blockId) => _outgoing[_indexById[blockId]];

    /// <summary>Returns all incoming edges of a block, preserving duplicate predecessor edges.</summary>
    public ImmutableArray<CfgEdge> GetIncomingEdges(int blockId) => _incoming[_indexById[blockId]];

    /// <summary>Returns distinct predecessor block IDs of a block in first-seen edge order.</summary>
    public ImmutableArray<int> GetPredecessorIds(int blockId) => _predecessors[_indexById[blockId]];

    /// <summary>Returns distinct successor block IDs of a block in outgoing edge order.</summary>
    public ImmutableArray<int> GetSuccessorIds(int blockId) => _successors[_indexById[blockId]];

    /// <summary>Returns whether an edge is a natural loop back-edge whose target dominates its source.</summary>
    public bool IsBackEdge(CfgEdge edge, DominatorTree dominators)
    {
        ArgumentNullException.ThrowIfNull(dominators);
        return IsReachable(edge.SourceBlockId) && dominators.Dominates(edge.TargetBlockId, edge.SourceBlockId);
    }

    /// <summary>Computes all natural loops in deterministic reverse-post-order of their headers.</summary>
    public ImmutableArray<NaturalLoop> ComputeNaturalLoops(DominatorTree dominators)
    {
        ArgumentNullException.ThrowIfNull(dominators);
        var backEdgesByHeader = new Dictionary<int, List<CfgEdge>>();
        foreach (var blockId in ReversePostOrder)
        {
            foreach (var edge in GetOutgoingEdges(blockId))
            {
                if (!dominators.Dominates(edge.TargetBlockId, edge.SourceBlockId))
                    continue;
                if (!backEdgesByHeader.TryGetValue(edge.TargetBlockId, out var list))
                {
                    list = [];
                    backEdgesByHeader.Add(edge.TargetBlockId, list);
                }
                list.Add(edge);
            }
        }
        if (backEdgesByHeader.Count == 0)
            return [];

        var loops = ImmutableArray.CreateBuilder<NaturalLoop>(backEdgesByHeader.Count);
        var worklist = new Stack<int>();
        foreach (var headerId in ReversePostOrder)
        {
            if (!backEdgesByHeader.TryGetValue(headerId, out var backEdges))
                continue;
            var members = new HashSet<int> { headerId };
            foreach (var edge in backEdges)
            {
                if (members.Add(edge.SourceBlockId))
                    worklist.Push(edge.SourceBlockId);
            }
            while (worklist.Count > 0)
            {
                var current = worklist.Pop();
                foreach (var predecessorId in GetPredecessorIds(current))
                {
                    if (IsReachable(predecessorId) && members.Add(predecessorId))
                        worklist.Push(predecessorId);
                }
            }
            var orderedMembers = ReversePostOrder.Where(members.Contains).ToImmutableArray();
            loops.Add(new(headerId, orderedMembers, [.. backEdges]));
        }
        return loops.MoveToImmutable();
    }

    private List<int> ComputeIterativePostOrder()
    {
        var visited = new bool[Blocks.Length];
        var postOrder = new List<int>(Blocks.Length);
        var stack = new Stack<(int BlockIndex, int NextSuccessor)>();
        visited[0] = true;
        stack.Push((0, _successors[0].Length - 1));

        while (stack.Count > 0)
        {
            var (blockIndex, nextSuccessor) = stack.Pop();
            var successors = _successors[blockIndex];
            if (nextSuccessor >= 0)
            {
                stack.Push((blockIndex, nextSuccessor - 1));
                var targetIndex = _indexById[successors[nextSuccessor]];
                if (!visited[targetIndex])
                {
                    visited[targetIndex] = true;
                    stack.Push((targetIndex, _successors[targetIndex].Length - 1));
                }
            }
            else
            {
                postOrder.Add(blockIndex);
            }
        }
        return postOrder;
    }

    private static ImmutableArray<int> DistinctIds(ImmutableArray<CfgEdge> edges, Func<CfgEdge, int> selector)
    {
        if (edges.IsEmpty)
            return [];
        if (edges.Length == 1)
            return [selector(edges[0])];
        var builder = ImmutableArray.CreateBuilder<int>(edges.Length);
        var seen = new HashSet<int>(edges.Length);
        foreach (var edge in edges)
        {
            var id = selector(edge);
            if (seen.Add(id))
                builder.Add(id);
        }
        return builder.ToImmutable();
    }
}
