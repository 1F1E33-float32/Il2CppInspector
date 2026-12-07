// ZZZ 3.4.0 Windows record layouts, decoded from the MORAX loaders and verified against the shipped metadata.
using System.Reflection;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Next.Metadata;

internal static class Il2CppTypeDefinitionReader
{
    // 0x1A1A73388 initializes classes from the 80-byte definitions; member setup consumes the remaining ranges.
    internal static Il2CppTypeDefinition FromZzz(ReadOnlySpan<byte> d) =>
        new()
        {
            ByValTypeIndex = I32(d, 0x0C),
            Token = U32(d, 0x14),
            MethodIndex = I32(d, 0x2C),
            NameIndex = I32(d, 0x10),
            ByRefTypeIndex = I32(d, 0x30),
            Flags = (TypeAttributes)U32(d, 0x28),
            VTableIndex = I32(d, 0x20),
            FieldIndex = I32(d, 0x00),
            NamespaceIndex = I32(d, 0x1C),
            ParentIndex = I32(d, 0x18),
            DeclaringTypeIndex = I32(d, 0x04),
            ElementTypeIndex = I32(d, 0x24),
            PropertyIndex = I32(d, 0x08),
            PropertyCount = U16(d, 0x46),
            EventIndex = I16(d, 0x44),
            GenericContainerIndex = Index16(U16(d, 0x3E)),
            // Preserve the complete u16, including packing and default-size flags.
            Bitfield = Il2CppTypeDefinitionBitfield.FromRawValue(U16(d, 0x3A)),
            NestedTypeCount = U16(d, 0x36),
            FieldCount = U16(d, 0x34),
            VTableCount = U16(d, 0x42),
            MethodCount = U16(d, 0x48),
            InterfaceOffsetsCount = U16(d, 0x4C),
            InterfacesCount = U16(d, 0x40),
            NestedTypeIndex = U16(d, 0x38),
            InterfacesIndex = U16(d, 0x4E),
            EventCount = U16(d, 0x3C),
            InterfaceOffsetsStart = U16(d, 0x4A),
        };
}

internal static class Il2CppMethodDefinitionReader
{
    // Method setup at 0x1802B91A0 and parameter setup at 0x1802CC030.
    internal static Il2CppMethodDefinition FromZzz(ReadOnlySpan<byte> d) =>
        new()
        {
            Token = U32(d, 0x10),
            DeclaringType = I32(d, 0x08),
            ParameterStart = I32(d, 0x00),
            ReturnType = I32(d, 0x0C),
            NameIndex = I32(d, 0x04),
            ImplFlags = U16(d, 0x16),
            Flags = U16(d, 0x1A),
            GenericContainerIndex = Index16(U16(d, 0x14)),
            Slot = U16(d, 0x18),
            ParameterCount = d[0x1C],
            InvokerIndex = -1,
        };
}

internal static class Il2CppFieldDefinitionReader
{
    // Field setup at 0x1802B7810 keeps the index-derived key in 64 bits until the dword combination.
    internal static Il2CppFieldDefinition FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked((uint)(((0x32AAA02F40C2UL * (uint)i + 0x1452B74E0C38UL) >> 0x0F) + 0x654E40E9UL));
        return new()
        {
            TypeIndex = unchecked((int)(U32(d, 0) ^ k ^ 0x18A8D88Eu)),
            NameIndex = unchecked((int)((U32(d, 4) - 0x6FC3E05Au) ^ k ^ 0x4DDE0185u)),
            Token = unchecked((U32(d, 8) - 0x3829ABADu) ^ k ^ 0x4DDE0185u),
        };
    }
}

internal static class Il2CppParameterDefinitionReader
{
    // 0x1802CC030 uses the global parameter ordinal, not the local position in a method.
    internal static Il2CppParameterDefinition FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked(0x4F1DF7BBu * (uint)((0x355E6FD9781DUL * (uint)i + 0x48B069E275AD1UL) >> 0x14));
        return new()
        {
            Token = unchecked(U32(d, 8) - k + 0x290D1116u),
            NameIndex = unchecked((int)((U32(d, 0) ^ 0x3C028989u) - k - 0x740A7A7Fu)),
            TypeIndex = unchecked((int)((U32(d, 4) ^ 0x6F0FEDEBu) - k - 0x740A7A7Fu)),
        };
    }
}

