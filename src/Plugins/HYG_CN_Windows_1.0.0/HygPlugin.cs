using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Plugin.Morax;
using Il2CppInspector.Plugins;

namespace Il2CppInspector.Plugin.HYG;

/// <summary>Loads HYG's MHY version 1 metadata and the Windows x64 runtime.</summary>
public sealed class HygPlugin : MoraxV1Plugin
{
    public override string GameId => "HYG_CN_Windows_1.0.0";
    public override UnityVersion DefaultUnityVersion => new("2022.3.43f1");

    // GlobalMetadata::Initialize (0x180E0ED90) embeds this build's table ranges.
    public override bool Matches(ReadOnlySpan<byte> metadata) =>
        metadata.Length == 69885804 && metadata[..8].SequenceEqual<byte>([0x4D, 0x48, 0x59, 0x01, 0x54, 0xFE, 0x38, 0x2F]);

    private protected override MoraxV1Adapter CreateAdapter(IFileFormatStream image, byte[] metadata, EventHandler<string> status) =>
        new HygMetadata(image, metadata, this, status);

    public override UnityHeaders GetHeaders() => HygRuntimeHeaders.GetHeaders();
}
