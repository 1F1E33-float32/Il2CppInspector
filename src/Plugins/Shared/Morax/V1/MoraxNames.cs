using System.Collections.Frozen;
using System.IO.Hashing;
using System.Text;

namespace Il2CppInspector;

internal static class MoraxNames
{
    internal static FrozenDictionary<ulong, string> LoadKnownNames(long seed)
    {
        // Unity 2022.3.14f1 / 2022.3.43f1 managed names and CLR identities used by Runtime::Init.
        using var stream =
            typeof(MoraxNames).Assembly.GetManifestResourceStream("Il2CppInspector.Plugin.Morax.EngineNames.txt")
            ?? throw new InvalidDataException("MORAX engine name resource is missing.");
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), false);
        Dictionary<ulong, string> names = [];
        while (reader.ReadLine() is { } name)
        {
            if (name.Length == 0)
            {
                throw new InvalidDataException("MORAX engine name resource contains an empty entry.");
            }
            // ABC 0x1807D32D0 and HYG 0x1800128E0 use seeded XXH3 with the same identifier tag.
            var identifier = XxHash3.HashToUInt64(Encoding.UTF8.GetBytes(name), seed) | 0xA000000000000000;
            if (!names.TryAdd(identifier, name))
            {
                throw new InvalidDataException($"MORAX engine names '{names[identifier]}' and '{name}' share identifier {identifier:X16}.");
            }
        }
        return names.ToFrozenDictionary();
    }
}
