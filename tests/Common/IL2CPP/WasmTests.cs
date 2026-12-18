using System.Buffers.Binary;

namespace Il2CppInspector.Tests.Common.IL2CPP;

internal static class WasmTests
{
    internal static void Run(string wabtDirectory)
    {
        VerifyRejections();
        VerifySegments();
        VerifyCodeSearch();
        var directory = TestEnvironment.RepositoryPath("artifacts", "wasm-tests");
        Directory.CreateDirectory(directory);
        foreach (var importedMemory in new[] { false, true })
        {
            var bytes = CreateModule(importedMemory);
            using var source = new MemoryStream(bytes);
            var image = (WasmReader)FileFormatStream.Load(source);
            using (image)
            {
                var code = image.GetSections().Where(static s => s.IsExec).ToArray();
                Check(
                    image.ReadMappedNullTerminatedString(0x11D00) == "mscorlib.dll",
                    $"Wasm active data maps linear-memory addresses (imported memory: {importedMemory})"
                );
                Check(
                    image.MapVATR(code[0].VirtualStart) == code[0].ImageStart && bytes[code[0].ImageStart] == 0x0B,
                    "Wasm code addresses map to original instruction offsets after local declarations"
                );
                Check(
                    image.ResolveFunctionPointer(3) == code[0].VirtualStart && image.ResolveFunctionPointer(7) == code[4].VirtualStart,
                    "Wasm function pointers account for imports and a non-one element-segment offset"
                );
                Check(
                    image.GetExports().Single().VirtualAddress == code[0].VirtualStart,
                    "Wasm API exports use function indices independently of indirect-table slots"
                );
                Check(
                    !image.TryMapVATR(code[0].VirtualEnd + 1, out _) && !image.TryMapVATR(0x20000, out _),
                    "Wasm mapping rejects function boundaries and uninitialized memory"
                );
                Check(Throws<InvalidDataException>(() => image.ResolveFunctionPointer(2)), "Wasm rejects uninitialized indirect function pointers");
                Check(image.ReadMappedUWordArray(0, 0).Length == 0, "Empty native pointer tables do not require a mapped null address");

                using var metadataSource = RuntimeMetadataTests.CreateMetadata();
                var package = Inspector.LoadFromStream(source, metadataSource, new LoadOptions()).Single();
                using ((IDisposable)package.BinaryImage)
                using (package.Metadata)
                {
                    Check(
                        package.Binary.CodeRegistrationPointer == 0x11600 && package.Binary.MetadataRegistrationPointer == 0x11800,
                        "Wasm uses the shared IL2CPP data scanner to locate both registration structures"
                    );
                    var module = package.Binary.Modules["mscorlib.dll"];
                    Check(
                        package.GetMethodPointer(module, package.Methods[0]) == (code[0].VirtualStart, code[0].VirtualEnd + 1)
                            && package.GetMethodPointer(module, package.Methods[2]) == (code[2].VirtualStart, code[2].VirtualEnd + 1),
                        "Wasm managed methods retain exact instruction boundaries through the package model"
                    );
                    Check(
                        package.MethodInvokePointers.SequenceEqual(new[] { code[3].VirtualStart, code[4].VirtualStart })
                            && package.GenericMethodPointers[package.MethodSpecs[2]] == code[2].VirtualStart,
                        "Wasm invokers and concrete generic methods reuse function-table resolution"
                    );
                    Check(
                        package
                            .MetadataUsages.Select(static u => (u.VirtualAddress, u.Type, u.SourceIndex))
                            .SequenceEqual([
                                (0x12300ul, MetadataUsageType.MethodDef, 2),
                                (0x12304ul, MetadataUsageType.MethodRef, 2),
                                (0x12308ul, MetadataUsageType.TypeInfo, 0),
                            ]),
                        "Wasm metadata usages retain linear-memory tokens and exclude matching instruction bytes"
                    );
                }
            }
            var path = Path.Combine(directory, importedMemory ? "imported.wasm" : "defined.wasm");
            File.WriteAllBytes(path, bytes);
            using var metadataFile = RuntimeMetadataTests.CreateMetadata();
            File.WriteAllBytes(Path.Combine(directory, "global-metadata.dat"), metadataFile.ToArray());
            if (wabtDirectory != null)
            {
                TestEnvironment.RunTool(Path.Combine(wabtDirectory, "wasm-validate.exe"), [path]);
                TestEnvironment.RunTool(Path.Combine(wabtDirectory, "wasm2wat.exe"), [path, "-o", Path.ChangeExtension(path, ".wat")]);
                var roundTrip = Path.ChangeExtension(path, ".roundtrip.wasm");
                TestEnvironment.RunTool(Path.Combine(wabtDirectory, "wat2wasm.exe"), [Path.ChangeExtension(path, ".wat"), "-o", roundTrip]);
                using var roundTripImage = WasmReader.Load(roundTrip);
                Check(
                    roundTripImage.ReadMappedUInt32(0x12200) == 3 && roundTripImage.GetFunctionTable().Length == 7,
                    "Wasm fixture validates and round-trips through standard text/binary tools"
                );
            }
        }
    }

