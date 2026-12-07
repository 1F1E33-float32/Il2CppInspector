using Il2CppInspector.Model;
using Il2CppInspector.Plugin.Morax;
using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Plugin.ZZZ;

/// <summary>Decodes the Zenless Zone Zero 3.4.0 Windows metadata and native runtime records.</summary>
public sealed class ZzzPlugin : MoraxPlugin
{
    public override string GameId => ZzzBuild.GameId;

    // Use the shipped 3.4.0 MHY container prefix at +8 as a build fingerprint; the shared magic also matches older builds.
    public override bool Matches(ReadOnlySpan<byte> metadata) =>
        metadata.Length >= 0x198 && MoraxReader.IsMhy(metadata) && MoraxReader.U64(metadata, 8) == 0x1F5E1DF94EBCE5F2UL;

    private protected override Il2CppInspector Load(IFileFormatStream image, byte[] global, byte[] startup, EventHandler<string> status) =>
        ZzzMorax.Load(image, global, startup, status, this);

    private protected override (string Name, string Body)[] RuntimeRecords => ZzzRuntimeHeaders.Records;

    public override GameNativeModel CreateNativeModel(TypeModel model) => new ZzzNativeModel(model);
}
