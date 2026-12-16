using System.Buffers.Binary;
using Il2CppInspector.Plugins;

namespace Il2CppInspector.Plugin.LostSword;

/// <summary>Decodes Lost Sword Android metadata and restores its stock IL2CPP table descriptors.</summary>
public sealed class LostSwordPlugin : GamePlugin
{
    private static readonly (int First, int Second)[] DescriptorSwaps = [(0x30, 0x60), (0x48, 0x58)];

    public override string GameId => "LostSword_OS_Android_x.x.x";

    public override bool Matches(ReadOnlySpan<byte> metadata) =>
        LostSwordMetadata.HasEncryptedHeader(metadata) || LostSwordMetadata.HasLayout(metadata, swapped: true);

    public override bool Matches(Stream binary, ReadOnlySpan<byte> metadata)
    {
        if (!Matches(metadata) && !LostSwordMetadata.HasLayout(metadata, swapped: false))
            return false;
        return LostSwordMetadata.FindKey(binary) is not null;
    }

    public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[] startupMetadata, LoadOptions options, EventHandler<string> status)
    {
        var cancellation = options?.CancellationToken ?? default;
        var key =
            LostSwordMetadata.FindKey(binary, cancellation)
            ?? throw new InvalidDataException($"{GameId} requires an ARM64 ELF libil2cpp.so containing its 1498-byte BMP XOR key.");
        status?.Invoke(this, $"Decoding {GameId} global-metadata.dat");
        var normalized = metadata.ToArray();
        if (LostSwordMetadata.HasEncryptedHeader(normalized))
        {
            // MetadataLoader::LoadMetadataFile, 1.527.1 0x2403650 / 1.629.1 0x28A748C.
            for (var i = 0; i < normalized.Length; i++)
            {
                if ((i & 0xFFFF) == 0)
                    cancellation.ThrowIfCancellationRequested();
                normalized[i] ^= key[i % key.Length];
            }
        }
        if (LostSwordMetadata.HasLayout(normalized, swapped: true))
        {
            // Runtime header descriptors differ from stock even after XOR.
            // 1.527.1 0x2403680 / 1.629.1 0x28A74BC exchange these two pairs.
            foreach (var (first, second) in DescriptorSwaps)
            {
                var value = BinaryPrimitives.ReadUInt64LittleEndian(normalized.AsSpan(first));
                normalized.AsSpan(second, 8).CopyTo(normalized.AsSpan(first));
                BinaryPrimitives.WriteUInt64LittleEndian(normalized.AsSpan(second), value);
            }
        }
        if (!LostSwordMetadata.HasLayout(normalized, swapped: false))
            throw new InvalidDataException(
                $"{GameId} global-metadata.dat has invalid version-31 table descriptors, names, tokens or default values."
            );

        using var stream = new MemoryStream(normalized, writable: false);
        var decoded = Metadata.FromStream(stream, status);
        var image = FileFormatStream.Load(binary, options, status) ?? throw new InvalidDataException("Unsupported executable file format.");
        var il2cppBinary =
            Il2CppBinary.Load(image, decoded, status)
            ?? throw new InvalidDataException($"Could not locate the {GameId} IL2CPP registration structures in libil2cpp.so.");
        return new Il2CppInspector(il2cppBinary, decoded);
    }
}
