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
    private static bool TryRecoverWideByteArrayLoad(
        IrLoad load,
        DefUseIndex defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (load.Access.MemoryIndex != 0 || load.Access.Width is not (2 or 4 or 8))
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(
            load.Access,
            load.Pointer,
            defs,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, types.AsSpan())
        );
        if (
            address.Base is not { } array
            || GetType(types, array)
                is not { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: true, ElementType.FullName: "System.Byte" } arrayType }
            || arrayType.GetArrayRank() != 1
            || address.Offset < layout.ArrayHeaderSize
        )
            return false;
        var offset = address.Offset - layout.ArrayHeaderSize;
        if (offset > int.MaxValue - load.Access.Width)
            return false;
        IrValue index;
        if (address.Index is { } dynamicIndex)
            index = AdjustArrayIndex(load.Address, dynamicIndex, address.Scale, offset, ref nextId, instructions);
        else
        {
            index = new(nextId++, IrType.Int32);
            instructions.Add(new IrConstant(load.Address, index, (ulong)offset));
        }
        var bitsType = load.Access.Width == 8 ? IrType.Int64 : IrType.Int32;
        IrValue combined = default;
        // Expand the exact little-endian byte interval. Each access remains an
        // array access, so no unaligned native pointer or host-endian load leaks
        // into the CIL and no bytes beyond the requested width are read.
        for (var part = 0; part < load.Access.Width; part++)
        {
            var elementIndex = AdjustArrayIndex(load.Address, index, 1, part, ref nextId, instructions);
            var value = new IrValue(nextId++, IrType.Int32);
            instructions.Add(new IrArrayLoad(load.Address, array, elementIndex, arrayType.ElementType, value));
            if (bitsType == IrType.Int64)
            {
                var extended = new IrValue(nextId++, bitsType);
                instructions.Add(new IrNumeric(load.Address, IrNumericOperation.ExtendUnsigned, [value], extended));
                value = extended;
            }
            if (part != 0)
            {
                var shift = new IrValue(nextId++, bitsType);
                var shifted = new IrValue(nextId++, bitsType);
                var merged = new IrValue(nextId++, bitsType);
                instructions.Add(new IrConstant(load.Address, shift, (ulong)part * 8));
                instructions.Add(new IrNumeric(load.Address, IrNumericOperation.ShiftLeft, [value, shift], shifted));
                instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Or, [combined, shifted], merged));
                value = merged;
            }
            combined = value;
        }
        if (load.Result.Type is IrType.Float32 or IrType.Float64)
            instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Reinterpret, [combined], load.Result));
        else if (load.Result.Type == bitsType && load.Access.Width * 8 == IrSemantics.GetBitWidth(bitsType))
            instructions[^1] = IrSemantics.RewriteResults(instructions[^1], value => value == combined ? load.Result : value);
        else
            MemoryAccessNormalizer.ProjectInteger(load, combined, 0, ref nextId, instructions);
        return true;
    }

    private static bool TryRecoverWidePrimitiveArrayStore(
        IrStore store,
        Dictionary<int, ulong> constants,
        DefUseIndex defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (store.Access.MemoryIndex != 0 || store.Access.Width is not (2 or 4 or 8) || store.Value.Type is not (IrType.Int32 or IrType.Int64))
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(
            store.Access,
            store.Pointer,
            defs,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, types.AsSpan())
        );
        if (
            address.Base is not { } array
            || GetType(types, array) is not { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: true } arrayType }
            || arrayType.GetArrayRank() != 1
            || address.Offset < layout.ArrayHeaderSize
        )
            return false;
        var elemType = arrayType.ElementType;
        if (
            elemType is null
            || !elemType.IsValueType
            || elemType.IsPointer
            || elemType.IsByRef
            || elemType.IsGenericParameter
            || Il2CppRuntimeLayout.IsStructAggregate(elemType)
        )
            return false;
        var stride = layout.GetArrayElementStride(elemType);
        if (
            stride is not (1 or 2 or 4)
            || store.Access.Width <= stride
            || store.Access.Width % stride != 0
            || address.Index is not null && address.Scale % stride != 0
        )
            return false;
        var byteOffset = address.Offset - layout.ArrayHeaderSize;
        if (byteOffset % stride != 0)
            return false;
        var baseElementOffset = byteOffset / stride;
        var elementCount = store.Access.Width / stride;
        if (baseElementOffset > int.MaxValue - elementCount)
            return false;

        IrValue baseIndex;
        if (address.Index is { } dynamicIndex)
            baseIndex = AdjustArrayIndex(store.Address, dynamicIndex, address.Scale / stride, baseElementOffset, ref nextId, instructions);
        else
        {
            baseIndex = new(nextId++, IrType.Int32);
            instructions.Add(new IrConstant(store.Address, baseIndex, (ulong)baseElementOffset));
        }

        var underlying = elemType.IsEnum ? elemType.GetEnumUnderlyingType() : elemType;
        var isSingle = underlying.FullName == "System.Single";
        var isSignedSmall = underlying.FullName is "System.SByte" or "System.Int16";
        var hasConst = constants.TryGetValue(store.Value.Id, out var constBits);
        var sliceMask = stride == 4 ? 0xFFFFFFFFUL : (1UL << (stride * 8)) - 1;

        for (var part = 0; part < elementCount; part++)
        {
            var elemIdx = AdjustArrayIndex(store.Address, baseIndex, 1, part, ref nextId, instructions);
            IrValue elemVal;
            if (hasConst)
            {
                var partBits = (constBits >> (part * stride * 8)) & sliceMask;
                if (isSignedSmall)
                {
                    partBits = stride == 1 ? unchecked((ulong)(long)(sbyte)partBits) : unchecked((ulong)(long)(short)partBits);
                    partBits &= 0xFFFFFFFFUL;
                }
                elemVal = new(nextId++, isSingle ? IrType.Float32 : IrType.Int32);
                instructions.Add(new IrConstant(store.Address, elemVal, partBits));
            }
            else
            {
                var cur = store.Value;
                var shiftAmount = part * stride * 8;
                if (shiftAmount != 0)
                {
                    var shift = new IrValue(nextId++, cur.Type);
                    var shifted = new IrValue(nextId++, cur.Type);
                    instructions.Add(new IrConstant(store.Address, shift, (ulong)shiftAmount));
                    instructions.Add(new IrNumeric(store.Address, IrNumericOperation.ShiftRightUnsigned, [cur, shift], shifted));
                    cur = shifted;
                }
                if (cur.Type == IrType.Int64)
                {
                    var wrapped = new IrValue(nextId++, IrType.Int32);
                    instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Wrap, [cur], wrapped));
                    cur = wrapped;
                }
                if (stride < 4)
                {
                    if (isSignedSmall)
                    {
                        var signExt = new IrValue(nextId++, IrType.Int32);
                        instructions.Add(
                            new IrNumeric(
                                store.Address,
                                stride == 1 ? IrNumericOperation.SignExtend8 : IrNumericOperation.SignExtend16,
                                [cur],
                                signExt
                            )
                        );
                        cur = signExt;
                    }
                    else
                    {
                        var maskVal = new IrValue(nextId++, IrType.Int32);
                        var masked = new IrValue(nextId++, IrType.Int32);
                        instructions.Add(new IrConstant(store.Address, maskVal, sliceMask));
                        instructions.Add(new IrNumeric(store.Address, IrNumericOperation.And, [cur, maskVal], masked));
                        cur = masked;
                    }
                }
                if (isSingle)
                {
                    var floatVal = new IrValue(nextId++, IrType.Float32);
                    instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Reinterpret, [cur], floatVal));
                    cur = floatVal;
                }
                elemVal = cur;
            }
            instructions.Add(new IrArrayStore(store.Address, array, elemIdx, elemType, elemVal));
        }
        return true;
    }

    private static bool TryRecoverNarrowLoad(
        IrLoad load,
        Dictionary<int, IrInstruction> defs,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (load.Access.MemoryIndex != 0 || load.Access.Width is not (1 or 2 or 4) || load.Result.Type is not (IrType.Int32 or IrType.Int64))
            return false;
        if (
            !TryResolveNarrowScalarTarget(
                load.Access,
                load.Pointer,
                defUse,
                layout,
                types,
                out var receiver,
                out var receiverType,
                out var isStatic,
                out var fields,
                out var scalarType,
                out var scalarWidth,
                out var byteOffset
            )
        )
            return false;

        // Wasm memory is little-endian. A narrowed read is a bit projection of the
        // managed scalar, including its explicit sign extension, not a byref cast.
        if (!isStatic && receiverType is { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: true })
        {
            var unboxed = new IrValue(nextId++, receiver.Type);
            instructions.Add(new IrUnbox(load.Address, receiverType.Type, receiver, false, unboxed));
            receiver = unboxed;
        }
        var fieldIrType = GuardAndHelperRewriter.ValueLoadIrType(scalarType, layout.PointerSize);
        var loaded = new IrValue(nextId++, fieldIrType);
        if (fields.IsEmpty)
        {
            if (
                defs.TryGetValue(receiver.Id, out var slotDef)
                && slotDef is IrSlotAddress sa
                && Il2CppRuntimeLayout.TypesMatch(sa.SlotType, scalarType)
            )
                instructions.Add(new IrSlotLoad(load.Address, sa.SlotIndex, scalarType, loaded));
            else
                instructions.Add(new IrIndirectLoad(load.Address, receiver, scalarType, loaded));
        }
        else if (isStatic)
            instructions.Add(new IrStaticFieldLoad(load.Address, fields, loaded));
        else
            instructions.Add(new IrFieldLoad(load.Address, receiver, fields, loaded));

        var bitsType = scalarWidth == 8 ? IrType.Int64 : IrType.Int32;
        if (fieldIrType is IrType.Float32 or IrType.Float64)
        {
            var reinterpreted = new IrValue(nextId++, bitsType);
            instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Reinterpret, [loaded], reinterpreted));
            loaded = reinterpreted;
        }
        MemoryAccessNormalizer.ProjectInteger(load, loaded, (int)byteOffset, ref nextId, instructions);
        return true;
    }

    private static bool TryRecoverNarrowStore(
        IrStore store,
        Dictionary<int, IrInstruction> defs,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (
            store.Access.MemoryIndex != 0
            || store.Access.Width is not (1 or 2 or 4)
            || store.Value.Type is not (IrType.Int32 or IrType.Int64 or IrType.Float32)
        )
            return false;
        if (
            !TryResolveNarrowScalarTarget(
                store.Access,
                store.Pointer,
                defUse,
                layout,
                types,
                out var receiver,
                out var receiverType,
                out var isStatic,
                out var fields,
                out var scalarType,
                out var scalarWidth,
                out var byteOffset
            )
        )
            return false;

        if (!isStatic && receiverType is { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: true })
        {
            var unboxed = new IrValue(nextId++, receiver.Type);
            instructions.Add(new IrUnbox(store.Address, receiverType.Type, receiver, false, unboxed));
            receiver = unboxed;
        }

        var fieldIrType = GuardAndHelperRewriter.ValueLoadIrType(scalarType, layout.PointerSize);
        var bitsType = scalarWidth == 8 ? IrType.Int64 : IrType.Int32;
        var currentVal = new IrValue(nextId++, fieldIrType);
        var isDirectSlot =
            fields.IsEmpty
            && defs.TryGetValue(receiver.Id, out var slotDef)
            && slotDef is IrSlotAddress slotAddr
            && Il2CppRuntimeLayout.TypesMatch(slotAddr.SlotType, scalarType);
        var directSlotIndex = isDirectSlot ? ((IrSlotAddress)defs[receiver.Id]).SlotIndex : -1;

        if (fields.IsEmpty)
        {
            if (isDirectSlot)
                instructions.Add(new IrSlotLoad(store.Address, directSlotIndex, scalarType, currentVal));
            else
                instructions.Add(new IrIndirectLoad(store.Address, receiver, scalarType, currentVal));
        }
        else if (isStatic)
            instructions.Add(new IrStaticFieldLoad(store.Address, fields, currentVal));
        else
            instructions.Add(new IrFieldLoad(store.Address, receiver, fields, currentVal));

        var currentBits = currentVal;
        if (fieldIrType is IrType.Float32 or IrType.Float64)
        {
            currentBits = new(nextId++, bitsType);
            instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Reinterpret, [currentVal], currentBits));
        }

        var writtenBits = store.Value;
        if (writtenBits.Type == IrType.Float32)
        {
            var intBits = new IrValue(nextId++, IrType.Int32);
            instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Reinterpret, [writtenBits], intBits));
            writtenBits = intBits;
        }
        if (writtenBits.Type == IrType.Int64 && bitsType == IrType.Int32)
        {
            var wrapped = new IrValue(nextId++, IrType.Int32);
            instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Wrap, [writtenBits], wrapped));
            writtenBits = wrapped;
        }
        else if (writtenBits.Type == IrType.Int32 && bitsType == IrType.Int64)
        {
            var extended = new IrValue(nextId++, IrType.Int64);
            instructions.Add(new IrNumeric(store.Address, IrNumericOperation.ExtendUnsigned, [writtenBits], extended));
            writtenBits = extended;
        }

        var unshiftedMask = store.Access.Width == 4 ? 0xFFFFFFFFUL : (1UL << (store.Access.Width * 8)) - 1;
        if (store.Access.Width * 8 < IrSemantics.GetBitWidth(bitsType))
        {
            // ExtendUnsigned from Int32 already zero-extended 32 bits; still mask narrow 1/2-byte writes.
            if (store.Access.Width < 4)
            {
                var valMask = new IrValue(nextId++, bitsType);
                var maskedVal = new IrValue(nextId++, bitsType);
                instructions.Add(new IrConstant(store.Address, valMask, unshiftedMask));
                instructions.Add(new IrNumeric(store.Address, IrNumericOperation.And, [writtenBits, valMask], maskedVal));
                writtenBits = maskedVal;
            }
        }

        var shiftBits = (int)byteOffset * 8;
        if (shiftBits != 0)
        {
            var shift = new IrValue(nextId++, bitsType);
            var shifted = new IrValue(nextId++, bitsType);
            instructions.Add(new IrConstant(store.Address, shift, (ulong)shiftBits));
            instructions.Add(new IrNumeric(store.Address, IrNumericOperation.ShiftLeft, [writtenBits, shift], shifted));
            writtenBits = shifted;
        }

        var clearMaskBits = ~(unshiftedMask << shiftBits);
        if (bitsType == IrType.Int32)
            clearMaskBits &= 0xFFFFFFFFUL;
        var clearMask = new IrValue(nextId++, bitsType);
        var cleared = new IrValue(nextId++, bitsType);
        var merged = new IrValue(nextId++, bitsType);
        instructions.Add(new IrConstant(store.Address, clearMask, clearMaskBits));
        instructions.Add(new IrNumeric(store.Address, IrNumericOperation.And, [currentBits, clearMask], cleared));
        instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Or, [cleared, writtenBits], merged));

        var finalValue = merged;
        if (fieldIrType is IrType.Float32 or IrType.Float64)
        {
            finalValue = new(nextId++, fieldIrType);
            instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Reinterpret, [merged], finalValue));
        }

        if (fields.IsEmpty)
        {
            if (isDirectSlot)
                instructions.Add(new IrSlotStore(store.Address, directSlotIndex, scalarType, finalValue));
            else
                instructions.Add(new IrIndirectStore(store.Address, receiver, scalarType, finalValue));
        }
        else if (isStatic)
            instructions.Add(new IrStaticFieldStore(store.Address, fields, finalValue));
        else
            instructions.Add(new IrFieldStore(store.Address, receiver, fields, finalValue));

        return true;
    }

    private static bool TryResolveNarrowScalarTarget(
        IrMemoryAccess access,
        IrValue pointer,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        out IrValue receiver,
        out ManagedValueType receiverType,
        out bool isStatic,
        out ImmutableArray<FieldInfo> fields,
        out TypeInfo scalarType,
        out int scalarWidth,
        out long byteOffset
    )
    {
        receiver = default;
        receiverType = default;
        isStatic = false;
        fields = [];
        scalarType = null;
        scalarWidth = 0;
        byteOffset = 0;

        var expression = AddressAnalysis.DecomposeMemoryAccess(access, pointer, defUse);
        if (expression.Base is not { } baseVal || expression.Index is not null || expression.Offset < 0)
            return false;
        receiver = baseVal;
        receiverType = GetType(types, receiver);
        var isValueAddress = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
        isStatic = receiverType.Kind == ManagedValueKind.StaticFieldsPointer;
        if (!isValueAddress && !isStatic && receiverType.Kind != ManagedValueKind.ObjectReference)
            return false;

        if (isValueAddress && IsBitProjectableScalar(receiverType.Type))
        {
            scalarType = receiverType.Type;
            byteOffset = expression.Offset;
        }
        else
        {
            for (var width = access.Width * 2; width <= 8; width *= 2)
            {
                for (var sub = 0; sub <= width - access.Width; sub++)
                {
                    if (expression.Offset < sub)
                        break;
                    var candidateStart = expression.Offset - sub;
                    var found = isStatic
                        ? layout.TryResolveStaticFieldChain(receiverType.Type, candidateStart, width, null, out fields, receiverType.Flag)
                        : layout.TryResolveInstanceFieldChain(receiverType.Type, isValueAddress, candidateStart, width, null, out fields);
                    if (found && IsBitProjectableScalar(fields[^1].FieldType) && layout.GetValueStorageSize(fields[^1].FieldType) == width)
                    {
                        scalarType = fields[^1].FieldType;
                        byteOffset = sub;
                        break;
                    }
                }
                if (scalarType is not null)
                    break;
            }
        }
        if (scalarType is null)
            return false;
        scalarWidth = layout.GetValueStorageSize(scalarType);
        return access.Width < scalarWidth && byteOffset >= 0 && byteOffset <= scalarWidth - access.Width;

        static bool IsBitProjectableScalar(TypeInfo type)
        {
            if (type is { IsEnum: true })
                type = type.GetEnumUnderlyingType();
            return type?.FullName
                is "System.Int16"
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
}
