using Il2CppInspector.Plugins;
using Il2CppInspector.Reflection;

namespace Il2CppInspector;

/// <summary>Loads native IL2CPP images and metadata into a queryable reflection model.</summary>
public static class Il2CppLoader
{
    /// <summary>Loads files, recovering embedded metadata when metadataPath is omitted and discovering auxiliary metadata beside a supplied metadata file.</summary>
    public static Il2CppLoadResult Load(
        string binaryPath,
        string metadataPath = null,
        LoadOptions options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binaryPath);
        binaryPath = Path.GetFullPath(binaryPath);
        metadataPath = metadataPath is null ? null : Path.GetFullPath(metadataPath);
        cancellationToken = cancellationToken.CanBeCanceled ? cancellationToken : options?.CancellationToken ?? default;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var explicitPlugin = options?.Game is null ? null : GamePlugins.Get(options.Game);
            using Stream binary = File.OpenRead(binaryPath);
            byte[] metadataBytes =
                metadataPath is null || (explicitPlugin is not null && !explicitPlugin.RequiredInputs.HasFlag(GamePluginInputs.Metadata))
                    ? []
                    : File.ReadAllBytes(metadataPath);
            using var metadata = new MemoryStream(metadataBytes, writable: false);
            var plugin = GamePlugins.Select(options?.Game, metadataBytes, binary);
            string startupPath = null;
            if (plugin?.RequiredInputs.HasFlag(GamePluginInputs.StartupMetadata) == true)
            {
                startupPath = options?.StartupMetadataPath;
                if (startupPath is null && plugin.StartupMetadataFileName is { } filename)
                {
                    var basePath = metadataPath ?? binaryPath;
                    var candidate = CombineUnder(Path.GetDirectoryName(basePath) ?? "", filename);
                    if (File.Exists(candidate))
                        startupPath = candidate;
                }
            }

