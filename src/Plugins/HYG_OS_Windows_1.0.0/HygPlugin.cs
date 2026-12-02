using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Plugin.Morax;

namespace Il2CppInspector.Plugin.HYG;

/// <summary>Loads HYG OS 1.0.0 global Windows metadata and runtime tables.</summary>
public sealed class HygPlugin : MoraxV1Plugin
{
    public override string GameId => "HYG_OS_Windows_1.0.0";
    public override UnityVersion DefaultUnityVersion => new("2022.3.43f1");

    // GlobalMetadata::Initialize (0x180DDC5F0) uses this build's fixed table ranges.
    public override bool Matches(ReadOnlySpan<byte> metadata) =>
        metadata.Length == 69887968
        && metadata[..16].SequenceEqual<byte>([0x4D, 0x48, 0x59, 0x01, 0x26, 0x1A, 0x4B, 0xA6, 0xCD, 0xCA, 0xCD, 0xCA, 0xCD, 0xCA, 0xCD, 0xCA]);

    private protected override MoraxV1Adapter CreateAdapter(IFileFormatStream image, byte[] metadata, EventHandler<string> status) =>
        new HygMetadata(image, metadata, this, status);

    public override UnityHeaders GetHeaders() => HygRuntimeHeaders.GetHeaders();
}
