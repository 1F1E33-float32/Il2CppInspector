using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Frontends;

/// <summary>The ABI role of a native parameter in an IL2CPP function signature.</summary>
public enum AbiParameterRole
{
    ReturnBuffer,
    This,
    Parameter,
    MethodInfo,
}

/// <summary>Maps one native function parameter to its managed parameter or hidden ABI slot.</summary>
public sealed record AbiParameterBinding(AbiParameterRole Role, int ParameterIndex, TypeInfo ManagedType, bool PassedByAddress, IrType NativeType);

/// <summary>Describes the complete native-to-managed calling convention of a method.</summary>
public sealed record AbiMethodSignature(
    ImmutableArray<AbiParameterBinding> Parameters,
    TypeInfo ManagedReturnType,
    IrType? NativeReturnType,
    bool UsesReturnBuffer
);

/// <summary>Architecture-independent classification of IL2CPP and platform runtime helpers.</summary>
public enum RuntimeHelperKind
{
    None,
    InitializeRuntimeMetadata,
    InitializeClassMetadata,
    InitializeMethodMetadata,
    RuntimeClassInit,
    ObjectNew,
    SZArrayNew,
    ArrayNewFull,
    ArrayStoreCheck,
    ValueBox,
    ObjectUnbox,
    NullableUnbox,
    IsInst,
    CastClass,
    GetTypeObject,
    GetObjectType,
    CompareExchange,
    GetStaticFieldData,
    GetThreadStaticData,
    GetInstanceFieldData,
    GcWriteBarrier,
    MemoryCopy,
    MemoryZero,
    InterfaceLookup,
    EmscriptenInvoke,
    RaiseException,
    RaiseNullReferenceException,
    RaiseIndexOutOfRangeException,
    RaiseInvalidCastException,
    RaiseDivideByZeroException,
    RaiseOverflowException,
    RaiseArrayTypeMismatchException,
    ResolveGenericVirtualMethod,
    MemoryMove,
    RaiseProfileException,
}

/// <summary>Describes a recognized runtime helper function and its operand conventions.</summary>
public sealed record RuntimeHelperInfo(
    RuntimeHelperKind Kind,
    ulong FunctionIdentity,
    string Name,
    bool StoresValueInBarrier = false,
    int TargetPointerArgumentIndex = 0,
    int ValueArgumentIndex = 1
);

/// <summary>Provides IL2CPP runtime structure field offsets to architecture frontends for helper fingerprinting.</summary>
public readonly record struct RuntimeHelperLayoutHints(
    int ObjectHeaderSize,
    int ArrayHeaderSize,
    int ClassInstanceSizeOffset,
    int ClassElementSizeOffset,
    int ClassStaticFieldsOffset,
    int ClassCctorFinishedOffset,
    int ClassByvalArgOffset,
    int FieldParentOffset,
    int FieldOffsetOffset,
    int ClassInitializationExceptionOffset = -1,
    int ClassInitializedFlagOffset = -1,
    ulong ClassInitializedFlagMask = 0,
    int MethodRgctxDataOffset = -1,
    int MethodGenericMethodOffset = -1,
    int MethodTokenOffset = -1,
    int MethodKlassOffset = -1,
    int GenericMethodDefinitionOffset = -1,
    int GenericMethodContextOffset = -1,
    int ClassImageOffset = -1,
    int ReflectionTypeHandleOffset = -1,
    int ClassElementClassOffset = -1,
    int ClassThreadStaticFieldsOffset = -1,
    int MethodFlagsOffset = -1,
    int MethodParametersCountOffset = -1,
    int InflatedFlagOffset = -1,
    ulong InflatedFlagMask = 0,
    int ClassInstantiationOffset = -1,
    int MethodInstantiationOffset = -1
);

/// <summary>Architecture-neutral frontend contract consumed by <c>Recovery</c> and <c>Pipeline</c>.</summary>
public interface IManagedFrontend
{
    /// <summary>The reflection model associated with the loaded binary image.</summary>
    TypeModel TypeModel { get; }

    /// <summary>The linear-memory shadow stack pointer global index when the architecture uses one.</summary>
    uint? StackPointerGlobalIndex { get; }

    /// <summary>Minimum byte alignment guaranteed for the incoming shadow stack pointer by the native ABI.</summary>
    int StackPointerAlignment { get; }

