using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static class ClassHierarchyRecoverer
{
    public static IrMethodBody Rewrite(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
    {
        var fields = layout.ClassHierarchyLayout;
        if (fields.Depth < 0 || fields.Hierarchy < 0)
            return body;
        var cfg = new ControlFlowGraph(body);
        var dominators = DominatorTree.Compute(cfg);
        var defs = new DefUseIndex(body);
        foreach (var block in body.Blocks)
        {
            if (
                block.Terminator is not IrConditionalBranch matched
                || defs.GetDefinition(matched.Condition).Instruction
                    is not IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var left, var right] } equality
            )
                continue;
            var target = left;
            var loaded = right;
            if (types[target.Id].Kind != ManagedValueKind.ClassPointer)
                (target, loaded) = (loaded, target);
            if (
                types[target.Id]
                    is not {
                        Kind: ManagedValueKind.ClassPointer,
                        IsExactClassPointer: true,
                        Type: { IsValueType: false, IsInterface: false, IsArray: false, IsGenericParameter: false } targetType
                    }
                || !Load(loaded, 0, layout.PointerSize, out var record)
            )
                continue;
            var address = AddressAnalysis.DecomposePointer(record, defs);
            if (
                address.Base is not { } hierarchy
                || address.Index is not { } targetDepth
                || address.Scale != layout.PointerSize
                || address.Offset != -layout.PointerSize
                || !Load(targetDepth, fields.Depth, 1, out var depthTarget)
                || depthTarget != target
                || !Load(hierarchy, fields.Hierarchy, layout.PointerSize, out var klass)
                || !Load(klass, 0, layout.PointerSize, out var instance)
                || types[instance.Id].Kind != ManagedValueKind.ObjectReference
                || cfg.GetIncomingEdges(block.Id) is not [var incoming]
            )
                continue;
            var guard = cfg.GetBlock(incoming.SourceBlockId);
            if (
                guard.Terminator is not IrConditionalBranch bounds
                || defs.GetDefinition(bounds.Condition).Instruction is not IrNumeric { Inputs: [var a, var b] } comparison
            )
                continue;
            var actualDepth =
                a == targetDepth ? b
                : b == targetDepth ? a
                : default;
            if (actualDepth == default || !Load(actualDepth, fields.Depth, 1, out var depthClass) || depthClass != klass)
                continue;
            var sufficientWhenTrue = comparison.Operation switch
            {
                IrNumericOperation.LessOrEqualUnsigned when a == targetDepth => true,
                IrNumericOperation.GreaterOrEqualUnsigned when b == targetDepth => true,
                IrNumericOperation.GreaterUnsigned when a == targetDepth => false,
                IrNumericOperation.LessUnsigned when b == targetDepth => false,
                _ => (bool?)null,
            };
            if (sufficientWhenTrue is not { } takeTrue)
                continue;
            if (
                defs.GetUses(comparison.Result) is not [{ Kind: ValueUseKind.TerminatorCondition, BlockId: var guardId }]
                || guardId != guard.Id
                || defs.GetUses(equality.Result) is not [{ Kind: ValueUseKind.TerminatorCondition, BlockId: var matchId }]
                || matchId != block.Id
            )
                continue;
            var sufficient = takeTrue ? bounds.WhenTrue : bounds.WhenFalse;
            var tooShallow = takeTrue ? bounds.WhenFalse : bounds.WhenTrue;
            var different = equality.Operation == IrNumericOperation.Equal ? matched.WhenFalse : matched.WhenTrue;
            if (
                sufficient.Target != block.Id
                || tooShallow.Target != different.Target
                || !tooShallow.Arguments.SequenceEqual(different.Arguments)
                || !NonNullAt(instance, guard.Id)
            )
                continue;

            var removed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
            foreach (var value in new[] { loaded, hierarchy, targetDepth, actualDepth, klass })
                removed.Add(defs.GetDefinition(value).Instruction);
            removed.Add(comparison);
            removed.Add(equality);
            AddAddress(record);
            // The former bounds-success block is now unconditional. It may contain
            // only the checked lookup and nontrapping address calculations.
            if (block.Instructions.Any(i => !removed.Contains(i) && (IrSemantics.HasSideEffects(i) || IrSemantics.MayTrap(i))))
                continue;
            bool restored;
            do
            {
                restored = false;
                foreach (var candidate in removed.ToArray())
                {
                    if (candidate == comparison || candidate == equality)
                        continue;
                    if (
                        IrSemantics
                            .GetResults(candidate)
                            .Any(value =>
                                defs.GetUses(value)
                                    .Any(use =>
                                        use.Kind != ValueUseKind.InstructionOperand
                                        || !removed.Contains(cfg.GetBlock(use.BlockId).Instructions[use.InstructionIndex])
                                    )
                            )
                    )
                    {
                        removed.Remove(candidate);
                        restored = true;
                    }
                }
            } while (restored);
            if (!removed.Contains(defs.GetDefinition(loaded).Instruction))
                continue;
            var next = body.ValueCount;
            var tested = new IrValue(next++, instance.Type);
            var zero = new IrValue(next++, instance.Type);
            var replacement = new IrNumeric(
                equality.Address,
                equality.Operation == IrNumericOperation.Equal ? IrNumericOperation.NotEqual : IrNumericOperation.Equal,
                [tested, zero],
                equality.Result
            );
            var rewritten = body with
            {
                ValueCount = next,
                Blocks =
                [
                    .. body.Blocks.Select(bk =>
                        bk with
                        {
                            Instructions =
                            [
                                .. bk.Instructions.Where(i => !removed.Contains(i)),
                                .. bk.Id == block.Id
                                    ? new IrInstruction[]
                                    {
                                        new IrTypeCheck(equality.Address, IrTypeCheckKind.IsInst, instance, targetType, tested),
                                        new IrConstant(equality.Address, zero, 0),
                                        replacement,
                                    }
                                    : [],
                            ],
                            Terminator = bk.Id == guard.Id ? new IrBranch(bounds.Address, sufficient) : bk.Terminator,
                        }
                    ),
                ],
            };
            return RecoveryFinalizer.SimplifyGraph(rewritten);

            void AddAddress(IrValue value)
            {
                if (defs.GetDefinition(value).Instruction is not IrNumeric numeric || IrSemantics.MayTrap(numeric) || !removed.Add(numeric))
                    return;
                foreach (var operand in numeric.Inputs)
                    AddAddress(operand);
            }
        }
        return body;

        bool Load(IrValue value, int offset, int width, out IrValue pointer)
        {
            pointer = default;
            if (
                defs.GetDefinition(value).Instruction is not IrLoad { Access.MemoryIndex: 0 } load
                || load.Access.Offset != offset
                || load.Access.Width != width
                || load.Access.SignExtend
            )
                return false;
            pointer = load.Pointer;
            return true;
        }

        bool NonNullAt(IrValue instance, int blockId)
        {
            foreach (var candidate in body.Blocks)
            {
                if (candidate.Terminator is not IrConditionalBranch branch)
                    continue;
                var edge = branch.WhenTrue;
                var condition = branch.Condition;
                if (defs.GetDefinition(condition).Instruction is IrNumeric { Operation: IrNumericOperation.EqualZero, Inputs: [var operand] })
                {
                    condition = operand;
                    edge = branch.WhenFalse;
                }
                if (
                    condition == instance
                    && edge.Target != cfg.EntryBlock.Id
                    && cfg.GetIncomingEdges(edge.Target).Length == 1
                    && dominators.Dominates(edge.Target, blockId)
                )
                    return true;
            }
            return false;
        }
    }
}
