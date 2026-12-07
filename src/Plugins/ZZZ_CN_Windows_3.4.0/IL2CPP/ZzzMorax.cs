using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInspector.Next;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector;

/// <summary>Static C# adapter for the IDA-verified ZZZ 3.4.0 Windows MORAX build.</summary>
internal sealed partial class ZzzMorax : MoraxAdapter
{
    public override string StorageBase(uint tag) =>
        tag switch
        {
            0 => "klass->static_fields",
            1 => "thread static storage",
            2 => "MetadataRegistration->globalStaticStorage (+0x48)",
            4 => "*MetadataRegistration->globalStaticStorageSlot (+0x68)",
            _ => "unknown",
        };

    public override int VTableSlotSize => 8;
    private const int Payload = 0x198;
    private readonly byte[] _global;
    private readonly byte[] _startup;
    private readonly Dictionary<int, int> _slots;
    internal readonly Metadata Metadata;

    private int Slot(int o) => _slots[o];

    private int Base(int o) => checked(Payload + Slot(o));

    internal int DefaultBlobOffset => Base(0x78);

    private ZzzMorax(IFileFormatStream image, byte[] globalData, byte[] startupData, EventHandler<string> status, Plugins.GamePlugin plugin)
        : base(image, plugin)
    {
        _global = globalData;
        _startup = startupData;
        if (!IsMhy(_global))
        {
            throw new InvalidDataException("Missing MHY metadata container signature.");
        }

        var headerAddress = DiscoverRegistration(t => HasMhyHeader(image, t));
        // 0x1802A9110 sets the global payload base to file +0x198. The embedded header is independently framed.
        _slots = DecodeSlots(image.ReadMappedBytes(headerAddress, HeaderCiphers.Max(static c => c.Offset) + sizeof(uint)), HeaderCiphers);
        // MHY is shared by several games. Reject unknown layouts before allocating table arrays.
        if (
            Slot(0xC4) / 80 != 100861
            || Slot(0x48) / 30 != 889135
            || Slot(0x7C) / 40 != 175
            || unchecked(image.ReadMappedUInt32(MetadataRegistrationAddress + 0x08) - 0x29A3BFDCu) != 1011968
        )
        {
            throw new NotSupportedException("This MORAX build is not the supported ZenlessZoneZero 3.4.0 Windows layout. Keys vary per build.");
        }

        Metadata = Metadata.CreateForPlugin(_global, this, MetadataVersions.V245, status);
        status?.Invoke(this, $"Decoding {plugin.GameId} metadata in C#");
        ReadMetadata();
    }

    internal static Il2CppInspector Load(
        IFileFormatStream image,
        byte[] global,
        byte[] startup,
        EventHandler<string> status,
        Plugins.GamePlugin plugin
    )
    {
        var adapter = new ZzzMorax(image, global, startup, status, plugin);
        var binary = new Il2CppBinaryX64(image, status);
        adapter.ReadBinary(binary);
        return new Il2CppInspector(binary, adapter.Metadata);
    }

