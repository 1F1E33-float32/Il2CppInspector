using Il2CppInspector.Next.Metadata;
using Il2CppInspector.Plugins;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private readonly List<AdditionalMetadataUsage> _additionalUsages = [];
    public override IEnumerable<AdditionalMetadataUsage> AdditionalUsages => _additionalUsages;

    private void ReadUsages()
    {
        // InitializeRuntimeMetadata (0x18001CB90) uses a shared cache and four-bit usage kinds.
        const int count = (0x3A5FDBC - 0x398D418) / 4;
        var fieldRefs = 0;
        for (var i = 0; i < count; i++)
        {
            var value = U32(_data, 0x398D418 + i * 4);
            var kind = value >> 28;
            var index = (int)(value & 0x0FFFFFFF);
            var address = Image.ImageBase + 0x50CCB70 + (ulong)i * 8;
            if (kind is >= 1 and <= 6)
            {
                Usages.Add(new((MetadataUsageType)kind, index, address));
                if (kind == 4)
                    fieldRefs = Math.Max(fieldRefs, index + 1);
            }
            else if (kind is 7 or 8)
                _additionalUsages.Add(new("moraxRuntimeCaches", -1, address, $"RuntimeCache_{i}", "void *"));
            else if (kind != 0)
                throw new InvalidDataException($"HYG metadata usage {i} has unsupported kind {kind}.");
        }
        Metadata.FieldRefs = Records(_data, 0x1841470, fieldRefs, 8, static (d, _) =>
            new Il2CppFieldRef { FieldIndex = unchecked(I32(d, 0) + (int)0xAE9A1048), TypeIndex = unchecked(I32(d, 4) + (int)0xA31EB230) }
        );
        // GetStringLiteralFromIndex (0x18001CD34) uses a separate cache.
        for (var i = 0; i < Metadata.StringLiterals.Length; i++)
            Usages.Add(new(MetadataUsageType.StringLiteral, i, Image.ImageBase + 0x5271EC0 + (ulong)i * 8));
    }
}
