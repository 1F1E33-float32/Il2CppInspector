using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    // Class::FromTypeDefinition (0x18000B450) and SetupFields (0x180E2EB40).
    private Il2CppTypeDefinition ReadType(ReadOnlySpan<byte> d, int i)
    {
        var bits = unchecked(U32(d, 0x58) + 0x28A);
        return new()
        {
            Flags = unchecked((TypeAttributes)(U32(d, 0x24) + 0xEC127577)),
            ParentIndex = unchecked(I32(d, 0xC) + (int)0x8E5EE482),
            GenericContainerIndex = I32(d, 0x38) ^ 0x184A4432,
            NamespaceIndex = Intern(unchecked(U64(d, 0x1C) + 0xA53D0E31AFDB0D15)),
            DeclaringTypeIndex = I32(d, 0x3C) ^ 0x231E7463,
            FieldIndex = I32(d, 0x44) - 0x6BCDC084,
            EventIndex = I32(d, 0) - 0x3018E738,
            NestedTypeIndex = I32(d, 0x14) ^ 0x75DDD9C5,
            MethodIndex = I32(d, 0x30) ^ 0x5A95BE6B,
            ElementTypeIndex = unchecked(I32(d, 0x28) + (int)0xA829DE8A),
            NameIndex = Intern(unchecked(U64(d, 4) + 0xB7981702E5D09242)),
            ByValTypeIndex = I32(d, 0x2C) ^ 0x278713CD,
            ByRefTypeIndex = -1,
            VTableIndex = I32(d, 0x10) - 0x2FB41F8C,
            InterfacesIndex = I32(d, 0x18) - 0x77E78C0C,
            PropertyIndex = I32(d, 0x34) ^ 0x170E4647,
            InterfaceOffsetsStart = I32(d, 0x40) ^ 0x1329A9E4,
            NestedTypeCount = unchecked((ushort)(U16(d, 0x48) + 0xF8F)),
            FieldCount = (ushort)(U16(d, 0x4A) ^ 0xD417),
            EventCount = (ushort)(U16(d, 0x56) ^ 0xE0DB),
            MethodCount = (ushort)(U16(d, 0x52) ^ 0x2EBC),
            InterfacesCount = (ushort)(U16(d, 0x50) ^ 0x37ED),
            PropertyCount = unchecked((ushort)(U16(d, 0x4C) - 0x199C)),
            InterfaceOffsetsCount = (ushort)(U16(d, 0x54) ^ 0xFCC4),
            VTableCount = unchecked((ushort)(U16(d, 0x4E) - 0x41FC)),
            Bitfield = Il2CppTypeDefinitionBitfield.FromRawValue(bits & 0x3FF),
            Token = 0x02000001u + (uint)i,
        };
    }

    // SetupMethods (0x180E3CC5C) uses global method ordinals and the invoker table at metadata + 8.
    private Il2CppMethodDefinition ReadMethod(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            ParameterStart = I32(d, 8) ^ 0x11F4D066,
            NameIndex = Intern(U64(d, 0x10) ^ 0x5CBB349843231CDA),
            ReturnType = I32(d, 4) - 0x3E1D9997,
            GenericContainerIndex = I32(d, 0xC) ^ 0x6E6F0449,
            DeclaringType = I32(d, 0) - 0x41AAF468,
            ImplFlags = unchecked((ushort)(U16(d, 24) - 0x4822)),
            Flags = (ushort)(U16(d, 26) ^ 0x8FAD),
            Slot = unchecked((ushort)(U16(d, 28) - 0x38AF)),
            ParameterCount = (byte)(d[30] ^ 0xDE),
            Token = 0x06000001u + (uint)i,
            MethodIndex = i,
            InvokerIndex = U16(_data, 8 + i * 2) is var invoker && invoker != ushort.MaxValue ? invoker : -1,
        };

    // Class::SetupProperties (0x180015BD0) and SetupEvents (0x1800350B0).
    private Il2CppPropertyDefinition ReadProperty(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            Attrs = (PropertyAttributes)(U32(d, 12) ^ 0x41108B7F),
            Get = I32(d, 16) ^ 0x38C62271,
            Set = unchecked(I32(d, 0) + (int)0xC47CC8EA),
            NameIndex = Intern(U64(d, 4) ^ 0x348D852A4C449540),
            Token = 0x17000001u + (uint)i,
        };

    private Il2CppEventDefinition ReadEvent(ReadOnlySpan<byte> d, int i) =>
        new()
        {
            Remove = unchecked(I32(d, 16) + (int)0xA9C673F1),
            Add = unchecked(I32(d, 0) + (int)0xA825F370),
            TypeIndex = I32(d, 4) ^ 0x1670CB06,
            Raise = unchecked(I32(d, 20) + (int)0x97BBCAF0),
            NameIndex = Intern(U64(d, 8) ^ 0x344BB37F5F5D7752),
            Token = 0x14000001u + (uint)i,
        };

    private static uint NormalizeUsage(uint value)
    {
        var kind = value >> 28;
        var index = value & 0x0FFFFFFF;
        if (value is 0 or 1)
            return 0;
        return kind is 3 or 6 ? kind << 29 | index << 1 : throw new InvalidDataException($"HYG vtable reference has unsupported kind {kind}.");
    }

    private void ReadAssemblies()
    {
        // MetadataCache::Initialize (0x180DB1280) and BuildIl2CppAssembly (0x18006C070).
        Metadata.Images = Records(_data, 0x1E609BC, 133, 40, (d, i) =>
            new Il2CppImageDefinition
            {
                NameIndex = Intern(U64(d, 24) ^ 0x3C4851843BA69C7B),
                AssemblyIndex = I32(d, 16) ^ 0x71BEF2FB,
                TypeStart = I32(d, 20) ^ 0x3952984D,
                TypeCount = U32(d, 36) ^ 0x3074490C,
                ExportedTypeStart = I32(d, 0) ^ 0x2757EFB9,
                ExportedTypeCount = U32(d, 12) - 0x54B47227,
                EntryPointIndex = unchecked(I32(d, 4) + (int)0xF0930ABF),
                CustomAttributeStart = unchecked(I32(d, 32) + (int)0xA281F2E9),
                CustomAttributeCount = unchecked(U32(d, 8) + 0x993A4D76),
                Token = 1u + (uint)i,
            }
        );
        Metadata.Assemblies = Records(_data, 0x3988D84, 133, 60, (d, i) =>
        {
            var image = _data.AsSpan(0x104C38 + i * 12, 12);
            var name = new Il2CppAssemblyNameDefinition
            {
                NameIndex = Intern(unchecked(U64(d, 44) + 0xC68B800B9607B936)),
                CultureIndex = Intern(unchecked(U64(d, 36) + 0x8B2252C4A2A0DA6E)),
                PublicKeyIndex = Intern(unchecked(U64(d, 28) + 0xA8284C43DB76D7A8)),
                HashAlg = (AssemblyHashAlgorithm)(U32(d, 24) ^ 0x53B2D815),
                HashLen = I32(d, 0) - 0x059654A5,
                Flags = (AssemblyNameFlags)(U32(d, 4) ^ 0x326C2406),
                Major = I32(d, 16) ^ 0x2865666F,
                Minor = I32(d, 20) ^ 0x71F33809,
                Build = unchecked(I32(d, 12) - 0x1C36180F),
                Revision = I32(d, 8) ^ 0x16F58E26,
            };
            d.Slice(52, 8).CopyTo(MemoryMarshal.CreateSpan(ref name.PublicKeyToken[0], 8));
            return new Il2CppAssemblyDefinition
            {
                ImageIndex = I32(image, 0) ^ 0x14387132,
                Token = 0x20000001u + (uint)i,
                ReferencedAssemblyStart = unchecked(I32(image, 4) + (int)0xEA488F1C),
                ReferencedAssemblyCount = I32(image, 8) ^ 0x5896022D,
                Aname = name,
            };
        });
    }
}
