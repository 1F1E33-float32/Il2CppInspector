using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Model;
using Il2CppInspector.Plugin.Morax;
using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Plugin.HSR;

public sealed class HsrPlugin : MoraxPlugin
{
    public override string GameId => HsrBuild.GameId;

    // UnityFS version recorded in data.unity3d for CN 4.8.51.
    public override UnityVersion DefaultUnityVersion => new("2019.4.34f1");

    private protected override Il2CppInspector Load(IFileFormatStream image, byte[] global, byte[] startup, EventHandler<string> status) =>
        HsrMorax.Load(image, global, startup, status, this);

    private protected override (string Name, string Body)[] RuntimeRecords => HsrRuntimeHeaders.Records;

    public override GameNativeModel CreateNativeModel(TypeModel model) => new HsrNativeModel(model);
}
