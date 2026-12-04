using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class AggregateCopyRecoverer
{
    private static bool TryCopyStorageChunk(
        IrMethodBody body,
        IrBlock block,
        int loadIndex,
        IrLoad load,
        DefUseIndex defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        out IrMethodBody rewritten
    )
    {
        rewritten = body;
        if (load.Access is not { MemoryIndex: 0, Width: 2 or 4 or 8 } || defs.GetUses(load.Result).IsEmpty)
            return false;
        var targets = new List<(IrBlock Block, int Index, IrStore Store, AddressExpression Address, IrValue Root)>();
        foreach (var use in defs.GetUses(load.Result))
        {
            if (use.Kind != ValueUseKind.InstructionOperand || use.BlockId == block.Id && use.InstructionIndex <= loadIndex)
                return false;
            var targetBlock = body.Blocks.First(b => b.Id == use.BlockId);
            if (
                targetBlock.Instructions[use.InstructionIndex] is not IrStore store
                || store.Pointer == load.Result
                || store.Value != load.Result
                || store.Access.MemoryIndex != 0
                || store.Access.Width != load.Access.Width
            )
                return false;
            var address = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defs);
            if (address.Base is not { } root)
                return false;
            targets.Add((targetBlock, use.InstructionIndex, store, address, root));
        }
        var from = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
        if (from.Base is not { } src)
            return false;
        var to = targets[0].Address;
        var dst = targets[0].Root;
        var source = types[src.Id];
        var destination = types[dst.Id];
        if (TryCopyObjectFields(out rewritten))
            return true;
        var structType = ElementOrReferent(source) ?? ElementOrReferent(destination);
        if (!Il2CppRuntimeLayout.IsStructAggregate(structType) || Il2CppRuntimeLayout.IsExplicitLayout(structType))
            return false;
        var size = layout.GetValueStorageSize(structType);
        if (size < load.Access.Width)
            return false;
        var next = body.ValueCount;
        var reads = new List<IrInstruction>();
        var replacements = new Dictionary<(int Block, int Index), List<IrInstruction>>();
        // Resolve the indexed or standalone value first. Its displacement within the
        // struct identifies the start of the containing field on the other side.
        var relative = RelativeOffset(from, source) ?? RelativeOffset(to, destination);
        if (
            relative is not { } offset
            || offset < 0
            || offset > size - load.Access.Width
            || !TryAddress(from, source, src, offset, load.Address, reads, out var readAt)
        )
            return false;
        var whole = offset == 0 && size == load.Access.Width;
        var values = new List<(ImmutableArray<FieldInfo> Chain, IrValue Value)>();
        if (whole)
        {
            var value = new IrValue(next++, IrType.Aggregate);
            if (reads.LastOrDefault() is IrArrayElementAddress sourceElement)
                reads[^1] = new IrArrayLoad(load.Address, sourceElement.Array, sourceElement.Index, structType, value);
            else
                reads.Add(new IrIndirectLoad(load.Address, readAt, structType, value));
            values.Add(([], value));
        }
        else
        {
            if (
                !layout.TryResolveCoveredFields(structType, false, true, offset, load.Access.Width, out var fields)
                || fields.Any(static f => f.Chain.Any(static member => Il2CppRuntimeLayout.IsExplicitLayout(member.DeclaringType)))
            )
                return false;
            foreach (var (chain, fieldType) in fields)
            {
                var value = new IrValue(next++, FieldIrType(fieldType, layout.PointerSize));
                reads.Add(new IrFieldLoad(load.Address, readAt, chain, value));
                values.Add((chain, value));
            }
        }
        foreach (var target in targets)
        {
            var writes = new List<IrInstruction>();
            var store = target.Store;
            if (!TryAddress(target.Address, types[target.Root.Id], target.Root, offset, store.Address, writes, out var writeAt))
                return false;
            if (whole)
            {
                var value = values[0].Value;
                if (writes.LastOrDefault() is IrArrayElementAddress element)
                    writes[^1] = new IrArrayStore(store.Address, element.Array, element.Index, structType, value);
                else
                    writes.Add(new IrIndirectStore(store.Address, writeAt, structType, value));
            }
            else
                foreach (var (chain, value) in values)
                    writes.Add(new IrFieldStore(store.Address, writeAt, chain, value));
            replacements.Add((target.Block.Id, target.Index), writes);
        }
        // Snapshot once at the native read, including when several conditional
        // destinations reuse it after calls or writes that may alias the source.
        replacements.Add((block.Id, loadIndex), reads);
        rewritten = body with
        {
            ValueCount = next,
            Blocks =
            [
                .. body.Blocks.Select(b =>
                    b with
                    {
                        Instructions =
                        [
                            .. b.Instructions.SelectMany(
                                (i, index) => replacements.TryGetValue((b.Id, index), out var replacement) ? replacement : new[] { i }.AsEnumerable()
                            ),
                        ],
                    }
                ),
            ],
        };
        return true;

        bool TryCopyObjectFields(out IrMethodBody result)
        {
            result = body;
            if (!TryFields(from, source, out var sourceFields))
                return false;
            var destinationFields = new List<ImmutableArray<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)>>();
            foreach (var target in targets)
            {
                var targetType = types[target.Root.Id];
                if (!TryFields(target.Address, targetType, out var fields) || fields.Length != sourceFields.Length)
                    return false;
                for (var i = 0; i < fields.Length; i++)
                {
                    if (
                        fields[i].FieldType != sourceFields[i].FieldType
                        || !layout.TryGetInstanceFieldChainOffset(source.Type, sourceFields[i].Chain, out var sourceOffset)
                        || !layout.TryGetInstanceFieldChainOffset(targetType.Type, fields[i].Chain, out var targetOffset)
                        || sourceOffset - from.Offset != targetOffset - target.Address.Offset
                    )
                        return false;
                }
                destinationFields.Add(fields);
            }
            // LLVM may combine adjacent reference and scalar fields into one
            // native word. Snapshot all fields at the load, before any intervening
            // calls or writes, and keep each store on its original control path.
            var nextValue = body.ValueCount;
            var values = sourceFields.Select(f => new IrValue(nextValue++, FieldIrType(f.FieldType, layout.PointerSize))).ToArray();
            var replacements = new Dictionary<(int Block, int Index), ImmutableArray<IrInstruction>>
            {
                [(block.Id, loadIndex)] = [.. sourceFields.Select((f, i) => (IrInstruction)new IrFieldLoad(load.Address, src, f.Chain, values[i]))],
            };
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                replacements.Add(
                    (target.Block.Id, target.Index),
                    [.. destinationFields[i].Select((f, j) => (IrInstruction)new IrFieldStore(target.Store.Address, target.Root, f.Chain, values[j]))]
                );
            }
            result = body with
            {
                ValueCount = nextValue,
                Blocks =
                [
                    .. body.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b.Instructions.SelectMany(
                                    (instruction, index) => replacements.TryGetValue((b.Id, index), out var replacement) ? replacement : [instruction]
                                ),
                            ],
                        }
                    ),
                ],
            };
            return true;
        }

        bool TryFields(
            AddressExpression address,
            ManagedValueType type,
            out ImmutableArray<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)> fields
        )
        {
            fields = [];
            if (
                address.Index is not null
                || type is not { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: false, IsValueType: false } }
                || Il2CppRuntimeLayout.IsExplicitLayout(type.Type)
                || !layout.TryResolveCoveredFields(type.Type, false, false, address.Offset, load.Access.Width, out fields)
                || fields.Any(static f => f.Chain.Any(static member => Il2CppRuntimeLayout.IsExplicitLayout(member.DeclaringType)))
            )
                return false;
            var end = address.Offset;
            foreach (var (chain, fieldType) in fields)
            {
                if (
                    !layout.TryGetInstanceFieldChainOffset(type.Type, chain, out var offset)
                    || offset < end
                    || offset > end && !layout.IsPurePaddingRange(type.Type, false, false, end, checked((int)(offset - end)))
                )
                    return false;
                end = offset + layout.GetValueStorageSize(fieldType);
            }
            var remaining = address.Offset + load.Access.Width - end;
            return remaining == 0 || remaining > 0 && layout.IsPurePaddingRange(type.Type, false, false, end, checked((int)remaining));
        }

        static TypeInfo ElementOrReferent(ManagedValueType t) =>
            t switch
            {
                { Kind: ManagedValueKind.ObjectReference, Type.IsArray: true } => t.Type.ElementType,
                { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Value, Type.IsValueType: true } => t.Type,
                _ => null,
            };

        long? RelativeOffset(AddressExpression address, ManagedValueType t)
        {
            if (ElementOrReferent(t) != structType)
                return null;
            if (t.Type.IsArray)
                return (address.Offset - layout.ArrayHeaderSize) % size;
            return address.Index is null ? address.Offset : null;
        }

        bool TryAddress(
            AddressExpression address,
            ManagedValueType t,
            IrValue root,
            long offset,
            ulong at,
            List<IrInstruction> instructions,
            out IrValue result
        )
        {
            result = root;
            if (t.Type is null)
                return false;
            if (t.Kind == ManagedValueKind.ObjectReference && t.Type.IsArray)
            {
                var displacement = address.Offset - layout.ArrayHeaderSize;
                if (
                    t.Type.GetArrayRank() != 1
                    || t.Type.ElementType != structType
                    || displacement < 0
                    || displacement % size != offset
                    || displacement / size > int.MaxValue
                )
                    return false;
                IrValue index;
                var delta = displacement / size;
                if (address.Index is { } variable)
                {
                    if (address.Scale != size)
                        return false;
                    if (delta == 0)
                        index = variable;
                    else
                    {
                        index = new(next++, root.Type);
                        var constant = new IrValue(next++, root.Type);
                        instructions.Add(new IrConstant(at, constant, (ulong)delta));
                        instructions.Add(new IrNumeric(at, IrNumericOperation.Add, [variable, constant], index));
                    }
                }
                else
                {
                    index = new(next++, root.Type);
                    instructions.Add(new IrConstant(at, index, (ulong)delta));
                }
                result = new(next++, root.Type);
                instructions.Add(new IrArrayElementAddress(at, root, index, structType, result));
                return true;
            }
            if (address.Index is not null || address.Offset < offset || root.Type == IrType.Aggregate)
                return false;
            if (ElementOrReferent(t) == structType && address.Offset == offset)
                return true;
            var fieldOffset = address.Offset - offset;
            ImmutableArray<FieldInfo> chain;
            var isStatic = t.Kind == ManagedValueKind.StaticFieldsPointer;
            if (
                !(
                    isStatic
                        ? layout.TryResolveStaticFieldChain(t.Type, fieldOffset, size, structType, out chain, t.Flag)
                        : t.Kind
                            is ManagedValueKind.ObjectReference
                                or ManagedValueKind.ByRef
                                or ManagedValueKind.StackSlotAddress
                                or ManagedValueKind.Value
                            && layout.TryResolveInstanceFieldChain(t.Type, t.Type.IsValueType, fieldOffset, size, structType, out chain)
                )
                || chain[^1].FieldType != structType
                || chain.Any(static field => Il2CppRuntimeLayout.IsExplicitLayout(field.DeclaringType))
            )
                return false;
            result = new(next++, root.Type);
            instructions.Add(isStatic ? new IrStaticFieldAddress(at, chain, result) : new IrFieldAddress(at, root, chain, result));
            return true;
        }
    }
}
