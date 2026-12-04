using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    private static IrMethodBody SplitWideScalarStores(
        IrMethodBody body,
        List<TypedAccessHint> hints,
        Dictionary<IrInstruction, ImmutableArray<StackMemoryAccess>> memoryUses,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        var next = body.ValueCount;
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>();
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                if (
                    instruction is not IrStore { Access: { MemoryIndex: 0, Width: 8 }, Value.Type: IrType.Int64 } store
                    || store.Access.Offset > uint.MaxValue - 7
                    || GetType(types, store.Value).Kind is not (ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant)
                    || !memoryUses.TryGetValue(store, out var accesses)
                )
                {
                    instructions.Add(instruction);
                    continue;
                }
                var offset = accesses[0].Offset;
                var covered = hints.Where(h => h.Offset < offset + 8 && offset < h.Offset + h.Size).ToArray();
                if (
                    covered.Length == 0
                    || covered.Any(h => h.Offset < offset || h.Offset + h.Size > offset + 8 || h.Size is not (1 or 2 or 4) || !IsScalar(h.Type))
                )
                {
                    instructions.Add(store);
                    continue;
                }
                var parts = covered.DistinctBy(static h => (h.Offset, h.Size, h.Type)).OrderBy(static h => h.Offset).ToArray();
                var cursor = offset;
                var contiguous = true;
                foreach (var part in parts)
                {
                    if (part.Offset != cursor)
                    {
                        contiguous = false;
                        break;
                    }
                    cursor += part.Size;
                }
                if (!contiguous || cursor != offset + 8)
                {
                    instructions.Add(store);
                    continue;
                }
                // A coalesced Wasm store can cover separate address-taken scalar
                // locals. Split its exact bits at the proven local boundaries;
                // all fragments remain at this position in the same native frame.
                foreach (var part in parts)
                {
                    var delta = part.Offset - offset;
                    var value = store.Value;
                    if (delta != 0)
                    {
                        var amount = new IrValue(next++, IrType.Int64);
                        value = new(next++, IrType.Int64);
                        instructions.Add(new IrConstant(store.Address, amount, (ulong)delta * 8));
                        instructions.Add(new IrNumeric(store.Address, IrNumericOperation.ShiftRightUnsigned, [store.Value, amount], value));
                    }
                    var narrowed = new IrValue(next++, IrType.Int32);
                    instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Wrap, [value], narrowed));
                    instructions.Add(
                        store with
                        {
                            Value = narrowed,
                            Access = store.Access with { Offset = store.Access.Offset + (uint)delta, Width = part.Size, AlignmentLog2 = 0 },
                        }
                    );
                }
                changed = true;
            }
            blocks.Add(block with { Instructions = instructions.ToImmutable() });
        }
        return changed ? body with { Blocks = blocks.ToImmutable(), ValueCount = next } : body;

        bool IsScalar(TypeInfo type)
        {
            if (type.IsEnum)
                type = type.GetEnumUnderlyingType();
            return layout.GetValueStorageSize(type) is 1 or 2 or 4
                && type.FullName
                    is "System.Boolean"
                        or "System.Byte"
                        or "System.SByte"
                        or "System.Char"
                        or "System.Int16"
                        or "System.UInt16"
                        or "System.Int32"
                        or "System.UInt32"
                        or "System.Single";
        }
    }
}
