using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Il2CppInspector.Plugins
{
    public static class GamePlugins
    {
        private static readonly Lazy<IReadOnlyList<GamePlugin>> plugins = new(Discover);
        private static readonly StringComparer pathComparer =
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static string[] managedProbeDirectories = [];
        public static IReadOnlyList<GamePlugin> Installed => plugins.Value;

        public static GamePlugin Get(string gameId)
        {
            var parts = gameId?.Split('_');
            if (parts == null || parts.Length != 4 || parts.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException($"Available games: {string.Join(", ", Installed.Select(p => p.GameId))}");
            }

            return Installed.SingleOrDefault(p => string.Equals(p.GameId, gameId, StringComparison.OrdinalIgnoreCase))
                ?? throw new NotSupportedException(
                    $"No installed plugin supports {gameId}. Available games: {string.Join(", ", Installed.Select(p => p.GameId))}"
                );
        }

        internal static GamePlugin Select(string gameId, ReadOnlySpan<byte> metadata, Stream binary = null)
        {
            if (gameId != null)
            {
                var selected = Get(gameId);
                if (!Matches(selected, binary, metadata))
                {
                    throw new InvalidDataException($"Metadata does not match game plugin {selected.GameId}.");
                }

                return selected;
            }
            List<GamePlugin> matches = [];
            foreach (var plugin in Installed)
            {
                if (plugin.AutoDetect && Matches(plugin, binary, metadata))
                {
                    matches.Add(plugin);
                }
            }

            return matches.Count switch
            {
                0 => null,
                1 => matches[0],
                _ => throw new InvalidOperationException(
                    $"Multiple game plugins match this metadata ({string.Join(", ", matches.Select(static p => p.GameId))}); specify --game <GameId>."
                ),
            };
        }

        private static bool Matches(GamePlugin plugin, Stream binary, ReadOnlySpan<byte> metadata)
        {
            if (!plugin.RequiredInputs.HasFlag(GamePluginInputs.Metadata))
                metadata = [];
            if (binary == null)
                return plugin.Matches(metadata);
            long position = binary.Position;
            try
            {
                binary.Position = 0;
                return plugin.Matches(binary, metadata);
            }
            finally
            {
                binary.Position = position;
            }
        }

        private static IReadOnlyList<GamePlugin> Discover()
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(GamePlugin).Assembly) ?? AssemblyLoadContext.Default;
            var probeDirectories = new List<string>();
            var probeSet = new HashSet<string>(pathComparer);
            void AddProbeDirectory(string directory)
            {
                if (string.IsNullOrEmpty(directory))
                    return;
                var normalized = NormalizeDirectory(directory);
                if (probeSet.Add(normalized))
                    probeDirectories.Add(normalized);
            }

            var assemblyDirectory = Path.GetDirectoryName(typeof(GamePlugin).Assembly.Location);
            AddProbeDirectory(Path.Combine(AppContext.BaseDirectory, "plugins"));
            AddProbeDirectory(AppContext.BaseDirectory);
            if (!string.IsNullOrEmpty(assemblyDirectory))
            {
                AddProbeDirectory(Path.Combine(assemblyDirectory, "plugins"));
                AddProbeDirectory(assemblyDirectory);
            }

            Volatile.Write(ref managedProbeDirectories, [.. probeDirectories]);
            context.Resolving += ResolveManagedAssembly;
            context.ResolvingUnmanagedDll += ResolveNativeLibrary;
            if (context != AssemblyLoadContext.Default)
                AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveNativeLibrary;

            var assemblies = new HashSet<Assembly>(
                context.Assemblies.Where(a =>
                    !a.IsDynamic && a.GetName().Name?.StartsWith("Il2CppInspector.Plugin.", StringComparison.Ordinal) == true
                )
            );

            List<(string Directory, SearchOption Search)> locations = [(AppContext.BaseDirectory, SearchOption.TopDirectoryOnly)];
            if (
                !string.IsNullOrEmpty(assemblyDirectory)
                && !pathComparer.Equals(NormalizeDirectory(assemblyDirectory), NormalizeDirectory(AppContext.BaseDirectory))
            )
            {
                locations.Add((assemblyDirectory, SearchOption.TopDirectoryOnly));
            }
            locations.Add((Path.Combine(AppContext.BaseDirectory, "plugins"), SearchOption.AllDirectories));

            foreach (var (directory, search) in locations)
            {
                if (!Directory.Exists(directory))
                    continue;

                foreach (
                    var path in Directory.EnumerateFiles(directory, "Il2CppInspector.Plugin.*.dll", search).OrderBy(p => p, StringComparer.Ordinal)
                )
                {
                    var fullPath = Path.GetFullPath(path);
                    AddProbeDirectory(Path.GetDirectoryName(fullPath));
                    var name = AssemblyName.GetAssemblyName(fullPath);
                    var assembly =
                        assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name))
                        ?? context.LoadFromAssemblyPath(fullPath);
                    assemblies.Add(assembly);
                }
            }

            Volatile.Write(ref managedProbeDirectories, [.. probeDirectories]);

            var result = assemblies
                .SelectMany(a => a.GetExportedTypes())
                .Where(t => !t.IsAbstract && typeof(GamePlugin).IsAssignableFrom(t))
                .Select(t => (GamePlugin)Activator.CreateInstance(t))
                .OrderBy(p => p.GameId, StringComparer.Ordinal)
                .ToArray();
            if (result.GroupBy(p => p.GameId, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            {
                throw new InvalidOperationException("Duplicate game plugin IDs are installed.");
            }

            return result;
        }

        private static Assembly ResolveManagedAssembly(AssemblyLoadContext loadContext, AssemblyName assemblyName)
        {
            if (string.IsNullOrEmpty(assemblyName.Name) || !string.IsNullOrEmpty(assemblyName.CultureName))
                return null;
            foreach (var directory in Volatile.Read(ref managedProbeDirectories))
            {
                var candidate = Path.Combine(directory, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                    return loadContext.LoadFromAssemblyPath(Path.GetFullPath(candidate));
            }
            return null;
        }

        private static IntPtr ResolveNativeLibrary(Assembly _, string libraryName)
        {
            // Native assets are shared by all plugins in runtimes/<rid>/native rather than beside each DLL.
            var extension =
                OperatingSystem.IsWindows() ? ".dll"
                : OperatingSystem.IsMacOS() ? ".dylib"
                : ".so";
            var names = OperatingSystem.IsWindows()
                ? new[] { libraryName, libraryName + extension }
                : new[] { libraryName, libraryName + extension, "lib" + libraryName, "lib" + libraryName + extension };
            foreach (var root in GetNativeProbeRoots())
            {
                foreach (var rid in GetRuntimeIdentifiers())
                {
                    var directory = Path.Combine(root, "runtimes", rid, "native");
                    if (!Directory.Exists(directory))
                        continue;
                    foreach (var name in names)
                    {
                        if (NativeLibrary.TryLoad(Path.Combine(directory, name), out var handle))
                            return handle;
                    }
                }
            }
            return IntPtr.Zero;
        }

        private static IEnumerable<string> GetNativeProbeRoots()
        {
            var baseDirectory = NormalizeDirectory(AppContext.BaseDirectory);
            yield return baseDirectory;
            var assemblyDirectory = Path.GetDirectoryName(typeof(GamePlugin).Assembly.Location);
            if (!string.IsNullOrEmpty(assemblyDirectory))
            {
                var normalized = NormalizeDirectory(assemblyDirectory);
                if (!pathComparer.Equals(normalized, baseDirectory))
                    yield return normalized;
            }
        }

        private static IEnumerable<string> GetRuntimeIdentifiers()
        {
            var current = RuntimeInformation.RuntimeIdentifier;
            if (!string.IsNullOrEmpty(current))
                yield return current;

            var os =
                OperatingSystem.IsWindows() ? "win"
                : OperatingSystem.IsLinux() ? "linux"
                : OperatingSystem.IsMacOS() ? "osx"
                : null;
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                _ => null,
            };
            if (os is not null && arch is not null)
            {
                var portable = $"{os}-{arch}";
                if (!string.Equals(portable, current, StringComparison.OrdinalIgnoreCase))
                    yield return portable;
            }
        }

        private static string NormalizeDirectory(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
