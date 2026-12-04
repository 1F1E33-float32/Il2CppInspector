using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using FieldInfo = Il2CppInspector.Reflection.FieldInfo;
using TypeInfo = Il2CppInspector.Reflection.TypeInfo;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class AggregateCopyRecoverer
{
    public static IrMethodBody Rewrite(
        IrMethodBody body,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        AbiMethodSignature nativeSignature = null
    )
    {
        var defs = new DefUseIndex(body);
        for (var b = 0; b < body.Blocks.Length; b++)
        {
            var block = body.Blocks[b];
            for (var start = 0; start < block.Instructions.Length; start++)
            {
                if (
                    block.Instructions[start] is not IrLoad first
                    || !ChunkTargets(first, block, out var source, out var sourceOffset, out var firstTargets)
                )
                    continue;
                if (
                    firstTargets is [var onlyTarget]
                    && (onlyTarget.Offset != sourceOffset || types[source.Id].Type != types[onlyTarget.Destination.Id].Type)
                    && (
                        onlyTarget.Offset >= sourceOffset
                            && TryCopyEmbeddedChunk(first, b, start, source, sourceOffset, onlyTarget, true, out var embeddedCopy)
                        || onlyTarget.Offset <= sourceOffset
                            && TryCopyEmbeddedChunk(first, b, start, source, sourceOffset, onlyTarget, false, out embeddedCopy)
                    )
                )
                    return embeddedCopy;
                if (firstTargets.Any(t => t.Offset != sourceOffset))
                    continue;
                var sourceType = types[source.Id];
                if (
                    !(
                        sourceType.Kind is ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef
                        || sourceType.Kind == ManagedValueKind.Value && source.Type != IrType.Aggregate
                    ) || !Il2CppRuntimeLayout.IsStructAggregate(sourceType.Type)
                )
                    continue;
                var destinations = firstTargets.Select(static t => t.Destination).ToImmutableArray();
                var validDestinations = true;
                for (var d = 0; d < destinations.Length; d++)
                {
                    var destination = destinations[d];
                    var destinationType = types[destination.Id];
                    if (
                        destinationType.Kind is not (ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef)
                        || !Il2CppRuntimeLayout.TypesMatch(sourceType.Type, destinationType.Type)
                        || !(destinations.Length == 1 && source == destination) && !DisjointStorage(source, destination)
                        || defs.GetDefinition(destination) is { BlockId: var destinationBlock, InstructionIndex: var destinationIndex }
                            && destinationBlock == block.Id
                            && destinationIndex >= start
                    )
                    {
                        validDestinations = false;
                        break;
                    }
                    for (var prev = 0; prev < d; prev++)
                    {
                        if (!DisjointStorage(destinations[prev], destination))
                        {
                            validDestinations = false;
                            break;
                        }
                    }
                    if (!validDestinations)
                        break;
                }
                if (!validDestinations)
                    continue;

                var size = layout.GetValueStorageSize(sourceType.Type);
                var removed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
                var ranges = new List<(long Offset, int Width)>();
                var pending = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
                for (var index = start; index < block.Instructions.Length; index++)
                {
                    var instruction = block.Instructions[index];
                    if (pending.Remove(instruction))
                        removed.Add(instruction);
                    else if (
                        instruction is IrLoad load
                        && ChunkTargets(load, block, out var from, out var offset, out var loadTargets)
                        && from == source
                        && loadTargets.Length == destinations.Length
                        && destinations.All(d => loadTargets.Any(t => t.Destination == d && t.Offset == offset))
                    )
                    {
                        if (
                            offset < 0
                            || offset + load.Access.Width > size
                            || ranges.Any(r => r.Offset < offset + load.Access.Width && offset < r.Offset + r.Width)
                        )
                            break;
                        ranges.Add((offset, load.Access.Width));
                        removed.Add(load);
                        foreach (var target in loadTargets)
                            pending.Add(target.Store);
                    }
                    else if (IrSemantics.HasSideEffects(instruction) || IrSemantics.MayTrap(instruction))
                        break;
                    if (pending.Count != 0 || ranges.Sum(static r => r.Width) != size)
                        continue;

                    // Full typed copies preserve padding-independent managed fields,
                    // including references whose CLR width differs from wasm32.
                    var value = new IrValue(body.ValueCount, IrType.Aggregate);
                    var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                    for (var i = 0; i < block.Instructions.Length; i++)
                    {
                        if (i == start)
                        {
                            instructions.Add(new IrIndirectLoad(first.Address, source, sourceType.Type, value));
                            foreach (var destination in destinations)
                                instructions.Add(new IrIndirectStore(first.Address, destination, sourceType.Type, value));
                        }
                        if (!removed.Contains(block.Instructions[i]))
                            instructions.Add(block.Instructions[i]);
                    }
                    return body with
                    {
                        ValueCount = body.ValueCount + 1,
                        Blocks = body.Blocks.SetItem(b, block with { Instructions = instructions.ToImmutable() }),
                    };
                }
                if (
                    first.Access.Width is 2 or 4 or 8
                    && sourceOffset >= 0
                    && sourceOffset + first.Access.Width <= size
                    && layout.TryResolveCoveredFields(sourceType.Type, false, true, sourceOffset, first.Access.Width, out var fields)
                    && (first.Access.Width == 8 || fields.Length >= 2)
                )
                {
                    var targetStores = new HashSet<IrInstruction>(
                        firstTargets.Select(static t => (IrInstruction)t.Store),
                        ReferenceEqualityComparer.Instance
                    );
                    var lastStoreIndex = firstTargets.Max(t => block.Instructions.IndexOf(t.Store));
                    if (
                        block
                            .Instructions[(start + 1)..lastStoreIndex]
                            .All(i => targetStores.Contains(i) || (!IrSemantics.HasSideEffects(i) && !IrSemantics.MayTrap(i)))
                    )
                    {
                        // A native chunk may contain references and padding. Snapshot
                        // whole fields before storing, so pointer width and aliasing do
                        // not turn a bitwise native copy into an invalid CLR integer.
                        var nextValue = body.ValueCount;
                        var loads = new List<IrInstruction>();
                        var fieldValues = new List<(ImmutableArray<FieldInfo> Chain, IrValue Value)>(fields.Length);
                        foreach (var (chain, fieldType) in fields)
                        {
                            var value = new IrValue(nextValue++, FieldIrType(fieldType, layout.PointerSize));
                            loads.Add(new IrFieldLoad(first.Address, source, chain, value));
                            fieldValues.Add((chain, value));
                        }
                        var rewritten = block.Instructions.ToBuilder();
                        foreach (
                            var (destination, targetStore, storeIndex) in firstTargets
                                .Select(t => (t.Destination, t.Store, Index: block.Instructions.IndexOf(t.Store)))
                                .OrderByDescending(static t => t.Index)
                        )
                        {
                            var stores = fieldValues.Select(f => (IrInstruction)new IrFieldStore(targetStore.Address, destination, f.Chain, f.Value));
                            rewritten.RemoveAt(storeIndex);
                            rewritten.InsertRange(storeIndex, stores);
                        }
                        rewritten.RemoveAt(start);
                        rewritten.InsertRange(start, loads);
                        return body with
                        {
                            ValueCount = nextValue,
                            Blocks = body.Blocks.SetItem(b, block with { Instructions = rewritten.ToImmutable() }),
                        };
                    }
                }
            }
        }
        foreach (var block in body.Blocks)
            for (var index = 0; index < block.Instructions.Length; index++)
                if (block.Instructions[index] is IrLoad chunk && TryCopyStorageChunk(body, block, index, chunk, defs, layout, types, out var copy))
                    return copy;
        return body;

        bool TryCopyEmbeddedChunk(
            IrLoad load,
            int blockIndex,
            int loadIndex,
            IrValue src,
            long sourceOffset,
            (IrValue Destination, IrStore Store, long Offset) target,
            bool intoField,
            out IrMethodBody rewritten
        )
        {
            rewritten = body;
            var (dst, store, destinationOffset) = target;
            if (
                load.Access.Width is not (2 or 4 or 8)
                || sourceOffset < 0
                || destinationOffset < 0
                || src.Type == IrType.Aggregate
                || dst.Type == IrType.Aggregate
            )
                return false;

            // A nested struct can start at offset zero. In either direction the
            // actual field chain must end at the exact standalone struct type.
            var standalone = types[(intoField ? src : dst).Id];
            var container = types[(intoField ? dst : src).Id];
            var structType = standalone.Type;
            var chunkOffset = Math.Min(sourceOffset, destinationOffset);
            if (
                standalone.Kind is not (ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef or ManagedValueKind.Value)
                || !Il2CppRuntimeLayout.IsStructAggregate(structType)
                || container
                    is not { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: false }
                        and not {
                            Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Value,
                            Type.IsValueType: true
                        }
            )
                return false;
            var structSize = layout.GetValueStorageSize(structType);
            if (
                chunkOffset > structSize - load.Access.Width
                || !layout.TryResolveInstanceFieldChain(
                    container.Type,
                    container.Type.IsValueType,
                    Math.Abs(destinationOffset - sourceOffset),
                    structSize,
                    structType,
                    out var prefix
                )
                || !ReferenceEquals(prefix[^1].FieldType, structType)
                || prefix.Any(static field => Il2CppRuntimeLayout.IsExplicitLayout(field.DeclaringType))
                || Il2CppRuntimeLayout.IsExplicitLayout(structType)
                || !layout.TryResolveCoveredFields(structType, false, true, chunkOffset, load.Access.Width, out var fields)
                || fields.Any(static f => f.Chain.Any(static field => Il2CppRuntimeLayout.IsExplicitLayout(field.DeclaringType)))
            )
                return false;

            var nextValue = body.ValueCount;
            var reads = ImmutableArray.CreateBuilder<IrInstruction>(fields.Length);
            var writes = ImmutableArray.CreateBuilder<IrInstruction>(fields.Length);
            foreach (var (chain, fieldType) in fields)
            {
                var value = new IrValue(nextValue++, FieldIrType(fieldType, layout.PointerSize));
                var embedded = prefix.AddRange(chain);
                reads.Add(new IrFieldLoad(load.Address, src, intoField ? chain : embedded, value));
                writes.Add(new IrFieldStore(store.Address, dst, intoField ? embedded : chain, value));
            }
            // Snapshot the fields at the original load and retain the store's
            // position even when the two objects alias or a call intervenes.
            var block = body.Blocks[blockIndex];
            var instructions = block.Instructions.ToBuilder();
            var storeIndex = block.Instructions.IndexOf(store);
            instructions.RemoveAt(storeIndex);
            instructions.InsertRange(storeIndex, writes);
            instructions.RemoveAt(loadIndex);
            instructions.InsertRange(loadIndex, reads);
            rewritten = body with
            {
                ValueCount = nextValue,
                Blocks = body.Blocks.SetItem(blockIndex, block with { Instructions = instructions.ToImmutable() }),
            };
            return true;
        }

        bool ChunkTargets(
            IrLoad load,
            IrBlock block,
            out IrValue source,
            out long sourceOffset,
            out ImmutableArray<(IrValue Destination, IrStore Store, long Offset)> targets
        )
        {
            source = default;
            sourceOffset = 0;
            targets = [];
            var uses = defs.GetUses(load.Result);
            if (load.Access.MemoryIndex != 0 || IrSemantics.GetBitWidth(load.Result.Type) < load.Access.Width * 8 || uses.IsEmpty)
                return false;
            var from = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
            if (from.Base is not { } src || from.Index is not null)
                return false;
            var loadIndex = defs.GetDefinition(load.Result).InstructionIndex;
            var builder = ImmutableArray.CreateBuilder<(IrValue Destination, IrStore Store, long Offset)>(uses.Length);
            foreach (var use in uses)
            {
                if (
                    use.Kind != ValueUseKind.InstructionOperand
                    || use.BlockId != block.Id
                    || use.InstructionIndex <= loadIndex
                    || block.Instructions[use.InstructionIndex] is not IrStore write
                    || write.Value != load.Result
                    || write.Pointer == load.Result
                    || write.Access.MemoryIndex != 0
                    || write.Access.Width != load.Access.Width
                )
                    return false;
                var to = AddressAnalysis.DecomposeMemoryAccess(write.Access, write.Pointer, defs);
                if (to.Base is not { } dst || to.Index is not null || dst == load.Result || builder.Any(existing => existing.Destination == dst))
                    return false;
                builder.Add((dst, write, to.Offset));
            }
            source = src;
            sourceOffset = from.Offset;
            targets = builder.MoveToImmutable();
            return true;
        }

        bool DisjointStorage(IrValue left, IrValue right)
        {
            if (left == right)
                return false;
            UnwrapFieldChain(left, out var leftRoot, out var leftChain);
            UnwrapFieldChain(right, out var rightRoot, out var rightChain);
            if (leftRoot == rightRoot)
                return HasDisjointDivergingFields(leftChain, rightChain);
            if (IsLocalSlot(leftRoot, out var leftSlot) && IsLocalSlot(rightRoot, out var rightSlot))
                return leftSlot != rightSlot;
            if (IsLocalSlot(leftRoot, out _) && IsNonLocalRoot(rightRoot) || IsLocalSlot(rightRoot, out _) && IsNonLocalRoot(leftRoot))
                return true;
            if (IsByValueEntryParameter(leftRoot) && IsNonLocalRoot(rightRoot) || IsByValueEntryParameter(rightRoot) && IsNonLocalRoot(leftRoot))
                return true;
            if (IsReturnBuffer(leftRoot) && IsNonLocalRoot(rightRoot) || IsReturnBuffer(rightRoot) && IsNonLocalRoot(leftRoot))
                return true;
            if (
                defs.IsDefined(leftRoot)
                && defs.GetDefinition(leftRoot).Instruction is IrStaticFieldAddress leftStatic
                && defs.IsDefined(rightRoot)
                && defs.GetDefinition(rightRoot).Instruction is IrStaticFieldAddress rightStatic
            )
            {
                if (!Il2CppRuntimeLayout.TypesMatch(leftStatic.FieldChain[0].DeclaringType, rightStatic.FieldChain[0].DeclaringType))
                    return true;
                return HasDisjointDivergingFields([.. leftStatic.FieldChain, .. leftChain], [.. rightStatic.FieldChain, .. rightChain]);
            }
            return false;
        }

        void UnwrapFieldChain(IrValue address, out IrValue root, out List<FieldInfo> chain)
        {
            var segments = new List<ImmutableArray<FieldInfo>>();
            var current = address;
            while (defs.IsDefined(current) && defs.GetDefinition(current).Instruction is IrFieldAddress fieldAddress)
            {
                segments.Add(fieldAddress.FieldChain);
                current = fieldAddress.Instance;
            }
            chain = [];
            for (var i = segments.Count - 1; i >= 0; i--)
                chain.AddRange(segments[i]);
            root = current;
        }

        static bool HasDisjointDivergingFields(IReadOnlyList<FieldInfo> leftChain, IReadOnlyList<FieldInfo> rightChain)
        {
            var minCount = Math.Min(leftChain.Count, rightChain.Count);
            for (var i = 0; i < minCount; i++)
            {
                if (leftChain[i] == rightChain[i])
                    continue;
                return !Il2CppRuntimeLayout.IsExplicitLayout(leftChain[i].DeclaringType);
            }
            return false;
        }

        bool IsLocalSlot(IrValue root, out int slotIndex)
        {
            if (defs.IsDefined(root) && defs.GetDefinition(root).Instruction is IrSlotAddress slotAddress)
            {
                slotIndex = slotAddress.SlotIndex;
                return true;
            }
            slotIndex = -1;
            return false;
        }

        bool IsReturnBuffer(IrValue root)
        {
            if (nativeSignature is not { UsesReturnBuffer: true } || body.Blocks.IsEmpty)
                return false;
            var index = body.Blocks[0].Parameters.IndexOf(root);
            return (uint)index < (uint)nativeSignature.Parameters.Length && nativeSignature.Parameters[index].Role == AbiParameterRole.ReturnBuffer;
        }

        bool IsByValueEntryParameter(IrValue root) =>
            (uint)root.Id < (uint)types.Length
            && types[root.Id].Kind == ManagedValueKind.Value
            && defs.IsDefined(root)
            && defs.GetDefinition(root).Kind == ValueDefinitionKind.EntryParameter;

        bool IsNonLocalRoot(IrValue root)
        {
            if ((uint)root.Id < (uint)types.Length && types[root.Id].Kind is ManagedValueKind.ObjectReference or ManagedValueKind.StaticFieldsPointer)
                return true;
            if (!defs.IsDefined(root))
                return false;
            var def = defs.GetDefinition(root);
            return def.Kind == ValueDefinitionKind.EntryParameter || def.Instruction is IrStaticFieldAddress or IrArrayElementAddress or IrUnbox;
        }
    }

    private static IrType FieldIrType(TypeInfo type, int pointerSize)
    {
        if (type.IsEnum)
            type = type.GetEnumUnderlyingType();
        if (Il2CppRuntimeLayout.IsStructAggregate(type) || type.IsGenericParameter)
            return IrType.Aggregate;
        if (!type.IsValueType || type.HasElementType || type.FullName is "System.IntPtr" or "System.UIntPtr")
            return pointerSize == 8 ? IrType.Int64 : IrType.Int32;
        return type.FullName switch
        {
            "System.Int64" or "System.UInt64" => IrType.Int64,
            "System.Single" => IrType.Float32,
            "System.Double" => IrType.Float64,
            _ => IrType.Int32,
        };
    }
}
