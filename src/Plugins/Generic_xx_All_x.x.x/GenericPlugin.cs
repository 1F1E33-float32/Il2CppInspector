using System.Buffers.Binary;
using Il2CppInspector.Next.Metadata;
using Il2CppInspector.Plugins;

namespace Il2CppInspector.Plugin.Generic;

/// <summary>Loads stock IL2CPP binaries whose metadata signature or version word was altered.</summary>
public sealed class GenericPlugin : GamePlugin
{
    public override string GameId => "Generic_xx_All_x.x.x";
    public override bool AutoDetect => false;

    public override bool Matches(ReadOnlySpan<byte> metadata)
    {
        if (metadata.Length < 12)
            return false;
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(metadata[8..]);
        return headerSize <= metadata.Length && MetadataVersionDetector.HasKnownHeaderSize(headerSize);
    }

    public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[] startupMetadata, LoadOptions options, EventHandler<string> status)
    {
        var results = LoadAll(binary, metadata, startupMetadata, options, status);
        if (results.Count == 1)
            return results[0];
        foreach (var result in results)
            ((IDisposable)result.BinaryImage).Dispose();
        if (results.Count > 0)
            results[0].Metadata.Dispose();
        throw new NotSupportedException($"{GameId} requires LoadFromFile or LoadFromStream for multi-image binaries.");
    }

    internal override List<Il2CppInspector> LoadAll(
        Stream binary,
        byte[] metadata,
        byte[] startupMetadata,
        LoadOptions options,
        EventHandler<string> status
    )
    {
        if (metadata.Length < 12)
            throw new InvalidDataException("Metadata file is too short to contain an IL2CPP header.");

        var normalized = metadata.ToArray();
        var originalVersion = BinaryPrimitives.ReadInt32LittleEndian(normalized.AsSpan(4));
        BinaryPrimitives.WriteInt32LittleEndian(normalized, Il2CppGlobalMetadataHeader.ExpectedSanity);
        return MetadataVersionDetector.Load(binary, normalized, originalVersion, options, status, this);
    }
}
