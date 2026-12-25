using System.Buffers.Binary;
using Il2CppInspector.Plugins;

namespace Il2CppInspector.Plugin.CodePhil;

/// <summary>Recovers Code Philosophy metadata using the decoder in the supplied Android ARM64 binary.</summary>
public sealed class CodePhilPlugin : GamePlugin
{
    public override string GameId => "CODEPHIL_xx_Android_x.x.x";

    public override bool Matches(ReadOnlySpan<byte> metadata) => CodePhilMetadata.HasHeader(metadata);

    public override bool Matches(Stream binary, ReadOnlySpan<byte> metadata)
    {
        if (!Matches(metadata) || binary.Length < 20)
            return false;
        binary.Position = 0;
        Span<byte> header = stackalloc byte[20];
        binary.ReadExactly(header);
        // ELF64 little-endian AArch64 (EM_AARCH64 == 183) carrying the decoder's signature string.
        return header[..6].SequenceEqual<byte>([0x7F, 0x45, 0x4C, 0x46, 2, 1])
            && BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == 183
            && CodePhilMetadata.ContainsSignature(binary);
    }

    public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[] startupMetadata, LoadOptions options, EventHandler<string> status)
    {
        var image =
            FileFormatStream.Load(binary, options, status) ?? throw new InvalidDataException($"{GameId} requires an Android ARM64 ELF libil2cpp.so.");
        try
        {
            status?.Invoke(this, $"Decrypting {GameId} metadata");
            using MemoryStream stream = new(CodePhilMetadata.Recover(image, metadata, options));
            var decoded = Metadata.FromStream(stream, status);
            try
            {
                var native =
                    Il2CppBinary.Load(image, decoded, status)
                    ?? throw new InvalidDataException($"Could not locate the {GameId} IL2CPP registration structures in libil2cpp.so.");
                return new Il2CppInspector(native, decoded);
            }
            catch
            {
                decoded.Dispose();
                throw;
            }
        }
        catch
        {
            ((IDisposable)image).Dispose();
            throw;
        }
    }
}
