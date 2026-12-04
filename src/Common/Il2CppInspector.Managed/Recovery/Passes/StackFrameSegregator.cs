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

/// <summary>Segregates non-escaping shadow-stack frame accesses into typed managed local variable slots.</summary>
internal static partial class StackFrameSegregator
{
    private readonly record struct TypedAccessHint(int Offset, int Size, TypeInfo Type, bool AddressTaken, bool OutputOnly = false);

    internal static IrMethodBody PromoteScalarSlots(IrMethodBody body, ImmutableArray<ManagedLocalSlot> slots = default)
    {
        var candidates = new Dictionary<int, IrType>();
        var addressed = new HashSet<int>();
        foreach (var instruction in body.Blocks.SelectMany(static b => b.Instructions))
        {
            if (instruction is IrSlotAddress address)
                addressed.Add(address.SlotIndex);
            else if (instruction is IrSlotLoad load)
            {
                if (
                    load.SlotType.FullName == "System.Int32" && load.Result.Type == IrType.Int32
                    || load.SlotType.FullName == "System.Int64" && load.Result.Type == IrType.Int64
                )
                    candidates[load.SlotIndex] = load.Result.Type;
            }
        }
        foreach (var slot in addressed)
            candidates.Remove(slot);
        if (candidates.Count > 0)
        {
            var uses = new DefUseIndex(body);
            var nativeFrames = new Dictionary<IrInstruction, HashSet<int>>(ReferenceEqualityComparer.Instance);
            var framesBySlot = slots.IsDefault ? [] : slots.ToDictionary(static s => s.SlotIndex, static s => s.FrameId);
            foreach (var call in body.Blocks.SelectMany(static b => b.Instructions).Where(static i => i is IrDirectCall or IrIndirectCall))
            foreach (var operand in IrSemantics.GetOperands(call))
            {
                var pointer = AddressAnalysis.DecomposePointer(operand, uses);
                if (pointer.Base is not { } root || uses.GetDefinition(root).Instruction is not IrSlotAddress address)
                    continue;
                if (!framesBySlot.TryGetValue(address.SlotIndex, out var frame))
                    return body;
                if (!nativeFrames.TryGetValue(call, out var frames))
                    nativeFrames.Add(call, frames = []);
                frames.Add(frame);
            }
            // An unexpanded native helper can access adjacent cells through one
            // slot address. A load before that call, or after an explicit overwrite,
            // still has a valid SSA value; a load of possibly changed bytes does not.
            if (nativeFrames.Count > 0)
            {
                var frameSlots = framesBySlot
                    .Where(p => candidates.ContainsKey(p.Key))
                    .GroupBy(static p => p.Value)
                    .ToDictionary(static g => g.Key, static g => g.Select(static p => p.Key).ToArray());
                var cfg = new ControlFlowGraph(body);
                var outgoing = body.Blocks.ToDictionary(static b => b.Id, static _ => new HashSet<int>());
                bool changed;
                do
                {
                    changed = false;
                    foreach (var id in cfg.ReversePostOrder)
                    {
                        var state = Incoming(id);
                        foreach (var instruction in cfg.GetBlock(id).Instructions)
                            Transfer(instruction, state);
                        if (!state.SetEquals(outgoing[id]))
                        {
                            outgoing[id] = state;
                            changed = true;
                        }
                    }
                } while (changed);
                foreach (var id in cfg.ReversePostOrder)
                {
                    var state = Incoming(id);
                    foreach (var instruction in cfg.GetBlock(id).Instructions)
                    {
                        if (instruction is IrSlotLoad load && state.Contains(load.SlotIndex))
                            candidates.Remove(load.SlotIndex);
                        Transfer(instruction, state);
                    }
                }

                HashSet<int> Incoming(int id) => [.. cfg.GetPredecessorIds(id).SelectMany(p => outgoing[p])];

                void Transfer(IrInstruction instruction, HashSet<int> state)
                {
                    if (nativeFrames.TryGetValue(instruction, out var frames))
                        foreach (var frame in frames)
                            if (frameSlots.TryGetValue(frame, out var members))
                                state.UnionWith(members);
                    if (instruction is IrSlotStore store)
                        state.Remove(store.SlotIndex);
                }
            }
        }
        foreach (var instruction in body.Blocks.SelectMany(static b => b.Instructions))
        {
            if (instruction is IrSlotStore store && candidates.TryGetValue(store.SlotIndex, out var type) && store.Value.Type != type)
                candidates.Remove(store.SlotIndex);
        }
        if (candidates.Count == 0)
            return body;
        var locals = ImmutableArray.CreateBuilder<IrLocalGroup>();
        for (var index = 0; index < body.Signature.Parameters.Length; index++)
            locals.Add(new((uint)index, 1, body.Signature.Parameters[index], true));
        var indices = new Dictionary<int, uint>();
        var next = (uint)body.Signature.Parameters.Length;
        foreach (var (slot, type) in candidates)
        {
            indices.Add(slot, next);
            locals.Add(new(next++, 1, type, false));
        }
        // A scalar slot whose address never escapes has the same semantics as an
        // SSA local, including loop joins and zero initialization. Promotion exposes
        // packed-word provenance that would otherwise be hidden by spill reloads.
        return MethodSimplifier.Simplify(
            body with
            {
                Locals = locals.ToImmutable(),
                Blocks =
                [
                    .. body.Blocks.Select(b =>
                        b with
                        {
                            Parameters = b.Id == body.Blocks[0].Id ? [] : b.Parameters,
                            Instructions =
                            [
                                .. b.Id == body.Blocks[0].Id
                                    ? b.Parameters.Select((p, index) => (IrInstruction)new IrLocalRead(b.Terminator.Address, (uint)index, p))
                                    : [],
                                .. b.Instructions.Select(i =>
                                    i switch
                                    {
                                        IrSlotLoad load when indices.TryGetValue(load.SlotIndex, out var index) => (IrInstruction)
                                            new IrLocalRead(load.Address, index, load.Result),
                                        IrSlotStore store when indices.TryGetValue(store.SlotIndex, out var index) => new IrLocalWrite(
                                            store.Address,
                                            index,
                                            store.Value
                                        ),
                                        _ => i,
                                    }
                                ),
                            ],
                        }
                    ),
                ],
            }
        );
    }

