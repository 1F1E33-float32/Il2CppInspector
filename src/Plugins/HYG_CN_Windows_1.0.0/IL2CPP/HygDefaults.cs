using System.Buffers.Binary;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ReadDefaultsAndAttributes()
    {
        // GetFieldDefaultValue 0x180021160 and GetParameterDefaultValue 0x180039E80.
        Metadata.FieldDefaultValues = Records(
            Data,
            0x58964,
            0xE89D,
            12,
            static (d, _) =>
                new Il2CppFieldDefaultValue
                {
                    DataIndex = I32(d, 4) ^ 0x1488A057,
                    TypeIndex = I32(d, 0) ^ 0x3EFCDA7D,
                    FieldIndex = unchecked(I32(d, 8) - 0x223B1449),
                }
        );
        Metadata.ParameterDefaultValues = Records(
            Data,
            0x3D6CCE8,
            0x2CCB,
            12,
            static (d, _) =>
                new Il2CppParameterDefaultValue
                {
                    ParameterIndex = unchecked(I32(d, 0) - 0x4945522E),
                    TypeIndex = unchecked(I32(d, 8) - 0x5507BCCE),
                    DataIndex = I32(d, 4) ^ 0x37C7BBC1,
                }
        );
        // GetCustomAttributeTypeToken 0x180E15150 and GetCustomAttributeDataReader 0x180039BA0.
        var count = checked((int)Metadata.Images.Max(static i => (uint)i.CustomAttributeStart + i.CustomAttributeCount));
        CheckRange(Data, 0x11DCE50, checked((count + 1) * 8));
        var ranges = new byte[(count + 1) * 8];
        for (var i = 0; i <= count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ranges.AsSpan(i * 8), unchecked(U32(Data, 0x11DCE50 + i * 8) - 0x2A9F3E0A));
            var offset = U32(Data, 0x11DCE54 + i * 8) ^ 0x69C92749;
            if (offset > 0x19DCF14 - 0x15B937C || (i > 0 && offset < (U32(Data, 0x11DCE4C + i * 8) ^ 0x69C92749)))
                throw new InvalidDataException($"HYG attribute range {i} exceeds the attribute data section.");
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
        // GetStringLiteralFromIndex 0x1800142F0 decrypts UTF-8 blocks with a per-literal key (0x180046B90).
        const int count = (0x811DA8 - 0x7781E8) / 8;
        Metadata.StringLiterals = new string[count];
        for (var i = 0; i < count; i++)
        {
            var offset = unchecked(I32(Data, 0x7781E8 + i * 8) - 0x0E9317EB);
            var length = unchecked(I32(Data, 0x7781EC + i * 8) - 0x3BA76D9F);
            if (offset < 0 || length < 0 || offset > 0x10D4268 - 0xE35468 || length > 0x10D4268 - 0xE35468 - offset)
                throw new InvalidDataException($"HYG string literal {i} exceeds its encrypted data section.");
            var key = unchecked(
                0x44DA7C676D741149UL * ((0xF4112B3C97C003B0UL * (ulong)i + 0x1CB0B57B4484F104UL) ^ 0x7E9EAEC353646C40UL) ^ 0x66B56308264FF8C8UL
            );
            Metadata.StringLiterals[i] = DecodeBlocks(Data, checked(0xE35468 + offset), length, key, 0x2DC0120E7475151C);
        }
    }

    public override (ulong Address, object Value) DecodeDefault(int typeIndex, int dataIndex, Il2CppBinary binary)
    {
        if (dataIndex == -1)
            return (0, null);
        var offset = checked(0x41D25D8 + dataIndex);
        if (offset < 0x41D25D8 || offset >= 0x423C12C)
            throw new InvalidDataException($"HYG default value data index {dataIndex} exceeds its section.");
        return ((ulong)offset, DecodeConstant(Metadata, offset, binary.TypeReferences[typeIndex].Type));
    }
}
