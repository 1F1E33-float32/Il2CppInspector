using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    internal static IrMethodBody RecoverPinnableSpanReferences(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        MethodBase method
    )
    {
        var definitions = new DefUseIndex(body);
        ControlFlowGraph cfg = null;
        DominatorTree dominators = null;
        foreach (var block in body.Blocks)
        foreach (var candidate in block.Instructions)
        {
            var select = candidate as IrSelect;
            if (select is null)
            {
                if (candidate is not IrNumeric { Operation: IrNumericOperation.Add } sum)
                    continue;
                var sumAddress = AddressAnalysis.DecomposePointer(
                    sum.Result,
                    definitions,
                    isUnscaledIndex: (root, index) =>
                        Field(root, out _, out var a) && a[^1].Name == "_pinnable" && OffsetField(index, out _, out _, out _, out _)
                );
                if (
                    sumAddress is not { Base: { } backingValue, Index: { } offsetValue, Scale: 1 }
                    || sumAddress.Offset != layout.ObjectHeaderSize
                    || !OnlyNonNullAccesses(sum.Result, backingValue, [])
                )
                    continue;
                select = new(sum.Address, backingValue, sum.Result, offsetValue, sum.Result);
            }
            if (
                !Field(select.Condition, out var owner, out var backingChain)
                || backingChain[^1]
                    is not { Name: "_pinnable", DeclaringType: { IsGenericType: true } span, FieldType: { IsGenericType: true } pinnable }
                || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
                || pinnable.GetGenericTypeDefinition().FullName != "System.Pinnable`1"
                || pinnable.IsValueType
                || pinnable.Assembly != span.Assembly
                || span.GetGenericArguments() is not [var element]
                || !pinnable.GetGenericArguments().SequenceEqual([element])
                || !OffsetField(select.WhenFalse, out var offsetOwner, out var offsetChain, out var originalOffset, out var displacement)
                || offsetOwner != owner
                || !backingChain[..^1].SequenceEqual(offsetChain[..^1])
                || offsetChain[^1] is not { Name: "_byteOffset", FieldType.FullName: "System.IntPtr", DeclaringType: var offsetSpan }
                || offsetSpan != span
                || layout.GetValueStorageSize(span) != layout.PointerSize * 2 + 4
                || !layout.TryResolveInstanceFieldChain(span, true, 0, layout.PointerSize, pinnable, out var backing)
                || !backing.SequenceEqual([backingChain[^1]])
                || !layout.TryResolveInstanceFieldChain(span, true, layout.PointerSize, layout.PointerSize, null, out var offset)
                || !offset.SequenceEqual([offsetChain[^1]])
                || !layout.TryResolveInstanceFieldChain(span, true, layout.PointerSize * 2, 4, null, out var length)
                || length is not [{ Name: "_length", FieldType.FullName: "System.Int32" }]
                || !layout.TryResolveInstanceFieldChain(
                    pinnable,
                    false,
                    layout.ObjectHeaderSize,
                    layout.GetValueStorageSize(element),
                    element,
                    out var data
                )
                || data is not [{ Name: "Data" }]
            )
                continue;
            var stride = layout.GetArrayElementStride(element);
            if (displacement != 0 && (stride <= 0 || displacement % stride != 0))
                continue;
            var address = AddressAnalysis.DecomposePointer(
                select.WhenTrue,
                definitions,
                isUnscaledIndex: (root, index) => root == select.Condition && index == select.WhenFalse
            );
            if (
                address.Base != select.Condition
                || address.Index != select.WhenFalse
                || address.Scale != 1
                || address.Offset != layout.ObjectHeaderSize
            )
                continue;
            var backingDefinition = definitions.GetDefinition(select.Condition);
            var offsetDefinition = definitions.GetDefinition(originalOffset);
            var first = Math.Min(backingDefinition.InstructionIndex, offsetDefinition.InstructionIndex);
            var last = Math.Max(backingDefinition.InstructionIndex, offsetDefinition.InstructionIndex);
            var sourceBlock = body.Blocks.Single(b => b.Id == backingDefinition.BlockId);
            if (
                offsetDefinition.BlockId != sourceBlock.Id
                || first < 0
                || sourceBlock.Instructions[(first + 1)..last].Any(IrSemantics.HasSideEffects)
                || span.Assembly.GetType("System.Runtime.InteropServices.MemoryMarshal") is not { } marshal
            )
                continue;
            cfg ??= new(body);
            dominators ??= DominatorTree.Compute(cfg);
            if (!dominators.DominatesInstruction(sourceBlock.Id, last, block.Id, block.Instructions.IndexOf(candidate)))
                continue;
            var accessor = FindMemoryMarshalGetReference(marshal, span, element, method);
            if (accessor is null)
                continue;
            var next = body.ValueCount;
            var snapshot =
                backingChain.Length > 1 || GetType(types, owner).Kind != ManagedValueKind.Value ? new IrValue(next++, IrType.Aggregate) : owner;
            var blocks = ImmutableArray.CreateBuilder<IrBlock>();
            var removeBacking = !ObservedElsewhere(select.Condition, []);
            var removeOffset = !ObservedElsewhere(originalOffset, []);
            foreach (var current in body.Blocks)
            {
                var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                for (var index = 0; index < current.Instructions.Length; index++)
                {
                    var instruction = current.Instructions[index];
                    if (current.Id == sourceBlock.Id && index == first)
                    {
                        if (backingChain.Length > 1)
                        {
                            instructions.Add(new IrFieldLoad(instruction.Address, owner, backingChain[..^1], snapshot));
                        }
                        else if (GetType(types, owner).Kind != ManagedValueKind.Value)
                        {
                            instructions.Add(new IrIndirectLoad(instruction.Address, owner, span, snapshot));
                        }
                    }
                    // Capture the fields together before any later aliases mutate
                    // the span, including when the address is used in another block.
                    if (ReferenceEquals(instruction, candidate))
                    {
                        var reference = displacement == 0 ? select.Result : new IrValue(next++, select.Result.Type);
                        instructions.Add(new IrManagedCall(select.Address, IrManagedCallKind.Static, accessor, null, [snapshot], reference, false));
                        if (displacement != 0)
                        {
                            var elementOffset = new IrValue(next++, select.Result.Type);
                            instructions.Add(new IrConstant(select.Address, elementOffset, unchecked((ulong)(displacement / stride))));
                            instructions.Add(new IrPointerOffset(select.Address, reference, elementOffset, element, false, false, select.Result));
                        }
                    }
                    else if (
                        !(removeBacking && ReferenceEquals(instruction, backingDefinition.Instruction))
                        && !(removeOffset && ReferenceEquals(instruction, offsetDefinition.Instruction))
                    )
                        instructions.Add(instruction);
                }
                blocks.Add(current with { Instructions = instructions.ToImmutable() });
            }
            return RecoveryFinalizer.SimplifyGraph(body with { ValueCount = next, Blocks = blocks.ToImmutable() });

            bool ObservedElsewhere(IrValue value, HashSet<int> visited)
            {
                if (!visited.Add(value.Id))
                    return false;
                foreach (var use in definitions.GetUses(value))
                {
                    if (use.Kind != ValueUseKind.InstructionOperand)
                        return true;
                    var consumer = body.Blocks.Single(b => b.Id == use.BlockId).Instructions[use.InstructionIndex];
                    if (ReferenceEquals(consumer, candidate))
                        continue;
                    if (consumer is IrNumeric numeric && IrSemantics.IsRemovableWhenUnused(numeric) && !ObservedElsewhere(numeric.Result, visited))
                        continue;
                    return true;
                }
                return false;
            }
        }
        return body;

        bool OffsetField(IrValue value, out IrValue owner, out ImmutableArray<FieldInfo> chain, out IrValue field, out long displacement)
        {
            owner = field = default;
            chain = [];
            displacement = 0;
            var address = AddressAnalysis.DecomposePointer(value, definitions);
            if (address is not { Base: { } root, Index: null } || !Field(root, out owner, out chain) || chain[^1].Name != "_byteOffset")
                return false;
            field = root;
            displacement = address.Offset;
            return true;
        }

        bool OnlyNonNullAccesses(IrValue value, IrValue backing, HashSet<int> visited)
        {
            if (!visited.Add(value.Id))
                return false;
            var uses = definitions.GetUses(value);
            if (uses.IsEmpty)
                return false;
            foreach (var use in uses)
            {
                if (use.Kind != ValueUseKind.InstructionOperand)
                    return false;
                var instruction = body.Blocks.Single(b => b.Id == use.BlockId).Instructions[use.InstructionIndex];
                if (
                    instruction is IrNumeric { Operation: IrNumericOperation.Add or IrNumericOperation.Subtract } numeric
                    && OnlyNonNullAccesses(numeric.Result, backing, visited)
                )
                    continue;
                if (instruction is not IrLoad { Pointer: var pointer } || pointer != value)
                    if (instruction is not IrStore { Pointer: var written, Value: var stored } || written != value || stored == value)
                        return false;
                cfg ??= new(body);
                dominators ??= DominatorTree.Compute(cfg);
                var guarded = false;
                for (
                    var ancestor = dominators.GetImmediateDominator(use.BlockId);
                    ancestor is { } id;
                    ancestor = dominators.GetImmediateDominator(id)
                )
                {
                    if (
                        cfg.GetBlock(id).Terminator is IrConditionalBranch { Condition: var condition, WhenTrue: var nonNull }
                        && condition == backing
                        && cfg.GetIncomingEdges(nonNull.Target) is [{ SourceBlockId: var predecessor }]
                        && predecessor == id
                        && dominators.Dominates(nonNull.Target, use.BlockId)
                    )
                    {
                        guarded = true;
                        break;
                    }
                }
                if (!guarded)
                    return false;
            }
            return true;
        }

        bool Field(IrValue value, out IrValue instance, out ImmutableArray<FieldInfo> chain)
        {
            instance = default;
            chain = [];
            var definition = definitions.GetDefinition(value).Instruction;
            if (definition is IrFieldLoad field)
            {
                instance = field.Instance;
                chain = field.FieldChain;
                return true;
            }
            if (definition is not IrLoad { Access: { MemoryIndex: 0, Width: var width } } load || width != layout.PointerSize)
                return false;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, definitions);
            if (address is not { Base: { } root, Index: null })
                return false;
            var type = GetType(types, root);
            if (
                type.Kind
                    is not (ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Value or ManagedValueKind.ObjectReference)
                || !layout.TryResolveInstanceFieldChain(
                    type.Type,
                    type.Kind != ManagedValueKind.ObjectReference,
                    address.Offset,
                    width,
                    null,
                    out chain
                )
            )
                return false;
            instance = root;
            return true;
        }
    }
}
