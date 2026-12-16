using Il2CppInspector.Next;

namespace Il2CppInspector.Plugin.LAD;

/// <summary>Finds ARM64 registrations and reads the fork's stock v29 binary records.</summary>
internal sealed class LadBinary(IFileFormatStream image, EventHandler<string> status) : Il2CppBinaryARM64(image, status)
{
    internal static Il2CppInspector Load(IFileFormatStream image, LadMetadata adapter, EventHandler<string> status)
    {
        if (image.Arch != "ARM64" || image.Bits != 64)
            throw new NotSupportedException($"{adapter.Plugin.GameId} requires an ARM64 binary.");

        var binary = new LadBinary(image, status);
        if (!binary.FindRegistrationStructs(adapter.Metadata))
            throw new InvalidDataException("LAD code and metadata registrations were not found in the binary.");
        if (
            binary.MetadataRegistration.FieldOffsetsCount != adapter.Metadata.Types.Length
            || binary.CodeRegistration.CodeGenModulesCount != adapter.Metadata.Images.Length
        )
            throw new InvalidDataException("LAD binary registrations do not match the metadata tables.");

        binary.FindRegistrationFunction();
        adapter.ReadBinary(binary);
        image.Version = MetadataVersions.V245;
        return new Il2CppInspector(binary, adapter.Metadata);
    }

    private void FindRegistrationFunction()
    {
        // Il2CppCodegenRegistration loads X0/X1/X2 then tail-calls the runtime registration function.
        // 0x1C4F910 (6.0.0 CN) tail-calls 0x24F1344; 6.5.0 OS reaches 0x25AFC84 through a branch thunk.
        foreach (var section in Image.GetSections().Where(static section => section.IsExec))
        {
            // X3Engine calls this through its own runtime initializer rather than ELF .init_array.
            var instructions = Image.ReadArray<uint>(section.ImageStart, checked((int)(section.ImageLength / 4)));
            for (var i = 0; i <= instructions.Length - 7; i++)
            {
                if ((i & 0x3FFF) == 0)
                    AnalysisLog.CheckCancellation();
                // ADRP X1; LDR X1,[X1,#imm]. ConsiderCode then verifies the complete X0/X1/X2 loads.
                if (
                    (instructions[i] & 0x9F00001F) != 0x90000001
                    || (instructions[i + 1] & 0xFFC003FF) != 0xF9400021
                    || (instructions[i + 6] & 0xFC000000) != 0x14000000
                )
                    continue;
                var offset = checked(section.ImageStart + (uint)i * 4);
                if (ConsiderCode(Image, offset) != (CodeRegistrationPointer, MetadataRegistrationPointer))
                    continue;
                var instruction = instructions[i + 6];
                var address = Image.MapFileOffsetToVA(offset + 24);
                var displacement = (int)(instruction << 6) >> 4;
                var target = unchecked(address + (ulong)displacement);
                var visited = new HashSet<ulong>();
                while (visited.Add(target) && Image.TryMapVATR(target, out var targetOffset))
                {
                    instruction = Image.ReadUInt32(targetOffset);
                    if ((instruction & 0xFC000000) != 0x14000000)
                    {
                        RegistrationFunctionPointer = target;
                        return;
                    }
                    displacement = (int)(instruction << 6) >> 4;
                    target = unchecked(target + (ulong)displacement);
                }
                throw new InvalidDataException("LAD registration initializer has an invalid branch target.");
            }
        }
        throw new NotSupportedException("LAD ARM64 registration initializer uses an unsupported instruction sequence.");
    }
}
