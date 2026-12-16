namespace Il2CppInspector.Tests.Common.Outputs;

internal static class PythonScriptTests
{
    private static readonly string[] Basenames = ["il2cpp", "custom"];

    internal static void Run(AppModel model)
    {
        var directory = TestEnvironment.RepositoryPath("artifacts", "python-script-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var metadata = Path.Combine(directory, "existing.json");
            File.WriteAllText(metadata, "{}");
            var unrelatedCheckpoint = Path.Combine(directory, "other_t.progress.json");
            const string checkpointData = "{\"stage\":3,\"index\":2}";
            File.WriteAllText(unrelatedCheckpoint, checkpointData);
            var generator = new PythonScript(model);
            foreach (var basename in Basenames)
            {
                var script = Path.Combine(directory, basename + ".py");
                var terminal = Path.Combine(directory, basename + "_t.py");
                var checkpoint = Path.ChangeExtension(terminal, ".progress.json");
                File.WriteAllText(checkpoint, checkpointData);
                generator.WriteScriptToFile(script, "IDA", existingJsonMetadataFile: metadata, includeTypeHeader: false);
                var terminalScript = File.ReadAllText(terminal);
                Check(
                    terminalScript.Contains("def run_analysis(")
                        && !terminalScript.Contains("from ida_tqdm import")
                        && !File.Exists(Path.Combine(directory, "ida_tqdm.py")),
                    $"{basename}_t.py includes auto-analysis without a companion Python module"
                );
                Check(
                    File.Exists(script) && File.Exists(terminal) && !File.Exists(checkpoint),
                    $"IDA script generation removes the previous {basename}_t.progress.json checkpoint"
                );
                generator.WriteScriptToFile(script, "IDA", existingJsonMetadataFile: metadata, includeTypeHeader: false);
                Check(!File.Exists(checkpoint), $"IDA script generation succeeds without a {basename}_t.progress.json checkpoint");
            }
            var retainedCheckpoint = Path.Combine(directory, "il2cpp_t.progress.json");
            File.WriteAllText(retainedCheckpoint, checkpointData);
            generator.WriteScriptToFile(Path.Combine(directory, "il2cpp.py"), "Ghidra", existingJsonMetadataFile: metadata, includeTypeHeader: false);
            Check(
                File.ReadAllText(retainedCheckpoint) == checkpointData && File.ReadAllText(unrelatedCheckpoint) == checkpointData,
                "Generating another target preserves IDA progress and unrelated checkpoints"
            );
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
