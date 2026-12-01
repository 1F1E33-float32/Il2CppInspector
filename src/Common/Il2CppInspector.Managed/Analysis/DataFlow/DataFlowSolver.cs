using Il2CppInspector.Managed.Analysis.ControlFlow;

namespace Il2CppInspector.Managed.Analysis.DataFlow;

/// <summary>Selects the propagation direction of a monotone data-flow analysis.</summary>
public enum DataFlowDirection
{
    /// <summary>Propagates states from entry and predecessors toward successors in reverse-post-order.</summary>
    Forward,

    /// <summary>Propagates states from exits and successors toward predecessors in post-order.</summary>
    Backward,
}

/// <summary>Defines a monotone data-flow problem over a <see cref="ControlFlowGraph"/>.</summary>
public interface IDataFlowProblem<TState>
{
    /// <summary>Gets the traversal and edge propagation direction.</summary>
    DataFlowDirection Direction { get; }

    /// <summary>Creates the bottom / uninitialized lattice element for non-boundary blocks.</summary>
    TState CreateInitialState(int blockId);

    /// <summary>Creates the extremal lattice element seeded at the entry block (forward) or exit blocks (backward).</summary>
    TState CreateBoundaryState(int blockId);

    /// <summary>Combines an existing lattice state with a newly propagated incoming state.</summary>
    TState Meet(TState current, TState incoming);

    /// <summary>Returns whether two lattice states represent identical information.</summary>
    bool StateEquals(TState left, TState right);

    /// <summary>Applies a basic block's transfer function to produce its outgoing state.</summary>
    TState TransferBlock(int blockId, TState input);

    /// <summary>Applies an optional edge-specific transfer function (for example, branch-condition refinement).</summary>
    TState TransferEdge(CfgEdge edge, TState state);
}

/// <summary>Holds the converged entry and exit lattice states for every reachable basic block.</summary>
public sealed class DataFlowResult<TState>
{
    private readonly ControlFlowGraph _cfg;
    private readonly TState[] _inStates;
    private readonly TState[] _outStates;

    internal DataFlowResult(ControlFlowGraph cfg, TState[] inStates, TState[] outStates)
    {
        _cfg = cfg;
        _inStates = inStates;
        _outStates = outStates;
    }

    /// <summary>Returns the converged state at the start of a reachable basic block.</summary>
    public TState GetBlockEntryState(int blockId) => _inStates[_cfg.GetBlockIndex(blockId)];

    /// <summary>Returns the converged state at the end of a reachable basic block.</summary>
    public TState GetBlockExitState(int blockId) => _outStates[_cfg.GetBlockIndex(blockId)];
}

/// <summary>Deterministic priority-worklist maximal fixed-point solver over a <see cref="ControlFlowGraph"/>.</summary>
public static class DataFlowSolver
{
    /// <summary>Computes the fixed-point solution of a forward or backward monotone data-flow problem.</summary>
    public static DataFlowResult<TState> Solve<TState>(
        ControlFlowGraph cfg,
        IDataFlowProblem<TState> problem,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(problem);
        cancellationToken.ThrowIfCancellationRequested();

        var count = cfg.BlockCount;
        var entryStates = new TState[count];
        var exitStates = new TState[count];
        var forward = problem.Direction == DataFlowDirection.Forward;
        var order = forward ? cfg.ReversePostOrder : cfg.PostOrder;

        var priorityByBlockIndex = new int[count];
        Array.Fill(priorityByBlockIndex, -1);
        for (var p = 0; p < order.Length; p++)
            priorityByBlockIndex[cfg.GetBlockIndex(order[p])] = p;

        var queued = new bool[count];
        var worklist = new PriorityQueue<int, int>(order.Length);
        void Enqueue(int blockIndex)
        {
            if (!queued[blockIndex])
            {
                queued[blockIndex] = true;
                worklist.Enqueue(blockIndex, priorityByBlockIndex[blockIndex]);
            }
        }

        if (forward)
        {
            foreach (var blockId in order)
            {
                var idx = cfg.GetBlockIndex(blockId);
                var initial = blockId == cfg.EntryBlock.Id ? problem.CreateBoundaryState(blockId) : problem.CreateInitialState(blockId);
                entryStates[idx] = initial;
                exitStates[idx] = problem.CreateInitialState(blockId);
                Enqueue(idx);
            }
        }
        else
        {
            var exitSet = new HashSet<int>(cfg.ExitBlockIds);
            foreach (var blockId in order)
            {
                var idx = cfg.GetBlockIndex(blockId);
                var initial = exitSet.Contains(blockId) ? problem.CreateBoundaryState(blockId) : problem.CreateInitialState(blockId);
                exitStates[idx] = initial;
                entryStates[idx] = problem.CreateInitialState(blockId);
                Enqueue(idx);
            }
        }

        while (worklist.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blockIndex = worklist.Dequeue();
            queued[blockIndex] = false;
            var blockId = cfg.Blocks[blockIndex].Id;

            if (forward)
            {
                var nextExit = problem.TransferBlock(blockId, entryStates[blockIndex]);
                exitStates[blockIndex] = nextExit;
                foreach (var edge in cfg.GetOutgoingEdges(blockId))
                {
                    if (!cfg.IsReachable(edge.TargetBlockId))
                        continue;
                    var targetIdx = cfg.GetBlockIndex(edge.TargetBlockId);
                    var edgeValue = problem.TransferEdge(edge, nextExit);
                    var combined = problem.Meet(entryStates[targetIdx], edgeValue);
                    if (!problem.StateEquals(entryStates[targetIdx], combined))
                    {
                        entryStates[targetIdx] = combined;
                        Enqueue(targetIdx);
                    }
                }
            }
            else
            {
                var nextEntry = problem.TransferBlock(blockId, exitStates[blockIndex]);
                entryStates[blockIndex] = nextEntry;
                foreach (var edge in cfg.GetIncomingEdges(blockId))
                {
                    if (!cfg.IsReachable(edge.SourceBlockId))
                        continue;
                    var sourceIdx = cfg.GetBlockIndex(edge.SourceBlockId);
                    var edgeValue = problem.TransferEdge(edge, nextEntry);
                    var combined = problem.Meet(exitStates[sourceIdx], edgeValue);
                    if (!problem.StateEquals(exitStates[sourceIdx], combined))
                    {
                        exitStates[sourceIdx] = combined;
                        Enqueue(sourceIdx);
                    }
                }
            }
        }

        return new(cfg, entryStates, exitStates);
    }
}
