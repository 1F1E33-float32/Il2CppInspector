using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Types;

/// <summary>Propagates managed CLR and IL2CPP runtime pointer types forward across SSA values to a fixed point.</summary>
public static class ManagedTypePropagation
{
    public static ImmutableArray<ManagedValueType> Analyze(
        IrMethodBody body,
        MethodBase currentMethod,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        AbiMethodSignature nativeSignature = null,
        ImmutableArray<ManagedParameter> managedParameters = default,
        ImmutableArray<ManagedValueType> entryTypes = default
    )
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(frontend);
        ArgumentNullException.ThrowIfNull(layout);

        var maxValueId = Math.Max(body.ValueCount - 1, ComputeMaxValueId(body));
        if (maxValueId < 0)
            return [];

        var types = new ManagedValueType[maxValueId + 1];
        var constants = BuildConstantMap(body);
        var normalizedBody = body.ValueCount <= maxValueId ? body with { ValueCount = maxValueId + 1 } : body;
        var defUse = new DefUseIndex(normalizedBody);
        var cfg = new ControlFlowGraph(normalizedBody);

        SeedEntryParameters(normalizedBody, currentMethod, layout, nativeSignature, managedParameters, types);
        for (var i = 0; !entryTypes.IsDefault && i < entryTypes.Length && i < normalizedBody.Blocks[0].Parameters.Length; i++)
            Update(types, normalizedBody.Blocks[0].Parameters[i], entryTypes[i]);

