using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Model;
using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Plugin.HYG;

/// <summary>Loads Petit Planet's MHY version 1 metadata and the Windows x64 runtime.</summary>
public sealed class HygPlugin : GamePlugin
{
    public override string GameId => "HYG_OS_Windows_1.0.0";
    public override bool StreamExports => true;
    public override UnityVersion DefaultUnityVersion => new("2022.3.43f1");
    public override string PythonMetadataProcessor =>
        ResourceHelper.GetText(typeof(HygPlugin).Assembly, "Il2CppInspector.Plugin.Morax.RuntimeCaches.py");

    // GlobalMetadata::Initialize (0x180DDC5F0) embeds this build's table ranges.
    public override bool Matches(ReadOnlySpan<byte> metadata) =>
        metadata.Length == 69887968 && metadata[..8].SequenceEqual<byte>([0x4D, 0x48, 0x59, 0x01, 0x26, 0x1A, 0x4B, 0xA6]);

    public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[] startupMetadata, LoadOptions options, EventHandler<string> status)
    {
        var image = PEReader.Load(binary, options, status) ?? throw new InvalidDataException("Unsupported executable file format.");
        status?.Invoke(this, $"Decoding {GameId} metadata");
        var adapter = new HygMetadata(image, metadata, this, status);
        return new Il2CppInspector(adapter.Binary, adapter.Metadata);
    }

    public override UnityHeaders GetHeaders() => HygRuntimeHeaders.GetHeaders();

    public override IGameTypeLayouts CreateTypeLayouts(TypeModel model) =>
        new SharedTypeLayouts(model, ((HygMetadata)model.Package.Metadata.GameAdapter).GenericLayoutGroups, true);

    public override GameNativeModel CreateNativeModel(TypeModel model) => new HygNativeModel(model);

    public override IGameAnalysisModel CreateAnalysisModel(AppModel model)
    {
        ((HygNativeModel)model.GameNativeModel).InitializeNaming(model);
        model.BuildMetadataDataUsages();
        return new NativeLayoutAnalysisModel(model);
    }
}
