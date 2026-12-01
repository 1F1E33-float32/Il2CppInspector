using Il2CppInspector.Next.Metadata;
using static Il2CppInspector.MoraxReader;

namespace Il2CppInspector.Plugin.HYG;

internal sealed partial class HygMetadata
{
    private void ReadUsages()
    {
        // InitializeRuntimeMetadata 0x180042820: four-bit kinds and a shared cache indexed by the low 28 bits.
        const int count = (0x15589A4 - 0x1486000) / 4;
        var fieldRefs = 0;
        for (var i = 0; i < count; i++)
        {
            var value = U32(Data, 0x1486000 + i * 4);
            var kind = value >> 28;
            var index = (int)(value & 0x0FFFFFFF);
            var address = Image.ImageBase + 0x50CCB80 + (ulong)i * 8;
            if (kind is >= 1 and <= 6)
            {
                Usages.Add(new((MetadataUsageType)kind, index, address));
                if (kind == 4)
                    fieldRefs = Math.Max(fieldRefs, index + 1);
            }
            else if (kind is 7 or 8)
            {
                if (kind == 7)
                    fieldRefs = Math.Max(fieldRefs, index + 1);
                AdditionalUsageList.Add(new("moraxRuntimeCaches", -1, address, $"RuntimeCache_{i}", "void *"));
            }
            else if (kind != 0)
                throw new InvalidDataException($"HYG metadata usage {i} has unsupported kind {kind}.");
        }
        Metadata.FieldRefs = Records(
            Data,
            0x168880,
            fieldRefs,
            8,
            static (d, _) => new Il2CppFieldRef { TypeIndex = unchecked(I32(d, 0) - 0x43A91B3B), FieldIndex = I32(d, 4) ^ 0x7397D653 }
        );
        // GetStringLiteralFromIndex 0x1800142F0 uses a separate linked BSS cache, outside the shared usage table.
        for (var i = 0; i < Metadata.StringLiterals.Length; i++)
            Usages.Add(new(MetadataUsageType.StringLiteral, i, Image.ImageBase + 0x5271ED0 + (ulong)i * 8));
    }
}
