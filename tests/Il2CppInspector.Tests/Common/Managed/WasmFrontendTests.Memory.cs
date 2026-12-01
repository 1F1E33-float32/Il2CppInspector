using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class WasmFrontendTests
{
    private static void VerifyMemoryAndCalls(string wabt)
    {
        var tables = new WasmFixture { Tables = { (0x70, 1), (0x6F, 2), (0x70, 1) } };
        tables.Types.Add(([], []));
        tables.Functions.Add(
            (
                0,
                [
                    0x41,
                    0,
                    0xD0,
                    0x6F,
                    0x26,
                    1,
                    0x41,
                    0,
                    0x25,
                    1,
                    0xD1,
                    0x1A,
                    0xD0,
                    0x6F,
                    0x41,
                    1,
                    0xFC,
                    15,
                    1,
                    0x1A,
                    0x41,
                    0,
                    0xD0,
                    0x6F,
                    0x41,
                    1,
                    0xFC,
                    17,
                    1,
                    0x41,
                    0,
                    0x41,
                    0,
                    0x41,
                    0,
                    0xFC,
                    14,
                    2,
                    0,
                    0x41,
                    0,
                    0x11,
                    0,
                    2,
                    0x0B,
                ],
                null
            )
        );
        var tableInstructions = Instructions(Translate(tables.Build()));
        Check(
            tableInstructions.OfType<IrStorage>().First(static s => s.Operation == IrStorageOperation.TableGet).Results[0].Type
                == IrType.ExternalReference
                && tableInstructions.OfType<IrIndirectCall>().Single().TableIndex == 2,
            "Wasm table operations preserve externref types and indirect calls preserve non-primary table indices"
        );
        ValidateWithWabt(wabt, tables.Build(), "multiple-table-types");
        tables.Functions[0] = (0, [0x41, 0, 0x11, 0, 1, 0x0B], null);
        Check(Throws<InvalidDataException>(() => Translate(tables.Build())), "Wasm call_indirect rejects externref tables");
        ValidateWithWabt(wabt, tables.Build(), "indirect-externref", false);
        tables.Functions[0] = (0, [0x41, 0, 0x41, 0, 0x41, 0, 0xFC, 14, 0, 1, 0x0B], null);
        Check(Throws<InvalidDataException>(() => Translate(tables.Build())), "Wasm table.copy rejects different reference types");
        ValidateWithWabt(wabt, tables.Build(), "table-copy-type-mismatch", false);
        var memory = new WasmFixture
        {
            Memory = true,
            DataSegment = true,
            Tables = { (0x70, 2) },
            Elements = [0],
        };
        memory.Types.Add(([], []));
        memory.Functions.Add(
            (
                0,
                [
                    0x41,
                    0,
                    0x2C,
                    0,
                    0,
                    0x1A,
                    0x41,
                    0,
                    0x2D,
                    0,
                    0,
                    0x1A,
                    0x41,
                    0,
                    0x42,
                    0x7F,
                    0x3E,
                    1,
                    4,
                    0x41,
                    0,
                    0x41,
                    4,
                    0x41,
                    8,
                    0xFC,
                    10,
                    0,
                    0,
                    0x41,
                    0,
                    0x41,
                    1,
                    0x41,
                    8,
                    0xFC,
                    11,
                    0,
                    0x3F,
                    0,
                    0x1A,
                    0x41,
                    1,
                    0x40,
                    0,
                    0x1A,
                    0x41,
                    0,
                    0x41,
                    0,
                    0x41,
                    0,
                    0xFC,
                    8,
                    0,
                    0,
                    0xFC,
                    9,
                    0,
                    0x41,
                    0,
                    0x25,
                    0,
                    0xD1,
                    0x1A,
                    0x41,
                    0,
                    0xD0,
                    0x70,
                    0x26,
                    0,
                    0xD2,
                    0,
                    0x41,
                    1,
                    0xFC,
                    15,
                    0,
                    0x1A,
                    0xFC,
                    16,
                    0,
                    0x1A,
                    0x41,
                    0,
                    0xD0,
                    0x70,
                    0x41,
                    1,
                    0xFC,
                    17,
                    0,
                    0x41,
                    0,
                    0x41,
                    0,
                    0x41,
                    0,
                    0xFC,
                    12,
                    0,
                    0,
                    0xFC,
                    13,
                    0,
                    0x41,
                    0,
                    0x41,
                    1,
                    0x41,
                    1,
                    0xFC,
                    14,
                    0,
                    0,
                    0xD0,
                    0x70,
                    0xD2,
                    0,
                    0x41,
                    0,
                    0x1C,
                    1,
                    0x70,
                    0x1A,
                    0x0B,
                ],
                null
            )
        );
        var body = Translate(memory.Build());
        var loads = Instructions(body).OfType<IrLoad>().ToArray();
        Check(
            loads.Length == 2 && loads[0].Access is { Width: 1, SignExtend: true } && loads[1].Access is { Width: 1, SignExtend: false },
            "Wasm signed and unsigned byte loads preserve extension semantics"
        );
        var store = Instructions(body).OfType<IrStore>().Single();
        Check(
            store.Access is { Width: 4, Offset: 4, AlignmentLog2: 1 } && store.Value.Type == IrType.Int64,
            "Wasm truncating stores retain value width, access width, offset and alignment hint"
        );
        var storage = Instructions(body).OfType<IrStorage>().ToArray();
        Check(
            storage.Select(static s => s.Operation).Distinct().Count() == 14,
            "Wasm bulk-memory and table operations retain all storage effects, segment identities and growth results"
        );
        Check(Instructions(body).OfType<IrSelect>().Single().Result.Type == IrType.FunctionReference, "Wasm typed select preserves reference type");
        ValidateWithWabt(wabt, memory.Build(), "memory-and-table-operations");

        var calls = new WasmFixture { Tables = { (0x70, 2) }, Elements = [1, 2] };
        calls.Types.Add(([0x7F, 0x7E], [0x7E, 0x7F]));
        calls.Types.Add(([], [0x7E, 0x7F]));
        calls.Imports.Add(0);
        calls.Functions.Add((0, [0x20, 1, 0x20, 0, 0x0B], null));
        calls.Functions.Add(
            (1, [0x41, 3, 0x42, 4, 0x10, 0, 0x1A, 0x1A, 0x41, 5, 0x42, 6, 0x10, 1, 0x1A, 0x1A, 0x41, 7, 0x42, 8, 0x41, 0, 0x11, 0, 0, 0x0B], null)
        );
        body = Translate(calls.Build(), 2);
        var direct = Instructions(body).OfType<IrDirectCall>().ToArray();
        Check(
            direct[0].Target is { Identity: 0, CodeAddress: null, ImportModule: "env", ImportName: "imported" }
                && direct[1].Target.Identity == 1
                && direct[1].Target.CodeAddress > uint.MaxValue
                && direct[0].Arguments.Select(static v => v.Type).SequenceEqual(new[] { IrType.Int32, IrType.Int64 })
                && direct[0].Results.Select(static v => v.Type).SequenceEqual(new[] { IrType.Int64, IrType.Int32 }),
            "Wasm direct calls preserve imports, function identities, argument order and multiple result types"
        );
        var indirect = Instructions(body).OfType<IrIndirectCall>().Single();
        Check(
            indirect.TableIndex == 0
                && indirect.Slot.Type == IrType.Int32
                && indirect.Signature.Parameters.SequenceEqual(direct[0].Signature.Parameters),
            "Wasm indirect calls retain table slots and runtime signature checks even for a constant slot"
        );
        ValidateWithWabt(wabt, calls.Build(), "calls-with-multiple-results");
        calls.Functions[1] = (1, [0x41, 1, 0x42, 2, 0x12, 1, 0x0B], null);
        Check(
            Instructions(Translate(calls.Build(), 2)).OfType<IrDirectCall>().Single().IsTailCall,
            "Wasm direct tail calls retain the tail-call requirement"
        );
        ValidateWithWabt(wabt, calls.Build(), "tail-call");
        calls.Functions[1] = (1, [0x41, 1, 0x42, 2, 0x41, 0, 0x13, 0, 0, 0x0B], null);
        Check(
            Instructions(Translate(calls.Build(), 2)).OfType<IrIndirectCall>().Single().IsTailCall,
            "Wasm indirect tail calls preserve slot and signature semantics"
        );
        ValidateWithWabt(wabt, calls.Build(), "indirect-tail-call");

        var global = new WasmFixture();
        global.Types.Add(([], [0x7F]));
        global.Globals.Add((0x7F, true));
        global.Functions.Add((0, [0x23, 0, 0x41, 1, 0x24, 0, 0x0B], [1, 3, 0x7E]));
        body = Translate(global.Build());
        Check(
            Instructions(body)[0] is IrGlobalRead
                && Instructions(body)[2] is IrGlobalWrite
                && body.Locals.Single() is { Count: 3, Type: IrType.Int64, IsParameter: false },
            "Wasm global reads snapshot values and retain mutable writes while grouped locals retain zero-initialized types"
        );
        ValidateWithWabt(wabt, global.Build(), "global-effects");

        using var source = new MemoryStream(calls.Build());
        using var image = WasmReader.Load(source);
        var frontend = new WasmFrontend(image);
        image.Position = 7;
        Check(
            frontend.Translate(0).Status == TranslationStatus.NoBody,
            "Wasm imported functions report no body instead of successful empty recovery"
        );
        var translations = Enumerable.Range(0, 8).AsParallel().Select(_ => frontend.Translate(2)).ToArray();
        Check(
            translations.All(static r => r.Status == TranslationStatus.Translated) && image.Position == 7,
            "Concurrent Wasm translations preserve the borrowed image cursor"
        );
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Check(
            Throws<OperationCanceledException>(() => frontend.Translate(2, cancelled.Token)),
            "Wasm cancellation propagates rather than becoming an unsupported method"
        );
    }
}
