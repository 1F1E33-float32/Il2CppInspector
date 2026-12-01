using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.DataFlow;

/// <summary>Identifies the state of an SSA value in the sparse conditional constant propagation lattice.</summary>
public enum ConstantLatticeKind
{
    /// <summary>No executable path has produced a value yet.</summary>
    Unreached,

    /// <summary>Every executable path produces the exact bit pattern stored in <see cref="ConstantLatticeValue.Bits"/>.</summary>
    Constant,

    /// <summary>Every executable path produces a non-null function reference (<see cref="IrFunctionAddress"/>).</summary>
    NonNullReference,

    /// <summary>The value varies at runtime or is produced by a trapping/effectful operation.</summary>
    Overdefined,
}

/// <summary>Represents the SCCP lattice element for a single <see cref="IrValue"/>.</summary>
public readonly record struct ConstantLatticeValue(ConstantLatticeKind Kind, IrType Type, ulong Bits)
{
    /// <summary>Returns whether this lattice value is a known concrete constant bit pattern.</summary>
    public bool IsConstant => Kind == ConstantLatticeKind.Constant;
}

/// <summary>
/// Wegman-Zadeck sparse conditional constant propagation over block-parameter SSA, simultaneously
/// discovering executable control-flow edges and folding constants across branches and loops.
/// </summary>
public sealed class SparseConstantPropagation
{
    private readonly ControlFlowGraph _cfg;
    private readonly ConstantLatticeValue[] _values;
    private readonly bool[] _executableBlocks;
    private readonly bool[][] _executableEdges;

    private SparseConstantPropagation(ControlFlowGraph cfg, DefUseIndex defUse, CancellationToken cancellationToken)
    {
        _cfg = cfg;
        _values = new ConstantLatticeValue[defUse.ValueCount];
        _executableBlocks = new bool[cfg.BlockCount];
        _executableEdges = new bool[cfg.BlockCount][];
        for (var b = 0; b < cfg.BlockCount; b++)
            _executableEdges[b] = new bool[cfg.GetOutgoingEdges(cfg.Blocks[b].Id).Length];

        // If the method still has mutable local writes, conservatively mark local reads Overdefined;
        // on SSA bodies (zero IrLocalRead/IrLocalWrite), full sparse propagation applies.
        var blockWorklist = new Queue<int>();
        var edgeWorklist = new Queue<CfgEdge>();
        var valueWorklist = new Queue<IrValue>();

        void MarkBlockExecutable(int blockId)
        {
            var blockIdx = cfg.GetBlockIndex(blockId);
            if (_executableBlocks[blockIdx])
                return;
            _executableBlocks[blockIdx] = true;
            blockWorklist.Enqueue(blockId);
        }

        void MarkEdgeExecutable(CfgEdge edge)
        {
            var srcIdx = cfg.GetBlockIndex(edge.SourceBlockId);
            if (_executableEdges[srcIdx][edge.EdgeOrdinal])
                return;
            _executableEdges[srcIdx][edge.EdgeOrdinal] = true;
            edgeWorklist.Enqueue(edge);
        }

        void UpdateValue(IrValue value, ConstantLatticeValue next)
        {
            var current = _values[value.Id];
            var merged = Meet(current, next);
            if (merged != current)
            {
                _values[value.Id] = merged;
                valueWorklist.Enqueue(value);
            }
        }

        // Entry block is executable and its signature parameters are runtime inputs (Overdefined).
        var entry = cfg.EntryBlock;
        MarkBlockExecutable(entry.Id);
        foreach (var param in entry.Parameters)
            UpdateValue(param, new(ConstantLatticeKind.Overdefined, param.Type, 0));

        while (blockWorklist.Count > 0 || edgeWorklist.Count > 0 || valueWorklist.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            while (edgeWorklist.Count > 0)
            {
                var edge = edgeWorklist.Dequeue();
                var target = cfg.GetBlock(edge.TargetBlockId);
                MarkBlockExecutable(target.Id);
                EvaluateBlockParameters(target, UpdateValue);
            }

            while (blockWorklist.Count > 0)
            {
                var blockId = blockWorklist.Dequeue();
                var block = cfg.GetBlock(blockId);
                if (blockId != entry.Id)
                    EvaluateBlockParameters(block, UpdateValue);
                foreach (var instruction in block.Instructions)
                    EvaluateInstruction(instruction, UpdateValue);
                EvaluateTerminator(block, MarkEdgeExecutable);
            }

            while (valueWorklist.Count > 0)
            {
                var changedValue = valueWorklist.Dequeue();
                foreach (var use in defUse.GetUses(changedValue))
                {
                    var useBlockIdx = cfg.GetBlockIndex(use.BlockId);
                    if (!_executableBlocks[useBlockIdx])
                        continue;
                    var useBlock = cfg.Blocks[useBlockIdx];
                    if (use.Kind == ValueUseKind.InstructionOperand)
                    {
                        EvaluateInstruction(useBlock.Instructions[use.InstructionIndex], UpdateValue);
                    }
                    else if (use.Kind == ValueUseKind.EdgeArgument)
                    {
                        var outEdge = cfg.GetOutgoingEdges(use.BlockId)[use.EdgeOrdinal];
                        if (_executableEdges[useBlockIdx][use.EdgeOrdinal])
                            EvaluateBlockParameters(cfg.GetBlock(outEdge.TargetBlockId), UpdateValue);
                    }
                    else
                    {
                        EvaluateTerminator(useBlock, MarkEdgeExecutable);
                    }
                }
            }
        }
    }

