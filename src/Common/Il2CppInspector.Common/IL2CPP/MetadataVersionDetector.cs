using System.Buffers.Binary;
using System.Collections.Immutable;
using Bin2Object;
using Il2CppInspector.Cpp.UnityHeaders;
using Il2CppInspector.Next.Metadata;
using VersionedSerialization;

namespace Il2CppInspector;

internal static partial class MetadataVersionDetector
{
    // Derive candidates from the shipped final/patch layouts, including both header lengths used by metadata 24.
    private static readonly (int Version, int HeaderSize)[] Layouts = UnityHeaders
        .GetAllTypeHeaders()
        .Select(static resource => UnityHeaders.GetHeadersForVersion(resource.VersionRange.Min).MetadataVersion)
        .Select(static version => (version.Major, Il2CppGlobalMetadataHeader.StructSize(version)))
        .Distinct()
        .OrderBy(static layout => layout.Major)
        .ToArray();

    private readonly record struct VersionMatch(int Version, Metadata Metadata, (Il2CppBinary Binary, StructVersion ImageVersion)[] Binaries);

    internal static bool HasKnownHeaderSize(int headerSize) => Layouts.Any(layout => layout.HeaderSize == headerSize);

    internal static ImmutableArray<int> Detect(Stream binary, ReadOnlySpan<byte> metadata, LoadOptions options)
    {
        if (!binary.CanRead || !binary.CanSeek)
            throw new ArgumentException("Metadata version detection requires a readable, seekable binary stream.", nameof(binary));
        var cancellation = options?.CancellationToken ?? default;
        var position = binary.Position;
        var candidates = ParseMetadataCandidates(metadata, cancellation);
        if (candidates.Count == 0)
            return [];

        LoadOptions probeOptions = new() { ImageBase = options?.ImageBase ?? 0, CancellationToken = cancellation };
        IFileFormatStream loaded = null;
        IFileFormatStream[] images = [];
        List<VersionMatch> matches = [];
        try
        {
            loaded = FileFormatStream.Load(binary, probeOptions);
            if (loaded is null)
                return [];
            images = [.. loaded.Images];
            matches = ProbeCandidates(images, candidates, cancellation);
            return [.. matches.Select(static match => match.Version)];
        }
        catch (Exception ex) when (loaded is null && IsTrialException(ex))
        {
            cancellation.ThrowIfCancellationRequested();
            AnalysisLog.WriteLine($"Metadata version detection could not load binary: {ex.Message}");
            return [];
        }
        finally
        {
            foreach (var (_, candidate) in candidates)
                candidate?.Dispose();
            foreach (var match in matches)
                match.Metadata.Dispose();
            DisposeImages(loaded, images);
            binary.Position = position;
        }
    }

    internal static ImmutableArray<int> Detect(IFileFormatStream binary, ReadOnlySpan<byte> metadata, LoadOptions options)
    {
        ArgumentNullException.ThrowIfNull(binary);
        var cancellation = options?.CancellationToken ?? default;
        var candidates = ParseMetadataCandidates(metadata, cancellation);
        if (candidates.Count == 0)
            return [];

        var savedVersion = binary.Version;
        var savedPosition = binary.Position;
        IFileFormatStream[] images = [];
        List<VersionMatch> matches = [];
        try
        {
            images = [.. binary.Images];
            matches = ProbeCandidates(images, candidates, cancellation);
            return [.. matches.Select(static match => match.Version)];
        }
        finally
        {
            foreach (var (_, candidate) in candidates)
                candidate?.Dispose();
            foreach (var match in matches)
                match.Metadata.Dispose();
            foreach (var image in images.Distinct())
                if (!ReferenceEquals(image, binary))
                    ((IDisposable)image).Dispose();
            binary.Version = savedVersion;
            binary.Position = savedPosition;
        }
    }

