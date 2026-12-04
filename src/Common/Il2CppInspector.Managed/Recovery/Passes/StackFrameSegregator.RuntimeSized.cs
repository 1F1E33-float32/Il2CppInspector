using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    internal static (IrMethodBody Body, ImmutableArray<ManagedLocalSlot> Slots) Segregate(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        bool separateLifetimes = false,
        ImmutableArray<ManagedLocalSlot> existingSlots = default
    )
    {
        var slots = existingSlots.IsDefault ? ImmutableArray<ManagedLocalSlot>.Empty : existingSlots;
        var frameId = slots.Select(static s => s.FrameId).DefaultIfEmpty(-1).Max() + 1;
        if (frontend.StackPointerGlobalIndex is { } stackGlobal && frontend.StackPointerAlignment > 1)
        {
            var definitions = GuardAndHelperRewriter.BuildInstructionMap(body);
            var constants = ManagedTypePropagation.BuildConstantMap(body);
            var allocations = new Dictionary<int, ManagedLocalSlot>();
            ControlFlowGraph cfg = null;
            foreach (var block in body.Blocks)
            {
                IrValue? currentStack = null;
                for (var index = 0; index < block.Instructions.Length; index++)
                {
                    var instruction = block.Instructions[index];
                    if (instruction is IrGlobalRead { Index: var readGlobal } read && readGlobal == stackGlobal)
                        currentStack = read.Result;
                    else if (instruction is IrGlobalWrite { Index: var writeGlobal } write && writeGlobal == stackGlobal)
                        currentStack = write.Value;
                    else if (
                        instruction is IrNumeric { Operation: IrNumericOperation.Subtract, Inputs: [var basePointer, var size] } allocation
                        && (basePointer == currentStack || currentStack is null && IsCurrentStack(block.Id, basePointer, []))
                        && index + 1 < block.Instructions.Length
                        && block.Instructions[index + 1] is IrGlobalWrite { Index: var allocationGlobal, Value: var allocated }
                        && allocationGlobal == stackGlobal
                        && allocated == allocation.Result
                        && RuntimeAllocationType(size) is { } type
                    )
                    {
                        var slot = new ManagedLocalSlot(
                            slots.Length,
                            0,
                            type.ContainsGenericParameters ? 0 : layout.GetValueStorageSize(type),
                            type,
                            true,
                            frameId++
                        );
                        allocations.Add(allocation.Result.Id, slot);
                        slots = slots.Add(slot);
                    }
                }
            }

            bool IsCurrentStack(int blockId, IrValue pointer, HashSet<int> pending)
            {
                cfg ??= new ControlFlowGraph(body);
                if (!pending.Add(blockId))
                    return false;
                var predecessors = cfg.GetPredecessorIds(blockId);
                if (predecessors.IsEmpty)
                    return false;
                foreach (var predecessor in predecessors)
                {
                    var instructions = cfg.GetBlock(predecessor).Instructions;
                    IrValue? lastStack = null;
                    for (var index = instructions.Length - 1; index >= 0 && lastStack is null; index--)
                        lastStack = instructions[index] switch
                        {
                            IrGlobalRead read when read.Index == stackGlobal => read.Result,
                            IrGlobalWrite write when write.Index == stackGlobal => write.Value,
                            _ => null,
                        };
                    if (lastStack is { } value ? value != pointer : !IsCurrentStack(predecessor, pointer, pending))
                        return false;
                }
                pending.Remove(blockId);
                return true;
            }
            if (allocations.Count > 0)
            {
                var types = valueTypes.ToBuilder();
                body = body with
                {
                    Blocks =
                    [
                        .. body.Blocks.Select(block =>
                            block with
                            {
                                Instructions =
                                [
                                    .. block
                                        .Instructions.Where(i =>
                                            i is not IrGlobalWrite write || write.Index != stackGlobal || !allocations.ContainsKey(write.Value.Id)
                                        )
                                        .Select(i =>
                                        {
                                            if (i is not IrNumeric numeric || !allocations.TryGetValue(numeric.Result.Id, out var slot))
                                                return i;
                                            types[numeric.Result.Id] = ManagedValueType.StackSlot(slot.SlotIndex, slot.SlotType);
                                            return new IrSlotAddress(numeric.Address, slot.SlotIndex, slot.SlotType, numeric.Result);
                                        }),
                                ],
                            }
                        ),
                    ],
                };
                valueTypes = types.ToImmutable();
            }

            TypeInfo RuntimeAllocationType(IrValue value)
            {
                if (definitions.GetValueOrDefault(value.Id) is not IrNumeric { Operation: IrNumericOperation.And, Inputs: [var rounded, var mask] })
                    return null;
                if (!constants.TryGetValue(mask.Id, out var maskBits))
                {
                    (rounded, mask) = (mask, rounded);
                    if (!constants.TryGetValue(mask.Id, out maskBits))
                        return null;
                }
                var alignment = frontend.StackPointerAlignment;
                if (
                    maskBits != IrSemantics.MaskBits(unchecked((ulong)-alignment), value.Type)
                    || definitions.GetValueOrDefault(rounded.Id)
                        is not IrNumeric { Operation: IrNumericOperation.Add, Inputs: [var size, var adjustment] }
                )
                    return null;
                if (!constants.TryGetValue(adjustment.Id, out var padding))
                {
                    (size, adjustment) = (adjustment, size);
                    if (!constants.TryGetValue(adjustment.Id, out padding))
                        return null;
                }
                // Fully shared alloca reserves one actual T, rounded to the native
                // stack alignment. Its CLR local remains T, with an independent
                // frame identity and no guessed native byte size for open types.
                if (
                    padding != (ulong)alignment - 1
                    || definitions.GetValueOrDefault(size.Id)
                        is not IrLoad { Access: { MemoryIndex: 0, Width: 4, Offset: var offset }, Pointer: var klass }
                    || offset != layout.ClassStackSlotSizeOffset
                    || valueTypes[klass.Id] is not { IsExactClassPointer: true, Type: { } type }
                )
                    return null;
                return type;
            }
        }
        var (rewritten, fixedSlots) = SegregateFixedFrame(body, frontend, layout, valueTypes, separateLifetimes, slots.Length, frameId);
        return (rewritten, slots.AddRange(fixedSlots));
    }
}
