using System.Collections.Immutable;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class WasmFrontendTests
{
    internal static void Run(string wabtDirectory, string binaryPath, string metadataPath, string specificationDirectory)
    {
        VerifyNumeric(wabtDirectory);
        VerifyControl(wabtDirectory);
        VerifyMemoryAndCalls(wabtDirectory);
        VerifyRejections(wabtDirectory);
        if (!string.IsNullOrEmpty(specificationDirectory))
            VerifySpecification(specificationDirectory);
        if (!string.IsNullOrEmpty(binaryPath))
            VerifySample(wabtDirectory, binaryPath, metadataPath);
    }

    private static void VerifySpecification(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order())
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var accepted = 0;
            var rejected = 0;
            foreach (var command in document.RootElement.GetProperty("commands").EnumerateArray())
            {
                var kind = command.GetProperty("type").GetString();
                if (
                    kind is not ("module" or "assert_invalid" or "assert_malformed")
                    || !command.TryGetProperty("filename", out var filename)
                    || !filename.GetString().EndsWith(".wasm", StringComparison.Ordinal)
                )
                    continue;
                var file = Path.Combine(Path.GetDirectoryName(path), filename.GetString());
                void Validate()
                {
                    using var image = WasmReader.Load(file) ?? throw new InvalidDataException("Not a WebAssembly module.");
                    var frontend = new WasmFrontend(image);
                    for (uint i = 0; i < frontend.FunctionCount; i++)
                    {
                        var result = frontend.Translate(i);
                        if (result.Status == TranslationStatus.Unsupported)
                            throw new NotSupportedException($"Specification case {file}: {result.Diagnostics[0].Message}");
                        if (result.Status == TranslationStatus.Translated)
                            ValidateGraph(result.Body);
                    }
                }
                if (kind == "module")
                {
                    Validate();
                    accepted++;
                }
                else
                {
                    var rejectedCase =
                        kind == "assert_invalid"
                            ? Throws<InvalidDataException>(Validate)
                            : Throws<InvalidDataException>(Validate) || Throws<NotSupportedException>(Validate);
                    if (!rejectedCase)
                        throw new InvalidOperationException(
                            $"Frontend accepted invalid specification module {file} at source line {command.GetProperty("line")}."
                        );
                    rejected++;
                }
            }
            Check(
                accepted + rejected > 0,
                $"Wasm specification {Path.GetFileNameWithoutExtension(path)}: {accepted} accepted modules, {rejected} rejected invalid modules"
            );
        }
    }

    private static IrMethodBody Translate(byte[] module, uint index = 0)
    {
        using var source = new MemoryStream(module);
        using var image = WasmReader.Load(source);
        var result = new WasmFrontend(image).Translate(index);
        if (result.Status != TranslationStatus.Translated)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Select(static d => d.Message)));
        ValidateGraph(result.Body);
        return result.Body;
    }

    private static void ValidateGraph(IrMethodBody body)
    {
        var blocks = body.Blocks.ToDictionary(static b => b.Id);
        var definitions = new HashSet<int>();
        foreach (var block in body.Blocks)
        {
            if (block.Terminator is null)
                throw new InvalidOperationException("Reachable block has no terminator.");
            foreach (var value in block.Parameters.Concat(block.Instructions.SelectMany(Results)))
                if (value.Id < 0 || value.Id >= body.ValueCount || !definitions.Add(value.Id))
                    throw new InvalidOperationException("IR values must have unique, valid definitions.");
            var edges = block.Terminator switch
            {
                IrBranch branch => new[] { branch.Edge },
                IrConditionalBranch branch => [branch.WhenTrue, branch.WhenFalse],
                IrSwitch branch => branch.Cases.Append(branch.Default),
                _ => [],
            };
            foreach (var edge in edges)
            {
                if (
                    !blocks.TryGetValue(edge.Target, out var target)
                    || !edge.Arguments.Select(static a => a.Type).SequenceEqual(target.Parameters.Select(static p => p.Type))
                )
                    throw new InvalidOperationException("IR edges must pass the destination block's typed parameter tuple.");
                if (edge.Arguments.Any(static a => a.Id < 0))
                    throw new InvalidOperationException("An unreachable polymorphic value escaped into reachable IR.");
            }
        }
        foreach (
            var value in body
                .Blocks.SelectMany(static b => b.Instructions)
                .SelectMany(Inputs)
                .Concat(
                    body.Blocks.SelectMany(static b =>
                        b.Terminator switch
                        {
                            IrReturn r => r.Values,
                            IrConditionalBranch branch => [branch.Condition],
                            IrSwitch s => [s.Selector],
                            _ => [],
                        }
                    )
                )
        )
            if (!definitions.Contains(value.Id))
                throw new InvalidOperationException("IR operand refers to an undefined or unreachable value.");
    }

    private static IEnumerable<IrValue> Inputs(IrInstruction instruction) =>
        instruction switch
        {
            IrNumeric n => n.Inputs,
            IrSelect s => [s.Condition, s.WhenTrue, s.WhenFalse],
            IrLocalWrite l => [l.Value],
            IrGlobalWrite g => [g.Value],
            IrLoad l => [l.Pointer],
            IrStore s => [s.Pointer, s.Value],
            IrDirectCall c => c.Arguments,
            IrIndirectCall c => c.Arguments.Append(c.Slot),
            IrStorage s => s.Arguments,
            IrIsNull n => [n.Reference],
            _ => [],
        };

    private static IEnumerable<IrValue> Results(IrInstruction instruction) =>
        instruction switch
        {
            IrConstant c => [c.Result],
            IrNumeric n => [n.Result],
            IrSelect s => [s.Result],
            IrLocalRead l => [l.Result],
            IrGlobalRead g => [g.Result],
            IrLoad l => [l.Result],
            IrDirectCall c => c.Results,
            IrIndirectCall c => c.Results,
            IrStorage s => s.Results,
            IrFunctionAddress f => [f.Result],
            IrIsNull n => [n.Result],
            _ => [],
        };

    private static IrInstruction[] Instructions(IrMethodBody body) => body.Blocks.SelectMany(static b => b.Instructions).ToArray();

    private static void ValidateWithWabt(string directory, byte[] module, string name, bool valid = true)
    {
        if (string.IsNullOrEmpty(directory))
            return;
        var output = TestEnvironment.RepositoryPath("artifacts", "wasm-frontend-tests");
        Directory.CreateDirectory(output);
        var path = Path.Combine(output, name + ".wasm");
        File.WriteAllBytes(path, module);
        // Match the frontend's single-memory feature set; multi-memory permits a LEB128 memory index.
        var result = TestEnvironment.RunProcess(Path.Combine(directory, "wasm-validate.exe"), ["--disable-multi-memory", path]);
        Check((result.ExitCode == 0) == valid, $"Wasm validation agrees with the standard validator for {name}: {result.Errors.Trim()}");
    }

    private static void VerifySample(string wabtDirectory, string binaryPath, string metadataPath)
    {
        if (!string.IsNullOrEmpty(wabtDirectory))
            TestEnvironment.RunTool(Path.Combine(wabtDirectory, "wasm-validate.exe"), [binaryPath]);
        using var image = WasmReader.Load(binaryPath);
        var frontend = new WasmFrontend(image);
        var translated = 0;
        var imported = 0;
        var unsupported = new Dictionary<string, int>();
        long instructions = 0;
        for (uint i = 0; i < frontend.FunctionCount; i++)
        {
            var result = frontend.Translate(i);
            if (result.Status == TranslationStatus.NoBody)
            {
                imported++;
                continue;
            }
            if (result.Status == TranslationStatus.Unsupported)
            {
                var reason = result.Diagnostics[0].Message;
                unsupported[reason] = unsupported.GetValueOrDefault(reason) + 1;
                continue;
            }
            ValidateGraph(result.Body);
            translated++;
            instructions += result.Body.Blocks.Sum(static b => b.Instructions.Length);
            if (i % 20000 == 0)
                Console.WriteLine($"Wasm frontend: {i}/{frontend.FunctionCount} functions validated");
        }
        Check(
            translated > 0 && translated + imported + unsupported.Values.Sum() == frontend.FunctionCount,
            $"Wasm sample: {translated} translated, {imported} imported, {unsupported.Values.Sum()} unsupported functions; {instructions} IR instructions"
        );
        foreach (var (reason, count) in unsupported)
            Console.WriteLine($"Unsupported ({count}): {reason}");
        if (string.IsNullOrEmpty(metadataPath))
            return;
        var package = Inspector.LoadFromFile(binaryPath, metadataPath).Single();
        using ((IDisposable)package.BinaryImage)
        using (package.Metadata)
        {
            var model = new TypeModel(package);
            var managed = new WasmFrontend((WasmReader)package.BinaryImage, model);
            var mapped = 0;
            var translatedMethods = 0;
            var definitionUnsupported = 0;
            var genericUnsupported = 0;
            var roles = new HashSet<WasmParameterRole>();
            var definitionSet = model.MethodsByDefinitionIndex.ToHashSet();
            var concreteMethods = model
                .MethodsByDefinitionIndex.Concat(model.GenericMethods.Values)
                .Where(static m =>
                    m.VirtualAddress is { Start: > 0 } && !m.IsAbstract && !m.ContainsGenericParameters && !m.DeclaringType.ContainsGenericParameters
                )
                .Distinct();
            foreach (var method in concreteMethods)
            {
                ImmutableArray<WasmParameterBinding> bindings;
                try
                {
                    bindings = managed.BindParameters(method);
                }
                catch (NotSupportedException ex)
                {
                    if (definitionSet.Contains(method))
                    {
                        definitionUnsupported++;
                        if (definitionUnsupported <= 20)
                            Console.WriteLine($"Unsupported definition method {method.DeclaringType.FullName}.{method.Name}: {ex.Message}");
                    }
                    else
                        genericUnsupported++;
                    continue;
                }
                if (translatedMethods < 5000)
                {
                    var result = managed.Translate(method);
                    if (result.Status != TranslationStatus.Translated || !result.Body.Function.ManagedMethods.Contains(method))
                        throw new InvalidOperationException("Wasm managed method lost its Common model identity.");
                    if (bindings.Length != result.Body.Signature.Parameters.Length)
                        throw new InvalidOperationException("Wasm ABI binding count does not match translated signature.");
                    translatedMethods++;
                }
                if (
                    !bindings
                        .Where(static b => b.Role == WasmParameterRole.Parameter)
                        .Select(static b => b.ParameterIndex)
                        .SequenceEqual(Enumerable.Range(0, method.DeclaredParameters.Count))
                )
                    throw new InvalidOperationException("Wasm ABI binding lost a managed parameter or hidden argument.");
                mapped++;
                roles.UnionWith(bindings.Select(static b => b.Role));
            }
            Check(
                mapped > 0 && definitionUnsupported == 0,
                $"Wasm managed ABI sample: {mapped} mapped methods, {definitionUnsupported} unsupported non-generic definitions, {genericUnsupported} explicit unsupported shared-generic signatures"
            );
            Check(
                roles.SetEquals(Enum.GetValues<WasmParameterRole>()),
                "Wasm sample covers this, ordinary parameters, return buffers and trailing MethodInfo arguments"
            );
        }
    }
}
