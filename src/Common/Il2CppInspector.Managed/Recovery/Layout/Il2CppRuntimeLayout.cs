using System.Collections.Concurrent;
using System.Collections.Immutable;
using Il2CppInspector.Cpp;
using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Model;
using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using Il2CppInspector.Next.Metadata;
using Il2CppInspector.Reflection;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Il2CppInspector.Managed.Recovery.Layout;

/// <summary>Identifies the metadata entity referenced by a binary metadata-usage slot.</summary>
public enum MetadataUsageKind
{
    TypeInfo,
    Il2CppType,
    Method,
    Field,
    FieldRva,
    StringLiteral,
}

/// <summary>Resolved reflection entity for a binary metadata-usage pointer address.</summary>
public sealed record ResolvedMetadataUsage(
    ulong VirtualAddress,
    MetadataUsageKind Kind,
    TypeInfo Type = null,
    MethodBase Method = null,
    FieldInfo Field = null,
    string StringValue = null
);

/// <summary>Identifies the runtime handle stored in an RGCTX slot.</summary>
public enum RgctxEntryKind
{
    Class,
    Type,
    Method,
}

/// <summary>Resolved generic context entry substituted with concrete enclosing type and method arguments.</summary>
public sealed record ResolvedRgctxEntry(RgctxEntryKind Kind, TypeInfo Type = null, MethodBase Method = null);

/// <summary>Provides binary-accurate IL2CPP runtime structure offsets, metadata usages, RGCTX slots and C++/CLR field layouts.</summary>
public sealed class Il2CppRuntimeLayout
{
    private readonly record struct ComputedTypeLayout(
        int ValueSize,
        int Alignment,
        ImmutableArray<(FieldInfo Field, long Offset)> InstanceFields,
        ImmutableArray<(FieldInfo Field, long Offset)> StaticFields,
        ImmutableArray<(FieldInfo Field, long Offset)> ThreadStaticFields
    );

    private readonly Il2CppInspector _package;
    private readonly CppCompilerType _compilerStyle;
    private readonly int _alignmentLimit;
    private readonly int _classVTableOffset;
    private readonly bool _vtableIsPointer;
    private readonly int _vtableSlotSize;
    private readonly bool _vtableSlotHasMethodInfo;
    private readonly Dictionary<ulong, MetadataUsage> _rawUsagesByAddress = [];
    private readonly ConcurrentDictionary<ulong, ResolvedMetadataUsage> _resolvedUsages = new();
    private readonly ConcurrentDictionary<ulong, ResolvedMetadataUsage> _runtimeTypeGlobals = new();
    private readonly ConcurrentDictionary<TypeInfo, ComputedTypeLayout> _typeLayouts = new();
    private readonly ConcurrentDictionary<TypeInfo, bool> _repeatedStorage = new();
    private readonly ConcurrentDictionary<TypeInfo, MethodBase[]> _vtableCache = new();
    private Dictionary<(string ModuleName, uint Token), ImmutableArray<Il2CppRgctxDefinition>> _rgctxByModuleToken;
    private readonly Lock _rgctxLock = new();
    private readonly ImmutableDictionary<string, int> _defaultClassOffsets;
    private readonly int _defaultsCorlibOffset;

    public TypeModel TypeModel { get; }
    public int PointerSize { get; }
    public int ObjectHeaderSize { get; }
    public int ArrayMaxLengthOffset { get; }
    public int ArrayHeaderSize { get; }
    public int ClassStaticFieldsOffset { get; }
    public int ClassRgctxDataOffset { get; }
    internal int ClassFieldsOffset { get; }
    internal int FieldRecordSize { get; }
    internal int ClassStackSlotSizeOffset { get; }
    internal int ClassValueTypeFlagOffset { get; }
    internal ulong ClassValueTypeFlagMask { get; }
    public int ClassCctorFinishedOffset { get; }
    public int ClassByvalArgOffset { get; }
    public int MethodKlassOffset { get; }
    internal int MethodCodeOffset { get; }
    internal int MethodVirtualCodeOffset { get; }
    internal int MethodInvokerOffset { get; }
    internal int MethodSlotOffset { get; }
    internal (int Depth, int Hierarchy) ClassHierarchyLayout { get; }
    public int MethodRgctxDataOffset { get; }
    public RuntimeHelperLayoutHints HelperHints { get; }
    internal (int Table, int Count, int EntrySize, int Interface, int Offset, int VTable, int VTableEntry) InterfaceDispatchLayout { get; }

    public TypeInfo SystemObjectType { get; }
    public TypeInfo SystemStringType { get; }
    public TypeInfo SystemTypeType { get; }
    public TypeInfo SystemVoidType { get; }
    public TypeInfo SystemBooleanType { get; }
    public TypeInfo SystemInt32Type { get; }
    public TypeInfo SystemInt64Type { get; }
    public TypeInfo SystemSingleType { get; }
    public TypeInfo SystemDoubleType { get; }
    public TypeInfo RuntimeTypeHandleType { get; }
    public TypeInfo RuntimeMethodHandleType { get; }
    public TypeInfo RuntimeFieldHandleType { get; }

