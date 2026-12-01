using System.Buffers.Binary;
using System.Text;
using Il2CppInspector.Next;
using Il2CppInspector.Next.Metadata;
using Il2CppInspector.Plugins;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata : MoraxAdapter
{
    private readonly byte[] _data;
    private readonly Dictionary<ulong, int> _strings = [];
    internal Metadata Metadata { get; }
    internal Il2CppBinary Binary { get; }
    public override List<MetadataUsage> Usages { get; } = [];
    public override int VTableSlotSize => 16;
    public override int AttributeDataOffset => 0x534788;

    internal HygMetadata(IFileFormatStream image, byte[] data, GamePlugin plugin, EventHandler<string> status)
        : base(image, plugin)
    {
        _data = data;
        Metadata = Metadata.CreateForPlugin(data, this, MetadataVersions.V290, status);
        // GlobalMetadata::Initialize (0x180DDC5F0) walks this build's type pointer table.
        var firstType = image.ReadMappedUInt64(image.ImageBase + 0x2ED3800);
        if (firstType != image.ImageBase + 0x4A1D168 || image.ReadMappedUInt32(firstType + 8) != 0x001E0000)
            throw new NotSupportedException("HYG binary does not match the verified 1.0.0 Windows runtime tables.");
        ReadMetadata();
        // MetadataCache::Initialize (0x180DB1280) registers the static generic class and instance tables.
        var instancePointers = image.ReadMappedUWordArray(image.ImageBase + 0x12D0650, 0x6CCE8 / 8);
        _genericInstances = instancePointers.Select((p, i) => (p, i)).ToDictionary(p => p.p, p => p.i);
        _genericClasses = image.ReadMappedUWordArray(image.ImageBase + 0x10EAED0, 0x217B5);
        Binary = new Il2CppBinaryX64(image, status);
        ReadBinary(instancePointers);
    }

    private int Intern(ulong value)
    {
        if (_strings.TryGetValue(value, out var index))
            return index;
        var text = DecodeString(value);
        index = Metadata.Strings.Count;
        Metadata.Strings.Add(index, text);
        _strings.Add(value, index);
        return index;
    }

    private string DecodeString(ulong value)
    {
        // 0x1800325A0 returns signed identifiers unchanged and decodes other identifiers in 8-byte blocks.
        if ((long)value < 0)
            return HygNames.DecodeIdentifier(value);
        if (value == uint.MaxValue)
            return "";
        var length = (int)(value >> 24 & 255);
        var offset = 0xDC6C74 + (int)(value & 0xFFFFFF);
        var rounded = (length + 7) & ~7;
        if (offset > 0x13500EC - length)
            throw new InvalidDataException($"HYG string identifier {value:X16} exceeds the encrypted string section.");
        Span<byte> bytes = stackalloc byte[rounded];
        var state = (uint)(value ^ (value >> 32));
        for (var i = 0; i < rounded; i += 8)
        {
            var key = unchecked(0xBF911AEBA27EFF54UL * state + (i == 0 ? 0x9E9F210F21712FCCUL : 0xFB7F342761726F96UL));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[i..], U64(_data, offset + i) ^ key);
            state = unchecked(state + 0x40013FCA);
        }
        return Encoding.UTF8.GetString(bytes[..length]);
    }

    private void ReadMetadata()
    {
        Metadata.Types = Records(_data, 0x18F4ED4, 61782, 92, ReadType);
        Metadata.Methods = Records(_data, 0x293CA84, 534040, 32, ReadMethod);
        var types = Metadata.Types;
        var fieldCount = types.Max(t => t.FieldCount == 0 ? 0 : (int)t.FieldIndex + t.FieldCount);
        var propertyCount = types.Max(t => t.PropertyCount == 0 ? 0 : (int)t.PropertyIndex + t.PropertyCount);
        var eventCount = types.Max(t => t.EventCount == 0 ? 0 : (int)t.EventIndex + t.EventCount);
        var paramCount = Metadata.Methods.Max(m => m.ParameterCount == 0 ? 0 : (int)m.ParameterStart + m.ParameterCount);
        if (
            fieldCount > (0x42A359C - 0x3FCF93C) / 12
            || propertyCount > (0x44D4CC - 0x2BF600) / 20
            || eventCount > (0x1846778 - 0x1842BD8) / 24
            || paramCount > (0x2613B3C - 0x2081324) / 12
        )
            throw new InvalidDataException("HYG metadata member counts exceed their record sections.");
        // Class::SetupFields (0x180E2EB40) and Method::GetParameters (0x180E6B53F).
        Metadata.Fields = Records(_data, 0x3FCF93C, fieldCount, 12, (d, i) =>
            new Il2CppFieldDefinition
            {
                TypeIndex = unchecked(I32(d, 0) + (int)0xF904E918),
                NameIndex = Intern(U64(d, 4) ^ 0x5EB8E6677FF71BC3),
                Token = 0x04000001u + (uint)i,
            }
        );
        Metadata.Params = Records(_data, 0x2081324, paramCount, 12, (d, i) =>
            new Il2CppParameterDefinition
            {
                NameIndex = Intern(U64(d, 0) ^ 0x2AA39F7C51007740),
                TypeIndex = unchecked(I32(d, 8) + (int)0x838D58E0),
                Token = 0x08000001u + (uint)i,
            }
        );
        Metadata.Properties = Records(_data, 0x2BF600, propertyCount, 20, ReadProperty);
        Metadata.Events = Records(_data, 0x1842BD8, eventCount, 24, ReadEvent);
        Metadata.GenericContainers = Records(_data, 0x3B9AEB0, 8895, 16, static (d, _) =>
            new Il2CppGenericContainer
            {
                IsMethod = I32(d, 4) ^ 0x26CAFFFE,
                GenericParameterStart = I32(d, 0) - 0x4D9C24A8,
                TypeArgc = I32(d, 12) ^ 0x24254263,
                OwnerIndex = I32(d, 8) - 0x43809AEF,
            }
        );
        var genericParameters = Metadata.GenericContainers.Max(c => (int)c.GenericParameterStart + c.TypeArgc);
        // GenericParameterInfo (0x180E34E2A) and the constraint lookup at 0x180E28497.
        Metadata.GenericParameters = Records(_data, 0x46EE50, genericParameters, 20, (d, _) =>
            new Il2CppGenericParameter
            {
                OwnerIndex = I32(d, 8) ^ 0x59D8AC2A,
                NameIndex = Intern(unchecked(U64(d, 0) + 0xCD2991FFA1D4380B)),
                ConstraintsStart = (short)(U16(d, 16) ^ 0xAE8C),
                Flags = (ushort)(U16(d, 18) ^ 0x5785),
                ConstraintsCount = (short)(U16(d, 14) - 0x1D29),
                Num = (ushort)(U16(d, 12) ^ 0xC720),
            }
        );
        var constraints = Metadata.GenericParameters.Max(p => p.ConstraintsCount == 0 ? 0 : p.ConstraintsStart + p.ConstraintsCount);
        Metadata.GenericConstraintIndices = Records(_data, 0x42A359C, constraints, 4, static (d, _) => new TypeIndex(I32(d, 0)));
        Metadata.NestedTypeIndices = Records(
            _data,
            0x3B52F98,
            types.Max(t => t.NestedTypeCount == 0 ? 0 : (int)t.NestedTypeIndex + t.NestedTypeCount),
            4,
            static (d, _) => I32(d, 0)
        );
        Metadata.InterfaceUsageIndices = Records(
            _data,
            0x28B8FC,
            types.Max(t => t.InterfacesCount == 0 ? 0 : (int)t.InterfacesIndex + t.InterfacesCount),
            4,
            static (d, _) => new TypeIndex(I32(d, 0))
        );
        Metadata.InterfaceOffsets = Records(
            _data,
            0x958320,
            types.Max(t => t.InterfaceOffsetsCount == 0 ? 0 : (int)t.InterfaceOffsetsStart + t.InterfaceOffsetsCount),
            8,
            static (d, _) => new Il2CppInterfaceOffsetPair { InterfaceTypeIndex = I32(d, 0), Offset = I32(d, 4) }
        );
        Metadata.VTableMethodIndices = Records(
            _data,
            0x2656604,
            types.Max(t => t.VTableCount == 0 ? 0 : t.VTableIndex + t.VTableCount),
            4,
            static (d, _) => NormalizeUsage(U32(d, 0))
        );
        ReadAssemblies();
        ReadDefaultsAndAttributes();
        ReadLiterals();
    }
}
