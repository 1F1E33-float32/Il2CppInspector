using System.Buffers.Binary;
using UnicornEngine;
using UnicornEngine.Const;

namespace Il2CppInspector.Plugin.CodePhil;

internal static class CodePhilMetadata
{
    private const long StackAddress = 0x700000000000;
    private const long StackSize = 0x100000;
    private const long ReturnAddress = StackAddress + StackSize;
    private const long OutputAddress = ReturnAddress + 0x800;
    private const long MetadataAddress = 0x710000000000;
    private const int MaximumMetadataSize = 256 * 1024 * 1024;
    private const uint ContainerMagic = 0x1357FEDA;
    private const uint MetadataMagic = 0xFAB11BAF;
    private const int PayloadOffset = 0x148;
    private const int SignatureSize = 8;

    // The payload must also hold the IL2CPP sanity, version and header size words.
    private const int MinimumMetadataSize = PayloadOffset + SignatureSize + 12;
    private const int BlockSize = 1024 * 1024;
    private const int PageSize = 0x1000;
    private const int InstructionWindow = 32;
    private const long EmulationTimeout = 120000000;

    // global-metadata.dat is a Code Philosophy container (com.tencent.VGame 0.1.32.5):
    // +0x000 u32 magic 0x1357FEDA, +0x004 u32 payload size, +0x008 0x100-byte key, +0x108 0x40-byte state,
    // +0x148 payload holding "CODEPHIL" followed by the stock global-metadata.dat.
    // The decoder at 0x7947CD8 checks the magic and size, decrypts the payload in 0x40-byte blocks through the
    // obfuscated block routine at 0x794E6AC (256-entry jump table at 0x4A8AC54), compares the first eight bytes
    // with "CODEPHIL" (0x39545C2) by the memcmp call at 0x7947D68, then stores container + 0x150 and returns 1.
    internal static bool HasHeader(ReadOnlySpan<byte> metadata) =>
        metadata.Length >= MinimumMetadataSize
        && metadata.Length <= MaximumMetadataSize
        && BinaryPrimitives.ReadUInt32LittleEndian(metadata) == ContainerMagic
        && BinaryPrimitives.ReadUInt32LittleEndian(metadata[4..]) == metadata.Length - PayloadOffset;

    internal static bool ContainsSignature(Stream binary)
    {
        binary.Position = 0;
        var buffer = new byte[BlockSize + SignatureSize];
        var carry = 0;
        while (true)
        {
            var read = binary.Read(buffer, carry, BlockSize);
            if (read == 0)
                return false;
            var available = carry + read;
            if (buffer.AsSpan(0, available).IndexOf("CODEPHIL\0"u8) >= 0)
                return true;
            carry = Math.Min(SignatureSize, available);
            buffer.AsSpan(available - carry, carry).CopyTo(buffer);
        }
    }

