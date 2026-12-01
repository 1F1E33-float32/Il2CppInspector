using System.Collections.Immutable;

namespace Il2CppInspector.Managed.Analysis.ControlFlow;

/// <summary>
/// Dominator tree, Euler-tour dominance intervals and dominance frontiers computed via the
/// iterative reverse-post-order Cooper-Harvey-Kennedy algorithm.
/// </summary>
public sealed class DominatorTree
{
    private readonly ControlFlowGraph _cfg;
    private readonly int[] _idomBlockId;
    private readonly ImmutableArray<int>[] _children;
    private readonly ImmutableArray<int>[] _frontiers;
    private readonly int[] _depth;
    private readonly int[] _dfsIn;
    private readonly int[] _dfsOut;

    private DominatorTree(ControlFlowGraph cfg)
    {
        _cfg = cfg;
        var count = cfg.BlockCount;
        _idomBlockId = new int[count];
        _depth = new int[count];
        _dfsIn = new int[count];
        _dfsOut = new int[count];
        Array.Fill(_idomBlockId, -1);
        Array.Fill(_depth, -1);
        Array.Fill(_dfsIn, -1);
        Array.Fill(_dfsOut, -1);

        var rpo = cfg.ReversePostOrder;
        var idomRpo = new int[rpo.Length];
        Array.Fill(idomRpo, -1);
        idomRpo[0] = 0;

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var rpoIndex = 1; rpoIndex < rpo.Length; rpoIndex++)
            {
                var blockId = rpo[rpoIndex];
                var newIdom = -1;
                foreach (var predecessorId in cfg.GetPredecessorIds(blockId))
                {
                    var predRpo = cfg.GetReversePostOrderIndex(predecessorId);
                    if (predRpo < 0 || idomRpo[predRpo] < 0)
                        continue;
                    newIdom = newIdom < 0 ? predRpo : Intersect(idomRpo, predRpo, newIdom);
                }
                if (newIdom >= 0 && idomRpo[rpoIndex] != newIdom)
                {
                    idomRpo[rpoIndex] = newIdom;
                    changed = true;
                }
            }
        }

        var childLists = new List<int>[count];
        for (var i = 0; i < count; i++)
            childLists[i] = [];

        for (var rpoIndex = 1; rpoIndex < rpo.Length; rpoIndex++)
        {
            var blockId = rpo[rpoIndex];
            var blockIndex = cfg.GetBlockIndex(blockId);
            var parentId = rpo[idomRpo[rpoIndex]];
            _idomBlockId[blockIndex] = parentId;
            childLists[cfg.GetBlockIndex(parentId)].Add(blockId);
        }

        _children = new ImmutableArray<int>[count];
        for (var i = 0; i < count; i++)
            _children[i] = [.. childLists[i]];

        ComputeEulerTour(cfg.EntryBlock.Id);
        _frontiers = ComputeDominanceFrontiers(idomRpo);
    }

    /// <summary>Computes the dominator tree and dominance frontiers for a control-flow graph.</summary>
    public static DominatorTree Compute(ControlFlowGraph cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new(cfg);
    }

    /// <summary>The entry block ID at the root of the dominator tree.</summary>
    public int EntryBlockId => _cfg.EntryBlock.Id;

    /// <summary>Returns the immediate dominator of a block, or null for the entry block and unreachable blocks.</summary>
    public int? GetImmediateDominator(int blockId)
    {
        var idom = _idomBlockId[_cfg.GetBlockIndex(blockId)];
        return idom >= 0 ? idom : null;
    }

    /// <summary>Returns the immediately dominated children of a block in reverse-post-order.</summary>
    public ImmutableArray<int> GetChildren(int blockId) => _children[_cfg.GetBlockIndex(blockId)];

    /// <summary>Returns the depth of a block in the dominator tree (0 for entry, -1 if unreachable).</summary>
    public int GetDepth(int blockId) => _depth[_cfg.GetBlockIndex(blockId)];

    /// <summary>Returns whether <paramref name="dominatorBlockId"/> dominates <paramref name="blockId"/> in O(1) time.</summary>
    public bool Dominates(int dominatorBlockId, int blockId)
    {
        var domIndex = _cfg.GetBlockIndex(dominatorBlockId);
        var targetIndex = _cfg.GetBlockIndex(blockId);
        var domIn = _dfsIn[domIndex];
        var targetIn = _dfsIn[targetIndex];
        return domIn >= 0 && targetIn >= domIn && _dfsOut[targetIndex] <= _dfsOut[domIndex];
    }

    /// <summary>Returns whether <paramref name="dominatorBlockId"/> strictly dominates <paramref name="blockId"/>.</summary>
    public bool StrictlyDominates(int dominatorBlockId, int blockId) => dominatorBlockId != blockId && Dominates(dominatorBlockId, blockId);

    /// <summary>
    /// Returns whether a definition point dominates a use point. Instruction index -1 denotes a block parameter;
    /// <see cref="int.MaxValue"/> denotes a terminator or outgoing edge operand.
    /// </summary>
    public bool DominatesInstruction(int defBlockId, int defInstructionIndex, int useBlockId, int useInstructionIndex)
    {
        if (!_cfg.IsReachable(defBlockId) || !_cfg.IsReachable(useBlockId))
            return false;
        return defBlockId == useBlockId ? defInstructionIndex < useInstructionIndex : StrictlyDominates(defBlockId, useBlockId);
    }

    /// <summary>Returns the nearest common dominator of two reachable blocks.</summary>
    public int NearestCommonDominator(int firstBlockId, int secondBlockId)
    {
        var firstIndex = _cfg.GetBlockIndex(firstBlockId);
        var secondIndex = _cfg.GetBlockIndex(secondBlockId);
        if (_dfsIn[firstIndex] < 0 || _dfsIn[secondIndex] < 0)
            throw new ArgumentException("Cannot compute nearest common dominator for an unreachable block.");

        while (_depth[firstIndex] > _depth[secondIndex])
        {
            firstBlockId = _idomBlockId[firstIndex];
            firstIndex = _cfg.GetBlockIndex(firstBlockId);
        }
        while (_depth[secondIndex] > _depth[firstIndex])
        {
            secondBlockId = _idomBlockId[secondIndex];
            secondIndex = _cfg.GetBlockIndex(secondBlockId);
        }
        while (firstBlockId != secondBlockId)
        {
            firstBlockId = _idomBlockId[firstIndex];
            secondBlockId = _idomBlockId[secondIndex];
            firstIndex = _cfg.GetBlockIndex(firstBlockId);
            secondIndex = _cfg.GetBlockIndex(secondBlockId);
        }
        return firstBlockId;
    }

    /// <summary>Returns the dominance frontier of a block in deterministic reverse-post-order.</summary>
    public ImmutableArray<int> GetDominanceFrontier(int blockId) => _frontiers[_cfg.GetBlockIndex(blockId)];

    /// <summary>Computes the iterated dominance frontier of a set of defining blocks in deterministic reverse-post-order.</summary>
    public ImmutableArray<int> GetIteratedDominanceFrontier(ReadOnlySpan<int> definingBlockIds)
    {
        if (definingBlockIds.IsEmpty)
            return [];
        var inFrontier = new bool[_cfg.BlockCount];
        var queued = new bool[_cfg.BlockCount];
        var worklist = new Queue<int>(definingBlockIds.Length);
        foreach (var blockId in definingBlockIds)
        {
            if (!_cfg.IsReachable(blockId))
                continue;
            var blockIndex = _cfg.GetBlockIndex(blockId);
            if (!queued[blockIndex])
            {
                queued[blockIndex] = true;
                worklist.Enqueue(blockId);
            }
        }

        while (worklist.Count > 0)
        {
            var currentId = worklist.Dequeue();
            foreach (var frontierId in GetDominanceFrontier(currentId))
            {
                var frontierIndex = _cfg.GetBlockIndex(frontierId);
                if (inFrontier[frontierIndex])
                    continue;
                inFrontier[frontierIndex] = true;
                if (!queued[frontierIndex])
                {
                    queued[frontierIndex] = true;
                    worklist.Enqueue(frontierId);
                }
            }
        }

        var result = ImmutableArray.CreateBuilder<int>();
        foreach (var blockId in _cfg.ReversePostOrder)
        {
            if (inFrontier[_cfg.GetBlockIndex(blockId)])
                result.Add(blockId);
        }
        return result.ToImmutable();
    }

    private void ComputeEulerTour(int entryBlockId)
    {
        var clock = 0;
        var stack = new Stack<(int BlockIndex, int ChildCursor, int Depth)>();
        var entryIndex = _cfg.GetBlockIndex(entryBlockId);
        _depth[entryIndex] = 0;
        _dfsIn[entryIndex] = clock++;
        stack.Push((entryIndex, 0, 0));

        while (stack.Count > 0)
        {
            var (blockIndex, childCursor, depth) = stack.Pop();
            var children = _children[blockIndex];
            if (childCursor < children.Length)
            {
                stack.Push((blockIndex, childCursor + 1, depth));
                var childIndex = _cfg.GetBlockIndex(children[childCursor]);
                _depth[childIndex] = depth + 1;
                _dfsIn[childIndex] = clock++;
                stack.Push((childIndex, 0, depth + 1));
            }
            else
            {
                _dfsOut[blockIndex] = clock++;
            }
        }
    }

    private ImmutableArray<int>[] ComputeDominanceFrontiers(int[] idomRpo)
    {
        var count = _cfg.BlockCount;
        var sets = new HashSet<int>[count];
        for (var i = 0; i < count; i++)
            sets[i] = [];

        var rpo = _cfg.ReversePostOrder;
        for (var rpoIndex = 0; rpoIndex < rpo.Length; rpoIndex++)
        {
            var blockId = rpo[rpoIndex];
            var predecessors = _cfg.GetPredecessorIds(blockId);
            var reachablePredCount = 0;
            foreach (var predId in predecessors)
            {
                if (_cfg.IsReachable(predId))
                    reachablePredCount++;
            }
            if (reachablePredCount < 2)
                continue;

            var immediateDomRpo = idomRpo[rpoIndex];
            foreach (var predId in predecessors)
            {
                var runnerRpo = _cfg.GetReversePostOrderIndex(predId);
                if (runnerRpo < 0)
                    continue;
                while (runnerRpo != immediateDomRpo)
                {
                    sets[_cfg.GetBlockIndex(rpo[runnerRpo])].Add(blockId);
                    runnerRpo = idomRpo[runnerRpo];
                }
            }
        }

        var result = new ImmutableArray<int>[count];
        for (var i = 0; i < count; i++)
            result[i] = sets[i].Count == 0 ? [] : [.. rpo.Where(sets[i].Contains)];
        return result;
    }

    private static int Intersect(int[] idomRpo, int left, int right)
    {
        while (left != right)
        {
            while (left > right)
                left = idomRpo[left];
            while (right > left)
                right = idomRpo[right];
        }
        return left;
    }
}
