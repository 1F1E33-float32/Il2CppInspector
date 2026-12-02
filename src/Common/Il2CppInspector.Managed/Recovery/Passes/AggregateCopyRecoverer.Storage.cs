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
        if (
            load.Access is not { MemoryIndex: 0, Width: 4 or 8 }
            || defs.GetUses(load.Result) is not [{ Kind: ValueUseKind.InstructionOperand, BlockId: var id, InstructionIndex: var storeIndex }]
            || id == block.Id && storeIndex <= loadIndex
        )
            return false;
        var storeBlock = id == block.Id ? block : body.Blocks.First(b => b.Id == id);
        if (
            storeBlock.Instructions[storeIndex] is not IrStore store
            || store.Pointer == load.Result
            || store.Value != load.Result
            || store.Access.MemoryIndex != 0
            || store.Access.Width != load.Access.Width
        )
            return false;
        var from = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
        var to = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defs);
        if (from.Base is not { } src || to.Base is not { } dst)
            return false;
        var source = types[src.Id];
        var destination = types[dst.Id];
        if (
            !(
                source.Type?.IsArray == true
                || destination.Type?.IsArray == true
                || source.Kind == ManagedValueKind.StaticFieldsPointer
                || destination.Kind == ManagedValueKind.StaticFieldsPointer
            )
        )
            return false;
        var structType = ElementOrReferent(source) ?? ElementOrReferent(destination);
        if (!Il2CppRuntimeLayout.IsStructAggregate(structType) || Il2CppRuntimeLayout.IsExplicitLayout(structType))
            return false;
        var size = layout.GetValueStorageSize(structType);
        if (size < load.Access.Width)
            return false;
        var next = body.ValueCount;
        var reads = new List<IrInstruction>();
        var writes = new List<IrInstruction>();
        // Resolve the indexed or standalone value first. Its displacement within the
        // struct identifies the start of the containing field on the other side.
        var relative = RelativeOffset(from, source) ?? RelativeOffset(to, destination);
        if (
            relative is not { } offset
            || offset < 0
            || offset > size - load.Access.Width
            || !TryAddress(from, source, src, offset, load.Address, reads, out var readAt)
            || !TryAddress(to, destination, dst, offset, store.Address, writes, out var writeAt)
        )
            return false;
        if (offset == 0 && size == load.Access.Width)
        {
            var value = new IrValue(next++, IrType.Aggregate);
            if (reads.LastOrDefault() is IrArrayElementAddress sourceElement)
                reads[^1] = new IrArrayLoad(load.Address, sourceElement.Array, sourceElement.Index, structType, value);
            else
                reads.Add(new IrIndirectLoad(load.Address, readAt, structType, value));
            if (writes.LastOrDefault() is IrArrayElementAddress destinationElement)
                writes[^1] = new IrArrayStore(store.Address, destinationElement.Array, destinationElement.Index, structType, value);
            else
                writes.Add(new IrIndirectStore(store.Address, writeAt, structType, value));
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
                writes.Add(new IrFieldStore(store.Address, writeAt, chain, value));
            }
        }
        // Snapshot the fields at the original read. The destination may alias the
        // source or may only be calculated after an intervening call or store.
        var instructions = storeBlock.Instructions.ToBuilder();
        instructions.RemoveAt(storeIndex);
        instructions.InsertRange(storeIndex, writes);
        var blocks = body.Blocks;
        if (id != block.Id)
        {
            blocks = blocks.Replace(storeBlock, storeBlock with { Instructions = instructions.ToImmutable() });
            instructions = block.Instructions.ToBuilder();
        }
        instructions.RemoveAt(loadIndex);
        instructions.InsertRange(loadIndex, reads);
        rewritten = body with { ValueCount = next, Blocks = blocks.Replace(block, block with { Instructions = instructions.ToImmutable() }) };
        return true;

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
