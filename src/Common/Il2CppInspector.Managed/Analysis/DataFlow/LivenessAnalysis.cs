using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.DataFlow;

/// <summary>
/// Computes exact SSA value liveness across blocks and control-flow edges via single-pass upward
/// reachability per cross-block value, avoiding dense O(Blocks * Values) bitset allocations.
/// </summary>
public sealed class LivenessAnalysis
{
    private readonly ControlFlowGraph _cfg;
    private readonly DefUseIndex _defUse;
    private readonly Dictionary<int, ulong[]> _liveInByValueId = [];
    private readonly Dictionary<int, ulong[]> _liveOutByValueId = [];

    /// <summary>Computes exact live-in, live-out and SSA interference relations for a method body.</summary>
    public LivenessAnalysis(ControlFlowGraph cfg, DefUseIndex defUse)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(defUse);
        _cfg = cfg;
        _defUse = defUse;

        var wordCount = (cfg.BlockCount + 63) >> 6;
        var worklist = new Queue<int>();

        for (var id = 0; id < defUse.ValueCount; id++)
        {
            var probe = new IrValue(id, default);
            if (!defUse.IsDefined(probe))
                continue;
            var definition = defUse.GetDefinition(probe);
            var value = definition.Value;
            if (!cfg.IsReachable(definition.BlockId))
                continue;

            var uses = defUse.GetUses(value);
            if (uses.IsEmpty)
                continue;

            var defBlockIdx = cfg.GetBlockIndex(definition.BlockId);
            ulong[] liveInBits = null;
            ulong[] liveOutBits = null;

            foreach (var use in uses)
            {
                if (!cfg.IsReachable(use.BlockId))
                    continue;
                var useBlockIdx = cfg.GetBlockIndex(use.BlockId);
                if (useBlockIdx != defBlockIdx)
                {
                    liveInBits ??= new ulong[wordCount];
                    liveOutBits ??= new ulong[wordCount];
                    if (SetBit(liveInBits, useBlockIdx))
                        worklist.Enqueue(useBlockIdx);
                }
            }

            while (worklist.Count > 0)
            {
                var currentIdx = worklist.Dequeue();
                foreach (var predId in cfg.GetPredecessorIds(cfg.Blocks[currentIdx].Id))
                {
                    if (!cfg.IsReachable(predId))
                        continue;
                    var predIdx = cfg.GetBlockIndex(predId);
                    SetBit(liveOutBits, predIdx);
                    if (predIdx != defBlockIdx && SetBit(liveInBits, predIdx))
                        worklist.Enqueue(predIdx);
                }
            }

            if (liveInBits is not null)
            {
                _liveInByValueId.Add(value.Id, liveInBits);
                _liveOutByValueId.Add(value.Id, liveOutBits);
            }
        }
    }

    private bool IsLiveIn(int blockId, IrValue value) =>
        _liveInByValueId.TryGetValue(value.Id, out var bits) && TestBit(bits, _cfg.GetBlockIndex(blockId));

    private bool IsLiveOut(int blockId, IrValue value) =>
        _liveOutByValueId.TryGetValue(value.Id, out var bits) && TestBit(bits, _cfg.GetBlockIndex(blockId));

    /// <summary>Returns whether two SSA values have overlapping live ranges.</summary>
    public bool Interferes(IrValue first, IrValue second)
    {
        if (first.Id == second.Id || !_defUse.IsDefined(first) || !_defUse.IsDefined(second))
            return false;
        var defA = _defUse.GetDefinition(first);
        var defB = _defUse.GetDefinition(second);
        if (!_cfg.IsReachable(defA.BlockId) || !_cfg.IsReachable(defB.BlockId))
            return false;
        if (defA.BlockId == defB.BlockId && defA.InstructionIndex == defB.InstructionIndex)
            return true;
        return IsLiveAtDefinition(first, defA, defB) || IsLiveAtDefinition(second, defB, defA);
    }

    private bool IsLiveAtDefinition(IrValue candidate, ValueDefinition candidateDef, ValueDefinition pointDef)
    {
        // In strict SSA form, candidate is live at pointDef iff candidate's definition strictly precedes pointDef
        // and candidate is live after pointDef (either LiveOut of pointDef's block or used later in pointDef's block).
        if (candidateDef.BlockId == pointDef.BlockId && candidateDef.InstructionIndex >= pointDef.InstructionIndex)
            return false;
        if (pointDef.InstructionIndex < 0)
            return IsLiveIn(pointDef.BlockId, candidate);

        if (candidateDef.BlockId != pointDef.BlockId && !IsLiveIn(pointDef.BlockId, candidate))
            return false;
        if (IsLiveOut(pointDef.BlockId, candidate))
            return true;

        foreach (var use in _defUse.GetUses(candidate))
        {
            if (use.BlockId == pointDef.BlockId && use.InstructionIndex > pointDef.InstructionIndex)
                return true;
        }
        return false;
    }

    private static bool SetBit(ulong[] bits, int index)
    {
        var word = index >> 6;
        var mask = 1UL << (index & 63);
        if ((bits[word] & mask) != 0)
            return false;
        bits[word] |= mask;
        return true;
    }

    private static bool TestBit(ulong[] bits, int index) => (bits[index >> 6] & (1UL << (index & 63))) != 0;
}