    internal static List<Il2CppInspector> Load(
        Stream binary,
        ReadOnlySpan<byte> metadata,
        int preferredVersion,
        LoadOptions options,
        EventHandler<string> status,
        object statusSender = null
    )
    {
        if (!binary.CanRead || !binary.CanSeek)
            throw new ArgumentException("Metadata version detection requires a readable, seekable binary stream.", nameof(binary));
        var cancellation = options?.CancellationToken ?? default;
        var candidates = ParseMetadataCandidates(metadata, cancellation);
        if (candidates.Count == 0)
            throw new InvalidDataException("No supported metadata version matches the metadata and binary.");

        IFileFormatStream loaded = null;
        IFileFormatStream[] images = [];
        List<VersionMatch> matches = [];
        Metadata winnerMetadata = null;
        List<Il2CppInspector> results = [];
        try
        {
            loaded = FileFormatStream.Load(binary, options, status) ?? throw new NotSupportedException("Unsupported executable file format.");
            images = [.. loaded.Images];

            status?.Invoke(statusSender, "Detecting metadata version");
            matches = ProbeCandidates(images, candidates, cancellation);

            VersionMatch winner;
            if (matches.Count == 0)
                throw new InvalidDataException("No supported metadata version matches the metadata and binary.");
            if (matches.Count == 1)
                winner = matches[0];
            else if (matches.FindIndex(match => match.Version == preferredVersion) is var preferred && preferred >= 0)
                winner = matches[preferred];
            else
                throw new NotSupportedException(
                    $"Metadata version is ambiguous; matching versions: {string.Join(", ", matches.Select(static match => match.Version))}."
                );

            winnerMetadata = winner.Metadata;
            foreach (var match in matches)
                if (!ReferenceEquals(match.Metadata, winnerMetadata))
                    match.Metadata.Dispose();
            matches.Clear();

            status?.Invoke(statusSender, $"Detected metadata version {winner.Version}");
            AnalysisLog.WriteLine("Detected metadata version " + winnerMetadata.Version);
            foreach (var (native, imageVersion) in winner.Binaries)
            {
                cancellation.ThrowIfCancellationRequested();
                var image = native.Image;
                image.Version = imageVersion;
                AnalysisLog.WriteLine("Container format: " + image.Format);
                AnalysisLog.WriteLine("Container endianness: " + ((BinaryObjectStream)image).Endianness);
                AnalysisLog.WriteLine($"Architecture word size: {image.Bits}-bit");
                AnalysisLog.WriteLine("Instruction set: " + image.Arch);
                AnalysisLog.WriteLine($"Global offset: 0x{image.GlobalOffset:X16}");
                AnalysisLog.WriteLine("IL2CPP binary version " + image.Version);
                results.Add(new Il2CppInspector(native, winnerMetadata));
            }

            if (results.All(result => !ReferenceEquals(result.BinaryImage, loaded)))
                ((IDisposable)loaded).Dispose();
            return results;
        }
        catch
        {
            foreach (var (_, candidate) in candidates)
                candidate?.Dispose();
            foreach (var match in matches)
                match.Metadata.Dispose();
            winnerMetadata?.Dispose();
            DisposeImages(loaded, images);
            throw;
        }
    }

