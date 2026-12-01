using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Plugin.Morax;
using Il2CppInspector.Plugins;

namespace Il2CppInspector.Plugin.ABC;

/// <summary>Loads ABC's MHY version 1 metadata and the Windows x64 runtime.</summary>
public sealed class AbcPlugin : MoraxV1Plugin
{
    public override string GameId => "ABC_CN_Windows_0.75.2";
    public override UnityVersion DefaultUnityVersion => new("2022.3.14f1");

    // GlobalMetadata::Initialize (0x1807D0BF0) embeds this build's table ranges.
    public override bool Matches(ReadOnlySpan<byte> metadata) =>
        metadata.Length == 25249924
        && metadata[..16].SequenceEqual<byte>([0x4D, 0x48, 0x59, 0x01, 0x45, 0xB9, 0x10, 0x76, 0xF3, 0x7E, 0xFC, 0x6D, 0x62, 0x3E, 0x0B, 0x6B]);

    private protected override MoraxV1Adapter CreateAdapter(IFileFormatStream image, byte[] metadata, EventHandler<string> status) =>
        new AbcMetadata(image, metadata, this, status);

    public override UnityHeaders GetHeaders() => AbcRuntimeHeaders.GetHeaders();
}