    /// <summary>Runs sparse conditional constant propagation over a control-flow graph and its def-use index.</summary>
    public static SparseConstantPropagation Analyze(ControlFlowGraph cfg, DefUseIndex defUse, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(defUse);
        return new(cfg, defUse, cancellationToken);
    }

    /// <summary>Returns whether a basic block is reachable along executable control-flow paths.</summary>
    public bool IsBlockExecutable(int blockId) => _cfg.HasBlock(blockId) && _executableBlocks[_cfg.GetBlockIndex(blockId)];

    /// <summary>Returns whether a specific control-flow edge is executable.</summary>
    public bool IsEdgeExecutable(CfgEdge edge) =>
        _cfg.HasBlock(edge.SourceBlockId) && _executableEdges[_cfg.GetBlockIndex(edge.SourceBlockId)][edge.EdgeOrdinal];

    /// <summary>Returns the converged lattice value of an <see cref="IrValue"/>.</summary>
    public ConstantLatticeValue GetValue(IrValue value) =>
        (uint)value.Id < (uint)_values.Length ? _values[value.Id] : new(ConstantLatticeKind.Overdefined, value.Type, 0);

    /// <summary>Returns true and outputs the constant bit pattern when an <see cref="IrValue"/> is proven constant.</summary>
    public bool TryGetConstant(IrValue value, out ulong bits)
    {
        var lattice = GetValue(value);
        if (lattice.Kind == ConstantLatticeKind.Constant)
        {
            bits = lattice.Bits;
            return true;
        }
        bits = 0;
        return false;
    }

    /// <summary>Returns the constant bit pattern of an <see cref="IrValue"/>, or null when non-constant.</summary>
    public ulong? TryGetConstant(IrValue value) => TryGetConstant(value, out var bits) ? bits : null;

    private void EvaluateBlockParameters(IrBlock target, Action<IrValue, ConstantLatticeValue> updateValue)
    {
        if (target.Id == _cfg.EntryBlock.Id || target.Parameters.IsEmpty)
            return;

        var incoming = _cfg.GetIncomingEdges(target.Id);
        for (var p = 0; p < target.Parameters.Length; p++)
        {
            var param = target.Parameters[p];
            var merged = new ConstantLatticeValue(ConstantLatticeKind.Unreached, param.Type, 0);
            foreach (var edge in incoming)
            {
                if (!IsEdgeExecutable(edge))
                    continue;
                var argVal = GetValue(edge.Edge.Arguments[p]);
                merged = Meet(merged, argVal);
                if (merged.Kind == ConstantLatticeKind.Overdefined)
                    break;
            }
            if (merged.Kind != ConstantLatticeKind.Unreached)
                updateValue(param, merged);
        }
    }

    private void EvaluateInstruction(IrInstruction instruction, Action<IrValue, ConstantLatticeValue> updateValue)
    {
        switch (instruction)
        {
            case IrConstant c:
                updateValue(c.Result, new(ConstantLatticeKind.Constant, c.Result.Type, IrSemantics.MaskBits(c.Bits, c.Result.Type)));
                break;

            case IrFunctionAddress f:
                updateValue(f.Result, new(ConstantLatticeKind.NonNullReference, f.Result.Type, 0));
                break;

            case IrIsNull isNull:
                var refLattice = GetValue(isNull.Reference);
                if (refLattice.Kind == ConstantLatticeKind.Constant)
                    updateValue(isNull.Result, new(ConstantLatticeKind.Constant, IrType.Int32, 1));
                else if (refLattice.Kind == ConstantLatticeKind.NonNullReference)
                    updateValue(isNull.Result, new(ConstantLatticeKind.Constant, IrType.Int32, 0));
                else if (refLattice.Kind == ConstantLatticeKind.Overdefined)
                    updateValue(isNull.Result, new(ConstantLatticeKind.Overdefined, IrType.Int32, 0));
                break;

            case IrSelect select:
                var cond = GetValue(select.Condition);
                if (cond.Kind == ConstantLatticeKind.Constant)
                {
                    var chosen = GetValue((uint)cond.Bits != 0 ? select.WhenTrue : select.WhenFalse);
                    if (chosen.Kind != ConstantLatticeKind.Unreached)
                        updateValue(select.Result, chosen);
                }
                else if (cond.Kind == ConstantLatticeKind.Overdefined)
                {
                    var left = GetValue(select.WhenTrue);
                    var right = GetValue(select.WhenFalse);
                    if (left.Kind == ConstantLatticeKind.Unreached || right.Kind == ConstantLatticeKind.Unreached)
                        break;
                    if (select.WhenTrue == select.WhenFalse || (left == right && left.Kind != ConstantLatticeKind.Overdefined))
                        updateValue(select.Result, left);
                    else
                        updateValue(select.Result, new(ConstantLatticeKind.Overdefined, select.Result.Type, 0));
                }
                break;

            case IrNumeric numeric:
                EvaluateNumeric(numeric, updateValue);
                break;

            default:
                foreach (var result in IrSemantics.GetResults(instruction))
                    updateValue(result, new(ConstantLatticeKind.Overdefined, result.Type, 0));
                break;
        }
    }

