using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    private static void CollectCopyHints(
        IrMethodBody body,
        DefUseIndex defUse,
        Dictionary<IrInstruction, ImmutableArray<StackMemoryAccess>> memoryUses,
        Dictionary<IrInstruction, ImmutableArray<TypedAccessHint>> memoryHints,
        Dictionary<int, long> stackOffsets,
        Dictionary<int, ulong> constants,
        ImmutableArray<ManagedValueType> types,
        int frameSize,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        List<TypedAccessHint> hints,
        bool useSourceLayout
    )
    {
        var blocks = body.Blocks.ToDictionary(static b => b.Id);
        var copies = new Dictionary<(int Offset, int Size, TypeInfo Type), List<(int Start, int End)>>();
        var previousCount = -1;
        while (previousCount != hints.Count)
        {
            previousCount = hints.Count;
            foreach (var block in body.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (TryMatchBulkMemoryCopy(instruction, frontend, layout, constants, out var copyDst, out var copySrc, out var copyLen))
                    {
                        var dstOnStack = stackOffsets.TryGetValue(copyDst.Id, out var dstStackOff);
                        var srcOnStack = stackOffsets.TryGetValue(copySrc.Id, out var srcStackOff);
                        if (dstOnStack && !srcOnStack && TryResolveAggregatePointerType(copySrc, copyLen, defUse, layout, types, out var srcAgg))
                            AddInstructionHint(instruction, (int)dstStackOff, copyLen, srcAgg);
                        if (srcOnStack && !dstOnStack && TryResolveAggregatePointerType(copyDst, copyLen, defUse, layout, types, out var dstAgg))
                            AddInstructionHint(instruction, (int)srcStackOff, copyLen, dstAgg);
                        if (dstOnStack && srcOnStack)
                        {
                            if (TryResolveHintedStackAggregate((int)srcStackOff, copyLen, hints, layout, out var fromStackType))
                                AddInstructionHint(instruction, (int)dstStackOff, copyLen, fromStackType);
                            if (TryResolveHintedStackAggregate((int)dstStackOff, copyLen, hints, layout, out var toStackType))
                                AddInstructionHint(instruction, (int)srcStackOff, copyLen, toStackType);
                        }
                        continue;
                    }

                    if (useSourceLayout && instruction is IrStore write && memoryUses.TryGetValue(write, out var stackWrites))
                    {
                        var source = defUse.GetDefinition(write.Value).Instruction;
                        if (source is IrLoad from && from.Access.MemoryIndex == 0 && from.Access.Width == write.Access.Width)
                        {
                            var address = AddressAnalysis.DecomposeMemoryAccess(from.Access, from.Pointer, defUse);
                            if (address is { Base: { } src, Index: null } && types[src.Id].Kind is ManagedValueKind.ByRef or ManagedValueKind.Value)
                                AddCopy(types[src.Id].Type, address.Offset, stackWrites[0]);
                        }
                        else if (source is IrIndirectLoad typed && layout.GetValueStorageSize(typed.ValueType) == write.Access.Width)
                            AddCopy(typed.ValueType, 0, stackWrites[0]);
                    }
                    if (instruction is not IrLoad load || !memoryUses.TryGetValue(load, out var reads))
                        continue;
                    foreach (var use in defUse.GetUses(load.Result))
                    {
                        if (use.Kind != ValueUseKind.InstructionOperand)
                            continue;
                        var consumer = blocks[use.BlockId].Instructions[use.InstructionIndex];
                        TypeInfo expected = consumer switch
                        {
                            IrFieldStore field when field.Value == load.Result => field.FieldChain[^1].FieldType,
                            IrStaticFieldStore field when field.Value == load.Result => field.FieldChain[^1].FieldType,
                            IrIndirectStore indirect when indirect.Value == load.Result => indirect.ValueType,
                            _ => null,
                        };
                        if (
                            consumer is IrDirectCall call
                            && ManagedTypePropagation.TryResolveDirectCallee(call, frontend, types.AsSpan()) is { } callee
                            && frontend.TryDescribeCallSignature(callee, out var signature)
                            && use.OperandIndex < signature.Parameters.Length
                            && signature.Parameters[use.OperandIndex] is { Role: AbiParameterRole.Parameter, PassedByAddress: false } binding
                        )
                            expected = binding.ManagedType;
                        if (consumer is IrManagedCall managedCall)
                        {
                            var argumentIndex = use.OperandIndex - (managedCall.Receiver.HasValue ? 1 : 0);
                            if ((uint)argumentIndex < (uint)managedCall.Method.DeclaredParameters.Count)
                                expected = managedCall.Method.DeclaredParameters[argumentIndex].ParameterType;
                        }
                        if (consumer is IrStore store && store.Value == load.Result && store.Access.Width == load.Access.Width)
                        {
                            if (memoryUses.TryGetValue(store, out var writes))
                            {
                                foreach (var hint in hints)
                                    AddCopy(hint.Type, writes[0].Offset - hint.Offset, reads[0]);
                            }
                            var destination = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defUse);
                            if (destination.Base is not { } receiver || destination.Index is not null)
                                continue;
                            var receiverType = GetType(types, receiver);
                            var isValueAddress = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
                            if (isValueAddress)
                                AddCopy(receiverType.Type, destination.Offset, reads[0]);
                            ImmutableArray<FieldInfo> fields = [];
                            var found =
                                receiverType.Kind == ManagedValueKind.StaticFieldsPointer
                                    ? layout.TryResolveStaticFieldChain(
                                        receiverType.Type,
                                        destination.Offset,
                                        store.Access.Width,
                                        null,
                                        out fields,
                                        receiverType.Flag
                                    )
                                    : receiverType.Kind
                                        is ManagedValueKind.ObjectReference
                                            or ManagedValueKind.ByRef
                                            or ManagedValueKind.StackSlotAddress
                                        && layout.TryResolveInstanceFieldChain(
                                            receiverType.Type,
                                            isValueAddress,
                                            destination.Offset,
                                            store.Access.Width,
                                            null,
                                            out fields
                                        );
                            if (found)
                                expected = fields[^1].FieldType;
                        }
                        if (Il2CppRuntimeLayout.IsStructAggregate(expected) && layout.GetValueStorageSize(expected) == reads[0].Width)
                            AddCopy(expected, 0, reads[0]);
                    }
                }
            }
            foreach (var (copy, ranges) in copies)
            {
                var end = 0;
                foreach (var range in ranges.OrderBy(static r => r.Start))
                {
                    if (range.Start > end)
                        break;
                    end = Math.Max(end, range.End);
                }
                if (end == copy.Size && !hints.Any(h => h.Offset == copy.Offset && Il2CppRuntimeLayout.TypesMatch(h.Type, copy.Type)))
                    hints.Add(new(copy.Offset, copy.Size, copy.Type, false));
            }
        }

        // Only a complete, contiguous aggregate copy supplies a source type.
        // One scalar field copied from an unrelated temporary is insufficient.
        void AddCopy(TypeInfo type, long destinationOffset, StackMemoryAccess read)
        {
            if (!Il2CppRuntimeLayout.IsStructAggregate(type))
                return;
            var size = layout.GetValueStorageSize(type);
            var offset = read.Offset - destinationOffset;
            if (destinationOffset < 0 || destinationOffset + read.Width > size || offset < 0 || offset + size > frameSize)
                return;
            var key = ((int)offset, size, type);
            if (!copies.TryGetValue(key, out var ranges))
                copies.Add(key, ranges = []);
            var range = ((int)destinationOffset, (int)destinationOffset + read.Width);
            if (!ranges.Contains(range))
                ranges.Add(range);
        }

        void AddInstructionHint(IrInstruction instruction, int offset, int size, TypeInfo type)
        {
            if (offset < 0 || offset + size > frameSize)
                return;
            var hint = new TypedAccessHint(offset, size, type, true);
            if (!hints.Any(h => h.Offset == offset && h.Size == size && Il2CppRuntimeLayout.TypesMatch(h.Type, type)))
                hints.Add(hint);
            var existing = memoryHints.GetValueOrDefault(instruction, []);
            if (!existing.Any(h => h.Offset == offset && h.Size == size && Il2CppRuntimeLayout.TypesMatch(h.Type, type)))
                memoryHints[instruction] = existing.Add(hint);
        }
    }

    private static bool TryMatchBulkMemoryCopy(
        IrInstruction instruction,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        Dictionary<int, ulong> constants,
        out IrValue destination,
        out IrValue source,
        out int length
    )
    {
        destination = source = default;
        length = 0;
        IrValue lenVal;
        if (instruction is IrStorage { Operation: IrStorageOperation.MemoryCopy, Arguments: [var sDst, var sSrc, var sLen] })
        {
            destination = sDst;
            source = sSrc;
            lenVal = sLen;
        }
        else if (
            instruction is IrDirectCall { Arguments: [var cDst, var cSrc, var cLen] } call
            && call.Target.ManagedMethods.IsEmpty
            && frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
            && helper.Kind is RuntimeHelperKind.MemoryCopy or RuntimeHelperKind.MemoryMove
        )
        {
            destination = cDst;
            source = cSrc;
            lenVal = cLen;
        }
        else
        {
            return false;
        }

        if (!constants.TryGetValue(lenVal.Id, out var rawLen) || rawLen is 0 or > int.MaxValue)
            return false;
        length = (int)rawLen;
        return true;
    }

    private static bool TryResolveAggregatePointerType(
        IrValue pointer,
        int size,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        out TypeInfo aggregateType
    )
    {
        aggregateType = null;
        var ptrType = GetType(types, pointer);
        if (
            ptrType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
            && ptrType.Type is { } directType
            && Il2CppRuntimeLayout.IsStructAggregate(directType)
            && layout.GetValueStorageSize(directType) == size
        )
        {
            aggregateType = directType;
            return true;
        }

        var expr = AddressAnalysis.DecomposePointer(pointer, defUse);
        if (expr.Base is not { } baseVal || expr.Index is not null)
            return false;
        var baseType = GetType(types, baseVal);
        if (
            baseType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
            && baseType.Type is { } baseValueType
            && expr.Offset == 0
            && Il2CppRuntimeLayout.IsStructAggregate(baseValueType)
            && layout.GetValueStorageSize(baseValueType) == size
        )
        {
            aggregateType = baseValueType;
            return true;
        }

        ImmutableArray<FieldInfo> chain = [];
        var found =
            baseType.Kind == ManagedValueKind.StaticFieldsPointer
                ? layout.TryResolveStaticFieldChain(baseType.Type, expr.Offset, size, null, out chain, baseType.Flag)
                : baseType.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                    && layout.TryResolveInstanceFieldChain(
                        baseType.Type,
                        baseType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress,
                        expr.Offset,
                        size,
                        null,
                        out chain
                    );
        if (found && Il2CppRuntimeLayout.IsStructAggregate(chain[^1].FieldType) && layout.GetValueStorageSize(chain[^1].FieldType) == size)
        {
            aggregateType = chain[^1].FieldType;
            return true;
        }
        return false;
    }

    private static bool TryResolveHintedStackAggregate(
        int offset,
        int size,
        List<TypedAccessHint> hints,
        Il2CppRuntimeLayout layout,
        out TypeInfo aggregateType
    )
    {
        foreach (var hint in hints)
        {
            if (hint.Offset == offset && hint.Size == size && Il2CppRuntimeLayout.IsStructAggregate(hint.Type))
            {
                aggregateType = hint.Type;
                return true;
            }
            if (
                offset >= hint.Offset
                && offset + size <= hint.Offset + hint.Size
                && layout.TryResolveInstanceFieldChain(hint.Type, true, offset - hint.Offset, size, null, out var chain)
                && Il2CppRuntimeLayout.IsStructAggregate(chain[^1].FieldType)
                && layout.GetValueStorageSize(chain[^1].FieldType) == size
            )
            {
                aggregateType = chain[^1].FieldType;
                return true;
            }
        }
        aggregateType = null;
        return false;
    }
}
