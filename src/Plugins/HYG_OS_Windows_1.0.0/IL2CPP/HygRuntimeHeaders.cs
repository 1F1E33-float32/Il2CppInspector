using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Plugin.Morax;

namespace Il2CppInspector.Plugin.HYG;

internal static class HygRuntimeHeaders
{
    // Class::FromTypeDefinition 0x18000B450; class initialization 0x180E2CF30.
    private const string ClassBody = """
        const Il2CppImage* image;
        void* gc_desc;
        uint8_t initialization[2];
        uint8_t rank;
        uint8_t typeHierarchyDepth;
        uint16_t interface_offsets_count;
        uint16_t interfaces_count;
        uint16_t vtable_count;
        uint16_t instance_size;
        uint32_t reserved1C;
        uint32_t reserved20;
        uint32_t flags;
        uint32_t initializationExceptionGCHandle;
        uint32_t reserved2C;
        Il2CppClass** typeHierarchy;
        void* static_fields;
        const Il2CppRGCTXData* rgctx_data;
        Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
        Il2CppClass* klass;
        Il2CppClass* parent;
        FieldInfo* fields;
        Il2CppClass* element_class;
        Il2CppClass* castClass;
        Il2CppClass** implementedInterfaces;
        const MethodInfo** methods;
        uint64_t reserved88;
        const void* typeMetadataHandle;
        uint64_t reserved98;
        Il2CppGenericClass* generic_class;
        Il2CppClass* declaringType;
        const Il2CppInteropData* interopData;
        Il2CppType this_arg;
        uint64_t nameIdentifier;
        uint64_t reservedD0;
        Il2CppType byval_arg;
        uint64_t reservedE8;
        uint64_t reservedF0;
        uint64_t namespaceIdentifier;
        const void* genericContainer;
        uint32_t reserved108;
        int32_t thread_static_fields_offset;
        uint16_t actualSize;
        uint16_t method_count;
        uint16_t thread_static_fields_size;
        uint16_t field_count;
        uint16_t nested_type_count;
        uint16_t static_fields_size;
        uint16_t reserved11C;
        uint16_t native_size;
        uint16_t property_count;
        uint16_t event_count;
        uint8_t minimumAlignment;
        uint8_t recursionDepth;
        uint8_t packingSize;
        uint8_t reserved127;
        """;

    private static readonly (string Name, string Body)[] Records =
    [
        ("Il2CppClass_0", ClassBody),
        ("Il2CppClass_1", ""),
        ("Il2CppClass", ClassBody + "\nVirtualInvokeData vtable[1];"),
        ("Il2CppClass_Merged", ClassBody + "\nVirtualInvokeData vtable[1];"),
        // Method construction 0x180007A80 allocates 0x40 bytes and defers signature details.
        (
            "MethodInfo",
            """
            InvokerMethod invoker_method;
            Il2CppMethodPointer methodPointer;
            const void* methodMetadataHandle;
            Il2CppMethodPointer virtualMethodPointer;
            const void* genericHandle;
            Il2CppClass* klass;
            uint16_t slot;
            uint16_t flags;
            uint16_t iflags;
            uint8_t parameters_count;
            uint8_t bitflags;
            void* details;
            """
        ),
        // GlobalMetadata::Initialize 0x180DDC5F0 reads the kind at +0xA in 16-byte native type records.
        (
            "Il2CppType",
            """
            union
            {
                void* dummy;
                const void* metadataHandle;
                const Il2CppType* type;
                Il2CppArrayType* array;
                Il2CppGenericClass* generic_class;
            } data;
            uint16_t attrs;
            uint8_t type;
            uint8_t modifiers;
            uint8_t enumType;
            uint8_t reserved[3];
            """
        ),
        // SetupFields 0x180E2EB40 keeps encoded type/parent/offset values in 32-byte records.
        (
            "FieldInfo",
            """
            uint64_t encodedType;
            uint64_t nameIdentifier;
            uint64_t encodedParent;
            uint32_t encodedOffset;
            uint32_t reserved;
            """
        ),
        ("Il2CppCodeRegistration", null),
        ("Il2CppMetadataRegistration", null),
        ("Il2CppImage", null),
        ("Il2CppAssembly", null),
        ("Il2CppAssemblyName", null),
        ("PropertyInfo", null),
        ("EventInfo", null),
    ];

    internal static UnityHeaders GetHeaders() =>
        UnityHeaders.ForPlugin(new("2022.3.43f1"), new("2022.3.43f1"), static text => MoraxPlugin.ApplyRuntimeRecords(text, Records));
}
