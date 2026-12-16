namespace Il2CppInspector.GUI.Models;

internal static class InputFileLocator
{
    private static readonly string[] AndroidAbis = ["arm64-v8a", "armeabi-v7a", "x86_64", "x86"];

    private static readonly string[] BinaryNames =
    [
        "GameAssembly.dll",
        "libil2cpp.so",
        "GameAssembly.so",
        "GameAssembly.dylib",
        "UserAssembly.dll",
        "UnityFramework",
        "main",
    ];

    internal static string FindCompanion(string path, bool findMetadata)
    {
        path = path?.Trim().Trim('"');
        if (!File.Exists(path))
            return null;
        var directory = new FileInfo(path).Directory;
        var standard = findMetadata ? StandardMetadata(directory) : StandardBinaries(directory);
        return standard.Concat(NearbyFiles(directory, findMetadata)).FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> StandardMetadata(DirectoryInfo directory)
    {
        foreach (var data in Entries(directory.FullName, "*_Data", directories: true))
            yield return Path.Combine(data, "il2cpp_data", "Metadata", "global-metadata.dat");
        yield return Path.Combine(directory.FullName, "il2cpp_data", "Metadata", "global-metadata.dat");

        if (directory.Name.Equals("Native", StringComparison.OrdinalIgnoreCase) && directory.Parent is { } dataDirectory)
            yield return Path.Combine(dataDirectory.FullName, "il2cpp_data", "Metadata", "global-metadata.dat");

        // Extracted APKs keep the native library under lib/<ABI> and metadata under assets/.
        var apk = LayoutRoot(directory, "lib", directory.Name);
        if (apk is not null)
            yield return Path.Combine(apk.FullName, "assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat");
        yield return Path.Combine(directory.FullName, "assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat");

        if (directory.Name is "Frameworks" or "MacOS" && directory.Parent is { Name: "Contents" } contents)
            yield return Path.Combine(contents.FullName, "Resources", "Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        yield return Path.Combine(directory.FullName, "Data", "Managed", "Metadata", "global-metadata.dat");
    }

    private static IEnumerable<string> StandardBinaries(DirectoryInfo directory)
    {
        var data = LayoutRoot(directory, "il2cpp_data", "Metadata");
        if (data is not null)
        {
            if (data.Name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) && data.Parent is { } root)
            {
                yield return Path.Combine(root.FullName, "GameAssembly.dll");
                yield return Path.Combine(root.FullName, "GameAssembly.so");
                yield return Path.Combine(data.FullName, "Native", "UserAssembly.dll");
            }
            foreach (var name in BinaryNames)
                yield return Path.Combine(data.FullName, name);
        }

        var apk = LayoutRoot(directory, "assets", "bin", "Data", "Managed", "Metadata");
        if (apk is not null)
        {
            foreach (var abi in AndroidAbis)
                yield return Path.Combine(apk.FullName, "lib", abi, "libil2cpp.so");
        }

        var app = LayoutRoot(directory, "Contents", "Resources", "Data", "il2cpp_data", "Metadata");
        if (app is not null)
        {
            yield return Path.Combine(app.FullName, "Contents", "Frameworks", "GameAssembly.dylib");
            yield return Path.Combine(app.FullName, "Contents", "MacOS", "GameAssembly.dylib");
        }
    }

    private static IEnumerable<string> NearbyFiles(DirectoryInfo directory, bool findMetadata)
    {
        if (findMetadata)
        {
            yield return Path.Combine(directory.FullName, "global-metadata.dat");
            foreach (var file in Entries(directory.FullName, "global-metadata*.dat", directories: false))
                yield return file;
        }
        else
        {
            foreach (var name in BinaryNames)
                yield return Path.Combine(directory.FullName, name);
            var binaries = Entries(directory.FullName, "*", directories: false)
                .Where(static file => Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".so" or ".dylib" or ".wasm" or ".nso" or ".exe")
                .ToArray();
            if (binaries.Length == 1)
                yield return binaries[0];
        }
    }

    private static DirectoryInfo LayoutRoot(DirectoryInfo directory, params string[] parts)
    {
        for (var index = parts.Length - 1; index >= 0; index--)
        {
            if (directory is null || !directory.Name.Equals(parts[index], StringComparison.OrdinalIgnoreCase))
                return null;
            directory = directory.Parent;
        }
        return directory;
    }

    private static string[] Entries(string directory, string pattern, bool directories)
    {
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
            return (directories ? Directory.GetDirectories(directory, pattern, options) : Directory.GetFiles(directory, pattern, options))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
