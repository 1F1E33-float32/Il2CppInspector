using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class WasmFrontendTests
{
    private static void VerifyRejections(string wabt)
    {
        (string Name, byte[] Code, byte[] Results)[] invalid =
        [
            ("stack-underflow", [0x6A, 0x0B], []),
            ("type-mismatch", [0x42, 0, 0x41, 0, 0x6A, 0x0B], [0x7F]),
            ("extra-values", [0x41, 0, 0x0B], []),
            ("missing-result", [0x0B], [0x7F]),
            ("invalid-local", [0x20, 0, 0x1A, 0x0B], []),
            ("invalid-global", [0x23, 0, 0x1A, 0x0B], []),
            ("invalid-function", [0x10, 1, 0x0B], []),
            ("invalid-label", [0x0C, 1, 0x0B], []),
            ("unmatched-else", [0x05, 0x0B], []),
            ("duplicate-else", [0x41, 0, 0x04, 0x40, 0x05, 0x05, 0x0B, 0x0B], []),
            ("missing-block-end", [0x02, 0x40, 0x0B], []),
            ("instructions-after-end", [0x0B, 1, 0x0B], []),
            ("result-if-without-else", [0x41, 0, 0x04, 0x7F, 0x41, 1, 0x0B, 0x0B], [0x7F]),
            ("branch-result-type", [0x02, 0x7F, 0x42, 0, 0x0C, 0, 0x0B, 0x0B], [0x7F]),
            ("table-label-type", [0x02, 0x7E, 0x02, 0x7F, 0x41, 0, 0x41, 0, 0x0E, 1, 0, 1, 0x0B, 0x1A, 0x42, 0, 0x0B, 0x1A, 0x0B], []),
            ("select-type", [0x41, 0, 0x42, 0, 0x41, 0, 0x1B, 0x1A, 0x0B], []),
            ("select-ref-without-type", [0xD0, 0x70, 0xD0, 0x70, 0x41, 0, 0x1B, 0x1A, 0x0B], []),
            ("select-type-count", [0x41, 0, 0x41, 1, 0x41, 0, 0x1C, 0, 0x1A, 0x0B], []),
            ("select-void-type", [0x41, 0, 0x41, 1, 0x41, 0, 0x1C, 1, 0x40, 0x1A, 0x0B], []),
            ("ref-null-nonref-heap-type", [0xD0, 0x7F, 0x1A, 0x0B], []),
            ("nonnull-integer", [0x41, 0, 0xD1, 0x1A, 0x0B], []),
            ("memory-without-declaration", [0x41, 0, 0x28, 0, 0, 0x1A, 0x0B], []),
            ("memory-size-without-declaration", [0x3F, 0, 0x1A, 0x0B], []),
            ("table-without-declaration", [0x41, 0, 0x25, 0, 0x1A, 0x0B], []),
            ("data-drop-without-count", [0xFC, 9, 0, 0x0B], []),
            ("invalid-opcode", [0xFF, 0x0B], []),
            ("invalid-signed-leb", [0x41, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, 0x1A, 0x0B], []),
            ("invalid-unsigned-leb", [0x20, 0xFF, 0xFF, 0xFF, 0xFF, 0x1F, 0x1A, 0x0B], []),
            ("invalid-s33-leb", [0x02, 0xFF, 0xFF, 0xFF, 0xFF, 0x3F, 0x0B, 0x0B], []),
            ("unknown-block-type", [0x02, 0x7A, 0x0B, 0x0B], []),
            ("invalid-block-type-index", [0x02, 1, 0x0B, 0x0B], []),
            ("unreachable-concrete-mismatch", [0, 0x42, 0, 0x45, 0x1A, 0x0B], []),
            ("unreachable-still-checks-local", [0, 0x20, 0, 0x1A, 0x0B], []),
        ];
        foreach (var (name, code, results) in invalid)
        {
            var module = WasmFixture.Single(code, results: results);
            Check(Throws<InvalidDataException>(() => Translate(module)), "Wasm frontend rejects " + name);
            ValidateWithWabt(wabt, module, name, false);
        }
        var memory = new WasmFixture { Memory = true };
        memory.Types.Add(([], []));
        memory.Functions.Add((0, [0x41, 0, 0x28, 3, 0, 0x1A, 0x0B], null));
        Check(Throws<InvalidDataException>(() => Translate(memory.Build())), "Wasm rejects alignment larger than access width");
        ValidateWithWabt(wabt, memory.Build(), "invalid-alignment", false);
        memory.Functions[0] = (0, [0x3F, 1, 0x1A, 0x0B], null);
        Check(Throws<InvalidDataException>(() => Translate(memory.Build())), "Wasm rejects invalid memory indices");
        ValidateWithWabt(wabt, memory.Build(), "invalid-memory-index", false);
        memory.Functions[0] = (0, [0x3F, 0x80, 0, 0x1A, 0x0B], null);
        Check(Throws<InvalidDataException>(() => Translate(memory.Build())), "Wasm rejects multi-byte LEB128 single-memory immediates");
        ValidateWithWabt(wabt, memory.Build(), "overlong-memory-immediate", false);
        memory.Functions[0] = (0, [0x41, 0, 0x28, 0x40, 0, 0x1A, 0x0B], null);
        Check(Throws<InvalidDataException>(() => Translate(memory.Build())), "Wasm rejects multi-memory memarg flags in single-memory modules");
        ValidateWithWabt(wabt, memory.Build(), "invalid-memarg-flags", false);
        memory.Globals.Add((0x7F, false));
        memory.Functions[0] = (0, [0x41, 0, 0x24, 0, 0x0B], null);
        Check(Throws<InvalidDataException>(() => Translate(memory.Build())), "Wasm rejects writes to immutable globals");
        ValidateWithWabt(wabt, memory.Build(), "immutable-global", false);

        foreach (
            var (name, code) in new (string, byte[])[]
            {
                ("SIMD", [0xFD, 12, .. new byte[16], 0x1A, 0x0B]),
                ("exception-handling", [0x06, 0x40, 0x19, 0x0B, 0x0B]),
                ("atomics", [0xFE, 3, 0, 0x0B]),
                ("extension-ref-null", [0xD0, 0x69, 0x1A, 0x0B]),
            }
        )
        {
            using var source = new MemoryStream(WasmFixture.Single(code));
            using var image = WasmReader.Load(source);
            var result = new WasmFrontend(image).Translate(0);
            Check(
                result.Status == TranslationStatus.Unsupported
                    && result.Body is null
                    && result.Diagnostics.Length == 1
                    && result.Diagnostics[0].Address > uint.MaxValue
                    && result.Diagnostics[0].Message.Contains("not supported"),
                $"Wasm {name} yields an explicit source diagnostic without exposing a partial body"
            );
        }
        var padded = WasmFixture.Single([0x41, 0x81, 0x80, 0x80, 0x80, 0, 0x0B], results: [0x7F]);
        Check(Execute(Translate(padded)) == 1, "Wasm accepts valid noncanonical padded LEB128 immediates");
        ValidateWithWabt(wabt, padded, "valid-padded-leb");

        foreach (
            var (name, sections) in new (string, byte[])[]
            {
                ("non-nullary-start", [1, 5, 1, 0x60, 1, 0x7F, 0, 3, 2, 1, 0, 8, 1, 0, 10, 4, 1, 2, 0, 0x0B]),
                ("tag-with-results", [1, 5, 1, 0x60, 0, 1, 0x7F, 13, 3, 1, 0, 0]),
                ("overlong-limits-flag", [5, 5, 1, 0x81, 0, 0, 0]),
                ("empty-constant-expression", [6, 4, 1, 0x7F, 0, 0x0B]),
            }
        )
        {
            byte[] module = [0, 0x61, 0x73, 0x6D, 1, 0, 0, 0, .. sections];
            Check(Throws<InvalidDataException>(() => Translate(module)), "Wasm loader rejects " + name);
            ValidateWithWabt(wabt, module, name, false);
        }
    }
}
