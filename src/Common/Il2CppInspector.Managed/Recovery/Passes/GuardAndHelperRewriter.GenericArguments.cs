using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Simplification;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class GuardAndHelperRewriter
{
    private static IrMethodBody RecoverGenericArgumentCopies(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
    {
        var definitions = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var uses = new DefUseIndex(body);
        var cfg = new ControlFlowGraph(body);
        foreach (var block in body.Blocks)
        {
            if (
                block.Terminator is not IrConditionalBranch branch
                || !TryMatchClassValueTypeTest(branch.Condition, definitions, constants, uses, layout, types, out var type, out var whenTrue)
                || !type.IsGenericParameter
            )
                continue;
            var valueBlock = cfg.GetBlock((whenTrue ? branch.WhenTrue : branch.WhenFalse).Target);
            var referenceBlock = cfg.GetBlock((whenTrue ? branch.WhenFalse : branch.WhenTrue).Target);
            if (
                valueBlock.Instructions is not [var copiedRead, IrSlotStore copied]
                || copied.SlotType != type
                || !(
                    copiedRead is IrIndirectLoad typedRead && typedRead.ValueType == type
                    || copiedRead is IrSlotLoad typedSlot && typedSlot.SlotType == type
                )
                || !IrSemantics.GetResults(copiedRead).SequenceEqual([copied.Value])
                || referenceBlock.Instructions is not [IrSlotLoad reference]
                || reference.SlotType != type
                || valueBlock.Terminator is not IrBranch valueExit
                || referenceBlock.Terminator is not IrBranch referenceExit
                || valueExit.Edge.Target != referenceExit.Edge.Target
                || !valueBlock.Parameters.IsEmpty
                || !referenceBlock.Parameters.IsEmpty
                || cfg.GetIncomingEdges(valueBlock.Id) is not [{ SourceBlockId: var valuePredecessor }]
                || cfg.GetIncomingEdges(referenceBlock.Id) is not [{ SourceBlockId: var referencePredecessor }]
                || valuePredecessor != block.Id
                || referencePredecessor != block.Id
            )
                continue;
            var position = referenceExit.Edge.Arguments.IndexOf(reference.Result);
            if (
                position < 0
                || !valueExit.Edge.Arguments.Where((_, i) => i != position).SequenceEqual(referenceExit.Edge.Arguments.Where((_, i) => i != position))
                || definitions.GetValueOrDefault(valueExit.Edge.Arguments[position].Id) is not IrSlotAddress destination
                || destination.SlotIndex != copied.SlotIndex
                || destination.SlotType != type
                || uses.GetDefinition(destination.Result).BlockId != block.Id
                || uses.GetUses(destination.Result) is not [{ Kind: ValueUseKind.EdgeArgument, BlockId: var addressUse }]
                || addressUse != valueBlock.Id
                || body.Blocks.SelectMany(static b => b.Instructions)
                    .Any(i =>
                        i is IrSlotLoad l && l.SlotIndex == copied.SlotIndex
                        || i is IrSlotStore s && s.SlotIndex == copied.SlotIndex && !ReferenceEquals(s, copied)
                        || i is IrSlotAddress a && a.SlotIndex == copied.SlotIndex && !ReferenceEquals(a, destination)
                    )
            )
                continue;
            var join = cfg.GetBlock(valueExit.Edge.Target);
            var parameter = join.Parameters[position];
            if (
                uses.GetUses(parameter)
                    .Any(u =>
                        u.Kind != ValueUseKind.InstructionOperand
                        || cfg.GetBlock(u.BlockId).Instructions[u.InstructionIndex] is not IrIndirectLoad load
                        || load.AddressOperand != parameter
                        || load.ValueType != type
                    )
            )
                continue;
            IrValue? snapshot = null;
            for (var index = block.Instructions.Length - 1; index >= 0; index--)
            {
                if (block.Instructions[index] is not IrSlotStore stored || stored.SlotIndex != reference.SlotIndex)
                    continue;
                if (stored.SlotType == type && SameSnapshot(stored, copiedRead, block))
                    snapshot = stored.Value;
                break;
            }
            if (snapshot is not { } value)
                continue;
            // VariableSizedAnyForArgPassing copies value types but reloads the
            // reference snapshot. When both denote the same unchanged T, one
            // private typed temporary represents the entire ABI diamond.
            return CfgSimplifier.Simplify(
                body with
                {
                    Blocks = body.Blocks.Replace(
                        block,
                        block with
                        {
                            Instructions = block.Instructions.Add(copied with { Value = value }),
                            Terminator = new IrBranch(branch.Address, valueExit.Edge),
                        }
                    ),
                }
            );
        }
        return body;

        bool SameSnapshot(IrSlotStore snapshot, IrInstruction copiedRead, IrBlock block)
        {
            var producer = uses.GetDefinition(snapshot.Value);
            if (producer.BlockId != block.Id || producer.Kind != ValueDefinitionKind.Instruction)
                return false;
            int? sourceSlot = null;
            switch (copiedRead)
            {
                case IrIndirectLoad read
                    when producer.Instruction is IrIndirectLoad original
                        && read.AddressOperand == original.AddressOperand
                        && read.ValueType == original.ValueType:
                    if (GetType(types, read.AddressOperand) is { Kind: ManagedValueKind.StackSlotAddress, Index: var slot })
                        sourceSlot = slot;
                    else if (uses.GetDefinition(read.AddressOperand).Kind != ValueDefinitionKind.EntryParameter)
                        return false;
                    break;
                case IrSlotLoad read
                    when producer.Instruction is IrSlotLoad original && read.SlotIndex == original.SlotIndex && read.SlotType == original.SlotType:
                    sourceSlot = read.SlotIndex;
                    break;
                default:
                    return false;
            }
            foreach (var instruction in block.Instructions.AsSpan()[(producer.InstructionIndex + 1)..])
            {
                if (
                    instruction is IrSlotStore store
                    && store.SlotIndex != sourceSlot
                    && (store.SlotIndex != snapshot.SlotIndex || ReferenceEquals(store, snapshot))
                )
                    continue;
                if (
                    instruction is IrInitValue init
                    && GetType(types, init.TargetAddress) is { Kind: ManagedValueKind.StackSlotAddress, Index: var slot }
                    && slot != sourceSlot
                    && slot != snapshot.SlotIndex
                )
                    continue;
                if (IrSemantics.HasSideEffects(instruction))
                    return false;
            }
            return true;
        }
    }

    internal static IrMethodBody RecoverGenericArgumentAddresses(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        AbiMethodSignature signature
    )
    {
        if (
            signature is null
            || layout.ClassValueTypeFlagOffset < 0
            || frontend.StackPointerGlobalIndex is not { } stackGlobal
            || !signature.Parameters.Any(static p =>
                p is { Role: AbiParameterRole.Parameter, PassedByAddress: true, ManagedType.IsGenericParameter: true }
            )
        )
            return body;
        var definitions = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var uses = new DefUseIndex(body);
        var replacements = new Dictionary<int, IrValue>();
        ControlFlowGraph cfg = null;
        HashSet<int> frameValues = null;
        foreach (var block in body.Blocks)
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                if (
                    block.Instructions[index] is not IrSelect select
                    || !TryMatchClassValueTypeTest(select.Condition, definitions, constants, uses, layout, types, out var type, out var whenTrue)
                )
                    continue;
                var argument = whenTrue ? select.WhenTrue : select.WhenFalse;
                var spilled = whenTrue ? select.WhenFalse : select.WhenTrue;
                var parameter = body.Blocks[0].Parameters.IndexOf(argument);
                if (
                    parameter < 0
                    || parameter >= signature.Parameters.Length
                    || signature.Parameters[parameter]
                        is not { Role: AbiParameterRole.Parameter, PassedByAddress: true, ManagedType: var parameterType }
                    || parameterType != type
                    || !type.IsGenericParameter
                )
                    continue;
                var location = AddressAnalysis.DecomposePointer(spilled, uses);
                if (
                    location is not { Base: { } root, Index: null, Offset: < 0 }
                    || definitions.GetValueOrDefault(root.Id) is not IrGlobalRead { Index: var global }
                    || global != stackGlobal
                )
                    continue;
                cfg ??= new ControlFlowGraph(body);
                var proven = new HashSet<int>();
                var pending = new HashSet<int>();
                if (ReachesSpill(block.Id, index))
                    replacements.Add(select.Result.Id, argument);

                bool ReachesSpill(int blockId, int end)
                {
                    if (proven.Contains(blockId))
                        return true;
                    if (!pending.Add(blockId))
                        return false;
                    var current = cfg.GetBlock(blockId);
                    for (var prior = end - 1; prior >= 0; prior--)
                    {
                        var instruction = current.Instructions[prior];
                        if (instruction is IrStore store)
                        {
                            var target = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, uses);
                            if (target.Base != root || target.Index is not null)
                                return false;
                            if (target.Offset + store.Access.Width <= location.Offset || target.Offset >= location.Offset + layout.PointerSize)
                                continue;
                            if (
                                store.Access.MemoryIndex != 0
                                || store.Access.Width != layout.PointerSize
                                || target.Offset != location.Offset
                                || store.Value != argument
                            )
                                return false;
                            pending.Remove(blockId);
                            proven.Add(blockId);
                            return true;
                        }
                        // Copying another argument into its segregated local cannot
                        // overwrite the original reference spill in the native frame.
                        if (instruction is IrSlotStore || instruction is IrGlobalWrite { Index: var stackIndex } && stackIndex == stackGlobal)
                            continue;
                        if (instruction is IrManagedCall && FrameRemainsPrivate(blockId, prior + 1, []))
                            continue;
                        if (
                            instruction switch
                            {
                                IrFieldStore write => OutsideFrame(write.Instance),
                                IrIndirectStore write => OutsideFrame(write.AddressOperand),
                                IrInitValue write => OutsideFrame(write.TargetAddress),
                                IrStaticFieldStore or IrArrayStore => true,
                                _ => false,
                            }
                        )
                            continue;
                        if (IrSemantics.HasSideEffects(instruction) && instruction is not IrLoad)
                            return false;
                    }
                    var predecessors = cfg.GetPredecessorIds(blockId);
                    if (predecessors.IsEmpty || predecessors.Any(id => !ReachesSpill(id, cfg.GetBlock(id).Instructions.Length)))
                        return false;
                    pending.Remove(blockId);
                    proven.Add(blockId);
                    return true;
                }
            }
        if (replacements.Count == 0)
            return body;
        // Emit.VariableSizedAnyForArgLoad selects a value-type address or the
        // address of a spilled reference. Both denote the same managed T slot.
        return body with
        {
            Blocks =
            [
                .. body.Blocks.Select(block =>
                    block with
                    {
                        Instructions =
                        [
                            .. block
                                .Instructions.Where(i => i is not IrSelect s || !replacements.ContainsKey(s.Result.Id))
                                .Select(i => IrSemantics.RewriteOperands(i, v => replacements.GetValueOrDefault(v.Id, v))),
                        ],
                        Terminator = IrSemantics.RewriteTerminator(block.Terminator, v => replacements.GetValueOrDefault(v.Id, v)),
                    }
                ),
            ],
        };

        bool FrameRemainsPrivate(int blockId, int end, HashSet<(int Block, int End)> visited)
        {
            if (frameValues is null)
            {
                frameValues = [.. definitions.Values.OfType<IrGlobalRead>().Where(r => r.Index == stackGlobal).Select(r => r.Result.Id)];
                bool changed;
                do
                {
                    changed = false;
                    foreach (var block in body.Blocks)
                    {
                        foreach (var instruction in block.Instructions)
                            if (instruction is IrNumeric or IrSelect && IrSemantics.GetOperands(instruction).Any(v => frameValues.Contains(v.Id)))
                                foreach (var result in IrSemantics.GetResults(instruction))
                                    changed |= frameValues.Add(result.Id);
                        foreach (var edge in cfg.GetOutgoingEdges(block.Id))
                        {
                            var parameters = cfg.GetBlock(edge.TargetBlockId).Parameters;
                            for (var i = 0; i < parameters.Length; i++)
                                if (frameValues.Contains(edge.Edge.Arguments[i].Id))
                                    changed |= frameValues.Add(parameters[i].Id);
                        }
                    }
                } while (changed);
            }
            if (!visited.Add((blockId, end)))
                return true;
            // A managed call cannot reach a private native frame through ordinary
            // object arguments. Check its entire prefix for address publication,
            // including spills before the saved argument and incoming CFG edges.
            foreach (var instruction in cfg.GetBlock(blockId).Instructions.AsSpan()[..end])
            {
                if (
                    instruction switch
                    {
                        IrDirectCall or IrIndirectCall => true,
                        IrNumeric or IrSelect or IrLoad => false,
                        IrGlobalWrite write when write.Index == stackGlobal => false,
                        IrStore store => frameValues.Contains(store.Value.Id),
                        _ => IrSemantics.GetOperands(instruction).Any(v => frameValues.Contains(v.Id)),
                    }
                )
                    return false;
            }
            return cfg.GetPredecessorIds(blockId).All(id => FrameRemainsPrivate(id, cfg.GetBlock(id).Instructions.Length, visited));
        }

        bool OutsideFrame(IrValue pointer)
        {
            // A constructor's caller-owned this and heap fields cannot alias its
            // private reference spills. Follow typed field addresses, never raw
            // pointer arithmetic or a join with an unproven native origin.
            while (definitions.GetValueOrDefault(pointer.Id) is IrFieldAddress field)
                pointer = field.Instance;
            if (GetType(types, pointer) is { Kind: ManagedValueKind.ObjectReference, Type.IsGenericParameter: false })
                return true;
            if (definitions.GetValueOrDefault(pointer.Id) is IrStaticFieldAddress or IrArrayElementAddress or IrUnbox)
                return true;
            var parameter = body.Blocks[0].Parameters.IndexOf(pointer);
            return parameter >= 0
                && parameter < signature.Parameters.Length
                && signature.Parameters[parameter] is { PassedByAddress: true, ManagedType.IsGenericParameter: false }
                && GetType(types, pointer).Kind is ManagedValueKind.ByRef or ManagedValueKind.Value;
        }
    }

    internal static bool TryMatchClassValueTypeTest(
        IrValue value,
        Dictionary<int, IrInstruction> definitions,
        Dictionary<int, ulong> constants,
        DefUseIndex uses,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        out TypeInfo type,
        out bool whenTrue,
        int depth = 0
    )
    {
        type = null;
        whenTrue = true;
        if (depth > 4 || definitions.GetValueOrDefault(value.Id) is not IrNumeric test)
            return false;
        if (test is { Operation: IrNumericOperation.EqualZero, Inputs: [var inner] })
        {
            var found = TryMatchClassValueTypeTest(inner, definitions, constants, uses, layout, types, out type, out whenTrue, depth + 1);
            whenTrue = !whenTrue;
            return found;
        }
        if (test.Inputs is not [var left, var right])
            return false;
        IrValue flags;
        ulong mask;
        if (test.Operation == IrNumericOperation.And)
        {
            if (constants.TryGetValue(right.Id, out mask))
                flags = left;
            else if (constants.TryGetValue(left.Id, out mask))
                flags = right;
            else
                return false;
        }
        else if (
            test.Operation is IrNumericOperation.LessSigned or IrNumericOperation.GreaterOrEqualSigned
            && constants.TryGetValue(right.Id, out var zero)
            && zero == 0
        )
        {
            flags = left;
            mask = 1UL << (IrSemantics.GetBitWidth(flags.Type) - 1);
            whenTrue = test.Operation == IrNumericOperation.LessSigned;
        }
        else
            return false;
        if (definitions.GetValueOrDefault(flags.Id) is not IrLoad { Access.MemoryIndex: 0 } load)
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, uses);
        var displacement = layout.ClassValueTypeFlagOffset - address.Offset;
        if (
            address is not { Base: { } klass, Index: null }
            || GetType(types, klass) is not { IsExactClassPointer: true, Type: var klassType }
            || displacement < 0
            || displacement >= load.Access.Width
        )
            return false;
        var expected = layout.ClassValueTypeFlagMask << ((int)displacement * 8);
        if (load.Access.SignExtend && expected == 1UL << (load.Access.Width * 8 - 1))
            expected = mask == 1UL << (IrSemantics.GetBitWidth(flags.Type) - 1) ? mask : expected;
        if (mask != expected)
            return false;
        type = klassType;
        return true;
    }
}