    private static List<(int Version, Metadata Metadata)> ParseMetadataCandidates(ReadOnlySpan<byte> metadata, CancellationToken cancellation)
    {
        if (metadata.Length < 12 || ReadInt(metadata, 0) != Il2CppGlobalMetadataHeader.ExpectedSanity)
            throw new InvalidDataException("Metadata version detection requires an intact global-metadata.dat header with sanity 0xFAB11BAF.");

        cancellation.ThrowIfCancellationRequested();
        var headerSize = ReadInt(metadata, 8);
        var layouts = Layouts.Where(layout => layout.HeaderSize == headerSize).ToArray();
        if (layouts.Length == 0)
            return [];

        var copy = metadata.ToArray();
        List<(int Version, Metadata Metadata)> candidates = [];
        try
        {
            foreach (var layout in layouts)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!ValidateSections(metadata, layout.Version, headerSize))
                    continue;
                BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(4), layout.Version);
                Metadata candidate = null;
                try
                {
                    using var log = new AnalysisLog(null, cancellation);
                    using var input = new MemoryStream(copy, writable: false);
                    candidate = Metadata.FromStream(input);
                    if (!ValidateMetadata(candidate))
                        throw new InvalidDataException("Metadata record sizes, indices or ownership ranges do not match.");
                    candidates.Add((layout.Version, candidate));
                    candidate = null;
                }
                catch (Exception ex) when (IsTrialException(ex))
                {
                    candidate?.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                    AnalysisLog.WriteLine($"Metadata version candidate {layout.Version} rejected: {ex.Message}");
                }
                catch
                {
                    candidate?.Dispose();
                    throw;
                }
            }
            return candidates;
        }
        catch
        {
            foreach (var (_, candidate) in candidates)
                candidate.Dispose();
            throw;
        }
    }

    private static List<VersionMatch> ProbeCandidates(
        IFileFormatStream[] images,
        List<(int Version, Metadata Metadata)> candidates,
        CancellationToken cancellation
    )
    {
        List<VersionMatch> matches = [];
        try
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var (version, candidate) = candidates[i];
                candidates[i] = default;
                var keep = false;
                try
                {
                    using var log = new AnalysisLog(null, cancellation);
                    if (images.Length == 0)
                        continue;
                    var decodedImages = new (Il2CppBinary Binary, StructVersion ImageVersion)[images.Length];
                    var valid = true;
                    for (var j = 0; j < images.Length; j++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var decoded = Il2CppBinary.LoadForMetadataVersionDetection(images[j], candidate);
                        if (decoded is null || !ValidateBinary(candidate, decoded))
                        {
                            valid = false;
                            break;
                        }
                        decodedImages[j] = (decoded, decoded.Image.Version);
                    }
                    if (valid)
                    {
                        matches.Add(new(version, candidate, decodedImages));
                        keep = true;
                    }
                }
                catch (Exception ex) when (IsTrialException(ex))
                {
                    cancellation.ThrowIfCancellationRequested();
                    AnalysisLog.WriteLine($"Metadata version candidate {version} rejected: {ex.Message}");
                }
                finally
                {
                    if (!keep)
                        candidate.Dispose();
                }
            }
            return matches;
        }
        catch
        {
            foreach (var (_, candidate) in candidates)
                candidate?.Dispose();
            foreach (var match in matches)
                match.Metadata.Dispose();
            throw;
        }
        finally
        {
            candidates.Clear();
        }
    }

    private static void DisposeImages(IFileFormatStream loaded, IFileFormatStream[] images)
    {
        foreach (var image in images.Distinct())
            if (!ReferenceEquals(image, loaded))
                ((IDisposable)image).Dispose();
        ((IDisposable)loaded)?.Dispose();
    }

    private static bool IsTrialException(Exception ex) =>
        ex
            is InvalidDataException
                or EndOfStreamException
                or NotSupportedException
                or InvalidOperationException
                or ArgumentException
                or IndexOutOfRangeException
                or KeyNotFoundException
                or OverflowException
                or FormatException;

    private static int ReadInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static bool ValidateSections(ReadOnlySpan<byte> bytes, int version, int headerSize)
    {
        if (headerSize > bytes.Length)
            return false;
        var stride = version >= 39 ? 12 : 8;
        List<(int Start, int End)> ranges = [];
        for (var field = 8; field < headerSize; field += stride)
        {
            var start = ReadInt(bytes, field);
            var size = ReadInt(bytes, field + 4);
            if (start < 0 || size < 0 || (long)start + size > bytes.Length || (size != 0 && start < headerSize))
                return false;
            if (stride == 12)
            {
                var count = ReadInt(bytes, field + 8);
                if (count < 0 || count > size || (count == 0) != (size == 0))
                    return false;
            }
            if (size != 0)
                ranges.Add((start, start + size));
        }
        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        if (ranges.Zip(ranges.Skip(1)).Any(static pair => pair.First.End > pair.Second.Start))
            return false;

        // Check literal lengths before the stock reader allocates strings from them.
        var literalsOffset = ReadInt(bytes, 8);
        var literalsSize = ReadInt(bytes, 12);
        var literalDataSize = ReadInt(bytes, 8 + stride + 4);
        var literalWidth = version >= 39 ? 4 : 8;
        if (literalsSize % literalWidth != 0 || (version >= 39 && literalsSize == 0))
            return false;
        var previous = 0;
        for (var i = 0; i < literalsSize; i += literalWidth)
        {
            var length = version >= 39 ? 0 : ReadInt(bytes, literalsOffset + i);
            var start = ReadInt(bytes, literalsOffset + i + (version >= 39 ? 0 : 4));
            if (length < 0 || start < 0 || (long)start + length > literalDataSize || (version >= 39 && start < previous))
                return false;
            previous = start;
        }
        var stringsOffset = ReadInt(bytes, 8 + stride * 2);
        var stringsSize = ReadInt(bytes, 12 + stride * 2);
        return stringsSize > 0 && bytes[stringsOffset + stringsSize - 1] == 0;
    }
}
