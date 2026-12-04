using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class GuardAndHelperRewriter
{
    internal static IrMethodBody RefineCastAliases(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var definitions = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var uses = new DefUseIndex(body);
        foreach (var block in body.Blocks)
        foreach (var select in block.Instructions.OfType<IrSelect>())
        {
            if (
                definitions.GetValueOrDefault(select.Condition.Id)
                    is not IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var left, var right] } comparison
                || !(
                    TryMatchExactTypeEquality(left, right, definitions, out var instance, out var target)
                    || TryMatchExactTypeEquality(right, left, definitions, out instance, out target)
                )
                || target.IsValueType
                || target.IsGenericParameter
            )
                continue;
            var success = comparison.Operation == IrNumericOperation.Equal ? select.WhenTrue : select.WhenFalse;
            var failure = comparison.Operation == IrNumericOperation.Equal ? select.WhenFalse : select.WhenTrue;
            if (
                success != instance
                || !(constants.TryGetValue(failure.Id, out var zero) && zero == 0 || definitions.GetValueOrDefault(failure.Id) is IrNullConstant)
                || !NeedsRefinement(select.Result)
            )
                continue;
            // Preserve exact-type equality: isinst alone would also accept derived
            // objects. The select already produces either this type or null.
            var typed = new IrValue(body.ValueCount, select.Result.Type);
            IrValue Map(IrValue value) => value == select.Result ? typed : value;
            return body with
            {
                ValueCount = body.ValueCount + 1,
                Blocks =
                [
                    .. body.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b.Instructions.SelectMany(i =>
                                    i == select
                                        ? new IrInstruction[]
                                        {
                                            i,
                                            new IrTypeCheck(i.Address, IrTypeCheckKind.CastClass, select.Result, target, typed),
                                        }
                                        : [IrSemantics.RewriteOperands(i, Map)]
                                ),
                            ],
                            Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                        }
                    ),
                ],
            };
        }
        ControlFlowGraph cfg = null;
        DominatorTree dominators = null;
        foreach (var checkedBlock in body.Blocks)
        foreach (var check in checkedBlock.Instructions.OfType<IrTypeCheck>())
        {
            if (
                check.Kind != IrTypeCheckKind.CastClass
                || check.TargetType.IsValueType
                || check.TargetType.IsGenericParameter
                || GetType(types, check.Object) is not { Kind: ManagedValueKind.ObjectReference, Type: { } source }
                || source == check.TargetType
                || !ManagedValueType.IsAssignableToClassOrInterface(check.TargetType, source)
                || !NeedsRefinement(check.Object)
            )
                continue;
            cfg ??= new ControlFlowGraph(body);
            dominators ??= DominatorTree.Compute(cfg);
            var uncheckedBlocks = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(uses.GetDefinition(check.Object).BlockId);
            while (pending.TryPop(out var id))
            {
                if (!uncheckedBlocks.Add(id) || id == checkedBlock.Id)
                    continue;
                var current = cfg.GetBlock(id);
                if (current.Terminator is IrConditionalBranch branch)
                {
                    var (value, nullWhenTrue) = MatchZeroComparison(branch.Condition, definitions, constants);
                    if (value != check.Object || !nullWhenTrue)
                        pending.Push(branch.WhenTrue.Target);
                    if (value != check.Object || nullWhenTrue)
                        pending.Push(branch.WhenFalse.Target);
                }
                else
                    foreach (var edge in cfg.GetOutgoingEdges(id))
                        pending.Push(edge.TargetBlockId);
            }
            var next = body.ValueCount;
            var changed = false;
            var blocks = body.Blocks.ToBuilder();
            for (var b = 0; b < blocks.Count; b++)
            {
                var current = blocks[b];
                if (!cfg.IsReachable(current.Id) || current.Id != checkedBlock.Id && uncheckedBlocks.Contains(current.Id))
                    continue;
                var reuse = current.Id == checkedBlock.Id || dominators.StrictlyDominates(checkedBlock.Id, current.Id);
                var typed = reuse ? check.Result : new IrValue(next, check.Object.Type);
                var instructions = current.Instructions.ToBuilder();
                var replaced = false;
                for (var i = 0; i < instructions.Count; i++)
                {
                    if (current.Id == checkedBlock.Id && i <= current.Instructions.IndexOf(check))
                        continue;
                    if (!IsRefinable(instructions[i]) || !IrSemantics.GetOperands(instructions[i]).Contains(check.Object))
                        continue;
                    instructions[i] = IrSemantics.RewriteOperands(instructions[i], v => v == check.Object ? typed : v);
                    replaced = true;
                }
                if (!replaced)
                    continue;
                if (!reuse)
                {
                    next++;
                    instructions.Insert(0, new IrTypeCheck(check.Address, IrTypeCheckKind.CastClass, check.Object, check.TargetType, typed));
                }
                blocks[b] = current with { Instructions = instructions.ToImmutable() };
                changed = true;
            }
            if (changed)
                return body with { Blocks = blocks.ToImmutable(), ValueCount = next };
        }
        return body;

        bool NeedsRefinement(IrValue value) =>
            uses.GetUses(value)
                .Any(use =>
                    use.Kind == ValueUseKind.InstructionOperand
                    && IsRefinable(body.Blocks.First(b => b.Id == use.BlockId).Instructions[use.InstructionIndex])
                );
        static bool IsRefinable(IrInstruction instruction) => instruction is IrLoad or IrStore or IrDirectCall or IrIndirectCall or IrNumeric;
    }
}