    private static (IrMethodBody Body, ImmutableArray<ManagedLocalSlot> Slots) SegregateFixedFrame(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        bool separateLifetimes,
        int firstSlot,
        int frameId
    )
    {
        if (frontend.StackPointerGlobalIndex is not { } spGlobal || body.Blocks.IsEmpty)
            return (body, []);

        var entry = body.Blocks[0];
        var spReads = body.Blocks.SelectMany(static b => b.Instructions).OfType<IrGlobalRead>().Where(g => g.Index == spGlobal).ToArray();
        if (spReads.Length != 1 || !entry.Instructions.Contains(spReads[0]))
            return (body, []);

        var spOld = spReads[0].Result;
        var maxVal = Math.Max(body.ValueCount - 1, ManagedTypePropagation.ComputeMaxValueId(body));
        var normalizedBody = body.ValueCount <= maxVal ? body with { ValueCount = maxVal + 1 } : body;
        var defUse = new DefUseIndex(normalizedBody);
        var spWrites = normalizedBody.Blocks.SelectMany(static b => b.Instructions).OfType<IrGlobalWrite>().Where(g => g.Index == spGlobal).ToArray();
        if (
            spWrites.All(w => w.Value == spOld)
            && defUse
                .GetUses(spOld)
                .All(u =>
                    u.Kind == ValueUseKind.InstructionOperand
                    && normalizedBody.Blocks.Single(b => b.Id == u.BlockId).Instructions[u.InstructionIndex]
                        is IrGlobalWrite { Index: var index, Value: var value }
                    && index == spGlobal
                    && value == spOld
                )
        )
        {
            // Once all runtime-sized allocations are CLR locals, only the saved
            // incoming SP and its epilogues can remain. No fixed frame exists.
            return (
                normalizedBody with
                {
                    Blocks =
                    [
                        .. normalizedBody.Blocks.Select(b =>
                            b with
                            {
                                Instructions =
                                [
                                    .. b.Instructions.Where(i => !ReferenceEquals(i, spReads[0]) && !(i is IrGlobalWrite w && w.Index == spGlobal)),
                                ],
                            }
                        ),
                    ],
                },
                []
            );
        }
        var alignment = frontend.StackPointerAlignment;
        if (alignment > 1)
        {
            var rewrittenOrs = new Dictionary<int, IrNumeric>();
            foreach (var numeric in normalizedBody.Blocks.SelectMany(static b => b.Instructions).OfType<IrNumeric>())
            {
                if (numeric.Operation != IrNumericOperation.Or || numeric.Inputs is not [var pointer, var bits])
                    continue;
                if (defUse.GetDefinition(pointer).Instruction is IrConstant)
                    (pointer, bits) = (bits, pointer);
                if (defUse.GetDefinition(bits).Instruction is not IrConstant mask || mask.Bits >= (ulong)alignment)
                    continue;
                var address = AddressAnalysis.DecomposePointer(pointer, defUse);
                if (address.Base != spOld || address.Index is not null || ((ulong)address.Offset & mask.Bits) != 0)
                    continue;
                // Within the ABI alignment bits, OR is addition only when the
                // selected bits of the already-offset stack address are zero.
                rewrittenOrs.Add(numeric.Result.Id, numeric with { Operation = IrNumericOperation.Add, Inputs = [pointer, bits] });
            }
            if (rewrittenOrs.Count > 0)
                return (
                    normalizedBody with
                    {
                        Blocks =
                        [
                            .. normalizedBody.Blocks.Select(b =>
                                b with
                                {
                                    Instructions =
                                    [
                                        .. b.Instructions.Select(i =>
                                            i is IrNumeric n && rewrittenOrs.TryGetValue(n.Result.Id, out var replacement) ? replacement : i
                                        ),
                                    ],
                                }
                            ),
                        ],
                    },
                    []
                );
        }
        IrValue? framePtr = null;
        var frameSize = 0;
        if (spWrites.Length > 0)
        {
            var prologueWrite = entry.Instructions.OfType<IrGlobalWrite>().FirstOrDefault(g => g.Index == spGlobal);
            if (prologueWrite is null)
                return (body, []);

            var prologueAddr = AddressAnalysis.DecomposePointer(prologueWrite.Value, defUse);
            if (prologueAddr.Base != spOld || prologueAddr.Index is not null || prologueAddr.Offset >= 0 || prologueAddr.Offset < -0x100000)
                return (body, []);

            framePtr = prologueWrite.Value;
            frameSize = (int)(-prologueAddr.Offset);

            foreach (var write in spWrites)
            {
                if (ReferenceEquals(write, prologueWrite) || write.Value == spOld)
                    continue;
                // Wasm epilogues can restore SP as frameBase + frameSize.
                var restored = AddressAnalysis.DecomposePointer(write.Value, defUse);
                if (restored.Base != spOld || restored.Index is not null || restored.Offset != 0)
                    return (body, []);
            }
        }

        // Map every stack-derived SSA value to its normalized frame offset (0 = bottom of frame).
        var stackOffsets = new Dictionary<int, long>();
        if (framePtr is { } fp)
        {
            stackOffsets[fp.Id] = 0;
            stackOffsets[spOld.Id] = frameSize;
        }
        else
        {
            // Leaf red-zone frame without global.set: find deepest negative offset from spOld.
            long minNegative = 0;
            foreach (var inst in normalizedBody.Blocks.SelectMany(static b => b.Instructions))
            {
                if (inst is IrLoad ld)
                {
                    var c = AddressAnalysis.DecomposeMemoryAccess(ld.Access, ld.Pointer, defUse);
                    if (c.Base == spOld && c.Index is null && c.Offset < minNegative)
                        minNegative = c.Offset;
                }
                else if (inst is IrStore st)
                {
                    var c = AddressAnalysis.DecomposeMemoryAccess(st.Access, st.Pointer, defUse);
                    if (c.Base == spOld && c.Index is null && c.Offset < minNegative)
                        minNegative = c.Offset;
                }
                else if (inst is IrIndirectLoad or IrIndirectStore or IrInitValue)
                {
                    var ptr = inst switch
                    {
                        IrIndirectLoad ild => ild.AddressOperand,
                        IrIndirectStore ist => ist.AddressOperand,
                        _ => ((IrInitValue)inst).TargetAddress,
                    };
                    var c = AddressAnalysis.DecomposePointer(ptr, defUse);
                    if (c.Base == spOld && c.Index is null && c.Offset < minNegative)
                        minNegative = c.Offset;
                }
            }
            if (minNegative >= 0 || minNegative < -0x100000)
                return (body, []);
            frameSize = (int)(-minNegative);
            stackOffsets[spOld.Id] = frameSize;
        }

        var constants = ManagedTypePropagation.BuildConstantMap(normalizedBody);
        foreach (var inst in normalizedBody.Blocks.SelectMany(static b => b.Instructions))
        {
            if (
                inst is IrDirectCall { Arguments.Length: 3, Results: [var copyRes] } copyCall
                && copyCall.Target.ManagedMethods.IsEmpty
                && stackOffsets.TryGetValue(copyCall.Arguments[0].Id, out var copyDstOff)
                && frontend.TryIdentifyHelper(copyCall.Target, layout.HelperHints, out var copyHelper)
                && copyHelper.Kind is RuntimeHelperKind.MemoryCopy or RuntimeHelperKind.MemoryMove or RuntimeHelperKind.MemoryZero
            )
            {
                stackOffsets[copyRes.Id] = copyDstOff;
                continue;
            }
            foreach (var res in IrSemantics.GetResults(inst))
            {
                var classified = AddressAnalysis.DecomposePointer(res, defUse);
                if (classified.Base is not { } baseVal || !stackOffsets.TryGetValue(baseVal.Id, out var baseOffset))
                    continue;
                if (classified.Index is not null)
                    return (body, []);
                stackOffsets[res.Id] = baseOffset + classified.Offset;
            }
        }

        var hints = new List<TypedAccessHint>();
        var pointerSpills = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
        var rawAccesses = new List<(int Offset, int Width, TypeInfo ValueHint)>();
        var memoryUses = new Dictionary<IrInstruction, ImmutableArray<StackMemoryAccess>>(ReferenceEqualityComparer.Instance);
        var memoryHints = new Dictionary<IrInstruction, ImmutableArray<TypedAccessHint>>(ReferenceEqualityComparer.Instance);

        // Pass 1: collect all direct stack loads and stores and check for escaping stores.
        foreach (var block in normalizedBody.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                if (inst is IrLoad load && stackOffsets.TryGetValue(load.Pointer.Id, out var loadBase))
                {
                    var off = loadBase + load.Access.Offset;
                    if (load.Access.MemoryIndex != 0 || off < 0 || off + load.Access.Width > frameSize)
                        return (body, []);
                    var loadedHint = InferScalarTypeFromAccess(load.Access, load.Result.Type, layout);
                    rawAccesses.Add(((int)off, load.Access.Width, loadedHint));
                    memoryUses.Add(inst, [new((int)off, load.Access.Width, true, false)]);
                    memoryHints.Add(inst, [new((int)off, load.Access.Width, loadedHint, false)]);
                }
                else if (inst is IrStore store && stackOffsets.TryGetValue(store.Pointer.Id, out var storeBase))
                {
                    if (stackOffsets.ContainsKey(store.Value.Id))
                        pointerSpills.Add(store);
                    var off = storeBase + store.Access.Offset;
                    if (store.Access.MemoryIndex != 0 || off < 0 || off + store.Access.Width > frameSize)
                        return (body, []);
                    var valType = GetType(valueTypes, store.Value);
                    var storeHint =
                        valType.Kind == ManagedValueKind.ObjectReference && valType.Type is not null ? valType.Type
                        : valType.Kind is ManagedValueKind.Scalar or ManagedValueKind.Value
                        && valType.Type is not null
                        && layout.GetValueStorageSize(valType.Type) == store.Access.Width
                            ? valType.Type
                        : InferScalarTypeFromAccess(store.Access, store.Value.Type, layout);
                    rawAccesses.Add(((int)off, store.Access.Width, storeHint));
                    memoryUses.Add(inst, [new((int)off, store.Access.Width, false, true)]);
                    memoryHints.Add(inst, [new((int)off, store.Access.Width, storeHint, false)]);
                }
            }
        }

