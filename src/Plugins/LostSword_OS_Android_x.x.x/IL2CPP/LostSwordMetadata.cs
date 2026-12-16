using System.Buffers.Binary;

namespace Il2CppInspector.Plugin.LostSword;

internal static class LostSwordMetadata
{
    private const int HeaderSize = 0x100;
    private const int KeyLength = 0x5DA;

    // BMP key bytes 0..11 XOR the stock sanity, version and header-size words.
    internal static bool HasEncryptedHeader(ReadOnlySpan<byte> data) =>
        data.Length >= HeaderSize
        && BinaryPrimitives.ReadUInt32LittleEndian(data) == 0xFF6B56ED
        && BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) == 31
        && BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) == 0x00360100;

    internal static byte[] FindKey(Stream binary, CancellationToken cancellation = default)
    {
        if (!binary.CanSeek || binary.Length < 64)
            return null;
        var position = binary.Position;
        try
        {
            binary.Position = 0;
            Span<byte> header = stackalloc byte[64];
            binary.ReadExactly(header);
            if (!header[..6].SequenceEqual<byte>([0x7F, 0x45, 0x4C, 0x46, 2, 1]) || BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) != 183)
                return null;

            // The BMP moves between builds. Scan raw bytes before ELF relocations,
            // retaining overlap so a key crossing a read boundary is still found.
            var buffer = new byte[0x10000 + KeyLength - 1];
            ReadOnlySpan<byte> signature = [0x42, 0x4D, 0xDA, 0x05, 0, 0];
            var carry = 0;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var read = binary.Read(buffer, carry, 0x10000);
                if (read == 0)
                    return null;
                var available = carry + read;
                var bytes = buffer.AsSpan(0, available);
                var start = 0;
                while (start <= available - KeyLength)
                {
                    var index = bytes[start..].IndexOf(signature);
                    if (index < 0)
                        break;
                    start += index;
                    if (start > available - KeyLength)
                        break;
                    var key = bytes.Slice(start, KeyLength);
                    if (
                        BinaryPrimitives.ReadUInt32LittleEndian(key[10..]) == 54
                        && BinaryPrimitives.ReadUInt32LittleEndian(key[14..]) == 40
                        && BinaryPrimitives.ReadInt32LittleEndian(key[18..]) == 25
                        && BinaryPrimitives.ReadInt32LittleEndian(key[22..]) == 19
                        && BinaryPrimitives.ReadUInt16LittleEndian(key[26..]) == 1
                        && BinaryPrimitives.ReadUInt16LittleEndian(key[28..]) == 24
                    )
                        return key.ToArray();
                    start++;
                }
                carry = Math.Min(KeyLength - 1, available);
                bytes[^carry..].CopyTo(buffer);
            }
        }
        finally
        {
            binary.Position = position;
        }
    }

    internal static bool HasLayout(ReadOnlySpan<byte> data, bool swapped)
    {
        if (
            data.Length < HeaderSize
            || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xFAB11BAF
            || BinaryPrimitives.ReadInt32LittleEndian(data[4..]) != 31
            || BinaryPrimitives.ReadInt32LittleEndian(data[8..]) != HeaderSize
        )
            return false;

        for (var slot = 8; slot < HeaderSize; slot += 8)
        {
            var (offset, size) = Section(data, slot);
            if (offset < HeaderSize || offset > data.Length || size < 0 || size > data.Length - offset)
                return false;
            for (var previous = 8; size > 0 && previous < slot; previous += 8)
            {
                var (otherOffset, otherSize) = Section(data, previous);
                if (otherSize > 0 && offset < otherOffset + otherSize && otherOffset < offset + size)
                    return false;
            }
        }
        var (stringsOffset, stringsSize) = Section(data, 0x18);
        var strings = data.Slice(stringsOffset, stringsSize);
        ReadOnlySpan<(int Slot, int Stride, int TokenOffset, int Tag)> tables =
        [
            (swapped ? 0x60 : 0x30, 36, 24, 6),
            (swapped ? 0x30 : 0x60, 12, 8, 4),
            (swapped ? 0x48 : 0x58, 12, 4, 8),
        ];
        foreach (var (slot, stride, tokenOffset, tag) in tables)
        {
            var (offset, size) = Section(data, slot);
            if (size == 0 || size % stride != 0)
                return false;
            for (var record = offset; record < offset + size; record += stride)
            {
                var name = BinaryPrimitives.ReadInt32LittleEndian(data[record..]);
                var token = BinaryPrimitives.ReadUInt32LittleEndian(data[(record + tokenOffset)..]);
                // Generated parameters may carry the nil token 0x08000000.
                if (name < 0 || name >= stringsSize || (name > 0 && strings[name - 1] != 0) || (token != 0 && token >> 24 != tag))
                    return false;
            }
        }
        var (_, defaultSize) = Section(data, swapped ? 0x58 : 0x48);
        ReadOnlySpan<(int Slot, int MemberSlot)> defaults = [(0x40, swapped ? 0x30 : 0x60), (0x38, swapped ? 0x48 : 0x58)];
        foreach (var (slot, memberSlot) in defaults)
        {
            var (offset, size) = Section(data, slot);
            var count = Section(data, memberSlot).Size / 12;
            if (size % 12 != 0)
                return false;
            for (var record = offset; record < offset + size; record += 12)
            {
                var index = BinaryPrimitives.ReadInt32LittleEndian(data[record..]);
                var type = BinaryPrimitives.ReadInt32LittleEndian(data[(record + 4)..]);
                var value = BinaryPrimitives.ReadInt32LittleEndian(data[(record + 8)..]);
                if (index < 0 || index >= count || type < 0 || value < -1 || value >= defaultSize)
                    return false;
            }
        }
        return true;
    }

    private static (int Offset, int Size) Section(ReadOnlySpan<byte> data, int slot) =>
        (BinaryPrimitives.ReadInt32LittleEndian(data[slot..]), BinaryPrimitives.ReadInt32LittleEndian(data[(slot + 4)..]));
}
