using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Model;
using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Plugin.LAD
{
    /// <summary>
    /// Loads an Android X3Engine build. Metadata records are normalized to v29 for the stock
    /// attribute/default-value readers; native layout differences are supplied through Common's model.
    /// </summary>
    public sealed class LadPlugin : GamePlugin
    {
        private readonly bool _compactRuntime;

        public LadPlugin() { }

        private LadPlugin(bool compactRuntime)
        {
            _compactRuntime = compactRuntime;
        }

        public override string GameId => LadBuild.GameId;
        public override UnityVersion DefaultUnityVersion => new("2019.4.34f1");

        // 0x24F1344 (6.0.0 CN) / 0x25AFC84 (6.5.0 OS) receive registrations in X0/X1/X2.
        public override string RegistrationSignature =>
            "void (*x3_register)(const Il2CppCodeRegistration* codeRegistration, const Il2CppMetadataRegistration* metadataRegistration, const Il2CppCodeGenOptions* codeGenOptions)";

        public override bool Matches(ReadOnlySpan<byte> metadata) =>
            metadata.Length >= 0x100
            && LadRecords.U32(metadata, 0) == LadBuild.SanityEncoded
            && LadRecords.U32(metadata, 4) == LadBuild.VersionEncoded;

        public override Il2CppInspector Load(Stream binary, byte[] metadata, byte[] startupMetadata, LoadOptions options, EventHandler<string> status)
        {
            var image = FileFormatStream.Load(binary, options, status) ?? throw new InvalidDataException("Unsupported executable file format.");
            // These metadata snapshots correspond to the full 6.0.0 and compact 6.5.0 runtime layouts.
            // Keep the selected layout on a per-load plugin instance; installed plugins are shared by GUI jobs.
            var typeCount = LadMetadata.ValidateHeader(metadata);
            var compactRuntime = typeCount switch
            {
                45515 => false,
                46211 => true,
                _ => throw new NotSupportedException($"LAD metadata type count {typeCount} has no verified runtime layout."),
            };
            var adapter = new LadMetadata(metadata, status, new LadPlugin(compactRuntime));
            return LadBinary.Load(image, adapter, status);
        }

        // Start from the v24.5 definitions and apply the binary-verified runtime differences.
        public override UnityHeaders GetHeaders() => LadRuntimeHeaders.GetHeaders(_compactRuntime);

        public override IGameTypeLayouts CreateTypeLayouts(TypeModel model) => new LadTypeLayouts();

        public override GameNativeModel CreateNativeModel(TypeModel model) => new LadNativeModel(model, _compactRuntime);

        public override IGameAnalysisModel CreateAnalysisModel(AppModel model)
        {
            ((LadNativeModel)model.GameNativeModel).InitializeNaming(model);
            model.BuildMetadataDataUsages();
            return new NativeLayoutAnalysisModel(model);
        }
    }
}