internal static class Il2CppPropertyDefinitionReader
{
    // Property setup at 0x1802B9D10; its token retains the runtime PropertyInfo cipher after the first XOR.
    internal static Il2CppPropertyDefinition FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked((uint)((((0x1B3F936DC608UL * (uint)i) >> 0x0B) ^ 0x550551C5UL) + 0x4AC7460FUL));
        return new()
        {
            Token = U32(d, 4) ^ k ^ 0x1253FA99u ^ 0x2626C9C3u,
            NameIndex = unchecked((int)((U32(d, 0) - 0x44BD1D5Bu) ^ k)),
            Get = Index16(unchecked((ushort)(U16(d, 0x0A) ^ k ^ 0x3F53u))),
            Attrs = (PropertyAttributes)unchecked((ushort)(U16(d, 0x0C) ^ k ^ 0xAE14u)),
            Set = Index16(unchecked((ushort)(U16(d, 0x08) ^ k ^ 0x7EAEu))),
        };
    }
}

internal static class Il2CppEventDefinitionReader
{
    // Event setup at 0x1802B9850 truncates accessor indices only after applying the record cipher.
    internal static Il2CppEventDefinition FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked((uint)((((0x4D59BDC5UL * ((0x6562UL * (uint)i + 0x6D05882CUL) ^ 0x789A0BE5UL)) >> 0x0B) ^ 0x41AA30B0UL) + 0x6041B981UL));
        return new()
        {
            TypeIndex = unchecked((int)((U32(d, 4) ^ 0x7E2B1E92u) - k)),
            NameIndex = unchecked((int)(U32(d, 0) - k - 0x36F6C248u)),
            Token = unchecked(U32(d, 8) - k - 0x131223F5u),
            Raise = Index16(unchecked((ushort)(U16(d, 0x10) - k + 0x695Bu))),
            Add = Index16(unchecked((ushort)((U16(d, 0x0C) ^ 0xD83Au) - k))),
            Remove = Index16(unchecked((ushort)(U16(d, 0x0E) - k + 0x1DBDu))),
        };
    }
}

internal static class Il2CppImageDefinitionReader
{
    // Image decoding at 0x1802A9110 folds both on-disk and runtime Il2CppImage ciphers.
    internal static Il2CppImageDefinition FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked(0x3CDCFC86u * (uint)((0x4FB2EF13UL * ((0x62C3UL * (uint)i) ^ 0x1F31AC2CUL)) >> 0x0C));
        return new()
        {
            CustomAttributeCount = unchecked(U32(d, 0x14) - k - 0x68F5B04Au - 0x5F7C950Bu),
            TypeCount = unchecked(U32(d, 0x18) - k + 0x7BC3BAADu),
            AssemblyIndex = unchecked((int)((U32(d, 0x0C) ^ 0x423CA72Du) - k - 0x7EDE2505u)),
            ExportedTypeCount = unchecked(U32(d, 0x04) - k + 0x36147D3Au - 0x16472B37u),
            Token = unchecked((U32(d, 0x10) ^ 0x7366A399u) - k - 0x0F25BAA0u - 0x6FB86A65u),
            NameIndex = unchecked((int)(U32(d, 0x24) - k + 0x1378035Du)),
            EntryPointIndex = unchecked((int)(U32(d, 0x00) - k + 0x43B3E0C4u)),
            ExportedTypeStart = unchecked((int)(((U32(d, 0x08) ^ 0x22720F1Du) - k - 0x7EDE2505u) ^ 0x1016CB97u)),
            CustomAttributeStart = unchecked((int)(U32(d, 0x1C) - k + 0x679203F0u - 0x4B6B4ED8u)),
            TypeStart = unchecked((int)(U32(d, 0x20) - k + 0x7FF873D7u)),
        };
    }
}

