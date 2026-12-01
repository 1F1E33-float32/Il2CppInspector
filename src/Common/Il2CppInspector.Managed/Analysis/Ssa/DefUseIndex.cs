using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Ssa;

/// <summary>Identifies how an <see cref="IrValue"/> is defined in a method body.</summary>
public enum ValueDefinitionKind
{
    /// <summary>Defined by an incoming function parameter on the entry block.</summary>
    EntryParameter,

    /// <summary>Defined by a control-flow join parameter on a basic block.</summary>
    BlockParameter,

    /// <summary>Defined as an output result of an instruction.</summary>
    Instruction,
}

/// <summary>Describes the unique definition site of an <see cref="IrValue"/>.</summary>
public readonly record struct ValueDefinition(IrValue Value, ValueDefinitionKind Kind, int BlockId, int InstructionIndex, IrInstruction Instruction);

/// <summary>Identifies where an <see cref="IrValue"/> is consumed.</summary>
public enum ValueUseKind
{
    /// <summary>Consumed by an instruction input operand.</summary>
    InstructionOperand,

    /// <summary>Consumed directly as a conditional branch condition or switch selector.</summary>
    TerminatorCondition,

    /// <summary>Passed along an outgoing control-flow edge to a successor block parameter.</summary>
    EdgeArgument,

    /// <summary>Returned from the method by an <see cref="IrReturn"/> terminator.</summary>
    ReturnValue,

    /// <summary>Thrown from the method by an <see cref="IrThrow"/> terminator.</summary>
    ThrownValue,
}

/// <summary>Describes a single use site of an <see cref="IrValue"/>.</summary>
public readonly record struct ValueUse(int BlockId, int InstructionIndex, ValueUseKind Kind, int EdgeOrdinal, int OperandIndex);

/// <summary>Dense O(1) definition-to-use and use-to-definition index over an <see cref="IrMethodBody"/>.</summary>
public sealed class DefUseIndex
{
    private readonly bool[] _defined;
    private readonly ValueDefinition[] _definitions;
    private readonly ImmutableArray<ValueUse>[] _uses;

    /// <summary>Builds a definition and use index for all blocks in the supplied method body.</summary>
    public DefUseIndex(IrMethodBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ValueCount = body.ValueCount;
        _defined = new bool[ValueCount];
        _definitions = new ValueDefinition[ValueCount];
        var useLists = new List<ValueUse>[ValueCount];

        var hasEntryBackEdge = false;
        if (!body.Blocks.IsEmpty)
        {
            var entryId = body.Blocks[0].Id;
            foreach (var block in body.Blocks)
            {
                if (IrSemantics.GetEdges(block.Terminator).Any(e => e.Target == entryId))
                {
                    hasEntryBackEdge = true;
                    break;
                }
            }
        }

        for (var blockIndex = 0; blockIndex < body.Blocks.Length; blockIndex++)
        {
            var block = body.Blocks[blockIndex];
            var paramKind = blockIndex == 0 && !hasEntryBackEdge ? ValueDefinitionKind.EntryParameter : ValueDefinitionKind.BlockParameter;
            for (var p = 0; p < block.Parameters.Length; p++)
            {
                var param = block.Parameters[p];
                RecordDefinition(new(param, paramKind, block.Id, -1, null));
            }

            for (var instIndex = 0; instIndex < block.Instructions.Length; instIndex++)
            {
                var instruction = block.Instructions[instIndex];
                var results = IrSemantics.GetResults(instruction);
                for (var r = 0; r < results.Length; r++)
                    RecordDefinition(new(results[r], ValueDefinitionKind.Instruction, block.Id, instIndex, instruction));

                var operands = IrSemantics.GetOperands(instruction);
                for (var op = 0; op < operands.Length; op++)
                    RecordUse(useLists, operands[op], new(block.Id, instIndex, ValueUseKind.InstructionOperand, -1, op));
            }

            var termIndex = block.Instructions.Length;
            RecordTerminatorDirectUses(useLists, block.Id, termIndex, block.Terminator);

            var edges = IrSemantics.GetEdges(block.Terminator);
            for (var edgeOrdinal = 0; edgeOrdinal < edges.Length; edgeOrdinal++)
            {
                var args = edges[edgeOrdinal].Arguments;
                for (var argIndex = 0; argIndex < args.Length; argIndex++)
                    RecordUse(useLists, args[argIndex], new(block.Id, termIndex, ValueUseKind.EdgeArgument, edgeOrdinal, argIndex));
            }
        }

        _uses = new ImmutableArray<ValueUse>[ValueCount];
        for (var i = 0; i < ValueCount; i++)
            _uses[i] = useLists[i] is { Count: > 0 } list ? [.. list] : [];
    }

    /// <summary>The size of the value ID space indexed by this instance.</summary>
    public int ValueCount { get; }

    /// <summary>Returns whether a value ID has a definition in the method body.</summary>
    public bool IsDefined(IrValue value) => (uint)value.Id < (uint)ValueCount && _defined[value.Id];

    /// <summary>Returns the definition record for a defined value.</summary>
    public ValueDefinition GetDefinition(IrValue value) =>
        IsDefined(value) ? _definitions[value.Id] : throw new ArgumentOutOfRangeException(nameof(value), $"Value {value.Id} is not defined.");

    /// <summary>Returns all recorded use sites of a value.</summary>
    public ImmutableArray<ValueUse> GetUses(IrValue value) => (uint)value.Id < (uint)ValueCount ? _uses[value.Id] : [];

    private void RecordTerminatorDirectUses(List<ValueUse>[] useLists, int blockId, int termIndex, IrTerminator terminator)
    {
        switch (terminator)
        {
            case IrConditionalBranch conditional:
                RecordUse(useLists, conditional.Condition, new(blockId, termIndex, ValueUseKind.TerminatorCondition, -1, 0));
                break;
            case IrSwitch sw:
                RecordUse(useLists, sw.Selector, new(blockId, termIndex, ValueUseKind.TerminatorCondition, -1, 0));
                break;
            case IrReturn ret:
                for (var i = 0; i < ret.Values.Length; i++)
                    RecordUse(useLists, ret.Values[i], new(blockId, termIndex, ValueUseKind.ReturnValue, -1, i));
                break;
            case IrThrow thr:
                RecordUse(useLists, thr.Exception, new(blockId, termIndex, ValueUseKind.ThrownValue, -1, 0));
                break;
            case IrUnresolvedTerminator unresolved:
                RecordTerminatorDirectUses(useLists, blockId, termIndex, unresolved.OriginalTerminator);
                break;
            default:
                var directOperands = IrSemantics.GetDirectTerminatorOperands(terminator);
                for (var i = 0; i < directOperands.Length; i++)
                    RecordUse(useLists, directOperands[i], new(blockId, termIndex, ValueUseKind.TerminatorCondition, -1, i));
                break;
        }
    }

    private void RecordDefinition(ValueDefinition definition)
    {
        var id = definition.Value.Id;
        if ((uint)id >= (uint)ValueCount)
            throw new InvalidDataException($"IR value {id} is outside [0, {ValueCount}).");
        _defined[id] = true;
        _definitions[id] = definition;
    }

    private void RecordUse(List<ValueUse>[] useLists, IrValue operand, ValueUse use)
    {
        if ((uint)operand.Id >= (uint)ValueCount)
            throw new InvalidDataException($"IR operand {operand.Id} is outside [0, {ValueCount}).");
        (useLists[operand.Id] ??= []).Add(use);
    }
}
