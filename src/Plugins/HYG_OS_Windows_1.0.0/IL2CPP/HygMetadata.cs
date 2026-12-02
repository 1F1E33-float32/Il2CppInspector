using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;
using Il2CppInspector.Next;
using Il2CppInspector.Next.Metadata;
using Il2CppInspector.Plugins;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata : MoraxV1Adapter
{
    // Seeded XXH3 at 0x180017140; long-input hashing at 0x18002B480.
    private static readonly FrozenDictionary<ulong, string> KnownNames = MoraxNames.LoadKnownNames(0x288A78574C5BB2A7);
    public override int AttributeDataOffset => 5457800;

    internal HygMetadata(IFileFormatStream image, byte[] data, GamePlugin plugin, EventHandler<string> status)
        : base(image, data, plugin, status, MetadataVersions.V310)
    {
        VerifyBinaryMarker(0x2ED3800, 0x4A1D168, 0x001E0000, "HYG OS binary does not match the verified 1.0.0 Windows runtime tables.");
        ReadMetadata();
        ReadBinary();
    }

    private protected override string DecodeString(ulong value)
    {
        // GlobalMetadata::GetStringFromIndex, 0x1800325A0.
        if ((long)value < 0)
            return KnownNames.GetValueOrDefault(value, value.ToString("X16"));
        if (value == uint.MaxValue)
            return "";
        var length = (int)(value >> 24 & 255);
        var offset = checked(14445684 + (int)(value & 0xFFFFFF));
        var rounded = (length + 7) & ~7;
        if (offset > 20250860 - length)
            throw new InvalidDataException($"HYG OS string identifier 0x{value:X16} exceeds the encrypted string section.");
        // The final identifier's last decryption block crosses the section boundary.
        CheckRange(Data, offset, rounded);
        Span<byte> bytes = stackalloc byte[rounded];
        var state = (uint)(value ^ (value >> 32));
        for (var i = 0; i < rounded; i += 8)
        {
            var key = unchecked(0xBF911AEBA27EFF54UL * state + (i == 0 ? 0x9E9F210F21712FCCUL : 0xFB7F342761726F96UL));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[i..], U64(Data, offset + i) ^ key);
            state = unchecked(state + 1073823690);
        }
        return Encoding.UTF8.GetString(bytes[..length]);
    }

    private void ReadMetadata()
    {
        // GlobalMetadata::Initialize, 0x180DDC5F0; Class::FromTypeDefinition, 0x18000B450.
        Metadata.Types = Records(Data, 26169044, 61782, 92, ReadType);
        Metadata.Methods = Records(Data, 43240068, 534040, 32, ReadMethod);
        var types = Metadata.Types;
        var fieldCount = types.Max(static t => t.FieldCount == 0 ? 0 : (int)t.FieldIndex + t.FieldCount);
        var parameterCount = Metadata.Methods.Max(static m => m.ParameterCount == 0 ? 0 : (int)m.ParameterStart + m.ParameterCount);
        // Class::SetupFields, 0x180E2EB40; Method::GetParameterName, 0x18001D290.
        Metadata.Fields = Records(Data, 66910524, fieldCount, 12, (d, i) =>
            new Il2CppFieldDefinition
            {
                TypeIndex = unchecked(I32(d, 0) - 117118696),
                NameIndex = Intern(U64(d, 4) ^ 0x5EB8E6677FF71BC3UL),
                Token = 0x04000001u + (uint)i,
            }
        );
        Metadata.Params = Records(Data, 34083620, parameterCount, 12, (d, i) =>
            new Il2CppParameterDefinition
            {
                NameIndex = Intern(U64(d, 0) ^ 0x2AA39F7C51007740UL),
                TypeIndex = unchecked(I32(d, 8) - 2087888672),
                Token = 0x08000001u + (uint)i,
            }
        );
        Metadata.Properties = Records(
            Data,
            2881024,
            types.Max(static t => t.PropertyCount == 0 ? 0 : (int)t.PropertyIndex + t.PropertyCount),
            20,
            ReadProperty
        );
        Metadata.Events = Records(Data, 25439192, types.Max(static t => t.EventCount == 0 ? 0 : (int)t.EventIndex + t.EventCount), 24, ReadEvent);
        // Generic container and parameter lookup: 0x180007E20, 0x180024E10, 0x180E28F20.
        var containerCount =
            Math.Max(types.Max(static t => (int)t.GenericContainerIndex), Metadata.Methods.Max(static m => (int)m.GenericContainerIndex)) + 1;
        Metadata.GenericContainers = Records(Data, 62500528, containerCount, 16, static (d, _) =>
            new Il2CppGenericContainer
            {
                GenericParameterStart = unchecked(I32(d, 0) - 1302078632),
                IsMethod = I32(d, 4) ^ 650838014,
                OwnerIndex = unchecked(I32(d, 8) - 1132501743),
                TypeArgc = I32(d, 12) ^ 0x24254263,
            }
        );
        var genericParameterCount = Metadata.GenericContainers.Max(static c => (int)c.GenericParameterStart + c.TypeArgc);
        Metadata.GenericParameters = Records(Data, 4648528, genericParameterCount, 20, (d, _) =>
            new Il2CppGenericParameter
            {
                NameIndex = Intern(unchecked(U64(d, 0) - 0x32D66E005E2BC7F5UL)),
                OwnerIndex = I32(d, 8) ^ 0x59D8AC2A,
                Num = (ushort)(U16(d, 12) ^ 0xC720),
                ConstraintsCount = unchecked((short)(U16(d, 14) - 7465)),
                ConstraintsStart = unchecked((short)(U16(d, 16) ^ 0xAE8C)),
                Flags = (ushort)(U16(d, 18) ^ 0x5785),
            }
        );
        Metadata.GenericConstraintIndices = Records(
            Data,
            69875100,
            Metadata.GenericParameters.Max(static p => p.ConstraintsCount == 0 ? 0 : p.ConstraintsStart + p.ConstraintsCount),
            4,
            static (d, _) => new TypeIndex(I32(d, 0))
        );
        // Class::SetupNestedTypes, 0x18001BB80; SetupInterfaces, 0x180E2CF30; SetupInterfaceOffsets, 0x18000C8D0.
        Metadata.NestedTypeIndices = Records(
            Data,
            62205848,
            types.Max(static t => t.NestedTypeCount == 0 ? 0 : (int)t.NestedTypeIndex + t.NestedTypeCount),
            4,
            static (d, _) => I32(d, 0)
        );
        Metadata.InterfaceUsageIndices = Records(
            Data,
            2668796,
            types.Max(static t => t.InterfacesCount == 0 ? 0 : (int)t.InterfacesIndex + t.InterfacesCount),
            4,
            static (d, _) => new TypeIndex(I32(d, 0))
        );
        Metadata.InterfaceOffsets = Records(
            Data,
            9798432,
            types.Max(static t => t.InterfaceOffsetsCount == 0 ? 0 : (int)t.InterfaceOffsetsStart + t.InterfaceOffsetsCount),
            8,
            static (d, _) => new Il2CppInterfaceOffsetPair { InterfaceTypeIndex = I32(d, 0), Offset = I32(d, 4) }
        );
        // Class::GetVTableEntry, 0x180E3D430, uses a four-bit usage kind and 28-bit index.
        Metadata.VTableMethodIndices = Records(
            Data,
            40199684,
            types.Max(static t => t.VTableCount == 0 ? 0 : (int)t.VTableIndex + t.VTableCount),
            4,
            static (d, _) => NormalizeUsage(U32(d, 0))
        );
        ReadAssemblies();
        ReadDefaultsAndAttributes();
        ReadLiterals();
    }

    private void ReadDefaultsAndAttributes()
    {
        // Field::GetDefaultValue, 0x180026330; Method::GetParameterDefaultValue, 0x18003BA60.
        Metadata.FieldDefaultValues = Records(Data, 25454456, 59549, 12, static (d, _) =>
            new Il2CppFieldDefaultValue
            {
                FieldIndex = unchecked(I32(d, 0) - 1768346586),
                TypeIndex = I32(d, 4) ^ 0x3094FABE,
                DataIndex = I32(d, 8) ^ 0x44F43D1B,
            }
        );
        Metadata.ParameterDefaultValues = Records(Data, 4510924, 11467, 12, static (d, _) =>
            new Il2CppParameterDefaultValue
            {
                TypeIndex = unchecked(I32(d, 0) - 519071027),
                DataIndex = I32(d, 4) ^ 0x0C647D8F,
                ParameterIndex = I32(d, 8) ^ 0x528D8AD3,
            }
        );
        // CustomAttributeDataReader construction, 0x180035F90; token comparison, 0x180DDC860.
        var count = checked((int)Metadata.Images.Max(static i => (uint)i.CustomAttributeStart + i.CustomAttributeCount));
        CheckRange(Data, 31858308, checked((count + 1) * 8));
        var ranges = new byte[(count + 1) * 8];
        uint previousOffset = 0;
        for (var i = 0; i <= count; i++)
        {
            var offset = unchecked(U32(Data, 31858308 + i * 8) - 578550131);
            if (offset > 9798432 - AttributeDataOffset || offset < previousOffset)
                throw new InvalidDataException($"HYG OS attribute range {i} exceeds the attribute data section.");
            previousOffset = offset;
            BinaryPrimitives.WriteUInt32LittleEndian(ranges.AsSpan(i * 8), U32(Data, 31858312 + i * 8) ^ 0x7D4784E8);
            BinaryPrimitives.WriteUInt32LittleEndian(ranges.AsSpan(i * 8 + 4), offset);
        }
        Metadata.Position = Metadata.Length;
        var start = Metadata.Position;
        Metadata.Write(ranges);
        Metadata.AttributeDataRanges = Metadata.ReadVersionedObjectArray<Il2CppCustomAttributeDataRange>(start, count + 1);
        Metadata.AttributeTypeRanges = [];
        Metadata.AttributeTypeIndices = [];
        Metadata.MetadataUsageLists = [];
        Metadata.MetadataUsagePairs = [];
        Metadata.TypeInlineArrays = [];
    }

    private void ReadLiterals()
    {
        // String literal lookup, 0x180014490; block decryption, 0x18001D850.
        const int count = 78712;
        Metadata.StringLiterals = new string[count];
        for (var i = 0; i < count; i++)
        {
            var length = unchecked(I32(Data, 61572888 + i * 8) - 381112444);
            var offset = unchecked(I32(Data, 61572892 + i * 8) - 969695462);
            if (offset < 0 || length < 0 || offset > 13657080 - 10909176 || length > 13657080 - 10909176 - offset)
                throw new InvalidDataException($"HYG OS string literal {i} exceeds its encrypted data section.");
            var key = unchecked(
                0x3297820925163EB7UL * ((0x2253F48F711CA0FCUL * ((0x27718B3E4F2CD61DUL * (ulong)i) ^ 0x1ACF33167978486CUL)) ^ 0x2C5FB0273F3288D8UL)
                + 0x56782257E11DE36AUL
            );
            Metadata.StringLiterals[i] = DecodeBlocks(Data, checked(10909176 + offset), length, key, 0x4BE09D2239DA2AA8UL);
        }
    }

    public override (ulong Address, object Value) DecodeDefault(int typeIndex, int dataIndex, Il2CppBinary binary)
    {
        if (dataIndex == -1)
            return (0, null);
        // Field and parameter default readers, 0x180026330 and 0x18003BA60.
        var offset = checked(13831280 + dataIndex);
        if (offset < 13831280 || offset >= 14264260)
            throw new InvalidDataException($"HYG OS default value data index {dataIndex} exceeds its section.");
        return ((ulong)offset, DecodeConstant(Metadata, offset, binary.TypeReferences[typeIndex].Type));
    }
}