internal static class Il2CppGenericContainerReader
{
    // Generic ownership at 0x1802E2C00 and argument enumeration at 0x1802E2D00.
    internal static Il2CppGenericContainer FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked((uint)((((0x3B6DEED1AEUL * (uint)i) >> 0x0A) ^ 0x3EDAA02AUL) + 0x26E1D3EAUL));
        return new()
        {
            GenericParameterStart = unchecked((int)((U32(d, 0) ^ 0x59696CBDu) - k)),
            OwnerIndex = unchecked((int)((U32(d, 4) ^ 0x6A4AE134u) - k)),
            // The encoded predicate marks type ownership; the stock container stores the inverse.
            IsMethod = unchecked(U32(d, 8) - 0x07C8A99Du) == k ? 0 : 1,
            TypeArgc = unchecked((int)((U32(d, 0x0C) ^ 0x647B6DB6u) - k)),
        };
    }
}

internal static class Il2CppGenericParameterReader
{
    // 0x1808C02A0 exposes the owner, variance, ordinal and constraint range from the 14-byte record.
    internal static Il2CppGenericParameter FromZzz(ReadOnlySpan<byte> d) =>
        new()
        {
            NameIndex = I32(d, 0),
            Flags = U16(d, 0x0A),
            ConstraintsStart = I16(d, 6),
            Num = U16(d, 0x0C),
            ConstraintsCount = I16(d, 8),
            OwnerIndex = U16(d, 4),
        };
}

internal static class Il2CppCustomAttributeTypeRangeReader
{
    // 0x1802C9B60 extracts count from the high byte of the second dword.
    internal static Il2CppCustomAttributeTypeRange FromZzz(ReadOnlySpan<byte> d) =>
        new()
        {
            Start = (int)(U32(d, 4) & 0xFFFFFF),
            Count = (int)(U32(d, 4) >> 24),
            Token = U32(d, 0),
        };
}

internal static class Il2CppFieldDefaultValueReader
{
    // 0x1802C0840 finds the field in +4 and reads the data index/type from +0/+8.
    internal static Il2CppFieldDefaultValue FromZzz(ReadOnlySpan<byte> d) =>
        new()
        {
            DataIndex = I32(d, 0),
            TypeIndex = I32(d, 8),
            FieldIndex = I32(d, 4),
        };
}

internal static class Il2CppParameterDefaultValueReader
{
    // 0x1802CDAA0 locates the global parameter ordinal in +4.
    internal static Il2CppParameterDefaultValue FromZzz(ReadOnlySpan<byte> d) =>
        new()
        {
            TypeIndex = I32(d, 8),
            ParameterIndex = I32(d, 4),
            DataIndex = I32(d, 0),
        };
}

internal static class Il2CppFieldRefReader
{
    // Metadata usage kind 4 at 0x1802C7EA0; both multiplications preceding the shifts remain 64-bit.
    internal static Il2CppFieldRef FromZzz(ReadOnlySpan<byte> d, int i)
    {
        var k = unchecked(0x21BAFC8Fu * (uint)((0x462D187CUL * ((0x10BC5AD2UL * ((0x9D66UL * (uint)i) ^ 0x7E12D797UL)) >> 0x10)) >> 0x13));
        return new() { TypeIndex = unchecked((int)((U32(d, 0) ^ 0x4190EC26u) - k)), FieldIndex = unchecked((int)((U32(d, 4) ^ 0x45EC2E89u) - k)) };
    }
}

internal static class Il2CppInterfaceOffsetPairReader
{
    // Interface setup at 0x1802B7D70 sign-extends the trailing 16-bit slot.
    internal static Il2CppInterfaceOffsetPair FromZzz(ReadOnlySpan<byte> d, int _) => new() { InterfaceTypeIndex = I32(d, 0), Offset = I16(d, 4) };
}
