using System.Collections.Frozen;
using System.IO.Hashing;
using System.Text;

namespace Il2CppInspector.Plugin.HYG;

internal static class HygNames
{
    private static readonly FrozenDictionary<ulong, string> KnownNames = LoadKnownNames();

    internal static string DecodeIdentifier(ulong identifier) => KnownNames.GetValueOrDefault(identifier, identifier.ToString("X16"));

    private static FrozenDictionary<ulong, string> LoadKnownNames()
    {
        // Runtime::Init (0x180055260) looks up known CLR and engine identities by name.
        using Stream stream = typeof(HygNames).Assembly.GetManifestResourceStream("Il2CppInspector.Plugin.HYG.EngineNames.txt")
            ?? throw new InvalidDataException("HYG engine name resource is missing.");
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), false);
        Dictionary<ulong, string> names = [];
        while (reader.ReadLine() is { } name)
        {
            if (name.StartsWith(';'))
                continue;
            if (name.Length == 0)
            {
                throw new InvalidDataException("HYG engine name resource contains an empty entry.");
            }
            // 0x180017140 tags identifiers produced by seeded XXH3.
            ulong identifier = XxHash3.HashToUInt64(Encoding.UTF8.GetBytes(name), 0x288A78574C5BB2A7) | 0xA000000000000000;
            if (!names.TryAdd(identifier, name))
            {
                throw new InvalidDataException($"HYG engine names '{names[identifier]}' and '{name}' share identifier {identifier:X16}.");
            }
        }
        return names.ToFrozenDictionary();
    }
}