    private static void VerifyCodeSearch()
    {
        var bytes = CreateModule(false);
        var name = bytes.AsSpan().IndexOf("mscorlib.dll"u8);
        bytes[name] = (byte)'x';
        using var source = new MemoryStream(bytes);
        using var metadataSource = RuntimeMetadataTests.CreateMetadata();
        var metadataBytes = metadataSource.ToArray();
        metadataBytes[metadataBytes.AsSpan().IndexOf("mscorlib.dll"u8)] = (byte)'x';
        using var renamedMetadata = new MemoryStream(metadataBytes);
        var package = Inspector.LoadFromStream(source, renamedMetadata, new LoadOptions()).Single();
        using ((IDisposable)package.BinaryImage)
        using (package.Metadata)
        {
            Check(
                package.Binary.CodeRegistrationPointer == 0x11600
                    && package.Binary.MetadataRegistrationPointer == 0x11800
                    && package.Binary.RegistrationFunctionPointer == WasmReader.CodeAddressBase + package.BinaryImage.GetFunctionTable()[^1],
                "Wasm registration search skips a false three-constant thunk when the shared string heuristic has no match"
            );
        }
    }

    private static void VerifySegments()
    {
        // Overlapping initializers are applied in declaration order; global.get can use a known i32 global.
        var module = Module(
            (5, [1, 0, 1]),
            (6, [1, 0x7F, 0, 0x41, 32, 0x0B]),
            (11, [3, 0, 0x23, 0, 0x0B, 4, 1, 2, 3, 4, 2, 0, 0x41, 34, 0x0B, 2, 9, 8, 0, 0x41, 40, 0x0B, 2, 7, 6])
        );
        using var source = new MemoryStream(module);
        using var image = WasmReader.Load(source);
        Check(
            image.ReadMappedBytes(32, 10).SequenceEqual(new byte[] { 1, 2, 9, 8, 0, 0, 0, 0, 7, 6 }),
            "Wasm sparse data reads restore zero-filled gaps and preserve overlapping initialization order"
        );
        var offset = image.MapVATR(34);
        Check(image.MapFileOffsetToVA(offset) == 34 && offset % 4 == 2, "Wasm initialized memory remains aligned for the shared pointer scanner");

        var elements = Module(
            (1, [1, 0x60, 0, 0]),
            (3, [1, 0]),
            (4, [1, 0x70, 0, 4]),
            (9, [2, 4, 0x41, 2, 0x0B, 1, 0xD2, 0, 0x0B, 4, 0x41, 2, 0x0B, 1, 0xD0, 0x70, 0x0B]),
            (10, [1, 2, 0, 0x0B])
        );
        using var elementSource = new MemoryStream(elements);
        using var elementImage = WasmReader.Load(elementSource);
        Check(
            Throws<InvalidDataException>(() => elementImage.ResolveFunctionPointer(2)),
            "Wasm ref.null overwrites an earlier ref.func in overlapping expression element segments"
        );
    }