    private void EvaluateNumeric(IrNumeric numeric, Action<IrValue, ConstantLatticeValue> updateValue)
    {
        var inputType = numeric.Inputs[0].Type;
        var resultType = numeric.Result.Type;

        if (numeric.Inputs.Length == 1)
        {
            var op0 = GetValue(numeric.Inputs[0]);
            if (op0.Kind == ConstantLatticeKind.Unreached)
                return;
            if (op0.Kind == ConstantLatticeKind.Constant)
            {
                Span<ulong> single = [op0.Bits];
                if (ConstantEvaluator.TryEvaluateNumeric(numeric.Operation, inputType, resultType, single) is { } folded)
                {
                    updateValue(numeric.Result, new(ConstantLatticeKind.Constant, resultType, folded));
                    return;
                }
            }
            updateValue(numeric.Result, new(ConstantLatticeKind.Overdefined, resultType, 0));
            return;
        }

        var left = GetValue(numeric.Inputs[0]);
        var right = GetValue(numeric.Inputs[1]);

        // Absorbing integer constants (x & 0 == 0, x | -1 == -1, x * 0 == 0) hold even when the other operand is Overdefined.
        if (inputType is IrType.Int32 or IrType.Int64 && (left.Kind != ConstantLatticeKind.Unreached && right.Kind != ConstantLatticeKind.Unreached))
        {
            var allOnes = inputType == IrType.Int32 ? uint.MaxValue : ulong.MaxValue;
            if (
                numeric.Operation is IrNumericOperation.And or IrNumericOperation.Multiply
                && ((left.IsConstant && left.Bits == 0) || (right.IsConstant && right.Bits == 0))
            )
            {
                updateValue(numeric.Result, new(ConstantLatticeKind.Constant, resultType, 0));
                return;
            }
            if (
                numeric.Operation == IrNumericOperation.Or
                && ((left.IsConstant && left.Bits == allOnes) || (right.IsConstant && right.Bits == allOnes))
            )
            {
                updateValue(numeric.Result, new(ConstantLatticeKind.Constant, resultType, allOnes));
                return;
            }
        }

        if (left.Kind == ConstantLatticeKind.Unreached || right.Kind == ConstantLatticeKind.Unreached)
            return;

        if (left.IsConstant && right.IsConstant)
        {
            Span<ulong> pair = [left.Bits, right.Bits];
            if (ConstantEvaluator.TryEvaluateNumeric(numeric.Operation, inputType, resultType, pair) is { } folded)
            {
                updateValue(numeric.Result, new(ConstantLatticeKind.Constant, resultType, folded));
                return;
            }
        }

        updateValue(numeric.Result, new(ConstantLatticeKind.Overdefined, resultType, 0));
    }

    private void EvaluateTerminator(IrBlock block, Action<CfgEdge> markEdgeExecutable)
    {
        var outgoing = _cfg.GetOutgoingEdges(block.Id);
        switch (block.Terminator)
        {
            case IrBranch:
                markEdgeExecutable(outgoing[0]);
                break;

            case IrConditionalBranch conditional:
                var cond = GetValue(conditional.Condition);
                if (cond.Kind == ConstantLatticeKind.Constant)
                {
                    markEdgeExecutable(outgoing[(uint)cond.Bits != 0 ? 0 : 1]);
                }
                else if (cond.Kind == ConstantLatticeKind.Overdefined)
                {
                    markEdgeExecutable(outgoing[0]);
                    markEdgeExecutable(outgoing[1]);
                }
                break;

            case IrSwitch sw:
                var selector = GetValue(sw.Selector);
                if (selector.Kind == ConstantLatticeKind.Constant)
                {
                    var idx = (uint)selector.Bits;
                    markEdgeExecutable(outgoing[idx < (uint)sw.Cases.Length ? (int)idx : sw.Cases.Length]);
                }
                else if (selector.Kind == ConstantLatticeKind.Overdefined)
                {
                    foreach (var edge in outgoing)
                        markEdgeExecutable(edge);
                }
                break;
        }
    }

    private static ConstantLatticeValue Meet(ConstantLatticeValue current, ConstantLatticeValue incoming)
    {
        if (incoming.Kind == ConstantLatticeKind.Unreached)
            return current;
        if (current.Kind == ConstantLatticeKind.Unreached)
            return incoming;
        if (current == incoming)
            return current;
        return new(ConstantLatticeKind.Overdefined, current.Type, 0);
    }
}
