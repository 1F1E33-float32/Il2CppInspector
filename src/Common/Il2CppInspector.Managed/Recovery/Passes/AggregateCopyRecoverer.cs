using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static class AggregateCopyRecoverer
{
    public static IrMethodBody Rewrite(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
    {
        var defs = new DefUseIndex(body);
        for (var b = 0; b < body.Blocks.Length; b++)
        {
            var block = body.Blocks[b];
            for (var start = 0; start < block.Instructions.Length; start++)
            {
                if (block.Instructions[start] is not IrLoad first || !Pair(first, block, out var source, out var destination, out _))
                    continue;
                var sourceType = types[source.Id];
                var destinationType = types[destination.Id];
                if (
                    sourceType.Kind is not (ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef)
                    || destinationType.Kind is not (ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef)
                    || !Il2CppRuntimeLayout.IsStructAggregate(sourceType.Type)
                    || !Il2CppRuntimeLayout.TypesMatch(sourceType.Type, destinationType.Type)
                    || !DisjointLocalsOrParameters(source, destination)
                    || defs.GetDefinition(destination) is { BlockId: var destinationBlock, InstructionIndex: var destinationIndex }
                        && destinationBlock == block.Id
                        && destinationIndex >= start
                )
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
                        && Pair(load, block, out var from, out var to, out var store)
                        && from == source
                        && to == destination
                    )
                    {
                        var access = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
                        if (
                            access.Offset < 0
                            || access.Offset + load.Access.Width > size
                            || ranges.Any(r => r.Offset < access.Offset + load.Access.Width && access.Offset < r.Offset + r.Width)
                        )
                            break;
                        ranges.Add((access.Offset, load.Access.Width));
                        removed.Add(load);
                        pending.Add(store);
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
                var firstAccess = AddressAnalysis.DecomposeMemoryAccess(first.Access, first.Pointer, defs);
                if (
                    first.Access.Width == 8
                    && firstAccess.Offset >= 0
                    && firstAccess.Offset + first.Access.Width <= size
                    && Pair(first, block, out _, out _, out var firstStore)
                    && layout.TryResolveCoveredFields(sourceType.Type, false, true, firstAccess.Offset, first.Access.Width, out var fields)
                )
                {
                    var storeIndex = block.Instructions.IndexOf(firstStore);
                    if (block.Instructions[(start + 1)..storeIndex].All(static i => !IrSemantics.HasSideEffects(i) && !IrSemantics.MayTrap(i)))
                    {
                        // A native chunk may contain references and padding. Snapshot
                        // whole fields before storing, so pointer width and aliasing do
                        // not turn a bitwise native copy into an invalid CLR integer.
                        var nextValue = body.ValueCount;
                        var loads = new List<IrInstruction>();
                        var stores = new List<IrInstruction>();
                        foreach (var (chain, fieldType) in fields)
                        {
                            var value = new IrValue(nextValue++, FieldIrType(fieldType, layout.PointerSize));
                            loads.Add(new IrFieldLoad(first.Address, source, chain, value));
                            stores.Add(new IrFieldStore(firstStore.Address, destination, chain, value));
                        }
                        var rewritten = block.Instructions.ToBuilder();
                        rewritten.RemoveAt(storeIndex);
                        rewritten.InsertRange(storeIndex, stores);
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
        return body;

        bool Pair(IrLoad load, IrBlock block, out IrValue source, out IrValue destination, out IrStore store)
        {
            source = destination = default;
            store = null;
            if (
                load.Access.MemoryIndex != 0
                || load.Access.Width * 8 != IrSemantics.GetBitWidth(load.Result.Type)
                || defs.GetUses(load.Result) is not [{ Kind: ValueUseKind.InstructionOperand, BlockId: var id, InstructionIndex: var index }]
                || id != block.Id
                || index <= defs.GetDefinition(load.Result).InstructionIndex
                || block.Instructions[index] is not IrStore write
                || write.Value != load.Result
                || write.Access.MemoryIndex != 0
                || write.Access.Width != load.Access.Width
            )
                return false;
            var from = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
            var to = AddressAnalysis.DecomposeMemoryAccess(write.Access, write.Pointer, defs);
            if (from.Base is not { } src || to.Base is not { } dst || from.Index is not null || to.Index is not null || from.Offset != to.Offset)
                return false;
            source = src;
            destination = dst;
            store = write;
            return true;
        }

        bool DisjointLocalsOrParameters(IrValue source, IrValue destination)
        {
            if (source == destination)
                return true;
            var src = defs.GetDefinition(source);
            var dst = defs.GetDefinition(destination);
            return src.Instruction is IrSlotAddress && (dst.Instruction is IrSlotAddress || dst.Kind == ValueDefinitionKind.EntryParameter)
                || dst.Instruction is IrSlotAddress && src.Kind == ValueDefinitionKind.EntryParameter;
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