    private static void VerifyRejections()
    {
        static void Invalid(byte[] bytes, string message)
        {
            using var stream = new MemoryStream(bytes);
            Check(Throws<InvalidDataException>(() => WasmReader.Load(stream)), message);
        }
        static void Unsupported(byte[] bytes, string message)
        {
            using var stream = new MemoryStream(bytes);
            Check(Throws<NotSupportedException>(() => WasmReader.Load(stream)), message);
        }
        Invalid([0, 0x61, 0x73, 0x6D], "Wasm rejects a truncated header");
        Unsupported([0, 0x61, 0x73, 0x6D, 2, 0, 0, 0], "Wasm rejects unsupported binary versions");
        Invalid([.. Module(), 1, 0x80], "Wasm rejects unterminated section-length LEB128");
        Invalid([.. Module(), 1, 0xFF, 0xFF, 0xFF, 0xFF, 0x1F], "Wasm rejects overflowing unsigned LEB128");
        Invalid([.. Module(), 1, 5, 0], "Wasm rejects section lengths past end of file");
        Invalid(Module((1, [0]), (1, [0])), "Wasm rejects duplicate standard sections");
        Invalid(Module((5, [1, 0, 1]), (1, [0])), "Wasm rejects out-of-order standard sections");
        Invalid(Module((1, [1, 0x60, 0, 0]), (3, [1, 1])), "Wasm rejects invalid function type indices");
        Invalid(Module((1, [1, 0x60, 0, 0]), (3, [1, 0]), (10, [0])), "Wasm rejects mismatched function and code counts");
        Invalid(Module((1, [1, 0x60, 0, 0]), (3, [1, 0]), (10, [1, 2, 0, 1])), "Wasm rejects missing function end opcodes");
        Invalid(Module((7, [1, 1, (byte)'x', 0, 0])), "Wasm rejects invalid export indices");
        Invalid(Module((7, [1, 1, (byte)'x', 4, 0])), "Wasm rejects invalid exception-tag export indices");
        Invalid(Module((7, [1, 1, 0xFF, 0, 0])), "Wasm rejects invalid UTF-8 names");
        Invalid(Module((5, [1, 0, 1]), (11, [1, 0, 0x41, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, 0x0B, 0])), "Wasm rejects overflowing signed LEB128");
        Invalid(Module((5, [1, 0, 0]), (11, [1, 0, 0x41, 0, 0x0B, 1, 0])), "Wasm rejects active data outside initial memory");
        Invalid(Module((12, [1]), (11, [0])), "Wasm rejects mismatched data-count sections");
        Invalid(Module((4, [1, 0x70, 0, 2]), (9, [1, 0, 0x41, 1, 0x0B, 1, 0])), "Wasm rejects invalid element function indices");
        Unsupported(Module((5, [1, 4, 1])), "Wasm rejects memory64 explicitly");
        Unsupported(Module((5, [2, 0, 1, 0, 1])), "Wasm rejects multiple linear memories explicitly");
        Unsupported(Module((5, [1, 0, 1]), (11, [1, 1, 1, 0])), "Wasm rejects passive data requiring runtime initialization");
        Unsupported(Module((0, [8, .. "dylink.0"u8.ToArray()])), "Wasm rejects dynamic relocation modules explicitly");
        Unsupported(
            Module((2, [1, 1, (byte)'m', 1, (byte)'b', 3, 0x7F, 0]), (5, [1, 0, 1]), (11, [1, 0, 0x23, 0, 0x0B, 1, 0])),
            "Wasm rejects unknown imported-global segment offsets instead of assuming zero"
        );
        Unsupported(
            Module(
                (1, [1, 0x60, 1, 0x7F, 0]),
                (3, [1, 0]),
                (4, [1, 0x70, 0, 1]),
                (7, [1, 9, .. "dynCall_v"u8.ToArray(), 0, 0]),
                (10, [1, 10, 0, 0x20, 0, 0x41, 1, 0x71, 0x11, 0, 0, 0x0B])
            ),
            "Wasm rejects signature-dependent dynCall pointer masks instead of resolving the wrong function"
        );
    }