        const int maxIterations = 24;
        var hints = layout.HelperHints;
        var entryId = cfg.EntryBlock.Id;
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            var changed = false;
            foreach (var blockId in cfg.ReversePostOrder)
            {
                var block = cfg.GetBlock(blockId);
                if (blockId != entryId && !block.Parameters.IsEmpty)
                {
                    for (var p = 0; p < block.Parameters.Length; p++)
                    {
                        var paramVal = block.Parameters[p];
                        var joined = ManagedValueType.Unresolved;
                        foreach (var pred in cfg.GetIncomingEdges(blockId))
                        {
                            if (!cfg.IsReachable(pred.SourceBlockId))
                                continue;
                            var arg = pred.Edge.Arguments[p];
                            joined = JoinNativeValues(joined, Get(types, arg), paramVal.Type, layout);
                        }
                        changed |= Update(types, paramVal, joined);
                    }
                }

                foreach (var inst in block.Instructions)
                    changed |= PropagateInstruction(inst, frontend, layout, hints, constants, defUse, types);
            }
            if (!changed)
                break;
        }

        return [.. types];
    }

    private static ManagedValueType ClassifyLoadedType(TypeInfo type)
    {
        if (type is null || type.FullName == "System.Void")
            return ManagedValueType.Unresolved;
        if (type.IsByRef || type.IsPointer)
            return ManagedValueType.ByRef(type.ElementType);
        if (!type.IsValueType)
            return ManagedValueType.ObjectReference(type);
        if (Il2CppRuntimeLayout.IsStructAggregate(type))
            return ManagedValueType.Value(type);
        return ManagedValueType.Scalar(type);
    }

    private static void SeedEntryParameters(
        IrMethodBody body,
        MethodBase currentMethod,
        Il2CppRuntimeLayout layout,
        AbiMethodSignature nativeSignature,
        ImmutableArray<ManagedParameter> managedParameters,
        ManagedValueType[] types
    )
    {
        var entryParams = body.Blocks[0].Parameters;
        if (!managedParameters.IsDefaultOrEmpty)
        {
            foreach (var mp in managedParameters)
                Update(types, mp.Value, ClassifyParameterType(mp.ParameterType, passedByAddress: mp.IsThis && mp.ParameterType.IsValueType));
            return;
        }

        if (nativeSignature is null)
            return;

        for (var i = 0; i < nativeSignature.Parameters.Length && i < entryParams.Length; i++)
        {
            var binding = nativeSignature.Parameters[i];
            var seed = binding.Role switch
            {
                AbiParameterRole.ReturnBuffer => ManagedValueType.ByRef(binding.ManagedType),
                AbiParameterRole.This => ClassifyParameterType(binding.ManagedType, binding.PassedByAddress),
                AbiParameterRole.Parameter => ClassifyParameterType(binding.ManagedType, binding.PassedByAddress),
                AbiParameterRole.MethodInfo => currentMethod is not null
                    ? ManagedValueType.MethodPointer(currentMethod)
                    : ManagedValueType.Scalar(layout.SystemInt32Type),
                _ => ManagedValueType.Unresolved,
            };
            Update(types, entryParams[i], seed);
        }
    }

    private static ManagedValueType ClassifyParameterType(TypeInfo type, bool passedByAddress)
    {
        if (type is null)
            return ManagedValueType.Unresolved;
        if (type.IsByRef || type.IsPointer)
            return ManagedValueType.ByRef(type.ElementType);
        if (passedByAddress)
            return ManagedValueType.ByRef(type);
        return ClassifyLoadedType(type);
    }

    private static bool PropagateInstruction(
        IrInstruction inst,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        in RuntimeHelperLayoutHints hints,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        ManagedValueType[] types
    )
    {
        switch (inst)
        {
            case IrConstant c:
                var isZeroInt = c.Bits == 0 && c.Result.Type is IrType.Int32 or IrType.Int64;
                return Update(
                    types,
                    c.Result,
                    isZeroInt ? ManagedValueType.Zero : ManagedValueType.Scalar(PrimitiveForIrType(c.Result.Type, layout))
                );

            case IrNullConstant n:
                return Update(types, n.Result, ManagedValueType.Null(n.ReferenceType ?? layout.SystemObjectType));

            case IrStringLiteral s:
                return Update(types, s.Result, ManagedValueType.ObjectReference(layout.SystemStringType));

            case IrTypeToken t:
                return Update(
                    types,
                    t.Result,
                    t.AsSystemType ? ManagedValueType.ObjectReference(layout.SystemTypeType) : ManagedValueType.Value(layout.RuntimeTypeHandleType)
                );

            case IrMethodToken m:
                return Update(types, m.Result, new(ManagedValueKind.Value, layout.RuntimeMethodHandleType, Method: m.Method));

            case IrFieldToken f:
                return Update(types, f.Result, new(ManagedValueKind.Value, layout.RuntimeFieldHandleType, Field: f.Field));

            case IrSlotAddress s:
                return Update(types, s.Result, ManagedValueType.StackSlot(s.SlotIndex, s.SlotType));

            case IrSlotLoad s:
                return Update(types, s.Result, ClassifyLoadedType(s.SlotType));

            case IrFieldLoad f:
                return Update(types, f.Result, ClassifyLoadedType(f.FieldChain[^1].FieldType));

            case IrFieldAddress f:
                return Update(types, f.Result, ManagedValueType.ByRef(f.FieldChain[^1].FieldType));

            case IrStaticFieldLoad f:
                return Update(types, f.Result, ClassifyLoadedType(f.FieldChain[^1].FieldType));

            case IrStaticFieldAddress f:
                return Update(types, f.Result, ManagedValueType.ByRef(f.FieldChain[^1].FieldType));

            case IrIndirectLoad l:
                return Update(types, l.Result, ClassifyLoadedType(l.ValueType));

            case IrNewArray a:
                return Update(types, a.Result, ManagedValueType.ObjectReference(a.ArrayType));

            case IrArrayLength l:
                return Update(types, l.Result, ManagedValueType.Scalar(layout.SystemInt32Type));

            case IrArrayLoad a:
                return Update(types, a.Result, ClassifyLoadedType(a.ElementType));

            case IrArrayElementAddress a:
                return Update(types, a.Result, ManagedValueType.ByRef(a.ElementType));

            case IrPointerOffset p:
                return Update(
                    types,
                    p.Result,
                    p.Unmanaged ? ManagedValueType.Scalar(layout.TypeModel.TypesByFullName["System.IntPtr"]) : ManagedValueType.ByRef(p.ElementType)
                );

            case IrNewObject o:
                return Update(types, o.Result, ManagedValueType.ObjectReference(o.ObjectType));

            case IrNewDelegate d:
                return Update(types, d.Result, ManagedValueType.ObjectReference(d.DelegateType));

            case IrBox b:
                return Update(types, b.Result, ManagedValueType.ObjectReference(b.ValueType));

            case IrUnbox u:
                return Update(types, u.Result, u.UnboxAny ? ClassifyLoadedType(u.ValueType) : ManagedValueType.ByRef(u.ValueType));

            case IrTypeCheck t:
                return Update(types, t.Result, ManagedValueType.ObjectReference(t.TargetType ?? layout.SystemObjectType));

            case IrManagedCall { Result: { } res } c:
                return Update(types, res, c.Method is MethodInfo mi ? ClassifyLoadedType(mi.ReturnType) : ManagedValueType.Unresolved);

            case IrSelect s:
                var joined = JoinNativeValues(Get(types, s.WhenTrue), Get(types, s.WhenFalse), s.Result.Type, layout);
                return Update(types, s.Result, joined);

            case IrNumeric n:
                return Update(types, n.Result, InferNumericType(n, layout, defUse, types));

            case IrLoad l:
                return Update(types, l.Result, InferNativeLoadType(l, layout, constants, defUse, types));

            case IrDirectCall c:
                if (c.Results.Length != 1)
                    return false;
                return Update(types, c.Results[0], InferNativeCallResultType(c, frontend, layout, hints, constants, types));

            case IrIndirectCall c:
                if (c.Results.Length != 1)
                    return false;
                return Update(types, c.Results[0], InferIndirectCallResultType(c, frontend, layout, defUse, types));

            default:
                return false;
        }
    }

    internal static ManagedValueType JoinNativeValues(ManagedValueType left, ManagedValueType right, IrType nativeType, Il2CppRuntimeLayout layout)
    {
        var joined = ManagedValueType.Join(left, right, layout.SystemObjectType);
        if (joined.Kind != ManagedValueKind.Conflict || nativeType is not (IrType.Int32 or IrType.Int64))
            return joined;
        if (right.Kind == ManagedValueKind.Value)
            (left, right) = (right, left);
        if (
            left is not { Kind: ManagedValueKind.Value, Type: { ContainsGenericParameters: false } wrapper }
            || right.Kind is not (ManagedValueKind.Scalar or ManagedValueKind.ObjectReference or ManagedValueKind.ByRef)
            || layout.GetValueStorageSize(wrapper) != (nativeType == IrType.Int64 ? 8 : 4)
        )
            return joined;
        var type = wrapper;
        for (var depth = 0; depth < 8 && Il2CppRuntimeLayout.IsStructAggregate(type); depth++)
        {
            var fields = type.DeclaredFields.Where(static f => !f.IsStatic).Take(2).ToArray();
            if (
                fields is not [var field]
                || Il2CppRuntimeLayout.IsExplicitLayout(type)
                || !layout.TryGetInstanceFieldChainOffset(type, [field], out var offset)
                || offset != 0
                || layout.GetValueStorageSize(type) != layout.GetValueStorageSize(field.FieldType)
            )
                return joined;
            type = field.FieldType;
        }
        var representation = ClassifyLoadedType(type);
        if (representation.Kind != right.Kind)
            return joined;
        if (representation.Type == right.Type)
            return ManagedValueType.Value(wrapper);
        if (
            representation.Kind == ManagedValueKind.ObjectReference
            && ManagedValueType.IsAssignableToClassOrInterface(right.Type, representation.Type)
        )
            return ManagedValueType.Value(wrapper);
        if (representation.Kind == ManagedValueKind.Scalar && type.IsEnum && type.GetEnumUnderlyingType() == right.Type)
            return ManagedValueType.Value(wrapper);
        return joined;
    }

    internal static bool IsArrayIndex(IrValue array, IrValue index, ReadOnlySpan<ManagedValueType> types) =>
        (uint)array.Id < (uint)types.Length
        && (uint)index.Id < (uint)types.Length
        && types[array.Id] is { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: true } arrayType }
        && arrayType.GetArrayRank() == 1
        && types[index.Id].Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
        && index.Type == array.Type;

    private static ManagedValueType InferNumericType(IrNumeric numeric, Il2CppRuntimeLayout layout, DefUseIndex defUse, ManagedValueType[] types)
    {
        if (TryGetPrimitivePointerOffset(numeric, types, out _, out _, out var referent))
            return ManagedValueType.ByRef(referent);
        if (numeric.Operation is IrNumericOperation.Add or IrNumericOperation.Subtract && numeric.Result.Type is IrType.Int32 or IrType.Int64)
        {
            var left = Get(types, numeric.Inputs[0]);
            var right = Get(types, numeric.Inputs[1]);
            if (
                left is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
                && right.Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
            )
                return left;
            if (
                numeric.Operation == IrNumericOperation.Add
                && right is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
                && left.Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
            )
                return right;
            var addr = AddressAnalysis.DecomposePointer(numeric.Result, defUse, isUnscaledIndex: (array, index) => IsArrayIndex(array, index, types));
            if (addr.Base is { } baseVal)
            {
                var baseType = Get(types, baseVal);
                if (addr.Index is null)
                {
                    if (addr.Offset == 0)
                    {
                        // An opaque sum decomposes to itself. Its two known integer
                        // operands still establish a scalar index on the first visit.
                        if (
                            baseVal == numeric.Result
                            && left.Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
                            && right.Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
                        )
                            return ManagedValueType.Scalar(PrimitiveForIrType(numeric.Result.Type, layout));
                        return baseType;
                    }

                    if (
                        baseType.Kind == ManagedValueKind.ObjectReference
                        && baseType.Type is { IsValueType: true }
                        && addr.Offset == layout.ObjectHeaderSize
                    )
                    {
                        return ManagedValueType.ByRef(baseType.Type);
                    }

                    if (
                        baseType.Kind == ManagedValueKind.ObjectReference
                        && baseType.Type is { IsArray: true } constArrType
                        && constArrType.GetArrayRank() == 1
                        && addr.Offset >= layout.ArrayHeaderSize
                    )
                    {
                        var elemType = constArrType.ElementType;
                        var stride = layout.GetArrayElementStride(elemType);
                        if (stride > 0)
                        {
                            var constIdx = (addr.Offset - layout.ArrayHeaderSize) / stride;
                            var innerOff = (addr.Offset - layout.ArrayHeaderSize) % stride;
                            if (constIdx is >= 0 and < 65536)
                            {
                                if (innerOff == 0)
                                    return ManagedValueType.ByRef(elemType);
                                if (
                                    Il2CppRuntimeLayout.IsStructAggregate(elemType)
                                    && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, null, null, out var arrSubChain)
                                )
                                {
                                    return ManagedValueType.ByRef(arrSubChain[^1].FieldType);
                                }
                            }
                        }
                    }

                    if (
                        baseType.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                        && baseType.Type is not null
                    )
                    {
                        var isValueAddr = baseType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
                        if (layout.TryResolveInstanceFieldChain(baseType.Type, isValueAddr, addr.Offset, null, null, out var chain))
                            return ManagedValueType.ByRef(chain[^1].FieldType);
                    }

                    if (baseType.Kind == ManagedValueKind.StaticFieldsPointer && baseType.Type is not null)
                    {
                        if (layout.TryResolveStaticFieldChain(baseType.Type, addr.Offset, null, null, out var staticChain, baseType.Flag))
                            return ManagedValueType.ByRef(staticChain[^1].FieldType);
                    }
                    if (
                        baseType is { Kind: ManagedValueKind.FieldPointer, Field: { } first }
                        && first.DeclaringType.DeclaredFields[0] == first
                        && layout.FieldRecordSize > 0
                        && addr.Offset > 0
                        && addr.Offset % layout.FieldRecordSize == 0
                        && addr.Offset / layout.FieldRecordSize < first.DeclaringType.DeclaredFields.Count
                    )
                        return ManagedValueType.FieldPointer(first.DeclaringType.DeclaredFields[(int)(addr.Offset / layout.FieldRecordSize)]);

                    if (baseType.Kind == ManagedValueKind.ClassPointer && baseType.Type is not null && addr.Offset == layout.ClassByvalArgOffset)
                    {
                        return ManagedValueType.TypeHandlePointer(baseType.Type, baseType.IsExactClassPointer);
                    }
                }
                else if (
                    baseType.Kind == ManagedValueKind.ObjectReference
                    && baseType.Type is { IsArray: true } arrayType
                    && arrayType.GetArrayRank() == 1
                )
                {
                    var stride = layout.GetArrayElementStride(arrayType.ElementType);
                    if (
                        stride > 0
                        && addr.Scale % stride == 0
                        && addr.Offset >= layout.ArrayHeaderSize
                        && (addr.Offset - layout.ArrayHeaderSize) % stride == 0
                    )
                        return ManagedValueType.ByRef(arrayType.ElementType);
                }
            }
        }

        if (
            numeric.Operation
            is IrNumericOperation.Equal
                or IrNumericOperation.NotEqual
                or IrNumericOperation.EqualZero
                or IrNumericOperation.LessSigned
                or IrNumericOperation.LessUnsigned
                or IrNumericOperation.GreaterSigned
                or IrNumericOperation.GreaterUnsigned
                or IrNumericOperation.LessOrEqualSigned
                or IrNumericOperation.LessOrEqualUnsigned
                or IrNumericOperation.GreaterOrEqualSigned
                or IrNumericOperation.GreaterOrEqualUnsigned
        )
        {
            return ManagedValueType.Scalar(layout.SystemBooleanType);
        }

        return ManagedValueType.Scalar(PrimitiveForIrType(numeric.Result.Type, layout));
    }

    internal static bool TryGetPrimitivePointerOffset(
        IrNumeric numeric,
        ReadOnlySpan<ManagedValueType> types,
        out IrValue pointer,
        out IrValue offset,
        out TypeInfo element
    )
    {
        pointer = offset = default;
        element = null;
        if (
            numeric.Operation is not (IrNumericOperation.Add or IrNumericOperation.Subtract)
            || numeric.Inputs is not [var left, var right]
            || numeric.Result.Type is not (IrType.Int32 or IrType.Int64)
        )
            return false;
        if (numeric.Operation == IrNumericOperation.Add && types[right.Id].Kind == ManagedValueKind.ByRef)
            (left, right) = (right, left);
        if (
            types[left.Id] is not { Kind: ManagedValueKind.ByRef, Type: { } type }
            || type.FullName
                is not (
                    "System.Void"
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
                    or "System.Double"
                )
            || types[right.Id]
                is not { Kind: ManagedValueKind.ZeroConstant }
                    and not { Kind: ManagedValueKind.Scalar, Type.FullName: "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" }
            || left.Type != numeric.Result.Type
            || right.Type != numeric.Result.Type
        )
            return false;
        pointer = left;
        offset = right;
        element = type;
        return true;
    }

    private static ManagedValueType InferNativeLoadType(
        IrLoad load,
        Il2CppRuntimeLayout layout,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        ManagedValueType[] types
    )
    {
        var width = load.Access.Width;

        // 1. Constant metadata-usage global load (*&TypeInfo, *&MethodInfo, *&StringLiteral, *&FieldInfo).
        if (
            load.Access.MemoryIndex == 0
            && constants.TryGetValue(load.Pointer.Id, out var baseConst)
            && width == layout.PointerSize
            && layout.TryGetMetadataUsage(baseConst + load.Access.Offset, out var usage)
        )
            return ClassifyMetadataUsage(usage, load.Result.Type, layout);

        var addr = AddressAnalysis.DecomposeMemoryAccess(
            load.Access,
            load.Pointer,
            defUse,
            isUnscaledIndex: (array, index) => IsArrayIndex(array, index, types)
        );
        if (
            load.Access.MemoryIndex == 0
            && addr.IsConstant
            && addr.Offset > 0
            && width == layout.PointerSize
            && layout.TryGetMetadataUsage((ulong)addr.Offset, out var decomposedUsage)
        )
            return ClassifyMetadataUsage(decomposedUsage, load.Result.Type, layout);

        if (addr.Base is not { } baseVal)
            return ManagedValueType.Scalar(PrimitiveForIrType(load.Result.Type, layout));

        var baseType = Get(types, baseVal);
        var totalOffset = addr.Offset;

        // 2. Indexed array element load: *(array + ArrayHeaderSize + idx * stride).
        if (
            addr.Index is not null
            && baseType.Kind == ManagedValueKind.ObjectReference
            && baseType.Type is { IsArray: true } arrType
            && arrType.GetArrayRank() == 1
        )
        {
            var elemType = arrType.ElementType;
            var stride = layout.GetArrayElementStride(elemType);
            if (stride > 0 && addr.Scale % stride == 0)
            {
                var innerOff = (totalOffset - layout.ArrayHeaderSize) % stride;
                if (innerOff < 0)
                    innerOff += stride;
                if (innerOff == 0 && width == stride && !Il2CppRuntimeLayout.IsStructAggregate(elemType))
                    return ClassifyLoadedType(elemType);
                if (
                    Il2CppRuntimeLayout.IsStructAggregate(elemType)
                    && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, width, null, out var elemChain)
                )
                    return ClassifyLoadedType(elemChain[^1].FieldType);
                if (innerOff == 0 && width == stride)
                    return ClassifyLoadedType(elemType);
            }
        }

        if (addr.Index is not null)
            return ManagedValueType.Scalar(PrimitiveForIrType(load.Result.Type, layout));

        switch (baseType.Kind)
        {
            case ManagedValueKind.ObjectReference when baseType.Type is not null:
                if (totalOffset == 0 && width == layout.PointerSize)
                    return ManagedValueType.ClassPointer(
                        baseType.Type,
                        isExact: defUse.GetDefinition(baseVal).Instruction is IrNewArray or IrNewObject
                    );
                if (baseType.Type.IsArray && totalOffset == layout.ArrayMaxLengthOffset)
                    return ManagedValueType.Scalar(layout.SystemInt32Type);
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
                            if (innerOff == 0 && !Il2CppRuntimeLayout.IsStructAggregate(elemType) && width == stride)
                                return ClassifyLoadedType(elemType);
                            if (
                                Il2CppRuntimeLayout.IsStructAggregate(elemType)
                                && layout.TryResolveInstanceFieldChain(elemType, true, innerOff, width, null, out var elemChain)
                            )
                            {
                                return ClassifyLoadedType(elemChain[^1].FieldType);
                            }
                            if (innerOff == 0 && width == stride)
                                return ClassifyLoadedType(elemType);
                        }
                    }
                }
                if (layout.TryResolveInstanceFieldChain(baseType.Type, false, totalOffset, width, null, out var objFields))
                    return ClassifyLoadedType(objFields[^1].FieldType);
                break;

            case ManagedValueKind.ByRef:
            case ManagedValueKind.StackSlotAddress:
                if (baseType.Type is not null)
                {
                    if (
                        width == layout.GetValueStorageSize(baseType.Type)
                        && totalOffset == 0
                        && !Il2CppRuntimeLayout.IsStructAggregate(baseType.Type)
                    )
                        return ClassifyLoadedType(baseType.Type);
                    if (layout.TryResolveInstanceFieldChain(baseType.Type, true, totalOffset, width, null, out var refFields))
                        return ClassifyLoadedType(refFields[^1].FieldType);
                    if (width == layout.GetValueStorageSize(baseType.Type) && totalOffset == 0)
                        return ClassifyLoadedType(baseType.Type);
                }
                break;

            case ManagedValueKind.ClassPointer when baseType.Type is not null && totalOffset >= 0 && totalOffset <= int.MaxValue:
                var classOff = (int)totalOffset;
                if (
                    baseType.IsExactClassPointer
                    && classOff == layout.ClassFieldsOffset
                    && width == layout.PointerSize
                    && baseType.Type.DeclaredFields.Count > 0
                )
                    return ManagedValueType.FieldPointer(baseType.Type.DeclaredFields[0]);
                if (
                    baseType.IsExactClassPointer
                    && baseType.Type.IsArray
                    && classOff == layout.HelperHints.ClassElementClassOffset
                    && width == layout.PointerSize
                )
                    return ManagedValueType.ClassPointer(baseType.Type.ElementType, isExact: true);
                if (baseType.IsExactClassPointer && classOff == layout.ClassStaticFieldsOffset && width == layout.PointerSize)
                    return ManagedValueType.StaticFieldsPointer(baseType.Type);
                if (classOff == layout.ClassRgctxDataOffset && width == layout.PointerSize)
                    return ManagedValueType.RgctxPointer(baseType.Type);
                if (classOff == layout.ClassByvalArgOffset && width == layout.PointerSize)
                    return ManagedValueType.TypeHandlePointer(baseType.Type, baseType.IsExactClassPointer);
                if (
                    width == layout.PointerSize
                    && layout.TryResolveVirtualSlot(baseType.Type, classOff, out var vSlot, out var isMethodInfo, out var vMethod)
                )
                {
                    return isMethodInfo
                        ? ManagedValueType.MethodPointer(vMethod)
                        : ManagedValueType.VTableMethodPointer(baseType.Type, vSlot, isInterface: false);
                }
                break;

            case ManagedValueKind.MethodPointer when baseType.Method is not null && width == layout.PointerSize:
                if (
                    (totalOffset == layout.MethodCodeOffset && layout.MethodCodeOffset >= 0)
                    || (totalOffset == layout.MethodVirtualCodeOffset && layout.MethodVirtualCodeOffset >= 0)
                )
                    return new(ManagedValueKind.MethodCodePointer, Method: baseType.Method);
                if (totalOffset == layout.MethodInvokerOffset && layout.MethodInvokerOffset >= 0)
                    return new(ManagedValueKind.MethodInvokerPointer, Method: baseType.Method);
                if (totalOffset == layout.MethodRgctxDataOffset && layout.MethodRgctxDataOffset >= 0)
                    return ManagedValueType.RgctxPointer(baseType.Method.DeclaringType, baseType.Method);
                if (totalOffset == layout.MethodKlassOffset && layout.MethodKlassOffset >= 0)
                    return ManagedValueType.ClassPointer(baseType.Method.DeclaringType, isExact: true);
                break;

            case ManagedValueKind.StaticFieldsPointer when baseType.Type is not null:
                if (layout.TryResolveStaticFieldChain(baseType.Type, totalOffset, width, null, out var staticFields, baseType.Flag))
                    return ClassifyLoadedType(staticFields[^1].FieldType);
                break;

            case ManagedValueKind.RgctxPointer when width == layout.PointerSize && totalOffset >= 0 && totalOffset % layout.PointerSize == 0:
                var rgctxIdx = (int)(totalOffset / layout.PointerSize);
                if (layout.TryResolveRgctx(baseType.Type, baseType.Method, rgctxIdx, out var rgctx))
                {
                    return rgctx.Kind switch
                    {
                        RgctxEntryKind.Class => ManagedValueType.ClassPointer(rgctx.Type, isExact: true),
                        RgctxEntryKind.Type => ManagedValueType.TypeHandlePointer(rgctx.Type),
                        RgctxEntryKind.Method => ManagedValueType.MethodPointer(rgctx.Method),
                        _ => ManagedValueType.Scalar(PrimitiveForIrType(load.Result.Type, layout)),
                    };
                }
                break;

            case ManagedValueKind.InterfaceInvokeDataPointer when width == layout.PointerSize && baseType.Type is not null:
                if (totalOffset == 0)
                    return ManagedValueType.VTableMethodPointer(baseType.Type, baseType.Index, isInterface: true);
                if (totalOffset == layout.PointerSize && layout.TryResolveInterfaceSlot(baseType.Type, baseType.Index, out var ifaceMethod))
                    return ManagedValueType.MethodPointer(ifaceMethod);
                break;
        }

        return ManagedValueType.Scalar(PrimitiveForIrType(load.Result.Type, layout));
    }

    private static ManagedValueType InferNativeCallResultType(
        IrDirectCall call,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        in RuntimeHelperLayoutHints hints,
        Dictionary<int, ulong> constants,
        ManagedValueType[] types
    )
    {
        if (!call.Target.ManagedMethods.IsEmpty)
        {
            var resolved = TryResolveDirectCallee(call, frontend, types);
            if (resolved is MethodInfo mi)
                return ClassifyLoadedType(mi.ReturnType);
            return ManagedValueType.Scalar(PrimitiveForIrType(call.Results[0].Type, layout));
        }

        if (frontend.TryIdentifyHelper(call.Target, hints, out var helper))
        {
            switch (helper.Kind)
            {
                case RuntimeHelperKind.InitializeClassMetadata when call.Arguments.Length == 1:
                case RuntimeHelperKind.InitializeMethodMetadata when call.Arguments.Length == 1:
                    return Get(types, call.Arguments[0]);

                case RuntimeHelperKind.InitializeRuntimeMetadata when call.Arguments.Length == 1:
                    if (constants.TryGetValue(call.Arguments[0].Id, out var metaVa) && layout.TryGetMetadataUsage(metaVa, out var metaUsage))
                        return ClassifyMetadataUsage(metaUsage, call.Results[0].Type, layout);
                    break;

                case RuntimeHelperKind.ObjectNew when call.Arguments.Length >= 1:
                    var objType = Get(types, call.Arguments[0]).Type ?? layout.SystemObjectType;
                    return ManagedValueType.ObjectReference(objType);

                case RuntimeHelperKind.SZArrayNew:
                case RuntimeHelperKind.ArrayNewFull:
                    if (call.Arguments.Length >= 1 && Get(types, call.Arguments[0]).Type is { } arrType)
                        return ManagedValueType.ObjectReference(arrType);
                    return ManagedValueType.ObjectReference(layout.SystemObjectType);

                case RuntimeHelperKind.ValueBox when call.Arguments.Length >= 1:
                    var boxedType = Get(types, call.Arguments[0]).Type ?? layout.SystemObjectType;
                    return ManagedValueType.ObjectReference(boxedType);

                case RuntimeHelperKind.ObjectUnbox when call.Arguments.Length >= 1:
                    var unboxObjType = Get(types, call.Arguments[0]).Type;
                    return unboxObjType is { IsValueType: true } or { IsGenericParameter: true }
                        ? ManagedValueType.ByRef(unboxObjType)
                        : ManagedValueType.Scalar(layout.SystemInt32Type);

                case RuntimeHelperKind.IsInst:
                case RuntimeHelperKind.CastClass:
                    if (call.Arguments.Length >= 2 && Get(types, call.Arguments[1]).Type is { } checkType)
                        return ManagedValueType.ObjectReference(checkType);
                    return ManagedValueType.ObjectReference(layout.SystemObjectType);

                case RuntimeHelperKind.GetTypeObject:
                case RuntimeHelperKind.GetObjectType:
                    return ManagedValueType.ObjectReference(layout.SystemTypeType);

                case RuntimeHelperKind.CompareExchange when call.Arguments.Length == 3:
                    return
                        Get(types, call.Arguments[0]) is { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { } exchangeType }
                        ? ClassifyLoadedType(exchangeType)
                        : ManagedValueType.Unresolved;

                case RuntimeHelperKind.GetStaticFieldData when call.Arguments.Length == 1:
                    if (Get(types, call.Arguments[0]) is { Kind: ManagedValueKind.FieldPointer, Field: { } sField })
                        return ManagedValueType.ByRef(sField.FieldType);
                    break;

                case RuntimeHelperKind.GetThreadStaticData when call.Arguments.Length == 1:
                    if (Get(types, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, IsExactClassPointer: true, Type: { } tlsType })
                        return ManagedValueType.StaticFieldsPointer(tlsType, isThreadStatic: true);
                    break;

                case RuntimeHelperKind.GetInstanceFieldData when call.Arguments.Length == 2:
                    if (Get(types, call.Arguments[1]) is { Kind: ManagedValueKind.FieldPointer, Field: { } iField })
                        return ManagedValueType.ByRef(iField.FieldType);
                    break;

                case RuntimeHelperKind.InterfaceLookup when call.Arguments.Length == 3:
                    TypeInfo foundIface = null;
                    var foundSlot = -1;
                    foreach (var arg in call.Arguments)
                    {
                        if (foundIface is null && Get(types, arg) is { Kind: ManagedValueKind.ClassPointer, Type: { IsInterface: true } itf })
                            foundIface = itf;
                        else if (foundSlot < 0 && constants.TryGetValue(arg.Id, out var sBits) && sBits <= ushort.MaxValue)
                            foundSlot = (int)sBits;
                    }
                    if (foundIface is not null && foundSlot >= 0)
                        return ManagedValueType.InterfaceInvokeDataPointer(foundIface, foundSlot);
                    break;

                case RuntimeHelperKind.EmscriptenInvoke when call.Arguments.Length >= 1:
                    if (
                        constants.TryGetValue(call.Arguments[0].Id, out var tableSlot)
                        && frontend.TryResolveIndirectTarget(0, tableSlot, out var target)
                    )
                    {
                        var innerArgs = call.Arguments[1..];
                        var innerSig = new IrSignature([.. innerArgs.Select(static a => a.Type)], [.. call.Results.Select(static r => r.Type)]);
                        var synthetic = new IrDirectCall(call.Address, target, innerSig, innerArgs, call.Results, call.IsTailCall);
                        return InferNativeCallResultType(synthetic, frontend, layout, hints, constants, types);
                    }
                    var slotType = Get(types, call.Arguments[0]);
                    if (slotType.Kind == ManagedValueKind.VTableMethodPointer)
                        return InferVirtualPointerReturnType(slotType, layout, call.Results[0].Type);
                    break;
            }
        }

        return ManagedValueType.Scalar(PrimitiveForIrType(call.Results[0].Type, layout));
    }

    private static ManagedValueType InferIndirectCallResultType(
        IrIndirectCall call,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        DefUseIndex defUse,
        ManagedValueType[] types
    )
    {
        var slotType = Get(types, call.Slot);
        if (slotType is { Kind: ManagedValueKind.MethodCodePointer, Method: MethodInfo direct })
            return ClassifyLoadedType(direct.ReturnType);
        if (slotType.Kind == ManagedValueKind.VTableMethodPointer)
            return InferVirtualPointerReturnType(slotType, layout, call.Results[0].Type);
        if (TryResolveDelegateThunk(call, frontend, layout, defUse, types, out var thunkInvoke, out _))
            return ClassifyLoadedType(thunkInvoke.ReturnType);
        if (call.Arguments.Length >= 2 && Get(types, call.Arguments[^1]) is { Kind: ManagedValueKind.MethodPointer, Method: MethodInfo mi })
            return ClassifyLoadedType(mi.ReturnType);
        if (
            call.Arguments.Length >= 1
            && Get(types, call.Arguments[0]) is { Kind: ManagedValueKind.ObjectReference, Type: { } delType }
            && Il2CppRuntimeLayout.TryResolveDelegateInvoke(delType, out var invokeMethod)
        )
        {
            return ClassifyLoadedType(invokeMethod.ReturnType);
        }
        return ManagedValueType.Scalar(PrimitiveForIrType(call.Results[0].Type, layout));
    }

    private static ManagedValueType InferVirtualPointerReturnType(ManagedValueType slotType, Il2CppRuntimeLayout layout, IrType fallbackIrType)
    {
        MethodBase target = null;
        if (slotType.IsInterfaceMethodPointer)
            layout.TryResolveInterfaceSlot(slotType.Type, slotType.Index, out target);
        else
            target = layout.ResolveVirtualMethodBySlot(slotType.Type, slotType.Index);

        return target is MethodInfo mi ? ClassifyLoadedType(mi.ReturnType) : ManagedValueType.Scalar(PrimitiveForIrType(fallbackIrType, layout));
    }

    internal static bool TryResolveDelegateThunk(
        IrIndirectCall call,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        DefUseIndex defUse,
        ReadOnlySpan<ManagedValueType> types,
        out MethodInfo invoke,
        out ImmutableArray<IrValue> arguments
    )
    {
        invoke = null;
        arguments = default;
        if (
            call.TableIndex != 0
            || !TryGetDelegateField(call.Slot, "invoke_impl", layout, defUse, types, out var receiver)
            || !Il2CppRuntimeLayout.TryResolveDelegateInvoke(types[receiver.Id].Type, out var target)
            || !frontend.TryDescribeCallSignature(target, out var signature)
            || signature.Parameters.Length != call.Arguments.Length
            || (signature.NativeReturnType is { } returnType ? call.Results is not [var result] || result.Type != returnType : !call.Results.IsEmpty)
        )
            return false;
        var thisIndex = -1;
        var hasMethod = false;
        for (var index = 0; index < signature.Parameters.Length; index++)
        {
            var parameter = signature.Parameters[index];
            var argument = call.Arguments[index];
            if (argument.Type != parameter.NativeType)
                return false;
            if (parameter.Role == AbiParameterRole.This)
            {
                if (!TryGetDelegateField(argument, "method_code", layout, defUse, types, out var owner) || owner != receiver)
                    return false;
                thisIndex = index;
            }
            else if (parameter.Role == AbiParameterRole.MethodInfo)
            {
                if (!TryGetDelegateField(argument, "method", layout, defUse, types, out var owner) || owner != receiver)
                    return false;
                hasMethod = true;
            }
        }
        if (thisIndex < 0 || !hasMethod)
            return false;
        // IL2CPP's invoke_impl consumes its closure in the native this position.
        // Invoke on the original delegate preserves static, instance and multicast
        // behavior; all three native fields must belong to that same SSA object.
        invoke = target;
        arguments = call.Arguments.SetItem(thisIndex, receiver);
        return true;
    }

    private static bool TryGetDelegateField(
        IrValue value,
        string name,
        Il2CppRuntimeLayout layout,
        DefUseIndex defUse,
        ReadOnlySpan<ManagedValueType> types,
        out IrValue receiver
    )
    {
        receiver = default;
        FieldInfo field;
        switch (defUse.GetDefinition(value).Instruction)
        {
            case IrFieldLoad { FieldChain: [var loadedField] } load:
                receiver = load.Instance;
                field = loadedField;
                break;
            case IrLoad { Access.MemoryIndex: 0, Access.SignExtend: false } load when load.Access.Width == layout.PointerSize:
                var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defUse);
                if (
                    address is not { Base: { } instance, Index: null }
                    || (uint)instance.Id >= (uint)types.Length
                    || types[instance.Id] is not { Kind: ManagedValueKind.ObjectReference, Type: { } instanceType }
                    || !layout.TryResolveInstanceFieldChain(instanceType, false, address.Offset, layout.PointerSize, null, out var chain)
                    || chain is not [var nativeField]
                )
                    return false;
                receiver = instance;
                field = nativeField;
                break;
            default:
                return false;
        }
        return (uint)receiver.Id < (uint)types.Length
            && types[receiver.Id].Kind == ManagedValueKind.ObjectReference
            && field.DeclaringType.FullName == "System.Delegate"
            && field.Name == name
            && layout.GetValueStorageSize(field.FieldType) == layout.PointerSize;
    }

    internal static MethodBase TryResolveDirectCallee(IrDirectCall call, IManagedFrontend frontend, ReadOnlySpan<ManagedValueType> types)
    {
        if (call.Target.ManagedMethods.IsEmpty)
            return null;

        var subst = GenericSubstitutionScope.Current;

        // 1. Explicit trailing MethodInfo* argument (static metadata usage or RGCTX method entry) always wins.
        if (!call.Arguments.IsEmpty)
        {
            var lastArg = call.Arguments[^1];
            if ((uint)lastArg.Id < (uint)types.Length && types[lastArg.Id] is { Kind: ManagedValueKind.MethodPointer, Method: { } concrete })
            {
                if (
                    call.Target.ManagedMethods.Contains(concrete)
                    || call.Target.ManagedMethods.Any(m => ReferenceEquals(m.RootDefinition, concrete.RootDefinition))
                )
                {
                    return subst is not null ? RebindOrLiftCallee(concrete, call, frontend, types, subst) : concrete;
                }
                if (subst is not null && concrete.DeclaringType.IsInterface)
                {
                    // A constrained RGCTX entry names the interface contract even
                    // when the compiled call targets a concrete implementation.
                    // Prove the receiver, native signature and interface vtable
                    // mapping before restoring constrained dispatch on the open T.
                    foreach (var candidate in call.Target.ManagedMethods)
                    {
                        if (
                            candidate.IsStatic
                            || subst.LiftConcreteType(candidate.DeclaringType) is not { IsGenericParameter: true } parameter
                            || !frontend.TryDescribeCallSignature(candidate, out var abi)
                            || !abi.Parameters.Select(static p => p.NativeType).SequenceEqual(call.Signature.Parameters)
                            || (
                                abi.NativeReturnType is { } resultType
                                    ? !call.Signature.Results.SequenceEqual([resultType])
                                    : !call.Signature.Results.IsEmpty
                            )
                        )
                            continue;
                        var thisIndex = abi.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0;
                        if (
                            thisIndex >= call.Arguments.Length
                            || (uint)call.Arguments[thisIndex].Id >= (uint)types.Length
                            || types[call.Arguments[thisIndex].Id].Type != parameter
                        )
                            continue;
                        var lifted = RebindOrLiftCallee(candidate, call, frontend, types, subst);
                        if (
                            lifted.RootDefinition == concrete.RootDefinition
                            && Il2CppRuntimeLayout.TypesMatch(lifted.DeclaringType, concrete.DeclaringType)
                            && lifted.GetGenericArguments().SequenceEqual(concrete.GetGenericArguments())
                        )
                            return lifted;
                    }
                }
            }
        }

        // 2. Single-target native function.
        if (call.Target.ManagedMethods.Length == 1)
        {
            var single = call.Target.ManagedMethods[0];
            return subst is not null ? RebindOrLiftCallee(single, call, frontend, types, subst) : single;
        }

        // 3. Shared generic instance/constructor method on a generic class where all candidates share one RootDefinition:
        //    the concrete or open generic receiver (`this`) uniquely determines the declaring type instantiation.
        var firstRoot = call.Target.ManagedMethods[0].RootDefinition;
        if (
            firstRoot is { IsStatic: false, IsGenericMethod: false }
            && firstRoot.DeclaringType.IsGenericTypeDefinition
            && call.Target.ManagedMethods.All(m => ReferenceEquals(m.RootDefinition, firstRoot))
            && frontend.TryDescribeCallSignature(call.Target.ManagedMethods[0], out var protoSig)
        )
        {
            var thisIdx = protoSig.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0;
            if ((uint)thisIdx < (uint)call.Arguments.Length)
            {
                var thisArg = call.Arguments[thisIdx];
                if (
                    (uint)thisArg.Id < (uint)types.Length
                    && types[thisArg.Id]
                        is {
                            Kind: ManagedValueKind.ObjectReference
                                or ManagedValueKind.ByRef
                                or ManagedValueKind.StackSlotAddress
                                or ManagedValueKind.Value,
                            Type: { } recvType,
                        }
                )
                {
                    var rebound = TryRebindToReceiverHierarchy(firstRoot, recvType);
                    if (rebound is not null)
                        return rebound;
                }
            }
        }

        // Folded constructors may belong to several levels of the receiver hierarchy.
        // Prefer the nearest compatible owner only when the common machine body ignores
        // MethodInfo; the original metadata token is not recoverable from ICF alone.
        if (
            !call.Arguments.IsEmpty
            && call.Target.ManagedMethods.All(static m => m is ConstructorInfo)
            && frontend.IsNativeParameterUnused(call.Target, call.Arguments.Length - 1)
        )
        {
            var firstCandidate = call.Target.ManagedMethods[0];
            if (!frontend.TryDescribeCallSignature(firstCandidate, out var signature))
                return null;
            var thisIndex = signature.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0;
            if ((uint)thisIndex >= (uint)call.Arguments.Length || (uint)call.Arguments[thisIndex].Id >= (uint)types.Length)
                return null;
            var receiverType = types[call.Arguments[thisIndex].Id].Type;
            for (var current = receiverType; current is not null; current = current.BaseType)
            {
                var matching = 0;
                MethodBase matched = null;
                foreach (var candidate in call.Target.ManagedMethods)
                {
                    if (Il2CppRuntimeLayout.TypesMatch(current, candidate.DeclaringType))
                    {
                        matching++;
                        matched = candidate;
                    }
                }
                if (matching == 1)
                    return matched;
                if (matching > 1)
                    break;
            }
        }

        // 4. ICF-merged or multi-instantiation functions: filter by exact native ABI signature and concrete (non-zero, non-null) argument types.
        MethodBase uniqueMatch = null;
        var sawDistinguishingType = false;
        var compatibleCount = 0;
        var equivalentCandidates = true;
        AbiMethodSignature firstCompatibleSignature = null;
        foreach (var cand in call.Target.ManagedMethods)
        {
            if (!frontend.TryDescribeCallSignature(cand, out var candSig) || candSig.Parameters.Length != call.Arguments.Length)
                continue;
            if (candSig.UsesReturnBuffer != call.Results.IsEmpty && candSig.NativeReturnType.HasValue)
                continue;
            if (!candSig.UsesReturnBuffer && candSig.NativeReturnType is { } expRet && (call.Results.Length != 1 || call.Results[0].Type != expRet))
                continue;

            var compatible = true;
            var candDistinguished = false;
            for (var i = 0; i < candSig.Parameters.Length; i++)
            {
                var p = candSig.Parameters[i];
                var arg = call.Arguments[i];
                if (arg.Type != p.NativeType)
                {
                    compatible = false;
                    break;
                }
                if (p.Role is AbiParameterRole.MethodInfo or AbiParameterRole.ReturnBuffer || (uint)arg.Id >= (uint)types.Length)
                    continue;

                var argVt = types[arg.Id];
                if (!CheckCandidateArgumentCompatibility(argVt, p, out var informative))
                {
                    compatible = false;
                    break;
                }
                candDistinguished |= informative;
            }

            if (!compatible)
                continue;

            if (firstCompatibleSignature is null)
                firstCompatibleSignature = candSig;
            else if (!EquivalentAbiSignature(firstCompatibleSignature, candSig))
                equivalentCandidates = false;
            if (cand.IsGenericMethod || cand.DeclaringType.ContainsGenericParameters)
                equivalentCandidates = false;
            compatibleCount++;
            uniqueMatch = cand;
            sawDistinguishingType |= candDistinguished;
        }

        if (uniqueMatch is not null && compatibleCount == 1 && sawDistinguishingType)
            return subst is not null ? RebindOrLiftCallee(uniqueMatch, call, frontend, types, subst) : uniqueMatch;

        // Link-time identical code folding can merge distinct methods with the same ABI.
        // Require the shared body to ignore MethodInfo before substituting a concrete candidate:
        // identical machine code can otherwise dispatch differently through its runtime context.
        if (
            uniqueMatch is not null
            && compatibleCount > 1
            && equivalentCandidates
            && firstCompatibleSignature.Parameters[^1].Role == AbiParameterRole.MethodInfo
            && frontend.IsNativeParameterUnused(call.Target, call.Arguments.Length - 1)
        )
            return subst is not null ? RebindOrLiftCallee(uniqueMatch, call, frontend, types, subst) : uniqueMatch;

        return null;
    }

    private static bool EquivalentAbiSignature(AbiMethodSignature a, AbiMethodSignature b)
    {
        if (
            a.UsesReturnBuffer != b.UsesReturnBuffer
            || a.NativeReturnType != b.NativeReturnType
            || !Il2CppRuntimeLayout.TypesMatch(a.ManagedReturnType, b.ManagedReturnType)
        )
            return false;
        for (var i = 0; i < a.Parameters.Length; i++)
        {
            var x = a.Parameters[i];
            var y = b.Parameters[i];
            var sameRole = x.Role == y.Role;
            var thisParameterAlias =
                x.Role is AbiParameterRole.This or AbiParameterRole.Parameter && y.Role is AbiParameterRole.This or AbiParameterRole.Parameter;
            if (
                (!sameRole && !thisParameterAlias)
                || x.PassedByAddress != y.PassedByAddress
                || x.NativeType != y.NativeType
                || !Il2CppRuntimeLayout.TypesMatch(x.ManagedType, y.ManagedType)
            )
                return false;
        }
        return true;
    }

    private static MethodBase RebindOrLiftCallee(
        MethodBase callee,
        IrDirectCall call,
        IManagedFrontend frontend,
        ReadOnlySpan<ManagedValueType> types,
        GenericSubstitutionScope subst
    )
    {
        if (!callee.IsStatic && subst.LiftConcreteType(callee.DeclaringType) is { IsGenericParameter: true } parameter)
        {
            var implementationType = callee.DeclaringType;
            var definition = implementationType.IsGenericType
                ? implementationType.GetGenericTypeDefinition().Definition
                : implementationType.Definition;
            var package = frontend.TypeModel.Package;
            MethodBase contract = null;
            var vtable = implementationType.GetVTable();
            foreach (var constraint in parameter.GetGenericParameterConstraints().Where(static t => t.IsInterface))
            {
                var concreteInterface = subst.ToConcrete(constraint);
                for (var i = 0; i < definition.InterfaceOffsetsCount; i++)
                {
                    var pair = package.InterfaceOffsets[definition.InterfaceOffsetsStart + i];
                    var interfaceType = frontend
                        .TypeModel.TypesByReferenceIndex[pair.InterfaceTypeIndex]
                        .SubstituteGenericArguments(implementationType.GetGenericArguments());
                    if (!Il2CppRuntimeLayout.TypesMatch(interfaceType, concreteInterface))
                        continue;
                    foreach (var method in constraint.DeclaredMethods)
                    {
                        var slot = pair.Offset + method.RootDefinition.Definition.Slot;
                        if ((uint)slot >= (uint)vtable.Length || vtable[slot]?.RootDefinition != callee.RootDefinition)
                            continue;
                        if (contract is not null && contract != method)
                            return callee;
                        contract = method;
                    }
                }
            }
            if (contract is not null)
                return contract;
        }
        if (
            !callee.IsStatic
            && !callee.IsGenericMethod
            && callee.DeclaringType.IsGenericType
            && frontend.TryDescribeCallSignature(callee, out var sig)
        )
        {
            var thisIdx = sig.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0;
            if (
                (uint)thisIdx < (uint)call.Arguments.Length
                && (uint)call.Arguments[thisIdx].Id < (uint)types.Length
                && types[call.Arguments[thisIdx].Id].Type is { ContainsGenericParameters: true } openRecv
            )
            {
                var rebound = TryRebindToReceiverHierarchy(callee.RootDefinition, openRecv);
                if (rebound is not null)
                    return rebound;
            }
        }
        return subst.LiftConcreteMethod(callee);
    }

    private static MethodBase TryRebindToReceiverHierarchy(MethodBase rootDefinition, TypeInfo receiverType)
    {
        var targetType = receiverType.IsByRef || receiverType.IsPointer ? receiverType.ElementType : receiverType;
        var rootDeclaring = rootDefinition.DeclaringType;
        for (var cur = targetType; cur is not null; cur = cur.BaseType)
        {
            if (cur.IsGenericType && ReferenceEquals(cur.GetGenericTypeDefinition(), rootDeclaring))
            {
                return rootDefinition is ConstructorInfo ci
                    ? cur.GetConstructorByDefinition(ci)
                    : cur.GetMethodByDefinition((MethodInfo)rootDefinition);
            }
        }
        return null;
    }

    private static bool CheckCandidateArgumentCompatibility(ManagedValueType argVt, AbiParameterBinding param, out bool informative)
    {
        informative = false;
        if (argVt.Kind is ManagedValueKind.Unresolved or ManagedValueKind.ZeroConstant or ManagedValueKind.Null)
            return true;

        var expected = param.ManagedType;
        if (expected is null)
            return true;

        if (param.Role == AbiParameterRole.This && param.PassedByAddress)
        {
            if (argVt.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress && argVt.Type is not null)
            {
                informative = true;
                return Il2CppRuntimeLayout.TypesMatch(argVt.Type, expected);
            }
            return false;
        }

        if (expected.IsByRef || expected.IsPointer)
        {
            if (argVt.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress && argVt.Type is not null)
            {
                informative = true;
                return Il2CppRuntimeLayout.TypesMatch(argVt.Type, expected.ElementType);
            }
            return argVt.Kind == ManagedValueKind.Scalar;
        }

        if (!expected.IsValueType)
        {
            if (argVt.Kind == ManagedValueKind.ObjectReference && argVt.Type is { IsValueType: false })
            {
                informative = true;
                return ManagedValueType.IsAssignableToClassOrInterface(argVt.Type, expected);
            }
            if (argVt.Kind == ManagedValueKind.ObjectReference && argVt.Type is { IsValueType: true })
            {
                informative = expected.FullName == "System.Object" || expected.IsInterface;
                return informative;
            }
            return false;
        }

        if (argVt.Kind is ManagedValueKind.Value or ManagedValueKind.Scalar && argVt.Type is not null)
        {
            if (Il2CppRuntimeLayout.IsStructAggregate(expected))
            {
                informative = true;
                return Il2CppRuntimeLayout.TypesMatch(argVt.Type, expected);
            }
            if (expected.FullName == argVt.Type.FullName)
            {
                informative = expected.FullName is not "System.Int32";
                return true;
            }
            return !Il2CppRuntimeLayout.IsStructAggregate(argVt.Type);
        }

        return false;
    }

    private static TypeInfo PrimitiveForIrType(IrType irType, Il2CppRuntimeLayout layout) =>
        irType switch
        {
            IrType.Int32 => layout.SystemInt32Type,
            IrType.Int64 => layout.SystemInt64Type,
            IrType.Float32 => layout.SystemSingleType,
            IrType.Float64 => layout.SystemDoubleType,
            _ => null,
        };

    internal static Dictionary<int, ulong> BuildConstantMap(IrMethodBody body)
    {
        var map = new Dictionary<int, ulong>();
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            if (inst is IrConstant c)
                map[c.Result.Id] = c.Bits;
        }
        return map;
    }

    internal static int ComputeMaxValueId(IrMethodBody body)
    {
        var max = -1;
        foreach (var block in body.Blocks)
        {
            foreach (var p in block.Parameters)
                max = Math.Max(max, p.Id);
            foreach (var inst in block.Instructions)
            {
                foreach (var r in IrSemantics.GetResults(inst))
                    max = Math.Max(max, r.Id);
                foreach (var o in IrSemantics.GetOperands(inst))
                    max = Math.Max(max, o.Id);
            }
            foreach (var o in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                max = Math.Max(max, o.Id);
            foreach (var edge in IrSemantics.GetEdges(block.Terminator))
            {
                foreach (var a in edge.Arguments)
                    max = Math.Max(max, a.Id);
            }
        }
        return max;
    }

    private static ManagedValueType ClassifyMetadataUsage(ResolvedMetadataUsage usage, IrType fallbackIrType, Il2CppRuntimeLayout layout) =>
        usage.Kind switch
        {
            MetadataUsageKind.TypeInfo => ManagedValueType.ClassPointer(usage.Type, isExact: true),
            MetadataUsageKind.Il2CppType => ManagedValueType.TypeHandlePointer(usage.Type),
            MetadataUsageKind.Method => ManagedValueType.MethodPointer(usage.Method),
            MetadataUsageKind.Field => ManagedValueType.FieldPointer(usage.Field),
            MetadataUsageKind.FieldRva when usage.Field is { IsStatic: true, HasFieldRVA: true } field => ManagedValueType.ByRef(field.FieldType),
            MetadataUsageKind.StringLiteral => ManagedValueType.ObjectReference(layout.SystemStringType),
            _ => ManagedValueType.Scalar(PrimitiveForIrType(fallbackIrType, layout)),
        };

    private static ManagedValueType Get(ManagedValueType[] types, IrValue value) =>
        (uint)value.Id < (uint)types.Length ? types[value.Id] : ManagedValueType.Unresolved;

    private static bool Update(ManagedValueType[] types, IrValue value, ManagedValueType next)
    {
        if ((uint)value.Id >= (uint)types.Length || next.Kind == ManagedValueKind.Unresolved)
            return false;
        var prev = types[value.Id];
        if (prev == next)
            return false;
        types[value.Id] = next;
        return true;
    }
}
