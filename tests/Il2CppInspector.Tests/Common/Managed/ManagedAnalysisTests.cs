using System.Buffers.Binary;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedAnalysisTests
{
    internal static void Run(string binaryPath, string metadataPath, string specificationDirectory)
    {
        VerifyControlFlowAndDominance();
        VerifyVerifierRejections();
        VerifySsaPromotionAndLowering();
        VerifyDataFlowAndSimplification();
        VerifySelectedAddressEffects();
        VerifyDominatedConditions();
        VerifySpecializedParameters();
        VerifyPackedWordProjections();
        if (!string.IsNullOrEmpty(specificationDirectory))
            VerifySpecification(specificationDirectory);
        if (!string.IsNullOrEmpty(binaryPath))
            VerifySample(binaryPath, metadataPath);
    }

    private static void VerifySpecializedParameters()
    {
        var flag = new IrValue(0, IrType.Int32);
        var value = new IrValue(1, IrType.Int32);
        var one = new IrValue(2, IrType.Int32);
        var sum = new IrValue(3, IrType.Int32);
        var joined = new IrValue(4, IrType.Int32);
        var body = new IrMethodBody(
            DummyTarget(91),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [flag, value], [new IrGlobalWrite(1, 0, value)], new IrConditionalBranch(2, flag, new(1, []), new(2, []))),
                new(1, [], [new IrGlobalWrite(3, 1, value)], new IrTrap(4)),
                new(2, [], [new IrConstant(5, one, 1), new IrNumeric(6, IrNumericOperation.Add, [value, one], sum)], new IrBranch(7, new(3, [sum]))),
                new(3, [joined], [new IrGlobalWrite(8, 1, joined)], new IrReturn(9, [joined])),
            ],
            5
        );
        foreach (var selected in new ulong[] { 0, 1, uint.MaxValue })
        {
            var specialized = MethodAnalysis.SpecializeParameters(body, [selected, null]);
            Check(
                specialized.Signature == body.Signature
                    && specialized.Blocks[0].Parameters.SequenceEqual(body.Blocks[0].Parameters)
                    && !specialized.Blocks.Any(static b => b.Terminator is IrConditionalBranch)
                    && specialized.Blocks.Any(static b => b.Terminator is IrTrap) == (selected != 0)
                    && new ulong[] { 0, 17, int.MaxValue, uint.MaxValue }.All(input =>
                        ExecutionEquals(
                            Evaluate(body, [selected, input], initialGlobals: [10, 20]),
                            Evaluate(specialized, [selected, input], initialGlobals: [10, 20])
                        )
                    ),
                "Call-site specialization preserves the ABI, selected traps, arithmetic and ordered effects for zero and nonzero arguments"
            );
        }
        var unknown = MethodAnalysis.SpecializeParameters(body, [null, 17]);
        Check(
            unknown.Blocks.Any(static b => b.Terminator is IrConditionalBranch)
                && unknown.Blocks.Any(static b => b.Terminator is IrTrap)
                && new ulong[] { 0, 1 }.All(input =>
                    ExecutionEquals(Evaluate(body, [input, 17], initialGlobals: [10, 20]), Evaluate(unknown, [input, 17], initialGlobals: [10, 20]))
                ),
            "Specializing another argument retains both paths and their effects when the branch condition remains unknown"
        );
    }

    private static void VerifyDominatedConditions()
    {
        var condition = new IrValue(0, IrType.Int32);
        var stored = new IrValue(1, IrType.Int32);
        var body = new IrMethodBody(
            DummyTarget(90),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [condition], [new IrConstant(1, stored, 42)], new IrConditionalBranch(2, condition, new(1, []), new(3, []))),
                new(1, [], [new IrGlobalWrite(3, 7, stored)], new IrConditionalBranch(4, condition, new(2, []), new(4, []))),
                new(2, [], [], new IrReturn(5, [stored])),
                new(3, [], [], new IrReturn(6, [condition])),
                new(4, [], [], new IrTrap(7)),
            ],
            2
        );
        var recovered = CfgSimplifier.Simplify(body);
        var bypass = body with { Blocks = body.Blocks.SetItem(3, new(3, [], [], new IrBranch(6, new(1, [])))) };
        Check(
            !recovered.Blocks.Any(static b => b.Terminator is IrTrap)
                && recovered.Blocks.SelectMany(static b => b.Instructions).OfType<IrGlobalWrite>().Count() == 1
                && CfgSimplifier.Simplify(bypass).Blocks.Any(static b => b.Terminator is IrTrap),
            "Dominated repeated conditions eliminate impossible exits while preserving side effects and rejecting bypass paths"
        );
        var different = new IrValue(2, IrType.Int32);
        var same = new IrValue(3, IrType.Int32);
        var comparisonBody = body with
        {
            Signature = new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            Blocks =
            [
                new(
                    0,
                    [condition, stored],
                    [new IrNumeric(1, IrNumericOperation.NotEqual, [condition, stored], different)],
                    new IrConditionalBranch(2, different, new(1, []), new(2, []))
                ),
                new(
                    1,
                    [],
                    [new IrNumeric(3, IrNumericOperation.Equal, [stored, condition], same), new IrGlobalWrite(3, 0, same)],
                    new IrBranch(4, new(2, []))
                ),
                new(
                    2,
                    [],
                    [new IrNumeric(5, IrNumericOperation.Equal, [stored, condition], new(4, IrType.Int32))],
                    new IrReturn(6, [new(4, IrType.Int32)])
                ),
            ],
            ValueCount = 5,
        };
        var simplified = MethodAnalysis.Simplify(comparisonBody);
        var written = simplified.Body.Blocks.SelectMany(static b => b.Instructions).OfType<IrGlobalWrite>().Single();
        Check(
            simplified.Constants.TryGetConstant(written.Value) == 0
                && ExecutionEquals(Evaluate(comparisonBody, [1, 1], initialGlobals: [42]), Evaluate(simplified.Body, [1, 1], initialGlobals: [42]))
                && ExecutionEquals(Evaluate(comparisonBody, [1, 2], initialGlobals: [42]), Evaluate(simplified.Body, [1, 2], initialGlobals: [42])),
            "Reversed equality folds on the proven edge and remains data-dependent after the branches rejoin"
        );
    }

    private static void VerifySelectedAddressEffects()
    {
        var condition = new IrValue(0, IrType.Int32);
        var good = new IrValue(1, IrType.Int32);
        var bad = new IrValue(2, IrType.Int32);
        var selected = new IrValue(3, IrType.Int32);
        var value = new IrValue(4, IrType.Int32);
        var loaded = new IrValue(5, IrType.Int32);
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [condition],
                    [
                        new IrConstant(1, good, 8),
                        new IrConstant(2, bad, 4096),
                        new IrSelect(3, condition, good, bad, selected),
                        new IrConstant(4, value, 37),
                        new IrStore(5, new(0, 0, 2, 4, false), good, value),
                        new IrLoad(6, new(0, 0, 2, 4, false), selected, loaded),
                    ],
                    new IrReturn(7, [loaded])
                ),
            ],
            6
        );
        var rewritten = MemoryAccessNormalizer.SplitSelectedAddresses(body, [.. Enumerable.Repeat(ManagedValueType.Scalar(), 6)]);
        IrVerifier.Verify(rewritten, IrVerificationMode.Ssa);
        foreach (var input in new ulong[] { 0, 1 })
        {
            Check(
                ExecutionEquals(Evaluate(body, [input]), Evaluate(rewritten, [input])),
                $"Selected-address normalization preserves preceding stores and only traps on the chosen invalid pointer ({input})"
            );
        }
    }

    private static IrMethodBody TranslateModule(byte[] module, uint functionIndex = 0)
    {
        using var stream = new MemoryStream(module);
        using var image = WasmReader.Load(stream);
        var result = new WasmFrontend(image).Translate(functionIndex);
        if (result.Status != TranslationStatus.Translated)
            throw new InvalidOperationException($"Expected Translated status, got {result.Status}.");
        IrVerifier.Verify(result.Body);
        return result.Body;
    }

    private static void VerifyPipelineEquivalence(
        string name,
        IrMethodBody rawBody,
        ulong[] arguments,
        byte[] initialMemory = null,
        ulong[] initialGlobals = null
    )
    {
        IrVerifier.Verify(rawBody);
        var rawExec = Evaluate(rawBody, arguments, initialMemory, initialGlobals);

        var ssa = MethodAnalysis.BuildSsa(rawBody);
        var ssaExec = Evaluate(ssa.Body, arguments, initialMemory, initialGlobals);

        var simplified = MethodAnalysis.Simplify(rawBody);
        var simplifiedExec = Evaluate(simplified.Body, arguments, initialMemory, initialGlobals);

        var lowered = MethodAnalysis.LowerSsa(simplified.Body);
        var loweredExec = Evaluate(lowered, arguments, initialMemory, initialGlobals);

        var repromoted = MethodAnalysis.Simplify(lowered);
        var repromotedExec = Evaluate(repromoted.Body, arguments, initialMemory, initialGlobals);

        Check(
            ExecutionEquals(rawExec, ssaExec)
                && ExecutionEquals(rawExec, simplifiedExec)
                && ExecutionEquals(rawExec, loweredExec)
                && ExecutionEquals(rawExec, repromotedExec),
            $"Analysis pipeline preserves execution, memory, globals and traps across raw/SSA/simplified/lowered IR for {name}"
        );
    }

    private sealed record ExecutionOutcome(bool Trapped, ulong[] Results, byte[] Memory, ulong[] Globals);

    private static bool ExecutionEquals(ExecutionOutcome expected, ExecutionOutcome actual)
    {
        if (expected.Trapped != actual.Trapped)
            return false;
        if (expected.Trapped)
            return expected.Memory.AsSpan().SequenceEqual(actual.Memory) && expected.Globals.AsSpan().SequenceEqual(actual.Globals);
        return expected.Results.AsSpan().SequenceEqual(actual.Results)
            && expected.Memory.AsSpan().SequenceEqual(actual.Memory)
            && expected.Globals.AsSpan().SequenceEqual(actual.Globals);
    }

    // Executes raw, SSA or lowered IrMethodBody instances to check semantic equivalence across every stage.
    private static ExecutionOutcome Evaluate(IrMethodBody body, ulong[] arguments, byte[] initialMemory = null, ulong[] initialGlobals = null)
    {
        if (arguments.Length != body.Signature.Parameters.Length)
            throw new ArgumentException("Argument count does not match function signature.");

        var values = new ulong[body.ValueCount];
        var locals = new Dictionary<uint, ulong>();
        var memory = initialMemory is null ? new byte[256] : (byte[])initialMemory.Clone();
        var globals = initialGlobals is null ? [] : (ulong[])initialGlobals.Clone();
        var blocks = body.Blocks.ToDictionary(static b => b.Id);

        for (var i = 0; i < arguments.Length; i++)
            locals[(uint)i] = IrSemantics.MaskBits(arguments[i], body.Signature.Parameters[i]);

        var current = body.Blocks[0];
        if (!current.Parameters.IsEmpty)
        {
            for (var i = 0; i < current.Parameters.Length; i++)
                values[current.Parameters[i].Id] = IrSemantics.MaskBits(arguments[i], current.Parameters[i].Type);
        }

        Span<ulong> numericBuffer = stackalloc ulong[2];
        for (var step = 0; step < 20000; step++)
        {
            foreach (var instruction in current.Instructions)
            {
                switch (instruction)
                {
                    case IrConstant c:
                        values[c.Result.Id] = IrSemantics.MaskBits(c.Bits, c.Result.Type);
                        break;

                    case IrLocalRead r:
                        values[r.Result.Id] = locals.GetValueOrDefault(r.Index);
                        break;

                    case IrLocalWrite w:
                        locals[w.Index] = values[w.Value.Id];
                        break;

                    case IrGlobalRead g:
                        values[g.Result.Id] = globals[g.Index];
                        break;

                    case IrGlobalWrite g:
                        globals[g.Index] = values[g.Value.Id];
                        break;

                    case IrSelect s:
                        values[s.Result.Id] = values[((uint)values[s.Condition.Id] != 0 ? s.WhenTrue : s.WhenFalse).Id];
                        break;

                    case IrFunctionAddress f:
                        values[f.Result.Id] = f.Target.Identity + 1;
                        break;

                    case IrIsNull n:
                        values[n.Result.Id] = values[n.Reference.Id] == 0 ? 1UL : 0UL;
                        break;

                    case IrNumeric n:
                        var inputs = numericBuffer[..n.Inputs.Length];
                        for (var i = 0; i < n.Inputs.Length; i++)
                            inputs[i] = values[n.Inputs[i].Id];
                        var evaluated = ConstantEvaluator.TryEvaluateNumeric(n.Operation, n.Inputs[0].Type, n.Result.Type, inputs);
                        if (!evaluated.HasValue)
                            return new(true, [], memory, globals);
                        values[n.Result.Id] = evaluated.Value;
                        break;

                    case IrLoad load:
                        var loadAddr = (ulong)(uint)values[load.Pointer.Id] + load.Access.Offset;
                        if (loadAddr + (uint)load.Access.Width > (ulong)memory.Length)
                            return new(true, [], memory, globals);
                        var loadSpan = memory.AsSpan((int)loadAddr, load.Access.Width);
                        values[load.Result.Id] = (load.Access.Width, load.Access.SignExtend, load.Result.Type) switch
                        {
                            (1, false, _) => loadSpan[0],
                            (1, true, IrType.Int32) => unchecked((uint)(sbyte)loadSpan[0]),
                            (1, true, IrType.Int64) => unchecked((ulong)(long)(sbyte)loadSpan[0]),
                            (2, false, _) => BinaryPrimitives.ReadUInt16LittleEndian(loadSpan),
                            (2, true, IrType.Int32) => unchecked((uint)BinaryPrimitives.ReadInt16LittleEndian(loadSpan)),
                            (2, true, IrType.Int64) => unchecked((ulong)(long)BinaryPrimitives.ReadInt16LittleEndian(loadSpan)),
                            (4, false, _) => BinaryPrimitives.ReadUInt32LittleEndian(loadSpan),
                            (4, true, IrType.Int64) => unchecked((ulong)(long)BinaryPrimitives.ReadInt32LittleEndian(loadSpan)),
                            (8, false, _) => BinaryPrimitives.ReadUInt64LittleEndian(loadSpan),
                            _ => throw new InvalidOperationException("Unsupported load width."),
                        };
                        break;

                    case IrStore store:
                        var storeAddr = (ulong)(uint)values[store.Pointer.Id] + store.Access.Offset;
                        if (storeAddr + (uint)store.Access.Width > (ulong)memory.Length)
                            return new(true, [], memory, globals);
                        var storeSpan = memory.AsSpan((int)storeAddr, store.Access.Width);
                        var raw = values[store.Value.Id];
                        switch (store.Access.Width)
                        {
                            case 1:
                                storeSpan[0] = (byte)raw;
                                break;
                            case 2:
                                BinaryPrimitives.WriteUInt16LittleEndian(storeSpan, (ushort)raw);
                                break;
                            case 4:
                                BinaryPrimitives.WriteUInt32LittleEndian(storeSpan, (uint)raw);
                                break;
                            case 8:
                                BinaryPrimitives.WriteUInt64LittleEndian(storeSpan, raw);
                                break;
                        }
                        break;

                    default:
                        throw new InvalidOperationException($"Test evaluator encountered unsupported instruction {instruction.GetType().Name}.");
                }
            }

            switch (current.Terminator)
            {
                case IrReturn ret:
                    return new(false, [.. ret.Values.Select(v => values[v.Id])], memory, globals);
                case IrTrap:
                    return new(true, [], memory, globals);
                default:
                    var chosen = current.Terminator switch
                    {
                        IrBranch b => b.Edge,
                        IrConditionalBranch b => (uint)values[b.Condition.Id] != 0 ? b.WhenTrue : b.WhenFalse,
                        IrSwitch s => (uint)values[s.Selector.Id] < (uint)s.Cases.Length ? s.Cases[(int)(uint)values[s.Selector.Id]] : s.Default,
                        _ => throw new InvalidOperationException("Unknown terminator."),
                    };
                    var evaluatedArgs = chosen.Arguments.IsEmpty ? [] : chosen.Arguments.Select(v => values[v.Id]).ToArray();
                    current = blocks[chosen.Target];
                    for (var i = 0; i < evaluatedArgs.Length; i++)
                        values[current.Parameters[i].Id] = evaluatedArgs[i];
                    break;
            }
        }

        throw new InvalidOperationException("Test IR evaluation exceeded step limit.");
    }

    private static IrFunctionTarget DummyTarget(ulong identity = 0) => new(identity, 0x8000_0000_0000_0100UL + identity, null, null, []);

    private static void VerifySpecification(string directory)
    {
        var totalFunctions = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order())
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var command in document.RootElement.GetProperty("commands").EnumerateArray())
            {
                if (
                    command.GetProperty("type").GetString() != "module"
                    || !command.TryGetProperty("filename", out var filename)
                    || !filename.GetString().EndsWith(".wasm", StringComparison.Ordinal)
                )
                    continue;

                var file = Path.Combine(Path.GetDirectoryName(path), filename.GetString());
                using var image = WasmReader.Load(file);
                var frontend = new WasmFrontend(image);
                for (uint i = 0; i < frontend.FunctionCount; i++)
                {
                    var result = frontend.Translate(i);
                    if (result.Status != TranslationStatus.Translated)
                        continue;
                    var simplified = MethodAnalysis.Simplify(result.Body);
                    var lowered = MethodAnalysis.LowerSsa(simplified.Body);
                    IrVerifier.Verify(lowered, IrVerificationMode.Lowered);
                    totalFunctions++;
                }
            }
        }
        Check(
            totalFunctions > 0,
            $"Wasm specification analysis validated SSA construction, simplification and SSA lowering on {totalFunctions} module functions"
        );
    }

    private static void VerifySample(string binaryPath, string metadataPath)
    {
        using var image = WasmReader.Load(binaryPath);
        var frontend = new WasmFrontend(image);
        var analyzed = 0;
        long beforeInstructions = 0;
        long afterInstructions = 0;
        var step = Math.Max(1, frontend.FunctionCount / 5000);

        for (var i = 0; i < frontend.FunctionCount; i += step)
        {
            var result = frontend.Translate((uint)i);
            if (result.Status != TranslationStatus.Translated)
                continue;
            beforeInstructions += result.Body.Blocks.Sum(static b => b.Instructions.Length);
            var simplified = MethodAnalysis.Simplify(result.Body);
            afterInstructions += simplified.Body.Blocks.Sum(static b => b.Instructions.Length);
            var lowered = MethodAnalysis.LowerSsa(simplified.Body);
            IrVerifier.Verify(lowered, IrVerificationMode.Lowered);
            analyzed++;
        }

        Check(
            analyzed > 0 && afterInstructions < beforeInstructions,
            $"Wasm sample analysis validated {analyzed} sampled functions ({beforeInstructions} raw -> {afterInstructions} simplified SSA instructions) and lowered all without live-read clobbers"
        );

        if (string.IsNullOrEmpty(metadataPath))
            return;

        var package = Il2CppInspector.LoadFromFile(binaryPath, metadataPath).Single();
        using ((IDisposable)package.BinaryImage)
        using (package.Metadata)
        {
            var model = new TypeModel(package);
            var managed = new WasmFrontend((WasmReader)package.BinaryImage, model);
            var verifiedManaged = 0;
            var resolvedAddresses = 0;
            foreach (var method in model.MethodsByDefinitionIndex)
            {
                if (
                    method.VirtualAddress is not { Start: > 0 }
                    || method.IsAbstract
                    || method.ContainsGenericParameters
                    || method.DeclaringType.ContainsGenericParameters
                )
                    continue;
                var bindings = managed.BindParameters(method);

                var translated = managed.Translate(method);
                if (translated.Status != TranslationStatus.Translated)
                    continue;

                var analysis = MethodAnalysis.Simplify(translated.Body);
                if (analysis.ControlFlow.EntryBlock.Parameters.Length != bindings.Length)
                    throw new InvalidOperationException("SSA entry block parameter count diverged from Wasm ABI bindings.");

                foreach (var block in analysis.Body.Blocks)
                {
                    foreach (var load in block.Instructions.OfType<IrLoad>())
                    {
                        var decomposed = analysis.DecomposeMemoryAccess(load.Access, load.Pointer);
                        if (decomposed.IsConstant || decomposed.Offset != 0 || decomposed.Scale != 0)
                            resolvedAddresses++;
                    }
                }

                var lowered = MethodAnalysis.LowerSsa(analysis.Body);
                var paramSlots = lowered.Locals.Where(static g => g.IsParameter).Sum(static g => (int)g.Count);
                if (paramSlots != bindings.Length)
                    throw new InvalidOperationException("Lowered IR parameter local group count diverged from Wasm ABI bindings.");

                if (++verifiedManaged >= 2000)
                    break;
            }

            Check(
                verifiedManaged == 2000 && resolvedAddresses > 0,
                $"Wasm managed method analysis verified {verifiedManaged} ABI-bound methods and decomposed {resolvedAddresses} memory addresses"
            );
        }
    }
}
