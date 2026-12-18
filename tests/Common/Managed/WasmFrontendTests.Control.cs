using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class WasmFrontendTests
{
    private static void VerifyControl(string wabt)
    {
        ExecuteProbe(wabt, "local-snapshot", [0x41, 7, 0x21, 0, 0x20, 0, 0x41, 9, 0x21, 0, 0x41, 1, 0x6A, 0x0B], 8, [1, 1, 0x7F]);
        ExecuteProbe(wabt, "zero-local", [0x20, 0, 0x0B], 0, [1, 1, 0x7F]);
        ExecuteProbe(wabt, "branch-false-preserves-stack", [0x02, 0x7F, 0x41, 42, 0x41, 0, 0x0D, 0, 0x1A, 0x41, 7, 0x0B, 0x0B], 7);
        ExecuteProbe(wabt, "branch-true-passes-result", [0x02, 0x7F, 0x41, 42, 0x41, 1, 0x0D, 0, 0x1A, 0x41, 7, 0x0B, 0x0B], 42);
        ExecuteProbe(wabt, "branch-function-label", [0x41, 7, 0x0C, 0, 0x41, 8, 0x1A, 0x0B], 7);
        ExecuteProbe(
            wabt,
            "loop-sum",
            [
                0x41,
                5,
                0x21,
                0,
                0x02,
                0x40,
                0x03,
                0x40,
                0x20,
                0,
                0x45,
                0x0D,
                1,
                0x20,
                1,
                0x20,
                0,
                0x6A,
                0x21,
                1,
                0x20,
                0,
                0x41,
                1,
                0x6B,
                0x21,
                0,
                0x0C,
                0,
                0x0B,
                0x0B,
                0x20,
                1,
                0x0B,
            ],
            15,
            [1, 2, 0x7F]
        );
        foreach (byte selector in new byte[] { 0, 1, 0x7F })
            ExecuteProbe(
                wabt,
                "switch-" + selector,
                [0x02, 0x7F, 0x02, 0x7F, 0x41, 42, 0x41, selector, 0x0E, 1, 0, 1, 0x0B, 0x41, 1, 0x6A, 0x0B, 0x0B],
                selector == 0 ? 43u : 42u
            );
        ExecuteProbe(wabt, "nested-if", [0x41, 1, 0x04, 0x7F, 0x41, 0, 0x04, 0x7F, 0x41, 3, 0x05, 0x41, 4, 0x0B, 0x05, 0x41, 5, 0x0B, 0x0B], 4);
        ExecuteProbe(wabt, "select-eager-values", [0x41, 3, 0x41, 4, 0x41, 0, 0x1B, 0x0B], 4);

        var identityIf = new WasmFixture();
        identityIf.Types.Add(([], [0x7F]));
        identityIf.Types.Add(([0x7F], [0x7F]));
        identityIf.Functions.Add((0, [0x41, 5, 0x41, 0, 0x04, 1, 0x1A, 0x41, 7, 0x0B, 0x0B], null));
        ExecuteModule(wabt, "implicit-else-identity", identityIf.Build(), 5);
        identityIf.Functions[0] = (0, [0x41, 3, 0x03, 1, 0x41, 1, 0x6B, 0x22, 0, 0x20, 0, 0x0D, 0, 0x0B, 0x0B], [1, 1, 0x7F]);
        ExecuteModule(wabt, "loop-parameter-backedge", identityIf.Build(), 0);

        var multi = new WasmFixture();
        multi.Types.Add(([], [0x7F]));
        multi.Types.Add(([0x7F, 0x7F], [0x7F, 0x7F]));
        multi.Functions.Add((0, [0x41, 3, 0x41, 4, 0x02, 1, 0x0C, 0, 0x0B, 0x6A, 0x0B], null));
        ExecuteModule(wabt, "multiple-block-results", multi.Build(), 7);
        var body = Translate(multi.Build());
        Check(body.Blocks.Any(static b => b.Parameters.Length == 2), "Wasm multi-value joins retain typed block parameter tuples");

        var dead = WasmFixture.Single([0, 0x1B, 0x1A, 0x02, 0x7E, 0, 0x0B, 0x1A, 0x0B]);
        body = Translate(dead);
        Check(
            body.Blocks.Length == 1 && body.Blocks[0].Terminator is IrTrap,
            "Wasm unreachable stack polymorphism validates without emitting reachable dummy values"
        );
        ValidateWithWabt(wabt, dead, "unreachable-polymorphism");
        var polymorphicTable = WasmFixture.Single([
            0x02,
            0x7C,
            0x02,
            0x7D,
            0,
            0x41,
            1,
            0x0E,
            2,
            0,
            1,
            1,
            0x0B,
            0x1A,
            0x44,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0x0B,
            0x1A,
            0x0B,
        ]);
        Check(
            Translate(polymorphicTable).Blocks.Length == 1,
            "Wasm unreachable br_table checks each label against the polymorphic stack without imposing identical concrete types"
        );
        ValidateWithWabt(wabt, polymorphicTable, "unreachable-br-table-types");
    }

    private static void ExecuteProbe(string wabt, string name, byte[] code, uint expected, byte[] locals = null) =>
        ExecuteModule(wabt, name, WasmFixture.Single(code, results: [0x7F], locals: locals), expected);

    private static void ExecuteModule(string wabt, string name, byte[] module, uint expected)
    {
        var result = Execute(Translate(module));
        Check(result == expected, $"Wasm IR execution preserves {name}: {result}");
        if (string.IsNullOrEmpty(wabt))
            return;
        ValidateWithWabt(wabt, module, name);
        var path = TestEnvironment.RepositoryPath("artifacts", "wasm-frontend-tests", name + ".wasm");
        var executed = TestEnvironment.RunProcess(Path.Combine(wabt, "wasm-interp.exe"), [path, "--run-all-exports"]);
        Check(
            executed.ExitCode == 0 && executed.Output.Contains("f0() => i32:" + expected),
            $"Wasm IR agrees with the standard interpreter for {name}: {executed.Output.Trim()} {executed.Errors.Trim()}"
        );
    }

    // An evaluator for the pure scalar/control-flow test subset. It executes the emitted graph,
    // including simultaneous edge arguments, rather than examining the translator's stack state.
    private static ulong Execute(IrMethodBody body)
    {
        var values = new ulong[body.ValueCount];
        var locals = new Dictionary<uint, ulong>();
        var blocks = body.Blocks.ToDictionary(static b => b.Id);
        var current = blocks[0];
        for (var steps = 0; steps < 10000; steps++)
        {
            foreach (var instruction in current.Instructions)
            {
                switch (instruction)
                {
                    case IrConstant c:
                        values[c.Result.Id] = c.Bits;
                        break;
                    case IrLocalRead l:
                        values[l.Result.Id] = locals.GetValueOrDefault(l.Index);
                        break;
                    case IrLocalWrite l:
                        locals[l.Index] = values[l.Value.Id];
                        break;
                    case IrSelect s:
                        values[s.Result.Id] = values[(values[s.Condition.Id] != 0 ? s.WhenTrue : s.WhenFalse).Id];
                        break;
                    case IrNumeric n:
                        var a = (uint)values[n.Inputs[0].Id];
                        var b = n.Inputs.Length > 1 ? (uint)values[n.Inputs[1].Id] : 0;
                        values[n.Result.Id] = n.Operation switch
                        {
                            IrNumericOperation.Add => unchecked(a + b),
                            IrNumericOperation.Subtract => unchecked(a - b),
                            IrNumericOperation.Multiply => unchecked(a * b),
                            IrNumericOperation.EqualZero => a == 0 ? 1u : 0u,
                            IrNumericOperation.DivideUnsigned => a / b,
                            IrNumericOperation.ShiftRightUnsigned => a >> (int)b,
                            IrNumericOperation.ShiftRightSigned => unchecked((uint)((int)a >> (int)b)),
                            IrNumericOperation.RemainderSigned => unchecked((uint)((long)(int)a % (int)b)),
                            IrNumericOperation.SignExtend8 => unchecked((uint)(sbyte)a),
                            IrNumericOperation.Reinterpret => a,
                            _ => throw new InvalidOperationException("Test evaluator does not implement " + n.Operation),
                        };
                        break;
                    default:
                        throw new InvalidOperationException("Unexpected test instruction: " + instruction);
                }
            }
            if (current.Terminator is IrReturn returned)
                return values[returned.Values.Single().Id];
            var edge = current.Terminator switch
            {
                IrBranch b => b.Edge,
                IrConditionalBranch b => values[b.Condition.Id] != 0 ? b.WhenTrue : b.WhenFalse,
                IrSwitch s => values[s.Selector.Id] < (ulong)s.Cases.Length ? s.Cases[(int)values[s.Selector.Id]] : s.Default,
                _ => throw new InvalidOperationException("Test function trapped or has an invalid terminator."),
            };
            var arguments = edge.Arguments.Select(v => values[v.Id]).ToArray();
            current = blocks[edge.Target];
            for (var i = 0; i < arguments.Length; i++)
                values[current.Parameters[i].Id] = arguments[i];
        }
        throw new InvalidOperationException("Test IR did not terminate within 10000 blocks.");
    }
}
