using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ReadUsages()
    {
        // InitializeRuntimeMetadata 0x18001CB90; range initialization 0x18000BCD0.
        var fieldCount = 0;
        for (var i = 0; i < 215657; i++)
        {
            var value = U32(Data, 60347416 + i * 4);
            var kind = value >> 28;
            var index = (int)(value & 0x0FFFFFFF);
            var address = Image.ImageBase + 0x50CCB70 + (ulong)i * 8;
            if (kind is >= 1 and <= 6)
            {
                Usages.Add(new((MetadataUsageType)kind, index, address));
                if (kind == 4)
                    fieldCount = Math.Max(fieldCount, index + 1);
            }
            else if (kind is 7 or 8)
                AdditionalUsageList.Add(new("moraxRuntimeCaches", -1, address, $"RuntimeCache_{i}", "void *"));
            else if (kind != 0)
                throw new InvalidDataException($"HYG OS metadata usage {i} has unsupported kind {kind}.");
        }
        Metadata.FieldRefs = Records(Data, 25433200, fieldCount, 8, static (d, _) =>
            new Il2CppFieldRef { FieldIndex = unchecked(I32(d, 0) - 1365635000), TypeIndex = unchecked(I32(d, 4) - 1558269392) }
        );
        // The literal cache is separate from the shared runtime cache (0x18001CB90 case 5).
        for (var i = 0; i < Metadata.StringLiterals.Length; i++)
            Usages.Add(new(MetadataUsageType.StringLiteral, i, Image.ImageBase + 0x5271EC0 + (ulong)i * 8));
    }
}