    private static byte[] CreateModule(bool importedMemory)
    {
        using var native = RuntimeMetadataTests.CreateBinary(32);
        var data = native.ToArray()[0x200..];
        for (var i = 0; i < 3; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x1200 + i * 4), (uint)(3 + i));
        for (var i = 0; i < 2; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x1240 + i * 4), (uint)(6 + i));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x1308), 0x20000001);
        var imports = Bytes(w =>
        {
            U(w, importedMemory ? 2u : 1u);
            Name(w, "env");
            Name(w, "register");
            w.Write((byte)0);
            U(w, 1);
            if (importedMemory)
            {
                Name(w, "env");
                Name(w, "memory");
                w.Write(new byte[] { 2, 0, 2 });
            }
        });
        var bodies = Bytes(w =>
        {
            U(w, 7);
            for (var i = 0; i < 5; i++)
            {
                if (i == 4)
                {
                    // nop; unreachable; unreachable; local.get 0 begins with the bytes of a TypeInfo token.
                    // Seven-byte repetitions cover every alignment used by the metadata-usage scanner.
                    U(w, 32);
                    w.Write(new byte[] { 1, 1, 0x7F });
                    for (var j = 0; j < 4; j++)
                        w.Write(new byte[] { 1, 0, 0, 0x20, 0, 0x1A, 1 });
                    w.Write((byte)0x0B);
                    continue;
                }
                U(w, (uint)(i + 2));
                w.Write((byte)0);
                for (var j = 0; j < i; j++)
                    w.Write((byte)1);
                w.Write((byte)0x0B);
            }
            foreach (var valid in new[] { false, true })
            {
                var thunk = Bytes(t =>
                {
                    t.Write((byte)0);
                    foreach (var pointer in valid ? new uint[] { 0x11600, 0x11800, 0x11900 } : new uint[] { 0x11000, 0x11020, 0x11040 })
                    {
                        t.Write((byte)0x41);
                        U(t, pointer);
                    }
                    t.Write(new byte[] { 0x10, 0, 0x0B });
                });
                U(w, (uint)thunk.Length);
                w.Write(thunk);
            }
        });
        var sections = new List<(byte, byte[])>
        {
            (1, [2, 0x60, 0, 0, 0x60, 3, 0x7F, 0x7F, 0x7F, 0]),
            (2, imports),
            (3, [7, 0, 0, 0, 0, 0, 0, 0]),
            (4, [1, 0x70, 0, 8]),
        };
        if (!importedMemory)
            sections.Add((5, [1, 0, 2]));
        sections.Add(
            (
                7,
                Bytes(w =>
                {
                    U(w, 1);
                    Name(w, "il2cpp_init");
                    w.Write((byte)0);
                    U(w, 1);
                })
            )
        );
        sections.Add((9, [1, 0, 0x41, 3, 0x0B, 5, 1, 2, 3, 4, 5]));
        sections.Add((10, bodies));
        sections.Add(
            (
                11,
                Bytes(w =>
                {
                    U(w, 1);
                    w.Write(new byte[] { 0, 0x41 });
                    U(w, 0x11000);
                    w.Write((byte)0x0B);
                    U(w, (uint)data.Length);
                    w.Write(data);
                })
            )
        );
        return Module([.. sections]);
    }

    private static byte[] Module(params (byte Id, byte[] Data)[] sections) =>
        Bytes(w =>
        {
            w.Write(new byte[] { 0, 0x61, 0x73, 0x6D, 1, 0, 0, 0 });
            foreach (var (id, data) in sections)
            {
                w.Write(id);
                U(w, (uint)data.Length);
                w.Write(data);
            }
        });

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        write(writer);
        return stream.ToArray();
    }

    private static void Name(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        U(writer, (uint)bytes.Length);
        writer.Write(bytes);
    }

    private static void U(BinaryWriter writer, uint value)
    {
        do
        {
            var part = (byte)(value & 0x7F);
            value >>= 7;
            writer.Write(value == 0 ? part : (byte)(part | 0x80));
        } while (value != 0);
    }
}