            using Stream startup = startupPath is null ? null : File.OpenRead(Path.GetFullPath(startupPath));
            return LoadCore(binary, metadata, metadataBytes, options, startup, plugin, pluginResolved: true, cancellationToken);
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or InvalidDataException
                        or NotSupportedException
                        or ArgumentException
                        or InvalidOperationException
                        or OverflowException
                        or IndexOutOfRangeException
                        or KeyNotFoundException
            )
        {
            var message = $"Failed to load IL2CPP binary '{binaryPath}' with metadata '{metadataPath}': {DescribeCauses(exception)}";
            throw exception is NotSupportedException ? new NotSupportedException(message, exception) : new InvalidDataException(message, exception);
        }
    }

    /// <summary>Loads borrowed streams, recovering embedded metadata when metadata is omitted. The caller may close the input streams after this method returns.</summary>
    public static Il2CppLoadResult Load(
        Stream binary,
        Stream metadata = null,
        LoadOptions options = null,
        Stream startupMetadata = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(binary);
        if (!binary.CanRead || !binary.CanSeek)
            throw new ArgumentException("The IL2CPP binary stream must be readable and seekable.", nameof(binary));

        cancellationToken = cancellationToken.CanBeCanceled ? cancellationToken : options?.CancellationToken ?? default;
        cancellationToken.ThrowIfCancellationRequested();
        if (metadata?.CanSeek == true)
            metadata.Position = 0;
        if (startupMetadata?.CanSeek == true)
            startupMetadata.Position = 0;

        using var metadataBuffer = new MemoryStream();
        metadata?.CopyTo(metadataBuffer);
        var data = GetBufferOrCopy(metadataBuffer);
        return LoadCore(binary, metadataBuffer, data, options, startupMetadata, plugin: null, pluginResolved: false, cancellationToken);
    }

    private static Il2CppLoadResult LoadCore(
        Stream binary,
        MemoryStream metadataBuffer,
        byte[] data,
        LoadOptions options,
        Stream startupMetadata,
        GamePlugin plugin,
        bool pluginResolved,
        CancellationToken cancellationToken
    )
    {
        LoadOptions effective = new()
        {
            ImageBase = options?.ImageBase ?? 0,
            Game = options?.Game,
            StartupMetadataPath = options?.StartupMetadataPath,
            CancellationToken = cancellationToken,
            ProgressCallback = Report,
        };
        List<TypeModel> models = [];
        List<IDisposable> resources = [];
        using var log = new AnalysisLog(null, cancellationToken);
        try
        {
            Report(new("Read IL2CPP metadata", 0, 1));
            if (!pluginResolved)
                plugin = GamePlugins.Select(effective.Game, data, binary);
            Report(new("Read IL2CPP metadata", 1, 1));
            string activeStatus = null;
            void CompleteStatus()
            {
                if (activeStatus is null)
                    return;
                var completed = activeStatus;
                activeStatus = null;
                Report(new(completed, 1, 1));
            }
            void Status(object _, string message)
            {
                if (string.Equals(activeStatus, message, StringComparison.Ordinal))
                    return;
                CompleteStatus();
                activeStatus = message;
                Report(new(message, 0, 1));
            }
            if (plugin is not null)
            {
                byte[] startupBytes = null;
                if (plugin.RequiredInputs.HasFlag(GamePluginInputs.StartupMetadata) && startupMetadata is not null)
                {
                    using var startupBuffer = new MemoryStream();
                    startupMetadata.CopyTo(startupBuffer);
                    startupBytes = startupBuffer.ToArray();
                }
                binary.Position = 0;
                var packages = plugin.LoadAll(
                    binary,
                    plugin.RequiredInputs.HasFlag(GamePluginInputs.Metadata) ? data : [],
                    startupBytes,
                    effective,
                    Status
                );
                CompleteStatus();
                foreach (var package in packages)
                {
                    Own(package.Metadata);
                    Own((IDisposable)package.BinaryImage);
                }
                foreach (var package in packages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    models.Add(new TypeModel(package, Report));
                }
            }
            else
            {
                if (data.Length == 0)
                    throw new InvalidDataException("No embedded metadata decoder matches this IL2CPP binary. Supply an external metadata stream.");
                metadataBuffer.Position = 0;
                var decoded = Metadata.FromStream(metadataBuffer, Status);
                Own(decoded);
                binary.Position = 0;
                var image =
                    FileFormatStream.Load(binary, effective, Status) ?? throw new NotSupportedException("The IL2CPP binary format is unsupported.");
                Own((IDisposable)image);
                foreach (var architecture in image.Images)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Own((IDisposable)architecture);
                    var native =
                        Il2CppBinary.Load(architecture, decoded, Status)
                        ?? throw new InvalidDataException(
                            $"IL2CPP registration structures were not found in {architecture.Format} {architecture.Arch} image."
                        );
                    CompleteStatus();
                    models.Add(new TypeModel(new Il2CppInspector(native, decoded), Report));
                }
                CompleteStatus();
            }

            Report(new("Build IL2CPP model", 1, 1));
            return new Il2CppLoadResult(models.AsReadOnly(), resources);
        }
        catch
        {
            foreach (var resource in resources)
                resource.Dispose();
            throw;
        }

        void Own(IDisposable resource)
        {
            if (!resources.Contains(resource))
                resources.Add(resource);
        }

        void Report(OperationProgress progress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            options?.ProgressCallback?.Invoke(progress);
        }
    }

    internal static string CombineUnder(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidDataException($"Root directory is empty for relative path: {relative}");
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Path escapes root: {relative}");
        var fullRoot = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
        var prefix = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(prefix, comparison) && !string.Equals(candidate, fullRoot, comparison))
            throw new InvalidDataException($"Path escapes root: {relative}");
        return candidate;
    }

    internal static string DescribeCauses(Exception error)
    {
        var text = error.Message;
        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (!text.Contains(inner.Message, StringComparison.Ordinal))
                text = $"{text} → {inner.Message}";
        }
        return text;
    }

    private static byte[] GetBufferOrCopy(MemoryStream stream) =>
        stream.TryGetBuffer(out var buffer) && buffer.Offset == 0 && buffer.Count == buffer.Array?.Length ? buffer.Array : stream.ToArray();
}
