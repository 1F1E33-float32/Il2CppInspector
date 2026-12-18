using System.Buffers.Binary;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Next;
using MethodAttributes = System.Reflection.MethodAttributes;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal sealed class RecoveryFixture : IDisposable
    {
        public Inspector Package { get; init; }
        public TypeModel Model { get; init; }
        public WasmFrontend Frontend { get; init; }
        public MethodRecovery Recovery { get; init; }
        public Dictionary<string, MethodBase> Methods { get; init; }
        public MethodBase GenericIdentityInt { get; init; }
        public MethodBase GenericIdentityObject { get; init; }
        public byte[] WasmBytes { get; init; }
        public byte[] MetadataBytes { get; init; }

        public void Dispose()
        {
            ((IDisposable)Package.BinaryImage).Dispose();
            Package.Metadata.Dispose();
        }
    }

    // Memory layout constants within the 128 KiB (2-page) linear memory of the synthetic wasm32 module:
    //   0x10000..0x17FFF : Active data segment (registration tables, TypeRefs, MethodSpecs, RGCTXs, MetadataUsages, ASCII literals)
    //   0x18000..0x1FFFF : Zero-initialized BSS (s_Il2CppMethodInitialized flags, il2cpp_defaults, shadow stack top at 0x1F000)
    private const uint DataBase = 0x10000;
    private const uint UsageStringHello = 0x14000;
    private const uint UsageTypeWidget = 0x14004;
    private const uint UsageTypeIntArray = 0x14008;
    private const uint UsageTypeInt32 = 0x1400C;
    private const uint UsageTypeICompute = 0x14010;
    private const uint UsageTypeIntCallback = 0x14014;
    private const uint UsageTypeException = 0x14018;
    private const uint UsageIl2CppTypeWidget = 0x1401C;
    private const uint UsageFieldWidgetSharedTotal = 0x14020;
    private const uint UsageMethodWidgetEval = 0x14024;
    private const uint UsageMethodGenericInt = 0x14028;
    private const uint UsageMethodGenericObj = 0x1402C;
    private const uint UsageTypeInnerPair = 0x14030;
    private const uint UsageFieldRvaSharedTotal = 0x14034;

    private const uint BssInitFlagA = 0x18100;
    private const uint BssUnindexedIntClass = 0x18200;

    internal static RecoveryFixture BuildFixture(
        bool internalCallFixture = false,
        bool directInternalCall = false,
        bool noreturnAcceptFieldToken = false,
        bool recoveredInternalCall = false,
        bool spanFixture = false,
        bool runtimeTypeFixture = false,
        bool pinnableSpanFixture = false,
        bool constrainedGenericFixture = false,
        bool boolPaddingFixture = false,
        bool fixedBufferFixture = false,
        bool memoryMoveFixture = false,
        bool joinFixture = false,
        bool spanElementsFixture = false,
        int classInitPattern = 0,
        int spanConstructionPattern = 0,
        bool referencePaddingFixture = false,
        bool fieldRvaFixture = false,
        bool nativeCloneFixture = false
    )
    {
        spanElementsFixture |= spanConstructionPattern != 0;
        spanFixture |= pinnableSpanFixture || spanElementsFixture;
        // Runtime layout hints for Unity 2021.3 (metadata 29.0) 32-bit:
        // ObjectHeader = 8, ArrayMaxLength = 12, ArrayHeader = 16,
        // StaticFields = 92, CctorFinished = 116, InstanceSize = 128, ElementSize = 140, VTable = 184 (or header-derived).
        var probeTypes = CppTypeCollection.FromUnityVersion("2021.3.0f1");
        var headerDef = probeTypes.GetComplexType("Il2CppGlobalMetadataHeader");
        var probe32 = new CppTypeCollection(32, 8, 32);
        probe32.AddFromDeclarationText(UnityHeaders.GetHeadersForVersion("2021.3.0f1").GetTypeHeaderText(32));

        var class1 = probe32.GetComplexType("Il2CppClass_1");
        var merged = new CppComplexType(ComplexValueType.Struct) { Name = "__ProbeClass" };
        probe32.AddField(merged, "_0", "Il2CppClass_0");
        probe32.AddField(merged, "interfaceOffsets", "Il2CppRuntimeInterfaceOffsetPair *");
        probe32.AddField(merged, "static_fields", "void *");
        probe32.AddField(merged, "rgctx_data", "Il2CppRGCTXData *", true);
        probe32.AddField(merged, "_1", "Il2CppClass_1");
        merged.AddField("vtable", probe32.GetType("VirtualInvokeData").AsArray(0));

        var class1Base = merged["_1"].OffsetBytes;
        var staticFieldsOff = (uint)merged["static_fields"].OffsetBytes;
        var threadStaticFieldsOff = (uint)(class1Base + class1["thread_static_fields_offset"].OffsetBytes);
        var cctorFinishedOff = (uint)(class1Base + (class1["cctor_finished_or_no_cctor"] ?? class1["cctor_finished"]).OffsetBytes);
        var instanceSizeOff = (uint)(class1Base + class1["instance_size"].OffsetBytes);
        var elementSizeOff = (uint)(class1Base + class1["element_size"].OffsetBytes);
        var vtableOff = (uint)merged["vtable"].OffsetBytes;
        var methodRgctxOff = (uint)probe32.GetComplexType("MethodInfo").Flattened["rgctx_data"].OffsetBytes;

        var (metadataStream, methodNamesByIndex, methodCount, typeCount) = CreateMetadataV29(
            headerDef,
            internalCallFixture,
            recoveredInternalCall,
            spanFixture,
            runtimeTypeFixture,
            pinnableSpanFixture,
            constrainedGenericFixture,
            boolPaddingFixture,
            fixedBufferFixture,
            joinFixture,
            spanElementsFixture,
            spanConstructionPattern,
            referencePaddingFixture,
            fieldRvaFixture
        );
        var metadataBytes = metadataStream.ToArray();
        var wasmBytes = CreateWasmBinaryV29(
            methodCount,
            typeCount,
            staticFieldsOff,
            threadStaticFieldsOff,
            cctorFinishedOff,
            instanceSizeOff,
            elementSizeOff,
            vtableOff,
            methodRgctxOff,
            internalCallFixture,
            directInternalCall,
            noreturnAcceptFieldToken,
            spanFixture,
            runtimeTypeFixture,
            pinnableSpanFixture,
            fixedBufferFixture,
            memoryMoveFixture,
            spanElementsFixture,
            classInitPattern,
            fieldRvaFixture,
            nativeCloneFixture
        );

        var binaryStream = new MemoryStream(wasmBytes);
        var pkg = Inspector.LoadFromStream(binaryStream, metadataStream, new LoadOptions()).Single();
        var model = new TypeModel(pkg);
        if (fixedBufferFixture)
            model.AttributesByDataIndices[0] =
            [
                new() { AttributeType = model.TypesByFullName["System.Runtime.CompilerServices.UnsafeValueTypeAttribute"] },
            ];
        var frontend = new WasmFrontend((WasmReader)pkg.BinaryImage, model);
        var recovery = new MethodRecovery(frontend);

        var methods = new Dictionary<string, MethodBase>(StringComparer.Ordinal);
        foreach (var (idx, key) in methodNamesByIndex)
            methods[key] = model.MethodsByDefinitionIndex[idx];

        var genericInt = model.GetGenericMethod(pkg.MethodSpecs[0]);
        var genericObj = model.GetGenericMethod(pkg.MethodSpecs[1]);

        return new()
        {
            Package = pkg,
            Model = model,
            Frontend = frontend,
            Recovery = recovery,
            Methods = methods,
            GenericIdentityInt = genericInt,
            GenericIdentityObject = genericObj,
            WasmBytes = wasmBytes,
            MetadataBytes = metadataBytes,
        };
    }

    private sealed record TypeSpecEntry(Il2CppTypeEnum Kind, uint Data, bool ValueType = false, bool ByRef = false, ushort Attrs = 0);

    private sealed record FieldSpec(string Name, int TypeRefIndex);

    private sealed record MethodSpecDef(
        string Key,
        string Name,
        int ReturnTypeRef,
        (string Name, int TypeRef)[] Parameters,
        ushort Flags,
        ushort Slot = ushort.MaxValue,
        int GenericContainerIndex = -1
    );

    private sealed record TypeDefSpec(
        string Namespace,
        string Name,
        int ByValTypeRef,
        int ParentTypeRef,
        TypeAttributes Flags,
        bool IsValueType,
        bool IsEnum,
        int EnumUnderlyingTypeRef,
        int[] Interfaces,
        FieldSpec[] Fields,
        MethodSpecDef[] Methods,
        int GenericContainerIndex = -1
    );

    private static (MemoryStream Stream, Dictionary<int, string> MethodKeys, int MethodCount, int TypeCount) CreateMetadataV29(
        CppComplexType headerLayout,
        bool internalCallFixture,
        bool recoveredInternalCall,
        bool spanFixture,
        bool runtimeTypeFixture,
        bool pinnableSpanFixture,
        bool constrainedGenericFixture,
        bool boolPaddingFixture,
        bool fixedBufferFixture,
        bool joinFixture,
        bool spanElementsFixture,
        int spanConstructionPattern,
        bool referencePaddingFixture,
        bool fieldRvaFixture
    )
    {
        var stringPool = new Dictionary<string, int>(StringComparer.Ordinal);
        var stringBytes = new List<byte> { 0 };
        stringPool[""] = 0;
        int Str(string s)
        {
            if (stringPool.TryGetValue(s, out var idx))
                return idx;
            idx = stringBytes.Count;
            stringBytes.AddRange(Encoding.UTF8.GetBytes(s));
            stringBytes.Add(0);
            stringPool[s] = idx;
            return idx;
        }

        // Fixed TypeReference indices (must match CreateWasmBinaryV29):
        //  0: Void              1: Object            2: ValueType         3: Enum
        //  4: Boolean           5: Int32             6: Int64             7: Single
        //  8: Double            9: String           10: Array            11: Type
        // 12: IntPtr           13: RuntimeTypeHandle 14: RuntimeMethodHandle 15: RuntimeFieldHandle
        // 16: Delegate         17: MulticastDelegate 18: Exception
        // 19: InnerPair (VT)   20: OuterBox (VT)    21: ICompute         22: IntCallback
        // 23: BaseWidget       24: Widget           25: GenericUtil
        // 26: Int32[] (SZARRAY) 27: InnerPair[] (SZARRAY) 28: Int32& (ByRef)
        // 29: MVAR T (!0)      30: Field static Int32 (attrs=0x0016)
        // 31: Field public Int32 (attrs=0x0006)     32: Field public String (attrs=0x0006)
        // 33: Field public InnerPair (attrs=0x0006) 34: Field static String (attrs=0x0016)
        // 35: Field private IntPtr (attrs=0x0001)
        const ushort PublicStaticMethod = (ushort)(MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig);
        const ushort PublicInstanceMethod = (ushort)(MethodAttributes.Public | MethodAttributes.HideBySig);
        const ushort PublicCtor = (ushort)(
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName
        );
        const ushort PublicVirtualNewSlot = (ushort)(
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig
        );
        const ushort PublicVirtualOverride = (ushort)(MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig);
        const ushort PublicAbstractVirtual = (ushort)(
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.NewSlot | MethodAttributes.HideBySig
        );

        var typeSpecs = new List<TypeDefSpec>
        {
            new("", "<Module>", 0, -1, TypeAttributes.NotPublic, false, false, -1, [], [], []),
            new(
                "System",
                "Object",
                1,
                -1,
                TypeAttributes.Public,
                false,
                false,
                -1,
                [],
                [],
                runtimeTypeFixture ? [new("Object.GetType", "GetType", 11, [], PublicInstanceMethod)] : []
            ),
            new("System", "ValueType", 2, 1, TypeAttributes.Public | TypeAttributes.Abstract, false, false, -1, [], [], []),
            new("System", "Enum", 3, 2, TypeAttributes.Public | TypeAttributes.Abstract, false, false, -1, [], [], []),
            new("System", "Void", 0, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new("System", "Boolean", 4, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new(
                "System",
                "Int32",
                5,
                2,
                TypeAttributes.Public | TypeAttributes.Sealed,
                true,
                false,
                -1,
                [],
                runtimeTypeFixture ? [new("m_value", 31)] : [],
                []
            ),
            new("System", "Int64", 6, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new("System", "Single", 7, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new("System", "Double", 8, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new(
                "System",
                "String",
                9,
                1,
                TypeAttributes.Public | TypeAttributes.Sealed,
                false,
                false,
                -1,
                [],
                runtimeTypeFixture ? [new("_stringLength", 31), new("_firstChar", spanFixture ? 52 : 44)] : [],
                []
            ),
            new("System", "Array", 10, 1, TypeAttributes.Public | TypeAttributes.Abstract, false, false, -1, [], [], []),
            new("System", "Type", 11, 1, TypeAttributes.Public | TypeAttributes.Abstract, false, false, -1, [], [], []),
            new("System", "IntPtr", 12, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new("System", "RuntimeTypeHandle", 13, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [new("value", 35)], []),
            new("System", "RuntimeMethodHandle", 14, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [new("value", 35)], []),
            new(
                "System",
                "RuntimeFieldHandle",
                15,
                2,
                TypeAttributes.Public | TypeAttributes.Sealed,
                true,
                false,
                -1,
                [],
                [new("value", joinFixture ? 43 : 35)],
                []
            ),
            new(
                "System",
                "Delegate",
                16,
                1,
                TypeAttributes.Public | TypeAttributes.Abstract,
                false,
                false,
                -1,
                [],
                [new("method_ptr", 35), new("invoke_impl", 35), new("m_target", 43), new("method", 35), new("method_code", 35)],
                []
            ),
            new("System", "MulticastDelegate", 17, 16, TypeAttributes.Public | TypeAttributes.Abstract, false, false, -1, [], [], []),
            new(
                "System",
                "Exception",
                18,
                1,
                TypeAttributes.Public,
                false,
                false,
                -1,
                [],
                [],
                [new("Exception..ctor", ".ctor", 0, [("message", 9)], PublicCtor)]
            ),
            new(
                "Demo",
                "InnerPair",
                19,
                2,
                TypeAttributes.Public | TypeAttributes.Sealed | (fixedBufferFixture ? TypeAttributes.SequentialLayout : 0),
                true,
                false,
                -1,
                [],
                fixedBufferFixture ? [new("X", 31)] : [new("X", joinFixture ? 7 : 31), new("Y", 31)],
                []
            ),
            new("Demo", "OuterBox", 20, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [new("Pair", 33), new("Tag", 31)], []),
            new(
                "Demo",
                "ICompute",
                21,
                -1,
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract,
                false,
                false,
                -1,
                [],
                [],
                [new("ICompute.Compute", "Compute", 5, [("x", 5)], PublicAbstractVirtual, Slot: 0)]
            ),
            new(
                "Demo",
                "IntCallback",
                22,
                17,
                TypeAttributes.Public | TypeAttributes.Sealed,
                false,
                false,
                -1,
                [],
                [new("Tag", 34)],
                [
                    new("IntCallback..ctor", ".ctor", 0, [("object", 1), ("method", 12)], PublicCtor),
                    new("IntCallback.Invoke", "Invoke", 5, [("x", 5)], PublicVirtualNewSlot, Slot: 0),
                ]
            ),
            new(
                "Demo",
                "BaseWidget",
                23,
                1,
                TypeAttributes.Public | TypeAttributes.Abstract,
                false,
                false,
                -1,
                [],
                [new("BaseId", 31)],
                [
                    new("BaseWidget.Eval", "Eval", 5, [("x", 5)], PublicVirtualNewSlot, Slot: 0),
                    new("BaseWidget.AbstractPing", "AbstractPing", 5, [], PublicAbstractVirtual, Slot: 1),
                ]
            ),
            new(
                "Demo",
                "Widget",
                24,
                23,
                TypeAttributes.Public,
                false,
                false,
                -1,
                [21],
                [
                    new("Count", 31),
                    new("Label", 32),
                    new("Coords", 33),
                    new("SharedTotal", 30),
                    new("SharedTag", 34),
                    new("ThreadTotal", 30),
                    .. spanFixture && !runtimeTypeFixture ? new FieldSpec[] { new("Span", 52) } : [],
                ],
                [
                    new("Widget..ctor", ".ctor", 0, [("count", 5)], PublicCtor),
                    new("Widget.Eval", "Eval", 5, [("x", 5)], PublicVirtualOverride, Slot: 0),
                    new("Widget.Compute", "Compute", 5, [("x", 5)], PublicVirtualNewSlot, Slot: 1),
                    new("Widget.AcceptFieldToken", "AcceptFieldToken", 0, [("handle", fieldRvaFixture && spanFixture ? 51 : 15)], PublicStaticMethod),
                    new("Widget.GuardStaticsAndTokens", "GuardStaticsAndTokens", 9, [("delta", 5)], PublicStaticMethod),
                    new("Widget.StandaloneClassInit", "StandaloneClassInit", 5, [], PublicStaticMethod),
                    new("Widget.MutateFieldsAndBarriers", "MutateFieldsAndBarriers", 5, [("label", 9)], PublicInstanceMethod),
                    new(
                        "Widget.ConstructAndDispatch",
                        "ConstructAndDispatch",
                        5,
                        [("baseWidget", 23), ("compute", 21), ("cb", 22)],
                        PublicStaticMethod
                    ),
                    new(
                        "Widget.ArraysBoxingCastsAndThrows",
                        "ArraysBoxingCastsAndThrows",
                        11,
                        [("len", 5), ("pairs", 27), ("rawObj", 1)],
                        PublicStaticMethod
                    ),
                    new("Widget.MakePair", "MakePair", 19, [("x", fieldRvaFixture ? 19 : 5), ("y", 5)], PublicStaticMethod),
                    new("Widget.SumPairViaStack", "SumPairViaStack", 5, [("a", 5), ("b", 5)], PublicStaticMethod),
                    new("Widget.CallResolvedGeneric", "CallResolvedGeneric", 5, [("v", 5)], PublicStaticMethod),
                    new("Widget.CallAmbiguousGeneric", "CallAmbiguousGeneric", 5, [("v", 5)], PublicStaticMethod),
                    new("Widget.EscapedStackAndTrap", "EscapedStackAndTrap", 5, [("flag", 5)], PublicStaticMethod),
                ]
            ),
            new(
                spanElementsFixture ? "System.Runtime.InteropServices" : "Demo",
                spanElementsFixture ? "MemoryMarshal" : "GenericUtil",
                25,
                1,
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
                false,
                false,
                -1,
                [],
                [],
                [
                    new("GenericUtil.Identity", "Identity", 29, [("value", 29)], PublicStaticMethod, GenericContainerIndex: 0),
                    new(
                        "GenericUtil.Uninstantiated",
                        spanConstructionPattern == 1 ? "CreateReadOnlySpan"
                            : spanElementsFixture ? "GetReference"
                            : "Uninstantiated",
                        spanElementsFixture
                            ? (runtimeTypeFixture ? 61 : 53) + (fixedBufferFixture ? 1 : 0) + (spanConstructionPattern == 1 ? 2 : 1)
                            : 29,
                        spanConstructionPattern == 1
                            ? [("pointer", (runtimeTypeFixture ? 61 : 53) + (fixedBufferFixture ? 1 : 0) + 1), ("length", 5)]
                            : [("value", spanElementsFixture ? (runtimeTypeFixture ? 61 : 53) + (fixedBufferFixture ? 1 : 0) + 2 : 29)],
                        PublicStaticMethod,
                        GenericContainerIndex: 1
                    ),
                ]
            ),
            new("System", "Byte", 36, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new("System", "Int16", 37, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []),
            new(
                "Demo",
                "PaddedRecord",
                38,
                2,
                TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                true,
                false,
                -1,
                [],
                referencePaddingFixture ? [new("Value", 43), new("Flag", 4)] : [new("Flag", boolPaddingFixture ? 4 : 40), new("Value", 31)],
                []
            ),
            new(
                "Demo",
                "ExplicitRecord",
                39,
                2,
                TypeAttributes.Public | TypeAttributes.ExplicitLayout | TypeAttributes.Sealed,
                true,
                false,
                -1,
                [],
                [new("Flag", 40)],
                []
            ),
            new(
                "Demo",
                "PackedQuad",
                41,
                2,
                TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                true,
                false,
                -1,
                [],
                [new("Low", 40), new("Mid", 40), new("High", 42)],
                []
            ),
        };

        if (spanFixture)
        {
            typeSpecs.Add(
                new(
                    "System",
                    pinnableSpanFixture ? "Pinnable`1" : "ByReference`1",
                    44,
                    pinnableSpanFixture ? 1 : 2,
                    TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                    !pinnableSpanFixture,
                    false,
                    -1,
                    [],
                    pinnableSpanFixture ? [new("Data", 47)] : [new("_value", 35)],
                    [],
                    GenericContainerIndex: 2
                )
            );
            typeSpecs.Add(
                new(
                    "System",
                    "ReadOnlySpan`1",
                    45,
                    2,
                    TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                    true,
                    false,
                    -1,
                    [],
                    pinnableSpanFixture
                        ? [new("_pinnable", 48), new("_byteOffset", 35), new("_length", 31)]
                        : [new("_pointer", 48), new("_length", 31)],
                    [
                        new("ReadOnlySpan.Slice", "Slice", 49, [("start", 5), ("length", 5)], PublicInstanceMethod),
                        new(
                            "ReadOnlySpan.Constructor",
                            ".ctor",
                            0,
                            spanConstructionPattern == 2 ? [("array", 26)] : [("pointer", 51), ("length", 5)],
                            (ushort)(
                                (spanConstructionPattern == 1 ? MethodAttributes.Private : MethodAttributes.Public)
                                | MethodAttributes.SpecialName
                                | MethodAttributes.RTSpecialName
                            )
                        ),
                    ],
                    GenericContainerIndex: 3
                )
            );
            typeSpecs.Add(
                new(
                    "System",
                    "ThrowHelper",
                    46,
                    1,
                    TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
                    false,
                    false,
                    -1,
                    [],
                    [],
                    [new("ThrowHelper.Range", "ThrowArgumentOutOfRangeException", 0, [], PublicStaticMethod)]
                )
            );
        }

        // Compute exact method indices and rebuild VTableMethodDefs for BaseWidget and Widget.
        var methodKeys = new Dictionary<int, string>();
        var flatMethods = new List<(int DeclaringTypeIdx, MethodSpecDef Spec)>();
        var flatFields = new List<FieldSpec>();
        var flatParams = new List<(string Name, int TypeRef)>();
        var flatInterfaces = new List<int>();
        var flatVTable = new List<uint>();

        if (runtimeTypeFixture)
        {
            var first = spanFixture ? 52 : 44;
            typeSpecs.Add(new("System", "Char", first, 2, TypeAttributes.Public | TypeAttributes.Sealed, true, false, -1, [], [], []));
            typeSpecs.Add(
                new("Unity.IL2CPP.Metadata", "__Il2CppFullySharedGenericType", first + 1, 1, TypeAttributes.Public, false, false, -1, [], [], [])
            );
            typeSpecs.Add(
                new("Unity.IL2CPP.Metadata", "__Il2CppFullySharedGenericStructType", first + 2, 2, TypeAttributes.Public, true, false, -1, [], [], [])
            );
            typeSpecs.Add(new("Demo", "InheritedWidget", first + 3, 24, TypeAttributes.Public, false, false, -1, [], [], []));
            typeSpecs.Add(
                new(
                    "Demo",
                    "IInheritedCompute",
                    first + 4,
                    1,
                    TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract,
                    false,
                    false,
                    -1,
                    [21],
                    [],
                    []
                )
            );
            typeSpecs.Add(new("Demo", "InheritedImplementation", first + 5, 1, TypeAttributes.Public, false, false, -1, [first + 4], [], []));
            if (spanFixture)
                typeSpecs.Add(
                    new(
                        "Demo",
                        "GenericValue`1",
                        58,
                        2,
                        TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
                        true,
                        false,
                        -1,
                        [],
                        [new("Value", 59)],
                        [new("GenericValue.Copy", "Copy", 60, [("tag", 5)], PublicInstanceMethod)],
                        GenericContainerIndex: 4
                    )
                );
        }

        if (fixedBufferFixture)
            typeSpecs.Add(
                new(
                    "System.Runtime.CompilerServices",
                    "UnsafeValueTypeAttribute",
                    runtimeTypeFixture
                        ? spanFixture
                            ? 61
                            : 50
                        : spanFixture
                            ? 53
                            : 44,
                    1,
                    TypeAttributes.Public,
                    false,
                    false,
                    -1,
                    [],
                    [],
                    []
                )
            );

        var methodIdxByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var tIdx = 0; tIdx < typeSpecs.Count; tIdx++)
        {
            foreach (var m in typeSpecs[tIdx].Methods)
            {
                var mIdx = flatMethods.Count;
                methodIdxByKey[m.Key] = mIdx;
                methodKeys[mIdx] = m.Key;
                flatMethods.Add((tIdx, m));
            }
        }

        // v29 metadata-usage token encoding: 3-bit kind, 28-bit index, low sentinel bit.
        static uint EncodeUsage(uint kind, int index) => (kind << 29) | ((uint)index << 1) | 1u;

        var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(Il2CppGlobalMetadataHeader.ExpectedSanity);
        writer.Write(29);
        writer.Write(new byte[headerLayout.SizeBytes - 8]);

        void Section(string name, Action<BinaryWriter> write)
        {
            var start = checked((int)stream.Position);
            write(writer);
            var end = stream.Position;
            stream.Position = headerLayout[name + "Offset"].OffsetBytes;
            writer.Write(start);
            writer.Write(checked((int)(end - start)));
            stream.Position = end;
        }

        var helloBytes = "HelloRecovery"u8.ToArray();
        Section(
            "stringLiteral",
            w =>
            {
                w.Write((uint)helloBytes.Length);
                w.Write(0);
            }
        );
        Section("stringLiteralData", w => w.Write(helloBytes));

        // Pre-intern all names so stringBytes is complete before writing string section.
        var asmNameIdx = Str("Demo.dll");
        var asmShortIdx = Str("Demo");
        var genericTNameIdx = Str("T");
        foreach (var t in typeSpecs)
        {
            _ = Str(t.Namespace);
            _ = Str(t.Name);
            foreach (var f in t.Fields)
                _ = Str(f.Name);
            foreach (var m in t.Methods)
            {
                _ = Str(m.Name);
                foreach (var p in m.Parameters)
                    _ = Str(p.Name);
            }
        }
        Section("string", w => w.Write(stringBytes.ToArray()));

        Section("events", static _ => { });
        Section("properties", static _ => { });
        Section("parameterDefaultValues", static _ => { });
        Section(
            "fieldDefaultValues",
            w =>
            {
                if (fieldRvaFixture)
                {
                    w.Write(typeSpecs.TakeWhile(static t => t.Name != "Widget").Sum(static t => t.Fields.Length) + 3);
                    w.Write(5);
                    w.Write(0);
                }
            }
        );
        Section(
            "fieldAndParameterDefaultValueData",
            w =>
            {
                if (fieldRvaFixture)
                    w.Write(0x12345678);
            }
        );
        Section("fieldMarshaledSizes", static _ => { });

        // Build per-type start ranges while serializing TypeDefinitions, Methods, Parameters, Fields, VTableMethods, Interfaces.
        var typeRecords =
            new List<(
                int NameIdx,
                int NsIdx,
                int ByVal,
                int Parent,
                int ElemType,
                int GenContainer,
                uint Flags,
                int FieldStart,
                int MethodStart,
                int IfaceStart,
                int VTableStart,
                ushort MethodCount,
                ushort FieldCount,
                ushort VTableCount,
                ushort IfaceCount,
                uint Bitfield,
                uint Token
            )>();

        for (var tIdx = 0; tIdx < typeSpecs.Count; tIdx++)
        {
            var t = typeSpecs[tIdx];
            var fStart = flatFields.Count;
            flatFields.AddRange(t.Fields);

            var mStart = flatMethods.FindIndex(x => x.DeclaringTypeIdx == tIdx);
            if (mStart < 0)
                mStart = flatMethods.Count;

            var iStart = flatInterfaces.Count;
            flatInterfaces.AddRange(t.Interfaces);

            var vtStart = flatVTable.Count;
            var vtCount = 0;
            if (t.Name == "BaseWidget")
            {
                flatVTable.Add(EncodeUsage(3, methodIdxByKey["BaseWidget.Eval"]));
                flatVTable.Add(0u); // AbstractPing slot 1 is abstract -> 0
                vtCount = 2;
            }
            else if (t.Name == "Widget")
            {
                flatVTable.Add(EncodeUsage(3, methodIdxByKey["Widget.Eval"]));
                flatVTable.Add(EncodeUsage(3, methodIdxByKey["BaseWidget.Eval"]));
                flatVTable.Add(EncodeUsage(3, methodIdxByKey["Widget.Compute"]));
                vtCount = 3;
            }

            uint bitfield = (t.IsValueType ? 1u : 0u) | (t.IsEnum ? 2u : 0u);
            typeRecords.Add(
                (
                    Str(t.Name),
                    Str(t.Namespace),
                    t.ByValTypeRef,
                    t.ParentTypeRef,
                    t.EnumUnderlyingTypeRef >= 0 ? t.EnumUnderlyingTypeRef : t.ByValTypeRef,
                    t.GenericContainerIndex,
                    (uint)t.Flags,
                    fStart,
                    mStart,
                    iStart,
                    vtStart,
                    (ushort)t.Methods.Length,
                    (ushort)t.Fields.Length,
                    (ushort)vtCount,
                    (ushort)t.Interfaces.Length,
                    bitfield,
                    0x02000001u + (uint)tIdx
                )
            );
        }

        Section(
            "methods",
            w =>
            {
                for (var mIdx = 0; mIdx < flatMethods.Count; mIdx++)
                {
                    var (declType, m) = flatMethods[mIdx];
                    var pStart = flatParams.Count;
                    flatParams.AddRange(m.Parameters);

                    w.Write(Str(m.Name));
                    w.Write(declType);
                    w.Write(m.ReturnTypeRef);
                    w.Write(pStart);
                    w.Write(m.GenericContainerIndex);
                    w.Write(0x06000001u + (uint)mIdx);
                    w.Write(m.Flags);
                    w.Write(
                        (ushort)(
                            internalCallFixture && m.Key == "Widget.StandaloneClassInit" || recoveredInternalCall && m.Key == "Widget.SumPairViaStack"
                                ? System.Reflection.MethodImplAttributes.InternalCall
                                : 0
                        )
                    ); // implFlags
                    w.Write(m.Slot);
                    w.Write((ushort)m.Parameters.Length);
                }
            }
        );

        Section(
            "parameters",
            w =>
            {
                for (var pIdx = 0; pIdx < flatParams.Count; pIdx++)
                {
                    var (pName, pType) = flatParams[pIdx];
                    w.Write(Str(pName));
                    w.Write(0x08000001u + (uint)pIdx);
                    w.Write(pType);
                }
            }
        );

        Section(
            "fields",
            w =>
            {
                for (var fIdx = 0; fIdx < flatFields.Count; fIdx++)
                {
                    var f = flatFields[fIdx];
                    w.Write(Str(f.Name));
                    w.Write(f.TypeRefIndex);
                    w.Write(0x04000001u + (uint)fIdx);
                }
            }
        );

        var identityMethodIdx = methodIdxByKey["GenericUtil.Identity"];
        var uninstantiatedMethodIdx = methodIdxByKey["GenericUtil.Uninstantiated"];
        Section(
            "genericParameters",
            w =>
            {
                for (
                    var cIdx = 0;
                    cIdx
                        < (
                            spanFixture
                                ? runtimeTypeFixture
                                    ? 5
                                    : 4
                                : 2
                        );
                    cIdx++
                )
                {
                    w.Write(cIdx); // ownerIndex = container cIdx
                    w.Write(genericTNameIdx);
                    w.Write((short)0); // constraintsStart
                    w.Write((short)(constrainedGenericFixture && cIdx == 0 ? 1 : 0)); // constraintsCount
                    w.Write((ushort)0); // num
                    w.Write((ushort)0); // flags
                }
            }
        );
        Section(
            "genericParameterConstraints",
            w =>
            {
                if (constrainedGenericFixture)
                    w.Write(21); // ICompute constrains Identity<T>.
            }
        );
        Section(
            "genericContainers",
            w =>
            {
                w.Write(identityMethodIdx); // ownerIndex
                w.Write(1); // typeArgc
                w.Write(1); // isMethod = 1
                w.Write(0); // genericParameterStart = 0

                w.Write(uninstantiatedMethodIdx); // ownerIndex
                w.Write(1); // typeArgc
                w.Write(1); // isMethod = 1
                w.Write(1); // genericParameterStart = 1
                if (spanFixture)
                    for (var index = 2; index < 4; index++)
                    {
                        w.Write(30 + index); // ByReference<T> and ReadOnlySpan<T> type definitions.
                        w.Write(1);
                        w.Write(0);
                        w.Write(index);
                    }
                if (spanFixture && runtimeTypeFixture)
                {
                    w.Write(41); // GenericValue<T> follows the runtime-type fixtures.
                    w.Write(1);
                    w.Write(0);
                    w.Write(4);
                }
            }
        );

        Section("nestedTypes", static _ => { });
        Section(
            "interfaces",
            w =>
            {
                foreach (var iface in flatInterfaces)
                    w.Write(iface);
            }
        );
        Section(
            "vtableMethods",
            w =>
            {
                foreach (var vt in flatVTable)
                    w.Write(vt);
            }
        );
        Section(
            "interfaceOffsets",
            w =>
            {
                if (constrainedGenericFixture)
                {
                    w.Write(21); // ICompute
                    w.Write(2); // Widget.Compute is the third vtable entry.
                }
            }
        );

        Section(
            "typeDefinitions",
            w =>
            {
                foreach (var r in typeRecords)
                {
                    w.Write(r.NameIdx);
                    w.Write(r.NsIdx);
                    w.Write(r.ByVal);
                    w.Write(-1); // declaringTypeIndex
                    w.Write(r.Parent);
                    w.Write(r.ElemType);
                    w.Write(r.GenContainer);
                    w.Write(r.Flags);
                    w.Write(r.FieldStart);
                    w.Write(r.MethodStart);
                    w.Write(0); // eventIndex
                    w.Write(0); // propertyIndex
                    w.Write(0); // nestedTypeIndex
                    w.Write(r.IfaceStart);
                    w.Write(r.VTableStart);
                    w.Write(0); // interfaceOffsetsStart
                    w.Write(r.MethodCount);
                    w.Write((ushort)0); // propertyCount
                    w.Write(r.FieldCount);
                    w.Write((ushort)0); // eventCount
                    w.Write((ushort)0); // nestedTypeCount
                    w.Write(r.VTableCount);
                    w.Write(r.IfaceCount);
                    w.Write((ushort)(constrainedGenericFixture && r.ByVal == 24 ? 1 : 0)); // interfaceOffsetsCount
                    w.Write(r.Bitfield);
                    w.Write(r.Token);
                }
            }
        );

        Section(
            "images",
            w =>
            {
                w.Write(asmNameIdx);
                w.Write(0); // assemblyIndex
                w.Write(0); // typeStart
                w.Write((uint)typeRecords.Count);
                w.Write(0); // exportedTypeStart
                w.Write(0u); // exportedTypeCount
                w.Write(-1); // entryPointIndex
                w.Write(1u); // token
                w.Write(0); // customAttributeStart
                w.Write(fixedBufferFixture ? 1u : 0u); // customAttributeCount
            }
        );

        Section(
            "assemblies",
            w =>
            {
                w.Write(0); // imageIndex
                w.Write(0x20000001u); // token
                w.Write(0); // referencedAssemblyStart
                w.Write(0); // referencedAssemblyCount
                // Il2CppAssemblyNameDefinition (v29): nameIndex, cultureIndex, publicKeyIndex, publicKeyToken[8], hash_alg, hash_len, flags, major, minor, build, revision
                w.Write(asmShortIdx);
                w.Write(0); // cultureIndex
                w.Write(0); // publicKeyIndex
                w.Write(0u); // hash_alg
                w.Write(0); // hash_len
                w.Write(0u); // flags
                w.Write(1); // major
                w.Write(0); // minor
                w.Write(0); // build
                w.Write(0); // revision
                w.Write(0UL); // publicKeyToken
            }
        );

        // FieldRef 0: Widget (TypeRef 24), local field index 3 (SharedTotal).
        Section(
            "fieldRefs",
            static w =>
            {
                w.Write(24);
                w.Write(3);
            }
        );
        Section("referencedAssemblies", static _ => { });
        Section(
            "attributeData",
            w =>
            {
                if (fixedBufferFixture)
                    w.Write((byte)0);
            }
        );
        Section(
            "attributeDataRange",
            w =>
            {
                if (fixedBufferFixture)
                {
                    w.Write(0x02000015u); // InnerPair models compiler-generated repeated storage.
                    w.Write(0u);
                    w.Write(0u);
                    w.Write(1u);
                }
            }
        );
        Section("unresolvedVirtualCallParameterTypes", static _ => { });
        Section("unresolvedVirtualCallParameterRanges", static _ => { });
        Section("windowsRuntimeTypeNames", static _ => { });
        Section("windowsRuntimeStrings", static _ => { });
        Section("exportedTypeDefinitions", static _ => { });

        stream.Position = 0;
        return (stream, methodKeys, flatMethods.Count, typeRecords.Count);
    }

    private static byte[] CreateWasmBinaryV29(
        int methodCount,
        int typeCount,
        uint staticFieldsOff,
        uint threadStaticFieldsOff,
        uint cctorFinishedOff,
        uint instanceSizeOff,
        uint elementSizeOff,
        uint vtableOff,
        uint methodRgctxOff,
        bool internalCallFixture,
        bool directInternalCall,
        bool noreturnAcceptFieldToken,
        bool spanFixture,
        bool runtimeTypeFixture,
        bool pinnableSpanFixture,
        bool fixedBufferFixture,
        bool memoryMoveFixture,
        bool spanElementsFixture,
        int classInitPattern,
        bool fieldRvaFixture,
        bool nativeCloneFixture
    )
    {
        var data = new byte[0x6000]; // Mapped at DataBase (0x10000..0x15FFF)
        void U32(uint va, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan((int)(va - DataBase)), value);
        void Words(uint va, params uint[] values)
        {
            for (var i = 0; i < values.Length; i++)
                U32(va + (uint)(i * 4), values[i]);
        }
        void Ascii(uint va, string text) => Encoding.ASCII.GetBytes(text + "\0").CopyTo(data, (int)(va - DataBase));

        static uint UsageToken(uint kind, uint index) => (kind << 29) | (index << 1) | 1u;

        // Function indices in the Wasm module:
        //   Imports:
        //     0: env::il2cpp_codegen_register (i32, i32, i32) -> ()
        //     1: env::__cxa_throw (i32, i32, i32) -> ()
        //     2: env::ext_unknown (i32) -> ()
        //   Defined Runtime Helpers:
        //     3: InitMetaVoid (i32) -> ()
        //     4: InitMetaInline (i32) -> (i32)
        //     5: RuntimeClassInit (i32) -> ()
        //     6: ObjectNew (i32) -> (i32)
        //     7: SZArrayNew (i32, i32) -> (i32)
        //     8: MemoryCopy (i32, i32, i32) -> (i32)
        //     9: MemoryZero (i32, i32, i32) -> (i32)
        //    10: ValueBox (i32, i32) -> (i32)
        //    11: ObjectUnbox (i32) -> (i32)
        //    12: IsInst (i32, i32) -> (i32)
        //    13: CastClass (i32, i32) -> (i32)
        //    14: GetTypeObjectCore (i32) -> (i32) [exported as il2cpp_type_get_object]
        //    15: GcWriteBarrier (i32, i32, i32) -> ()
        //    16: InterfaceLookup (i32, i32, i32) -> (i32)
        //    17: RaiseException (i32) -> ()
        //    18: RaiseNullRef () -> ()
        //    19: InvokerStub (i32, i32, i32, i32) -> ()
        //    20: RegistrationInit () -> ()
        //   Defined Managed Methods (starting at fn#21):
        //    21: Exception..ctor (this, msg, method) -> ()
        //    22: IntCallback..ctor (this, obj, methodPtr, method) -> ()
        //    23: IntCallback.Invoke (this, x, method) -> (i32)
        //    24: BaseWidget.Eval (this, x, method) -> (i32)
        //    25: Widget..ctor (this, count, method) -> ()
        //    26: Widget.Eval (this, x, method) -> (i32)
        //    27: Widget.Compute (this, x, method) -> (i32)
        //    28: Widget.AcceptFieldToken (handle, method) -> ()
        //    29: Widget.GuardStaticsAndTokens (delta, method) -> (i32)
        //    30: Widget.StandaloneClassInit (method) -> (i32)
        //    31: Widget.MutateFieldsAndBarriers (this, label, method) -> (i32)
        //    32: Widget.ConstructAndDispatch (baseW, compute, cb, method) -> (i32)
        //    33: Widget.ArraysBoxingCastsAndThrows (len, pairs, rawObj, method) -> (i32)
        //    34: Widget.MakePair (retBuf, x, y, method) -> ()
        //    35: Widget.SumPairViaStack (a, b, method) -> (i32)
        //    36: Widget.CallResolvedGeneric (v, method) -> (i32)
        //    37: Widget.CallAmbiguousGeneric (v, method) -> (i32)
        //    38: Widget.EscapedStackAndTrap (flag, method) -> (i32)
        //    39: GenericUtil.Identity_Shared (value, method) -> (i32)  <-- shared by Identity<int> and Identity<object>!

        // Indirect function table slots (1-based: slot k -> fn#(18 + k)):
        //   slot 1 -> fn#19 (InvokerStub)
        //   slot 2 -> fn#21 (Exception..ctor)
        //   slot 3 -> fn#22 (IntCallback..ctor)
        //   slot 4 -> fn#23 (IntCallback.Invoke)
        //   slot 5 -> fn#24 (BaseWidget.Eval)
        //   slot 6 -> fn#25 (Widget..ctor)
        //   slot 7 -> fn#26 (Widget.Eval)
        //   slot 8 -> fn#27 (Widget.Compute)
        //   slot 9 -> fn#28 (Widget.AcceptFieldToken)
        //   slot 10 -> fn#29 (Widget.GuardStaticsAndTokens)
        //   slot 11 -> fn#30 (Widget.StandaloneClassInit)
        //   slot 12 -> fn#31 (Widget.MutateFieldsAndBarriers)
        //   slot 13 -> fn#32 (Widget.ConstructAndDispatch)
        //   slot 14 -> fn#33 (Widget.ArraysBoxingCastsAndThrows)
        //   slot 15 -> fn#34 (Widget.MakePair)
        //   slot 16 -> fn#35 (Widget.SumPairViaStack)
        //   slot 17 -> fn#36 (Widget.CallResolvedGeneric)
        //   slot 18 -> fn#37 (Widget.CallAmbiguousGeneric)
        //   slot 19 -> fn#38 (Widget.EscapedStackAndTrap)
        //   slot 20 -> fn#39 (GenericUtil.Identity_Shared)

        // Strings in linear memory:
        const uint StrModuleName = 0x10100;
        const uint StrNullRefEx = 0x10120;
        const uint StrInvalidCastEx = 0x10140;
        Ascii(StrModuleName, "Demo.dll");
        Ascii(StrNullRefEx, "NullReferenceException");
        Ascii(StrInvalidCastEx, "InvalidCastException");
        if (internalCallFixture)
            Ascii(0x10160, "Demo.Widget::StandaloneClassInit()");

        // TypeReferences (37 entries at 0x10400, 8 bytes each; pointer array at 0x10300):
        static uint TypeRefVa(int index) => 0x10400u + (uint)(index * 8);
        var typeEntries = new TypeSpecEntry[]
        {
            new(Il2CppTypeEnum.IL2CPP_TYPE_VOID, 4, ValueType: true), // 0
            new(Il2CppTypeEnum.IL2CPP_TYPE_OBJECT, 1), // 1
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 2), // 2 ValueType
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 3), // 3 Enum
            new(Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN, 5, ValueType: true), // 4
            new(Il2CppTypeEnum.IL2CPP_TYPE_I4, 6, ValueType: true), // 5
            new(Il2CppTypeEnum.IL2CPP_TYPE_I8, 7, ValueType: true), // 6
            new(Il2CppTypeEnum.IL2CPP_TYPE_R4, 8, ValueType: true), // 7
            new(Il2CppTypeEnum.IL2CPP_TYPE_R8, 9, ValueType: true), // 8
            new(Il2CppTypeEnum.IL2CPP_TYPE_STRING, 10), // 9
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 11), // 10 Array
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 12), // 11 Type
            new(Il2CppTypeEnum.IL2CPP_TYPE_I, 13, ValueType: true), // 12 IntPtr
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 14, ValueType: true), // 13 RuntimeTypeHandle
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 15, ValueType: true), // 14 RuntimeMethodHandle
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 16, ValueType: true), // 15 RuntimeFieldHandle
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 17), // 16 Delegate
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 18), // 17 MulticastDelegate
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 19), // 18 Exception
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 20, ValueType: true), // 19 InnerPair
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 21, ValueType: true), // 20 OuterBox
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 22), // 21 ICompute
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 23), // 22 IntCallback
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 24), // 23 BaseWidget
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 25), // 24 Widget
            new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 26), // 25 GenericUtil
            new(Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY, TypeRefVa(5)), // 26 Int32[]
            new(Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY, TypeRefVa(19)), // 27 InnerPair[]
            new(Il2CppTypeEnum.IL2CPP_TYPE_I4, 6, ValueType: true, ByRef: true), // 28 ref Int32
            new(Il2CppTypeEnum.IL2CPP_TYPE_MVAR, 0), // 29 !0 (T)
            new(Il2CppTypeEnum.IL2CPP_TYPE_I4, 6, ValueType: true, Attrs: fieldRvaFixture ? (ushort)0x0116 : (ushort)0x0016), // 30 public static int, optional RVA
            new(Il2CppTypeEnum.IL2CPP_TYPE_I4, 6, ValueType: true, Attrs: 0x0006), // 31 public int
            new(Il2CppTypeEnum.IL2CPP_TYPE_STRING, 10, Attrs: 0x0006), // 32 public string
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 20, ValueType: true, Attrs: 0x0006), // 33 public InnerPair
            new(Il2CppTypeEnum.IL2CPP_TYPE_STRING, 10, Attrs: 0x0016), // 34 public static string
            new(Il2CppTypeEnum.IL2CPP_TYPE_I, 13, ValueType: true, Attrs: 0x0001), // 35 private IntPtr
            new(Il2CppTypeEnum.IL2CPP_TYPE_U1, 27, ValueType: true), // 36 Byte
            new(Il2CppTypeEnum.IL2CPP_TYPE_I2, 28, ValueType: true), // 37 Int16
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 29, ValueType: true), // 38 PaddedRecord
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 30, ValueType: true), // 39 ExplicitRecord
            new(Il2CppTypeEnum.IL2CPP_TYPE_U1, 27, ValueType: true, Attrs: 0x0006), // 40 public byte
            new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 31, ValueType: true), // 41 PackedQuad
            new(Il2CppTypeEnum.IL2CPP_TYPE_I2, 28, ValueType: true, Attrs: 0x0006), // 42 public short
            new(Il2CppTypeEnum.IL2CPP_TYPE_OBJECT, 1, Attrs: 0x0001), // 43 private object
        };

        if (spanFixture)
        {
            typeEntries =
            [
                .. typeEntries,
                new(
                    pinnableSpanFixture ? Il2CppTypeEnum.IL2CPP_TYPE_CLASS : Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE,
                    32,
                    ValueType: !pinnableSpanFixture
                ), // 44 ByReference<T> or Pinnable<T>
                new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 33, ValueType: true), // 45 ReadOnlySpan<T>
                new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, 34), // 46 ThrowHelper
                new(Il2CppTypeEnum.IL2CPP_TYPE_VAR, 2), // 47 ByReference<T>.T
                new(Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST, 0x11500, ValueType: !pinnableSpanFixture, Attrs: 1), // 48 ByReference<Span.T> or Pinnable<Span.T>
                new(Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST, 0x11510, ValueType: true), // 49 ReadOnlySpan<Span.T>
                new(Il2CppTypeEnum.IL2CPP_TYPE_VAR, 3), // 50 ReadOnlySpan<T>.T
                fieldRvaFixture ? new(Il2CppTypeEnum.IL2CPP_TYPE_PTR, TypeRefVa(0)) : new(Il2CppTypeEnum.IL2CPP_TYPE_VAR, 3, ByRef: true), // 51 void* or ref ReadOnlySpan<T>.T
            ];
            Words(0x11500, TypeRefVa(44), 0x11530, 0, 0);
            Words(0x11510, TypeRefVa(45), 0x11530, 0, 0);
            Words(0x11530, 1, 0x11550);
            Words(0x11550, TypeRefVa(50));
            if (!runtimeTypeFixture)
            {
                typeEntries = [.. typeEntries, new(Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST, 0x11560, ValueType: true, Attrs: 6)];
                Words(0x11560, TypeRefVa(45), 0x11580, 0, 0);
                Words(0x11580, 1, 0x11590);
                Words(0x11590, TypeRefVa(5));
            }
        }

        if (runtimeTypeFixture)
        {
            var first = spanFixture ? 35u : 32u;
            typeEntries =
            [
                .. typeEntries,
                new(Il2CppTypeEnum.IL2CPP_TYPE_CHAR, first, ValueType: true, Attrs: 1),
                new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, first + 1),
                new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, first + 2, ValueType: true),
                new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, first + 3),
                new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, first + 4),
                new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, first + 5),
            ];
            if (spanFixture)
            {
                typeEntries =
                [
                    .. typeEntries,
                    new(Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE, 41, ValueType: true),
                    new(Il2CppTypeEnum.IL2CPP_TYPE_VAR, 4, Attrs: 6),
                    new(Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST, 0x11560, ValueType: true),
                ];
                Words(0x11560, TypeRefVa(58), 0x11580, 0, 0);
                Words(0x11580, 1, 0x11590);
                Words(0x11590, TypeRefVa(59));
            }
        }

        if (fixedBufferFixture)
            typeEntries = [.. typeEntries, new(Il2CppTypeEnum.IL2CPP_TYPE_CLASS, (uint)(typeCount - 1))];
        if (spanElementsFixture)
        {
            var genericArgument = typeEntries.Length;
            typeEntries =
            [
                .. typeEntries,
                new(Il2CppTypeEnum.IL2CPP_TYPE_MVAR, 1),
                new(Il2CppTypeEnum.IL2CPP_TYPE_MVAR, 1, ByRef: true),
                new(Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST, 0x11600, ValueType: true),
            ];
            Words(0x11600, TypeRefVa(45), 0x11620, 0, 0);
            Words(0x11620, 1, 0x11630);
            Words(0x11630, TypeRefVa(genericArgument));
        }
        for (var i = 0; i < typeEntries.Length; i++)
        {
            var e = typeEntries[i];
            U32(0x10300u + (uint)(i * 4), TypeRefVa(i));
            var valBits = (uint)e.Attrs | ((uint)e.Kind << 16) | (e.ByRef ? 1u << 29 : 0u) | (e.ValueType ? 1u << 31 : 0u);
            Words(TypeRefVa(i), e.Data, valBits);
        }

        // GenericInstances (2 entries: <int> at 0x10700, <object> at 0x10710; argv at 0x10720, 0x10724; ptrs at 0x10730):
        Words(0x10720, TypeRefVa(5)); // [Int32]
        Words(0x10724, TypeRefVa(1)); // [Object]
        Words(0x10700, 1, 0x10720);
        Words(0x10710, 1, 0x10724);
        Words(0x10730, 0x10700, 0x10710);

        // MethodSpecs (2 entries at 0x10750: Identity<int> and Identity<object>, MethodDef = methodCount - 2):
        var identityMethodDefIdx = (uint)(
            methodCount
            - (
                spanFixture
                    ? runtimeTypeFixture
                        ? 6
                        : 5
                    : 2
            )
        );
        Words(0x10750, identityMethodDefIdx, uint.MaxValue, 0);
        Words(0x1075C, identityMethodDefIdx, uint.MaxValue, 1);

        // GenericMethodFunctionsDefinitions (2 entries at 0x10770: (genericMethodIndex, methodIndex, invokerIndex, adjustorThunkIndex)):
        // Both Identity<int> and Identity<object> point to genericMethodPointers[0] (slot 20 -> fn#39)!
        Words(0x10770, 0, 0, 0, uint.MaxValue);
        Words(0x10780, 1, 0, 0, uint.MaxValue);
        Words(0x10790, 20); // GenericMethodPointers[0] = table slot 20 (fn#39)
        Words(0x107A0, 1); // InvokerPointers[0] = table slot 1 (fn#19)

        // FieldOffsetPointers (typeCount pointers at 0x10800; field offset arrays at 0x10900):
        // TypeDef indices:
        //  14: RuntimeTypeHandle (1 field: +8), 15: RuntimeMethodHandle (+8), 16: RuntimeFieldHandle (+8)
        //  20: InnerPair (2 fields: +8, +12), 21: OuterBox (2 fields: +8, +16)
        //  24: BaseWidget (1 field: +8)
        //  25: Widget (5 fields: +12, +16, +20, static +0, static +4)
        Words(0x10900, 8);
        Words(0x10910, 8, 12);
        Words(0x10920, 8, 16);
        Words(0x10930, 8);
        Words(0x10940, 12, 16, 20, 0, 4, uint.MaxValue);
        if (spanFixture && !runtimeTypeFixture)
            U32(0x10958, 28);
        Words(0x10960, 8, 12, 16, 20, 32); // Il2CppDelegate invocation fields.
        Words(0x10980, 8, 12);
        Words(0x10990, 8);
        Words(0x109A0, 8, 9, 10);
        Words(0x109B0, 0); // IntCallback.Tag is the first static field.
        U32(0x10800 + 14 * 4, 0x10900);
        U32(0x10800 + 15 * 4, 0x10900);
        U32(0x10800 + 16 * 4, 0x10900);
        U32(0x10800 + 17 * 4, 0x10960);
        U32(0x10800 + 20 * 4, 0x10910);
        U32(0x10800 + 21 * 4, 0x10920);
        U32(0x10800 + 23 * 4, 0x109B0);
        U32(0x10800 + 24 * 4, 0x10930);
        U32(0x10800 + 25 * 4, 0x10940);
        U32(0x10800 + 29 * 4, 0x10980);
        U32(0x10800 + 30 * 4, 0x10990);
        U32(0x10800 + 31 * 4, 0x109A0);

        if (spanFixture)
        {
            U32(0x10800 + 32 * 4, 0x10900);
            U32(0x10800 + 33 * 4, pinnableSpanFixture ? 0x109D0u : 0x10910u);
            if (pinnableSpanFixture)
                Words(0x109D0, 8, 12, 16);
        }

        if (runtimeTypeFixture)
        {
            Words(0x109C0, 8, 12);
            U32(0x10800 + 10 * 4, 0x109C0);
            U32(0x10800 + 6 * 4, 0x10900);
            if (spanFixture)
                U32(0x10800 + 41 * 4, 0x10900);
        }

        // TypeDefinitionSizes (typeCount pointers at 0x10A00; 16-byte structs at 0x10B00):
        uint[] instanceSizes =
        [
            8,
            8,
            8,
            8,
            9,
            9,
            12,
            16,
            12,
            16,
            16,
            16,
            16,
            12,
            12,
            12,
            12,
            36,
            36,
            16,
            16,
            20,
            8,
            36,
            12,
            28,
            8,
            9,
            10,
            16,
            16,
            12,
        ];
        if (spanFixture && !runtimeTypeFixture)
            instanceSizes[25] = pinnableSpanFixture ? 40u : 36u;
        for (var i = 0; i < typeCount; i++)
        {
            var szVa = 0x10B00u + (uint)(i * 16);
            U32(0x10A00u + (uint)(i * 4), szVa);
            var instSz =
                i < instanceSizes.Length ? instanceSizes[i]
                : i == 32 ? 12u
                : i == 33
                    ? pinnableSpanFixture ? 20u
                        : 16u
                : 8u;
            var staticSz = i switch
            {
                23 => 4u,
                25 => 8u,
                _ => 0u,
            };
            Words(szVa, instSz, instSz > 8 ? instSz - 8 : 4u, staticSz, 0);
        }

        // ModuleMethodPointers (methodCount words at 0x10F00) & InvokerIndices (methodCount ints at 0x11000):
        // MethodDef indices in Demo.dll:
        //   0: Exception..ctor          -> slot 2
        //   1: ICompute.Compute         -> 0 (abstract)
        //   2: IntCallback..ctor        -> slot 3
        //   3: IntCallback.Invoke       -> slot 4
        //   4: BaseWidget.Eval          -> slot 5
        //   5: BaseWidget.AbstractPing  -> 0 (abstract)
        //   6: Widget..ctor             -> slot 6
        //   7: Widget.Eval              -> slot 7
        //   8: Widget.Compute           -> slot 8
        //   9: Widget.AcceptFieldToken  -> slot 9
        //  10: Widget.GuardStaticsAndTokens -> slot 10
        //  11: Widget.StandaloneClassInit -> slot 11
        //  12: Widget.MutateFieldsAndBarriers -> slot 12
        //  13: Widget.ConstructAndDispatch -> slot 13
        //  14: Widget.ArraysBoxingCastsAndThrows -> slot 14
        //  15: Widget.MakePair          -> slot 15
        //  16: Widget.SumPairViaStack   -> slot 16
        //  17: Widget.CallResolvedGeneric -> slot 17
        //  18: Widget.CallAmbiguousGeneric -> slot 18
        //  19: Widget.EscapedStackAndTrap -> slot 19
        //  20: GenericUtil.Identity     -> 0 (open generic definition)
        uint[] methodSlots = [2, 0, 3, 4, 5, 0, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 0];
        for (var i = 0; i < methodCount; i++)
        {
            var slot = i < methodSlots.Length ? methodSlots[i] : 0u;
            U32(0x10F00u + (uint)(i * 4), slot);
            U32(0x11000u + (uint)(i * 4), slot == 0 ? uint.MaxValue : 0u);
        }

        // RGCTX for GenericUtil.Identity (token = 0x06000001 + identityMethodDefIdx):
        // RgctxRanges[0] at 0x11100: (token = 0x06000015, start = 0, length = 1)
        // Rgctxs[0] at 0x11110: (type = IL2CPP_RGCTX_DATA_CLASS (2), definitionPtr = 0x11120)
        // RgctxDefinitionData at 0x11120: TypeIndex = 29 (!0 = T)
        Words(0x11100, 0x06000001u + identityMethodDefIdx, 0, 1);
        Words(0x11110, 2, 0x11120);
        Words(0x11120, 29);

        // Il2CppCodeGenModule at 0x11200, pointer array at 0x11280:
        Words(0x11200, StrModuleName, (uint)methodCount, 0x10F00, 0, 0, 0x11000, 0, 0, 1, 0x11100, 1, 0x11110, 0, 0, 0, 0x11400, 0x11300);
        Words(0x11280, 0x11200);

        // Il2CppCodeRegistration at 0x11300 (15 words for v29.0):
        Words(0x11300, 0, 0, 1, 0x10790, 0, 1, 0x107A0, 0, 0, 0, 0, 0, 0, 1, 0x11280);

        // Il2CppMetadataRegistration at 0x11400:
        Words(
            0x11400,
            0,
            0,
            2,
            0x10730,
            2,
            0x10770,
            (uint)typeEntries.Length,
            0x10300,
            2,
            0x10750,
            (uint)typeCount,
            0x10800,
            (uint)typeCount,
            0x10A00,
            0,
            0,
            0
        );

        // Late-binding MetadataUsages at 0x14000+:
        // Kinds: 1 = TypeInfo, 2 = Il2CppType, 3 = MethodDef, 4 = FieldInfo, 5 = StringLiteral, 6 = MethodRef
        U32(UsageStringHello, UsageToken(5, 0));
        U32(UsageTypeWidget, UsageToken(1, 24));
        U32(UsageTypeInnerPair, UsageToken(1, 19));
        U32(UsageTypeIntArray, UsageToken(1, 26));
        U32(UsageTypeInt32, UsageToken(1, 5));
        U32(UsageTypeICompute, UsageToken(1, 21));
        U32(UsageTypeIntCallback, UsageToken(1, 22));
        U32(UsageTypeException, UsageToken(1, 18));
        U32(UsageIl2CppTypeWidget, UsageToken(2, 24));
        U32(UsageFieldWidgetSharedTotal, UsageToken(4, 0));
        U32(UsageFieldRvaSharedTotal, UsageToken(7, 0));
        U32(UsageMethodWidgetEval, UsageToken(3, 7)); // Widget.Eval
        U32(UsageMethodGenericInt, UsageToken(6, 0)); // MethodSpec 0: Identity<int>
        U32(UsageMethodGenericObj, UsageToken(6, 1)); // MethodSpec 1: Identity<object>

        return AssembleWasmModule(
            data,
            staticFieldsOff,
            threadStaticFieldsOff,
            cctorFinishedOff,
            instanceSizeOff,
            elementSizeOff,
            vtableOff,
            methodRgctxOff,
            StrNullRefEx,
            StrInvalidCastEx,
            internalCallFixture,
            directInternalCall,
            noreturnAcceptFieldToken,
            memoryMoveFixture,
            classInitPattern,
            nativeCloneFixture
        );
    }
}
