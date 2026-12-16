using System.Text.RegularExpressions;
using Il2CppInspector.Cpp.UnityHeaders;

namespace Il2CppInspector.Plugin.LAD;

internal static class LadRuntimeHeaders
{
    internal static UnityHeaders GetHeaders(bool compactRuntime) =>
        UnityHeaders.ForPlugin(new UnityVersion("2019.4.24"), new UnityVersion("2019.4.34f1"), text => Transform(text, compactRuntime));

    private static string Transform(string text, bool compactRuntime)
    {
        // 0x2471EF0: fields +0x78, rgctx +0xB8, generic container +0xD8, instance_size +0xE0,
        // flags +0xFC, method_count +0x104, vtable +0x120 (16-byte slots).
        text = Regex.Replace(
            text,
            @"typedef struct Il2CppClass(?:_[01])?\s*\{.*?\} Il2CppClass(?:_[01])?;",
            static match =>
                match
                    .Value.Replace("    Il2CppClass* klass;\n", "")
                    .Replace("    void *unity_user_data;\n", "")
                    .Replace("    void * unity_user_data;\n", "")
                    .Replace("    __attribute__((aligned(8))) size_t cctor_thread;\n", "")
                    .Replace("    GenericContainerIndex genericContainerIndex;\n", "    const Il2CppGenericContainer* genericContainer;\n"),
            RegexOptions.Singleline
        );

        // 0x24EE764: virtualMethodPointer +0x08, invoker +0x10, name +0x18, parameters +0x30.
        text = text.Replace(
            "    Il2CppMethodPointer methodPointer;\n    InvokerMethod",
            "    Il2CppMethodPointer methodPointer;\n    Il2CppMethodPointer virtualMethodPointer;\n    InvokerMethod"
        );
        text = text.Replace("    const ParameterInfo* parameters;", "    const Il2CppType** parameters;");
        // 0x20CA13C stores the invocation result through its fifth argument.
        text = text.Replace(
            "typedef void* (*InvokerMethod)(Il2CppMethodPointer, const MethodInfo*, void*, void**);",
            "typedef void (*InvokerMethod)(Il2CppMethodPointer, const MethodInfo*, void*, void**, void*);"
        );

        // 0x2472398 rewrites the compact type's definition index to a metadata pointer at startup.
        text = text.Replace(
            "    TypeDefinitionIndex typeDefinitionIndex;\n    Il2CppGenericContext context;",
            "    const Il2CppType* type;\n    Il2CppGenericContext context;"
        );
        text = text.Replace("    TypeIndex byrefTypeIndex;\n", "");
        // 0x2471EF0 constructs this_arg with byref in bit 29; modern types reserve bit 31 for valuetype.
        text = text.Replace("    unsigned int num_mods : 6;", "    unsigned int num_mods : 5;");
        text = text.Replace(
            "    unsigned int pinned : 1;\n} Il2CppType;",
            "    unsigned int pinned : 1;\n    unsigned int valuetype : 1;\n} Il2CppType;"
        );
        // CR+0x38 is unresolvedVirtualCallCount (0x247295C); attributes use serialized blobs.
        text = text.Replace(
            "    CustomAttributeIndex customAttributeCount;\n    const CustomAttributesCacheGenerator* customAttributeGenerators;\n",
            ""
        );
        // The module at 0x9C0DA70 and 64 adjacent module pairs establish the 0x88-byte record size.
        // These four v29 tail pointers are all zero in the shipped build.
        text = text.Replace(
            "typedef struct Il2CppCodeGenModule\n",
            "typedef struct Il2CppMetadataRegistration Il2CppMetadataRegistration;\n"
                + "typedef struct Il2CppCodeRegistration Il2CppCodeRegistration;\n"
                + "typedef struct Il2CppCodeGenModule\n"
        );
        text = text.Replace(
            "    const Il2CppDebuggerMetadataRegistration *debuggerMetadata;\n} Il2CppCodeGenModule;",
            "    const Il2CppDebuggerMetadataRegistration *debuggerMetadata;\n"
                + "    Il2CppMethodPointer moduleInitializer;\n"
                + "    TypeDefinitionIndex* staticConstructorTypeIndices;\n"
                + "    const Il2CppMetadataRegistration* metadataRegistration;\n"
                + "    const Il2CppCodeRegistration* codeRegistration;\n} Il2CppCodeGenModule;"
        );
        if (compactRuntime)
            text = CompactHeaders(text);
        return text;
    }

