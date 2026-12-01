using Il2CppInspector.Cpp;
using Il2CppInspector.Model;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Plugin.HYG;

internal sealed class HygNativeModel(TypeModel model) : MoraxNativeModel(model)
{
    internal override CppComplexType CreateClass(NativeLayoutAnalysisModel layouts, TypeInfo type)
    {
        var count = (type.Definition.IsValid ? type.Definition : type.GetGenericTypeDefinition().Definition).VTableCount;
        // Class::FromTypeDefinition (0x18000B450) allocates a 0x128-byte prefix before the vtable.
        return layouts.Declare(ClassName(type), 0x128 + count * 16, node =>
        {
            NativeLayoutAnalysisModel.Add(node, "header", layouts.Cpp.GetType("Il2CppClass_0"), 0);
            if (count > 0)
                NativeLayoutAnalysisModel.Add(node, "vtable", layouts.Cpp.GetType("VirtualInvokeData").AsArray(count), 0x128);
        });
    }
}
