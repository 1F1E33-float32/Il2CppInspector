using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    // GlobalMetadata::GetTypeInfoFromTypeDefinitionIndex, 0x180022BF0.
    private Il2CppTypeDefinition ReadType(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            DeclaringTypeIndex = unchecked(I32(d, 0) - 0x00F3FE20),
            ParentIndex = I32(d, 4) ^ 0x09BCE0ED,
            InterfacesIndex = unchecked(I32(d, 8) - 0x6403C4DA),
            NamespaceIndex = Intern(unchecked(U64(d, 0xC) - 0x3BEB3B6C6D48B266)),
            ByValTypeIndex = I32(d, 0x14) ^ 0x24B7C99B,
            ByRefTypeIndex = -1,
            FieldIndex = I32(d, 0x18) ^ 0x4DE7EB5C,
            EventIndex = I32(d, 0x1C) ^ 0x63AC281A,
            GenericContainerIndex = I32(d, 0x20) ^ 0x5A940B6B,
            NestedTypeIndex = unchecked(I32(d, 0x24) - 0x50E761C2),
            Flags = unchecked((TypeAttributes)(U32(d, 0x28) - 0x74BE2253)),
            InterfaceOffsetsStart = I32(d, 0x2C) ^ 0x0B154CD4,
            VTableIndex = I32(d, 0x30) ^ 0x35B75B02,
            NameIndex = Intern(U64(d, 0x34) ^ 0x76BEE8EE15420ED5),
            PropertyIndex = unchecked(I32(d, 0x3C) - 0x49583D90),
            MethodIndex = I32(d, 0x40) ^ 0x6D82BA2C,
            ElementTypeIndex = unchecked(I32(d, 0x44) - 0x030D90C8),
            MethodCount = unchecked((ushort)(U16(d, 0x48) + 0x6874)),
            EventCount = unchecked((ushort)(U16(d, 0x4A) + 0x1976)),
            VTableCount = (ushort)(U16(d, 0x4C) ^ 0x67EC),
            NestedTypeCount = (ushort)(U16(d, 0x4E) ^ 0xA59C),
            InterfacesCount = unchecked((ushort)(U16(d, 0x50) + 0x1410)),
            PropertyCount = (ushort)(U16(d, 0x52) ^ 0x3EDD),
            FieldCount = unchecked((ushort)(U16(d, 0x54) + 0x03BB)),
            InterfaceOffsetsCount = unchecked((ushort)(U16(d, 0x56) - 0x182E)),
            Bitfield = Il2CppTypeDefinitionBitfield.FromRawValue(U32(d, 0x58) ^ 0x556C80D7),
            Token = 0x02000001u + (uint)i,
        };

    // SetupMethods 0x180007A50; lazy name/return/parameter details 0x180E561E0, 0x180E6A4D0 and 0x180E6B0B0.
    private Il2CppMethodDefinition ReadMethod(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            ReturnType = I32(d, 0) ^ 0x7EE62553,
            ParameterStart = I32(d, 4) ^ 0x10B89AEC,
            GenericContainerIndex = unchecked(I32(d, 8) - 0x19C2A5E0),
            NameIndex = Intern(unchecked(U64(d, 12) - 0x47895475132F48F0)),
            DeclaringType = unchecked(I32(d, 20) - 0x66CC707A),
            Flags = unchecked((ushort)(U16(d, 24) - 0x57E8)),
            ImplFlags = (ushort)(U16(d, 26) ^ 0x1939),
            Slot = (ushort)(U16(d, 28) ^ 0x2777),
            ParameterCount = unchecked((byte)(d[30] + 0x63)),
            Token = 0x06000001u + (uint)i,
            MethodIndex = i,
            InvokerIndex = Index16(U16(Data, 0x19DCF14 + i * 2)),
        };

    // SetupProperties 0x180015A40 and SetupEvents 0x180033AE0.
    private Il2CppPropertyDefinition ReadProperty(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            NameIndex = Intern(unchecked(U64(d, 0) - 0x3150541806EE569C)),
            Set = unchecked(I32(d, 8) - 0x0B143022),
            Get = I32(d, 12) ^ 0x1C09342F,
            Attrs = (PropertyAttributes)(U32(d, 16) ^ 0x0463A0F3 ^ 0x7C1FD5FD),
            Token = 0x17000001u + (uint)i,
        };

    private Il2CppEventDefinition ReadEvent(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            Raise = I32(d, 0) ^ 0x08D22D18,
            NameIndex = Intern(U64(d, 4) ^ 0x4DF882C84F20FBF6),
            Add = unchecked(I32(d, 12) - 0x6B50881E),
            TypeIndex = unchecked(I32(d, 16) - 0x0C0368ED),
            Remove = I32(d, 20) ^ 0x6E21A0F8,
            Token = 0x14000001u + (uint)i,
        };

    private void ReadAssemblies()
    {
        // MetadataCache::Initialize 0x180DB3400, BuildIl2CppAssembly 0x18006BEA0;
        // runtime assembly name masks are removed by AssemblyNameToString 0x180DCB7D0.
        Metadata.Images = Records(
            Data,
            0x15589A4,
            133,
            40,
            (d, i) =>
                new Il2CppImageDefinition
                {
                    TypeStart = unchecked(I32(d, 0) - 0x1EEF1D17),
                    ExportedTypeCount = unchecked(U32(d, 4) - 0x2032DC11 - 0x1E3A805C),
                    CustomAttributeCount = U32(d, 8) ^ 0x719050BD ^ 0x10FEA283,
                    CustomAttributeStart = unchecked(I32(d, 12) - 0x0B4FC1A7),
                    NameIndex = Intern(U64(d, 16) ^ 0x5510A09526043C3D),
                    ExportedTypeStart = I32(d, 24) ^ 0x1E1356A9,
                    EntryPointIndex = I32(d, 28) ^ 0x546F9F17,
                    AssemblyIndex = I32(d, 32) ^ 0x54E9CBA9,
                    TypeCount = U32(d, 36) ^ 0x7F989E0E ^ 0x6048FCE1,
                    Token = 1u + (uint)i,
                }
        );
        Metadata.Assemblies = Records(
            Data,
            0x162DB4,
            133,
            60,
            (d, i) =>
            {
                var image = Data.AsSpan(0x207435C + i * 12, 12);
                var name = new Il2CppAssemblyNameDefinition
                {
                    NameIndex = Intern(unchecked(U64(d, 20) - 0x3E76EDB83C5499CA)),
                    CultureIndex = Intern(unchecked(U64(d, 44) - 0x5CF61A8A3050EC68)),
                    PublicKeyIndex = Intern(U64(d, 32) ^ 0x32FA322B315FE3BB),
                    HashAlg = (AssemblyHashAlgorithm)(U32(d, 4) ^ 0x1AF2B768),
                    HashLen = I32(d, 28) ^ 0x3BC6D143 ^ 0x73B3363E,
                    Flags = (AssemblyNameFlags)(U32(d, 8) ^ 0x08293E22),
                    Major = I32(d, 40) ^ 0x76703011,
                    Minor = unchecked(I32(d, 16) - 0x564DF7F3 - 0x23B25240),
                    Build = I32(d, 12) ^ 0x46DB57D4 ^ 0x7AF9F17E,
                    Revision = I32(d, 0) ^ 0x32903422 ^ 0x6CC0BA81,
                };
                d.Slice(52, 8).CopyTo(MemoryMarshal.CreateSpan(ref name.PublicKeyToken[0], 8));
                return new Il2CppAssemblyDefinition
                {
                    ImageIndex = unchecked(I32(image, 0) - 0x04D4142F),
                    Token = 0x20000001u + (uint)i,
                    ReferencedAssemblyStart = unchecked(I32(image, 4) - 0x07383D7C - 0x3021B4FA),
                    ReferencedAssemblyCount = I32(image, 8) ^ 0x4CC5747C ^ 0x38B95ABE,
                    Aname = name,
                };
            }
        );
    }
}
