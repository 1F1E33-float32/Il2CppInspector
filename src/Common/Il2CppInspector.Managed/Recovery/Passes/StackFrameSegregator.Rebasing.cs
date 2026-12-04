using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    internal static IrMethodBody RebaseSlotAccesses(IrMethodBody body, ImmutableArray<ManagedLocalSlot> slots, Il2CppRuntimeLayout layout)
    {
        if (slots.IsEmpty)
            return body;
        var definitions = new DefUseIndex(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var slotsByIndex = slots.ToDictionary(static s => s.SlotIndex);
        var ambiguousFrames = new HashSet<int>();
        foreach (var frame in slots.Where(static s => s.FrameOffset >= 0).GroupBy(static s => s.FrameId))
        {
            var end = 0;
            foreach (var slot in frame.OrderBy(static s => s.FrameOffset))
            {
                if (slot.FrameOffset < end)
                    ambiguousFrames.Add(frame.Key);
                end = Math.Max(end, slot.FrameOffset + slot.ByteSize);
            }
        }
        var next = body.ValueCount;
        var changed = false;
        var blocks = body.Blocks.ToBuilder();
        for (var b = 0; b < blocks.Count; b++)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in blocks[b].Instructions)
            {
                if (instruction is not (IrLoad or IrStore))
                {
                    instructions.Add(instruction);
                    continue;
                }
                var access = instruction is IrLoad readAccess ? readAccess.Access : ((IrStore)instruction).Access;
                if (access.MemoryIndex != 0)
                {
                    instructions.Add(instruction);
                    continue;
                }
                var pointer = instruction is IrLoad read ? read.Pointer : ((IrStore)instruction).Pointer;
                var address = AddressAnalysis.DecomposeMemoryAccess(access, pointer, definitions);
                if (
                    address.Base is not { } root
                    || address.Index is not null
                    || definitions.GetDefinition(root).Instruction is not IrSlotAddress original
                    || !slotsByIndex.TryGetValue(original.SlotIndex, out var source)
                    || ambiguousFrames.Contains(source.FrameId)
                    || source.FrameOffset < 0
                    || address.Offset >= 0 && address.Offset <= source.ByteSize - access.Width
                )
                {
                    instructions.Add(instruction);
                    continue;
                }
                var start = source.FrameOffset + address.Offset;
                var end = start + access.Width;
                var targets = slots
                    .Where(s => s.FrameId == source.FrameId && s.FrameOffset >= 0 && s.FrameOffset < end && s.FrameOffset + s.ByteSize > start)
                    .OrderBy(static s => s.FrameOffset)
                    .ToArray();
                if (targets.Length == 1 && targets[0] is var target && target.FrameOffset <= start && target.FrameOffset + target.ByteSize >= end)
                {
                    var at = new IrValue(next++, pointer.Type);
                    instructions.Add(new IrSlotAddress(instruction.Address, target.SlotIndex, target.SlotType, at));
                    var adjusted = access with { Offset = (uint)(start - target.FrameOffset) };
                    instructions.Add(
                        instruction is IrLoad load
                            ? load with
                            {
                                Pointer = at,
                                Access = adjusted,
                            }
                            : ((IrStore)instruction) with
                            {
                                Pointer = at,
                                Access = adjusted,
                            }
                    );
                    changed = true;
                    continue;
                }
                // A late-inlined native clear can span several CLR locals. Split
                // it only along complete slots in the same original frame, with
                // exact coverage and no competing lifetime at any byte.
                var covered = start;
                foreach (var slot in targets)
                {
                    if (slot.FrameOffset != covered)
                        break;
                    covered += slot.ByteSize;
                }
                if (
                    targets.Length > 1
                    && covered == end
                    && targets.Sum(static s => s.ByteSize) == access.Width
                    && instruction is IrStore clear
                    && constants.TryGetValue(clear.Value.Id, out var bits)
                    && bits == 0
                )
                {
                    foreach (var slot in targets)
                    {
                        if (Il2CppRuntimeLayout.IsStructAggregate(slot.SlotType))
                        {
                            var at = new IrValue(next++, pointer.Type);
                            instructions.Add(new IrSlotAddress(clear.Address, slot.SlotIndex, slot.SlotType, at));
                            instructions.Add(new IrInitValue(clear.Address, at, slot.SlotType));
                        }
                        else
                        {
                            var value = new IrValue(next++, GuardAndHelperRewriter.ValueLoadIrType(slot.SlotType, layout.PointerSize));
                            instructions.Add(
                                !slot.SlotType.IsValueType && !slot.SlotType.IsPointer && !slot.SlotType.IsByRef
                                    ? new IrNullConstant(clear.Address, slot.SlotType, value)
                                    : new IrConstant(clear.Address, value, 0)
                            );
                            instructions.Add(new IrSlotStore(clear.Address, slot.SlotIndex, slot.SlotType, value));
                        }
                    }
                    changed = true;
                    continue;
                }
                instructions.Add(instruction);
            }
            blocks[b] = blocks[b] with { Instructions = instructions.ToImmutable() };
        }
        return changed ? body with { Blocks = blocks.ToImmutable(), ValueCount = next } : body;
    }
}