    private void ReadMetadata()
    {
        Metadata.Images = Records(_startup, Slot(0xF4), Slot(0x7C) / 40, 40, Il2CppImageDefinitionReader.FromZzz);
        var typeCount = 0;
        foreach (var image in Metadata.Images)
        {
            if (image.TypeStart != typeCount)
            {
                throw new InvalidDataException("ZZZ image type ranges are not contiguous.");
            }

            typeCount = checked(typeCount + (int)image.TypeCount);
        }
        var types = Records(_global, Base(0xEC), Slot(0xC4) / 80, 80, static (d, _) => Il2CppTypeDefinitionReader.FromZzz(d)).ToArray();
        if (
            typeCount > types.Length
            || types
                .Skip(typeCount)
                .Any(static t => t.ByValTypeIndex != -1 || t.ByRefTypeIndex != -1 || t.Token != 0x02000000 || (uint)t.NameIndex >> 24 != 0)
        )
        {
            throw new InvalidDataException("Unexpected ZZZ type records outside the image ranges.");
        }
        // 0x1802B36B0 and 0x180941E80 use the final two entries as generic-parameter and array sentinels.
        // Preserve all 100859 real definitions and their physical indices.
        Array.Resize(ref types, typeCount);
        Metadata.Methods = Records(_global, Base(0x158), Slot(0x48) / 30, 30, static (d, _) => Il2CppMethodDefinitionReader.FromZzz(d));
        var fieldCount = types.Max(static t => t.FieldCount == 0 ? 0 : checked((int)t.FieldIndex + t.FieldCount));
        var propertyCount = types.Max(static t => t.PropertyCount == 0 ? 0 : checked((int)t.PropertyIndex + t.PropertyCount));
        var eventCount = types.Max(static t => t.EventCount == 0 ? 0 : checked((int)t.EventIndex + t.EventCount));
        Metadata.Fields = Records(_global, Base(0x08), fieldCount, 12, Il2CppFieldDefinitionReader.FromZzz);
        Metadata.Properties = Records(_global, Base(0x11C), propertyCount, 14, Il2CppPropertyDefinitionReader.FromZzz);
        Metadata.Events = Records(_global, Base(0x4C), eventCount, 18, Il2CppEventDefinitionReader.FromZzz);
        var paramCount = Metadata.Methods.Max(static m =>
            m.ParameterCount == 0 || m.ParameterStart < 0 ? 0 : checked((int)m.ParameterStart + m.ParameterCount)
        );
        Metadata.Params = Records(_global, Base(0x98), paramCount, 12, Il2CppParameterDefinitionReader.FromZzz);
        var nestedCount = types.Max(static t => t.NestedTypeCount == 0 ? 0 : (int)t.NestedTypeIndex + t.NestedTypeCount);
        Metadata.NestedTypeIndices = Records(_global, Base(0x130), nestedCount, 4, static (d, _) => I32(d, 0));
        var interfaceCount = types.Max(static t => t.InterfacesCount == 0 ? 0 : (int)t.InterfacesIndex + t.InterfacesCount);
        Metadata.InterfaceUsageIndices = Records(_global, Base(0x9C), interfaceCount, 4, static (d, _) => new TypeIndex(I32(d, 0)));
        var interfaceOffsetsCount = types.Max(static t => t.InterfaceOffsetsCount == 0 ? 0 : (int)t.InterfaceOffsetsStart + t.InterfaceOffsetsCount);
        Metadata.InterfaceOffsets = Records(_global, Base(0x3C), interfaceOffsetsCount, 6, Il2CppInterfaceOffsetPairReader.FromZzz);
        var vtableCount = types.Where(static t => t.VTableIndex >= 0 && t.VTableIndex < 0x08000000).Max(static t => t.VTableIndex + t.VTableCount);
        Metadata.VTableMethodIndices = Records(_global, Base(0xD8), vtableCount, 4, static (d, _) => U32(d, 0));
        for (var i = 0; i < types.Length; i++)
        {
            var t = types[i];
            for (var n = 0; n < t.NestedTypeCount; n++)
            {
                var child = Metadata.NestedTypeIndices[t.NestedTypeIndex + n];
                if ((uint)child >= types.Length)
                {
                    throw new InvalidDataException("ZZZ nested type index out of range.");
                }
                // 0x1A1A73388 consumes the declaring Il2CppType index directly from definition +4.
                if (types[child].DeclaringTypeIndex != t.ByValTypeIndex)
                {
                    throw new InvalidDataException("ZZZ nested type/declaring type mismatch.");
                }
            }
            if (t.Bitfield.EnumType)
            {
                for (var f = 0; f < t.FieldCount; f++)
                {
                    var field = Metadata.Fields[t.FieldIndex + f];
                    if (DecodeString((uint)field.NameIndex) == "value__")
                    {
                        types[i].ElementTypeIndex = field.TypeIndex;
                    }
                }
            }
        }
        Metadata.Types = ImmutableCollectionsMarshal.AsImmutableArray(types);
        Metadata.Assemblies = Records(_startup, Slot(0xF0), Slot(0x114) / 16, 16, ReadAssembly);
        var containers =
            types.Select(static t => (int)t.GenericContainerIndex).Concat(Metadata.Methods.Select(static m => (int)m.GenericContainerIndex)).Max()
            + 1;
        Metadata.GenericContainers = Records(_global, Base(0x174), containers, 16, Il2CppGenericContainerReader.FromZzz);
        var parameters = Metadata.GenericContainers.Max(static c => (int)c.GenericParameterStart + c.TypeArgc);
        Metadata.GenericParameters = Records(_global, Base(0xE4), parameters, 14, static (d, _) => Il2CppGenericParameterReader.FromZzz(d));
        var constraints = Metadata.GenericParameters.Max(static p => p.ConstraintsCount == 0 ? 0 : p.ConstraintsStart + p.ConstraintsCount);
        Metadata.GenericConstraintIndices = Records(_global, Base(0x20), constraints, 4, static (d, _) => new TypeIndex(I32(d, 0)));
        Metadata.FieldDefaultValues = Records(_global, Base(0x74), Slot(0x17C) / 12, 12, static (d, _) => Il2CppFieldDefaultValueReader.FromZzz(d));
        // 0x1802CDAA0 computes the end with unsigned size /12; the +1 remainder is not another record.
        Metadata.ParameterDefaultValues = Records(
            _global,
            Base(0xB8),
            Slot(0xB4) / 12,
            12,
            static (d, _) => Il2CppParameterDefaultValueReader.FromZzz(d)
        );
        var attributes = checked((int)Metadata.Images.Max(static i => (uint)i.CustomAttributeStart + i.CustomAttributeCount));
        Metadata.AttributeTypeRanges = Records(_global, Base(0x124), attributes, 8, static (d, _) => Il2CppCustomAttributeTypeRangeReader.FromZzz(d));
        var attributeTypes = Metadata.AttributeTypeRanges.Max(static a => a.Start + a.Count);
        Metadata.AttributeTypeIndices = Records(_global, Base(0xD4), attributeTypes, 4, static (d, _) => I32(d, 0));
        Metadata.AttributeDataRanges = [];
        Metadata.MetadataUsageLists = [];
        Metadata.MetadataUsagePairs = [];
        Metadata.TypeInlineArrays = [];
        foreach (var t in types)
        {
            Intern(t.NameIndex);
            Intern(t.NamespaceIndex);
        }
        foreach (var f in Metadata.Fields)
        {
            Intern(f.NameIndex);
        }
        foreach (var m in Metadata.Methods)
        {
            Intern(m.NameIndex);
        }
        foreach (var p in Metadata.Params)
        {
            Intern(p.NameIndex);
        }
        foreach (var p in Metadata.Properties)
        {
            Intern(p.NameIndex);
        }
        foreach (var e in Metadata.Events)
        {
            Intern(e.NameIndex);
        }
        foreach (var p in Metadata.GenericParameters)
        {
            Intern(p.NameIndex);
        }
        foreach (var i in Metadata.Images)
        {
            Intern(i.NameIndex);
        }
        foreach (var a in Metadata.Assemblies)
        {
            Intern(a.Aname.NameIndex);
            Intern(a.Aname.CultureIndex);
        }
        ReadLiterals();
    }

