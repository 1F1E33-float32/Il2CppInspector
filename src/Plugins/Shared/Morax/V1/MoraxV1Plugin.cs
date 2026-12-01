using Il2CppInspector.Model;
using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Plugin.Morax;

/// <summary>Plugin entry shared by MHY version 1 MORAX games.</summary>
public abstract class MoraxV1Plugin : GamePlugin
{
    public override bool StreamExports => true;
    public override string PythonMetadataProcessor =>
        ResourceHelper.GetText(typeof(MoraxV1Plugin).Assembly, "Il2CppInspector.Plugin.Morax.RuntimeCaches.py");

    public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[] startupMetadata, LoadOptions options, EventHandler<string> status)
    {
        var image = PEReader.Load(binary, options, status) ?? throw new InvalidDataException("Unsupported executable file format.");
        status?.Invoke(this, $"Decoding {GameId} metadata");
        var adapter = CreateAdapter(image, metadata, status);
        return new Il2CppInspector(adapter.Binary, adapter.Metadata);
    }

    private protected abstract MoraxV1Adapter CreateAdapter(IFileFormatStream image, byte[] metadata, EventHandler<string> status);

    public override IGameTypeLayouts CreateTypeLayouts(TypeModel model) =>
        new SharedTypeLayouts(model, ((MoraxV1Adapter)model.Package.Metadata.GameAdapter).GenericLayoutGroups, true);

    public override GameNativeModel CreateNativeModel(TypeModel model) => new MoraxV1NativeModel(model);

    public override IGameAnalysisModel CreateAnalysisModel(AppModel model)
    {
        ((MoraxV1NativeModel)model.GameNativeModel).InitializeNaming(model);
        model.BuildMetadataDataUsages();
        return new NativeLayoutAnalysisModel(model);
    }
}