        // Pass 2: verify that no stack-derived pointer escapes and collect typed call/helper slot intervals.
        foreach (var block in normalizedBody.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                if (inst is IrGlobalWrite gw && gw.Index == spGlobal)
                    continue;
                if (
                    inst is IrNumeric { Operation: IrNumericOperation.Add or IrNumericOperation.Subtract } num
                    && stackOffsets.ContainsKey(num.Result.Id)
                )
                {
                    var stackInputs = num.Inputs.Count(v => stackOffsets.ContainsKey(v.Id));
                    if (stackInputs > 1)
                        return (body, []);
                    continue;
                }
                if (inst is IrLoad ld && stackOffsets.ContainsKey(ld.Pointer.Id))
                    continue;
                if (inst is IrStore st && stackOffsets.ContainsKey(st.Pointer.Id))
                    continue;

                var operands = IrSemantics.GetOperands(inst);
                if (!operands.Any(v => stackOffsets.ContainsKey(v.Id)))
                    continue;

                var firstHint = hints.Count;
                if (!TryValidateAndCollectCallStackUses(inst, frontend, layout, valueTypes, constants, stackOffsets, frameSize, rawAccesses, hints))
                    return (body, []);
                memoryHints.Add(inst, [.. hints.Skip(firstHint)]);
                if (TryGetBulkMemoryStackAccesses(inst, frontend, layout, constants, stackOffsets, out var bulkAccesses))
                {
                    if (!bulkAccesses.IsEmpty)
                        memoryUses.Add(inst, bulkAccesses);
                }
                else
                {
                    memoryUses.Add(
                        inst,
                        hints.Count == firstHint
                        || inst is IrDirectCall { Target.ManagedMethods.Length: > 1 } sharedCall
                            && ManagedTypePropagation.TryResolveDirectCallee(sharedCall, frontend, valueTypes.AsSpan()) is null
                            ? [new(0, frameSize, true, true)]
                            :
                            [
                                .. hints
                                    .Skip(firstHint)
                                    .Select(h => new StackMemoryAccess(
                                        h.Offset,
                                        h.Size,
                                        !h.OutputOnly && inst is not (IrIndirectStore or IrInitValue),
                                        inst is not IrIndirectLoad
                                    )),
                            ]
                    );
                }
            }

            foreach (var termOp in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
            {
                if (stackOffsets.ContainsKey(termOp.Id))
                    return (body, []);
            }
            foreach (var edge in IrSemantics.GetEdges(block.Terminator))
            {
                if (edge.Arguments.Any(a => stackOffsets.ContainsKey(a.Id)))
                    return (body, []);
            }
        }

        if (hints.Count == 0 && rawAccesses.Count == 0 && spWrites.Length == 0)
            return (body, []);

        if (pointerSpills.Count > 0)
        {
            // Invoker argument vectors can become write-only after the call is
            // recovered. Remove pointer spills only when no frame access observes
            // their cells; observed pointers still require alias analysis.
            if (
                pointerSpills.Any(spill =>
                    memoryUses.Values.Any(accesses =>
                        accesses.Any(access =>
                            access.Reads
                            && access.Offset < memoryUses[spill][0].Offset + memoryUses[spill][0].Width
                            && memoryUses[spill][0].Offset < access.Offset + access.Width
                        )
                    )
                )
            )
                return (body, []);
            return (
                DeadCodeEliminator.Eliminate(
                    normalizedBody with
                    {
                        Blocks =
                        [
                            .. normalizedBody.Blocks.Select(block =>
                                block with
                                {
                                    Instructions = [.. block.Instructions.Where(i => !pointerSpills.Contains(i))],
                                }
                            ),
                        ],
                    }
                ),
                []
            );
        }