    // The decoder's only reference to its signature string is the ADRP/ADD pair before the memcmp call,
    // so that pair identifies the function and the call site that the emulator replaces.
    internal static List<(ulong Start, ulong Compare)> FindDecoder(IFileFormatStream image, CancellationToken cancellationToken = default)
    {
        var sections = image.GetSections().ToArray();
        HashSet<ulong> signatures = [];
        foreach (var section in sections.Where(static section => !section.IsExec && !section.IsBSS))
        {
            for (var offset = 0; offset < section.ImageLength; offset += BlockSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = image.ReadBytes(section.ImageStart + offset, Math.Min(BlockSize + SignatureSize, section.ImageLength - offset));
                var start = 0;
                while (true)
                {
                    var index = bytes.AsSpan(start).IndexOf("CODEPHIL\0"u8);
                    if (index < 0)
                        break;
                    signatures.Add(section.VirtualStart + (ulong)(offset + start + index));
                    start += index + SignatureSize + 1;
                }
            }
        }

        List<(ulong Start, ulong Compare)> decoders = [];
        if (signatures.Count == 0)
            return decoders;
        var pages = signatures.Select(static signature => signature & ~0xFFFUL).ToHashSet();
        foreach (var section in sections.Where(static section => section.IsExec))
        {
            for (var offset = 0; offset < section.ImageLength; offset += BlockSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = image.ReadBytes(section.ImageStart + offset, Math.Min(BlockSize + InstructionWindow, section.ImageLength - offset));
                for (var index = 0; index < Math.Min(BlockSize, bytes.Length - InstructionWindow); index += 4)
                {
                    var instruction = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index));
                    if ((instruction & 0x9F000000) != 0x90000000)
                        continue;
                    var page = Page(instruction, section.VirtualStart + (ulong)(offset + index));
                    if (!pages.Contains(page))
                        continue;
                    var register = instruction & 0x1F;
                    for (var next = index + 4; next < index + InstructionWindow; next += 4)
                    {
                        var add = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(next));
                        if ((add & 0xFFC00000) != 0x91000000 || (add >> 5 & 0x1F) != register)
                            continue;
                        if (!signatures.Contains(page + (add >> 10 & 0xFFF)))
                            break;
                        for (var call = next + 4; call < index + InstructionWindow; call += 4)
                        {
                            if ((BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(call)) & 0xFC000000) != 0x94000000)
                                continue;
                            var xref = section.VirtualStart + (ulong)(offset + index);
                            decoders.Add((FindFunctionStart(image, sections, xref), section.VirtualStart + (ulong)(offset + call)));
                            break;
                        }
                        break;
                    }
                }
            }
        }
        return [.. decoders.Distinct()];
    }

    // ADRP: the 21-bit signed page offset is split across immlo (bits 30-29) and immhi (bits 23-5).
    private static ulong Page(uint instruction, ulong address)
    {
        var immediate = (int)(instruction >> 29 & 3) | (int)(instruction >> 3 & 0x1FFFFC);
        if ((immediate & 0x100000) != 0)
            immediate -= 0x200000;
        return (address & ~0xFFFUL) + (ulong)(immediate << 12);
    }

    // .eh_frame_hdr search table: version 1, pcrel|sdata4 frame pointer, udata4 count, then datarel|sdata4
    // (initial location, FDE) pairs sorted by initial location; datarel is relative to the header start.
    private static ulong FindFunctionStart(IFileFormatStream image, Section[] sections, ulong address)
    {
        var header =
            sections.FirstOrDefault(static section => section.Name == ".eh_frame_hdr")
            ?? throw new NotSupportedException("Code Philosophy metadata requires .eh_frame_hdr to locate its decoder function.");
        var descriptor = image.ReadBytes(header.ImageStart, 12);
        if (descriptor[0] != 1 || descriptor[1] != 0x1B || descriptor[2] != 0x03 || descriptor[3] != 0x3B)
            throw new NotSupportedException("Code Philosophy metadata requires a .eh_frame_hdr search table with datarel|sdata4 entries.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(8));
        if (count <= 0 || 12 + (long)count * 8 > header.ImageLength)
            throw new InvalidDataException("The .eh_frame_hdr search table length is invalid.");
        var table = (long)header.ImageStart + 12;
        var low = 0;
        var high = count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (image.ReadInt32(table + middle * 8) + (long)header.VirtualStart <= (long)address)
                low = middle;
            else
                high = middle - 1;
        }
        return (ulong)(image.ReadInt32(table + low * 8) + (long)header.VirtualStart);
    }

    internal static byte[] Recover(IFileFormatStream image, byte[] metadata, LoadOptions options)
    {
        if (image.Arch != "ARM64")
            throw new NotSupportedException("Code Philosophy metadata requires an Android ARM64 image.");
        if (!HasHeader(metadata))
            throw new InvalidDataException("Invalid Code Philosophy metadata header.");
        var decoders = FindDecoder(image, options?.CancellationToken ?? default);
        if (decoders.Count != 1)
            throw new InvalidDataException($"Expected one Code Philosophy metadata decoder, found {decoders.Count}.");
        var (start, compare) = decoders[0];
        var reachedCompare = false;
        HashSet<long> mappedPages = [];
        var sections = image.GetSections().Where(static section => section.IsExec || section.IsData || section.IsBSS).ToArray();
        using var emulator = new Unicorn(Common.UC_ARCH_ARM64, Common.UC_MODE_ARM);
        try
        {
            emulator.MemMap(StackAddress, StackSize, Common.UC_PROT_READ | Common.UC_PROT_WRITE);
            emulator.MemMap(ReturnAddress, PageSize, Common.UC_PROT_ALL);
            emulator.MemWrite(ReturnAddress, [0x00, 0x00, 0x20, 0xD4]);
            emulator.MemMap(
                MetadataAddress,
                (ulong)(metadata.Length + PageSize - 1) & ~((ulong)PageSize - 1),
                Common.UC_PROT_READ | Common.UC_PROT_WRITE
            );
            emulator.MemWrite(MetadataAddress, metadata);
            emulator.RegWrite(Arm64.UC_ARM64_REG_SP, StackAddress + StackSize - 8);
            emulator.RegWrite(Arm64.UC_ARM64_REG_X0, MetadataAddress);
            emulator.RegWrite(Arm64.UC_ARM64_REG_X1, OutputAddress);
            emulator.RegWrite(Arm64.UC_ARM64_REG_X30, ReturnAddress);
            options?.CancellationToken.ThrowIfCancellationRequested();
            options?.ProgressCallback?.Invoke(new("Emulate Code Philosophy metadata decoder", 0, 1));
            emulator.AddEventMemHook(
                (Unicorn emulator, int type, long address, int size, long value, object userData) => MapPage(address),
                Common.UC_MEM_READ_UNMAPPED | Common.UC_MEM_WRITE_UNMAPPED,
                null,
                1,
                0
            );
            // The hook range is inclusive, so it must end before the instruction that resumes the decoder.
            emulator.AddCodeHook(StopAtCompare, null, (long)compare, (long)compare + 1);
            using var cancellation = (options?.CancellationToken ?? default).Register(emulator.EmuStop);
            Run((long)start);
            options?.CancellationToken.ThrowIfCancellationRequested();
            if (reachedCompare)
            {
                // The decoder reaches memcmp through a PLT stub; compare in place of the call and resume after it.
                var left = emulator.RegRead(Arm64.UC_ARM64_REG_X0);
                var right = emulator.RegRead(Arm64.UC_ARM64_REG_X1);
                byte[] first = new byte[emulator.RegRead(Arm64.UC_ARM64_REG_X2)];
                byte[] second = new byte[first.Length];
                MapBuffer(left, first.Length);
                MapBuffer(right, second.Length);
                emulator.MemRead(left, first);
                emulator.MemRead(right, second);
                emulator.RegWrite(Arm64.UC_ARM64_REG_X0, first.AsSpan().SequenceCompareTo(second));
                Run((long)compare + 4);
                options?.CancellationToken.ThrowIfCancellationRequested();
            }
            if (emulator.RegRead(Arm64.UC_ARM64_REG_PC) != ReturnAddress)
                throw new InvalidDataException($"The Code Philosophy metadata decoder at 0x{start:X} did not reach its return breakpoint.");
            if (emulator.RegRead(Arm64.UC_ARM64_REG_X0) == 0)
                throw new InvalidDataException("The Code Philosophy metadata decoder rejected the CODEPHIL signature.");
            byte[] pointerBytes = new byte[8];
            emulator.MemRead(OutputAddress, pointerBytes);
            long pointer = BinaryPrimitives.ReadInt64LittleEndian(pointerBytes);
            if (pointer != MetadataAddress + PayloadOffset + SignatureSize)
                throw new InvalidDataException("The Code Philosophy metadata decoder returned an unexpected payload pointer.");
            byte[] decoded = new byte[metadata.Length - PayloadOffset - SignatureSize];
            emulator.MemRead(pointer, decoded);
            if (BinaryPrimitives.ReadUInt32LittleEndian(decoded) != MetadataMagic)
                throw new InvalidDataException("The decoded Code Philosophy metadata has an invalid IL2CPP magic.");
            options?.ProgressCallback?.Invoke(new("Emulate Code Philosophy metadata decoder", 1, 1));
            return decoded;
        }
        catch (UnicornEngineException error)
        {
            throw new InvalidDataException(
                $"Code Philosophy metadata emulation failed at 0x{emulator.RegRead(Arm64.UC_ARM64_REG_PC):X}: {error.Message}",
                error
            );
        }
        finally
        {
            emulator.Close();
        }

        // This Unicorn build does not report fetch faults to hooks, so the decoder is resumed after mapping the missing page.
        void Run(long begin)
        {
            while (true)
            {
                try
                {
                    emulator.EmuStart(begin, ReturnAddress, EmulationTimeout, 0);
                    return;
                }
                catch (UnicornEngineException error) when (error.ErrorNo == Common.UC_ERR_FETCH_UNMAPPED)
                {
                    begin = emulator.RegRead(Arm64.UC_ARM64_REG_PC);
                    if (!MapPage(begin))
                        throw;
                }
            }
        }

        // Buffers the decoder never read itself, such as the signature string, are mapped before the comparison.
        void MapBuffer(long address, int length)
        {
            for (var page = address & ~(PageSize - 1); page < address + length; page += PageSize)
                MapPage(page);
        }

        // Only the image pages the decoder touches are mapped, which keeps the emulated image small.
        bool MapPage(long address)
        {
            var page = address & ~(PageSize - 1);
            if (!mappedPages.Add(page))
                return true;
            byte[] bytes = new byte[PageSize];
            var mapped = false;
            foreach (var section in sections)
            {
                if (page > (long)section.VirtualEnd || page + PageSize <= (long)section.VirtualStart)
                    continue;
                mapped = true;
                if (section.IsBSS)
                    continue;
                var first = Math.Max(page, (long)section.VirtualStart);
                var last = Math.Min(page + PageSize, (long)section.VirtualEnd + 1);
                image.ReadBytes(section.ImageStart + (first - (long)section.VirtualStart), (int)(last - first)).CopyTo(bytes, (int)(first - page));
            }
            if (!mapped)
                return false;
            emulator.MemMap(page, PageSize, Common.UC_PROT_ALL);
            emulator.MemWrite(page, bytes);
            return true;
        }

        void StopAtCompare(Unicorn emulator, long address, int size, object userData)
        {
            reachedCompare = true;
            emulator.EmuStop();
        }
    }
}