    private static string CompactHeaders(string text)
    {
        // 6.5.0 MetadataCache::GetTypeInfoFromTypeDefinitionIndex 0x253E0B0 allocates 0xB8 + 16 * vtableCount.
        // Names, flags and counts now come from typeDefinition (0x25A91F8 / 0x25A924C / 0x25ADA20).
        const string prefix = """
                const Il2CppImage* image;
                void* gc_desc;
                Il2CppType byval_arg;
                Il2CppType this_arg;
                Il2CppClass* element_class;
                Il2CppClass* castClass;
                Il2CppClass* parent;
                Il2CppGenericClass* generic_class;
                const Il2CppTypeDefinition* typeDefinition;
                FieldInfo* fields;
                const MethodInfo** methods;
                Il2CppClass** implementedInterfaces;
            """;
        // 0x25AD98C sets hierarchy +0x90/depth +0xB0; 0x25AC724 sets instance/actual sizes +0xA4/+0xA8.
        // Runtime::ClassInit uses state bit 15 for cctor completion; do not retain the old cctor counter fields.
        const string suffix = """
                Il2CppClass** typeHierarchy;
                uint8_t runtime_reserved[8];
                uint32_t initializationExceptionGCHandle;
                uint32_t instance_size;
                uint32_t actualSize;
                uint32_t element_size;
                uint8_t typeHierarchyDepth;
                uint8_t genericRecursionDepth;
                uint8_t rank;
                uint8_t minimumAlignment;
                uint8_t naturalAligment;
                uint8_t packingSize;
                uint16_t state;
            """;
        text = Regex.Replace(
            text,
            @"typedef struct Il2CppClass_0\s*\{.*?\} Il2CppClass_0;",
            "typedef struct Il2CppClass_0 {\n" + prefix + "\n} Il2CppClass_0;",
            RegexOptions.Singleline
        );
        text = Regex.Replace(
            text,
            @"typedef struct Il2CppClass_1\s*\{.*?\} Il2CppClass_1;",
            "typedef struct Il2CppClass_1 {\n" + suffix + "\n} Il2CppClass_1;",
            RegexOptions.Singleline
        );
        // The unsplit class precedes the split definitions in the stock header, so declare its fields inline.
        // 0x25AC724 stores static_fields +0x80; 0x25AD074 stores rgctx_data +0x88.
        text = Regex.Replace(
            text,
            @"typedef struct Il2CppClass\s*\{.*?\} Il2CppClass;",
            "typedef struct Il2CppClass {\n"
                + prefix
                + "\n"
                + """
                    Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
                    void* runtime_data;
                    void* static_fields;
                    const Il2CppRGCTXData* rgctx_data;
                """
                + "\n"
                + suffix
                + "\n    VirtualInvokeData vtable[32];\n} Il2CppClass;",
            RegexOptions.Singleline
        );
        // 0x25AF024 allocates 0x40-byte MethodInfo; 0x25ACC24 stores klass +0x18, definition +0x20,
        // generic context +0x28, definition ordinal +0x30, slot +0x38 and state +0x3A.
        text = Regex.Replace(
            text,
            @"typedef struct MethodInfo\s*\{.*?\} MethodInfo;",
            """
            typedef struct MethodInfo {
                Il2CppMethodPointer methodPointer;
                Il2CppMethodPointer virtualMethodPointer;
                InvokerMethod invoker_method;
                Il2CppClass* klass;
                union {
                    const Il2CppRGCTXData* rgctx_data;
                    const Il2CppMethodDefinition* methodDefinition;
                };
                union {
                    const Il2CppGenericMethod* genericMethod;
                    const Il2CppGenericContainer* genericContainer;
                };
                union {
                    uint16_t methodDefinitionIndex;
                    void* dynamicMethod;
                };
                uint16_t slot;
                uint8_t state;
            } MethodInfo;
            """,
            RegexOptions.Singleline
        );
        // 0x25AC724 allocates 0x18-byte fields: type +0x00, parent +0x08, offset +0x10, ordinal +0x14.
        text = Regex.Replace(
            text,
            @"typedef struct FieldInfo\s*\{.*?\} FieldInfo;",
            """
            typedef struct FieldInfo {
                const Il2CppType* type;
                Il2CppClass* parent;
                int32_t offset;
                uint16_t fieldIndex;
            } FieldInfo;
            """,
            RegexOptions.Singleline
        );
        return text;
    }
}
