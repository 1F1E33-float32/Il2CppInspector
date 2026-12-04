using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Types;

/// <summary>Classifies the managed or IL2CPP runtime pointer role of an SSA value.</summary>
public enum ManagedValueKind
{
    Unresolved,
    ZeroConstant,
    Null,
    Scalar,
    Value,
    ObjectReference,
    ByRef,
    StackSlotAddress,
    ClassPointer,
    TypeHandlePointer,
    MethodPointer,
    MethodCodePointer,
    MethodInvokerPointer,
    FieldPointer,
    StaticFieldsPointer,
    RgctxPointer,
    VTableMethodPointer,
    InterfaceInvokeDataPointer,
    Conflict,
}

/// <summary>Monotone lattice value representing the inferred managed or IL2CPP runtime type of an SSA value.</summary>
public readonly record struct ManagedValueType(
    ManagedValueKind Kind,
    TypeInfo Type = null,
    MethodBase Method = null,
    FieldInfo Field = null,
    int Index = -1,
    bool Flag = false
)
{
    public static ManagedValueType Unresolved => new(ManagedValueKind.Unresolved);
    public static ManagedValueType Zero => new(ManagedValueKind.ZeroConstant);
    public static ManagedValueType Conflict => new(ManagedValueKind.Conflict);

    public static ManagedValueType Null(TypeInfo referenceType = null) => new(ManagedValueKind.Null, referenceType);

    public static ManagedValueType Scalar(TypeInfo primitiveOrEnumType = null) => new(ManagedValueKind.Scalar, primitiveOrEnumType);

    public static ManagedValueType Value(TypeInfo valueType) => new(ManagedValueKind.Value, valueType);

    public static ManagedValueType ObjectReference(TypeInfo objectType) => new(ManagedValueKind.ObjectReference, objectType);

    public static ManagedValueType ByRef(TypeInfo elementType) => new(ManagedValueKind.ByRef, elementType);

    public static ManagedValueType StackSlot(int slotIndex, TypeInfo slotType) => new(ManagedValueKind.StackSlotAddress, slotType, Index: slotIndex);

    public static ManagedValueType ClassPointer(TypeInfo targetType, bool isExact) => new(ManagedValueKind.ClassPointer, targetType, Flag: isExact);

    public static ManagedValueType TypeHandlePointer(TypeInfo targetType, bool isExact = true) =>
        new(ManagedValueKind.TypeHandlePointer, targetType, Flag: isExact);

    public static ManagedValueType MethodPointer(MethodBase method) => new(ManagedValueKind.MethodPointer, Method: method);

    public static ManagedValueType FieldPointer(FieldInfo field) => new(ManagedValueKind.FieldPointer, Field: field);

    public static ManagedValueType StaticFieldsPointer(TypeInfo ownerType, bool isThreadStatic = false) =>
        new(ManagedValueKind.StaticFieldsPointer, ownerType, Flag: isThreadStatic);

    public static ManagedValueType RgctxPointer(TypeInfo contextType, MethodBase contextMethod = null) =>
        new(ManagedValueKind.RgctxPointer, contextType, Method: contextMethod);

    public static ManagedValueType VTableMethodPointer(TypeInfo receiverOrInterfaceType, int slotIndex, bool isInterface) =>
        new(ManagedValueKind.VTableMethodPointer, receiverOrInterfaceType, Index: slotIndex, Flag: isInterface);

    public static ManagedValueType InterfaceInvokeDataPointer(TypeInfo interfaceType, int slotIndex) =>
        new(ManagedValueKind.InterfaceInvokeDataPointer, interfaceType, Index: slotIndex);

    public bool IsExactClassPointer => Kind == ManagedValueKind.ClassPointer && Flag;
    public bool IsInterfaceMethodPointer => Kind == ManagedValueKind.VTableMethodPointer && Flag;

    /// <summary>Computes the least upper bound of two lattice values across control-flow joins.</summary>
    public static ManagedValueType Join(ManagedValueType left, ManagedValueType right, TypeInfo systemObjectType)
    {
        if (left == right)
            return left;
        if (left.Kind == ManagedValueKind.Unresolved)
            return right;
        if (right.Kind == ManagedValueKind.Unresolved)
            return left;
        if (left.Kind == ManagedValueKind.Conflict || right.Kind == ManagedValueKind.Conflict)
            return Conflict;

        if (left.Kind == ManagedValueKind.ZeroConstant)
            return JoinWithZero(right);
        if (right.Kind == ManagedValueKind.ZeroConstant)
            return JoinWithZero(left);

        if (left.Kind == ManagedValueKind.Null && right.Kind == ManagedValueKind.ObjectReference)
            return right;
        if (right.Kind == ManagedValueKind.Null && left.Kind == ManagedValueKind.ObjectReference)
            return left;
        if (left.Kind == ManagedValueKind.Null && right.Kind == ManagedValueKind.Null)
        {
            var mergedNull =
                left.Type is not null && right.Type is not null
                    ? LeastCommonReferenceType(left.Type, right.Type, systemObjectType)
                    : left.Type ?? right.Type;
            return Null(mergedNull);
        }

        if (left.Kind == ManagedValueKind.ObjectReference && right.Kind == ManagedValueKind.ObjectReference)
            return ObjectReference(LeastCommonReferenceType(left.Type, right.Type, systemObjectType));

        if (left.Kind == ManagedValueKind.Scalar && right.Kind == ManagedValueKind.Scalar)
            return ReferenceEquals(left.Type, right.Type) ? left : Scalar();

        if (
            left.Kind == ManagedValueKind.StackSlotAddress
            && right.Kind == ManagedValueKind.StackSlotAddress
            && ReferenceEquals(left.Type, right.Type)
        )
            return ByRef(left.Type);

        if (
            left.Kind == ManagedValueKind.StackSlotAddress
            && right.Kind == ManagedValueKind.ByRef
            && Il2CppRuntimeLayout.TypesMatch(left.Type, right.Type)
        )
            return right;
        if (
            right.Kind == ManagedValueKind.StackSlotAddress
            && left.Kind == ManagedValueKind.ByRef
            && Il2CppRuntimeLayout.TypesMatch(left.Type, right.Type)
        )
            return left;

        if (left.Kind == ManagedValueKind.ClassPointer && right.Kind == ManagedValueKind.ClassPointer)
        {
            if (ReferenceEquals(left.Type, right.Type))
                return ClassPointer(left.Type, left.Flag && right.Flag);
            if (left.Type is { IsValueType: false, IsGenericParameter: false } && right.Type is { IsValueType: false, IsGenericParameter: false })
                return ClassPointer(LeastCommonReferenceType(left.Type, right.Type, systemObjectType), isExact: false);
        }

        return Conflict;
    }

    private static ManagedValueType JoinWithZero(ManagedValueType other) =>
        other.Kind switch
        {
            ManagedValueKind.ZeroConstant => Zero,
            ManagedValueKind.Null => other,
            ManagedValueKind.ObjectReference
            or ManagedValueKind.Scalar
            or ManagedValueKind.Value
            or ManagedValueKind.ByRef
            or ManagedValueKind.ClassPointer
            or ManagedValueKind.TypeHandlePointer
            or ManagedValueKind.MethodPointer
            or ManagedValueKind.FieldPointer => other,
            ManagedValueKind.StackSlotAddress => ByRef(other.Type),
            _ => Conflict,
        };

    private static TypeInfo LeastCommonReferenceType(TypeInfo a, TypeInfo b, TypeInfo systemObjectType)
    {
        if (a is null || b is null)
            return systemObjectType;
        if (Il2CppRuntimeLayout.TypesMatch(a, b))
            return a;
        if (a.IsInterface && ImplementsOrEqualsInterface(b, a))
            return a;
        if (b.IsInterface && ImplementsOrEqualsInterface(a, b))
            return b;

        var ancestors = new List<TypeInfo>(8);
        for (var cur = a; cur is not null; cur = cur.BaseType)
            ancestors.Add(cur);
        for (var cur = b; cur is not null; cur = cur.BaseType)
        {
            foreach (var anc in ancestors)
            {
                if (Il2CppRuntimeLayout.TypesMatch(anc, cur))
                    return anc;
            }
        }
        return systemObjectType;
    }

    internal static bool IsAssignableToClassOrInterface(TypeInfo source, TypeInfo target)
    {
        if (source is null || target is null)
            return false;
        if (target.FullName == "System.Object")
            return true;
        if (Il2CppRuntimeLayout.TypesMatch(source, target))
            return true;
        if (target.IsInterface)
            return ImplementsOrEqualsInterface(source, target);
        for (var cur = source.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (Il2CppRuntimeLayout.TypesMatch(cur, target))
                return true;
        }
        return false;
    }

    private static bool ImplementsOrEqualsInterface(TypeInfo candidate, TypeInfo iface)
    {
        var visited = new HashSet<TypeInfo>();
        var pending = new Stack<TypeInfo>();
        pending.Push(candidate);
        while (pending.TryPop(out var type))
        {
            if (!visited.Add(type))
                continue;
            if (Il2CppRuntimeLayout.TypesMatch(type, iface))
                return true;
            if (type.BaseType is { } parent)
                pending.Push(parent);
            foreach (var implemented in type.ImplementedInterfaces)
                pending.Push(implemented);
        }
        return false;
    }
}