    private void Intern(int index)
    {
        if (!Metadata.Strings.ContainsKey(index))
        {
            Metadata.Strings.Add(index, DecodeString(unchecked((uint)index)));
        }
    }

    private string DecodeString(uint index)
    {
        if (index == uint.MaxValue || index >> 24 == 0)
        {
            return "";
        }

        var offset = (int)(index & 0xFFFFFF);
        // 0x1802B4860 uses an offset-derived 64-bit key and advances it for each eight-byte block.
        var key = unchecked((0x4B09DFA124FC93D0UL * (uint)offset - 0x18321DA626DFFCDAUL) ^ 0x41AE49AC3A6C68A0UL);
        return DecodeBlocks(_global, Base(0x108) + offset, (int)(index >> 24), key, 0x703E7322025DBE7CUL);
    }

    private void ReadLiterals()
    {
        var count = checked((int)unchecked(Image.ReadMappedUInt32(UsageAddress + 0x1C) - 0x09099A7Bu));
        var offsets = Base(0x188);
        // Usage kind 5 at 0x1802C7EA0 decrypts successive byte offsets, including the final sentinel.
        uint Offset(int i) =>
            unchecked(
                ((uint)((0x46B6C61EUL * ((0x723FUL * (uint)i) ^ 0x4483D40CUL) + 0x4A7CA4F91C7D4UL) >> 0x13) + 0x3403949Fu)
                ^ (U32(_global, offsets + i * 4) - 0x38F17A4Fu)
                ^ 0x517905AEu
            );
        CheckRange(_global, offsets, checked((count + 1) * 4));
        var literals = new string[count];
        for (var i = 0; i < count; i++)
        {
            var start = checked((int)Offset(i));
            var length = checked((int)Offset(i + 1) - start);
            if (length < 0)
            {
                throw new InvalidDataException("ZZZ literal offsets are not monotonic.");
            }

            // 0x1802C9E40 decrypts the literal before passing its exact byte length to String::New.
            var key = unchecked(0x65BAE0701679684DUL * ((0xBBD20FF6B7CAE11CUL * (uint)i) ^ 0x2CA95D871713C303UL));
            literals[i] = DecodeBlocks(_global, Base(0x128) + start, length, key, 0x05F947034C110E57UL);
        }
        Metadata.StringLiterals = literals;
    }

