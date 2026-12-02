using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    // Class::FromTypeDefinition, 0x18000B450; SetupFields, 0x180E2EB40.
    private Il2CppTypeDefinition ReadType(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            EventIndex = unchecked(I32(d, 0) - 806938424),
            NameIndex = Intern(unchecked(U64(d, 4) - 0x4867E8FD1A2F6DBEUL)),
            ParentIndex = unchecked(I32(d, 12) - 1906383742),
            VTableIndex = unchecked(I32(d, 16) - 800333708),
            NestedTypeIndex = I32(d, 20) ^ 0x75DDD9C5,
            InterfacesIndex = unchecked(I32(d, 24) - 2011663372),
            NamespaceIndex = Intern(unchecked(U64(d, 28) - 0x5AC2F1CE5024F2EBUL)),
            Flags = unchecked((TypeAttributes)(U32(d, 36) - 334334601)),
            ElementTypeIndex = unchecked(I32(d, 40) - 1473651062),
            ByValTypeIndex = I32(d, 44) ^ 0x278713CD,
            ByRefTypeIndex = -1,
            MethodIndex = I32(d, 48) ^ 0x5A95BE6B,
            PropertyIndex = I32(d, 52) ^ 0x170E4647,
            GenericContainerIndex = I32(d, 56) ^ 0x184A4432,
            DeclaringTypeIndex = I32(d, 60) ^ 0x231E7463,
            InterfaceOffsetsStart = I32(d, 64) ^ 0x1329A9E4,
            FieldIndex = unchecked(I32(d, 68) - 1808646276),
            NestedTypeCount = unchecked((ushort)(U16(d, 72) + 3983)),
            FieldCount = (ushort)(U16(d, 74) ^ 0xD417),
            PropertyCount = unchecked((ushort)(U16(d, 76) - 6556)),
            VTableCount = unchecked((ushort)(U16(d, 78) - 16892)),
            InterfacesCount = (ushort)(U16(d, 80) ^ 0x37ED),
            MethodCount = (ushort)(U16(d, 82) ^ 0x2EBC),
            InterfaceOffsetsCount = (ushort)(U16(d, 84) ^ 0xFCC4),
            EventCount = (ushort)(U16(d, 86) ^ 0xE0DB),
            Bitfield = Il2CppTypeDefinitionBitfield.FromRawValue(unchecked(U32(d, 88) + 130698) & 0x1FFFF),
            Token = 0x02000001u + (uint)i,
        };

    // Method construction, 0x180007A80; return type, 0x180E6A660; parameter names, 0x18001D290.
    private Il2CppMethodDefinition ReadMethod(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            DeclaringType = unchecked(I32(d, 0) - 1101722728),
            ReturnType = unchecked(I32(d, 4) - 1042127255),
            ParameterStart = I32(d, 8) ^ 0x11F4D066,
            GenericContainerIndex = I32(d, 12) ^ 0x6E6F0449,
            NameIndex = Intern(U64(d, 16) ^ 0x5CBB349843231CDAUL),
            Flags = unchecked((ushort)(U16(d, 24) - 18466)),
            Slot = (ushort)(U16(d, 26) ^ 0x8FAD),
            ImplFlags = unchecked((ushort)(U16(d, 28) - 14511)),
            ParameterCount = (byte)(d[30] ^ 0xDE),
            Token = 0x06000001u + (uint)i,
            MethodIndex = i,
            InvokerIndex = Index16(U16(Data, 8 + i * 2)),
        };

    // Class::SetupProperties, 0x180015BD0; accessor indices are relative to their owner.
    private Il2CppPropertyDefinition ReadProperty(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            Set = unchecked(I32(d, 0) - 998455062),
            NameIndex = Intern(U64(d, 4) ^ 0x348D852A4C449540UL),
            Attrs = (PropertyAttributes)(U32(d, 12) ^ 0x41108B7F),
            Get = I32(d, 16) ^ 0x38C62271,
            Token = 0x17000001u + (uint)i,
        };

    // Class::SetupEvents, 0x1800350B0.
    private Il2CppEventDefinition ReadEvent(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            Remove = unchecked(I32(d, 0) - 1473907856),
            TypeIndex = I32(d, 4) ^ 0x1670CB06,
            NameIndex = Intern(U64(d, 8) ^ 0x344BB37F5F5D7752UL),
            Add = unchecked(I32(d, 16) - 1446611983),
            Raise = unchecked(I32(d, 20) - 1749300496),
            Token = 0x14000001u + (uint)i,
        };

    private void ReadAssemblies()
    {
        // BuildIl2CppAssembly 0x18006C070; version formatting 0x180030C80; Mono assembly-name conversion 0x180DE1E00.
        Metadata.Images = Records(Data, 31852988, 133, 40, (d, i) =>
            new Il2CppImageDefinition
            {
                ExportedTypeStart = I32(d, 0) ^ 0x2757EFB9,
                EntryPointIndex = unchecked(I32(d, 4) - 258798913),
                CustomAttributeCount = unchecked(U32(d, 8) - 1724232330),
                ExportedTypeCount = unchecked(U32(d, 12) - 1421111847),
                AssemblyIndex = I32(d, 16) ^ 0x71BEF2FB,
                TypeStart = I32(d, 20) ^ 0x3952984D,
                NameIndex = Intern(U64(d, 24) ^ 0x3C4851843BA69C7BUL),
                CustomAttributeStart = unchecked(I32(d, 32) - 1568541975),
                TypeCount = U32(d, 36) ^ 0x3074490C,
                Token = 1u + (uint)i,
            }
        );
        Metadata.Assemblies = Records(Data, 60329348, 133, 60, (d, i) =>
        {
            var image = Data.AsSpan(1068088 + i * 12, 12);
            var name = new Il2CppAssemblyNameDefinition
            {
                Revision = unchecked(I32(d, 0) - 93738149),
                HashAlg = (AssemblyHashAlgorithm)(U32(d, 4) ^ 0x326CA402),
                Major = I32(d, 8) ^ 0x16F58E26,
                Flags = unchecked((AssemblyNameFlags)(U32(d, 12) - 473307151)),
                Minor = I32(d, 16) ^ 0x2865666F,
                HashLen = I32(d, 20) ^ 0x71F33809,
                Build = I32(d, 24) ^ 0x53B2D815,
                CultureIndex = Intern(unchecked(U64(d, 28) - 0x57D7B3BC24892858UL)),
                PublicKeyIndex = Intern(unchecked(U64(d, 36) - 0x74DDAD3B5D5F2592UL)),
                NameIndex = Intern(unchecked(U64(d, 44) - 0x39747FF469F846CAUL)),
            };
            d.Slice(52, 8).CopyTo(MemoryMarshal.CreateSpan(ref name.PublicKeyToken[0], 8));
            return new Il2CppAssemblyDefinition
            {
                ImageIndex = I32(image, 0) ^ 0x14387132,
                Token = 0x20000001u + (uint)i,
                ReferencedAssemblyStart = I32(image, 8) ^ 0x23830489,
                ReferencedAssemblyCount = unchecked(I32(image, 4) - 364343524),
                Aname = name,
            };
        });
    }
}
