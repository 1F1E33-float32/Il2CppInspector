using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using TypeInfo = Il2CppInspector.Reflection.TypeInfo;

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
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        foreach (var block in body.Blocks)
        {
            if (block.Terminator is IrConditionalBranch matched)
            {
                if (
                    defs.GetDefinition(matched.Condition).Instruction
                        is not IrNumeric
                        {
                            Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual,
                            Inputs: [var left, var right]
                        } equality
                    || !TryMatchHierarchyLookup(
                        block,
                        equality,
                        left,
                        right,
                        out var targetType,
                        out var loaded,
                        out var record,
                        out var hierarchy,
                        out var targetDepth,
                        out var actualDepth,
                        out var klass,
                        out var instance,
                        out var guard,
                        out var bounds,
                        out var comparison,
                        out var sufficient,
                        out var tooShallow
                    )
                    || defs.GetUses(equality.Result) is not [{ Kind: ValueUseKind.TerminatorCondition, BlockId: var matchId }]
                    || matchId != block.Id
                )
                    continue;

                var different = equality.Operation == IrNumericOperation.Equal ? matched.WhenFalse : matched.WhenTrue;
                tooShallow = FollowConstantBranch(tooShallow);
                different = FollowConstantBranch(different);
                if (
                    tooShallow.Target != different.Target
                    || tooShallow.Arguments.Length != different.Arguments.Length
                    || !tooShallow.Arguments.Zip(different.Arguments, SameValue).All(static equal => equal)
                )
                    continue;

                var removed = CollectRemovableLookup(loaded, record, hierarchy, targetDepth, actualDepth, klass, comparison, equality, extra: null);
                if (removed is null)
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
                return ApplyRewrite(
                    body,
                    next,
                    klass,
                    guard.Id,
                    bounds.Address,
                    sufficient,
                    block.Id,
                    removed,
                    [
                        new IrTypeCheck(equality.Address, IrTypeCheckKind.IsInst, instance, targetType, tested),
                        new IrConstant(equality.Address, zero, 0),
                        replacement,
                    ]
                );
            }

            if (block.Terminator is IrBranch or IrReturn)
            {
                var eqCandidates = block
                    .Instructions.OfType<IrNumeric>()
                    .Where(static n => n.Operation is IrNumericOperation.Equal or IrNumericOperation.NotEqual && n.Inputs.Length == 2);
                foreach (var equality in eqCandidates)
                {
                    if (
                        !TryMatchHierarchyLookup(
                            block,
                            equality,
                            equality.Inputs[0],
                            equality.Inputs[1],
                            out var targetType,
                            out var loaded,
                            out var record,
                            out var hierarchy,
                            out var targetDepth,
                            out var actualDepth,
                            out var klass,
                            out var instance,
                            out var guard,
                            out var bounds,
                            out var comparison,
                            out var sufficient,
                            out var tooShallow
                        )
                    )
                        continue;

                    IrValue shallowValue;
                    IrValue deepValue;
                    tooShallow = FollowConstantBranch(tooShallow);
                    if (block.Terminator is IrBranch { Edge: var matchExit })
                    {
                        if (
                            tooShallow.Target != matchExit.Target
                            || tooShallow.Arguments.Length != matchExit.Arguments.Length
                            || tooShallow.Arguments.IsEmpty
                        )
                            continue;
                        var diffIdx = -1;
                        var multipleDiffs = false;
                        for (var i = 0; i < tooShallow.Arguments.Length; i++)
                        {
                            if (SameValue(tooShallow.Arguments[i], matchExit.Arguments[i]))
                                continue;
                            if (diffIdx >= 0)
                            {
                                multipleDiffs = true;
                                break;
                            }
                            diffIdx = i;
                        }
                        if (multipleDiffs || diffIdx < 0)
                            continue;
                        shallowValue = tooShallow.Arguments[diffIdx];
                        deepValue = matchExit.Arguments[diffIdx];
                    }
                    else if (
                        block.Terminator is IrReturn { Values: [var retDeep] }
                        && cfg.GetBlock(tooShallow.Target)
                            is { Parameters.IsEmpty: true, Terminator: IrReturn { Values: [var retShallow] } } shallowReturn
                        && shallowReturn.Instructions.All(static i => i is IrConstant)
                    )
                    {
                        shallowValue = retShallow;
                        deepValue = retDeep;
                    }
                    else
                        continue;

                    // Both the shallow path and a mismatching hierarchy entry must
                    // produce the same value. The match itself can select any SSA value.
                    var selected = defs.GetDefinition(deepValue).Instruction as IrSelect;
                    var equalOnMatch = equality.Operation == IrNumericOperation.Equal;
                    var asCast = false;
                    if (selected is not null)
                    {
                        var mismatch = equalOnMatch ? selected.WhenFalse : selected.WhenTrue;
                        var match = equalOnMatch ? selected.WhenTrue : selected.WhenFalse;
                        if (selected.Condition != equality.Result || defs.GetUses(selected.Result).Length != 1 || !SameValue(mismatch, shallowValue))
                            continue;
                        asCast = match == instance && constants.TryGetValue(shallowValue.Id, out var nullBits) && nullBits == 0;
                    }
                    else if (
                        deepValue != equality.Result
                        || !constants.TryGetValue(shallowValue.Id, out var fallback)
                        || fallback != (equalOnMatch ? 0UL : 1UL)
                    )
                        continue;

                    if (defs.GetUses(equality.Result).Length != 1)
                        continue;
                    var remove = CollectRemovableLookup(loaded, record, hierarchy, targetDepth, actualDepth, klass, comparison, equality, selected);
                    if (remove is null)
                        continue;
                    var next = body.ValueCount;
                    var tested = asCast ? selected.Result : new IrValue(next++, instance.Type);
                    var injected = new List<IrInstruction>
                    {
                        new IrTypeCheck(equality.Address, IrTypeCheckKind.IsInst, instance, targetType, tested),
                    };
                    if (!asCast)
                    {
                        var zero = new IrValue(next++, instance.Type);
                        injected.Add(new IrConstant(equality.Address, zero, 0));
                        injected.Add(
                            new IrNumeric(
                                equality.Address,
                                equalOnMatch ? IrNumericOperation.NotEqual : IrNumericOperation.Equal,
                                [tested, zero],
                                equality.Result
                            )
                        );
                        if (selected is not null)
                            injected.Add(selected);
                    }
                    return ApplyRewrite(body, next, klass, guard.Id, bounds.Address, sufficient, block.Id, remove, [.. injected]);
                }
            }
        }
        // Recover explicit guards before queries whose bound is supplied by the
        // static type, so their depth loads do not become orphaned runtime reads.
        foreach (var block in body.Blocks)
        {
            foreach (var equality in block.Instructions.OfType<IrNumeric>())
            {
                if (
                    equality is not { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var left, var right] }
                    || !TryMatchHierarchyEntry(
                        left,
                        right,
                        out var targetType,
                        out var loaded,
                        out var record,
                        out var hierarchy,
                        out var targetDepth,
                        out var klass,
                        out var instance
                    )
                    || ClassDepth(targetType) is not { } required
                    || ClassDepth(types[instance.Id].Type) is not { } guaranteed
                    || guaranteed < required
                )
                    continue;
                // IL2CPP class ancestry fixes a minimum hierarchy length even when
                // LLVM removes the depth guard. Preserve the header's null trap.
                var removed = CollectRemovableLookup(loaded, record, hierarchy, targetDepth, default, klass, null, equality, null);
                if (removed is null)
                    continue;
                var next = body.ValueCount;
                var tested = new IrValue(next++, instance.Type);
                var zero = new IrValue(next++, instance.Type);
                return ApplyRewrite(
                    body,
                    next,
                    klass,
                    -1,
                    0,
                    default,
                    block.Id,
                    removed,
                    [
                        new IrTypeCheck(equality.Address, IrTypeCheckKind.IsInst, instance, targetType, tested),
                        new IrConstant(equality.Address, zero, 0),
                        new IrNumeric(
                            equality.Address,
                            equality.Operation == IrNumericOperation.Equal ? IrNumericOperation.NotEqual : IrNumericOperation.Equal,
                            [tested, zero],
                            equality.Result
                        ),
                    ],
                    equality
                );
            }
        }
        return body;

        bool SameValue(IrValue left, IrValue right) =>
            left == right
            || left.Type == right.Type && constants.TryGetValue(left.Id, out var a) && constants.TryGetValue(right.Id, out var b) && a == b;

        IrEdge FollowConstantBranch(IrEdge edge)
        {
            // LLVM may materialize the fallback in its own block before the join.
            // Its constants can be compared by value without executing that block.
            var target = cfg.GetBlock(edge.Target);
            return target.Parameters.IsEmpty && target.Terminator is IrBranch branch && target.Instructions.All(static i => i is IrConstant)
                ? branch.Edge
                : edge;
        }

        bool TryMatchHierarchyLookup(
            IrBlock block,
            IrNumeric equality,
            IrValue left,
            IrValue right,
            out TypeInfo targetType,
            out IrValue loaded,
            out IrValue record,
            out IrValue hierarchy,
            out IrValue targetDepth,
            out IrValue actualDepth,
            out IrValue klass,
            out IrValue instance,
            out IrBlock guard,
            out IrConditionalBranch bounds,
            out IrNumeric comparison,
            out IrEdge sufficient,
            out IrEdge tooShallow
        )
        {
            targetType = null;
            loaded = record = hierarchy = targetDepth = actualDepth = klass = instance = default;
            guard = null;
            bounds = null;
            comparison = null;
            sufficient = tooShallow = default;

            if (
                !TryMatchHierarchyEntry(left, right, out targetType, out loaded, out record, out hierarchy, out targetDepth, out klass, out instance)
                || cfg.GetIncomingEdges(block.Id) is not [var incoming]
            )
                return false;

            guard = cfg.GetBlock(incoming.SourceBlockId);
            if (
                guard.Terminator is not IrConditionalBranch guardBounds
                || defs.GetDefinition(guardBounds.Condition).Instruction is not IrNumeric { Inputs: [var a, var b] } guardComp
            )
                return false;
            bounds = guardBounds;
            comparison = guardComp;

            actualDepth =
                a == targetDepth ? b
                : b == targetDepth ? a
                : default;
            if (actualDepth == default || !Load(actualDepth, fields.Depth, 1, out var depthClass) || depthClass != klass)
                return false;

            var sufficientWhenTrue = comparison.Operation switch
            {
                IrNumericOperation.LessOrEqualUnsigned when a == targetDepth => true,
                IrNumericOperation.GreaterOrEqualUnsigned when b == targetDepth => true,
                IrNumericOperation.GreaterUnsigned when a == targetDepth => false,
                IrNumericOperation.LessUnsigned when b == targetDepth => false,
                _ => (bool?)null,
            };
            if (sufficientWhenTrue is not { } takeTrue)
                return false;
            if (defs.GetUses(comparison.Result) is not [{ Kind: ValueUseKind.TerminatorCondition, BlockId: var guardId }] || guardId != guard.Id)
                return false;

            sufficient = takeTrue ? bounds.WhenTrue : bounds.WhenFalse;
            tooShallow = takeTrue ? bounds.WhenFalse : bounds.WhenTrue;
            return sufficient.Target == block.Id;
        }

        bool TryMatchHierarchyEntry(
            IrValue left,
            IrValue right,
            out TypeInfo targetType,
            out IrValue loaded,
            out IrValue record,
            out IrValue hierarchy,
            out IrValue targetDepth,
            out IrValue klass,
            out IrValue instance
        )
        {
            targetType = null;
            loaded = record = hierarchy = targetDepth = klass = instance = default;
            var target = left;
            loaded = right;
            if (types[target.Id].Kind != ManagedValueKind.ClassPointer)
                (target, loaded) = (loaded, target);
            if (
                types[target.Id]
                    is not {
                        Kind: ManagedValueKind.ClassPointer,
                        IsExactClassPointer: true,
                        Type: { IsValueType: false, IsInterface: false, IsArray: false, IsGenericParameter: false } resolvedTarget
                    }
                || !Load(loaded, 0, layout.PointerSize, out record)
            )
                return false;
            targetType = resolvedTarget;

            var address = AddressAnalysis.DecomposePointer(record, defs);
            if (
                address.Base is not { } hBase
                || address.Index is not { } tDepth
                || address.Scale != layout.PointerSize
                || address.Offset != -layout.PointerSize
                || !Load(tDepth, fields.Depth, 1, out var depthTarget)
                || depthTarget != target
                || !Load(hBase, fields.Hierarchy, layout.PointerSize, out klass)
                || !Load(klass, 0, layout.PointerSize, out instance)
                || types[instance.Id].Kind != ManagedValueKind.ObjectReference
            )
                return false;
            hierarchy = hBase;
            targetDepth = tDepth;

            return true;
        }

        static int? ClassDepth(TypeInfo type)
        {
            var depth = 0;
            while (type is { IsInterface: false, IsArray: false, IsGenericParameter: false, IsValueType: false } && depth < 255)
            {
                depth++;
                if (type.FullName == "System.Object")
                    return depth;
                type = type.BaseType;
            }
            return null;
        }

        HashSet<IrInstruction> CollectRemovableLookup(
            IrValue loaded,
            IrValue record,
            IrValue hierarchy,
            IrValue targetDepth,
            IrValue actualDepth,
            IrValue klass,
            IrNumeric comparison,
            IrNumeric equality,
            IrInstruction extra
        )
        {
            var removed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
            foreach (var value in new[] { loaded, hierarchy, targetDepth, klass })
                removed.Add(defs.GetDefinition(value).Instruction);
            if (comparison is not null)
            {
                removed.Add(defs.GetDefinition(actualDepth).Instruction);
                removed.Add(comparison);
            }
            removed.Add(equality);
            if (extra is not null)
                removed.Add(extra);
            AddAddress(record);
            var lookupBlock = cfg.GetBlock(defs.GetDefinition(loaded).BlockId);
            // The former bounds-success block is now unconditional. It may contain
            // only the checked lookup and nontrapping address calculations.
            if (
                comparison is not null
                && lookupBlock.Instructions.Any(i => !removed.Contains(i) && (IrSemantics.HasSideEffects(i) || IrSemantics.MayTrap(i)))
            )
                return null;
            bool restored;
            do
            {
                restored = false;
                foreach (var candidate in removed.ToArray())
                {
                    if (candidate == comparison || candidate == equality || candidate == extra)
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
            return removed.Contains(defs.GetDefinition(loaded).Instruction) ? removed : null;

            void AddAddress(IrValue value)
            {
                if (defs.GetDefinition(value).Instruction is not IrNumeric numeric || IrSemantics.MayTrap(numeric) || !removed.Add(numeric))
                    return;
                foreach (var operand in numeric.Inputs)
                    AddAddress(operand);
            }
        }

        IrMethodBody ApplyRewrite(
            IrMethodBody currentBody,
            int nextValueCount,
            IrValue classPointer,
            int guardId,
            ulong guardAddress,
            IrEdge sufficientEdge,
            int matchBlockId,
            HashSet<IrInstruction> removed,
            IrInstruction[] injected,
            IrInstruction insertionPoint = null
        )
        {
            var header = (IrLoad)defs.GetDefinition(classPointer).Instruction;
            var checkReceiver = removed.Contains(header) && !NonNullAt(header.Pointer, classPointer);
            var nextBlock = currentBody.Blocks.Max(static b => b.Id) + 1;
            var blocks = ImmutableArray.CreateBuilder<IrBlock>();
            foreach (var block in currentBody.Blocks)
            {
                var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                var id = block.Id;
                var parameters = block.Parameters;
                foreach (var instruction in block.Instructions)
                {
                    if (checkReceiver && ReferenceEquals(instruction, header))
                    {
                        // isinst accepts null. Keep the object-header dereference's
                        // null exception at its original position, before later effects.
                        var continuation = nextBlock++;
                        var failure = nextBlock++;
                        blocks.Add(
                            new(
                                id,
                                parameters,
                                instructions.ToImmutable(),
                                new IrConditionalBranch(header.Address, header.Pointer, new(continuation, []), new(failure, []))
                            )
                        );
                        blocks.Add(new(failure, [], [], new IrThrowRuntimeException(header.Address, RuntimeExceptionKind.NullReference)));
                        id = continuation;
                        parameters = [];
                        instructions.Clear();
                    }
                    if (ReferenceEquals(instruction, insertionPoint))
                        instructions.AddRange(injected);
                    if (!removed.Contains(instruction))
                        instructions.Add(instruction);
                }
                if (block.Id == matchBlockId && insertionPoint is null)
                    instructions.AddRange(injected);
                blocks.Add(
                    new(
                        id,
                        parameters,
                        instructions.ToImmutable(),
                        block.Id == guardId ? new IrBranch(guardAddress, sufficientEdge) : block.Terminator
                    )
                );
            }
            var rewritten = currentBody with { ValueCount = nextValueCount, Blocks = blocks.ToImmutable() };
            return RecoveryFinalizer.SimplifyGraph(rewritten);
        }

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

        bool NonNullAt(IrValue instance, IrValue classPointer)
        {
            var header = defs.GetDefinition(classPointer);
            if (defs.GetDefinition(instance).Instruction is IrNewObject or IrNewArray or IrStringLiteral)
                return true;
            // A completed dereference on every path to the header load also proves
            // non-null. Retain that original operation and its exception position.
            foreach (var use in defs.GetUses(instance))
            {
                if (
                    use.Kind != ValueUseKind.InstructionOperand
                    || !dominators.DominatesInstruction(use.BlockId, use.InstructionIndex, header.BlockId, header.InstructionIndex)
                )
                    continue;
                var instruction = cfg.GetBlock(use.BlockId).Instructions[use.InstructionIndex];
                if (
                    instruction is IrFieldLoad field && field.Instance == instance
                    || instruction is IrFieldStore store && store.Instance == instance
                    || instruction is IrArrayLength length && length.Array == instance
                    || instruction is IrManagedCall { DispatchKind: IrManagedCallKind.Virtual or IrManagedCallKind.Interface } call
                        && call.Receiver == instance
                )
                    return true;
            }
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
                    && dominators.Dominates(edge.Target, header.BlockId)
                )
                    return true;
            }
            return false;
        }
    }
}
