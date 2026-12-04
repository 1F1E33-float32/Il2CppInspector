using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

/// <summary>Recovers managed field, static-field, array, token, direct/virtual/interface/delegate call and constructor operations.</summary>
internal static partial class MemoryAndCallRecoverer
{
    public static (IrMethodBody Body, bool Changed) Recover(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        MethodBase caller = null
    )
    {
        var nextId = Math.Max(body.ValueCount, ManagedTypePropagation.ComputeMaxValueId(body) + 1);
        var normalizedBody = body.ValueCount < nextId ? body with { ValueCount = nextId } : body;
        var defUse = new DefUseIndex(normalizedBody);
        var defs = GuardAndHelperRewriter.BuildInstructionMap(normalizedBody);
        var constants = ManagedTypePropagation.BuildConstantMap(normalizedBody);
        KnownBitsAnalysis knownBits = null;
        Dictionary<int, IrValue> projections = null;
        foreach (var block in normalizedBody.Blocks)
        foreach (var instruction in block.Instructions)
        {
            if (
                instruction is not IrNumeric { Operation: IrNumericOperation.Wrap, Inputs: [var packed], Result.Type: IrType.Int32 } truncation
                || !TryGetPackedWords(packed, defs, constants, out var low, out _)
            )
                continue;
            (projections ??= [])[truncation.Result.Id] = low;
        }
        if (projections is not null)
        {
            // Inlined aggregate operations may expose this projection after the
            // native simplifier has run. Reuse the original low-word SSA value so
            // a byref or native pointer does not become an untyped integer.
            IrValue Map(IrValue value)
            {
                while (projections.TryGetValue(value.Id, out var low))
                    value = low;
                return value;
            }
            var projected = normalizedBody with
            {
                Blocks =
                [
                    .. normalizedBody.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b
                                    .Instructions.Where(i => i is not IrNumeric numeric || !projections.ContainsKey(numeric.Result.Id))
                                    .Select(i => IrSemantics.RewriteOperands(i, Map)),
                            ],
                            Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                        }
                    ),
                ],
            };
            return (projected, true);
        }
        if (TryRecoverInvokerCall(normalizedBody, frontend, layout, valueTypes, defs, defUse, constants, out var invoked))
            return (invoked, true);
        if (TryRecoverGenericVirtualDispatch(normalizedBody, frontend, layout, valueTypes, defs, defUse, constants, ref nextId, out var virtualCall))
            return (virtualCall, true);
        var changed = false;

        var blocks = ImmutableArray.CreateBuilder<IrBlock>(normalizedBody.Blocks.Length);
        foreach (var block in normalizedBody.Blocks)
        {
            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                var inst = block.Instructions[index];
                switch (inst)
                {
                    case IrLoad fixedLoad
                        when TryRecoverFixedBufferAccess(
                            fixedLoad,
                            fixedLoad.Access,
                            fixedLoad.Pointer,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts
                        ):
                    case IrStore fixedStore
                        when TryRecoverFixedBufferAccess(
                            fixedStore,
                            fixedStore.Access,
                            fixedStore.Pointer,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts
                        ):
                        changed = true;
                        continue;
                    case IrStore store when IsOverwrittenStore(block, index, store, constants, defUse, layout, valueTypes):
                        changed = true;
                        continue;
                    case IrStore
                        when TryClearOverlappingFields(block, index, constants, defUse, layout, valueTypes, ref nextId, insts, out var consumed):
                        index += consumed - 1;
                        changed = true;
                        continue;
                    case IrLoad { Access.Width: 4, Result.Type: IrType.Int64 } widenedLoad
                        when GetType(valueTypes, widenedLoad.Result).Kind is ManagedValueKind.Scalar or ManagedValueKind.ByRef:
                    {
                        // Keep the native access width and extension explicit before
                        // replacing the load with a field (which carries a CLR type).
                        var loaded = new IrValue(nextId++, IrType.Int32);
                        insts.Add(widenedLoad with { Result = loaded });
                        insts.Add(
                            new IrNumeric(
                                widenedLoad.Address,
                                widenedLoad.Access.SignExtend ? IrNumericOperation.ExtendSigned : IrNumericOperation.ExtendUnsigned,
                                [loaded],
                                widenedLoad.Result
                            )
                        );
                        changed = true;
                        continue;
                    }
                    case IrStore { Access.Width: 4, Value.Type: IrType.Int64 } truncatedStore
                        when GetType(valueTypes, truncatedStore.Value) is { Kind: ManagedValueKind.Value, Type: { } packedType }
                            && layout.GetValueStorageSize(packedType) == 8:
                    {
                        var low = new IrValue(nextId++, IrType.Int32);
                        insts.Add(new IrNumeric(truncatedStore.Address, IrNumericOperation.Wrap, [truncatedStore.Value], low));
                        insts.Add(truncatedStore with { Value = low });
                        changed = true;
                        continue;
                    }
                    case IrFieldStore fieldStore when TryRecoverPackedFieldStore(fieldStore, defs, constants, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load when TryRecoverStringLoad(load, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load when TryRecoverLoad(load, defs, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load when TryRecoverWidePrimitiveArrayLoad(load, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load when TryRecoverNarrowArrayLoad(load, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load when TryRecoverNarrowLoad(load, defs, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load
                        when TryRecoverPackedScalarAccess(
                            load,
                            load.Access,
                            load.Pointer,
                            load.Result,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts,
                            preserveCopy: IsSameWidthCopyLoad(load, normalizedBody, defUse)
                        ):
                        changed = true;
                        continue;

                    case IrStore store when TryRecoverStore(store, defs, constants, defUse, layout, valueTypes, caller, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load
                        when TryRecoverUnmanagedAccess(
                            load.Address,
                            load.Access,
                            load.Pointer,
                            load.Result.Type,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts,
                            out var loadPointer,
                            out var loadType
                        ):
                        insts.Add(new IrIndirectLoad(load.Address, loadPointer, loadType, load.Result));
                        changed = true;
                        continue;

                    case IrStore store when TryRecoverPackedWordStore(store, defs, constants, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store when TryRecoverPackedConstantStore(store, constants, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store
                        when TryRecoverOverlappingZeroStore(block, index, store, constants, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store when TryRecoverWidePrimitiveArrayStore(store, constants, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store
                        when TryRecoverPackedScalarAccess(
                            store,
                            store.Access,
                            store.Pointer,
                            store.Value,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts,
                            getKnownBits: () => knownBits ??= KnownBitsAnalysis.Analyze(new ControlFlowGraph(normalizedBody))
                        ):
                        changed = true;
                        continue;

                    case IrStore store when TryRecoverNarrowStore(store, defs, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store when TrySplitConstantScalarStore(store, constants, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store
                        when (
                            GetType(valueTypes, store.Value).Kind is not (ManagedValueKind.ObjectReference or ManagedValueKind.Null)
                            || (
                                GetType(valueTypes, store.Value).Type is { ContainsGenericParameters: false }
                                || GetType(valueTypes, store.Value).Type is { IsGenericParameter: true } referenceParameter
                                    && (
                                        referenceParameter.GenericParameterAttributes
                                        & System.Reflection.GenericParameterAttributes.ReferenceTypeConstraint
                                    ) != 0
                            )
                                && store.Access.Width == layout.PointerSize
                            || GetType(valueTypes, store.Value).Type is { IsGenericParameter: true } genericStored
                                && layout.GetValueStorageSize(genericStored) == store.Access.Width
                                && store.Access.Offset == 0
                                && defUse.GetDefinition(store.Pointer).Kind == ValueDefinitionKind.EntryParameter
                        )
                            && TryRecoverUnmanagedAccess(
                                store.Address,
                                store.Access,
                                store.Pointer,
                                store.Value.Type,
                                defUse,
                                layout,
                                valueTypes,
                                ref nextId,
                                insts,
                                out var storePointer,
                                out var storeType
                            ):
                        var stored = GetType(valueTypes, store.Value);
                        // Preserve complete references and generic values as typed
                        // stores; integer coercion would truncate pointers and omit
                        // the CLR write barrier. Partial reference writes stay native.
                        insts.Add(
                            new IrIndirectStore(
                                store.Address,
                                storePointer,
                                stored.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.Null ? stored.Type : storeType,
                                store.Value
                            )
                        );
                        changed = true;
                        continue;

                    case IrDirectCall dcall
                        when TryRecoverDirectCall(dcall, defs, constants, defUse, frontend, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrLoad load
                        when TryRecoverStructArrayAddress(load, load.Access, load.Pointer, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrStore store
                        when TryRecoverStructArrayAddress(store, store.Access, store.Pointer, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrIndirectCall icall
                        when TryRecoverIndirectCall(icall, defs, constants, defUse, frontend, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrNumeric num when TryRecoverPackedComparison(num, constants, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrNumeric num when TryRecoverPackedFieldExtraction(num, defs, constants, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrNumeric num
                        when ManagedTypePropagation.TryGetPrimitivePointerOffset(
                            num,
                            valueTypes.AsSpan(),
                            out var pointer,
                            out var byteOffset,
                            out var pointedElement
                        ):
                        insts.Add(
                            new IrPointerOffset(
                                num.Address,
                                pointer,
                                byteOffset,
                                pointedElement,
                                true,
                                num.Operation == IrNumericOperation.Subtract,
                                num.Result
                            )
                        );
                        changed = true;
                        continue;

                    case IrNumeric num when TryMaterializeByRefNumeric(num, normalizedBody, defUse, layout, valueTypes, ref nextId, insts):
                        changed = true;
                        continue;

                    case IrInitValue initVal
                        when TryRecoverAddressOperand(
                            initVal.Address,
                            initVal.TargetAddress,
                            initVal.ValueType,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts,
                            out var initAddr
                        ):
                        insts.Add(initVal with { TargetAddress = initAddr });
                        changed = true;
                        continue;

                    case IrIndirectLoad indLoad
                        when TryRecoverAddressOperand(
                            indLoad.Address,
                            indLoad.AddressOperand,
                            indLoad.ValueType,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts,
                            out var loadAddr
                        ):
                        insts.Add(indLoad with { AddressOperand = loadAddr });
                        changed = true;
                        continue;

                    case IrIndirectStore indStore
                        when TryRecoverAddressOperand(
                            indStore.Address,
                            indStore.AddressOperand,
                            indStore.ValueType,
                            defUse,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts,
                            out var storeAddr
                        ):
                        insts.Add(indStore with { AddressOperand = storeAddr });
                        changed = true;
                        continue;

                    default:
                        insts.Add(inst);
                        break;
                }
            }

            var newTerminator = block.Terminator;
            if (
                newTerminator is IrReturn { Values: [var returned] } ret
                && caller is MethodInfo { ReturnType: { IsByRef: true, ElementType: var element } }
                && TryRecoverAddressOperand(ret.Address, returned, element, defUse, layout, valueTypes, ref nextId, insts, out var address)
            )
            {
                newTerminator = ret with { Values = [address] };
                changed = true;
            }
            if (
                newTerminator is IrTrap trap
                && insts.Count > 0
                && insts[^1] is IrManagedCall { DispatchKind: IrManagedCallKind.Static or IrManagedCallKind.DirectInstance } tailManagedCall
                && IsProvenNoreturnManagedCall(block.Instructions, tailManagedCall.Method, frontend)
            )
            {
                var exType = layout.TypeModel.TypesByFullName.GetValueOrDefault("System.Exception") ?? layout.SystemObjectType;
                var ptrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
                var nullEx = new IrValue(nextId++, ptrType);
                insts.Add(new IrNullConstant(trap.Address, exType, nullEx));
                newTerminator = new IrThrow(trap.Address, nullEx);
                changed = true;
            }

            var fused = FuseAllocationsWithConstructors(insts.ToImmutable(), defs, valueTypes, out var blockFused);
            changed |= blockFused;
            blocks.Add(block with { Instructions = fused, Terminator = newTerminator });
        }

        var candidate = normalizedBody with { Blocks = blocks.ToImmutable(), ValueCount = nextId };
        candidate = UnpackConflictingScalarStructJoins(candidate, layout, valueTypes, ref nextId, out var unpackedConflicts);
        changed |= unpackedConflicts;
        var delegateFused = RecoverInlinedDelegateAllocations(candidate, defs, valueTypes, out var inlinedDelegatesChanged);
        changed |= inlinedDelegatesChanged;

        if (!changed)
            return (body, false);

        var updated = SweepDeadDelegateFields(delegateFused);
        updated = SweepUnusedInterfaceLookups(updated, frontend, layout);
        return (updated, true);
    }

    private static IrMethodBody SweepDeadDelegateFields(IrMethodBody body)
    {
        var defs = new DefUseIndex(body);
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                var instruction = block.Instructions[index];
                var remove = false;
                if (
                    instruction is IrFieldLoad { FieldChain: [{ DeclaringType.FullName: "System.Delegate" }] } field
                    && defs.GetUses(field.Result).IsEmpty
                )
                {
                    // The recovered Invoke must perform the same null dereference
                    // before another observable operation. Do not move that trap
                    // across an unrelated call or store just to delete a dead field.
                    foreach (var next in block.Instructions.AsSpan()[(index + 1)..])
                    {
                        if (
                            next is IrManagedCall { DispatchKind: IrManagedCallKind.DelegateInvoke, Receiver: { } receiver }
                            && receiver == field.Instance
                        )
                        {
                            remove = true;
                            break;
                        }
                        if (
                            next is IrFieldLoad { FieldChain: [{ DeclaringType.FullName: "System.Delegate" }] } other
                            && other.Instance == field.Instance
                        )
                            continue;
                        if (IrSemantics.HasSideEffects(next) || IrSemantics.MayTrap(next))
                            break;
                    }
                }
                if (remove)
                    changed = true;
                else
                    instructions.Add(instruction);
            }
            blocks.Add(block with { Instructions = instructions.ToImmutable() });
        }
        return changed ? body with { Blocks = blocks.ToImmutable() } : body;
    }

    internal static bool TryRecoverPackedScalarAccess(
        IrInstruction instruction,
        IrMemoryAccess access,
        IrValue pointer,
        IrValue value,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions,
        bool preserveCopy = false,
        Func<KnownBitsAnalysis> getKnownBits = null
    )
    {
        // i64.store16/store32 truncate the carrier only at the memory boundary.
        // Keep its width while projecting fields, then wrap each stored part.
        var carrierType = access.Width == 8 || instruction is IrStore && value.Type == IrType.Int64 ? IrType.Int64 : IrType.Int32;
        var floatCarrierType =
            access.Width == 8 ? IrType.Float64
            : access.Width == 4 ? IrType.Float32
            : IrType.Aggregate;
        if (
            access.MemoryIndex != 0
            || access.Width is not (2 or 4 or 8)
            || (value.Type != carrierType && (floatCarrierType == IrType.Aggregate || value.Type != floatCarrierType))
        )
            return false;
        var expression = AddressAnalysis.DecomposeMemoryAccess(
            access,
            pointer,
            defUse,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, types.AsSpan())
        );
        if (expression.Base is not { } receiver)
            return false;
        var receiverType = GetType(types, receiver);
        var offset = expression.Offset;
        IrValue? arrayIndex = null;
        TypeInfo arrayElement = null;
        var indexStep = 1;
        long elementOffset = 0;
        if (receiverType is { Kind: ManagedValueKind.ObjectReference, Type.IsArray: true } && receiverType.Type.GetArrayRank() == 1)
        {
            arrayElement = receiverType.Type.ElementType;
            var stride = layout.GetArrayElementStride(arrayElement);
            if (!Il2CppRuntimeLayout.IsStructAggregate(arrayElement) || stride <= 0 || expression.Index is not null && expression.Scale % stride != 0)
                return false;
            elementOffset = Math.DivRem(offset - layout.ArrayHeaderSize, stride, out offset);
            if (offset < 0)
            {
                elementOffset--;
                offset += stride;
            }
            if (offset + access.Width > stride || expression.Index is null && elementOffset < 0)
                return false;
            arrayIndex = expression.Index;
            indexStep = expression.Scale / stride;
            receiverType = ManagedValueType.ByRef(arrayElement);
        }
        else if (expression.Index is not null)
            return false;
        if (
            receiverType.Kind
                is not (
                    ManagedValueKind.ByRef
                    or ManagedValueKind.StackSlotAddress
                    or ManagedValueKind.ObjectReference
                    or ManagedValueKind.StaticFieldsPointer
                    or ManagedValueKind.Value
                )
            || receiverType.Kind == ManagedValueKind.Value && instruction is not IrLoad
        )
            return false;
        var isStatic = receiverType.Kind == ManagedValueKind.StaticFieldsPointer;
        var isValueAddress = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Value;
        var fields = new List<(ImmutableArray<FieldInfo> Chain, int Offset, int Width, IrType NativeType)>();
        var paddingMask = 0UL;
        for (var part = 0; part < access.Width; )
        {
            var found = false;
            foreach (var width in new[] { 8, 4, 2, 1 })
            {
                if (part + width > access.Width)
                    continue;
                var resolved = isStatic
                    ? layout.TryResolveStaticFieldChain(receiverType.Type, offset + part, width, null, out var chain, receiverType.Flag)
                    : layout.TryResolveInstanceFieldChain(receiverType.Type, isValueAddress, offset + part, width, null, out chain);
                if (!resolved)
                    continue;
                var fieldType = chain[^1].FieldType;
                if (fieldType.IsEnum)
                    fieldType = fieldType.GetEnumUnderlyingType();
                var nativeType = fieldType.FullName switch
                {
                    "System.Boolean"
                    or "System.Byte"
                    or "System.SByte"
                    or "System.Int16"
                    or "System.UInt16"
                    or "System.Char"
                    or "System.Int32"
                    or "System.UInt32" => IrType.Int32,
                    "System.Int64" or "System.UInt64" => IrType.Int64,
                    "System.Single" => IrType.Float32,
                    "System.Double" => IrType.Float64,
                    _ => IrType.Aggregate,
                };
                if (nativeType == IrType.Aggregate || layout.GetValueStorageSize(fieldType) != width)
                    continue;
                fields.Add((chain, part, width, nativeType));
                part += width;
                found = true;
                break;
            }
            if (!found)
            {
                // Stores may cover sequential padding as well as scalar fields.
                // Loads must still account for every bit that native code observes.
                if (
                    instruction is not IrStore
                    || defUse.GetDefinition(value).Instruction is IrLoad
                    || !layout.IsPurePaddingRange(receiverType.Type, isStatic, isValueAddress, offset + part, 1, receiverType.Flag)
                )
                    return false;
                paddingMask |= 0xFFUL << (part * 8);
                part++;
            }
        }
        if (fields.Count == 0)
            return false;
        // A widened Boolean write may include adjacent alignment bytes. Retain
        // the actual flag bits and discard padding only when those bits are zero.
        if (
            paddingMask != 0
            && fields.Any(static f => f.Chain[^1].FieldType.FullName == "System.Boolean")
            && (getKnownBits is null || (getKnownBits().GetKnownBits(value).KnownZero & paddingMask) != paddingMask)
        )
            return false;
        if (preserveCopy && fields.Any(static f => f.Width != 4))
            return false;
        List<(ImmutableArray<FieldInfo> Chain, int Offset, int Width, IrType NativeType)> sourceFields = null;
        if (
            GetType(types, value) is { Kind: ManagedValueKind.Value, Type: var sourceType }
            && (
                instruction is not IrStore
                || !Il2CppRuntimeLayout.IsStructAggregate(sourceType)
                || layout.GetValueStorageSize(sourceType) != access.Width
                || Il2CppRuntimeLayout.IsExplicitLayout(sourceType)
                || !TryCollectScalarFieldSlices(sourceType, access.Width, layout, out sourceFields)
                || sourceFields.Any(static f => f.Chain.Any(static field => Il2CppRuntimeLayout.IsExplicitLayout(field.DeclaringType)))
            )
        )
            return false;
        var nextValue = nextId;
        if (arrayElement is not null)
        {
            var index = arrayIndex is { } dynamicIndex
                ? AdjustArrayIndex(instruction.Address, dynamicIndex, indexStep, elementOffset, ref nextValue, instructions)
                : Constant(unchecked((uint)elementOffset), IrType.Int32);
            var elementAddress = new IrValue(nextValue++, pointer.Type);
            instructions.Add(new IrArrayElementAddress(instruction.Address, receiver, index, arrayElement, elementAddress));
            receiver = elementAddress;
        }
        if (receiverType is { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: true })
        {
            var unboxed = new IrValue(nextValue++, receiver.Type);
            instructions.Add(new IrUnbox(instruction.Address, receiverType.Type, receiver, false, unboxed));
            receiver = unboxed;
        }
        var inputBits = value;
        if (sourceFields is not null)
            inputBits = EmitPackedStructScalar(instruction.Address, value, carrierType, sourceFields, ref nextValue, instructions);
        else if (instruction is not IrLoad && value.Type is IrType.Float32 or IrType.Float64)
            inputBits = Numeric(IrNumericOperation.Reinterpret, [value], carrierType);
        IrValue combined = default;
        foreach (var field in fields)
        {
            var isFloat = field.NativeType is IrType.Float32 or IrType.Float64;
            var bitsType = field.Width == 8 ? IrType.Int64 : IrType.Int32;
            var rawFieldType = field.Chain[^1].FieldType;
            if (rawFieldType.IsEnum)
                rawFieldType = rawFieldType.GetEnumUnderlyingType();
            if (instruction is IrLoad)
            {
                var part = new IrValue(nextValue++, field.NativeType);
                instructions.Add(
                    isStatic
                        ? new IrStaticFieldLoad(instruction.Address, field.Chain, part)
                        : new IrFieldLoad(instruction.Address, receiver, field.Chain, part)
                );
                if (isFloat)
                    part = Numeric(IrNumericOperation.Reinterpret, [part], bitsType);
                if (field.Width < 4)
                    part = Numeric(IrNumericOperation.And, [part, Constant((1UL << (field.Width * 8)) - 1, bitsType)], bitsType);
                if (carrierType == IrType.Int64 && bitsType == IrType.Int32)
                    part = Numeric(IrNumericOperation.ExtendUnsigned, [part], IrType.Int64);
                if (field.Offset != 0)
                    part = Numeric(IrNumericOperation.ShiftLeft, [part, Constant((ulong)field.Offset * 8, carrierType)], carrierType);
                combined = field.Offset == 0 ? part : Numeric(IrNumericOperation.Or, [combined, part], carrierType);
            }
            else
            {
                var part = inputBits;
                if (field.Offset != 0)
                    part = Numeric(IrNumericOperation.ShiftRightUnsigned, [part, Constant((ulong)field.Offset * 8, carrierType)], carrierType);
                if (carrierType == IrType.Int64 && field.Width < 8)
                    part = Numeric(IrNumericOperation.Wrap, [part], IrType.Int32);
                if (field.Width < 4)
                {
                    if (rawFieldType.FullName is "System.SByte" or "System.Int16")
                    {
                        part = Numeric(field.Width == 1 ? IrNumericOperation.SignExtend8 : IrNumericOperation.SignExtend16, [part], IrType.Int32);
                    }
                    else
                    {
                        part = Numeric(IrNumericOperation.And, [part, Constant((1UL << (field.Width * 8)) - 1, IrType.Int32)], IrType.Int32);
                    }
                }
                if (isFloat)
                    part = Numeric(IrNumericOperation.Reinterpret, [part], field.NativeType);
                instructions.Add(
                    isStatic
                        ? new IrStaticFieldStore(instruction.Address, field.Chain, part)
                        : new IrFieldStore(instruction.Address, receiver, field.Chain, part)
                );
            }
        }
        if (instruction is IrLoad)
        {
            if (access.Width == 2 && access.SignExtend)
                combined = Numeric(IrNumericOperation.SignExtend16, [combined], carrierType);
            if (value.Type is IrType.Float32 or IrType.Float64)
                combined = Numeric(IrNumericOperation.Reinterpret, [combined], value.Type);
            instructions[^1] = IrSemantics.RewriteResults(instructions[^1], result => result == combined ? value : result);
        }
        nextId = nextValue;
        return true;

        IrValue Constant(ulong bits, IrType type)
        {
            var result = new IrValue(nextValue++, type);
            instructions.Add(new IrConstant(instruction.Address, result, bits));
            return result;
        }
        IrValue Numeric(IrNumericOperation operation, ImmutableArray<IrValue> inputs, IrType type)
        {
            var result = new IrValue(nextValue++, type);
            instructions.Add(new IrNumeric(instruction.Address, operation, inputs, result));
            return result;
        }
    }

    internal static bool IsSameWidthCopyLoad(IrLoad load, IrMethodBody body, DefUseIndex defUse)
    {
        var uses = defUse.GetUses(load.Result);
        if (uses.IsEmpty)
            return false;
        foreach (var use in uses)
        {
            if (
                use.Kind != ValueUseKind.InstructionOperand
                || FindInstruction(body, use.BlockId, use.InstructionIndex) is not IrStore copiedStore
                || copiedStore.Value != load.Result
                || copiedStore.Pointer == load.Result
                || copiedStore.Access.Width != load.Access.Width
            )
                return false;
        }
        return true;
    }

    private static bool TryRecoverUnmanagedAccess(
        ulong address,
        IrMemoryAccess access,
        IrValue pointer,
        IrType valueType,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions,
        out IrValue addressOperand,
        out TypeInfo elementType
    )
    {
        addressOperand = pointer;
        elementType = null;
        var expression = AddressAnalysis.DecomposePointer(
            pointer,
            defUse,
            isUnscaledIndex: (baseVal, indexVal) =>
                IsUnmanagedPrimitiveByRef(GetType(types, baseVal))
                && GetType(types, indexVal).Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
        );
        var rootValue = expression.Base ?? pointer;
        var rootDef = defUse.IsDefined(rootValue) ? defUse.GetDefinition(rootValue).Instruction : null;
        var pointerType = GetType(types, pointer);
        var baseType = expression.Base is { } root ? GetType(types, root) : ManagedValueType.Unresolved;
        var rootType = expression.Base is not null ? baseType : pointerType;
        if (
            access.MemoryIndex != 0
            || (!IsNativePointer(pointerType) && !IsNativePointer(baseType) && !(rootDef is not IrNumeric && IsUnmanagedPrimitiveByRef(rootType)))
        )
            return false;
        var name = (access.Width, valueType, access.SignExtend) switch
        {
            (1, _, true) => "System.SByte",
            (1, _, false) => "System.Byte",
            (2, _, true) => "System.Int16",
            (2, _, false) => "System.UInt16",
            (4, IrType.Float32, _) => "System.Single",
            (8, IrType.Float64, _) => "System.Double",
            (4, _, true) => "System.Int32",
            (4, _, false) => "System.UInt32",
            (8, _, _) => "System.Int64",
            _ => null,
        };
        if (name is null || !layout.TypeModel.TypesByFullName.TryGetValue(name, out elementType))
            return false;
        if (access.Offset != 0)
        {
            var offset = new IrValue(nextId++, pointer.Type);
            addressOperand = new IrValue(nextId++, pointer.Type);
            instructions.Add(new IrConstant(address, offset, access.Offset));
            instructions.Add(new IrNumeric(address, IrNumericOperation.Add, [pointer, offset], addressOperand));
        }
        return true;

        static bool IsNativePointer(ManagedValueType type) =>
            type
                is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
                    or { Kind: ManagedValueKind.ByRef, Type.FullName: "System.Void" };

        static bool IsUnmanagedPrimitiveByRef(ManagedValueType type)
        {
            if (type is not { Kind: ManagedValueKind.ByRef, Type: { IsGenericParameter: false } target })
                return false;
            if (target.IsEnum)
                target = target.GetEnumUnderlyingType();
            return target.FullName
                is "System.Boolean"
                    or "System.Byte"
                    or "System.SByte"
                    or "System.Int16"
                    or "System.UInt16"
                    or "System.Char"
                    or "System.Int32"
                    or "System.UInt32"
                    or "System.Int64"
                    or "System.UInt64"
                    or "System.Single"
                    or "System.Double";
        }
    }

    private static bool TryRecoverLoad(
        IrLoad load,
        Dictionary<int, IrInstruction> defs,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var width = load.Access.Width;

        var addr = AddressAnalysis.DecomposeMemoryAccess(
            load.Access,
            load.Pointer,
            defUse,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, valueTypes.AsSpan())
        );
        if (
            addr.IsConstant
            && addr.Offset > 0
            && load.Access.MemoryIndex == 0
            && width == layout.PointerSize
            && layout.TryGetMetadataUsage((ulong)addr.Offset, out var decomposedUsage)
        )
        {
            if (decomposedUsage.Kind == MetadataUsageKind.StringLiteral)
            {
                insts.Add(new IrStringLiteral(load.Address, decomposedUsage.StringValue, load.Result));
                return true;
            }
            if (decomposedUsage is { Kind: MetadataUsageKind.FieldRva, Field: { IsStatic: true, HasFieldRVA: true } field })
            {
                // IL2CPP's FieldRva usage stores the initialized field's data
                // address. FieldInfo usages instead name runtime field metadata.
                insts.Add(new IrStaticFieldAddress(load.Address, [field], load.Result));
                return true;
            }
        }

        if (addr.Base is not { } baseVal)
            return false;

        var baseType = GetType(valueTypes, baseVal);
        var totalOffset = addr.Offset;

        // 2. Single-dimensional array element or struct-element subfield load.
        if (
            addr.Index is { } indexVal
            && baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } arrType
            && arrType.GetArrayRank() == 1
        )
        {
            var elemType = arrType.ElementType;
            var stride = layout.GetArrayElementStride(elemType);
            if (stride > 0 && addr.Scale % stride == 0)
            {
                var innerOff = totalOffset - layout.ArrayHeaderSize;
                var elementOffset = Math.DivRem(innerOff, stride, out innerOff);
                if (innerOff < 0)
                {
                    elementOffset--;
                    innerOff += stride;
                }
                if (IsWholeArrayElement(innerOff, width, stride, elemType, GetType(valueTypes, load.Result)))
                {
                    indexVal = AdjustArrayIndex(load.Address, indexVal, addr.Scale / stride, elementOffset, ref nextId, insts);
                    insts.Add(new IrArrayLoad(load.Address, baseVal, indexVal, elemType, load.Result));
                    return true;
                }
                if (
                    innerOff >= 0
                    && innerOff < stride
                    && Il2CppRuntimeLayout.IsStructAggregate(elemType)
                    && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, width, null, out var elemChain)
                )
                {
                    var ptrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
                    var elemAddr = new IrValue(nextId++, ptrType);
                    indexVal = AdjustArrayIndex(load.Address, indexVal, addr.Scale / stride, elementOffset, ref nextId, insts);
                    insts.Add(new IrArrayElementAddress(load.Address, baseVal, indexVal, elemType, elemAddr));
                    insts.Add(new IrFieldLoad(load.Address, elemAddr, elemChain, load.Result));
                    return true;
                }
            }
            return false;
        }

        if (addr.Index is not null)
            return false;

        switch (baseType.Kind)
        {
            case ManagedValueKind.ObjectReference when baseType.Type is not null:
                if (
                    (baseType.Type.IsArray || baseType.Type.FullName == "System.Array")
                    && totalOffset == layout.ArrayMaxLengthOffset
                    && width is 4 or 8
                )
                {
                    insts.Add(new IrArrayLength(load.Address, baseVal, load.Result));
                    return true;
                }

                if (baseType.Type.IsArray && baseType.Type.GetArrayRank() == 1 && totalOffset >= layout.ArrayHeaderSize)
                {
                    var elemType = baseType.Type.ElementType;
                    var stride = layout.GetArrayElementStride(elemType);
                    if (stride > 0)
                    {
                        var constIdx = (totalOffset - layout.ArrayHeaderSize) / stride;
                        var innerOff = (totalOffset - layout.ArrayHeaderSize) % stride;
                        if (constIdx is >= 0 and < 65536)
                        {
                            if (IsWholeArrayElement(innerOff, width, stride, elemType, GetType(valueTypes, load.Result)))
                            {
                                var idxConst = new IrValue(nextId++, IrType.Int32);
                                insts.Add(new IrConstant(load.Address, idxConst, (ulong)constIdx));
                                insts.Add(new IrArrayLoad(load.Address, baseVal, idxConst, elemType, load.Result));
                                return true;
                            }
                            if (
                                Il2CppRuntimeLayout.IsStructAggregate(elemType)
                                && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, width, null, out var cElemChain)
                            )
                            {
                                var ptrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
                                var idxConst = new IrValue(nextId++, IrType.Int32);
                                var elemAddr = new IrValue(nextId++, ptrType);
                                insts.Add(new IrConstant(load.Address, idxConst, (ulong)constIdx));
                                insts.Add(new IrArrayElementAddress(load.Address, baseVal, idxConst, elemType, elemAddr));
                                insts.Add(new IrFieldLoad(load.Address, elemAddr, cElemChain, load.Result));
                                return true;
                            }
                        }
                    }
                }

                if (
                    baseType.Type.IsValueType
                    && !Il2CppRuntimeLayout.IsStructAggregate(baseType.Type)
                    && totalOffset == layout.ObjectHeaderSize
                    && width == layout.GetValueStorageSize(baseType.Type)
                )
                {
                    insts.Add(new IrUnbox(load.Address, baseType.Type, baseVal, UnboxAny: true, load.Result));
                    return true;
                }

                if (layout.TryResolveInstanceFieldChain(baseType.Type, false, totalOffset, width, null, out var objChain))
                {
                    if (baseType.Type.IsValueType)
                    {
                        var unboxedPtr = new IrValue(nextId++, layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32);
                        insts.Add(new IrUnbox(load.Address, baseType.Type, baseVal, UnboxAny: false, unboxedPtr));
                        insts.Add(new IrFieldLoad(load.Address, unboxedPtr, objChain, load.Result));
                    }
                    else
                    {
                        insts.Add(new IrFieldLoad(load.Address, baseVal, objChain, load.Result));
                    }
                    return true;
                }
                if (
                    baseType.Type.IsValueType
                    && load.Result.Type is IrType.Int32 or IrType.Int64
                    && layout.IsPurePaddingRange(baseType.Type, isStatic: false, receiverIsValueAddress: false, totalOffset, width)
                )
                {
                    insts.Add(new IrConstant(load.Address, load.Result, 0));
                    return true;
                }
                return false;

            case ManagedValueKind.ByRef:
            case ManagedValueKind.StackSlotAddress:
                if (baseType.Type is null)
                    return false;
                if (totalOffset == 0 && !Il2CppRuntimeLayout.IsStructAggregate(baseType.Type) && width == layout.GetValueStorageSize(baseType.Type))
                {
                    if (
                        defs.TryGetValue(baseVal.Id, out var slotDef)
                        && slotDef is IrSlotAddress sa
                        && Il2CppRuntimeLayout.TypesMatch(sa.SlotType, baseType.Type)
                    )
                        insts.Add(new IrSlotLoad(load.Address, sa.SlotIndex, baseType.Type, load.Result));
                    else
                        insts.Add(new IrIndirectLoad(load.Address, baseVal, baseType.Type, load.Result));
                    return true;
                }
                if (
                    layout.TryResolveInstanceFieldChain(baseType.Type, true, totalOffset, width, null, out var refChain)
                    && !(Il2CppRuntimeLayout.IsStructAggregate(refChain[^1].FieldType) && load.Result.Type is IrType.Float32 or IrType.Float64)
                )
                {
                    insts.Add(new IrFieldLoad(load.Address, baseVal, refChain, load.Result));
                    return true;
                }
                if (
                    totalOffset == 0
                    && width == layout.GetValueStorageSize(baseType.Type)
                    && !(Il2CppRuntimeLayout.IsStructAggregate(baseType.Type) && load.Result.Type is IrType.Float32 or IrType.Float64)
                )
                {
                    insts.Add(new IrIndirectLoad(load.Address, baseVal, baseType.Type, load.Result));
                    return true;
                }
                if (load.Result.Type is IrType.Int32 or IrType.Int64 && layout.IsPureStructPaddingRange(baseType.Type, totalOffset, width))
                {
                    insts.Add(new IrConstant(load.Address, load.Result, 0));
                    return true;
                }
                return false;

            case ManagedValueKind.StaticFieldsPointer when baseType.Type is not null:
                if (layout.TryResolveStaticFieldChain(baseType.Type, totalOffset, width, null, out var staticChain, baseType.Flag))
                {
                    insts.Add(new IrStaticFieldLoad(load.Address, staticChain, load.Result));
                    return true;
                }
                if (
                    load.Result.Type is IrType.Int32 or IrType.Int64
                    && layout.IsPurePaddingRange(baseType.Type, isStatic: true, receiverIsValueAddress: true, totalOffset, width, baseType.Flag)
                )
                {
                    insts.Add(new IrConstant(load.Address, load.Result, 0));
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static bool IsWholeArrayElement(long offset, int width, int stride, TypeInfo element, ManagedValueType value) =>
        offset == 0
        && width == stride
        && (
            !Il2CppRuntimeLayout.IsStructAggregate(element)
            || value.Kind == ManagedValueKind.Value && Il2CppRuntimeLayout.TypesMatch(value.Type, element)
        );

    private static IrValue AdjustArrayIndex(
        ulong address,
        IrValue index,
        int indexStep,
        long elementOffset,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (indexStep != 1)
        {
            var factor = new IrValue(nextId++, index.Type);
            var scaled = new IrValue(nextId++, index.Type);
            insts.Add(new IrConstant(address, factor, (ulong)indexStep));
            insts.Add(new IrNumeric(address, IrNumericOperation.Multiply, [index, factor], scaled));
            index = scaled;
        }
        if (elementOffset == 0)
            return index;
        var offset = new IrValue(nextId++, index.Type);
        var adjusted = new IrValue(nextId++, index.Type);
        insts.Add(new IrConstant(address, offset, IrSemantics.MaskBits(unchecked((ulong)elementOffset), index.Type)));
        insts.Add(new IrNumeric(address, IrNumericOperation.Add, [index, offset], adjusted));
        return adjusted;
    }

    private static bool TryRecoverStore(
        IrStore store,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        MethodBase caller,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var width = store.Access.Width;
        var addr = AddressAnalysis.DecomposeMemoryAccess(
            store.Access,
            store.Pointer,
            defUse,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, valueTypes.AsSpan())
        );
        if (addr.Base is not { } baseVal)
            return false;

        var baseType = GetType(valueTypes, baseVal);
        var totalOffset = addr.Offset;

        // Wasm32 can pack two object references into an i64 store. Preserve the
        // original CLR references when both words and their destinations are known.
        if (
            layout.PointerSize == 4
            && store.Access is { MemoryIndex: 0, Width: 8 }
            && addr.Index is null
            && baseType
                is { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type.IsValueType: true }
                    or { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: false }
            && TryGetPackedWord(store.Value, 0, defs, constants, out var lowWord, 0)
            && lowWord.Bits is null
            && TryGetPackedWord(store.Value, 1, defs, constants, out var highWord, 0)
        )
        {
            var low = lowWord.Source;
            var high = highWord.Source;
            if (
                totalOffset == 0
                && baseType.Type.IsValueType
                && TryCreateSpanFromWords(
                    store.Address,
                    baseVal,
                    baseType.Type,
                    low,
                    high,
                    valueTypes,
                    layout,
                    caller,
                    defUse,
                    ref nextId,
                    insts,
                    highWord.Bits
                )
            )
                return true;
            if (
                highWord.Bits is null
                && ReferenceField(low, totalOffset, out var lowFields)
                && ReferenceField(high, totalOffset + 4, out var highFields)
            )
            {
                insts.Add(new IrFieldStore(store.Address, baseVal, lowFields, low));
                insts.Add(new IrFieldStore(store.Address, baseVal, highFields, high));
                return true;
            }
        }

        bool ReferenceField(IrValue word, long offset, out ImmutableArray<FieldInfo> chain)
        {
            chain = [];
            return GetType(valueTypes, word) is { Kind: ManagedValueKind.ObjectReference, Type: { } source }
                && layout.TryResolveInstanceFieldChain(baseType.Type, baseType.Type.IsValueType, offset, 4, null, out chain)
                && !chain.Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
                && chain[^1].FieldType is { IsValueType: false, IsPointer: false, IsByRef: false, IsGenericParameter: false } fieldType
                && ManagedValueType.IsAssignableToClassOrInterface(source, fieldType);
        }

        // 1. Single-dimensional array element or struct-element subfield store.
        if (
            addr.Index is { } indexVal
            && baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } arrType
            && arrType.GetArrayRank() == 1
        )
        {
            var elemType = arrType.ElementType;
            var stride = layout.GetArrayElementStride(elemType);
            if (stride > 0 && addr.Scale % stride == 0)
            {
                var innerOff = totalOffset - layout.ArrayHeaderSize;
                var elementOffset = Math.DivRem(innerOff, stride, out innerOff);
                if (innerOff < 0)
                {
                    elementOffset--;
                    innerOff += stride;
                }
                if (IsWholeArrayElement(innerOff, width, stride, elemType, GetType(valueTypes, store.Value)))
                {
                    var val = CoerceStoredValue(store.Address, store.Value, elemType, valueTypes, ref nextId, insts);
                    indexVal = AdjustArrayIndex(store.Address, indexVal, addr.Scale / stride, elementOffset, ref nextId, insts);
                    insts.Add(new IrArrayStore(store.Address, baseVal, indexVal, elemType, val));
                    return true;
                }
                if (
                    innerOff >= 0
                    && innerOff < stride
                    && Il2CppRuntimeLayout.IsStructAggregate(elemType)
                    && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, width, null, out var elemChain)
                )
                {
                    var ptrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
                    var elemAddr = new IrValue(nextId++, ptrType);
                    var val = CoerceStoredValue(store.Address, store.Value, elemChain[^1].FieldType, valueTypes, ref nextId, insts);
                    indexVal = AdjustArrayIndex(store.Address, indexVal, addr.Scale / stride, elementOffset, ref nextId, insts);
                    insts.Add(new IrArrayElementAddress(store.Address, baseVal, indexVal, elemType, elemAddr));
                    insts.Add(new IrFieldStore(store.Address, elemAddr, elemChain, val));
                    return true;
                }
            }
            return false;
        }

        if (addr.Index is not null)
            return false;

        switch (baseType.Kind)
        {
            case ManagedValueKind.ObjectReference when baseType.Type is not null:
                if (baseType.Type.IsArray && baseType.Type.GetArrayRank() == 1 && totalOffset >= layout.ArrayHeaderSize)
                {
                    var elemType = baseType.Type.ElementType;
                    var stride = layout.GetArrayElementStride(elemType);
                    if (stride > 0)
                    {
                        var constIdx = (totalOffset - layout.ArrayHeaderSize) / stride;
                        var innerOff = (totalOffset - layout.ArrayHeaderSize) % stride;
                        if (constIdx is >= 0 and < 65536)
                        {
                            if (IsWholeArrayElement(innerOff, width, stride, elemType, GetType(valueTypes, store.Value)))
                            {
                                var idxConst = new IrValue(nextId++, IrType.Int32);
                                var val = CoerceStoredValue(store.Address, store.Value, elemType, valueTypes, ref nextId, insts);
                                insts.Add(new IrConstant(store.Address, idxConst, (ulong)constIdx));
                                insts.Add(new IrArrayStore(store.Address, baseVal, idxConst, elemType, val));
                                return true;
                            }
                            if (
                                innerOff == 0
                                && Il2CppRuntimeLayout.IsStructAggregate(elemType)
                                && width == stride
                                && constants.TryGetValue(store.Value.Id, out var arrZeroBits)
                                && arrZeroBits == 0
                            )
                            {
                                var ptrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
                                var idxConst = new IrValue(nextId++, IrType.Int32);
                                var elemAddr = new IrValue(nextId++, ptrType);
                                insts.Add(new IrConstant(store.Address, idxConst, (ulong)constIdx));
                                insts.Add(new IrArrayElementAddress(store.Address, baseVal, idxConst, elemType, elemAddr));
                                insts.Add(new IrInitValue(store.Address, elemAddr, elemType));
                                return true;
                            }
                            if (
                                Il2CppRuntimeLayout.IsStructAggregate(elemType)
                                && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, width, null, out var sElemChain)
                            )
                            {
                                var ptrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
                                var idxConst = new IrValue(nextId++, IrType.Int32);
                                var elemAddr = new IrValue(nextId++, ptrType);
                                var val = CoerceStoredValue(store.Address, store.Value, sElemChain[^1].FieldType, valueTypes, ref nextId, insts);
                                insts.Add(new IrConstant(store.Address, idxConst, (ulong)constIdx));
                                insts.Add(new IrArrayElementAddress(store.Address, baseVal, idxConst, elemType, elemAddr));
                                insts.Add(new IrFieldStore(store.Address, elemAddr, sElemChain, val));
                                return true;
                            }
                        }
                    }
                }
                if (layout.TryResolveInstanceFieldChain(baseType.Type, false, totalOffset, width, null, out var objChain))
                {
                    var val = CoerceStoredValue(store.Address, store.Value, objChain[^1].FieldType, valueTypes, ref nextId, insts);
                    if (baseType.Type.IsValueType)
                    {
                        var unboxedPtr = new IrValue(nextId++, layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32);
                        insts.Add(new IrUnbox(store.Address, baseType.Type, baseVal, UnboxAny: false, unboxedPtr));
                        insts.Add(new IrFieldStore(store.Address, unboxedPtr, objChain, val));
                    }
                    else
                    {
                        insts.Add(new IrFieldStore(store.Address, baseVal, objChain, val));
                    }
                    return true;
                }
                if (
                    constants.TryGetValue(store.Value.Id, out var objZero)
                    && objZero == 0
                    && layout.TryResolveCoveredFields(
                        baseType.Type,
                        isStatic: false,
                        receiverIsValueAddress: false,
                        totalOffset,
                        width,
                        out var zeroObjFields
                    )
                )
                {
                    EmitZeroFieldStores(
                        store.Address,
                        baseVal,
                        baseType.Type.IsValueType ? baseType.Type : null,
                        isStatic: false,
                        zeroObjFields,
                        layout,
                        ref nextId,
                        insts
                    );
                    return true;
                }
                return false;

            case ManagedValueKind.ByRef:
            case ManagedValueKind.StackSlotAddress:
                if (baseType.Type is null)
                    return false;
                if (totalOffset == 0 && !Il2CppRuntimeLayout.IsStructAggregate(baseType.Type) && width == layout.GetValueStorageSize(baseType.Type))
                {
                    var val = CoerceStoredValue(store.Address, store.Value, baseType.Type, valueTypes, ref nextId, insts);
                    if (
                        defs.TryGetValue(baseVal.Id, out var slotDef)
                        && slotDef is IrSlotAddress sa
                        && Il2CppRuntimeLayout.TypesMatch(sa.SlotType, baseType.Type)
                    )
                        insts.Add(new IrSlotStore(store.Address, sa.SlotIndex, baseType.Type, val));
                    else
                        insts.Add(new IrIndirectStore(store.Address, baseVal, baseType.Type, val));
                    return true;
                }
                if (
                    totalOffset == 0
                    && Il2CppRuntimeLayout.IsStructAggregate(baseType.Type)
                    && width == layout.GetValueStorageSize(baseType.Type)
                    && constants.TryGetValue(store.Value.Id, out var zBits)
                    && zBits == 0
                )
                {
                    insts.Add(new IrInitValue(store.Address, baseVal, baseType.Type));
                    return true;
                }
                if (
                    totalOffset == 0
                    && width == layout.GetValueStorageSize(baseType.Type)
                    && GetType(valueTypes, store.Value) is { Kind: ManagedValueKind.Value, Type: { } storedType }
                    && Il2CppRuntimeLayout.TypesMatch(storedType, baseType.Type)
                )
                {
                    insts.Add(new IrIndirectStore(store.Address, baseVal, baseType.Type, store.Value));
                    return true;
                }
                var storedFieldType =
                    GetType(valueTypes, store.Value) is { Kind: ManagedValueKind.Value, Type: { } aggregate }
                    && layout.GetValueStorageSize(aggregate) == width
                        ? aggregate
                        : null;
                if (layout.TryResolveInstanceFieldChain(baseType.Type, true, totalOffset, width, storedFieldType, out var refChain))
                {
                    if (
                        refChain[^1].FieldType is { IsValueType: false, IsPointer: false, IsByRef: false, IsGenericParameter: false }
                        && GetType(valueTypes, store.Value).Kind
                            is not (ManagedValueKind.ObjectReference or ManagedValueKind.Null or ManagedValueKind.ZeroConstant)
                    )
                        return false;
                    var val = CoerceStoredValue(store.Address, store.Value, refChain[^1].FieldType, valueTypes, ref nextId, insts);
                    insts.Add(new IrFieldStore(store.Address, baseVal, refChain, val));
                    return true;
                }
                if (
                    constants.TryGetValue(store.Value.Id, out var refZero)
                    && refZero == 0
                    && layout.TryResolveCoveredFields(
                        baseType.Type,
                        isStatic: false,
                        receiverIsValueAddress: true,
                        totalOffset,
                        width,
                        out var zeroRefFields
                    )
                )
                {
                    EmitZeroFieldStores(store.Address, baseVal, boxedValueType: null, isStatic: false, zeroRefFields, layout, ref nextId, insts);
                    return true;
                }
                if (layout.IsPureStructPaddingRange(baseType.Type, totalOffset, width))
                {
                    return true;
                }
                return false;

            case ManagedValueKind.StaticFieldsPointer when baseType.Type is not null:
                if (layout.TryResolveStaticFieldChain(baseType.Type, totalOffset, width, null, out var staticChain, baseType.Flag))
                {
                    var val = CoerceStoredValue(store.Address, store.Value, staticChain[^1].FieldType, valueTypes, ref nextId, insts);
                    insts.Add(new IrStaticFieldStore(store.Address, staticChain, val));
                    return true;
                }
                if (
                    constants.TryGetValue(store.Value.Id, out var staticZero)
                    && staticZero == 0
                    && layout.TryResolveCoveredFields(
                        baseType.Type,
                        isStatic: true,
                        receiverIsValueAddress: true,
                        totalOffset,
                        width,
                        out var zeroStaticFields,
                        baseType.Flag
                    )
                )
                {
                    EmitZeroFieldStores(store.Address, default, boxedValueType: null, isStatic: true, zeroStaticFields, layout, ref nextId, insts);
                    return true;
                }
                if (layout.IsPurePaddingRange(baseType.Type, isStatic: true, receiverIsValueAddress: true, totalOffset, width, baseType.Flag))
                {
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static bool TryCreateSpanFromWords(
        ulong address,
        IrValue destination,
        TypeInfo span,
        IrValue pointer,
        IrValue length,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        MethodBase caller,
        DefUseIndex definitions,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions,
        uint? lengthBits = null
    )
    {
        if (
            !span.IsGenericType
            || span.Assembly != layout.SystemObjectType.Assembly
            || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
            || layout.GetValueStorageSize(span) != 8
            || span.GetGenericArguments() is not [var element]
            || GetType(types, pointer) is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: var pointed }
            || lengthBits is null
                && GetType(types, length)
                    is not { Kind: ManagedValueKind.Scalar, Type.FullName: "System.Int32" or "System.UInt32" }
                        and not { Kind: ManagedValueKind.ZeroConstant }
            || !layout.TryResolveInstanceFieldChain(span, true, 0, 4, null, out var ptrFields)
            || ptrFields
                is not [{ Name: "_pointer", FieldType: { IsGenericType: true } reference }, { Name: "_value", FieldType.FullName: "System.IntPtr" }]
            || reference.Assembly != span.Assembly
            || reference.GetGenericTypeDefinition().FullName != "System.ByReference`1"
            || reference.GetGenericArguments() is not [var referentType]
            || referentType != element
            || !layout.TryResolveInstanceFieldChain(span, true, 4, 4, null, out var lenFields)
            || lenFields is not [{ Name: "_length", FieldType.FullName: "System.Int32" }]
        )
            return false;
        ImmutableArray<FieldInfo> bufferFields = [];
        if (pointed != element)
        {
            var elementSize = layout.GetValueStorageSize(element);
            if (
                lengthBits is not { } count
                || elementSize <= 0
                || (long)count * elementSize > layout.GetValueStorageSize(pointed)
                || !layout.TryResolveFixedBufferElement(
                    pointed,
                    false,
                    true,
                    0,
                    (int)Math.Max(elementSize, (long)count * elementSize),
                    out bufferFields,
                    out var byteOffset
                )
                || byteOffset != 0
                || bufferFields[^1].FieldType != element
            )
                return false;
        }
        foreach (var ctor in span.DeclaredConstructors)
        {
            if (
                ctor.IsStatic
                || ctor.RootDefinition == caller?.RootDefinition
                || !(ctor.IsPublic || ctor.IsAssembly && caller?.Assembly == span.Assembly)
                || ctor.DeclaredParameters
                    is not [{ ParameterType: { IsByRef: true, ElementType: var referent } }, { ParameterType.FullName: "System.Int32" }]
                || referent != element
            )
                continue;
            // Keep the GC-tracked byref as the constructor operand. Encoding it in
            // a CLR integer would lose its identity if the backing object moves.
            instructions.Add(
                new IrManagedCall(
                    address,
                    IrManagedCallKind.DirectInstance,
                    ctor,
                    destination,
                    [GetPointer(ref nextId), GetLength(ref nextId)],
                    null,
                    false
                )
            );
            return true;
        }
        // Inlining can cross the internal byref constructor's assembly boundary.
        // Use the public factory with the same byref/length contract when present.
        var factoryName = span.GetGenericTypeDefinition().FullName == "System.Span`1" ? "CreateSpan" : "CreateReadOnlySpan";
        var factory = span
            .Assembly.GetType("System.Runtime.InteropServices.MemoryMarshal")
            ?.DeclaredMethods.Where(m =>
                m.Name == factoryName
                && m.IsPublic
                && m.IsStatic
                && m.IsGenericMethodDefinition
                && m.GetGenericArguments().Length == 1
                && m.RootDefinition != caller?.RootDefinition
            )
            .Select(m => (MethodInfo)m.MakeGenericMethod(element))
            .FirstOrDefault(m =>
                m.ReturnType == span
                && m.DeclaredParameters
                    is [{ ParameterType: { IsByRef: true, ElementType: var referent } }, { ParameterType.FullName: "System.Int32" }]
                && referent == element
            );
        if (factory is not null)
        {
            var result = new IrValue(nextId++, IrType.Aggregate);
            instructions.Add(
                new IrManagedCall(address, IrManagedCallKind.Static, factory, null, [GetPointer(ref nextId), GetLength(ref nextId)], result, false)
            );
            instructions.Add(new IrIndirectStore(address, destination, span, result));
            return true;
        }
        var source = AddressAnalysis.DecomposePointer(pointer, definitions);
        if (
            lengthBits is not null
            || source is not { Base: { } array, Index: null }
            || source.Offset != layout.ArrayHeaderSize
            || GetType(types, array) is not { Kind: ManagedValueKind.ObjectReference, Type.IsArray: true } arrayType
            || arrayType.Type.GetArrayRank() != 1
            || arrayType.Type.ElementType != element
            || !(element.IsValueType || element.IsSealed)
            || definitions.GetDefinition(length).Instruction is not IrArrayLength { Array: var lengthArray }
            || lengthArray != array
        )
            return false;
        var arrayConstructor = span.DeclaredConstructors.FirstOrDefault(c =>
            c.IsPublic
            && !c.IsStatic
            && c.RootDefinition != caller?.RootDefinition
            && c.DeclaredParameters is [{ ParameterType: var parameter }]
            && parameter == arrayType.Type
        );
        if (arrayConstructor is null)
            return false;
        // The entire array supplies both words. Exact element types avoid adding
        // a covariance check to a pointer-based span over another array subtype.
        instructions.Add(new IrManagedCall(address, IrManagedCallKind.DirectInstance, arrayConstructor, destination, [array], null, false));
        return true;

        IrValue GetLength(ref int nextValue)
        {
            if (lengthBits is not { } bits)
                return length;
            var constant = new IrValue(nextValue++, IrType.Int32);
            instructions.Add(new IrConstant(address, constant, bits));
            return constant;
        }

        IrValue GetPointer(ref int nextValue)
        {
            if (bufferFields.IsEmpty)
                return pointer;
            var first = new IrValue(nextValue++, pointer.Type);
            instructions.Add(new IrFieldAddress(address, pointer, bufferFields, first));
            return first;
        }
    }

    private static bool TryClearOverlappingFields(
        IrBlock block,
        int index,
        Dictionary<int, ulong> constants,
        DefUseIndex definitions,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions,
        out int consumed
    )
    {
        consumed = 0;
        var ranges = new List<(long Start, long End)>();
        IrValue receiver = default;
        for (var i = index; i < block.Instructions.Length; i++)
        {
            if (
                block.Instructions[i] is not IrStore { Access.MemoryIndex: 0 } store
                || !constants.TryGetValue(store.Value.Id, out var bits)
                || bits != 0
            )
                break;
            var address = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, definitions);
            if (address.Base is not { } root || address.Index is not null || address.Offset < 0 || i != index && root != receiver)
                break;
            receiver = root;
            ranges.Add((address.Offset, address.Offset + store.Access.Width));
        }
        if (ranges.Count < 2)
            return false;
        var receiverType = GetType(types, receiver);
        if (
            receiverType
            is not { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: false }
                and not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type.IsValueType: true }
        )
            return false;
        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(long Start, long End)>();
        var overlaps = false;
        foreach (var range in ranges)
        {
            if (merged.Count == 0 || range.Start > merged[^1].End)
                merged.Add(range);
            else
            {
                overlaps |= range.Start < merged[^1].End;
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            }
        }
        if (!overlaps)
            return false;
        var covered = ImmutableArray.CreateBuilder<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)>();
        foreach (var (start, end) in merged)
        {
            if (
                end - start > int.MaxValue
                || !layout.TryResolveCoveredFields(receiverType.Type, false, receiverType.Type.IsValueType, start, (int)(end - start), out var fields)
                || fields.Sum(f => layout.GetValueStorageSize(f.FieldType)) != end - start
                || fields.Any(static f => f.Chain.Any(static member => Il2CppRuntimeLayout.IsExplicitLayout(member.DeclaringType)))
            )
                return false;
            covered.AddRange(fields);
        }
        // LLVM can clear an unaligned tail before or after wider aligned stores.
        // Merge only uninterrupted zero writes to the same object, with exact field
        // coverage; no read, call, or partial reference write may cross the rewrite.
        EmitZeroFieldStores(block.Instructions[index].Address, receiver, null, false, covered.ToImmutable(), layout, ref nextId, instructions);
        consumed = ranges.Count;
        return true;
    }

    internal static void EmitZeroFieldStores(
        ulong address,
        IrValue receiver,
        TypeInfo boxedValueType,
        bool isStatic,
        ImmutableArray<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)> fields,
        Il2CppRuntimeLayout layout,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var ptrIrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;
        var targetReceiver = receiver;
        if (!isStatic && boxedValueType is not null)
        {
            targetReceiver = new IrValue(nextId++, ptrIrType);
            insts.Add(new IrUnbox(address, boxedValueType, receiver, UnboxAny: false, targetReceiver));
        }

        foreach (var (chain, fieldType) in fields)
        {
            if (Il2CppRuntimeLayout.IsStructAggregate(fieldType))
            {
                var fieldAddr = new IrValue(nextId++, ptrIrType);
                if (isStatic)
                    insts.Add(new IrStaticFieldAddress(address, chain, fieldAddr));
                else
                    insts.Add(new IrFieldAddress(address, targetReceiver, chain, fieldAddr));
                insts.Add(new IrInitValue(address, fieldAddr, fieldType));
                continue;
            }

            IrValue zeroVal;
            if (!fieldType.IsValueType && !fieldType.IsByRef && !fieldType.IsPointer)
            {
                zeroVal = new IrValue(nextId++, ptrIrType);
                insts.Add(new IrNullConstant(address, fieldType, zeroVal));
            }
            else
            {
                var scalarIr = GuardAndHelperRewriter.ValueLoadIrType(fieldType, layout.PointerSize);
                zeroVal = new IrValue(nextId++, scalarIr);
                insts.Add(new IrConstant(address, zeroVal, 0));
            }

            if (isStatic)
                insts.Add(new IrStaticFieldStore(address, chain, zeroVal));
            else
                insts.Add(new IrFieldStore(address, targetReceiver, chain, zeroVal));
        }
    }

    private static bool TryRecoverDirectCall(
        IrDirectCall call,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (call.Target.ManagedMethods.IsEmpty)
            return false;

        var callee = ManagedTypePropagation.TryResolveDirectCallee(call, frontend, valueTypes.AsSpan());
        if (callee is null)
            return false;

        var dispatch =
            callee.IsStatic ? IrManagedCallKind.Static
            : callee.DeclaringType.IsInterface ? IrManagedCallKind.Interface
            : callee.Name == "Invoke" && Il2CppRuntimeLayout.TryResolveDelegateInvoke(callee.DeclaringType, out _) ? IrManagedCallKind.DelegateInvoke
            : IrManagedCallKind.DirectInstance;

        return TryEmitManagedCall(
            call.Address,
            dispatch,
            callee,
            call.Target,
            call.Arguments,
            call.Results,
            call.IsTailCall,
            defs,
            constants,
            defUse,
            frontend,
            layout,
            valueTypes,
            ref nextId,
            insts
        );
    }

    private static bool TryRecoverIndirectCall(
        IrIndirectCall call,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var slotType = GetType(valueTypes, call.Slot);
        if (
            call.TableIndex == 0
            && slotType is { Kind: ManagedValueKind.MethodCodePointer, Method: { } method }
            && !call.Arguments.IsEmpty
            && GetType(valueTypes, call.Arguments[^1]) is { Kind: ManagedValueKind.MethodPointer } context
            && context.Method == method
        )
        {
            var dispatch =
                method.IsStatic ? IrManagedCallKind.Static
                : method.DeclaringType.IsInterface ? IrManagedCallKind.Interface
                : IrManagedCallKind.DirectInstance;
            return TryEmitManagedCall(
                call.Address,
                dispatch,
                method,
                null,
                call.Arguments,
                call.Results,
                call.IsTailCall,
                defs,
                constants,
                defUse,
                frontend,
                layout,
                valueTypes,
                ref nextId,
                insts
            );
        }
        if (slotType.Kind == ManagedValueKind.VTableMethodPointer)
        {
            MethodBase target;
            IrManagedCallKind kind;
            if (slotType.IsInterfaceMethodPointer)
            {
                if (!layout.TryResolveInterfaceSlot(slotType.Type, slotType.Index, out target))
                    return false;
                kind = IrManagedCallKind.Interface;
            }
            else
            {
                target = layout.ResolveVirtualMethodBySlot(slotType.Type, slotType.Index);
                if (target is null)
                    return false;
                kind = IrManagedCallKind.Virtual;
            }

            return TryEmitManagedCall(
                call.Address,
                kind,
                target,
                directTarget: null,
                call.Arguments,
                call.Results,
                call.IsTailCall,
                defs,
                constants,
                defUse,
                frontend,
                layout,
                valueTypes,
                ref nextId,
                insts
            );
        }

        if (
            ManagedTypePropagation.TryResolveDelegateThunk(
                call,
                frontend,
                layout,
                defUse,
                valueTypes.AsSpan(),
                out var thunkInvoke,
                out var thunkArgs
            )
        )
        {
            return TryEmitManagedCall(
                call.Address,
                IrManagedCallKind.DelegateInvoke,
                thunkInvoke,
                null,
                thunkArgs,
                call.Results,
                call.IsTailCall,
                defs,
                constants,
                defUse,
                frontend,
                layout,
                valueTypes,
                ref nextId,
                insts
            );
        }

        if (
            call.Arguments.Length >= 1
            && GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ObjectReference, Type: { } delType }
            && Il2CppRuntimeLayout.TryResolveDelegateInvoke(delType, out var invokeMethod)
        )
        {
            return TryEmitManagedCall(
                call.Address,
                IrManagedCallKind.DelegateInvoke,
                invokeMethod,
                directTarget: null,
                call.Arguments,
                call.Results,
                call.IsTailCall,
                defs,
                constants,
                defUse,
                frontend,
                layout,
                valueTypes,
                ref nextId,
                insts
            );
        }

        return false;
    }

    private static bool TryEmitManagedCall(
        ulong address,
        IrManagedCallKind dispatchKind,
        MethodBase callee,
        IrFunctionTarget directTarget,
        ImmutableArray<IrValue> nativeArgs,
        ImmutableArray<IrValue> nativeResults,
        bool isTailCall,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (!frontend.TryDescribeCallSignature(callee, out var sig) || sig.Parameters.Length != nativeArgs.Length)
            return false;

        if (sig.UsesReturnBuffer)
        {
            if (!nativeResults.IsEmpty)
                return false;
        }
        else if (sig.NativeReturnType is { } expectedRet)
        {
            if (nativeResults.Length != 1 || nativeResults[0].Type != expectedRet)
                return false;
        }
        else if (!nativeResults.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < sig.Parameters.Length; i++)
        {
            if (nativeArgs[i].Type != sig.Parameters[i].NativeType)
                return false;
        }

        IrValue? returnBufferPtr = null;
        IrValue? receiver = null;
        var managedArgs = ImmutableArray.CreateBuilder<IrValue>(callee.DeclaredParameters.Count);

        for (var i = 0; i < sig.Parameters.Length; i++)
        {
            var binding = sig.Parameters[i];
            var argVal = nativeArgs[i];
            switch (binding.Role)
            {
                case AbiParameterRole.ReturnBuffer:
                    returnBufferPtr = MaterializeByRefOperand(address, argVal, binding.ManagedType, defUse, layout, valueTypes, ref nextId, insts);
                    break;

                case AbiParameterRole.This:
                    if (
                        directTarget is not null
                        && dispatchKind == IrManagedCallKind.DirectInstance
                        && !IsArgumentTypePlausible(GetType(valueTypes, argVal), binding.ManagedType, binding.PassedByAddress, constants, argVal)
                        && frontend.IsNativeParameterUnused(directTarget, i)
                    )
                    {
                        receiver = EmitDefaultArgument(address, binding.ManagedType, binding.PassedByAddress, argVal.Type, ref nextId, insts);
                    }
                    else if (binding.PassedByAddress)
                    {
                        receiver = MaterializeByRefOperand(address, argVal, binding.ManagedType, defUse, layout, valueTypes, ref nextId, insts);
                    }
                    else
                    {
                        receiver = CoerceManagedOperand(address, argVal, binding.ManagedType, defs, constants, valueTypes, ref nextId, insts);
                    }
                    break;

                case AbiParameterRole.Parameter:
                    var isSelfCtorArg =
                        callee is ConstructorInfo
                        && receiver.HasValue
                        && argVal == receiver.Value
                        && defs.TryGetValue(argVal.Id, out var rDef)
                        && rDef is IrNewObject;
                    if (
                        directTarget is not null
                        && (
                            isSelfCtorArg
                            || !IsArgumentTypePlausible(
                                GetType(valueTypes, argVal),
                                binding.ManagedType,
                                binding.ManagedType.IsByRef || binding.ManagedType.IsPointer || binding.PassedByAddress,
                                constants,
                                argVal
                            )
                        )
                        && frontend.IsNativeParameterUnused(directTarget, i)
                    )
                    {
                        managedArgs.Add(
                            EmitDefaultArgument(
                                address,
                                binding.ManagedType,
                                binding.ManagedType.IsByRef || binding.ManagedType.IsPointer,
                                argVal.Type,
                                ref nextId,
                                insts
                            )
                        );
                        break;
                    }
                    if (binding.ManagedType.IsByRef || binding.ManagedType.IsPointer)
                    {
                        var elemType = binding.ManagedType.ElementType;
                        var byRefVal = MaterializeByRefOperand(address, argVal, elemType, defUse, layout, valueTypes, ref nextId, insts);
                        managedArgs.Add(byRefVal);
                    }
                    else if (binding.PassedByAddress)
                    {
                        var addrVal = MaterializeByRefOperand(address, argVal, binding.ManagedType, defUse, layout, valueTypes, ref nextId, insts);
                        var loadedStruct = new IrValue(nextId++, GuardAndHelperRewriter.ValueLoadIrType(binding.ManagedType, layout.PointerSize));
                        if (
                            defs.TryGetValue(addrVal.Id, out var slotDef)
                            && slotDef is IrSlotAddress sa
                            && Il2CppRuntimeLayout.TypesMatch(sa.SlotType, binding.ManagedType)
                        )
                            insts.Add(new IrSlotLoad(address, sa.SlotIndex, binding.ManagedType, loadedStruct));
                        else
                            insts.Add(new IrIndirectLoad(address, addrVal, binding.ManagedType, loadedStruct));
                        managedArgs.Add(loadedStruct);
                    }
                    else
                    {
                        managedArgs.Add(CoerceManagedOperand(address, argVal, binding.ManagedType, defs, constants, valueTypes, ref nextId, insts));
                    }
                    break;

                case AbiParameterRole.MethodInfo:
                    break;
            }
        }

        if (sig.UsesReturnBuffer && returnBufferPtr is { } retDst)
        {
            var retVal = new IrValue(nextId++, GuardAndHelperRewriter.ValueLoadIrType(sig.ManagedReturnType, layout.PointerSize));
            insts.Add(new IrManagedCall(address, dispatchKind, callee, receiver, managedArgs.ToImmutable(), retVal, isTailCall));
            if (
                defs.TryGetValue(retDst.Id, out var dstDef)
                && dstDef is IrSlotAddress dstSlot
                && Il2CppRuntimeLayout.TypesMatch(dstSlot.SlotType, sig.ManagedReturnType)
            )
                insts.Add(new IrSlotStore(address, dstSlot.SlotIndex, sig.ManagedReturnType, retVal));
            else
                insts.Add(new IrIndirectStore(address, retDst, sig.ManagedReturnType, retVal));
            return true;
        }

        IrValue? callResult = nativeResults.Length == 1 ? nativeResults[0] : null;
        insts.Add(new IrManagedCall(address, dispatchKind, callee, receiver, managedArgs.ToImmutable(), callResult, isTailCall));
        return true;
    }

    private static bool IsArgumentTypePlausible(
        ManagedValueType actual,
        TypeInfo expectedType,
        bool expectsAddress,
        Dictionary<int, ulong> constants,
        IrValue rawValue
    )
    {
        if (expectedType is null || actual.Kind == ManagedValueKind.Unresolved)
            return true;
        if (actual.Kind == ManagedValueKind.ZeroConstant || (constants.TryGetValue(rawValue.Id, out var bits) && bits == 0))
            return true;
        if (expectsAddress)
            return actual.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Scalar or ManagedValueKind.Value;
        if (expectedType.IsGenericParameter)
            return true;
        if (!expectedType.IsValueType)
            return actual.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.Null or ManagedValueKind.Value;
        return actual.Kind is not (ManagedValueKind.ObjectReference or ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress);
    }

    private static IrValue EmitDefaultArgument(
        ulong address,
        TypeInfo expectedType,
        bool asAddress,
        IrType nativeIrType,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var val = new IrValue(nextId++, nativeIrType);
        if (!asAddress && expectedType is { IsValueType: false, IsByRef: false, IsPointer: false })
            insts.Add(new IrNullConstant(address, expectedType, val));
        else
            insts.Add(new IrConstant(address, val, 0));
        return val;
    }

    private static bool TryRecoverPackedComparison(
        IrNumeric numeric,
        Dictionary<int, ulong> constants,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (
            numeric.Inputs is not [var packed, var constant]
            || GetType(types, packed) is not { Kind: ManagedValueKind.Value, Type: { } type }
            || layout.GetValueStorageSize(type) != 8
            || !constants.TryGetValue(constant.Id, out var bits)
            || !layout.TryResolveInstanceFieldChain(type, true, 4, 4, null, out var chain)
        )
            return false;
        // Unsigned comparisons at a 32-bit boundary depend only on the high field.
        var boundary = numeric.Operation switch
        {
            IrNumericOperation.LessOrEqualUnsigned or IrNumericOperation.GreaterUnsigned => (uint)bits == uint.MaxValue,
            IrNumericOperation.LessUnsigned or IrNumericOperation.GreaterOrEqualUnsigned => (uint)bits == 0,
            _ => false,
        };
        if (!boundary || chain[^1].FieldType is not { IsValueType: true } fieldType || Il2CppRuntimeLayout.IsStructAggregate(fieldType))
            return false;
        var high = new IrValue(nextId++, IrType.Int32);
        var limit = new IrValue(nextId++, IrType.Int32);
        instructions.Add(new IrFieldLoad(numeric.Address, packed, chain, high));
        instructions.Add(new IrConstant(numeric.Address, limit, bits >> 32));
        instructions.Add(numeric with { Inputs = [high, limit] });
        return true;
    }

    private static bool TryRecoverPackedFieldStore(
        IrFieldStore store,
        Dictionary<int, IrInstruction> definitions,
        Dictionary<int, ulong> constants,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        var type = store.FieldChain[^1].FieldType;
        if (
            store.Value.Type != IrType.Int64
            || !Il2CppRuntimeLayout.IsStructAggregate(type)
            || layout.GetValueStorageSize(type) != 8
            || GetType(types, store.Value).Kind == ManagedValueKind.Value
        )
            return false;
        if (constants.TryGetValue(store.Value.Id, out var bits) && bits == 0)
        {
            var address = new IrValue(nextId++, store.Instance.Type);
            instructions.Add(new IrFieldAddress(store.Address, store.Instance, store.FieldChain, address));
            instructions.Add(new IrInitValue(store.Address, address, type));
            return true;
        }
        if (
            type.IsGenericType
            && type.Assembly == layout.SystemObjectType.Assembly
            && type.GetGenericTypeDefinition().FullName is "System.Span`1" or "System.ReadOnlySpan`1"
        )
        {
            // A native word merged across branches is still an aggregate store.
            // Expose its typed destination so incoming span values can be rebuilt
            // before CIL emission attempts to assign an integer to the field.
            var address = new IrValue(nextId++, store.Instance.Type);
            instructions.Add(new IrFieldAddress(store.Address, store.Instance, store.FieldChain, address));
            instructions.Add(new IrStore(store.Address, new(0, 0, 0, 8, false), address, store.Value));
            return true;
        }
        if (!TryGetPackedWords(store.Value, definitions, constants, out var low, out var high))
            return false;
        if (
            !layout.TryResolveInstanceFieldChain(type, true, 0, 4, null, out var lowFields)
            || !layout.TryResolveInstanceFieldChain(type, true, 4, 4, null, out var highFields)
        )
            return false;
        instructions.Add(new IrFieldStore(store.Address, store.Instance, [.. store.FieldChain, .. lowFields], low));
        instructions.Add(new IrFieldStore(store.Address, store.Instance, [.. store.FieldChain, .. highFields], high));
        return true;
    }

    private static bool TryGetPackedWords(
        IrValue value,
        Dictionary<int, IrInstruction> definitions,
        Dictionary<int, ulong> constants,
        out IrValue low,
        out IrValue high
    )
    {
        low = high = default;
        if (
            !TryGetPackedWord(value, 0, definitions, constants, out var lowWord, 0)
            || lowWord.Bits is not null
            || !TryGetPackedWord(value, 1, definitions, constants, out var highWord, 0)
            || highWord.Bits is not null
        )
            return false;
        low = lowWord.Source;
        high = highWord.Source;
        return true;
    }

    private static bool TryRecoverPackedFieldExtraction(
        IrNumeric numeric,
        Dictionary<int, IrInstruction> definitions,
        Dictionary<int, ulong> constants,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (
            numeric is { Operation: IrNumericOperation.And, Inputs: [var left, var right], Result.Type: IrType.Int64 }
            && (constants.ContainsKey(left.Id) || constants.ContainsKey(right.Id))
        )
        {
            var packedValue = constants.ContainsKey(right.Id) ? left : right;
            var mask = constants[constants.ContainsKey(right.Id) ? right.Id : left.Id];
            var fieldOffset = mask == uint.MaxValue ? 0 : 4;
            if (
                mask is uint.MaxValue or 0xFFFFFFFF00000000UL
                && GetType(valueTypes, packedValue) is { Kind: ManagedValueKind.Value, Type: { } packedType }
                && layout.GetValueStorageSize(packedType) == 8
                && layout.TryResolveInstanceFieldChain(packedType, true, fieldOffset, 4, null, out var fields)
                && !fields.Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
                && IsBitProjectableScalar(fields[^1].FieldType)
                && layout.GetValueStorageSize(fields[^1].FieldType) == 4
            )
            {
                // A whole-word mask selects a scalar field from the existing
                // value snapshot. Never reconstruct a reference as integer bits.
                var native = GuardAndHelperRewriter.ValueLoadIrType(fields[^1].FieldType, layout.PointerSize);
                var field = new IrValue(nextId++, native);
                instructions.Add(new IrFieldLoad(numeric.Address, packedValue, fields, field));
                if (native == IrType.Float32)
                {
                    var bits = new IrValue(nextId++, IrType.Int32);
                    instructions.Add(new IrNumeric(numeric.Address, IrNumericOperation.Reinterpret, [field], bits));
                    field = bits;
                }
                var extended = fieldOffset == 0 ? numeric.Result : new IrValue(nextId++, IrType.Int64);
                instructions.Add(new IrNumeric(numeric.Address, IrNumericOperation.ExtendUnsigned, [field], extended));
                if (fieldOffset != 0)
                {
                    var wordShift = new IrValue(nextId++, IrType.Int64);
                    instructions.Add(new IrConstant(numeric.Address, wordShift, 32));
                    instructions.Add(new IrNumeric(numeric.Address, IrNumericOperation.ShiftLeft, [extended, wordShift], numeric.Result));
                }
                return true;
            }
        }
        if (
            numeric
                is {
                    Operation: IrNumericOperation.ShiftRightUnsigned or IrNumericOperation.ShiftRightSigned,
                    Inputs: [var originalPacked, var amount]
                }
            && constants.TryGetValue(amount.Id, out var amountBits)
            && (amountBits & 63) >= 32
            && GetType(valueTypes, originalPacked) is { Kind: ManagedValueKind.Value, Type: { } originalType }
            && layout.GetValueStorageSize(originalType) == 8
            && layout.TryResolveInstanceFieldChain(originalType, true, 4, 4, null, out var highFields)
            && ((amountBits & 63) == 32 || highFields[^1].FieldType.IsValueType)
        )
        {
            if (!highFields[^1].FieldType.IsValueType)
                instructions.Add(new IrFieldLoad(numeric.Address, originalPacked, highFields, numeric.Result));
            else
            {
                var high = new IrValue(nextId++, IrType.Int32);
                instructions.Add(new IrFieldLoad(numeric.Address, originalPacked, highFields, high));
                if ((amountBits & 63) > 32)
                {
                    var highShift = new IrValue(nextId++, IrType.Int32);
                    var shifted = new IrValue(nextId++, IrType.Int32);
                    instructions.Add(new IrConstant(numeric.Address, highShift, (amountBits & 63) - 32));
                    instructions.Add(new IrNumeric(numeric.Address, numeric.Operation, [high, highShift], shifted));
                    high = shifted;
                }
                instructions.Add(
                    new IrNumeric(
                        numeric.Address,
                        numeric.Operation == IrNumericOperation.ShiftRightSigned
                            ? IrNumericOperation.ExtendSigned
                            : IrNumericOperation.ExtendUnsigned,
                        [high],
                        numeric.Result
                    )
                );
            }
            return true;
        }
        if (numeric is not { Operation: IrNumericOperation.Wrap, Inputs: [var packed], Result.Type: IrType.Int32 })
            return false;
        var offset = 0L;
        if (
            definitions.GetValueOrDefault(packed.Id)
                is IrNumeric
                {
                    Operation: IrNumericOperation.ShiftRightUnsigned or IrNumericOperation.ShiftRightSigned,
                    Inputs: [var original, var shift]
                }
            && constants.TryGetValue(shift.Id, out var shiftBits)
            && (shiftBits & 63) == 32
        )
        {
            packed = original;
            offset = 4;
        }
        if (
            GetType(valueTypes, packed) is not { Kind: ManagedValueKind.Value, Type: { } type }
            || layout.GetValueStorageSize(type) != 8
            || !layout.TryResolveInstanceFieldChain(type, true, offset, 4, null, out var chain)
        )
            return false;

        // The high/low halves of a Wasm32 packed aggregate are fields, not CLR
        // pointer bits: managed references may be wider than their native encoding.
        instructions.Add(new IrFieldLoad(numeric.Address, packed, chain, numeric.Result));
        return true;
    }

    private static bool TryMaterializeByRefNumeric(
        IrNumeric num,
        IrMethodBody body,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var resType = GetType(valueTypes, num.Result);
        if (resType.Kind != ManagedValueKind.ByRef || resType.Type is not { } elemType)
            return false;

        var uses = defUse.GetUses(num.Result);
        if (uses.IsEmpty)
            return false;

        var hasManagedOrPhiConsumer = false;
        foreach (var use in uses)
        {
            if (
                use.Kind != ValueUseKind.InstructionOperand
                || FindInstruction(body, use.BlockId, use.InstructionIndex) is not (IrLoad or IrStore or IrNumeric)
            )
            {
                hasManagedOrPhiConsumer = true;
                break;
            }
        }
        if (!hasManagedOrPhiConsumer)
            return false;

        var addr = AddressAnalysis.DecomposePointer(
            num.Result,
            defUse,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, valueTypes.AsSpan())
        );
        if (addr.Base is not { } baseVal)
            return false;

        var baseType = GetType(valueTypes, baseVal);
        var ptrIrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;

        if (
            addr.Index is { } indexVal
            && baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } arrType
            && arrType.GetArrayRank() == 1
        )
        {
            var stride = layout.GetArrayElementStride(arrType.ElementType);
            if (
                stride > 0
                && addr.Scale % stride == 0
                && addr.Offset >= layout.ArrayHeaderSize
                && (addr.Offset - layout.ArrayHeaderSize) % stride == 0
            )
            {
                indexVal = AdjustArrayIndex(
                    num.Address,
                    indexVal,
                    addr.Scale / stride,
                    (addr.Offset - layout.ArrayHeaderSize) / stride,
                    ref nextId,
                    insts
                );
                insts.Add(new IrArrayElementAddress(num.Address, baseVal, indexVal, arrType.ElementType, num.Result));
                return true;
            }
            return false;
        }

        if (addr.Index is not null)
            return false;

        if (
            baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } constArr
            && constArr.GetArrayRank() == 1
            && addr.Offset >= layout.ArrayHeaderSize
        )
        {
            var arrElem = constArr.ElementType;
            var stride = layout.GetArrayElementStride(arrElem);
            if (stride > 0)
            {
                var constIdx = (addr.Offset - layout.ArrayHeaderSize) / stride;
                var innerOff = (addr.Offset - layout.ArrayHeaderSize) % stride;
                if (constIdx is >= 0 and < 65536)
                {
                    if (innerOff == 0 && Il2CppRuntimeLayout.TypesMatch(arrElem, elemType))
                    {
                        var idxConst = new IrValue(nextId++, IrType.Int32);
                        insts.Add(new IrConstant(num.Address, idxConst, (ulong)constIdx));
                        insts.Add(new IrArrayElementAddress(num.Address, baseVal, idxConst, arrElem, num.Result));
                        return true;
                    }
                    if (
                        Il2CppRuntimeLayout.IsStructAggregate(arrElem)
                        && layout.TryResolveInstanceFieldChain(arrElem, true, innerOff, null, elemType, out var arrElemChain)
                    )
                    {
                        var idxConst = new IrValue(nextId++, IrType.Int32);
                        var elemAddr = new IrValue(nextId++, ptrIrType);
                        insts.Add(new IrConstant(num.Address, idxConst, (ulong)constIdx));
                        insts.Add(new IrArrayElementAddress(num.Address, baseVal, idxConst, arrElem, elemAddr));
                        insts.Add(new IrFieldAddress(num.Address, elemAddr, arrElemChain, num.Result));
                        return true;
                    }
                }
            }
        }

        if (
            baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsValueType: true }
            && addr.Offset == layout.ObjectHeaderSize
            && Il2CppRuntimeLayout.TypesMatch(baseType.Type, elemType)
        )
        {
            insts.Add(new IrUnbox(num.Address, baseType.Type, baseVal, UnboxAny: false, num.Result));
            return true;
        }

        if (
            baseType.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
            && baseType.Type is not null
        )
        {
            var isValueAddr = baseType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
            if (layout.TryResolveInstanceFieldChain(baseType.Type, isValueAddr, addr.Offset, null, elemType, out var chain))
            {
                if (baseType.Kind == ManagedValueKind.ObjectReference && baseType.Type.IsValueType)
                {
                    var unboxed = new IrValue(nextId++, ptrIrType);
                    insts.Add(new IrUnbox(num.Address, baseType.Type, baseVal, UnboxAny: false, unboxed));
                    insts.Add(new IrFieldAddress(num.Address, unboxed, chain, num.Result));
                }
                else
                {
                    insts.Add(new IrFieldAddress(num.Address, baseVal, chain, num.Result));
                }
                return true;
            }
        }

        if (
            baseType.Kind == ManagedValueKind.StaticFieldsPointer
            && baseType.Type is not null
            && layout.TryResolveStaticFieldChain(baseType.Type, addr.Offset, null, elemType, out var staticChain, baseType.Flag)
        )
        {
            insts.Add(new IrStaticFieldAddress(num.Address, staticChain, num.Result));
            return true;
        }

        return false;
    }

    private static bool TryRecoverAddressOperand(
        ulong address,
        IrValue ptrOperand,
        TypeInfo expectedElementType,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts,
        out IrValue materialized
    )
    {
        if (
            GetType(valueTypes, ptrOperand).Kind != ManagedValueKind.StaticFieldsPointer
            && (!defUse.IsDefined(ptrOperand) || defUse.GetDefinition(ptrOperand).Instruction is not IrNumeric)
        )
        {
            materialized = ptrOperand;
            return false;
        }
        materialized = MaterializeByRefOperand(address, ptrOperand, expectedElementType, defUse, layout, valueTypes, ref nextId, insts);
        return materialized != ptrOperand;
    }

    private static IrValue MaterializeByRefOperand(
        ulong address,
        IrValue ptrOperand,
        TypeInfo expectedElementType,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var currentType = GetType(valueTypes, ptrOperand);
        var isRawPointerArithmetic = defUse.IsDefined(ptrOperand) && defUse.GetDefinition(ptrOperand).Instruction is IrNumeric;
        if (
            !isRawPointerArithmetic
            && currentType.Kind is ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef
            && expectedElementType is not null
            && (expectedElementType.FullName == "System.Void" || Il2CppRuntimeLayout.TypesMatch(currentType.Type, expectedElementType))
        )
        {
            return ptrOperand;
        }

        var addr = AddressAnalysis.DecomposePointer(
            ptrOperand,
            defUse,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, valueTypes.AsSpan())
        );
        if (addr.Base is not { } baseVal)
            return ptrOperand;

        var baseType = GetType(valueTypes, baseVal);
        var ptrIrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;

        if (
            addr.Index is { } indexVal
            && baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } arrType
            && arrType.GetArrayRank() == 1
        )
        {
            var stride = layout.GetArrayElementStride(arrType.ElementType);
            if (
                stride > 0
                && addr.Scale % stride == 0
                && addr.Offset >= layout.ArrayHeaderSize
                && (addr.Offset - layout.ArrayHeaderSize) % stride == 0
            )
            {
                var elemAddr = new IrValue(nextId++, ptrIrType);
                indexVal = AdjustArrayIndex(
                    address,
                    indexVal,
                    addr.Scale / stride,
                    (addr.Offset - layout.ArrayHeaderSize) / stride,
                    ref nextId,
                    insts
                );
                insts.Add(new IrArrayElementAddress(address, baseVal, indexVal, arrType.ElementType, elemAddr));
                return elemAddr;
            }
            return ptrOperand;
        }

        if (addr.Index is not null)
            return ptrOperand;

        if (
            baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } constArrOp
            && constArrOp.GetArrayRank() == 1
            && addr.Offset >= layout.ArrayHeaderSize
        )
        {
            var arrElem = constArrOp.ElementType;
            var stride = layout.GetArrayElementStride(arrElem);
            if (stride > 0)
            {
                var constIdx = (addr.Offset - layout.ArrayHeaderSize) / stride;
                var innerOff = (addr.Offset - layout.ArrayHeaderSize) % stride;
                if (constIdx is >= 0 and < 65536)
                {
                    if (innerOff == 0 && (expectedElementType is null || Il2CppRuntimeLayout.TypesMatch(arrElem, expectedElementType)))
                    {
                        var idxConst = new IrValue(nextId++, IrType.Int32);
                        var elemAddr = new IrValue(nextId++, ptrIrType);
                        insts.Add(new IrConstant(address, idxConst, (ulong)constIdx));
                        insts.Add(new IrArrayElementAddress(address, baseVal, idxConst, arrElem, elemAddr));
                        return elemAddr;
                    }
                    if (
                        Il2CppRuntimeLayout.IsStructAggregate(arrElem)
                        && layout.TryResolveInstanceFieldChain(arrElem, true, innerOff, null, expectedElementType, out var arrElemChain)
                    )
                    {
                        var idxConst = new IrValue(nextId++, IrType.Int32);
                        var elemAddr = new IrValue(nextId++, ptrIrType);
                        var subAddr = new IrValue(nextId++, ptrIrType);
                        insts.Add(new IrConstant(address, idxConst, (ulong)constIdx));
                        insts.Add(new IrArrayElementAddress(address, baseVal, idxConst, arrElem, elemAddr));
                        insts.Add(new IrFieldAddress(address, elemAddr, arrElemChain, subAddr));
                        return subAddr;
                    }
                }
            }
        }

        if (
            baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsValueType: true }
            && addr.Offset == layout.ObjectHeaderSize
            && (expectedElementType is null || Il2CppRuntimeLayout.TypesMatch(baseType.Type, expectedElementType))
        )
        {
            var unboxed = new IrValue(nextId++, ptrIrType);
            insts.Add(new IrUnbox(address, baseType.Type, baseVal, UnboxAny: false, unboxed));
            return unboxed;
        }

        if (
            baseType.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
            && baseType.Type is not null
        )
        {
            var isValueAddr = baseType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
            if (layout.TryResolveInstanceFieldChain(baseType.Type, isValueAddr, addr.Offset, null, expectedElementType, out var chain))
            {
                var fieldAddr = new IrValue(nextId++, ptrIrType);
                insts.Add(new IrFieldAddress(address, baseVal, chain, fieldAddr));
                return fieldAddr;
            }
        }

        if (
            baseType.Kind == ManagedValueKind.StaticFieldsPointer
            && baseType.Type is not null
            && layout.TryResolveStaticFieldChain(baseType.Type, addr.Offset, null, expectedElementType, out var staticChain, baseType.Flag)
        )
        {
            var sFieldAddr = new IrValue(nextId++, ptrIrType);
            insts.Add(new IrStaticFieldAddress(address, staticChain, sFieldAddr));
            return sFieldAddr;
        }

        return ptrOperand;
    }

    private static IrValue CoerceManagedOperand(
        ulong address,
        IrValue operand,
        TypeInfo expectedType,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (expectedType is null)
            return operand;

        var valType = GetType(valueTypes, operand);

        if (
            !expectedType.IsValueType
            && !expectedType.IsByRef
            && !expectedType.IsPointer
            && (valType.Kind == ManagedValueKind.ZeroConstant || (constants.TryGetValue(operand.Id, out var cBits) && cBits == 0))
            && (!defs.TryGetValue(operand.Id, out var existingDef) || existingDef is not IrNullConstant)
        )
        {
            var nullVal = new IrValue(nextId++, operand.Type);
            insts.Add(new IrNullConstant(address, expectedType, nullVal));
            return nullVal;
        }

        if (expectedType.FullName == "System.RuntimeFieldHandle" && valType is { Kind: ManagedValueKind.FieldPointer, Field: { } field })
        {
            var tokVal = new IrValue(nextId++, operand.Type);
            insts.Add(new IrFieldToken(address, field, tokVal));
            return tokVal;
        }

        if (
            expectedType.FullName == "System.RuntimeTypeHandle"
            && valType.Kind is ManagedValueKind.TypeHandlePointer or ManagedValueKind.ClassPointer
            && valType.Type is not null
            && valType.Flag
        )
        {
            var tokVal = new IrValue(nextId++, operand.Type);
            insts.Add(new IrTypeToken(address, valType.Type, AsSystemType: false, tokVal));
            return tokVal;
        }

        if (
            expectedType.FullName is "System.RuntimeMethodHandle" or "System.IntPtr"
            && valType is { Kind: ManagedValueKind.MethodPointer, Method: { } method }
            && (!defs.TryGetValue(operand.Id, out var mDef) || mDef is not IrMethodToken)
        )
        {
            var tokVal = new IrValue(nextId++, operand.Type);
            insts.Add(new IrMethodToken(address, method, tokVal));
            return tokVal;
        }

        return operand;
    }

    private static bool TryRecoverPackedConstantStore(
        IrStore store,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (!constants.TryGetValue(store.Value.Id, out var bits) || store.Access.Width is < 2 or > 8)
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(
            store.Access,
            store.Pointer,
            defUse,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, valueTypes.AsSpan())
        );
        if (address.Base is not { } receiver || address.Index is not null)
            return false;
        var receiverType = GetType(valueTypes, receiver);
        if (
            receiverType.Type is null
            || receiverType.Kind
                is not (
                    ManagedValueKind.ObjectReference
                    or ManagedValueKind.ByRef
                    or ManagedValueKind.StackSlotAddress
                    or ManagedValueKind.StaticFieldsPointer
                )
        )
            return false;

        var isStatic = receiverType.Kind == ManagedValueKind.StaticFieldsPointer;
        var isValueAddress = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
        var fields = new List<(ImmutableArray<FieldInfo> Chain, ulong Bits)>();
        // Wasm coalesces adjacent field constants into one little-endian store. Require exact,
        // non-overlapping field coverage before replacing it with individual managed stores.
        for (var offset = 0; offset < store.Access.Width; )
        {
            ImmutableArray<FieldInfo> chain;
            var found = isStatic
                ? layout.TryResolveStaticFieldChain(receiverType.Type, address.Offset + offset, null, null, out chain, receiverType.Flag)
                : layout.TryResolveInstanceFieldChain(receiverType.Type, isValueAddress, address.Offset + offset, null, null, out chain);
            if (!found)
            {
                // A coalesced constant may clear alignment bytes between fields.
                // Omit only zero bytes that the concrete layout proves are padding.
                if (
                    ((bits >> (offset * 8)) & 0xff) != 0
                    || !layout.IsPurePaddingRange(receiverType.Type, isStatic, isValueAddress, address.Offset + offset, 1, receiverType.Flag)
                )
                    return false;
                offset++;
                continue;
            }
            var type = chain[^1].FieldType;
            var width = layout.GetValueStorageSize(type);
            if (width <= 0 || width > store.Access.Width - offset || Il2CppRuntimeLayout.IsStructAggregate(type) || type.IsGenericParameter)
                return false;
            var fieldBits = bits >> (offset * 8);
            if (width < 8)
                fieldBits &= (1UL << (width * 8)) - 1;
            if ((!type.IsValueType || type.IsPointer || type.IsByRef) && fieldBits != 0)
                return false;
            fields.Add((chain, fieldBits));
            offset += width;
        }

        if (!isStatic && receiverType.Kind == ManagedValueKind.ObjectReference && receiverType.Type.IsValueType)
        {
            var unboxed = new IrValue(nextId++, receiver.Type);
            insts.Add(new IrUnbox(store.Address, receiverType.Type, receiver, UnboxAny: false, unboxed));
            receiver = unboxed;
        }
        foreach (var (chain, fieldBits) in fields)
        {
            var type = chain[^1].FieldType;
            var value = new IrValue(nextId++, GuardAndHelperRewriter.ValueLoadIrType(type, layout.PointerSize));
            insts.Add(
                !type.IsValueType && !type.IsPointer && !type.IsByRef
                    ? new IrNullConstant(store.Address, type, value)
                    : new IrConstant(store.Address, value, fieldBits)
            );
            insts.Add(isStatic ? new IrStaticFieldStore(store.Address, chain, value) : new IrFieldStore(store.Address, receiver, chain, value));
        }
        return true;
    }

    private static IrValue CoerceStoredValue(
        ulong address,
        IrValue value,
        TypeInfo destinationType,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (
            destinationType is { IsValueType: false, IsByRef: false, IsPointer: false }
            && GetType(valueTypes, value).Kind == ManagedValueKind.ZeroConstant
        )
        {
            var nullVal = new IrValue(nextId++, value.Type);
            insts.Add(new IrNullConstant(address, destinationType, nullVal));
            return nullVal;
        }
        return value;
    }

    private static ImmutableArray<IrInstruction> FuseAllocationsWithConstructors(
        ImmutableArray<IrInstruction> instructions,
        Dictionary<int, IrInstruction> globalDefs,
        ImmutableArray<ManagedValueType> valueTypes,
        out bool anyFused
    )
    {
        anyFused = false;
        if (instructions.Length < 2)
            return instructions;

        var localDefs = new Dictionary<int, IrInstruction>(globalDefs);
        foreach (var inst in instructions)
        {
            foreach (var res in IrSemantics.GetResults(inst))
                localDefs[res.Id] = inst;
        }

        var removedIndices = new HashSet<int>();
        var replacements = new Dictionary<int, IrInstruction>();

        for (var i = 0; i < instructions.Length; i++)
        {
            if (removedIndices.Contains(i) || instructions[i] is not IrNewObject { Constructor: null, Arguments.IsEmpty: true } alloc)
                continue;

            var newObj = alloc.Result;
            for (var j = i + 1; j < instructions.Length; j++)
            {
                var candidate = instructions[j];
                if (
                    candidate
                        is IrManagedCall
                        {
                            DispatchKind: IrManagedCallKind.DirectInstance,
                            Method: ConstructorInfo ctor,
                            Receiver: { } recv,
                            Result: null,
                        } ctorCall
                    && recv == newObj
                    && !ctorCall.Arguments.Contains(newObj)
                    && Il2CppRuntimeLayout.TypesMatch(ctor.DeclaringType, alloc.ObjectType)
                )
                {
                    if (
                        Il2CppRuntimeLayout.TryResolveDelegateInvoke(alloc.ObjectType, out _)
                        && ctorCall.Arguments.Length == 2
                        && TryExtractMethodTarget(ctorCall.Arguments[1], localDefs, valueTypes, out var targetMethod)
                    )
                    {
                        var isVirtual = targetMethod.IsVirtual && !targetMethod.IsFinal && !targetMethod.DeclaringType.IsValueType;
                        replacements[j] = new IrNewDelegate(alloc.Address, alloc.ObjectType, ctorCall.Arguments[0], targetMethod, isVirtual, newObj);
                    }
                    else
                    {
                        replacements[j] = new IrNewObject(alloc.Address, alloc.ObjectType, ctor, ctorCall.Arguments, newObj);
                    }
                    removedIndices.Add(i);
                    anyFused = true;
                    break;
                }

                if (IrSemantics.GetOperands(candidate).Contains(newObj) || IrSemantics.HasSideEffects(candidate))
                    break;
            }
        }

        if (!anyFused)
            return instructions;

        var builder = ImmutableArray.CreateBuilder<IrInstruction>(instructions.Length - removedIndices.Count);
        for (var k = 0; k < instructions.Length; k++)
        {
            if (removedIndices.Contains(k))
                continue;
            builder.Add(replacements.GetValueOrDefault(k, instructions[k]));
        }
        return builder.ToImmutable();
    }

    private static bool TryExtractMethodTarget(
        IrValue methodArg,
        Dictionary<int, IrInstruction> defs,
        ImmutableArray<ManagedValueType> valueTypes,
        out MethodBase targetMethod
    )
    {
        if (defs.TryGetValue(methodArg.Id, out var def) && def is IrMethodToken mt)
        {
            targetMethod = mt.Method;
            return targetMethod is not null;
        }
        if (GetType(valueTypes, methodArg) is { Method: { } m })
        {
            targetMethod = m;
            return true;
        }
        targetMethod = null;
        return false;
    }

    private static bool IsProvenNoreturnManagedCall(ImmutableArray<IrInstruction> originalInstructions, MethodBase callee, IManagedFrontend frontend)
    {
        if (
            !originalInstructions.IsEmpty
            && originalInstructions[^1] is IrDirectCall rawCall
            && frontend.TryGetNativeBody(rawCall.Target, out var rawBody)
        )
            return rawBody.Blocks.All(static b => b.Terminator is not IrReturn) && rawBody.Blocks.Any(static b => b.Terminator is IrTrap);

        var concrete =
            GenericSubstitutionScope.Current is { } subst && callee.ContainsGenericParameters ? subst.ToConcrete(callee.DeclaringType) : null;
        var targetMethod = callee;
        if (concrete is { ContainsGenericParameters: false } && callee.DeclaringType.ContainsGenericParameters && !callee.IsGenericMethod)
        {
            targetMethod = callee.RootDefinition is ConstructorInfo ctor
                ? concrete.GetConstructorByDefinition(ctor)
                : concrete.GetMethodByDefinition((MethodInfo)callee.RootDefinition);
        }
        if (targetMethod is null || targetMethod.VirtualAddress is not { Start: > 0 })
            return false;
        var translated = frontend.Translate(targetMethod);
        return translated.Status == TranslationStatus.Translated
            && translated.Body.Blocks.All(static b => b.Terminator is not IrReturn)
            && translated.Body.Blocks.Any(static b => b.Terminator is IrTrap);
    }

    private static IrMethodBody RecoverInlinedDelegateAllocations(
        IrMethodBody body,
        Dictionary<int, IrInstruction> globalDefs,
        ImmutableArray<ManagedValueType> valueTypes,
        out bool anyChanged
    )
    {
        anyChanged = false;
        var localDefs = new Dictionary<int, IrInstruction>(globalDefs);
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            foreach (var res in IrSemantics.GetResults(inst))
                localDefs[res.Id] = inst;
        }

        var blocks = body.Blocks.ToArray();
        for (var bIdx = 0; bIdx < blocks.Length; bIdx++)
        {
            var block = blocks[bIdx];
            var insts = block.Instructions;
            if (!insts.Any(static i => i is IrNewObject { Constructor: null }))
                continue;

            var removedIndices = new HashSet<int>();
            var replacements = new Dictionary<int, IrInstruction>();
            for (var i = 0; i < insts.Length; i++)
            {
                if (
                    insts[i] is not IrNewObject { Constructor: null, Arguments.IsEmpty: true } alloc
                    || !Il2CppRuntimeLayout.TryResolveDelegateInvoke(alloc.ObjectType, out _)
                )
                    continue;

                var newObj = alloc.Result;
                MethodBase targetMethod = null;
                IrValue? targetObj = null;
                IrValue? methodPtrVal = null;
                var initCompleteIndex = -1;
                var delegateStoreIndices = new List<int>();
                var validBlockUses = true;

                for (var j = i + 1; j < insts.Length; j++)
                {
                    var next = insts[j];
                    if (
                        next is IrFieldStore { FieldChain: [{ DeclaringType.FullName: "System.Delegate", Name: var fieldName }] } store
                        && store.Instance == newObj
                        && (store.Value != newObj || fieldName == "method_code")
                    )
                    {
                        delegateStoreIndices.Add(j);
                        if (fieldName == "method" && TryExtractMethodTarget(store.Value, localDefs, valueTypes, out var m))
                        {
                            targetMethod = m;
                            initCompleteIndex = Math.Max(initCompleteIndex, j);
                        }
                        else if (fieldName == "m_target")
                        {
                            targetObj = store.Value;
                            initCompleteIndex = Math.Max(initCompleteIndex, j);
                        }
                        else if (fieldName == "method_ptr")
                            methodPtrVal = store.Value;
                        continue;
                    }
                    if (
                        next is IrFieldLoad { FieldChain: [{ DeclaringType.FullName: "System.Delegate" }] } load
                        && load.Instance == newObj
                        && targetMethod is not null
                        && targetObj.HasValue
                    )
                        continue;

                    if (IrSemantics.GetOperands(next).Contains(newObj))
                    {
                        if (targetMethod is null || !targetObj.HasValue)
                            validBlockUses = false;
                        break;
                    }
                    // Do not fold across an observable side effect before both `method` and `m_target` are initialized.
                    if ((targetMethod is null || !targetObj.HasValue) && IrSemantics.HasSideEffects(next))
                    {
                        validBlockUses = false;
                        break;
                    }
                }

                if (!validBlockUses || targetMethod is null || !targetObj.HasValue || initCompleteIndex < 0)
                    continue;

                var isVirtual =
                    !targetMethod.IsStatic
                    && targetMethod.IsVirtual
                    && !targetMethod.IsFinal
                    && !targetMethod.DeclaringType.IsValueType
                    && !(methodPtrVal.HasValue && GetType(valueTypes, methodPtrVal.Value).Kind == ManagedValueKind.MethodCodePointer);
                replacements[initCompleteIndex] = new IrNewDelegate(
                    alloc.Address,
                    alloc.ObjectType,
                    targetObj.Value,
                    targetMethod,
                    isVirtual,
                    newObj
                );
                removedIndices.Add(i);
                foreach (var idx in delegateStoreIndices)
                {
                    if (idx != initCompleteIndex)
                        removedIndices.Add(idx);
                }
                anyChanged = true;
            }

            if (replacements.Count > 0)
            {
                var builder = ImmutableArray.CreateBuilder<IrInstruction>(insts.Length - removedIndices.Count);
                for (var k = 0; k < insts.Length; k++)
                {
                    if (removedIndices.Contains(k))
                        continue;
                    builder.Add(replacements.GetValueOrDefault(k, insts[k]));
                }
                blocks[bIdx] = block with { Instructions = builder.ToImmutable() };
            }
        }

        var working = anyChanged ? body with { Blocks = [.. blocks] } : body;
        var freshDelegates = CollectFreshDelegateValues(working);
        if (freshDelegates.Count == 0)
            return working;

        var sweptStores = false;
        var sweptBlocks = ImmutableArray.CreateBuilder<IrBlock>(working.Blocks.Length);
        foreach (var block in working.Blocks)
        {
            var builder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
            {
                if (
                    inst is IrFieldStore { FieldChain: [{ DeclaringType.FullName: "System.Delegate" }] } delStore
                    && freshDelegates.Contains(delStore.Instance.Id)
                )
                {
                    sweptStores = true;
                    continue;
                }
                builder.Add(inst);
            }
            sweptBlocks.Add(block with { Instructions = builder.ToImmutable() });
        }
        if (!sweptStores)
            return working;

        anyChanged = true;
        var afterStores = working with { Blocks = sweptBlocks.ToImmutable() };
        var defUseAfter = new Analysis.Ssa.DefUseIndex(afterStores);
        var finalBlocks = ImmutableArray.CreateBuilder<IrBlock>(afterStores.Blocks.Length);
        foreach (var block in afterStores.Blocks)
        {
            var builder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
            {
                // Fresh IrNewDelegate instances are provably non-null, so unused Delegate bookkeeping loads cannot trap.
                if (
                    inst is IrFieldLoad { FieldChain: [{ DeclaringType.FullName: "System.Delegate" }] } delLoad
                    && freshDelegates.Contains(delLoad.Instance.Id)
                    && defUseAfter.GetUses(delLoad.Result).IsEmpty
                )
                    continue;
                builder.Add(inst);
            }
            finalBlocks.Add(block with { Instructions = builder.ToImmutable() });
        }
        return afterStores with { Blocks = finalBlocks.ToImmutable() };
    }

    private static HashSet<int> CollectFreshDelegateValues(IrMethodBody body)
    {
        var fresh = new HashSet<int>();
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            if (inst is IrNewDelegate newDel)
                fresh.Add(newDel.Result.Id);
        }
        if (fresh.Count == 0)
            return fresh;

        var cfg = new Analysis.ControlFlow.ControlFlowGraph(body);
        bool added;
        do
        {
            added = false;
            for (var b = 1; b < cfg.BlockCount; b++)
            {
                var block = cfg.Blocks[b];
                if (!cfg.IsReachable(block.Id) || block.Parameters.IsEmpty)
                    continue;
                var incoming = cfg.GetIncomingEdges(block.Id);
                if (incoming.IsEmpty)
                    continue;
                for (var p = 0; p < block.Parameters.Length; p++)
                {
                    var param = block.Parameters[p];
                    if (fresh.Contains(param.Id))
                        continue;
                    var allFresh = true;
                    var hasExternal = false;
                    foreach (var edge in incoming)
                    {
                        if (!cfg.IsReachable(edge.SourceBlockId))
                            continue;
                        var arg = edge.Edge.Arguments[p];
                        if (arg.Id == param.Id)
                            continue;
                        hasExternal = true;
                        if (!fresh.Contains(arg.Id))
                        {
                            allFresh = false;
                            break;
                        }
                    }
                    if (hasExternal && allFresh && fresh.Add(param.Id))
                        added = true;
                }
            }
        } while (added);
        return fresh;
    }

    private static IrMethodBody UnpackConflictingScalarStructJoins(
        IrMethodBody body,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        out bool anyChanged
    )
    {
        anyChanged = false;
        var cfg = new Analysis.ControlFlow.ControlFlowGraph(body);
        var blocks = body.Blocks.ToArray();
        var blockIndexById = new Dictionary<int, int>(blocks.Length);
        for (var i = 0; i < blocks.Length; i++)
            blockIndexById[blocks[i].Id] = i;

        for (var b = 1; b < blocks.Length; b++)
        {
            var targetBlock = blocks[b];
            if (!cfg.IsReachable(targetBlock.Id) || targetBlock.Parameters.IsEmpty)
                continue;
            var incoming = cfg.GetIncomingEdges(targetBlock.Id);
            if (incoming.IsEmpty)
                continue;

            for (var p = 0; p < targetBlock.Parameters.Length; p++)
            {
                var param = targetBlock.Parameters[p];
                if (param.Type is not (IrType.Int32 or IrType.Int64) || GetType(valueTypes, param).Kind != ManagedValueKind.Conflict)
                    continue;

                var byteWidth = param.Type == IrType.Int64 ? 8 : 4;
                var hasPackableStruct = false;
                var hasScalar = false;
                var allCompatible = true;
                foreach (var edge in incoming)
                {
                    if (!cfg.IsReachable(edge.SourceBlockId))
                        continue;
                    var arg = edge.Edge.Arguments[p];
                    var argType = GetType(valueTypes, arg);
                    if (argType.Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant)
                    {
                        hasScalar = true;
                        continue;
                    }
                    if (
                        argType is { Kind: ManagedValueKind.Value, Type: { } sType }
                        && Il2CppRuntimeLayout.IsStructAggregate(sType)
                        && layout.GetValueStorageSize(sType) == byteWidth
                        && TryCollectScalarFieldSlices(sType, byteWidth, layout, out _)
                    )
                    {
                        hasPackableStruct = true;
                        continue;
                    }
                    allCompatible = false;
                    break;
                }
                if (!allCompatible || !hasPackableStruct || !hasScalar)
                    continue;

                foreach (var srcId in incoming.Where(e => cfg.IsReachable(e.SourceBlockId)).Select(static e => e.SourceBlockId).Distinct())
                {
                    var srcIdx = blockIndexById[srcId];
                    var srcBlock = blocks[srcIdx];
                    var extraInsts = new List<IrInstruction>();
                    var localNextId = nextId;
                    IrEdge RewriteEdge(IrEdge edge)
                    {
                        if (edge.Target != targetBlock.Id)
                            return edge;
                        var arg = edge.Arguments[p];
                        var argType = GetType(valueTypes, arg);
                        if (
                            argType is not { Kind: ManagedValueKind.Value, Type: { } sType }
                            || !TryCollectScalarFieldSlices(sType, byteWidth, layout, out var slices)
                        )
                            return edge;
                        var packed = EmitPackedStructScalar(srcBlock.Terminator.Address, arg, param.Type, slices, ref localNextId, extraInsts);
                        return edge with { Arguments = edge.Arguments.SetItem(p, packed) };
                    }

                    var newTerm = srcBlock.Terminator switch
                    {
                        IrBranch br => br with { Edge = RewriteEdge(br.Edge) },
                        IrConditionalBranch cbr => cbr with { WhenTrue = RewriteEdge(cbr.WhenTrue), WhenFalse = RewriteEdge(cbr.WhenFalse) },
                        IrSwitch sw => sw with { Cases = [.. sw.Cases.Select(RewriteEdge)], Default = RewriteEdge(sw.Default) },
                        _ => srcBlock.Terminator,
                    };
                    if (extraInsts.Count > 0)
                    {
                        nextId = localNextId;
                        blocks[srcIdx] = srcBlock with { Instructions = [.. srcBlock.Instructions, .. extraInsts], Terminator = newTerm };
                        anyChanged = true;
                    }
                }
            }
        }

        return anyChanged ? body with { Blocks = [.. blocks], ValueCount = nextId } : body;
    }

    private static bool TryCollectScalarFieldSlices(
        TypeInfo structType,
        int byteWidth,
        Il2CppRuntimeLayout layout,
        out List<(ImmutableArray<FieldInfo> Chain, int Offset, int Width, IrType NativeType)> fields
    )
    {
        fields = [];
        for (var part = 0; part < byteWidth; )
        {
            var found = false;
            foreach (var width in new[] { 8, 4, 2, 1 })
            {
                if (part + width > byteWidth || !layout.TryResolveInstanceFieldChain(structType, true, part, width, null, out var chain))
                    continue;
                var fieldType = chain[^1].FieldType;
                if (fieldType.IsEnum)
                    fieldType = fieldType.GetEnumUnderlyingType();
                var nativeType = fieldType.FullName switch
                {
                    "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Char" or "System.Int32" or "System.UInt32" =>
                        IrType.Int32,
                    "System.Int64" or "System.UInt64" => IrType.Int64,
                    "System.Single" => IrType.Float32,
                    "System.Double" => IrType.Float64,
                    _ => IrType.Aggregate,
                };
                if (nativeType == IrType.Aggregate || layout.GetValueStorageSize(fieldType) != width)
                    continue;
                fields.Add((chain, part, width, nativeType));
                part += width;
                found = true;
                break;
            }
            if (!found)
                return false;
        }
        return fields.Count > 0;
    }

    private static IrValue EmitPackedStructScalar(
        ulong address,
        IrValue structValue,
        IrType carrierType,
        List<(ImmutableArray<FieldInfo> Chain, int Offset, int Width, IrType NativeType)> fields,
        ref int nextId,
        ICollection<IrInstruction> insts
    )
    {
        IrValue combined = default;
        foreach (var field in fields)
        {
            var bitsType = field.Width == 8 ? IrType.Int64 : IrType.Int32;
            var part = new IrValue(nextId++, field.NativeType);
            insts.Add(new IrFieldLoad(address, structValue, field.Chain, part));
            if (field.NativeType is IrType.Float32 or IrType.Float64)
            {
                var reinterpreted = new IrValue(nextId++, bitsType);
                insts.Add(new IrNumeric(address, IrNumericOperation.Reinterpret, [part], reinterpreted));
                part = reinterpreted;
            }
            if (field.Width < 4)
            {
                var mask = new IrValue(nextId++, bitsType);
                var masked = new IrValue(nextId++, bitsType);
                insts.Add(new IrConstant(address, mask, (1UL << (field.Width * 8)) - 1));
                insts.Add(new IrNumeric(address, IrNumericOperation.And, [part, mask], masked));
                part = masked;
            }
            if (carrierType == IrType.Int64 && bitsType == IrType.Int32)
            {
                var extended = new IrValue(nextId++, IrType.Int64);
                insts.Add(new IrNumeric(address, IrNumericOperation.ExtendUnsigned, [part], extended));
                part = extended;
            }
            if (field.Offset != 0)
            {
                var shift = new IrValue(nextId++, carrierType);
                var shifted = new IrValue(nextId++, carrierType);
                insts.Add(new IrConstant(address, shift, (ulong)field.Offset * 8));
                insts.Add(new IrNumeric(address, IrNumericOperation.ShiftLeft, [part, shift], shifted));
                part = shifted;
            }
            if (field.Offset == 0)
            {
                combined = part;
            }
            else
            {
                var merged = new IrValue(nextId++, carrierType);
                insts.Add(new IrNumeric(address, IrNumericOperation.Or, [combined, part], merged));
                combined = merged;
            }
        }
        return combined;
    }

    internal static IrMethodBody SweepUnusedInterfaceLookups(IrMethodBody body, IManagedFrontend frontend, Il2CppRuntimeLayout layout)
    {
        var usedIds = new HashSet<int>();
        IrSemantics.CollectUsedValueIds(body, usedIds);

        var hints = layout.HelperHints;
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
            {
                if (
                    inst is IrDirectCall { Results: [var res] } call
                    && !usedIds.Contains(res.Id)
                    && frontend.TryIdentifyHelper(call.Target, hints, out var helper)
                    && helper.Kind is RuntimeHelperKind.InterfaceLookup or RuntimeHelperKind.GetThreadStaticData
                )
                {
                    changed = true;
                    continue;
                }
                insts.Add(inst);
            }
            blocks.Add(block with { Instructions = insts.ToImmutable() });
        }
        return changed ? body with { Blocks = blocks.ToImmutable() } : body;
    }

    private static IrInstruction FindInstruction(IrMethodBody body, int blockId, int instructionIndex)
    {
        foreach (var block in body.Blocks)
        {
            if (block.Id == blockId)
                return (uint)instructionIndex < (uint)block.Instructions.Length ? block.Instructions[instructionIndex] : null;
        }
        return null;
    }

    private static ManagedValueType GetType(ImmutableArray<ManagedValueType> types, IrValue value) =>
        !types.IsDefault && (uint)value.Id < (uint)types.Length ? types[value.Id] : ManagedValueType.Unresolved;
}