    private Il2CppAssemblyDefinition ReadAssembly(ReadOnlySpan<byte> d, int i)
    {
        // 0x1802A9110 decodes the assembly and its separately stored 44-byte name using the same ordinal.
        // Runtime name normalization at 0x1802A7AA0 and version printing at 0x1802A7D70 establish the folds.
        // 0x1802D8900 reads the assembly token from runtime +0; +4/+0x48 retain the reference start/count.
        var k = unchecked((uint)((((0x0A3749D90550UL * (uint)i) >> 0x11) + 0x7F572D95UL) ^ 0x6FCD0D9DUL));
        var nameData = _startup.AsSpan(Slot(0x160) + i * 44, 44);
        var nk = unchecked(0x3A86E8A6u * (uint)(((0x02A124251D50UL * (uint)i) >> 0x0A) ^ 0x5887CFADUL));
        var name = new Il2CppAssemblyNameDefinition
        {
            NameIndex = unchecked((int)(U32(nameData, 0x00) ^ nk ^ 0x4C9DE39Fu)),
            CultureIndex = unchecked((int)(U32(nameData, 0x20) ^ nk ^ 0x6C28D30Fu)),
            // The runtime name has no full public-key pointer.
            PublicKeyIndex = -1,
            HashAlg = (AssemblyHashAlgorithm)unchecked((U32(nameData, 0x10) - 0x2CC6CCD7u) ^ nk),
            HashLen = unchecked((int)((U32(nameData, 0x14) - 0x66F3B648u) ^ nk)),
            Build = unchecked((int)(U32(nameData, 0x18) ^ nk ^ 0x00BE02A5u ^ 0x230911F4u)),
            Minor = unchecked((int)((U32(nameData, 0x0C) - 0x1EB37650u) ^ nk)),
            Major = unchecked((int)(U32(nameData, 0x04) ^ nk ^ 0x13B1ADCBu ^ 0x52178EC2u)),
            Revision = unchecked((int)((U32(nameData, 0x08) - 0x51F809D6u) ^ nk)),
            Flags = (AssemblyNameFlags)unchecked(U32(nameData, 0x1C) ^ nk ^ 0x19403AD0u),
        };
        nameData.Slice(0x24, 8).CopyTo(name.PublicKeyToken);
        return new()
        {
            Aname = name,
            Token = unchecked(U32(d, 8) - k + 0x1678F2E7u - 0x6869BABCu),
            ReferencedAssemblyStart = unchecked((int)((U32(d, 0) ^ 0x5166CA6Au) - k)),
            ImageIndex = unchecked((int)(U32(d, 4) - k - 0x1BC8DB4Au)),
            ReferencedAssemblyCount = unchecked((int)((U32(d, 12) ^ 0x2A0AB1F9u) - k)),
        };
    }

    // Header slots consumed by the 3.4.0 metadata and binary loaders (0x1802A9110 and member/usage setup).
    private static readonly (int Offset, int Kind, uint Key)[] HeaderCiphers =
    [
        (0x008, 2, 0x100C52AC),
        (0x018, 0, 0x08C185B1),
        (0x020, 0, 0x5E7E5065),
        (0x030, 2, 0x04E8936B),
        (0x03C, 0, 0x7207ED38),
        (0x044, 2, 0x20E6FD9C),
        (0x048, 0, 0x7089194E),
        (0x04C, 2, 0x46102C58),
        (0x06C, 0, 0x7F8BCADA),
        (0x074, 0, 0x192DCCEF),
        (0x078, 2, 0x6785B422),
        (0x07C, 0, 0x76D7E0F8),
        (0x084, 2, 0x0373C79D),
        (0x098, 2, 0x3DBE5D34),
        (0x09C, 2, 0x0303CCA2),
        (0x0B4, 0, 0x1A09B904),
        (0x0B8, 2, 0x5E1E2BC3),
        (0x0C4, 0, 0x78D08CD0),
        (0x0C8, 2, 0x5B7E474E),
        (0x0CC, 2, 0x54F98534),
        (0x0D4, 0, 0x0EDBB819),
        (0x0D8, 0, 0x397D26DF),
        (0x0E4, 2, 0x0507D794),
        (0x0EC, 0, 0x0CAD31B5),
        (0x0F0, 0, 0x28F4ED11),
        (0x0F4, 2, 0x2BA9A605),
        (0x100, 0, 0x1336B6E8),
        (0x104, 0, 0x2A856314),
        (0x108, 0, 0x092D6F59),
        (0x114, 2, 0x5369759B),
        (0x118, 2, 0x2A5F6102),
        (0x11C, 2, 0x565A1D3B),
        (0x120, 2, 0x38286F9E),
        (0x124, 2, 0x14775F98),
        (0x128, 2, 0x661408A0),
        (0x12C, 2, 0x3BA1FBC0),
        (0x130, 2, 0x41A6D980),
        (0x144, 2, 0x560B880F),
        (0x148, 2, 0x47F2B3A9),
        (0x154, 0, 0x1C74B694),
        (0x158, 0, 0x69B120D1),
        (0x160, 2, 0x1BAD5028),
        (0x168, 0, 0x39E55D5B),
        (0x16C, 0, 0x12BF3656),
        (0x174, 2, 0x3A3FE8B8),
        (0x17C, 2, 0x7F9F9E03),
        (0x188, 2, 0x607BBCBA),
    ];
}