    public Il2CppRuntimeLayout(TypeModel model, AppModel appModel = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (appModel is not null && !ReferenceEquals(appModel.TypeModel, model))
            throw new ArgumentException("The application model must belong to the supplied TypeModel.", nameof(appModel));

        TypeModel = model;
        _package = model.Package;
        var wordSizeBits = _package.BinaryImage.Bits;
        PointerSize = wordSizeBits / 8;
        _compilerStyle = CppCompiler.GuessFromImage(_package.BinaryImage);
        _alignmentLimit = _package.BinaryImage.Arch == "x86" && _compilerStyle == CppCompilerType.GCC ? 4 : 8;

        SystemObjectType = model.TypesByFullName.GetValueOrDefault("System.Object");
        SystemStringType = model.TypesByFullName.GetValueOrDefault("System.String");
        SystemTypeType = model.TypesByFullName.GetValueOrDefault("System.Type");
        SystemVoidType = model.TypesByFullName.GetValueOrDefault("System.Void");
        SystemBooleanType = model.TypesByFullName.GetValueOrDefault("System.Boolean");
        SystemInt32Type = model.TypesByFullName.GetValueOrDefault("System.Int32");
        SystemInt64Type = model.TypesByFullName.GetValueOrDefault("System.Int64");
        SystemSingleType = model.TypesByFullName.GetValueOrDefault("System.Single");
        SystemDoubleType = model.TypesByFullName.GetValueOrDefault("System.Double");
        RuntimeTypeHandleType = model.TypesByFullName.GetValueOrDefault("System.RuntimeTypeHandle");
        RuntimeMethodHandleType = model.TypesByFullName.GetValueOrDefault("System.RuntimeMethodHandle");
        RuntimeFieldHandleType = model.TypesByFullName.GetValueOrDefault("System.RuntimeFieldHandle");

        var cppTypes = appModel?.RuntimeCppTypes ?? BuildRuntimeCppTypes(_package, wordSizeBits, _alignmentLimit);
        var defaults = cppTypes.GetComplexType("Il2CppDefaults");
        _defaultsCorlibOffset = defaults?["corlib"]?.OffsetBytes ?? -1;
        var defaultFields = new Dictionary<string, string>
        {
            ["Object"] = "object_class",
            ["Boolean"] = "boolean_class",
            ["Byte"] = "byte_class",
            ["SByte"] = "sbyte_class",
            ["Char"] = "char_class",
            ["Int16"] = "int16_class",
            ["UInt16"] = "uint16_class",
            ["Int32"] = "int32_class",
            ["UInt32"] = "uint32_class",
            ["Int64"] = "int64_class",
            ["UInt64"] = "uint64_class",
            ["IntPtr"] = "int_class",
            ["UIntPtr"] = "uint_class",
            ["Single"] = "single_class",
            ["Double"] = "double_class",
            ["Void"] = "void_class",
            ["String"] = "string_class",
            ["Enum"] = "enum_class",
            ["Array"] = "array_class",
            ["Delegate"] = "delegate_class",
            ["MulticastDelegate"] = "multicastdelegate_class",
            ["Exception"] = "exception_class",
            ["Type"] = "systemtype_class",
            ["RuntimeType"] = "runtimetype_class",
            ["RuntimeTypeHandle"] = "typehandle_class",
            ["RuntimeFieldHandle"] = "fieldhandle_class",
            ["RuntimeMethodHandle"] = "methodhandle_class",
            ["ValueType"] = "value_type_class",
            ["DBNull"] = "dbnull_class",
            ["Attribute"] = "attribute_class",
            ["Version"] = "version",
            ["ArgumentException"] = "argument_exception_class",
            ["SystemException"] = "system_exception_class",
            ["TypedReference"] = "typed_reference_class",
        };
        _defaultClassOffsets = defaultFields
            .Where(kv => defaults?[kv.Value] is not null)
            .ToImmutableDictionary(static kv => "System." + kv.Key, kv => defaults[kv.Value].OffsetBytes);
        var objectStruct = cppTypes.GetComplexType("Il2CppObject");
        ObjectHeaderSize = objectStruct?.SizeBytes ?? (PointerSize * 2);

        var arrayStruct = cppTypes.GetComplexType("Il2CppArray") ?? cppTypes.GetComplexType("Il2CppArraySize");
        ArrayMaxLengthOffset = arrayStruct?["max_length"]?.OffsetBytes ?? (ObjectHeaderSize + PointerSize);
        var maxLengthSize = arrayStruct?["max_length"]?.Type.SizeBytes ?? PointerSize;
        ArrayHeaderSize = arrayStruct?["vector"]?.OffsetBytes ?? (ArrayMaxLengthOffset + maxLengthSize);

        var rawClass = cppTypes.GetComplexType("Il2CppClass");
        var mergedClass = BuildMergedIl2CppClassLayout(cppTypes, rawClass);
        var class0 = cppTypes.GetComplexType("Il2CppClass_0");
        var class1 = cppTypes.GetComplexType("Il2CppClass_1");
        var class1BaseOffset = mergedClass["_1"]?.OffsetBytes ?? 0;

        ClassStaticFieldsOffset = mergedClass["static_fields"]?.OffsetBytes ?? -1;
        ClassHierarchyLayout = (
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "typeHierarchyDepth"),
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "typeHierarchy")
        );
        ClassRgctxDataOffset = mergedClass["rgctx_data"]?.OffsetBytes ?? -1;
        _classVTableOffset = mergedClass["vtable"]?.OffsetBytes ?? -1;

        var rawVTableField = rawClass["vtable"];
        _vtableIsPointer = rawVTableField?.Type is CppPointerType;
        var slotIsMethodInfoPtr = rawVTableField?.Type is CppPointerType { ElementType: CppPointerType };
        if (_package.Metadata.HasGameAdapter)
        {
            _vtableSlotSize = _package.Metadata.GameAdapter.VTableSlotSize;
            _vtableSlotHasMethodInfo = false;
        }
        else if (slotIsMethodInfoPtr)
        {
            _vtableSlotSize = PointerSize;
            _vtableSlotHasMethodInfo = false;
        }
        else
        {
            _vtableSlotSize = PointerSize * 2;
            _vtableSlotHasMethodInfo = true;
        }

        var classInstanceSizeOffset = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "instance_size");
        var classElementSizeOffset = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "element_size");
        ClassByvalArgOffset = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "byval_arg");
        var cctorOff = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "cctor_finished_or_no_cctor");
        if (cctorOff < 0)
            cctorOff = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "cctor_finished");
        ClassCctorFinishedOffset = cctorOff;

        var methodStruct = cppTypes.GetComplexType("MethodInfo");
        MethodCodeOffset = methodStruct?["methodPointer"]?.OffsetBytes ?? -1;
        MethodVirtualCodeOffset = methodStruct?["virtualMethodPointer"]?.OffsetBytes ?? -1;
        MethodInvokerOffset = methodStruct?["invoker_method"]?.OffsetBytes ?? -1;
        MethodSlotOffset = methodStruct?["slot"]?.OffsetBytes ?? -1;
        MethodKlassOffset = methodStruct?["klass"]?.OffsetBytes ?? methodStruct?["declaring_type"]?.OffsetBytes ?? -1;
        MethodRgctxDataOffset = methodStruct?.Flattened["rgctx_data"]?.OffsetBytes ?? -1;

        var fieldStruct = cppTypes.GetComplexType("FieldInfo");
        ClassFieldsOffset = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "fields");
        FieldRecordSize = fieldStruct?.SizeBytes ?? -1;
        ClassStackSlotSizeOffset = ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "stack_slot_size");
        var valueTypeFlag = cppTypes.GetComplexType("Il2CppType")?["valuetype"];
        ClassValueTypeFlagOffset = valueTypeFlag is { BitfieldSize: 1 } ? ClassByvalArgOffset + valueTypeFlag.OffsetBytes : -1;
        ClassValueTypeFlagMask = valueTypeFlag is { BitfieldSize: 1 } ? 1UL << valueTypeFlag.BitfieldLSB : 0;
        var interfacePair = cppTypes.GetComplexType("Il2CppRuntimeInterfaceOffsetPair");
        InterfaceDispatchLayout = (
            mergedClass["interfaceOffsets"]?.OffsetBytes ?? -1,
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "interface_offsets_count"),
            interfacePair?.SizeBytes ?? -1,
            interfacePair?["interfaceType"]?.OffsetBytes ?? -1,
            interfacePair?["offset"]?.OffsetBytes ?? -1,
            !_vtableIsPointer && _vtableSlotHasMethodInfo ? _classVTableOffset : -1,
            _vtableSlotSize
        );
        var fieldParentOffset = fieldStruct?["parent"]?.OffsetBytes ?? (PointerSize * 2);
        var fieldOffsetOffset = fieldStruct?["offset"]?.OffsetBytes ?? (PointerSize * 3);

        HelperHints = new(
            ObjectHeaderSize,
            ArrayHeaderSize,
            classInstanceSizeOffset,
            classElementSizeOffset,
            ClassStaticFieldsOffset,
            ClassCctorFinishedOffset,
            ClassByvalArgOffset,
            fieldParentOffset,
            fieldOffsetOffset,
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "initializationExceptionGCHandle"),
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "initialized_and_no_error"),
            class1?["initialized_and_no_error"] is { BitfieldSize: 1 } initializedFlag ? 1UL << initializedFlag.BitfieldLSB : 0,
            MethodRgctxDataOffset,
            methodStruct?.Flattened["genericMethod"]?.OffsetBytes ?? -1,
            methodStruct?["token"]?.OffsetBytes ?? -1,
            MethodKlassOffset,
            cppTypes.GetComplexType("Il2CppGenericMethod")?["methodDefinition"]?.OffsetBytes ?? -1,
            cppTypes.GetComplexType("Il2CppGenericMethod")?["context"]?.OffsetBytes ?? -1,
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "image"),
            cppTypes.GetComplexType("Il2CppReflectionType")?["type"]?.OffsetBytes ?? -1,
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "element_class"),
            ResolveClassFieldOffset(mergedClass, class0, class1, class1BaseOffset, "thread_static_fields_offset"),
            methodStruct?["flags"]?.OffsetBytes ?? -1,
            methodStruct?["parameters_count"]?.OffsetBytes ?? -1,
            methodStruct?["is_inflated"]?.OffsetBytes ?? -1,
            methodStruct?["is_inflated"] is { BitfieldSize: 1 } inflated ? 1UL << inflated.BitfieldLSB : 0,
            cppTypes.GetComplexType("Il2CppGenericContext")?["class_inst"]?.OffsetBytes ?? -1,
            cppTypes.GetComplexType("Il2CppGenericContext")?["method_inst"]?.OffsetBytes ?? -1
        );

        foreach (var usage in _package.MetadataUsages ?? [])
        {
            if (usage.VirtualAddress != 0)
                _rawUsagesByAddress.TryAdd(usage.VirtualAddress, usage);
        }
    }

    internal void ResolveRuntimeTypeGlobals(IManagedFrontend frontend)
    {
        foreach (var (address, type) in frontend.FindRuntimeTypeGlobals(_defaultClassOffsets, _defaultsCorlibOffset))
            _runtimeTypeGlobals.TryAdd(address, new(address, MetadataUsageKind.TypeInfo, type));
    }

    private static CppTypeCollection BuildRuntimeCppTypes(Il2CppInspector package, int wordSize, int alignmentLimit)
    {
        var headers = package.Metadata.HasGameAdapter
            ? package.Metadata.GamePlugin.GetHeaders()
            : UnityHeaders.GuessHeadersForBinary(package.Binary).Last();
        var windowsAbi = package.BinaryImage.Format.StartsWith("PE", StringComparison.Ordinal);
        var cppTypes = new CppTypeCollection(wordSize, alignmentLimit, windowsAbi ? 32 : wordSize);
        cppTypes.SetGroup("il2cpp");
        cppTypes.AddFromDeclarationText(headers.GetTypeHeaderText(wordSize));
        cppTypes.SetGroup("");
        return cppTypes;
    }

    // Mirrors CppDeclarationGenerator.GenerateTypeStruct so 32-bit targets use Il2CppClass_1's IS_32BIT cctor_thread width.
    private static CppComplexType BuildMergedIl2CppClassLayout(CppTypeCollection cppTypes, CppComplexType rawClass)
    {
        if (cppTypes.GetComplexType("Il2CppClass_0") is null || cppTypes.GetComplexType("Il2CppClass_1") is null)
            return rawClass;

        var merged = new CppComplexType(ComplexValueType.Struct) { Name = "__MergedIl2CppClass" };
        cppTypes.AddField(merged, "_0", "Il2CppClass_0");
        if (rawClass["vtable"]?.Type is CppPointerType)
        {
            cppTypes.AddField(merged, "vtable", "void *");
            cppTypes.AddField(merged, "interfaceOffsets", "Il2CppRuntimeInterfaceOffsetPair *");
            cppTypes.AddField(merged, "static_fields", "void *");
            cppTypes.AddField(merged, "rgctx_data", "Il2CppRGCTXData *", true);
            cppTypes.AddField(merged, "_1", "Il2CppClass_1");
        }
        else
        {
            if (rawClass["interfaces"] is not null)
                cppTypes.AddField(merged, "interfaces", "Il2CppRuntimeInterfaceData *");
            else
                cppTypes.AddField(merged, "interfaceOffsets", "Il2CppRuntimeInterfaceOffsetPair *");
            cppTypes.AddField(merged, "static_fields", "void *");
            cppTypes.AddField(merged, "rgctx_data", "Il2CppRGCTXData *", true);
            cppTypes.AddField(merged, "_1", "Il2CppClass_1");
            var vtableElem = cppTypes.Types.ContainsKey("VirtualInvokeData") ? "VirtualInvokeData" : "void *";
            merged.AddField("vtable", cppTypes.GetType(vtableElem).AsArray(0));
        }
        return merged;
    }

    private static int ResolveClassFieldOffset(
        CppComplexType mergedClass,
        CppComplexType class0,
        CppComplexType class1,
        int class1BaseOffset,
        string fieldName
    )
    {
        if (mergedClass[fieldName] is { } direct)
            return direct.OffsetBytes;
        if (class0?[fieldName] is { } f0)
            return f0.OffsetBytes;
        if (class1?[fieldName] is { } f1)
            return class1BaseOffset + f1.OffsetBytes;
        return -1;
    }

    /// <summary>Resolves a metadata-usage global pointer slot at <paramref name="virtualAddress"/>.</summary>
    public bool TryGetMetadataUsage(ulong virtualAddress, out ResolvedMetadataUsage resolved)
    {
        // Il2CppDefaults entries are fixed runtime classes, not substitutions from
        // the compiled instantiation currently supplying an open generic body.
        if (_runtimeTypeGlobals.TryGetValue(virtualAddress, out resolved))
            return true;
        if (!_resolvedUsages.TryGetValue(virtualAddress, out resolved))
        {
            if (!_rawUsagesByAddress.TryGetValue(virtualAddress, out var raw))
            {
                resolved = null;
                return false;
            }
            resolved = _resolvedUsages.GetOrAdd(virtualAddress, _ => MaterializeUsage(raw));
        }

        if (resolved is null)
            return false;

        if (GenericSubstitutionScope.Current is { } subst)
            resolved = LiftMetadataUsage(resolved, subst);
        return true;
    }

    private static ResolvedMetadataUsage LiftMetadataUsage(ResolvedMetadataUsage usage, GenericSubstitutionScope subst)
    {
        switch (usage.Kind)
        {
            case MetadataUsageKind.TypeInfo:
            case MetadataUsageKind.Il2CppType:
                var liftedType = subst.LiftConcreteType(usage.Type);
                return ReferenceEquals(liftedType, usage.Type) ? usage : usage with { Type = liftedType };

            case MetadataUsageKind.Method:
                var liftedMethod = subst.LiftConcreteMethod(usage.Method);
                return ReferenceEquals(liftedMethod, usage.Method) ? usage : usage with { Type = liftedMethod.DeclaringType, Method = liftedMethod };

            case MetadataUsageKind.Field:
            case MetadataUsageKind.FieldRva:
                var liftedOwner = subst.LiftConcreteType(usage.Type);
                return ReferenceEquals(liftedOwner, usage.Type)
                    ? usage
                    : usage with
                    {
                        Type = liftedOwner,
                        Field = GenericSubstitutionScope.RebindFieldToOwner(usage.Field, liftedOwner),
                    };

            default:
                return usage;
        }
    }

    private ResolvedMetadataUsage MaterializeUsage(MetadataUsage usage)
    {
        switch (usage.Type)
        {
            case MetadataUsageType.TypeInfo:
                var classType = TypeModel.GetMetadataUsageType(usage);
                return classType is null ? null : new(usage.VirtualAddress, MetadataUsageKind.TypeInfo, Type: classType);
            case MetadataUsageType.Type:
                var il2cppType = TypeModel.GetMetadataUsageType(usage);
                return il2cppType is null ? null : new(usage.VirtualAddress, MetadataUsageKind.Il2CppType, Type: il2cppType);
            case MetadataUsageType.MethodDef:
            case MetadataUsageType.MethodRef:
                MethodBase method;
                lock (TypeModel)
                    method = TypeModel.GetMetadataUsageMethod(usage);
                return method is null ? null : new(usage.VirtualAddress, MetadataUsageKind.Method, Type: method.DeclaringType, Method: method);
            case MetadataUsageType.FieldInfo:
            case MetadataUsageType.FieldRva:
                var fieldType = TypeModel.GetMetadataUsageType(usage);
                if (fieldType is null)
                    return null;
                var fieldRef = _package.FieldRefs[usage.SourceIndex];
                var def = fieldType.Definition.IsValid ? fieldType.Definition : fieldType.GetGenericTypeDefinition().Definition;
                var field = fieldType.DeclaredFields.FirstOrDefault(f => f.Index == def.FieldIndex + fieldRef.FieldIndex);
                if (field is null)
                    return null;
                var kind = usage.Type == MetadataUsageType.FieldInfo ? MetadataUsageKind.Field : MetadataUsageKind.FieldRva;
                return new(usage.VirtualAddress, kind, Type: fieldType, Field: field);
            case MetadataUsageType.StringLiteral:
                return new(
                    usage.VirtualAddress,
                    MetadataUsageKind.StringLiteral,
                    Type: SystemStringType,
                    StringValue: _package.StringLiterals[usage.SourceIndex]
                );
            default:
                return null;
        }
    }

    /// <summary>Resolves an entry in <c>klass-&gt;rgctx_data</c> or <c>method-&gt;rgctx_data</c> substituted with concrete generic arguments.</summary>
    public bool TryResolveRgctx(TypeInfo contextType, MethodBase contextMethod, int rgctxIndex, out ResolvedRgctxEntry entry)
    {
        entry = null;
        if (rgctxIndex < 0)
            return false;

        string moduleName;
        uint token;
        if (contextMethod is not null)
        {
            var root = contextMethod.RootDefinition;
            if (!root.Definition.IsValid)
                return false;
            moduleName = _package.Strings[root.DeclaringType.Assembly.ImageDefinition.NameIndex];
            token = root.Definition.Token;
        }
        else if (contextType is not null)
        {
            var typeDef = contextType.IsGenericType ? contextType.GetGenericTypeDefinition() : contextType;
            if (!typeDef.Definition.IsValid)
                return false;
            moduleName = _package.Strings[typeDef.Assembly.ImageDefinition.NameIndex];
            token = typeDef.Definition.Token;
        }
        else
        {
            return false;
        }

        var map = EnsureRgctxTable();
        if (!map.TryGetValue((moduleName, token), out var definitions) || rgctxIndex >= definitions.Length)
            return false;

        var def = definitions[rgctxIndex];
        var typeArgs = (contextMethod?.DeclaringType ?? contextType)?.GetGenericArguments() ?? [];
        var methodArgs = contextMethod?.GetGenericArguments() ?? [];

        switch (def.Type)
        {
            case Il2CppRgctxDataType.IL2CPP_RGCTX_DATA_TYPE:
            case Il2CppRgctxDataType.IL2CPP_RGCTX_DATA_CLASS:
            case Il2CppRgctxDataType.IL2CPP_RGCTX_DATA_ARRAY:
                var typeIndex = ReadRgctxIndex(def);
                if ((uint)typeIndex >= (uint)TypeModel.TypesByReferenceIndex.Length)
                    return false;
                var resolvedType = TypeModel.TypesByReferenceIndex[typeIndex]?.SubstituteGenericArguments(typeArgs, methodArgs);
                if (resolvedType is null)
                    return false;
                var kind = def.Type == Il2CppRgctxDataType.IL2CPP_RGCTX_DATA_TYPE ? RgctxEntryKind.Type : RgctxEntryKind.Class;
                entry = new(kind, Type: resolvedType);
                return true;

            case Il2CppRgctxDataType.IL2CPP_RGCTX_DATA_METHOD:
                var specIndex = ReadRgctxIndex(def);
                if ((uint)specIndex >= (uint)_package.MethodSpecs.Length)
                    return false;
                MethodBase specMethod;
                lock (TypeModel)
                    specMethod = TypeModel.GetGenericMethod(_package.MethodSpecs[specIndex]);
                var instantiated = SubstituteMethodGenericArguments(specMethod, typeArgs, methodArgs);
                if (instantiated is null)
                    return false;
                entry = new(RgctxEntryKind.Method, Type: instantiated.DeclaringType, Method: instantiated);
                return true;

            case Il2CppRgctxDataType.IL2CPP_RGCTX_DATA_CONSTRAINED when _package.Version < MetadataVersions.V1080:
                var constrained = ReadRgctxConstrained(def);
                var decoded = Il2CppMetadataUsage.FromValue(_package.Version, constrained.EncodedMethodIndex.EncodedValue);
                MethodBase baseMethod = null;
                if (decoded.Type == Il2CppMetadataUsageType.MethodDef && decoded.Index < _package.Methods.Length)
                {
                    baseMethod = TypeModel.MethodsByDefinitionIndex[decoded.Index];
                }
                else if (decoded.Type == Il2CppMetadataUsageType.MethodRef && decoded.Index < _package.MethodSpecs.Length)
                {
                    lock (TypeModel)
                        baseMethod = TypeModel.GetGenericMethod(_package.MethodSpecs[(int)decoded.Index]);
                }
                var constrainedMethod = SubstituteMethodGenericArguments(baseMethod, typeArgs, methodArgs);
                if (constrainedMethod is null)
                    return false;
                TypeInfo constrainedType = null;
                if ((uint)constrained.TypeIndex < (uint)TypeModel.TypesByReferenceIndex.Length)
                    constrainedType = TypeModel.TypesByReferenceIndex[constrained.TypeIndex]?.SubstituteGenericArguments(typeArgs, methodArgs);
                entry = new(RgctxEntryKind.Method, Type: constrainedType ?? constrainedMethod.DeclaringType, Method: constrainedMethod);
                return true;

            default:
                return false;
        }
    }

    private Il2CppRgctxConstrainedData ReadRgctxConstrained(Il2CppRgctxDefinition def)
    {
        lock (_package.BinaryImage)
        {
            var saved = _package.BinaryImage.Position;
            try
            {
                return _package.BinaryImage.ReadMappedVersionedObject<Il2CppRgctxConstrainedData>(def.Constrained);
            }
            finally
            {
                _package.BinaryImage.Position = saved;
            }
        }
    }

    private int ReadRgctxIndex(Il2CppRgctxDefinition def)
    {
        if (_package.Version < MetadataVersions.V272 || _package.Version >= MetadataVersions.V1080)
            return (int)def.Data.PointerValue;
        lock (_package.BinaryImage)
        {
            var saved = _package.BinaryImage.Position;
            try
            {
                return _package.BinaryImage.ReadMappedVersionedObject<Il2CppRgctxDefinitionData>(def.Definition).Value;
            }
            finally
            {
                _package.BinaryImage.Position = saved;
            }
        }
    }

    private static MethodBase SubstituteMethodGenericArguments(MethodBase method, TypeInfo[] typeArgs, TypeInfo[] methodArgs)
    {
        if (method is null)
            return null;
        if (!method.ContainsGenericParameters)
            return method;

        var declaring = method.DeclaringType.SubstituteGenericArguments(typeArgs, methodArgs);
        MethodBase rebound = method is ConstructorInfo ctor
            ? declaring.GetConstructorByDefinition((ConstructorInfo)ctor.RootDefinition)
            : declaring.GetMethodByDefinition((MethodInfo)method.RootDefinition);
        if (method.IsGenericMethod)
        {
            var args = method.GetGenericArguments().Select(a => a.SubstituteGenericArguments(typeArgs, methodArgs)).ToArray();
            rebound = rebound.MakeGenericMethod(args);
        }
        return rebound;
    }

    private Dictionary<(string ModuleName, uint Token), ImmutableArray<Il2CppRgctxDefinition>> EnsureRgctxTable()
    {
        if (_rgctxByModuleToken is not null)
            return _rgctxByModuleToken;
        lock (_rgctxLock)
        {
            if (_rgctxByModuleToken is not null)
                return _rgctxByModuleToken;

            var table = new Dictionary<(string ModuleName, uint Token), ImmutableArray<Il2CppRgctxDefinition>>();
            if (_package.Version >= MetadataVersions.V242 && _package.Version < MetadataVersions.V1080 && _package.Modules is not null)
            {
                lock (_package.BinaryImage)
                {
                    var saved = _package.BinaryImage.Position;
                    try
                    {
                        foreach (var (moduleName, module) in _package.Modules)
                        {
                            if (module.RgctxRangesCount == 0 || module.RgctxsCount == 0 || module.RgctxRanges == 0 || module.Rgctxs == 0)
                                continue;
                            if (!_package.BinaryImage.TryMapVATR(module.RgctxRanges, out _) || !_package.BinaryImage.TryMapVATR(module.Rgctxs, out _))
                                continue;
                            var ranges = _package.BinaryImage.ReadMappedVersionedObjectArray<Il2CppTokenRangePair>(
                                module.RgctxRanges,
                                (int)module.RgctxRangesCount
                            );
                            var defs = _package.BinaryImage.ReadMappedVersionedObjectArray<Il2CppRgctxDefinition>(
                                module.Rgctxs,
                                (int)module.RgctxsCount
                            );
                            foreach (var pair in ranges)
                            {
                                if (pair.Range.Start >= 0 && pair.Range.Length > 0 && pair.Range.Start + pair.Range.Length <= defs.Length)
                                    table.TryAdd((moduleName, pair.Token), [.. defs.Skip(pair.Range.Start).Take(pair.Range.Length)]);
                            }
                        }
                    }
                    finally
                    {
                        _package.BinaryImage.Position = saved;
                    }
                }
            }
            _rgctxByModuleToken = table;
            return table;
        }
    }

    /// <summary>Resolves an inline vtable byte offset on <c>Il2CppClass</c> into a virtual slot index and method target.</summary>
    public bool TryResolveVirtualSlot(
        TypeInfo receiverType,
        int classByteOffset,
        out int slotIndex,
        out bool isMethodInfoField,
        out MethodBase targetMethod
    )
    {
        slotIndex = -1;
        isMethodInfoField = false;
        targetMethod = null;

        if (receiverType is null || _vtableIsPointer || _classVTableOffset < 0 || _vtableSlotSize <= 0)
            return false;

        var offsetInVTable = classByteOffset - _classVTableOffset;
        if (offsetInVTable < 0)
            return false;

        var remainder = offsetInVTable % _vtableSlotSize;
        if (remainder == 0)
            isMethodInfoField = false;
        else if (_vtableSlotHasMethodInfo && remainder == PointerSize)
            isMethodInfoField = true;
        else
            return false;

        slotIndex = offsetInVTable / _vtableSlotSize;
        targetMethod = ResolveVirtualMethodBySlot(receiverType, slotIndex);
        return targetMethod is not null;
    }

    /// <summary>Resolves a virtual slot index on <paramref name="receiverType"/>, including abstract slots.</summary>
    public MethodBase ResolveVirtualMethodBySlot(TypeInfo receiverType, int slotIndex)
    {
        if (receiverType is null || slotIndex < 0)
            return null;

        if (receiverType.ContainsGenericParameters && GenericSubstitutionScope.Current is { } subst)
        {
            var concreteReceiver = subst.ToConcrete(receiverType);
            var concreteTarget = ResolveVirtualMethodBySlot(concreteReceiver, slotIndex);
            if (concreteTarget is null)
                return null;
            if (!receiverType.IsGenericParameter)
            {
                var root = concreteTarget.RootDefinition;
                for (var cur = receiverType; cur is not null; cur = cur.BaseType)
                {
                    foreach (var m in cur.DeclaredMethods)
                    {
                        if (ReferenceEquals(m.RootDefinition, root))
                            return m;
                    }
                }
            }
            return concreteTarget;
        }

        var vtable = _vtableCache.GetOrAdd(
            receiverType,
            t =>
            {
                lock (TypeModel)
                    return t.GetVTable();
            }
        );
        if (slotIndex < vtable.Length && vtable[slotIndex] is { } concrete)
            return concrete;

        for (var cur = receiverType; cur is not null; cur = cur.BaseType)
        {
            foreach (var method in cur.DeclaredMethods)
            {
                if (method.IsVirtual && method.RootDefinition.Definition.IsValid && method.RootDefinition.Definition.Slot == slotIndex)
                    return method;
            }
        }
        return null;
    }

    /// <summary>Resolves an interface slot index on <paramref name="interfaceType"/> to its declared interface method.</summary>
    public bool TryResolveInterfaceSlot(TypeInfo interfaceType, int slotIndex, out MethodBase targetMethod)
    {
        targetMethod = null;
        if (interfaceType is null || !interfaceType.IsInterface || slotIndex < 0)
            return false;

        foreach (var method in interfaceType.DeclaredMethods)
        {
            if (method.RootDefinition.Definition.IsValid && method.RootDefinition.Definition.Slot == slotIndex)
            {
                targetMethod = method;
                return true;
            }
        }
        if (slotIndex < interfaceType.DeclaredMethods.Count)
        {
            targetMethod = interfaceType.DeclaredMethods[slotIndex];
            return true;
        }
        return false;
    }

    /// <summary>Checks whether <paramref name="type"/> is a concrete delegate class and returns its <c>Invoke</c> method.</summary>
    public static bool TryResolveDelegateInvoke(TypeInfo type, out MethodInfo invokeMethod)
    {
        invokeMethod = null;
        if (type is null || type.IsAbstract)
            return false;
        var isDelegate = false;
        for (var cur = type.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (cur.FullName is "System.MulticastDelegate" or "System.Delegate")
            {
                isDelegate = true;
                break;
            }
        }
        if (!isDelegate)
            return false;
        invokeMethod = type.DeclaredMethods.FirstOrDefault(static m => m.Name == "Invoke");
        return invokeMethod is not null;
    }

    /// <summary>Returns the in-memory storage width in bytes of a managed type when stored in a field, local or array element.</summary>
    public int GetValueStorageSize(TypeInfo type)
    {
        if (type is null)
            return 0;
        if (type.ContainsGenericParameters)
        {
            if (GenericSubstitutionScope.Current is { } subst)
            {
                var concrete = subst.ToConcrete(type);
                if (!concrete.ContainsGenericParameters)
                    return GetValueStorageSize(concrete);
            }
            return 0;
        }
        if (type.IsByRef || type.IsPointer || !type.IsValueType)
            return PointerSize;
        if (type.IsEnum)
            return GetValueStorageSize(type.GetEnumUnderlyingType());

        return type.FullName switch
        {
            "System.Boolean" or "System.SByte" or "System.Byte" => 1,
            "System.Char" or "System.Int16" or "System.UInt16" => 2,
            "System.Int32" or "System.UInt32" or "System.Single" => 4,
            "System.Int64" or "System.UInt64" or "System.Double" => 8,
            "System.IntPtr" or "System.UIntPtr" => PointerSize,
            _ => GetOrComputeLayout(type).ValueSize,
        };
    }

    /// <summary>Returns the element byte stride of a single-dimensional array of <paramref name="elementType"/>.</summary>
    public int GetArrayElementStride(TypeInfo elementType) => GetValueStorageSize(elementType);

    internal int GetInstanceStorageSize(TypeInfo type)
    {
        if (type.ContainsGenericParameters && GenericSubstitutionScope.Current is { } substitution)
            type = substitution.ToConcrete(type);
        return type.ContainsGenericParameters ? 0 : GetOrComputeLayout(type).ValueSize;
    }

    private bool HasRepeatedStorage(TypeInfo type) =>
        _repeatedStorage.GetOrAdd(
            type,
            static t =>
                t.IsValueType
                && t.Definition.IsValid
                && (t.HasInlineArray || t.GetCustomAttributes("System.Runtime.CompilerServices.UnsafeValueTypeAttribute").Length != 0)
        );

    internal bool TryResolveFixedBufferElement(
        TypeInfo container,
        bool isStatic,
        bool valueAddress,
        long offset,
        int width,
        out ImmutableArray<FieldInfo> chain,
        out long elementOffset,
        bool threadStatic = false
    )
    {
        chain = [];
        elementOffset = 0;
        if (container is null || container.ContainsGenericParameters || width <= 0)
            return false;
        if (!isStatic && container.IsValueType && !valueAddress)
            offset -= ObjectHeaderSize;
        var prefix = ImmutableArray.CreateBuilder<FieldInfo>();
        long remainingOffset = 0;
        var found = Find(container, isStatic, offset, 0);
        chain = found ? prefix.ToImmutable() : [];
        elementOffset = found ? remainingOffset : 0;
        return found;

        bool Find(TypeInfo type, bool staticFields, long at, int depth)
        {
            if (depth > 8 || at < 0 || IsExplicitLayout(type))
                return false;
            var computed = GetOrComputeLayout(type);
            var fields =
                !staticFields ? computed.InstanceFields
                : threadStatic ? computed.ThreadStaticFields
                : computed.StaticFields;
            if (!staticFields && HasRepeatedStorage(type))
            {
                if (
                    fields is not [(var field, 0)]
                    || !field.FieldType.IsPrimitive
                    || IsStructAggregate(field.FieldType)
                    || field.FieldType.FullName is "System.IntPtr" or "System.UIntPtr"
                    || at > GetValueStorageSize(type) - width
                )
                    return false;
                prefix.Add(field);
                remainingOffset = at;
                return true;
            }
            foreach (var (field, fieldOffset) in fields)
            {
                if (!IsStructAggregate(field.FieldType) || at < fieldOffset || at - fieldOffset > GetValueStorageSize(field.FieldType) - width)
                    continue;
                prefix.Add(field);
                if (Find(field.FieldType, false, at - fieldOffset, depth + 1))
                    return true;
                prefix.RemoveAt(prefix.Count - 1);
            }
            return false;
        }
    }

    /// <summary>Returns whether <paramref name="type"/> is a non-primitive, non-enum struct aggregate.</summary>
    public static bool IsStructAggregate(TypeInfo type) =>
        type is not null
        && type.IsValueType
        && !type.IsEnum
        && type.FullName
            is not (
                "System.Boolean"
                or "System.Char"
                or "System.SByte"
                or "System.Byte"
                or "System.Int16"
                or "System.UInt16"
                or "System.Int32"
                or "System.UInt32"
                or "System.Int64"
                or "System.UInt64"
                or "System.Single"
                or "System.Double"
                or "System.IntPtr"
                or "System.UIntPtr"
            );

    /// <summary>Resolves a byte offset on an instance or <c>byref</c> receiver into a field chain, traversing nested structs.</summary>
    public bool TryResolveInstanceFieldChain(
        TypeInfo receiverType,
        bool receiverIsValueAddress,
        long byteOffset,
        int? accessByteWidth,
        TypeInfo expectedFieldType,
        out ImmutableArray<FieldInfo> chain
    )
    {
        chain = [];
        if (receiverType is null || receiverType.IsArray || receiverType.IsInterface)
            return false;

        var targetType = receiverType.IsByRef || receiverType.IsPointer ? receiverType.ElementType : receiverType;
        if (targetType is { IsGenericParameter: true } && !receiverIsValueAddress)
        {
            // Only a declared class constraint fixes the location of inherited
            // instance fields for every permitted instantiation of the parameter.
            targetType = targetType
                .GetGenericParameterConstraints()
                .FirstOrDefault(static c =>
                    !c.IsInterface
                    && !c.IsGenericParameter
                    && !c.IsValueType
                    && c.FullName is not ("System.Object" or "System.ValueType" or "System.Enum")
                );
        }
        if (targetType is null || targetType.IsGenericParameter)
            return false;

        if (targetType.ContainsGenericParameters)
        {
            if (GenericSubstitutionScope.Current is not { } subst)
                return false;
            var concreteTarget = subst.ToConcrete(targetType);
            if (concreteTarget.ContainsGenericParameters)
                return false;
            var concreteExpected = expectedFieldType is not null ? subst.ToConcrete(expectedFieldType) : null;
            if (concreteExpected is { ContainsGenericParameters: true })
                concreteExpected = null;
            if (
                !TryResolveInstanceFieldChain(
                    concreteTarget,
                    receiverIsValueAddress,
                    byteOffset,
                    accessByteWidth,
                    concreteExpected,
                    out var concreteChain
                )
            )
                return false;
            chain = RebindFieldChain(concreteChain, targetType, accessByteWidth);
            return !chain.IsEmpty;
        }

        // Reference-type field offsets include ObjectHeaderSize; value-type field offsets are 0-based.
        var effectiveOffset = targetType.IsValueType && !receiverIsValueAddress ? byteOffset - ObjectHeaderSize : byteOffset;
        if (effectiveOffset < 0)
            return false;

        var builder = ImmutableArray.CreateBuilder<FieldInfo>();
        if (!TraverseFields(GetOrComputeLayout(targetType).InstanceFields, effectiveOffset, accessByteWidth, expectedFieldType, builder, depth: 0))
            return false;

        chain = builder.ToImmutable();
        return !chain.IsEmpty;
    }

    /// <summary>Resolves a byte offset within <c>klass-&gt;static_fields</c> or thread-static storage into a static field and optional nested struct subfield chain.</summary>
    public bool TryResolveStaticFieldChain(
        TypeInfo declaringType,
        long byteOffset,
        int? accessByteWidth,
        TypeInfo expectedFieldType,
        out ImmutableArray<FieldInfo> chain,
        bool isThreadStatic = false
    )
    {
        chain = [];
        if (declaringType is null || declaringType.IsGenericParameter || byteOffset < 0)
            return false;

        if (declaringType.ContainsGenericParameters)
        {
            if (GenericSubstitutionScope.Current is not { } subst)
                return false;
            var concreteDeclaring = subst.ToConcrete(declaringType);
            if (concreteDeclaring.ContainsGenericParameters)
                return false;
            var concreteExpected = expectedFieldType is not null ? subst.ToConcrete(expectedFieldType) : null;
            if (concreteExpected is { ContainsGenericParameters: true })
                concreteExpected = null;
            if (!TryResolveStaticFieldChain(concreteDeclaring, byteOffset, accessByteWidth, concreteExpected, out var concreteChain, isThreadStatic))
                return false;
            chain = RebindFieldChain(concreteChain, declaringType, accessByteWidth);
            return !chain.IsEmpty;
        }

        var layoutInfo = GetOrComputeLayout(declaringType);
        var fields = isThreadStatic ? layoutInfo.ThreadStaticFields : layoutInfo.StaticFields;
        var builder = ImmutableArray.CreateBuilder<FieldInfo>();
        if (!TraverseFields(fields, byteOffset, accessByteWidth, expectedFieldType, builder, depth: 0))
            return false;

        chain = builder.ToImmutable();
        return !chain.IsEmpty;
    }

    private ImmutableArray<FieldInfo> RebindFieldChain(ImmutableArray<FieldInfo> concreteChain, TypeInfo openRootOwner, int? accessByteWidth = null)
    {
        var builder = ImmutableArray.CreateBuilder<FieldInfo>(concreteChain.Length);
        var currentOwner = openRootOwner;
        foreach (var cf in concreteChain)
        {
            var rebound = GenericSubstitutionScope.RebindFieldToOwner(cf, currentOwner);
            builder.Add(rebound);
            currentOwner = rebound.FieldType;
            if (currentOwner.IsGenericParameter && builder.Count < concreteChain.Length)
            {
                // A specialization's interior field is not a member of !0/!!0.
                // Only a transfer of the whole parameter can stop at the generic field.
                return accessByteWidth == GetValueStorageSize(cf.FieldType) ? builder.ToImmutable() : [];
            }
        }
        return builder.MoveToImmutable();
    }

    private bool TraverseFields(
        ImmutableArray<(FieldInfo Field, long Offset)> fields,
        long targetOffset,
        int? accessByteWidth,
        TypeInfo expectedFieldType,
        ImmutableArray<FieldInfo>.Builder chain,
        int depth
    )
    {
        if (depth > 8)
            return false;

        foreach (var (field, fieldOffset) in fields)
        {
            var fieldType = field.FieldType;
            var fieldSize = GetValueStorageSize(fieldType);
            if (fieldSize <= 0)
                continue;

            if (targetOffset < fieldOffset || targetOffset >= fieldOffset + fieldSize)
                continue;

            var innerOffset = targetOffset - fieldOffset;
            if (innerOffset == 0)
            {
                if (expectedFieldType is not null && TypesMatch(fieldType, expectedFieldType))
                {
                    chain.Add(field);
                    return true;
                }

                // For unconstrained interior addresses (&x.StructField), stop at the outermost matching field.
                if (!accessByteWidth.HasValue && expectedFieldType is null)
                {
                    chain.Add(field);
                    return true;
                }

                // For scalar/reference loads and stores, prefer drilling into nested structs at offset 0 until reaching the leaf scalar.
                if (IsStructAggregate(fieldType))
                {
                    chain.Add(field);
                    if (TraverseFields(GetOrComputeLayout(fieldType).InstanceFields, 0, accessByteWidth, expectedFieldType, chain, depth + 1))
                        return true;
                    if (accessByteWidth == fieldSize && expectedFieldType is null)
                        return true;
                    chain.RemoveAt(chain.Count - 1);
                    continue;
                }

                if (!accessByteWidth.HasValue || accessByteWidth.Value == fieldSize)
                {
                    chain.Add(field);
                    return true;
                }
            }
            else if (IsStructAggregate(fieldType))
            {
                chain.Add(field);
                if (TraverseFields(GetOrComputeLayout(fieldType).InstanceFields, innerOffset, accessByteWidth, expectedFieldType, chain, depth + 1))
                    return true;
                chain.RemoveAt(chain.Count - 1);
            }
        }
        return false;
    }

    /// <summary>Returns whether reading <paramref name="byteWidth"/> bytes at <paramref name="virtualAddress"/> is guaranteed non-trapping static data/BSS.</summary>
    public bool IsMappedDataAddress(ulong virtualAddress, int byteWidth = 1)
    {
        if (virtualAddress < 64 || byteWidth <= 0)
            return false;
        if (_rawUsagesByAddress.ContainsKey(virtualAddress))
            return true;
        if (_package.BinaryImage is WasmReader wasm)
            return virtualAddress + (ulong)byteWidth <= wasm.InitialMemorySize;
        return _package.BinaryImage.TryMapVATR(virtualAddress, out _);
    }

    /// <summary>Resolves whole fields covered by a memory range of <paramref name="storeByteWidth"/> bytes.</summary>
    public bool TryResolveCoveredFields(
        TypeInfo containerType,
        bool isStatic,
        bool receiverIsValueAddress,
        long byteOffset,
        int storeByteWidth,
        out ImmutableArray<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)> resolvedFields,
        bool isThreadStatic = false
    )
    {
        resolvedFields = [];
        if (containerType is null || storeByteWidth <= 0)
            return false;

        var targetType = containerType.IsByRef || containerType.IsPointer ? containerType.ElementType : containerType;
        if (targetType is null || targetType.IsGenericParameter || (!isStatic && (targetType.IsArray || targetType.IsInterface)))
            return false;

        if (targetType.ContainsGenericParameters)
        {
            if (GenericSubstitutionScope.Current is not { } subst)
                return false;
            var concreteTarget = subst.ToConcrete(targetType);
            if (concreteTarget.ContainsGenericParameters)
                return false;
            if (
                !TryResolveCoveredFields(
                    concreteTarget,
                    isStatic,
                    receiverIsValueAddress,
                    byteOffset,
                    storeByteWidth,
                    out var concreteZeroFields,
                    isThreadStatic
                )
            )
                return false;
            var reboundBuilder = ImmutableArray.CreateBuilder<(ImmutableArray<FieldInfo>, TypeInfo)>(concreteZeroFields.Length);
            foreach (var (cChain, _) in concreteZeroFields)
            {
                var rChain = RebindFieldChain(cChain, targetType);
                if (rChain.IsEmpty)
                    return false;
                reboundBuilder.Add((rChain, rChain[^1].FieldType));
            }
            resolvedFields = reboundBuilder.MoveToImmutable();
            return !resolvedFields.IsEmpty;
        }

        var effectiveOffset = !isStatic && targetType.IsValueType && !receiverIsValueAddress ? byteOffset - ObjectHeaderSize : byteOffset;
        if (effectiveOffset < 0)
            return false;
        if (!isStatic && HasRepeatedStorage(targetType))
            return false;

        var layoutInfo = GetOrComputeLayout(targetType);
        var rootFields =
            !isStatic ? layoutInfo.InstanceFields
            : isThreadStatic ? layoutInfo.ThreadStaticFields
            : layoutInfo.StaticFields;
        var storageSize =
            isStatic ? rootFields.Select(f => f.Offset + GetValueStorageSize(f.Field.FieldType)).DefaultIfEmpty(0).Max()
            : targetType.IsValueType ? GetValueStorageSize(targetType)
            : layoutInfo.ValueSize;
        // A covered field does not prove that bytes beyond its container are
        // padding. Wide writes through a primitive byref can span adjacent values.
        if (effectiveOffset > storageSize - storeByteWidth)
            return false;
        var results = ImmutableArray.CreateBuilder<(ImmutableArray<FieldInfo>, TypeInfo)>();
        var prefix = ImmutableArray.CreateBuilder<FieldInfo>();

        if (!CollectCoveredFields(rootFields, effectiveOffset, effectiveOffset + storeByteWidth, prefix, results, depth: 0))
            return false;

        resolvedFields = results.ToImmutable();
        return !resolvedFields.IsEmpty;
    }

    public bool IsPureStructPaddingRange(TypeInfo structType, long byteOffset, int byteWidth) =>
        IsPurePaddingRange(structType, isStatic: false, receiverIsValueAddress: true, byteOffset, byteWidth);

    public bool IsPurePaddingRange(
        TypeInfo containerType,
        bool isStatic,
        bool receiverIsValueAddress,
        long byteOffset,
        int byteWidth,
        bool isThreadStatic = false
    )
    {
        if (containerType is null || byteWidth <= 0 || byteOffset < 0)
            return false;
        var targetType = containerType.IsByRef || containerType.IsPointer ? containerType.ElementType : containerType;
        if (targetType is null || targetType.ContainsGenericParameters || (!isStatic && (targetType.IsArray || targetType.IsInterface)))
            return false;
        if (!isStatic && (IsExplicitLayout(targetType) || HasRepeatedStorage(targetType)))
            return false;
        if (!isStatic && targetType.IsValueType)
        {
            if (!IsStructAggregate(targetType))
                return false;
            var effectiveOffset = receiverIsValueAddress ? byteOffset : byteOffset - ObjectHeaderSize;
            var totalSize = GetValueStorageSize(targetType);
            var instanceFields = GetOrComputeLayout(targetType).InstanceFields;
            if (effectiveOffset < 0 || totalSize <= 0 || effectiveOffset + byteWidth > totalSize || instanceFields.IsEmpty)
                return false;
            return IsUnoccupiedSequentialPadding(instanceFields, effectiveOffset, effectiveOffset + byteWidth, depth: 0);
        }

        // Object and static containers may contain sequential structs. Only
        // padding wholly inside such a field is eligible; object headers and
        // gaps between independent fields are not struct padding.
        var layoutInfo = GetOrComputeLayout(targetType);
        var fields =
            !isStatic ? layoutInfo.InstanceFields
            : isThreadStatic ? layoutInfo.ThreadStaticFields
            : layoutInfo.StaticFields;
        foreach (var (field, fieldOff) in fields)
        {
            var fType = field.FieldType;
            var fSize = GetValueStorageSize(fType);
            if (fSize <= 0 || byteOffset < fieldOff || byteOffset + byteWidth > fieldOff + fSize)
                continue;
            return IsStructAggregate(fType) && IsPureStructPaddingRange(fType, byteOffset - fieldOff, byteWidth);
        }
        return false;
    }

    internal static bool IsExplicitLayout(TypeInfo type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        return (definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;
    }

    private bool IsUnoccupiedSequentialPadding(ImmutableArray<(FieldInfo Field, long Offset)> fields, long rangeStart, long rangeEnd, int depth)
    {
        if (depth > 8 || fields.IsEmpty)
            return false;
        foreach (var (field, fieldOff) in fields)
        {
            var fType = field.FieldType;
            var fSize = GetValueStorageSize(fType);
            if (fSize <= 0)
                continue;
            var fEnd = fieldOff + fSize;
            if (fEnd <= rangeStart || fieldOff >= rangeEnd)
                continue;
            if (!IsStructAggregate(fType) || IsExplicitLayout(fType) || HasRepeatedStorage(fType))
                return false;
            var nestedFields = GetOrComputeLayout(fType).InstanceFields;
            var subStart = Math.Max(0, rangeStart - fieldOff);
            var subEnd = Math.Min(fSize, rangeEnd - fieldOff);
            if (!IsUnoccupiedSequentialPadding(nestedFields, subStart, subEnd, depth + 1))
                return false;
        }
        return true;
    }

    private bool CollectCoveredFields(
        ImmutableArray<(FieldInfo Field, long Offset)> fields,
        long rangeStart,
        long rangeEnd,
        ImmutableArray<FieldInfo>.Builder prefix,
        ImmutableArray<(ImmutableArray<FieldInfo>, TypeInfo)>.Builder results,
        int depth
    )
    {
        if (depth > 8)
            return false;

        foreach (var (field, fieldOff) in fields)
        {
            var fType = field.FieldType;
            var fSize = GetValueStorageSize(fType);
            if (fSize <= 0)
                continue;

            var fEnd = fieldOff + fSize;
            if (fEnd <= rangeStart || fieldOff >= rangeEnd)
                continue;

            // Entire field lies inside the accessed range.
            if (fieldOff >= rangeStart && fEnd <= rangeEnd)
            {
                prefix.Add(field);
                results.Add((prefix.ToImmutable(), fType));
                prefix.RemoveAt(prefix.Count - 1);
                continue;
            }

            // Partial overlap is only valid when drilling into a struct aggregate.
            if (!IsStructAggregate(fType) || HasRepeatedStorage(fType))
                return false;

            prefix.Add(field);
            var subStart = Math.Max(0, rangeStart - fieldOff);
            var subEnd = Math.Min(fSize, rangeEnd - fieldOff);
            var ok = CollectCoveredFields(GetOrComputeLayout(fType).InstanceFields, subStart, subEnd, prefix, results, depth + 1);
            prefix.RemoveAt(prefix.Count - 1);
            if (!ok)
                return false;
        }
        return true;
    }

    public static bool TypesMatch(TypeInfo a, TypeInfo b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;
        if (a.IsGenericParameter || b.IsGenericParameter)
        {
            return a.IsGenericTypeParameter == b.IsGenericTypeParameter
                && a.IsGenericMethodParameter == b.IsGenericMethodParameter
                && a.GenericParameterPosition == b.GenericParameterPosition;
        }
        if (a.HasElementType || b.HasElementType)
        {
            return a.IsArray == b.IsArray
                && a.IsByRef == b.IsByRef
                && a.IsPointer == b.IsPointer
                && (!a.IsArray || a.GetArrayRank() == b.GetArrayRank())
                && TypesMatch(a.ElementType, b.ElementType);
        }
        if (a.IsGenericType != b.IsGenericType || string.IsNullOrEmpty(a.FullName) || a.FullName != b.FullName)
            return false;
        if (a.IsGenericType)
        {
            var argsA = a.GetGenericArguments();
            var argsB = b.GetGenericArguments();
            if (argsA.Length != argsB.Length)
                return false;
            for (var i = 0; i < argsA.Length; i++)
            {
                if (!TypesMatch(argsA[i], argsB[i]))
                    return false;
            }
        }
        return true;
    }

    internal bool TryGetInstanceFieldChainOffset(TypeInfo receiver, ImmutableArray<FieldInfo> chain, out long offset)
    {
        offset = 0;
        foreach (var field in chain)
        {
            if (receiver.ContainsGenericParameters)
            {
                if (GenericSubstitutionScope.Current is not { } substitution)
                    return false;
                receiver = substitution.ToConcrete(receiver);
                if (receiver.ContainsGenericParameters)
                    return false;
            }
            var match = GetOrComputeLayout(receiver)
                .InstanceFields.FirstOrDefault(f => f.Field.Index == field.Index && f.Field.Assembly == field.Assembly);
            if (match.Field is null)
                return false;
            offset += match.Offset;
            receiver = match.Field.FieldType;
        }
        return !chain.IsEmpty;
    }

    private ComputedTypeLayout GetOrComputeLayout(TypeInfo type) => _typeLayouts.GetOrAdd(type, t => ComputeTypeLayout(t, []));

    private ComputedTypeLayout ComputeTypeLayout(TypeInfo type, HashSet<TypeInfo> visiting)
    {
        if (!visiting.Add(type))
            return new(PointerSize, PointerSize, [], [], []);

        var hasRecordedLayout = !type.IsGenericType || type.GameLayoutGroup.HasValue;
        if (type.IsValueType)
            return ComputeValueTypeLayout(type, hasRecordedLayout, visiting);
        return ComputeReferenceTypeLayout(type, hasRecordedLayout, visiting);
    }

    private ComputedTypeLayout ComputeValueTypeLayout(TypeInfo type, bool hasRecordedLayout, HashSet<TypeInfo> visiting)
    {
        var instanceBuilder = ImmutableArray.CreateBuilder<(FieldInfo Field, long Offset)>();
        var staticBuilder = ImmutableArray.CreateBuilder<(FieldInfo Field, long Offset)>();
        var threadStaticBuilder = ImmutableArray.CreateBuilder<(FieldInfo Field, long Offset)>();

        var cursor = 0;
        var maxAlign = 1;
        var isExplicit =
            ((type.IsGenericType ? type.GetGenericTypeDefinition() : type).Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout;

        foreach (var field in type.DeclaredFields)
        {
            if (field.IsLiteral || field.IsThreadStatic)
                continue;
            if (field.IsStatic)
                continue;

            var (fSize, fAlign) = GetFieldSizeAndAlignment(field.FieldType, visiting);
            if (fSize <= 0)
                continue;
            maxAlign = Math.Max(maxAlign, fAlign);

            long offset;
            if (hasRecordedLayout)
            {
                offset = field.Offset;
                cursor = Math.Max(cursor, (int)offset + fSize);
            }
            else if (isExplicit)
            {
                offset = 0;
                cursor = Math.Max(cursor, fSize);
            }
            else
            {
                cursor = AlignUp(cursor, fAlign);
                offset = cursor;
                cursor += fSize;
            }
            instanceBuilder.Add((field, offset));
        }

        LayoutStaticFields(type, hasRecordedLayout, isThreadStatic: false, visiting, staticBuilder);
        LayoutStaticFields(type, hasRecordedLayout, isThreadStatic: true, visiting, threadStaticBuilder);

        int valueSize;
        if (hasRecordedLayout && type.Sizes.InstanceSize > ObjectHeaderSize)
            valueSize = (int)type.Sizes.InstanceSize - ObjectHeaderSize;
        else
            valueSize = cursor == 0 ? 1 : AlignUp(cursor, maxAlign);

        var inlineDef = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (inlineDef.Definition.IsValid && inlineDef.HasInlineArray && inlineDef.InlineArrayLength > 1)
            valueSize *= inlineDef.InlineArrayLength;

        return new(valueSize, maxAlign, instanceBuilder.ToImmutable(), staticBuilder.ToImmutable(), threadStaticBuilder.ToImmutable());
    }

    private ComputedTypeLayout ComputeReferenceTypeLayout(TypeInfo type, bool hasRecordedLayout, HashSet<TypeInfo> visiting)
    {
        var hierarchy = new List<TypeInfo>();
        for (var cur = type; cur is not null && cur.FullName != "System.Object"; cur = cur.BaseType)
            hierarchy.Add(cur);
        hierarchy.Reverse();

        var instanceBuilder = ImmutableArray.CreateBuilder<(FieldInfo Field, long Offset)>();
        var cursor = ObjectHeaderSize;
        var currentStructAlign = PointerSize;
        var anyPreviousFields = false;

        foreach (var cls in hierarchy)
        {
            var clsRecorded = !cls.IsGenericType || cls.GameLayoutGroup.HasValue;
            var clsFields = cls.DeclaredFields.Where(static f => !f.IsLiteral && !f.IsStatic).ToArray();
            if (clsFields.Length == 0)
                continue;

            if (!clsRecorded && _compilerStyle == CppCompilerType.MSVC)
            {
                cursor = anyPreviousFields ? AlignUp(cursor, currentStructAlign) : AlignUp(cursor, PointerSize);
            }

            foreach (var field in clsFields)
            {
                var (fSize, fAlign) = GetFieldSizeAndAlignment(field.FieldType, visiting);
                if (fSize <= 0)
                    continue;
                currentStructAlign = Math.Max(currentStructAlign, fAlign);

                long offset;
                if (clsRecorded)
                {
                    offset = field.Offset;
                    cursor = Math.Max(cursor, (int)offset + fSize);
                }
                else
                {
                    cursor = AlignUp(cursor, fAlign);
                    offset = cursor;
                    cursor += fSize;
                }
                instanceBuilder.Add((field, offset));
            }
            anyPreviousFields = true;
        }

        var staticBuilder = ImmutableArray.CreateBuilder<(FieldInfo Field, long Offset)>();
        var threadStaticBuilder = ImmutableArray.CreateBuilder<(FieldInfo Field, long Offset)>();
        LayoutStaticFields(type, hasRecordedLayout, isThreadStatic: false, visiting, staticBuilder);
        LayoutStaticFields(type, hasRecordedLayout, isThreadStatic: true, visiting, threadStaticBuilder);

        var totalSize =
            hasRecordedLayout && type.Sizes.InstanceSize >= ObjectHeaderSize ? (int)type.Sizes.InstanceSize : AlignUp(cursor, PointerSize);
        return new(totalSize, PointerSize, instanceBuilder.ToImmutable(), staticBuilder.ToImmutable(), threadStaticBuilder.ToImmutable());
    }

    private void LayoutStaticFields(
        TypeInfo type,
        bool hasRecordedLayout,
        bool isThreadStatic,
        HashSet<TypeInfo> visiting,
        ImmutableArray<(FieldInfo Field, long Offset)>.Builder staticBuilder
    )
    {
        var staticCursor = 0;
        foreach (var field in type.DeclaredFields)
        {
            if (field.IsLiteral || !field.IsStatic || field.IsThreadStatic != isThreadStatic || field.StorageTag != 0)
                continue;
            var (fSize, fAlign) = GetFieldSizeAndAlignment(field.FieldType, visiting);
            if (fSize <= 0)
                continue;

            long offset;
            // IL2CPP uses THREAD_STATIC_FIELD_OFFSET (-1 -> 0x7FFFFFFF after masking bit 31) when thread-static
            // fields are laid out sequentially in the generated C++ ThreadStaticFields struct rather than pre-recorded.
            if (hasRecordedLayout && (!isThreadStatic || field.Offset < 0x7FFFFFFF))
            {
                offset = field.Offset;
                staticCursor = Math.Max(staticCursor, (int)offset + fSize);
            }
            else
            {
                staticCursor = AlignUp(staticCursor, fAlign);
                offset = staticCursor;
                staticCursor += fSize;
            }
            staticBuilder.Add((field, offset));
        }
    }

    private (int Size, int Alignment) GetFieldSizeAndAlignment(TypeInfo type, HashSet<TypeInfo> visiting)
    {
        if (type is null || type.IsGenericParameter)
            return (0, 1);
        if (type.IsByRef || type.IsPointer || !type.IsValueType)
            return (PointerSize, Math.Min(PointerSize, _alignmentLimit));
        if (type.IsEnum)
            return GetFieldSizeAndAlignment(type.GetEnumUnderlyingType(), visiting);

        switch (type.FullName)
        {
            case "System.Boolean":
            case "System.SByte":
            case "System.Byte":
                return (1, 1);
            case "System.Char":
            case "System.Int16":
            case "System.UInt16":
                return (2, Math.Min(2, _alignmentLimit));
            case "System.Int32":
            case "System.UInt32":
            case "System.Single":
                return (4, Math.Min(4, _alignmentLimit));
            case "System.Int64":
            case "System.UInt64":
            case "System.Double":
                return (8, Math.Min(8, _alignmentLimit));
            case "System.IntPtr":
            case "System.UIntPtr":
                return (PointerSize, Math.Min(PointerSize, _alignmentLimit));
        }

        var nested = _typeLayouts.TryGetValue(type, out var cached) ? cached : ComputeTypeLayout(type, [.. visiting]);
        return (nested.ValueSize, Math.Min(nested.Alignment, _alignmentLimit));
    }

    private static int AlignUp(int value, int alignment) => alignment <= 1 ? value : (value + alignment - 1) & ~(alignment - 1);
}
