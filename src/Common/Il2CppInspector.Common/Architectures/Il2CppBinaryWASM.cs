using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using VersionedSerialization;

namespace Il2CppInspector;

internal sealed class Il2CppBinaryWASM(IFileFormatStream stream, EventHandler<string> statusCallback = null) : Il2CppBinary(stream, statusCallback)
{
    protected override (ulong, ulong) ConsiderCode(IFileFormatStream image, uint loc)
    {
        var wasm = (WasmReader)image;
        var length = wasm.GetFunctionEnd(WasmReader.CodeAddressBase + loc) - WasmReader.CodeAddressBase - loc;
        // il2cpp_codegen_register receives CodeRegistration, MetadataRegistration and
        // Il2CppCodeGenOptions. Match whole instructions in the small registration thunk.
        if (length > 32)
            return (0, 0);
        var body = image.ReadBytes(loc, (int)length);
        var reader = new WasmReader.ModuleReader(body, 0, body.Length);
        var pointers = new uint[3];
        for (var i = 0; i < pointers.Length; i++)
        {
            if (reader.AtEnd || reader.Byte() != 0x41)
                return (0, 0);
            pointers[i] = unchecked((uint)reader.Signed(32));
        }
        if (reader.AtEnd || reader.Byte() != 0x10)
            return (0, 0);
        if (!wasm.IsFunctionIndex(reader.U32()))
            return (0, 0);
        if (reader.AtEnd || reader.Byte() != 0x0B || !reader.AtEnd)
            return (0, 0);
        var config = new ReaderConfig(true);
        if (
            !Contains(pointers[0], Il2CppCodeRegistration.StructSize(image.Version, config))
            || !Contains(pointers[1], Il2CppMetadataRegistration.StructSize(image.Version, config))
        )
            return (0, 0);
        var metadata = image.ReadMappedVersionedObject<Il2CppMetadataRegistration>(pointers[1]);
        // Many unrelated thunks pass three constants. Verify the referenced table shape before
        // selecting a candidate, so one false match does not stop the remaining function search.
        if (
            metadata.TypeDefinitionsSizesCount <= 0
            || metadata.TypesCount < metadata.TypeDefinitionsSizesCount
            || (Metadata != null && metadata.TypeDefinitionsSizesCount != Metadata.Types.Length)
            || (image.Version >= MetadataVersions.V220 && metadata.FieldOffsetsCount != metadata.TypeDefinitionsSizesCount)
            || !image.TryMapVATR(metadata.Types, out _)
            || !image.TryMapVATR(metadata.TypeDefinitionsSizes, out _)
        )
            return (0, 0);
        var code = image.ReadMappedVersionedObject<Il2CppCodeRegistration>(pointers[0]);
        if (
            image.Version >= MetadataVersions.V242
            && (
                code.CodeGenModulesCount <= 0
                || (Metadata != null && code.CodeGenModulesCount != Metadata.Images.Length)
                || !image.TryMapVATR(code.CodeGenModules, out _)
            )
        )
            return (0, 0);
        return (pointers[0], pointers[1]);

        bool Contains(uint address, int size) =>
            address != 0
            && image.TryMapVATR(address, out var start)
            && image.TryMapVATR((ulong)address + (uint)size - 1, out var end)
            && end == start + size - 1;
    }
}
