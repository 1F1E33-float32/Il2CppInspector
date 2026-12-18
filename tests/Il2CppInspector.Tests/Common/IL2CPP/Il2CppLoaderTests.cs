using System.Buffers.Binary;
using Il2CppInspector.Tests.Common.Managed;

namespace Il2CppInspector.Tests.Common.IL2CPP;

internal static class Il2CppLoaderTests
{
    internal static void Run()
    {
        byte[] binaryBytes;
        byte[] metadataBytes;
        using (var fixture = ManagedRecoveryTests.BuildFixture())
        {
            binaryBytes = fixture.WasmBytes;
            metadataBytes = fixture.MetadataBytes;
        }

        VerifyStreamLoadAndOwnership(binaryBytes, metadataBytes);
        VerifyFileLoadAndErrorWrapping(binaryBytes, metadataBytes);
        VerifyPluginLoad(binaryBytes, metadataBytes);
        VerifyValidationAndCancellation(binaryBytes, metadataBytes);
        VerifySafePathAndErrorCauses();
    }

    private static void VerifyStreamLoadAndOwnership(byte[] binaryBytes, byte[] metadataBytes)
    {
        List<OperationProgress> reports = [];
        Il2CppLoadResult result;
        using (var binary = new MemoryStream(binaryBytes, writable: false))
        using (var metadata = new MemoryStream(metadataBytes, writable: false))
        {
            // Deliberately advance both input streams so Il2CppLoader must reset positions before loading.
            binary.Position = 17;
            metadata.Position = 11;
            result = Il2CppLoader.Load(binary, metadata, new LoadOptions { ProgressCallback = reports.Add });
        }

        // Backing streams remain valid after caller streams are disposed.
        Check(
            result.Models.Count == 1
                && result.Models[0].Assemblies.Count > 0
                && result.Models[0].TypesByDefinitionIndex.Length > 0
                && result.Models[0].Package.BinaryImage.ReadByte(0) == 0,
            "Il2CppLoader.Load(Stream, Stream) resets stream positions and owns backing data independently of caller streams"
        );
        Check(
            reports.Any(static p => p.Label == "Read IL2CPP metadata" && p.Current == 1 && p.Total == 1)
                && reports.Any(static p => p.Label == "Building type model")
                && reports.Any(static p => p.Label == "Build IL2CPP model" && p.Current == 1 && p.Total == 1),
            "Il2CppLoader reports metadata, model-building, and completion OperationProgress stages"
        );

        var ownedMetadata = result.Models[0].Package.Metadata;
        result.Dispose();
        result.Dispose();
        Check(
            Throws<ObjectDisposedException>(() => ownedMetadata.ReadByte(0)),
            "Il2CppLoadResult.Dispose releases owned metadata/binary resources idempotently"
        );
    }

    private static void VerifyFileLoadAndErrorWrapping(byte[] binaryBytes, byte[] metadataBytes)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Il2CppInspector.LoaderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var binaryPath = Path.Combine(tempDir, "build.wasm");
            var metadataPath = Path.Combine(tempDir, "global-metadata.dat");
            var garbageBinaryPath = Path.Combine(tempDir, "garbage.bin");
            File.WriteAllBytes(binaryPath, binaryBytes);
            File.WriteAllBytes(metadataPath, metadataBytes);
            File.WriteAllBytes(garbageBinaryPath, Enumerable.Repeat((byte)0x42, 256).ToArray());

            using (var result = Il2CppLoader.Load(binaryPath, metadataPath))
            {
                Check(
                    result.Models.Count == 1 && result.Models[0].TypesByDefinitionIndex.Length > 0,
                    "Il2CppLoader.Load(string, string) loads synthetic binary and metadata from disk"
                );
            }

            try
            {
                _ = Il2CppLoader.Load(binaryPath);
                Check(false, "Il2CppLoader.Load(string) without metadata rejects non-embedded binary");
            }
            catch (InvalidDataException ex)
            {
                Check(
                    ex.Message.Contains(binaryPath, StringComparison.Ordinal) && ex.InnerException is InvalidDataException,
                    "Il2CppLoader.Load(string) wraps missing embedded metadata with file path and inner exception"
                );
            }