        CollectCopyHints(
            normalizedBody,
            defUse,
            memoryUses,
            memoryHints,
            stackOffsets,
            constants,
            valueTypes,
            frameSize,
            frontend,
            layout,
            hints,
            separateLifetimes
        );

        var promoted = PromoteFrameMemory(normalizedBody, memoryUses, layout, defUse, valueTypes, separateLifetimes);
        if (!ReferenceEquals(promoted, normalizedBody))
        {
            // Forwarding exposes the original SSA value (and its managed type), so
            // rerun type propagation before assigning physical offsets to CLR locals.
            return (promoted, []);
        }

        Dictionary<IrInstruction, ImmutableArray<ManagedLocalSlot>> lifetimeSlots = null;
        var splitScalars = SplitWideScalarStores(normalizedBody, hints, memoryUses, layout, valueTypes);
        if (!ReferenceEquals(splitScalars, normalizedBody))
            return (splitScalars, []);
        if (
            (
                !TryPartitionSlots(hints, rawAccesses, frameSize, layout, out var slots)
                || !CanRewriteAllFrameAccesses(normalizedBody, spGlobal, slots, stackOffsets, constants, frontend, layout, null)
            )
            && (
                !separateLifetimes
                || !TryPartitionLifetimes(normalizedBody, memoryUses, memoryHints, frameSize, layout, out slots, out lifetimeSlots)
                || !CanRewriteAllFrameAccesses(normalizedBody, spGlobal, slots, stackOffsets, constants, frontend, layout, lifetimeSlots)
            )
        )
            return (body, []);

