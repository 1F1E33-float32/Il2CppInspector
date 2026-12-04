using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    private static bool TryRecoverOverlappingZeroStore(
        IrBlock block,
        int index,
        IrStore store,
        Dictionary<int, ulong> constants,
        DefUseIndex definitions,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (store.Access is not { MemoryIndex: 0, Width: >= 2 and <= 8 } || !IsZero(store.Value))
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, definitions);
        if (address is not { Base: { } receiver, Index: null, Offset: >= 0 })
            return false;
        var receiverType = GetType(types, receiver);
        if (
            receiverType
                is not { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: false }
                    and not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type.IsValueType: true }
            || Il2CppRuntimeLayout.IsExplicitLayout(receiverType.Type)
        )
            return false;
        var size = layout.GetInstanceStorageSize(receiverType.Type);
        if (size <= 0 || address.Offset > size - store.Access.Width)
            return false;
        var redundant = Scan(-1) | Scan(1);
        if (redundant == 0)
            return false;
        var fields = ImmutableArray.CreateBuilder<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)>();
        for (var part = 0; part < store.Access.Width; )
        {
            if ((redundant & (1 << part)) != 0)
            {
                part++;
                continue;
            }
            var start = part++;
            while (part < store.Access.Width && (redundant & (1 << part)) == 0)
                part++;
            if (
                !layout.TryResolveCoveredFields(
                    receiverType.Type,
                    false,
                    receiverType.Type.IsValueType,
                    address.Offset + start,
                    part - start,
                    out var covered
                ) || covered.Any(static f => f.Chain.Any(static member => Il2CppRuntimeLayout.IsExplicitLayout(member.DeclaringType)))
            )
                return false;
            fields.AddRange(covered);
        }
        // Keep at least one original access so the null/bounds fault remains at
        // this store. Overlapping reference fragments are omitted only if already
        // zero or overwritten by zero before any possible observation or trap.
        if (fields.Count == 0)
            return false;
        EmitZeroFieldStores(store.Address, receiver, null, false, fields.ToImmutable(), layout, ref nextId, instructions);
        return true;

        bool IsZero(IrValue value) =>
            constants.TryGetValue(value.Id, out var bits) && bits == 0
            || definitions.IsDefined(value) && definitions.GetDefinition(value).Instruction is IrNullConstant
            || instructions.Any(i => i is IrNullConstant n && n.Result == value || i is IrConstant { Bits: 0 } c && c.Result == value);

        bool SameStorage(IrValue candidate) =>
            candidate == receiver
            || definitions.IsDefined(receiver)
                && definitions.IsDefined(candidate)
                && definitions.GetDefinition(receiver).Instruction is IrArrayElementAddress original
                && definitions.GetDefinition(candidate).Instruction is IrArrayElementAddress other
                && original.Array == other.Array
                && original.Index == other.Index
                && original.ElementType == other.ElementType;

        int Scan(int direction)
        {
            var seen = 0;
            var zero = 0;
            // Earlier writes may already have been shortened in this pass. Read
            // the emitted prefix so two overlapping stores cannot both discard
            // the bytes that each expected the other to clear.
            for (
                var i = direction < 0 ? instructions.Count - 1 : index + 1;
                i >= 0 && (direction < 0 || i < block.Instructions.Length);
                i += direction
            )
            {
                var instruction = direction < 0 ? instructions[i] : block.Instructions[i];
                long offset;
                int width;
                bool cleared;
                switch (instruction)
                {
                    case IrFieldStore field
                        when SameStorage(field.Instance)
                            && field.FieldChain[..^1].All(static f => f.FieldType.IsValueType)
                            && !field.FieldChain.Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
                            && layout.TryGetInstanceFieldChainOffset(receiverType.Type, field.FieldChain, out offset):
                        width = layout.GetValueStorageSize(field.FieldChain[^1].FieldType);
                        cleared = IsZero(field.Value);
                        break;
                    case IrStore { Access.MemoryIndex: 0 } raw:
                        var written = AddressAnalysis.DecomposeMemoryAccess(raw.Access, raw.Pointer, definitions);
                        if (
                            written is not { Base: { } root, Index: null, Offset: >= 0 }
                            || !SameStorage(root)
                            || written.Offset > size - raw.Access.Width
                        )
                            return zero;
                        offset = written.Offset;
                        width = raw.Access.Width;
                        cleared = IsZero(raw.Value);
                        break;
                    case IrInitValue init when SameStorage(init.TargetAddress) && init.ValueType == receiverType.Type && init.ValueType.IsValueType:
                        offset = 0;
                        width = layout.GetValueStorageSize(init.ValueType);
                        cleared = true;
                        break;
                    case IrArrayElementAddress element when SameStorage(element.Result):
                        continue;
                    case IrFieldAddress field when SameStorage(field.Instance) && field.FieldChain[..^1].All(static f => f.FieldType.IsValueType):
                        continue;
                    default:
                        if (
                            !IrSemantics.HasSideEffects(instruction) && !IrSemantics.MayTrap(instruction)
                            || direction < 0 && instruction is IrLoad or IrFieldLoad or IrIndirectLoad or IrArrayLoad or IrArrayLength
                        )
                            continue;
                        return zero;
                }
                for (var part = 0; part < store.Access.Width; part++)
                {
                    var bit = 1 << part;
                    var at = address.Offset + part;
                    if ((seen & bit) != 0 || at < offset || at - offset >= width)
                        continue;
                    seen |= bit;
                    if (cleared)
                        zero |= bit;
                }
            }
            return zero;
        }
    }
}