            try
            {
                _ = Il2CppLoader.Load(garbageBinaryPath, metadataPath);
                Check(false, "Il2CppLoader.Load(string, string) rejects unsupported binary format with NotSupportedException");
            }
            catch (NotSupportedException ex)
            {
                Check(
                    ex.Message.Contains(garbageBinaryPath, StringComparison.Ordinal) && ex.InnerException is NotSupportedException,
                    "Il2CppLoader.Load(string, string) preserves NotSupportedException for unsupported binary formats"
                );
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void VerifyPluginLoad(byte[] binaryBytes, byte[] metadataBytes)
    {
        var altered = metadataBytes.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(altered, 0xDEADBEEFu);
        using var binary = new MemoryStream(binaryBytes, writable: false);
        using var metadata = new MemoryStream(altered, writable: false);
        binary.Position = 9;
        using var result = Il2CppLoader.Load(binary, metadata, new LoadOptions { Game = "Generic_xx_All_x.x.x" });
        Check(
            result.Models.Count == 1 && result.Models[0].Package.Metadata.Version.Major == 29,
            "Il2CppLoader loads through explicit GamePlugin and owns plugin-created packages"
        );
    }

    private static void VerifyValidationAndCancellation(byte[] binaryBytes, byte[] metadataBytes)
    {
        Check(Throws<ArgumentException>(() => Il2CppLoader.Load("   ")), "Il2CppLoader.Load(string) rejects empty or whitespace binaryPath");
        using var nonSeekable = new NonSeekableStream();
        Check(Throws<ArgumentException>(() => Il2CppLoader.Load(nonSeekable)), "Il2CppLoader.Load(Stream) rejects non-seekable binary streams");

        using var binary = new MemoryStream(binaryBytes, writable: false);
        using var metadata = new MemoryStream(metadataBytes, writable: false);
        Check(
            Throws<InvalidDataException>(() => Il2CppLoader.Load(binary)),
            "Il2CppLoader.Load(Stream) without metadata rejects binaries that match no embedded metadata plugin"
        );

        using var garbage = new MemoryStream(Enumerable.Repeat((byte)0x42, 256).ToArray());
        Check(
            Throws<NotSupportedException>(() => Il2CppLoader.Load(garbage, metadata)),
            "Il2CppLoader.Load(Stream, Stream) throws NotSupportedException for unsupported binary formats"
        );

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Check(
            Throws<OperationCanceledException>(() => Il2CppLoader.Load(binary, metadata, cancellationToken: cts.Token))
                && Throws<OperationCanceledException>(() => Il2CppLoader.Load(binary, metadata, new LoadOptions { CancellationToken = cts.Token })),
            "Il2CppLoader propagates OperationCanceledException from both parameter and LoadOptions tokens"
        );
    }

    private static void VerifySafePathAndErrorCauses()
    {
        var root = Path.Combine(Path.GetTempPath(), "Il2CppInspector.SafePathTest");
        var child = Il2CppLoader.CombineUnder(root, "startup-metadata.dat");
        Check(
            string.Equals(child, Path.GetFullPath(Path.Combine(root, "startup-metadata.dat")), StringComparison.Ordinal),
            "Il2CppLoader.CombineUnder resolves child filenames beneath root"
        );
        Check(
            Throws<InvalidDataException>(() => Il2CppLoader.CombineUnder(root, "../escape.dat"))
                && Throws<InvalidDataException>(() => Il2CppLoader.CombineUnder(root, Path.GetFullPath(root))),
            "Il2CppLoader.CombineUnder rejects traversal and rooted paths"
        );

        var nested = new InvalidOperationException("Outer failure", new IOException("Inner cause"));
        Check(
            Il2CppLoader.DescribeCauses(nested) == "Outer failure → Inner cause",
            "Il2CppLoader.DescribeCauses joins distinct nested exception messages"
        );
    }

    private sealed class NonSeekableStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
