namespace Il2CppInspector;

internal static class ZzzRuntimeHeaders
{
    // 0x1A1A73388 creates the 0xD0-byte class prefix; 0x1802B7D70 fills its vtable and RGCTX data.
    private const string ClassPrefix = """
        const Il2CppImage* image;
        void* gc_desc;
        const Il2CppTypeDefinition* typeDefinition;
        const Il2CppRGCTXData* rgctx_data;
        Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
        Il2CppGenericClass* generic_class;
        Il2CppClass** nestedTypes;
        void* static_fields;
        PropertyInfo* properties;
        EventInfo* events;
        const char* name;
        const MethodInfo** methods;
        Il2CppClass** implementedInterfaces;
        uint64_t cctor_thread;
        Il2CppClass** typeHierarchy;
        FieldInfo* fields;
        Il2CppType byval_arg;
        Il2CppType this_arg;
        uint32_t declaringType; // class-pool relative offset; add the pool base to decode
        uint32_t token;
        uint32_t castClass; // class-pool relative offset
        uint32_t flags;
        uint32_t parent; // class-pool relative offset
        uint32_t element_class; // class-pool relative offset
        uint16_t instance_size;
        uint16_t static_fields_size;
        int16_t native_size; // marshal size; -1 means unavailable
        int16_t thread_static_fields_offset; // thread-static storage slot; -1 means unassigned
        uint16_t element_size;
        uint16_t method_count;
        uint16_t vtable_count;
        uint16_t interface_offsets_count;
        uint8_t typeHierarchyDepth;
        uint8_t thread_static_fields_size;
        uint8_t cctor_started;
        uint8_t cctor_finished;
        uint8_t type_flags; // bits 4-6 store log2(instance alignment)
        uint8_t init_flags;
        uint8_t runtime_flags;
        uint8_t unknown_CF;
        """;