    /// <summary>Translates the native body of a managed method.</summary>
    TranslationResult Translate(MethodBase method, CancellationToken cancellationToken = default);

    /// <summary>Returns simplified native IR for a bounded, defined call target, without selecting a managed method identity.</summary>
    bool TryGetNativeBody(IrFunctionTarget target, out IrMethodBody body);

    /// <summary>Computes and validates the native ABI parameter bindings for a defined managed method.</summary>
    AbiMethodSignature BindMethodSignature(MethodBase method);

    /// <summary>Computes the expected native ABI call signature for any managed callee.</summary>
    bool TryDescribeCallSignature(MethodBase method, out AbiMethodSignature signature);

    /// <summary>Identifies whether a direct call target is a known IL2CPP or platform runtime helper.</summary>
    bool TryIdentifyHelper(IrFunctionTarget target, in RuntimeHelperLayoutHints hints, out RuntimeHelperInfo helper);

    /// <summary>Resolves a constant indirect call table slot to its target function when statically initialized.</summary>
    bool TryResolveIndirectTarget(uint tableIndex, ulong slotIndex, out IrFunctionTarget target);

    /// <summary>Resolves a cached internal-call pointer verified against its metadata-declared native wrapper.</summary>
    bool TryResolveInternalCallCache(ulong address, out IrFunctionTarget target, out ulong resolverIdentity, out ulong nameAddress);

    /// <summary>Checks whether the entire native body only resolves and forwards the method's own runtime implementation.</summary>
    bool IsRuntimeInternalCallWrapper(MethodBase method, IrMethodBody body);

    /// <summary>Returns <see langword="true"/> when <paramref name="target"/> has a body that provably never reads <paramref name="nativeParameterIndex"/>.</summary>
    bool IsNativeParameterUnused(IrFunctionTarget target, int nativeParameterIndex);

    /// <summary>Finds Il2CppDefaults class globals verified against initialization calls and header field offsets.</summary>
    ImmutableDictionary<ulong, TypeInfo> FindRuntimeTypeGlobals(ImmutableDictionary<string, int> classOffsets, int corlibOffset);

    /// <summary>Returns whether <paramref name="address"/> is a verified <c>Il2CppDefaults::corlib</c> runtime image global.</summary>
    bool IsCorlibImageGlobal(ulong address);

    /// <summary>Resolves a runtime exception factory call when its image, type name and optional message literal are statically proven.</summary>
    bool TryResolveExceptionFactory(
        IrDirectCall call,
        in RuntimeHelperLayoutHints hints,
        Func<IrValue, ulong?> tryGetConstant,
        Func<IrValue, ulong?> tryGetConstantLoadAddress,
        out TypeInfo exceptionType,
        out string message,
        out bool hasMessage
    );
}

/// <summary>Ambient per-thread generic instantiation oracle used while recovering open generic method bodies from canonical compiled specs.</summary>
internal sealed class GenericSubstitutionScope : IDisposable
{
    [ThreadStatic]
    private static GenericSubstitutionScope s_current;

    public static GenericSubstitutionScope Current => s_current;

    private readonly GenericSubstitutionScope _previous;
    private readonly Dictionary<TypeInfo, TypeInfo> _uniqueConcreteToOpen;
    private readonly Dictionary<TypeInfo, TypeInfo> _openToConcrete = [];

    public MethodBase OpenMethod { get; }
    public MethodBase ConcreteMethod { get; }

    private GenericSubstitutionScope(MethodBase openMethod, MethodBase concreteMethod)
    {
        OpenMethod = openMethod;
        ConcreteMethod = concreteMethod;
        var concreteTypeArguments = concreteMethod.DeclaringType.GetGenericArguments();
        var concreteMethodArguments = concreteMethod.GetGenericArguments();
        AddArguments(openMethod.DeclaringType.GetGenericArguments(), concreteTypeArguments);
        // Nested types repeat enclosing parameters in their generic argument prefix;
        // metadata constraints may still refer to the enclosing owner's parameter.
        for (var owner = openMethod.DeclaringType.DeclaringType; owner is not null; owner = owner.DeclaringType)
            AddArguments(owner.GetGenericArguments(), concreteTypeArguments);
        AddArguments(openMethod.GetGenericArguments(), concreteMethodArguments);
        _uniqueConcreteToOpen = BuildUniqueReverseMap(openMethod, concreteTypeArguments, concreteMethodArguments);
        _previous = s_current;
        s_current = this;

        void AddArguments(TypeInfo[] parameters, TypeInfo[] arguments)
        {
            for (var i = 0; i < parameters.Length && i < arguments.Length; i++)
                if (parameters[i].IsGenericParameter)
                    _openToConcrete[parameters[i]] = arguments[i];
        }
    }

