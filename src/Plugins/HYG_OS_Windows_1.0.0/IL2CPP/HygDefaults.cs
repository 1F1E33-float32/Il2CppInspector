using System.Buffers.Binary;
using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ReadDefaultsAndAttributes()
    {
        // Field::GetDefaultValue (0x180026330) and Method::GetParamDefaultValue (0x18003BA60).
        Metadata.FieldDefaultValues = Records(_data, 0x1846778, 0xE89D, 12, static (d, _) =>
            new Il2CppFieldDefaultValue
            {
                FieldIndex = I32(d, 0) - 0x6966D3DA,
                TypeIndex = I32(d, 4) ^ 0x3094FABE,
                DataIndex = I32(d, 8) ^ 0x44F43D1B,
            }
        );
        Metadata.ParameterDefaultValues = Records(_data, 0x44D4CC, 0x2CCB, 12, static (d, _) =>
            new Il2CppParameterDefaultValue
            {
                ParameterIndex = I32(d, 8) ^ 0x528D8AD3,
                TypeIndex = unchecked(I32(d, 0) + (int)0xE10F9ACD),
                DataIndex = I32(d, 4) ^ 0x0C647D8F,
            }
        );
        // The custom attribute lookup at 0x180DB2360 reads the decoded offsets into 0x534788.
        var count = checked((int)Metadata.Images.Max(i => (uint)i.CustomAttributeStart + i.CustomAttributeCount));
        const int rangeOffset = 0x1E61E84;
        CheckRange(_data, rangeOffset, checked((count + 1) * 8));
        var ranges = new byte[(count + 1) * 8];
        uint previous = 0;
        for (var i = 0; i <= count; i++)
        {
            var record = rangeOffset + i * 8;
            var offset = U32(_data, record) - 0x227BF973;
            if (offset > 0x958320 - AttributeDataOffset || offset < previous)
                throw new InvalidDataException($"HYG attribute range {i} exceeds the attribute data section.");
            BinaryPrimitives.WriteUInt32LittleEndian(ranges.AsSpan(i * 8), U32(_data, record + 4) ^ 0x7D4784E8);
            BinaryPrimitives.WriteUInt32LittleEndian(ranges.AsSpan(i * 8 + 4), offset);
            previous = offset;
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
        // GetStringLiteralFromIndex (0x18001CD34) and the block decoder (0x18001D850).
        const int count = 78712;
        Metadata.StringLiterals = new string[count];
        for (var i = 0; i < count; i++)
        {
            var offset = unchecked(I32(_data, 0x3AB871C + i * 8) + (int)0xC6339F1A);
            var length = unchecked(I32(_data, 0x3AB8718 + i * 8) + (int)0xE948AF84);
            if (offset < 0 || length < 0 || offset > 0xD063F8 - 0xA675F8 || length > 0xD063F8 - 0xA675F8 - offset)
                throw new InvalidDataException($"HYG string literal {i} exceeds its encrypted data section.");
            var key = unchecked(
                0x3297820925163EB7UL * (0x2253F48F711CA0FCUL * (0x27718B3E4F2CD61DUL * (ulong)i ^ 0x1ACF33167978486CUL) ^ 0x2C5FB0273F3288D8UL)
                + 0x56782257E11DE36AUL
            );
            Metadata.StringLiterals[i] = DecodeBlocks(_data, 0xA675F8 + offset, length, key, 0x4BE09D2239DA2AA8);
        }
    }

    public override (ulong Address, object Value) DecodeDefault(int typeIndex, int dataIndex, Il2CppBinary binary)
    {
        if (dataIndex == -1)
            return (0, null);
        if ((uint)dataIndex >= 0xDC6C74 - 0xD30C70 || (uint)typeIndex >= binary.TypeReferences.Length)
            throw new InvalidDataException($"HYG default value at index {dataIndex} has an invalid offset or type index {typeIndex}.");
        var offset = 0xD30C70 + dataIndex;
        return ((ulong)offset, DecodeConstant(Metadata, offset, binary.TypeReferences[typeIndex].Type));
    }
}