        if (firstSlot != 0 || frameId != 0)
        {
            var remapped = slots.ToDictionary(
                static slot => slot.SlotIndex,
                slot => slot with { SlotIndex = slot.SlotIndex + firstSlot, FrameId = slot.FrameId + frameId }
            );
            slots = [.. slots.Select(slot => remapped[slot.SlotIndex])];
            if (lifetimeSlots is not null)
                foreach (var instruction in lifetimeSlots.Keys.ToArray())
                    lifetimeSlots[instruction] = [.. lifetimeSlots[instruction].Select(slot => remapped[slot.SlotIndex])];
        }
        var rewritten = RewriteFrameAccesses(normalizedBody, spGlobal, slots, stackOffsets, constants, layout, lifetimeSlots);
        var cleaned = DeadCodeEliminator.Eliminate(rewritten);
        return (cleaned, slots);
    }

    private static bool TryValidateAndCollectCallStackUses(
        IrInstruction inst,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        Dictionary<int, ulong> constants,
        Dictionary<int, long> stackOffsets,
        int frameSize,
        List<(int Offset, int Width, TypeInfo ValueHint)> rawAccesses,
        List<TypedAccessHint> hints
    )
    {
        // Earlier recovery rounds may already have replaced native calls and copies.
        // Their typed address operands carry the same slot bounds as ABI arguments.
        switch (inst)
        {
            case IrIndirectLoad load:
                return CollectTypedAddress(load.AddressOperand, load.ValueType);
            case IrIndirectStore store:
                return !stackOffsets.ContainsKey(store.Value.Id) && CollectTypedAddress(store.AddressOperand, store.ValueType);
            case IrInitValue init:
                return CollectTypedAddress(init.TargetAddress, init.ValueType);
            case IrFieldLoad load:
                return load.FieldChain[0].DeclaringType.IsValueType && CollectTypedAddress(load.Instance, load.FieldChain[0].DeclaringType);
            case IrFieldAddress address:
                return address.FieldChain[0].DeclaringType.IsValueType && CollectTypedAddress(address.Instance, address.FieldChain[0].DeclaringType);
            case IrFieldStore store:
                return !stackOffsets.ContainsKey(store.Value.Id)
                    && store.FieldChain[0].DeclaringType.IsValueType
                    && CollectTypedAddress(store.Instance, store.FieldChain[0].DeclaringType);
            case IrManagedCall call:
                if (
                    call.Receiver is { } receiver
                    && stackOffsets.ContainsKey(receiver.Id)
                    && (!call.Method.DeclaringType.IsValueType || !CollectTypedAddress(receiver, call.Method.DeclaringType))
                )
                    return false;
                for (var i = 0; i < call.Arguments.Length; i++)
                {
                    if (!stackOffsets.ContainsKey(call.Arguments[i].Id))
                        continue;
                    var type = call.Method.DeclaredParameters[i].ParameterType;
                    if (!type.IsByRef || !CollectTypedAddress(call.Arguments[i], type.ElementType))
                        return false;
                }
                return true;
        }

        if (inst is IrStorage { Operation: IrStorageOperation.MemoryFill } fill && fill.Arguments.Length == 3)
        {
            if (stackOffsets.ContainsKey(fill.Arguments[1].Id) || stackOffsets.ContainsKey(fill.Arguments[2].Id))
                return false;
            return stackOffsets.TryGetValue(fill.Arguments[0].Id, out var dstOff)
                && constants.TryGetValue(fill.Arguments[1].Id, out var fillVal)
                && fillVal == 0
                && constants.TryGetValue(fill.Arguments[2].Id, out var fillLen)
                && dstOff >= 0
                && dstOff + (long)fillLen <= frameSize;
        }

        if (inst is IrStorage { Operation: IrStorageOperation.MemoryCopy } copy && copy.Arguments.Length == 3)
        {
            if (stackOffsets.ContainsKey(copy.Arguments[2].Id) || !constants.TryGetValue(copy.Arguments[2].Id, out var copyLen))
                return false;
            for (var i = 0; i < 2; i++)
            {
                if (stackOffsets.TryGetValue(copy.Arguments[i].Id, out var off) && (off < 0 || off + (long)copyLen > frameSize))
                    return false;
            }
            return true;
        }

        if (inst is IrDirectCall directCall)
            return TryValidateDirectCallStackUses(directCall, frontend, layout, valueTypes, constants, stackOffsets, frameSize, rawAccesses, hints);

        if (inst is IrIndirectCall indirectCall)
            return TryValidateIndirectCallStackUses(
                indirectCall.Slot,
                indirectCall.Arguments,
                frontend,
                layout,
                valueTypes,
                stackOffsets,
                frameSize,
                hints
            );

        return false;

        bool CollectTypedAddress(IrValue pointer, TypeInfo type)
        {
            if (!stackOffsets.TryGetValue(pointer.Id, out var offset))
                return true;
            var size = layout.GetValueStorageSize(type);
            if (size <= 0 || offset < 0 || offset + size > frameSize)
                return false;
            hints.Add(new((int)offset, size, type, true));
            return true;
        }
    }

    private static bool TryValidateDirectCallStackUses(
        IrDirectCall call,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        Dictionary<int, ulong> constants,
        Dictionary<int, long> stackOffsets,
        int frameSize,
        List<(int Offset, int Width, TypeInfo ValueHint)> rawAccesses,
        List<TypedAccessHint> hints
    )
    {
        if (!call.Target.ManagedMethods.IsEmpty)
        {
            var callee = ManagedTypePropagation.TryResolveDirectCallee(call, frontend, valueTypes.AsSpan());
            if (callee is not null)
                return TryValidateManagedAbiArgs(callee, call.Arguments, frontend, layout, stackOffsets, frameSize, hints);

            // An ICF-shared call cannot assign the first candidate's type to the
            // frame. Only hints shared by every viable ABI can constrain a slot.
            List<TypedAccessHint> common = null;
            foreach (var candidate in call.Target.ManagedMethods)
            {
                var candidateHints = new List<TypedAccessHint>();
                if (!TryValidateManagedAbiArgs(candidate, call.Arguments, frontend, layout, stackOffsets, frameSize, candidateHints))
                    continue;
                if (common is null)
                    common = candidateHints;
                else
                    common.RemoveAll(h =>
                        !candidateHints.Any(c => c.Offset == h.Offset && c.Size == h.Size && Il2CppRuntimeLayout.TypesMatch(c.Type, h.Type))
                    );
            }
            if (common is null)
                return false;
            hints.AddRange(common);
            return true;
        }

        if (!frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper))
            return false;

        switch (helper.Kind)
        {
            case RuntimeHelperKind.ValueBox when call.Arguments.Length == 2:
                if (stackOffsets.ContainsKey(call.Arguments[0].Id) || !stackOffsets.TryGetValue(call.Arguments[1].Id, out var boxOff))
                    return false;
                if (GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { } boxType })
                {
                    var size = layout.GetValueStorageSize(boxType);
                    if (size <= 0 || boxOff < 0 || boxOff + size > frameSize)
                        return false;
                    hints.Add(new((int)boxOff, size, boxType, true));
                    return true;
                }
                // Primitive classes stored in BSS il2cpp_defaults are not in MetadataUsages; infer from matching scalar stack store.
                var matchingRaw = rawAccesses.FirstOrDefault(r => r.Offset == (int)boxOff && r.ValueHint is { IsValueType: true });
                if (matchingRaw.ValueHint is not null)
                {
                    hints.Add(new((int)boxOff, matchingRaw.Width, matchingRaw.ValueHint, true));
                    return true;
                }
                return false;

            case RuntimeHelperKind.NullableUnbox when call.Arguments.Length == 3:
                TypeInfo nullableType = null;
                foreach (var arg in call.Arguments)
                {
                    if (GetType(valueTypes, arg) is { Kind: ManagedValueKind.ClassPointer, Type: { } nt })
                        nullableType = nt;
                }
                if (nullableType is null)
                    return false;
                var nSize = layout.GetValueStorageSize(nullableType);
                if (nSize <= 0)
                    return false;
                var stackCount = 0;
                foreach (var arg in call.Arguments)
                {
                    if (!stackOffsets.TryGetValue(arg.Id, out var uOff))
                        continue;
                    if (uOff < 0 || uOff + nSize > frameSize)
                        return false;
                    hints.Add(new((int)uOff, nSize, nullableType, true));
                    stackCount++;
                }
                return stackCount == 1;

            case RuntimeHelperKind.MemoryZero when call.Arguments.Length == 3:
                if (stackOffsets.ContainsKey(call.Arguments[1].Id) || stackOffsets.ContainsKey(call.Arguments[2].Id))
                    return false;
                return stackOffsets.TryGetValue(call.Arguments[0].Id, out var zeroOff)
                    && constants.TryGetValue(call.Arguments[1].Id, out var zVal)
                    && zVal == 0
                    && constants.TryGetValue(call.Arguments[2].Id, out var zLen)
                    && zeroOff >= 0
                    && zeroOff + (long)zLen <= frameSize;

            case RuntimeHelperKind.MemoryMove when call.Arguments.Length == 3:
            case RuntimeHelperKind.MemoryCopy when call.Arguments.Length == 3:
                if (stackOffsets.ContainsKey(call.Arguments[2].Id) || !constants.TryGetValue(call.Arguments[2].Id, out var cLen))
                    return false;
                for (var i = 0; i < 2; i++)
                {
                    if (stackOffsets.TryGetValue(call.Arguments[i].Id, out var cOff) && (cOff < 0 || cOff + (long)cLen > frameSize))
                        return false;
                }
                return true;

            case RuntimeHelperKind.EmscriptenInvoke when call.Arguments.Length >= 1:
                if (stackOffsets.ContainsKey(call.Arguments[0].Id))
                    return false;
                if (
                    constants.TryGetValue(call.Arguments[0].Id, out var slotIdx)
                    && frontend.TryResolveIndirectTarget(0, slotIdx, out var resolvedTarget)
                )
                {
                    var innerArgs = call.Arguments[1..];
                    var innerSig = new IrSignature([.. innerArgs.Select(static a => a.Type)], [.. call.Results.Select(static r => r.Type)]);
                    var unwrapped = new IrDirectCall(call.Address, resolvedTarget, innerSig, innerArgs, call.Results, call.IsTailCall);
                    return TryValidateDirectCallStackUses(
                        unwrapped,
                        frontend,
                        layout,
                        valueTypes,
                        constants,
                        stackOffsets,
                        frameSize,
                        rawAccesses,
                        hints
                    );
                }
                return TryValidateIndirectCallStackUses(
                    call.Arguments[0],
                    call.Arguments[1..],
                    frontend,
                    layout,
                    valueTypes,
                    stackOffsets,
                    frameSize,
                    hints
                );

            default:
                return false;
        }
    }

    private static bool TryValidateIndirectCallStackUses(
        IrValue slotOperand,
        ImmutableArray<IrValue> arguments,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        Dictionary<int, long> stackOffsets,
        int frameSize,
        List<TypedAccessHint> hints
    )
    {
        if (stackOffsets.ContainsKey(slotOperand.Id))
            return false;

        MethodBase targetMethod = null;
        var slotType = GetType(valueTypes, slotOperand);
        if (slotType.Kind == ManagedValueKind.MethodCodePointer)
            targetMethod = slotType.Method;
        if (slotType.Kind == ManagedValueKind.VTableMethodPointer)
        {
            if (slotType.IsInterfaceMethodPointer)
                layout.TryResolveInterfaceSlot(slotType.Type, slotType.Index, out targetMethod);
            else
                targetMethod = layout.ResolveVirtualMethodBySlot(slotType.Type, slotType.Index);
        }
        if (
            targetMethod is null
            && arguments.Length >= 2
            && GetType(valueTypes, arguments[^1]) is { Kind: ManagedValueKind.MethodPointer, Method: { } m }
        )
            targetMethod = m;
        if (
            targetMethod is null
            && arguments.Length >= 1
            && GetType(valueTypes, arguments[0]) is { Kind: ManagedValueKind.ObjectReference, Type: { } delType }
            && Il2CppRuntimeLayout.TryResolveDelegateInvoke(delType, out var invokeMethod)
        )
        {
            targetMethod = invokeMethod;
        }

        return targetMethod is not null && TryValidateManagedAbiArgs(targetMethod, arguments, frontend, layout, stackOffsets, frameSize, hints);
    }

    private static bool TryValidateManagedAbiArgs(
        MethodBase callee,
        ImmutableArray<IrValue> arguments,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        Dictionary<int, long> stackOffsets,
        int frameSize,
        List<TypedAccessHint> hints
    )
    {
        if (!frontend.TryDescribeCallSignature(callee, out var sig) || sig.Parameters.Length != arguments.Length)
            return false;

        for (var i = 0; i < arguments.Length; i++)
        {
            if (!stackOffsets.TryGetValue(arguments[i].Id, out var off))
                continue;
            var binding = sig.Parameters[i];
            if (!binding.PassedByAddress || binding.Role == AbiParameterRole.MethodInfo || binding.ManagedType is null)
                return false;

            var slotType = binding.ManagedType.IsByRef || binding.ManagedType.IsPointer ? binding.ManagedType.ElementType : binding.ManagedType;
            var size = layout.GetValueStorageSize(slotType);
            if (size <= 0 || off < 0 || off + size > frameSize)
                return false;
            hints.Add(new((int)off, size, slotType, true, binding.Role == AbiParameterRole.ReturnBuffer));
        }
        return true;
    }

    private static bool TryPartitionSlots(
        List<TypedAccessHint> hints,
        List<(int Offset, int Width, TypeInfo ValueHint)> rawAccesses,
        int frameSize,
        Il2CppRuntimeLayout layout,
        out ImmutableArray<ManagedLocalSlot> slots
    )
    {
        slots = [];
        var chosen = new List<(int Offset, int Size, TypeInfo Type, bool AddressTaken)>();

        foreach (var hint in hints.OrderBy(static h => h.Offset).ThenByDescending(static h => h.Size))
        {
            var containingIdx = chosen.FindIndex(s => hint.Offset >= s.Offset && hint.Offset + hint.Size <= s.Offset + s.Size);
            if (containingIdx >= 0)
            {
                var existing = chosen[containingIdx];
                if (
                    hint.Offset == existing.Offset
                    && hint.Size == existing.Size
                    && !Il2CppRuntimeLayout.TypesMatch(hint.Type, existing.Type)
                    && layout.TryResolveInstanceFieldChain(hint.Type, true, 0, existing.Size, existing.Type, out var wrapped)
                    && Il2CppRuntimeLayout.TypesMatch(wrapped[^1].FieldType, existing.Type)
                )
                {
                    chosen[containingIdx] = (hint.Offset, hint.Size, hint.Type, true);
                    continue;
                }
                if (
                    !(hint.Offset == existing.Offset && Il2CppRuntimeLayout.TypesMatch(hint.Type, existing.Type))
                    && (
                        !layout.TryResolveInstanceFieldChain(existing.Type, true, hint.Offset - existing.Offset, hint.Size, hint.Type, out var fields)
                        || !Il2CppRuntimeLayout.TypesMatch(fields[^1].FieldType, hint.Type)
                    )
                )
                    return false;
                chosen[containingIdx] = existing with { AddressTaken = true };
                continue;
            }

            if (chosen.Any(s => IntervalsOverlap(hint.Offset, hint.Size, s.Offset, s.Size)))
                return false;

            chosen.Add((hint.Offset, hint.Size, hint.Type, hint.AddressTaken));
        }

        foreach (var access in rawAccesses.OrderBy(static a => a.Offset).ThenByDescending(static a => a.Width))
        {
            if (access.Offset < 0 || access.Offset + access.Width > frameSize)
                return false;

            var containingIdx = chosen.FindIndex(s => access.Offset >= s.Offset && access.Offset + access.Width <= s.Offset + s.Size);
            if (containingIdx >= 0)
            {
                var container = chosen[containingIdx];
                if (
                    Il2CppRuntimeLayout.IsStructAggregate(access.ValueHint)
                    && !Il2CppRuntimeLayout.TypesMatch(access.ValueHint, container.Type)
                    && (
                        !layout.TryResolveInstanceFieldChain(
                            container.Type,
                            true,
                            access.Offset - container.Offset,
                            access.Width,
                            access.ValueHint,
                            out var chain
                        ) || !Il2CppRuntimeLayout.TypesMatch(chain[^1].FieldType, access.ValueHint)
                    )
                )
                {
                    // A shadow-stack interval can serve unrelated aggregate lifetimes.
                    // It cannot be represented by a single typed CLR local in that case.
                    return false;
                }
                continue;
            }

            if (chosen.Any(s => IntervalsOverlap(access.Offset, access.Width, s.Offset, s.Size)))
                return false;

            chosen.Add((access.Offset, access.Width, access.ValueHint, false));
        }

        chosen.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        var builder = ImmutableArray.CreateBuilder<ManagedLocalSlot>(chosen.Count);
        for (var i = 0; i < chosen.Count; i++)
        {
            var c = chosen[i];
            builder.Add(new(i, c.Offset, c.Size, c.Type, c.AddressTaken));
        }
        slots = builder.MoveToImmutable();
        return true;
    }

    private static bool TryGetBulkMemoryStackAccesses(
        IrInstruction inst,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        Dictionary<int, ulong> constants,
        Dictionary<int, long> stackOffsets,
        out ImmutableArray<StackMemoryAccess> accesses
    )
    {
        accesses = [];
        IrValue dst;
        IrValue? src = null;
        IrValue lenVal;
        if (inst is IrStorage { Operation: IrStorageOperation.MemoryFill, Arguments: [var fDst, _, var fLen] })
        {
            dst = fDst;
            lenVal = fLen;
        }
        else if (inst is IrStorage { Operation: IrStorageOperation.MemoryCopy, Arguments: [var cDst, var cSrc, var cLen] })
        {
            dst = cDst;
            src = cSrc;
            lenVal = cLen;
        }
        else if (
            inst is IrDirectCall { Arguments: [var hDst, var hArg1, var hLen] } call
            && call.Target.ManagedMethods.IsEmpty
            && frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
            && helper.Kind is RuntimeHelperKind.MemoryCopy or RuntimeHelperKind.MemoryMove or RuntimeHelperKind.MemoryZero
        )
        {
            dst = hDst;
            if (helper.Kind is RuntimeHelperKind.MemoryCopy or RuntimeHelperKind.MemoryMove)
                src = hArg1;
            lenVal = hLen;
        }
        else
        {
            return false;
        }

        if (!constants.TryGetValue(lenVal.Id, out var rawLen) || rawLen > int.MaxValue)
            return false;
        var length = (int)rawLen;
        if (length == 0)
            return true;

        var builder = ImmutableArray.CreateBuilder<StackMemoryAccess>(2);
        if (stackOffsets.TryGetValue(dst.Id, out var dstOff))
            builder.Add(new((int)dstOff, length, false, true));
        if (src is { } srcVal && stackOffsets.TryGetValue(srcVal.Id, out var srcOff))
            builder.Add(new((int)srcOff, length, true, false));
        accesses = builder.ToImmutable();
        return true;
    }

    private static bool CanRewriteAllFrameAccesses(
        IrMethodBody body,
        uint spGlobal,
        ImmutableArray<ManagedLocalSlot> slots,
        Dictionary<int, long> stackOffsets,
        Dictionary<int, ulong> constants,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        Dictionary<IrInstruction, ImmutableArray<ManagedLocalSlot>> lifetimeSlots
    )
    {
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            if (inst is IrGlobalWrite gw && gw.Index == spGlobal)
                continue;
            if (inst is IrNumeric num && stackOffsets.ContainsKey(num.Result.Id))
                continue;

            var activeSlots = lifetimeSlots is null ? slots : lifetimeSlots.GetValueOrDefault(inst, []);
            if (inst is IrLoad ld && stackOffsets.TryGetValue(ld.Pointer.Id, out var lBase))
            {
                var off = (int)(lBase + ld.Access.Offset);
                if (!activeSlots.Any(s => off >= s.FrameOffset && off + ld.Access.Width <= s.FrameOffset + s.ByteSize))
                    return false;
                continue;
            }
            if (inst is IrStore st && stackOffsets.TryGetValue(st.Pointer.Id, out var sBase))
            {
                var off = (int)(sBase + st.Access.Offset);
                if (!activeSlots.Any(s => off >= s.FrameOffset && off + st.Access.Width <= s.FrameOffset + s.ByteSize))
                    return false;
                continue;
            }

            if (TryGetBulkMemoryStackAccesses(inst, frontend, layout, constants, stackOffsets, out var bulkAccesses))
            {
                foreach (var access in bulkAccesses)
                {
                    if (
                        !TryFindSlotForPointer(activeSlots, access.Offset, out var bulkSlot)
                        || access.Offset + access.Width > bulkSlot.FrameOffset + bulkSlot.ByteSize
                    )
                        return false;
                }
            }

            foreach (var op in IrSemantics.GetOperands(inst))
            {
                if (stackOffsets.TryGetValue(op.Id, out var opOff) && !TryFindSlotForPointer(activeSlots, (int)opOff, out _))
                    return false;
            }
        }
        return true;
    }

    private static IrMethodBody RewriteFrameAccesses(
        IrMethodBody body,
        uint spGlobal,
        ImmutableArray<ManagedLocalSlot> slots,
        Dictionary<int, long> stackOffsets,
        Dictionary<int, ulong> constants,
        Il2CppRuntimeLayout layout,
        Dictionary<IrInstruction, ImmutableArray<ManagedLocalSlot>> lifetimeSlots
    )
    {
        var nextId = Math.Max(body.ValueCount, ManagedTypePropagation.ComputeMaxValueId(body) + 1);
        var ptrIrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
        var slotAddrValues = new Dictionary<int, IrValue>();
        var entryPrefix = new List<IrInstruction>();

        var slotsNeedingAddress = new HashSet<int>();
        foreach (var slot in slots)
        {
            if (slot.AddressTaken || Il2CppRuntimeLayout.IsStructAggregate(slot.SlotType))
                slotsNeedingAddress.Add(slot.SlotIndex);
        }

        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            var activeSlots = lifetimeSlots is null ? slots : lifetimeSlots.GetValueOrDefault(inst, []);
            if (inst is IrLoad ld && stackOffsets.TryGetValue(ld.Pointer.Id, out var lBase))
            {
                var off = (int)(lBase + ld.Access.Offset);
                var slot = FindContainingSlot(activeSlots, off, ld.Access.Width);
                if (!MatchesDirectSlotTransfer(slot, off, ld.Access, ld.Result.Type, layout.PointerSize, isLoad: true))
                    slotsNeedingAddress.Add(slot.SlotIndex);
            }
            else if (inst is IrStore st && stackOffsets.TryGetValue(st.Pointer.Id, out var sBase))
            {
                var off = (int)(sBase + st.Access.Offset);
                var slot = FindContainingSlot(activeSlots, off, st.Access.Width);
                if (!MatchesDirectSlotTransfer(slot, off, st.Access, st.Value.Type, layout.PointerSize, isLoad: false))
                    slotsNeedingAddress.Add(slot.SlotIndex);
            }
            else if (inst is not IrGlobalWrite and not IrNumeric)
            {
                foreach (var op in IrSemantics.GetOperands(inst))
                {
                    if (stackOffsets.TryGetValue(op.Id, out var opOff) && TryFindSlotForPointer(activeSlots, (int)opOff, out var targetSlot))
                        slotsNeedingAddress.Add(targetSlot.SlotIndex);
                }
            }
        }

        var entryAddr = body.Blocks[0].Instructions.FirstOrDefault()?.Address ?? body.Blocks[0].Terminator.Address;
        foreach (var slot in slots)
        {
            if (!slotsNeedingAddress.Contains(slot.SlotIndex))
                continue;
            var addrVal = new IrValue(nextId++, ptrIrType);
            slotAddrValues[slot.SlotIndex] = addrVal;
            entryPrefix.Add(new IrSlotAddress(entryAddr, slot.SlotIndex, slot.SlotType, addrVal));
        }

        var newBlocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        for (var bIdx = 0; bIdx < body.Blocks.Length; bIdx++)
        {
            var block = body.Blocks[bIdx];
            var instBuilder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length + (bIdx == 0 ? entryPrefix.Count : 0));
            if (bIdx == 0)
                instBuilder.AddRange(entryPrefix);

            foreach (var inst in block.Instructions)
            {
                var activeSlots = lifetimeSlots is null ? slots : lifetimeSlots.GetValueOrDefault(inst, []);
                if (inst is IrGlobalWrite gw && gw.Index == spGlobal)
                    continue;

                if (inst is IrLoad ld && stackOffsets.TryGetValue(ld.Pointer.Id, out var lBase))
                {
                    var off = (int)(lBase + ld.Access.Offset);
                    var slot = FindContainingSlot(activeSlots, off, ld.Access.Width);
                    if (MatchesDirectSlotTransfer(slot, off, ld.Access, ld.Result.Type, layout.PointerSize, isLoad: true))
                    {
                        instBuilder.Add(new IrSlotLoad(ld.Address, slot.SlotIndex, slot.SlotType, ld.Result));
                    }
                    else
                    {
                        var innerOff = (uint)(off - slot.FrameOffset);
                        instBuilder.Add(ld with { Pointer = slotAddrValues[slot.SlotIndex], Access = ld.Access with { Offset = innerOff } });
                    }
                    continue;
                }

                if (inst is IrStore st && stackOffsets.TryGetValue(st.Pointer.Id, out var sBase))
                {
                    var off = (int)(sBase + st.Access.Offset);
                    var slot = FindContainingSlot(activeSlots, off, st.Access.Width);
                    if (MatchesDirectSlotTransfer(slot, off, st.Access, st.Value.Type, layout.PointerSize, isLoad: false))
                    {
                        instBuilder.Add(new IrSlotStore(st.Address, slot.SlotIndex, slot.SlotType, st.Value));
                    }
                    else if (
                        off == slot.FrameOffset
                        && st.Access.Width == slot.ByteSize
                        && Il2CppRuntimeLayout.IsStructAggregate(slot.SlotType)
                        && constants.TryGetValue(st.Value.Id, out var zeroBits)
                        && zeroBits == 0
                    )
                    {
                        instBuilder.Add(new IrInitValue(st.Address, slotAddrValues[slot.SlotIndex], slot.SlotType));
                    }
                    else
                    {
                        var innerOff = (uint)(off - slot.FrameOffset);
                        instBuilder.Add(st with { Pointer = slotAddrValues[slot.SlotIndex], Access = st.Access with { Offset = innerOff } });
                    }
                    continue;
                }

                if (inst is not IrNumeric && IrSemantics.GetOperands(inst).Any(v => stackOffsets.ContainsKey(v.Id)))
                {
                    var mappedInst = IrSemantics.RewriteOperands(
                        inst,
                        op =>
                        {
                            if (!stackOffsets.TryGetValue(op.Id, out var opOff) || !TryFindSlotForPointer(activeSlots, (int)opOff, out var slot))
                                return op;
                            var baseAddr = slotAddrValues[slot.SlotIndex];
                            var delta = (int)opOff - slot.FrameOffset;
                            if (delta == 0)
                                return baseAddr;
                            var deltaConst = new IrValue(nextId++, ptrIrType);
                            var sumVal = new IrValue(nextId++, ptrIrType);
                            instBuilder.Add(new IrConstant(inst.Address, deltaConst, (ulong)delta));
                            instBuilder.Add(new IrNumeric(inst.Address, IrNumericOperation.Add, [baseAddr, deltaConst], sumVal));
                            return sumVal;
                        }
                    );
                    instBuilder.Add(mappedInst);
                    continue;
                }

                instBuilder.Add(inst);
            }

            newBlocks.Add(block with { Instructions = instBuilder.ToImmutable() });
        }

        return body with
        {
            Blocks = newBlocks.ToImmutable(),
            ValueCount = nextId,
        };
    }

    private static ManagedLocalSlot FindContainingSlot(ImmutableArray<ManagedLocalSlot> slots, int offset, int width) =>
        slots.First(s => offset >= s.FrameOffset && offset + width <= s.FrameOffset + s.ByteSize);

    private static bool TryFindSlotForPointer(ImmutableArray<ManagedLocalSlot> slots, int offset, out ManagedLocalSlot slot)
    {
        foreach (var candidate in slots)
        {
            if (offset >= candidate.FrameOffset && offset < candidate.FrameOffset + candidate.ByteSize)
            {
                slot = candidate;
                return true;
            }
        }
        slot = null;
        return false;
    }

    private static bool MatchesDirectSlotTransfer(
        ManagedLocalSlot slot,
        int accessOffset,
        IrMemoryAccess access,
        IrType operandIrType,
        int pointerSize,
        bool isLoad
    )
    {
        if (slot is null || accessOffset != slot.FrameOffset || access.Width != slot.ByteSize || Il2CppRuntimeLayout.IsStructAggregate(slot.SlotType))
        {
            return false;
        }

        var expectedIr = ExpectedScalarIrType(slot.SlotType, pointerSize);
        if (expectedIr != operandIrType)
            return false;

        if (isLoad && access.Width is 1 or 2)
            return IsSignedSmallInteger(slot.SlotType) == access.SignExtend;

        return true;
    }

    private static IrType ExpectedScalarIrType(TypeInfo type, int pointerSize)
    {
        if (type is null)
            return IrType.Int32;
        if (type.IsEnum)
            return ExpectedScalarIrType(type.GetEnumUnderlyingType(), pointerSize);
        if (type.IsByRef || type.IsPointer || !type.IsValueType)
            return pointerSize == 8 ? IrType.Int64 : IrType.Int32;
        return type.FullName switch
        {
            "System.Int64" or "System.UInt64" => IrType.Int64,
            "System.Single" => IrType.Float32,
            "System.Double" => IrType.Float64,
            "System.IntPtr" or "System.UIntPtr" => pointerSize == 8 ? IrType.Int64 : IrType.Int32,
            _ => IrType.Int32,
        };
    }

    private static bool IsSignedSmallInteger(TypeInfo type)
    {
        if (type is null)
            return false;
        if (type.IsEnum)
            return IsSignedSmallInteger(type.GetEnumUnderlyingType());
        return type.FullName is "System.SByte" or "System.Int16";
    }

    private static TypeInfo InferScalarTypeFromAccess(IrMemoryAccess access, IrType irType, Il2CppRuntimeLayout layout) =>
        (access.Width, irType, access.SignExtend) switch
        {
            (1, _, true) => layout.TypeModel.TypesByFullName.GetValueOrDefault("System.SByte") ?? layout.SystemInt32Type,
            (1, _, false) => layout.TypeModel.TypesByFullName.GetValueOrDefault("System.Byte") ?? layout.SystemInt32Type,
            (2, _, true) => layout.TypeModel.TypesByFullName.GetValueOrDefault("System.Int16") ?? layout.SystemInt32Type,
            (2, _, false) => layout.TypeModel.TypesByFullName.GetValueOrDefault("System.UInt16") ?? layout.SystemInt32Type,
            (4, IrType.Float32, _) => layout.SystemSingleType,
            (8, IrType.Float64, _) => layout.SystemDoubleType,
            (8, _, _) => layout.SystemInt64Type,
            _ => layout.SystemInt32Type,
        };

    private static bool IntervalsOverlap(int aStart, int aLen, int bStart, int bLen) => aStart < bStart + bLen && bStart < aStart + aLen;

    private static ManagedValueType GetType(ImmutableArray<ManagedValueType> types, IrValue value) =>
        !types.IsDefault && (uint)value.Id < (uint)types.Length ? types[value.Id] : ManagedValueType.Unresolved;
}
