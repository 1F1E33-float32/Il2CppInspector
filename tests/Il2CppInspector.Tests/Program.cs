using Il2CppInspector.Tests.CLI;

namespace Il2CppInspector.Tests
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            switch (args.FirstOrDefault())
            {
                case "--plugins":
                    Common.Plugins.GamePluginsTests.Run();
                    break;
                case "--serialization":
                    Serialization.ReaderTests.Run();
                    break;
                case "--cpp-layout":
                    Common.Cpp.CppTypeTests.Run(Optional(args, 1));
                    break;
                case "--unity-headers":
                    Common.Cpp.UnityHeadersTests.Run(Optional(args, 1));
                    break;
                case "--metadata-version":
                    Common.IL2CPP.MetadataVersionDetectionTests.Run();
                    break;
                case "--loader":
                    Common.IL2CPP.Il2CppLoaderTests.Run();
                    break;
                case "--wasm":
                    Common.IL2CPP.WasmTests.Run(Optional(args, 1));
                    break;
                case "--wasm-frontend":
                    Common.Managed.WasmFrontendTests.Run(Optional(args, 1), Optional(args, 2), Optional(args, 3), Optional(args, 4));
                    break;
                case "--managed-analysis":
                    Common.Managed.ManagedAnalysisTests.Run(Optional(args, 1), Optional(args, 2), Optional(args, 3));
                    break;
                case "--managed-recovery":
                    Common.Managed.ManagedRecoveryTests.Run(Optional(args, 1), Optional(args, 2));
                    break;
                case "--managed-pipeline":
                    Common.Managed.ManagedPipelineTests.Run(Optional(args, 1), Optional(args, 2));
                    break;
                case "--progress":
                    ProgressBarTests.Run(args);
                    break;
                case "--cli-targets":
                    OutputTargetTests.Run(args[1]);
                    break;
                case "--plugin-cli":
                    PluginCliTests.Run(args);
                    break;
                case "--stock":
                    Common.StockTests.Run(args);
                    break;
                case "--pdb-fixture":
                    Common.Outputs.PdbOutputTests.Run(args[1], Optional(args, 2), Optional(args, 3));
                    break;
                case "--dwarf-fixture":
                    Common.Outputs.DwarfOutputTests.Run(args[1], Optional(args, 2), Optional(args, 3), Optional(args, 4), Optional(args, 5));
                    break;
                case "--dwarf-globals":
                    Common.Outputs.DwarfGlobalTests.Run(args[1], args[2], Optional(args, 3));
                    break;
                case "--game":
                    Plugin.GameSampleTests.Run(args[1], args[2], Optional(args, 3));
                    break;
                default:
                    throw new ArgumentException(
                        "Usage: dotnet run --project tests/Il2CppInspector.Tests -c Release -- <mode> [arguments]; "
                            + "modes: --plugins, --serialization, --cpp-layout, --unity-headers, --metadata-version, --loader, --wasm, --wasm-frontend, --managed-analysis, --managed-recovery, --managed-pipeline, --progress, --cli-targets, --plugin-cli, --stock, "
                            + "--pdb-fixture, --dwarf-fixture, --dwarf-globals, --game. See README.md for arguments."
                    );
            }
        }

        private static string Optional(string[] args, int index) =>
            index < args.Length && !string.IsNullOrEmpty(args[index]) && args[index] != "-" ? args[index] : null;
    }
}