    internal static readonly (string Name, string Body)[] Records =
    [
        (
            "Il2CppType",
            """
            uint64_t data;
            uint16_t attrs;
            uint8_t type;
            uint8_t bits;
            uint32_t reserved_0C;
            """
        ),
        (
            "FieldInfo",
            """
            // 0x1802B7810 initializes these 0x20-byte records.
            const char* name; // encoded pointer: subtract 0x55D4B2DD13E74BB3 before dereferencing
            const Il2CppType* type; // encoded pointer: XOR 0x509DE2D74ED5EF79 before dereferencing
            Il2CppClass* parent; // encoded pointer: XOR 0x3C8C283B38334754 before dereferencing
            uint32_t token; // subtract 0x595459D2
            int32_t offset; // XOR 0x76BD8C98; decoded high byte selects the storage region
            """
        ),
        (
            "PropertyInfo",
            """
            // 0x1802B9D10 initializes these 0x28-byte records.
            const MethodInfo* get; // encoded pointer: subtract 0x24C1E7FB766AFC2C before dereferencing
            const char* name; // encoded pointer: subtract 0x20B0BF861D9BAA61 before dereferencing
            Il2CppClass* parent; // encoded pointer: subtract 0x62BD9D3D71826676 before dereferencing
            const MethodInfo* set; // encoded pointer: subtract 0x2F7F49BA60218B44 before dereferencing
            uint32_t attrs; // subtract 0x35E60FC1
            uint32_t token; // XOR 0x2626C9C3
            """
        ),
        (
            "EventInfo",
            """
            // 0x1802B9850 initializes these 0x38-byte records.
            const Il2CppType* eventType; // encoded pointer: XOR 0x4F80DD492261D62B before dereferencing
            const MethodInfo* raise; // encoded pointer: subtract 0x56C12B15615E160F before dereferencing
            const char* name; // encoded pointer: XOR 0x7143E75212602B15 before dereferencing
            Il2CppClass* parent; // encoded pointer: XOR 0x2BDD918014B534F8 before dereferencing
            const MethodInfo* add; // encoded pointer: XOR 0x62CBA3943A9FDEB3 before dereferencing
            const MethodInfo* remove; // encoded pointer: subtract 0x46D9C997340B5F08 before dereferencing
            uint32_t token; // XOR 0x6CC7C344
            uint32_t reserved_34;
            """
        ),
        (
            "ParameterInfo",
            """
            // 0x1802CC030 builds the parameter array stored in the MethodInfo metadata cache.
            const Il2CppType* parameter_type;
            const char* name;
            int32_t position;
            uint32_t token;
            """
        ),
        (
            "MethodInfo",
            """
            // 0x1802B91A0 initializes these 0x40-byte records.
            Il2CppMethodPointer methodPointer;
            Il2CppClass* klass;
            int32_t methodDefinitionIndex;
            uint32_t reserved_14;
            InvokerMethod invoker_method;
            // Definitions store an index; inflated methods store a pointer.
            union
            {
                const Il2CppGenericMethod* genericMethod;
                struct
                {
                    int32_t genericContainerIndex;
                    uint32_t reserved_24;
                };
            };
            uint32_t token;
            uint16_t flags;
            uint16_t iflags;
            uint16_t slot;
            uint8_t parameters_count;
            uint8_t runtime_flags;
            uint32_t reserved_34;
            // 0x1802CC030: cache +0 name XOR 0x56DD56E550283CC0, +8 parameters XOR 0x1FAE40AE2F26C1E8,
            // +0x10 return type stored as pointer + 0x11659003272048F2.
            void* metadata_cache;
            """
        ),
        (
            "Il2CppAssemblyName",
            """
            // 0x1802A7AA0 normalizes the runtime name; 0x19F83A850 consumes its flags, hash algorithm, version and token.
            // The runtime name contains no full public-key pointer.
            uint32_t encodedMinor; // stored = value + 0x2A86DD4C
            uint32_t reserved_04;
            uint64_t encodedName; // stored = pointer ^ 0x1B28953038662674
            uint64_t encodedCulture; // stored = pointer ^ 0x330A35EA02ECEBBD
            uint32_t encodedFlags; // stored = value + 0x62393482
            uint32_t encodedBuild; // stored = value ^ 0x230911F4
            uint32_t encodedMajor; // stored = value ^ 0x52178EC2
            uint32_t encodedHashAlg; // stored = value ^ 0x2136525D
            uint32_t encodedRevision; // stored = value ^ 0x52FE6BE5
            uint32_t encodedHashLen; // stored = value ^ 0x1E33823A
            uint8_t public_key_token[8];
            """
        ),
        (
            "Il2CppAssembly",
            """
            // 0x1802D8900 uses +0 as the assembly token when looking up custom attributes.
            uint32_t encodedToken; // stored = value + 0x6869BABC
            uint32_t encodedReferencedAssemblyStart; // stored = value + 0x42177B2D
            uint64_t encodedImage; // stored = pointer + 0x3A6D74074E45C331
            Il2CppAssemblyName aname;
            uint32_t encodedReferencedAssemblyCount; // stored = value ^ 0x3AB3A0A5
            uint32_t reserved_4C;
            """
        ),
        (
            "Il2CppImage",
            """
            // 0x1802D8900 reads attribute ranges; 0x1802C1F90 reads the ordinary and exported type ranges.
            uint64_t encodedNameNoExt; // stored = pointer ^ 0x49BC470820EBD13C
            uint64_t encodedCodeGenModule; // stored = pointer + 0x16BB7CC65CF38326
            uint64_t encodedNameToClassHashTable; // stored = pointer ^ 0x437FD5AD708653F1
            uint32_t encodedTypeCount; // stored = value ^ 0x3573DDDD
            uint32_t encodedCustomAttributeCount; // stored = value + 0x5F7C950B
            uint32_t encodedToken; // stored = value + 0x6FB86A65
            uint32_t encodedEntryPointIndex; // stored = value ^ 0x375F3930
            uint32_t encodedExportedTypeStart; // stored = value ^ 0x1016CB97
            uint32_t reserved_2C;
            uint64_t encodedAssembly; // stored = pointer + 0x262B66EB04896C25
            uint32_t encodedTypeStart; // stored = value ^ 0x5B9D7FAC
            uint32_t encodedCustomAttributeStart; // stored = value + 0x4B6B4ED8
            uint32_t encodedExportedTypeCount; // stored = value + 0x16472B37
            uint32_t reserved_44;
            uint64_t encodedName; // stored = pointer + 0x7FA1DE0700EDC575
            uint64_t encodedInvokerIndices; // stored = pointer + 0x3FB379BE585C2D8C
            """
        ),
        (
            "Il2CppTokenIndexMethodTuple",
            """
            // 0x1802CEEB0 matches duplicate-token generic wrappers using the last two indices.
            uint32_t token;
            int32_t index;
            int32_t methodInfoUsageIndex; // slot in UsageRegistration+0x28
            int32_t methodSpecIndex;
            """
        ),
        (
            "Il2CppClass",
            ClassPrefix
                + "\nIl2CppMethodPointer vtable[0]; // runtime_flags bit 0x08 adds const MethodInfo* method[vtable_count] after these pointers"
        ),
        ("Il2CppClass_0", ClassPrefix),
        (
            "Il2CppCodeRegistration",
            """
            // 0x180A489A0 registers this record; 0x1802A9110 reads its encoded counts.
            uint32_t encodedCustomAttributeCount; // subtract 0x05A00DB3
            uint32_t unknown_04;
            uint64_t unknown_08;
            const Il2CppInteropData* interopData; // 0x38-byte records
            uint64_t runtimeRecords_18;
            uint64_t unknown_20;
            const Il2CppMethodPointer* genericAdjustorThunks;
            const Il2CppCodeGenModule** codeGenModules;
            const InvokerMethod* invokerPointers;
            uint32_t encodedGenericMethodPointersCount; // XOR 0x67D222FF
            uint32_t encodedCodeGenModulesCount; // subtract 0x4DED73AE
            const Il2CppMethodPointer* genericMethodPointers;
            const Il2CppMethodPointer* customAttributeGenerators;
            uint32_t encodedInteropDataCount; // XOR 0x4A669320
            uint32_t unknown_5C;
            const Il2CppMethodPointer* reversePInvokeWrappers;
            uint32_t encodedInvokerPointersCount; // XOR 0x21C63EAE
            uint32_t unknown_6C;
            const Il2CppMethodPointer* unresolvedVirtualCallPointers;
            uint32_t unknown_78;
            uint32_t unknown_7C;
            uint64_t unknown_80;
            uint32_t encodedUnresolvedVirtualCallCount; // subtract 0x71857A25
            uint32_t unknown_8C;
            uint32_t encodedRuntimeRecordsCount; // subtract 0x4DEF44DC
            uint32_t unknown_94;
            """
        ),
        (
            "Il2CppMetadataRegistration",
            """
            // 0x1A1A73388 reads types and native sizes; 0x1802C0580 selects static storage.
            uint64_t unknown_00;
            uint32_t encodedTypesCount; // subtract 0x29A3BFDC
            uint32_t unknown_0C;
            uint64_t unknown_10;
            uint32_t unknown_18;
            uint32_t unknown_1C;
            uint64_t unknown_20;
            const Il2CppArrayType* arrayTypes;
            const uint16_t* nativeSizes; // indexed by layout group; 0xFFFF sentinel
            uint32_t encodedGlobalStaticStorageSize; // tag 4 allocation size; XOR 0x01C87973
            uint32_t unknown_3C;
            const Il2CppType* types;
            void* globalStaticStorage; // tag 2
            uint64_t unknown_50;
            uint64_t unknown_58;
            uint64_t unknown_60;
            void** globalStaticStorageSlot; // tag 4; allocation result stored here
            uint32_t unknown_70;
            uint32_t unknown_74;
            uint64_t unknown_78;
            uint32_t unknown_80;
            uint32_t encodedGenericInstsCount; // XOR 0x38614E5B
            uint64_t unknown_88;
            uint32_t unknown_90;
            uint32_t unknown_94;
            const Il2CppGenericInst* genericInsts;
            """
        ),
        (
            "Il2CppCodeGenModule",
            """
            // 0x1802B7D70 reads RGCTX ranges; all 175 modules' range ends agree with the definition count.
            uint32_t encodedRgctxsCount; // XOR 0x7B1F80FB
            uint32_t reserved_04;
            const Il2CppMethodPointer* methodPointers;
            const Il2CppTokenAdjustorThunkPair* adjustorThunks;
            const char* moduleName;
            uint32_t encodedRgctxRangesCount; // XOR 0x0237C791
            uint32_t encodedModuleIndex; // XOR 0x51739CBF; selects the metadata invoker slice
            const Il2CppRGCTXDefinition* rgctxs;
            const Il2CppTokenRangePair* rgctxRanges;
            uint64_t unknown_38;
            uint32_t encodedMethodPointerCount; // subtract 0x72B71C28; checked against all 175 method-token ranges
            uint32_t encodedReversePInvokeWrapperCount; // XOR 0x656C942A
            const Il2CppTokenIndexMethodTuple* reversePInvokeWrapperIndices;
            uint64_t unknown_50;
            uint32_t encodedAdjustorThunksCount; // XOR 0x03D272CF
            uint32_t reserved_5C;
            """
        ),
    ];
}
