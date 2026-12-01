using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Plugin.Morax;

namespace Il2CppInspector.Plugin.HYG;

internal static class HygRuntimeHeaders
{
    // Class::FromTypeDefinition (0x18000B450), GetMethods (0x180DAC7D0), and static field reads (0x180DDC305).
    private const string ClassBody = """
            const Il2CppImage* image;
            uint8_t reserved08[8];
            uint8_t flags10;
            uint8_t flags11;
            uint8_t rank;
            uint8_t reserved13;
            uint16_t interface_offsets_count;
            uint16_t interfaces_count;
            uint16_t vtable_count;
            uint16_t instance_size;
            uint8_t reserved1C[8];
            uint32_t flags;
            uint8_t reserved28[16];
            void* static_fields;
            uint8_t reserved40[8];
            Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
            Il2CppClass* klass;
            Il2CppClass* declaringType;
            FieldInfo* fields;
            Il2CppClass* element_class;
            Il2CppClass* castClass;
            Il2CppClass** implementedInterfaces;
            const MethodInfo** methods;
            uint8_t reserved88[8];
            const void* typeMetadataHandle;
            uint8_t reserved98[8];
            Il2CppGenericClass* generic_class;
            Il2CppClass* parent;
            const Il2CppInteropData* interopData;
            Il2CppType this_arg;
            uint64_t nameIdentifier;
            EventInfo* events;
            Il2CppType byval_arg;
            uint8_t reservedE8[8];
            const PropertyInfo* properties;
            uint64_t namespaceIdentifier;
            const void* genericContainer;
            uint8_t reserved108[4];
            uint32_t thread_static_fields_offset;
            uint16_t element_size;
            uint16_t method_count;
            uint16_t thread_static_fields_size;
            uint16_t field_count;
            uint16_t event_count;
            uint16_t static_fields_size;
            uint8_t reserved11C[2];
            uint16_t native_size;
            uint16_t property_count;
            uint16_t nested_type_count;
            uint8_t minimumAlignment;
            uint8_t reserved125;
            uint8_t packingSize;
            uint8_t reserved127;
        """;

    // The initialization at 0x180DDC5F0 uses direct tables, and 0x180DB1280 builds encoded assembly records.
    private static readonly (string Name, string Body)[] Records =
    [
        ("Il2CppClass_0", ClassBody),
        ("Il2CppClass_1", ""),
        ("Il2CppClass", ClassBody + "\n    VirtualInvokeData vtable[1];"),
        // SetupMethods (0x180E3CC0A) allocates 0x40 bytes and fills the method record.
        (
            "MethodInfo",
            """
                InvokerMethod invoker_method;
                Il2CppMethodPointer methodPointer;
                const void* methodMetadataHandle;
                Il2CppMethodPointer virtualMethodPointer;
                const void* genericHandle;
                Il2CppClass* klass;
                uint16_t flags;
                uint16_t iflags;
                uint16_t slot;
                uint8_t parameters_count;
                uint8_t bitflags;
                void* details;
            """
        ),
        // SetupFields (0x180E2EB40) stores the encoded type, name, parent, and offset in that order.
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
        ("Il2CppCodeRegistration", null),
        ("Il2CppMetadataRegistration", null),
        ("Il2CppImage", null),
        ("Il2CppAssembly", null),
        ("Il2CppAssemblyName", null),
        ("PropertyInfo", null),
        ("EventInfo", null),
    ];

    internal static UnityHeaders GetHeaders() =>
        UnityHeaders.ForPlugin(new("2021.2.0"), new("2022.3.43f1"), static text => MoraxPlugin.ApplyRuntimeRecords(text, Records));
}