    public static GenericSubstitutionScope Enter(MethodBase openMethod, MethodBase concreteMethod) => new(openMethod, concreteMethod);

    public void Dispose() => s_current = _previous;

    public TypeInfo ToConcrete(TypeInfo type)
    {
        if (type is null || !type.ContainsGenericParameters)
            return type;
        // RGCTX entries can instantiate another type using this caller's parameters.
        // Position alone cannot distinguish its !0 from an unrelated owner's !0.
        if (type.IsGenericParameter)
            return _openToConcrete.GetValueOrDefault(type, type);
        if (type.HasElementType)
        {
            var elem = ToConcrete(type.ElementType);
            if (elem.ContainsGenericParameters)
                return type;
            if (type.IsArray)
                return elem.MakeArrayType(type.GetArrayRank());
            if (type.IsByRef)
                return elem.MakeByRefType();
            if (type.IsPointer)
                return elem.MakePointerType();
            return type;
        }
        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            var args = type.GetGenericArguments();
            if (def.GetGenericArguments().Length != args.Length)
                return type;
            var concreteArgs = new TypeInfo[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                concreteArgs[i] = ToConcrete(args[i]);
                if (concreteArgs[i].ContainsGenericParameters)
                    return type;
            }
            return def.MakeGenericType(concreteArgs);
        }
        return type;
    }

    public TypeInfo LiftConcreteType(TypeInfo type)
    {
        if (type is null || type.ContainsGenericParameters || _uniqueConcreteToOpen.Count == 0)
            return type;
        if (_uniqueConcreteToOpen.TryGetValue(type, out var openParam))
            return openParam;
        if (type.IsArray)
        {
            var elem = LiftConcreteType(type.ElementType);
            return ReferenceEquals(elem, type.ElementType) ? type : elem.MakeArrayType(type.GetArrayRank());
        }
        if (type.IsByRef)
        {
            var elem = LiftConcreteType(type.ElementType);
            return ReferenceEquals(elem, type.ElementType) ? type : elem.MakeByRefType();
        }
        if (type.IsPointer)
        {
            var elem = LiftConcreteType(type.ElementType);
            return ReferenceEquals(elem, type.ElementType) ? type : elem.MakePointerType();
        }
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var args = type.GetGenericArguments();
            TypeInfo[] liftedArgs = null;
            for (var i = 0; i < args.Length; i++)
            {
                var lifted = LiftConcreteType(args[i]);
                if (!ReferenceEquals(lifted, args[i]))
                {
                    liftedArgs ??= (TypeInfo[])args.Clone();
                    liftedArgs[i] = lifted;
                }
            }
            return liftedArgs is null ? type : type.GetGenericTypeDefinition().MakeGenericType(liftedArgs);
        }
        return type;
    }

    public MethodBase LiftConcreteMethod(MethodBase method)
    {
        if (method is null || method.ContainsGenericParameters || _uniqueConcreteToOpen.Count == 0)
            return method;

        var liftedDeclaring = LiftConcreteType(method.DeclaringType);
        TypeInfo[] liftedMethodArgs = null;
        if (method.IsGenericMethod && !method.IsGenericMethodDefinition)
        {
            var mArgs = method.GetGenericArguments();
            for (var i = 0; i < mArgs.Length; i++)
            {
                var lifted = LiftConcreteType(mArgs[i]);
                if (!ReferenceEquals(lifted, mArgs[i]))
                {
                    liftedMethodArgs ??= (TypeInfo[])mArgs.Clone();
                    liftedMethodArgs[i] = lifted;
                }
            }
        }

        if (ReferenceEquals(liftedDeclaring, method.DeclaringType) && liftedMethodArgs is null)
            return method;

        var root = method.RootDefinition;
        MethodBase rebound = root is ConstructorInfo ctor
            ? liftedDeclaring.GetConstructorByDefinition(ctor)
            : liftedDeclaring.GetMethodByDefinition((MethodInfo)root);
        if (method.IsGenericMethod && !method.IsGenericMethodDefinition)
            rebound = rebound.MakeGenericMethod(liftedMethodArgs ?? method.GetGenericArguments());
        return rebound;
    }

    public static FieldInfo RebindFieldToOwner(FieldInfo field, TypeInfo ownerType)
    {
        if (field is null || ownerType is null)
            return field;
        var targetOwner = ownerType.IsByRef || ownerType.IsPointer ? ownerType.ElementType : ownerType;
        if (targetOwner is null)
            return field;
        var rootDef = field.RootDefinition;
        for (var cur = targetOwner; cur is not null; cur = cur.BaseType)
        {
            foreach (var candidate in cur.DeclaredFields)
            {
                if (ReferenceEquals(candidate.RootDefinition, rootDef))
                    return candidate;
            }
        }
        return field;
    }

    private static Dictionary<TypeInfo, TypeInfo> BuildUniqueReverseMap(
        MethodBase openMethod,
        TypeInfo[] concreteTypeArgs,
        TypeInfo[] concreteMethodArgs
    )
    {
        var openTypeParams = openMethod.DeclaringType.GetGenericArguments();
        var openMethodParams = openMethod.GetGenericArguments();
        var counts = new Dictionary<TypeInfo, int>();
        foreach (var t in concreteTypeArgs)
            counts[t] = counts.GetValueOrDefault(t) + 1;
        foreach (var t in concreteMethodArgs)
            counts[t] = counts.GetValueOrDefault(t) + 1;

        var fixedSignatureTypes = new HashSet<TypeInfo>();
        if (openMethod is MethodInfo mi && mi.ReturnType is { ContainsGenericParameters: false } ret)
            CollectFixedTypes(ret, fixedSignatureTypes);
        foreach (var p in openMethod.DeclaredParameters)
        {
            if (!p.ParameterType.ContainsGenericParameters)
                CollectFixedTypes(p.ParameterType, fixedSignatureTypes);
        }

        var map = new Dictionary<TypeInfo, TypeInfo>();
        for (var i = 0; i < openTypeParams.Length && i < concreteTypeArgs.Length; i++)
            TryAddMapping(concreteTypeArgs[i], openTypeParams[i]);
        for (var i = 0; i < openMethodParams.Length && i < concreteMethodArgs.Length; i++)
            TryAddMapping(concreteMethodArgs[i], openMethodParams[i]);
        return map;

        void TryAddMapping(TypeInfo concrete, TypeInfo openParam)
        {
            if (concrete is null || !openParam.IsGenericParameter)
                return;
            if (counts.GetValueOrDefault(concrete) != 1 || fixedSignatureTypes.Contains(concrete) || IsCommonAmbientType(concrete))
                return;
            map[concrete] = openParam;
        }
    }

    private static void CollectFixedTypes(TypeInfo type, HashSet<TypeInfo> sink)
    {
        if (type is null || !sink.Add(type))
            return;
        if (type.HasElementType)
            CollectFixedTypes(type.ElementType, sink);
        foreach (var arg in type.GetGenericArguments())
            CollectFixedTypes(arg, sink);
    }

    internal static bool IsFullySharedGenericPlaceholder(TypeInfo type) =>
        type
            is {
                HasElementType: false,
                Namespace: "Unity.IL2CPP.Metadata",
                BaseName: "__Il2CppFullySharedGenericType" or "__Il2CppFullySharedGenericStructType"
            };

    internal static bool ContainsFullySharedGenericPlaceholder(TypeInfo type)
    {
        if (type is null)
            return false;
        if (IsFullySharedGenericPlaceholder(type))
            return true;
        if (type.HasElementType && ContainsFullySharedGenericPlaceholder(type.ElementType))
            return true;
        if (type.IsGenericType)
        {
            foreach (var ga in type.GetGenericArguments())
            {
                if (ContainsFullySharedGenericPlaceholder(ga))
                    return true;
            }
        }
        return false;
    }

    private static bool IsCommonAmbientType(TypeInfo type) =>
        type.IsPrimitive
        || type.FullName
            is "System.Object"
                or "System.String"
                or "System.Type"
                or "System.Array"
                or "System.ValueType"
                or "System.Enum"
                or "System.Void";
}
