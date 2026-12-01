using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Plugin.Morax;

namespace Il2CppInspector.Plugin.HYG;

internal static class HygRuntimeHeaders
{
    // Class::FromTypeDefinition 0x180022BF0 and SetupFields/Methods 0x180E2E8F0 / 0x180007A50.
    private const string ClassBody = """
            const Il2CppImage* image;
            uint8_t reserved08[8];
            uint8_t initialization_flags[2];
            uint8_t rank;
            uint8_t reserved13;
            uint16_t instance_size;
            uint16_t interfaces_count;
            uint16_t interface_offsets_count;
            uint16_t vtable_count;
            uint32_t flags;
            uint32_t cctor_finished_or_no_cctor;
            uint8_t initialization[12];
            void* static_fields;
            Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
            uint8_t reserved40[8];
            const Il2CppRGCTXData* rgctx_data;
            Il2CppClass* klass;
            Il2CppClass* castClass;
            Il2CppClass** implementedInterfaces;
            FieldInfo* fields;
            Il2CppClass* parent;
            Il2CppClass* element_class;
            const MethodInfo** methods;
            uint8_t reserved88[8];
            const Il2CppInteropData* interopData;
            Il2CppClass** nestedTypes;
            Il2CppType byval_arg;
            uint8_t reservedB0[8];
            const void* typeMetadataHandle;
            Il2CppType this_arg;
            uint64_t nameIdentifier;
            const PropertyInfo* properties;
            uint64_t namespaceIdentifier;
            Il2CppClass* declaringType;
            Il2CppGenericClass* generic_class;
            EventInfo* events;
            const void* genericContainer;
            uint8_t reserved108[4];
            uint32_t thread_static_fields_offset;
            uint16_t nested_type_count;
            uint16_t static_fields_size;
            uint16_t method_count;
            uint16_t reserved116;
            uint16_t field_count;
            uint16_t event_count;
            uint16_t property_count;
            uint16_t element_size;
            uint16_t native_size;
            uint16_t thread_static_fields_size;
            uint8_t packingSize;
            uint8_t minimumAlignment;
            uint8_t recursionDepth;
            uint8_t reserved127;
        """;

    // Registrations are compiled out; opaque records contain encoded members
    // (0x180DB3400, 0x18006BEA0, 0x180033AE0 and 0x180015A40), so stock declarations cannot describe them.
    private static readonly (string Name, string Body)[] Records =
    [
        ("Il2CppClass_0", ClassBody),
        ("Il2CppClass_1", ""),
        ("Il2CppClass", ClassBody + "\n    VirtualInvokeData vtable[1];"),
        // MethodInfo is 0x40 bytes; names and signature types live behind its lazy detail pointer.
        (
            "MethodInfo",
            """
                InvokerMethod invoker_method;
                Il2CppMethodPointer virtualMethodPointer;
                const void* genericHandle;
                Il2CppMethodPointer methodPointer;
                Il2CppClass* klass;
                const void* methodMetadataHandle;
                uint16_t iflags;
                uint16_t flags;
                uint16_t slot;
                uint8_t parameters_count;
                uint8_t bitflags;
                void* details;
            """
        ),
        // FieldInfo pointers and offsets carry arithmetic/XOR masks (0x180E2E8F0).
        (
            "FieldInfo",
            """
                uint64_t encodedType;
                uint64_t encodedParent;
                uint64_t nameIdentifier;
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
