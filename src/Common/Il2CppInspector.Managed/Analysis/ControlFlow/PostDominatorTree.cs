using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.ControlFlow;

/// <summary>
/// Post-dominator tree computed over the reverse control-flow graph anchored at a virtual exit node.
/// Normal returns anchor post-dominance first; trap exits and non-terminating loop sinks are wired so
/// every forward-reachable block participates deterministically.
/// </summary>
public sealed class PostDominatorTree
{
    private readonly ControlFlowGraph _cfg;
    private readonly int[] _ipdomBlockId;
    private readonly int[] _depth;
    private readonly int[] _dfsIn;
    private readonly int[] _dfsOut;

    private PostDominatorTree(ControlFlowGraph cfg)
    {
        _cfg = cfg;
        var count = cfg.BlockCount;
        _ipdomBlockId = new int[count];
        _depth = new int[count];
        _dfsIn = new int[count];
        _dfsOut = new int[count];
        Array.Fill(_ipdomBlockId, -1);
        Array.Fill(_depth, -1);
        Array.Fill(_dfsIn, -1);
        Array.Fill(_dfsOut, -1);

        var (reverseRpo, exitRoots) = BuildReverseOrder(cfg);
        // Index 0 in the solver represents the virtual exit node; indices 1..N represent reverseRpo[0..N-1].
        var nodeCount = reverseRpo.Count + 1;
        var reverseRpoByBlockIndex = new int[count];
        Array.Fill(reverseRpoByBlockIndex, -1);
        for (var i = 0; i < reverseRpo.Count; i++)
            reverseRpoByBlockIndex[reverseRpo[i]] = i + 1;

        var isExitRoot = new bool[count];
        foreach (var rootIndex in exitRoots)
            isExitRoot[rootIndex] = true;

        var idom = new int[nodeCount];
        Array.Fill(idom, -1);
        idom[0] = 0;

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var rpoPos = 1; rpoPos < nodeCount; rpoPos++)
            {
                var blockIndex = reverseRpo[rpoPos - 1];
                var blockId = cfg.Blocks[blockIndex].Id;
                var newIdom = isExitRoot[blockIndex] ? 0 : -1;
                foreach (var successorId in cfg.GetSuccessorIds(blockId))
                {
                    if (!cfg.IsReachable(successorId))
                        continue;
                    var succRpo = reverseRpoByBlockIndex[cfg.GetBlockIndex(successorId)];
                    if (succRpo < 0 || idom[succRpo] < 0)
                        continue;
                    newIdom = newIdom < 0 ? succRpo : Intersect(idom, succRpo, newIdom);
                }
                if (newIdom >= 0 && idom[rpoPos] != newIdom)
                {
                    idom[rpoPos] = newIdom;
                    changed = true;
                }
            }
        }

        // Children for node 0 (virtual exit) and 1..nodeCount-1 (blocks).
        var children = new List<int>[nodeCount];
        for (var i = 0; i < nodeCount; i++)
            children[i] = [];

        for (var rpoPos = 1; rpoPos < nodeCount; rpoPos++)
        {
            var blockIndex = reverseRpo[rpoPos - 1];
            var parentNode = idom[rpoPos];
            children[parentNode].Add(rpoPos);
            if (parentNode > 0)
                _ipdomBlockId[blockIndex] = cfg.Blocks[reverseRpo[parentNode - 1]].Id;
        }

        var clock = 0;
        var stack = new Stack<(int Node, int Cursor, int Depth)>();
        stack.Push((0, 0, 0));
        while (stack.Count > 0)
        {
            var (node, cursor, depth) = stack.Pop();
            var nodeChildren = children[node];
            if (cursor < nodeChildren.Count)
            {
                stack.Push((node, cursor + 1, depth));
                var childNode = nodeChildren[cursor];
                var childBlockIndex = reverseRpo[childNode - 1];
                _depth[childBlockIndex] = depth + 1;
                _dfsIn[childBlockIndex] = clock++;
                stack.Push((childNode, 0, depth + 1));
            }
            else if (node > 0)
            {
                _dfsOut[reverseRpo[node - 1]] = clock++;
            }
        }
    }

    /// <summary>Computes the post-dominator tree for a control-flow graph.</summary>
    public static PostDominatorTree Compute(ControlFlowGraph cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new(cfg);
    }

    /// <summary>Returns the immediate post-dominator of a block, or null if it exits directly to the virtual exit or is unreachable.</summary>
    public int? GetImmediatePostDominator(int blockId)
    {
        var ipdom = _ipdomBlockId[_cfg.GetBlockIndex(blockId)];
        return ipdom >= 0 ? ipdom : null;
    }

    /// <summary>Returns whether <paramref name="postDominatorBlockId"/> post-dominates <paramref name="blockId"/> in O(1) time.</summary>
    public bool PostDominates(int postDominatorBlockId, int blockId)
    {
        var postIndex = _cfg.GetBlockIndex(postDominatorBlockId);
        var targetIndex = _cfg.GetBlockIndex(blockId);
        var postIn = _dfsIn[postIndex];
        var targetIn = _dfsIn[targetIndex];
        return postIn >= 0 && targetIn >= postIn && _dfsOut[targetIndex] <= _dfsOut[postIndex];
    }

    /// <summary>Returns whether <paramref name="postDominatorBlockId"/> strictly post-dominates <paramref name="blockId"/>.</summary>
    public bool StrictlyPostDominates(int postDominatorBlockId, int blockId) =>
        postDominatorBlockId != blockId && PostDominates(postDominatorBlockId, blockId);

    /// <summary>Returns the nearest common post-dominator of two reachable blocks, or null when only the virtual exit joins them.</summary>
    public int? NearestCommonPostDominator(int firstBlockId, int secondBlockId)
    {
        var firstIndex = _cfg.GetBlockIndex(firstBlockId);
        var secondIndex = _cfg.GetBlockIndex(secondBlockId);
        if (_dfsIn[firstIndex] < 0 || _dfsIn[secondIndex] < 0)
            return null;

        while (_depth[firstIndex] > _depth[secondIndex])
        {
            firstBlockId = _ipdomBlockId[firstIndex];
            if (firstBlockId < 0)
                return null;
            firstIndex = _cfg.GetBlockIndex(firstBlockId);
        }
        while (_depth[secondIndex] > _depth[firstIndex])
        {
            secondBlockId = _ipdomBlockId[secondIndex];
            if (secondBlockId < 0)
                return null;
            secondIndex = _cfg.GetBlockIndex(secondBlockId);
        }
        while (firstBlockId != secondBlockId)
        {
            firstBlockId = _ipdomBlockId[firstIndex];
            secondBlockId = _ipdomBlockId[secondIndex];
            if (firstBlockId < 0 || secondBlockId < 0)
                return null;
            firstIndex = _cfg.GetBlockIndex(firstBlockId);
            secondIndex = _cfg.GetBlockIndex(secondBlockId);
        }
        return firstBlockId;
    }

    private static (List<int> ReverseRpo, List<int> ExitRoots) BuildReverseOrder(ControlFlowGraph cfg)
    {
        var visited = new bool[cfg.BlockCount];
        var postOrder = new List<int>(cfg.ReversePostOrder.Length);
        var roots = new List<int>();
        var stack = new Stack<(int BlockIndex, int Cursor)>();

        void VisitFromRoot(int rootBlockIndex)
        {
            if (visited[rootBlockIndex])
                return;
            roots.Add(rootBlockIndex);
            visited[rootBlockIndex] = true;
            stack.Push((rootBlockIndex, 0));
            while (stack.Count > 0)
            {
                var (blockIndex, cursor) = stack.Pop();
                var predecessors = cfg.GetPredecessorIds(cfg.Blocks[blockIndex].Id);
                if (cursor < predecessors.Length)
                {
                    stack.Push((blockIndex, cursor + 1));
                    var predId = predecessors[cursor];
                    if (!cfg.IsReachable(predId))
                        continue;
                    var predIndex = cfg.GetBlockIndex(predId);
                    if (!visited[predIndex])
                    {
                        visited[predIndex] = true;
                        stack.Push((predIndex, 0));
                    }
                }
                else
                {
                    postOrder.Add(blockIndex);
                }
            }
        }

        // Anchor normal returns first, then traps, then any non-returning loop sinks in reverse forward-RPO order.
        foreach (var exitId in cfg.ExitBlockIds)
        {
            if (cfg.GetBlock(exitId).Terminator is IrReturn)
                VisitFromRoot(cfg.GetBlockIndex(exitId));
        }
        foreach (var exitId in cfg.ExitBlockIds)
        {
            if (cfg.GetBlock(exitId).Terminator is IrTrap)
                VisitFromRoot(cfg.GetBlockIndex(exitId));
        }
        for (var i = cfg.ReversePostOrder.Length - 1; i >= 0; i--)
            VisitFromRoot(cfg.GetBlockIndex(cfg.ReversePostOrder[i]));

        postOrder.Reverse();
        return (postOrder, roots);
    }

    private static int Intersect(int[] idom, int left, int right)
    {
        while (left != right)
        {
            while (left > right)
                left = idom[left];
            while (right > left)
                right = idom[right];
        }
        return left;
    }
}
