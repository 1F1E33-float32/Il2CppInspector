/*
    Copyright 2017-2021 Katy Coe - http://www.djkaty.com - https://github.com/djkaty

    All rights reserved.
*/

using System.Collections.Immutable;
using Bin2Object;
using Il2CppInspector.Next;
using Il2CppInspector.Next.BinaryMetadata;
using Il2CppInspector.Next.Metadata;
using Il2CppInspector.Utils;
using VersionedSerialization;

namespace Il2CppInspector
{
    // Il2CppInspector ties together the binary and metadata files into a congruent API surface
    public class Il2CppInspector
    {
        public Il2CppBinary Binary { get; }
        public Metadata Metadata { get; }

        // All function pointers including attribute initialization functions etc. (start => end)
        public Dictionary<ulong, ulong> FunctionAddresses { get; }

        // Attribute indexes (>=24.1) arranged by customAttributeStart and token
        public Dictionary<int, Dictionary<uint, int>> AttributeIndicesByToken { get; }

        // Merged list of all metadata usage references
        public List<MetadataUsage> MetadataUsages { get; }

        // Shortcuts
        public StructVersion Version => Metadata.Version > Binary.Image.Version ? Metadata.Version : Binary.Image.Version;

        public Dictionary<int, string> Strings => Metadata.Strings;
        public string[] StringLiterals => Metadata.StringLiterals;
        public ImmutableArray<Il2CppTypeDefinition> TypeDefinitions => Metadata.Types;
        public ImmutableArray<Il2CppAssemblyDefinition> Assemblies => Metadata.Assemblies;
        public ImmutableArray<Il2CppImageDefinition> Images => Metadata.Images;
        public ImmutableArray<Il2CppMethodDefinition> Methods => Metadata.Methods;
        public ImmutableArray<Il2CppParameterDefinition> Params => Metadata.Params;
        public ImmutableArray<Il2CppFieldDefinition> Fields => Metadata.Fields;
        public ImmutableArray<Il2CppPropertyDefinition> Properties => Metadata.Properties;
        public ImmutableArray<Il2CppEventDefinition> Events => Metadata.Events;
        public ImmutableArray<Il2CppGenericContainer> GenericContainers => Metadata.GenericContainers;
        public ImmutableArray<Il2CppGenericParameter> GenericParameters => Metadata.GenericParameters;
        public ImmutableArray<TypeIndex> GenericConstraintIndices => Metadata.GenericConstraintIndices;
        public ImmutableArray<Il2CppCustomAttributeTypeRange> AttributeTypeRanges => Metadata.AttributeTypeRanges;
        public ImmutableArray<Il2CppCustomAttributeDataRange> AttributeDataRanges => Metadata.AttributeDataRanges;
        public ImmutableArray<Il2CppInterfaceOffsetPair> InterfaceOffsets => Metadata.InterfaceOffsets;
        public ImmutableArray<TypeIndex> InterfaceUsageIndices => Metadata.InterfaceUsageIndices;
        public ImmutableArray<int> NestedTypeIndices => Metadata.NestedTypeIndices;
        public ImmutableArray<int> AttributeTypeIndices => Metadata.AttributeTypeIndices;
        public ImmutableArray<uint> VTableMethodIndices => Metadata.VTableMethodIndices;
        public ImmutableArray<Il2CppFieldRef> FieldRefs => Metadata.FieldRefs;
        public Dictionary<int, byte[]> AssemblyPublicKeys => Metadata.AssemblyPublicKeys;
        public Dictionary<int, (ulong, object)> FieldDefaultValue { get; } = [];
        public Dictionary<int, (ulong, object)> ParameterDefaultValue { get; } = [];
        public List<long> FieldOffsets { get; }
        public ImmutableArray<Il2CppType> TypeReferences => Binary.TypeReferences;
        public Dictionary<ulong, int> TypeReferenceIndicesByAddress => Binary.TypeReferenceIndicesByAddress;
        public ImmutableArray<Il2CppGenericInst> GenericInstances => Binary.GenericInstances;
        public Dictionary<string, Il2CppCodeGenModule> Modules => Binary.Modules;
        public ulong[] CustomAttributeGenerators { get; }
        public ulong[] MethodInvokePointers { get; }
        public ImmutableArray<Il2CppMethodSpec> MethodSpecs => Binary.MethodSpecs;
        public Dictionary<Il2CppMethodSpec, ulong> GenericMethodPointers { get; }
        public Dictionary<Il2CppMethodSpec, int> GenericMethodInvokerIndices => Binary.GenericMethodInvokerIndices;
        public ImmutableArray<Il2CppTypeDefinitionSizes> TypeDefinitionSizes => Binary.TypeDefinitionSizes;
        public Dictionary<TypeIndex, int> TypeInlineArrays { get; } = [];

        // TODO: Finish all file access in the constructor and eliminate the need for this
        public IFileFormatStream BinaryImage => Binary.Image;

        private (ulong MetadataAddress, object Value)? getDefaultValue(int typeIndex, int dataIndex)
        {
            if (Metadata.HasGameAdapter)
                return Metadata.GameAdapter.DecodeDefault(typeIndex, dataIndex, Binary);

            // No default
            if (dataIndex == -1)
                return (0ul, null);

            // Get pointer in binary to default value
            var pValue = Metadata.FieldAndParameterDefaultValueDataOffset + dataIndex;
            var typeRef = TypeReferences[typeIndex];

            // Default value is null
            if (pValue == 0)
                return (0ul, null);

            Metadata.Position = pValue;
            var value = BlobReader.GetConstantValueFromBlob(this, typeRef.Type, Metadata);

            return ((ulong)pValue, value);
        }

        private List<MetadataUsage> buildMetadataUsages()
        {
            if (Metadata.HasGameAdapter)
                return Metadata.GameAdapter.Usages;

            // Metadata usages were introduced in Unity 5.3.1p1 (version 18).
            if (Version < MetadataVersions.V180)
                return null;

            // Metadata usages are lazily initialized during runtime for versions >= 27
            if (Version >= MetadataVersions.V270)
                return buildLateBindingMetadataUsages();

            // Version >= 18 && < 27
            var usages = new Dictionary<uint, uint>();
            foreach (var metadataUsageList in Metadata.MetadataUsageLists)
            {
                for (var i = 0; i < metadataUsageList.Count; i++)
                {
                    var metadataUsagePair = Metadata.MetadataUsagePairs[metadataUsageList.Start + i];
                    usages.TryAdd(metadataUsagePair.DestinationIndex, metadataUsagePair.EncodedSourceIndex);
                }
            }

            // Metadata usages (addresses)
            // Unfortunately the value supplied in MetadataRegistration.matadataUsagesCount seems to be incorrect,
            // so we have to calculate the correct number of usages above before reading the usage address list from the binary
            if (usages.Count == 0)
                return [];
            var count = usages.Keys.Max() + 1;
            var addresses = Binary.Image.ReadMappedUWordArray(Binary.MetadataRegistration.MetadataUsages, (int)count);

            var metadataUsages = new List<MetadataUsage>();
            foreach (var (index, encodedUsage) in usages)
                metadataUsages.Add(MetadataUsage.FromEncodedIndex(this, encodedUsage, addresses[index]));

            return metadataUsages;
        }

        private List<MetadataUsage> buildLateBindingMetadataUsages()
        {
            // plagiarism. noun - https://www.lexico.com/en/definition/plagiarism
            //   the practice of taking someone else's work or ideas and passing them off as one's own.
            // Synonyms: copying, piracy, theft, strealing, infringement of copyright

            uint start = 0;
            var length = BinaryImage.Length;
            if (BinaryImage is WasmReader)
            {
                // Wasm metadata slots live in linear memory. Instruction bytes can also decode as valid
                // tokens, but exporting them as data would overwrite code in the disassembler.
                var data = BinaryImage.GetSections().FirstOrDefault(static s => s.IsData);
                if (data is null)
                    return [];
                start = data.ImageStart;
                length = data.ImageLength;
            }
            var wordSize = (uint)BinaryImage.Bits / 8;
            var words = BinaryImage.ReadArray<ulong>(start, (int)(length / wordSize));
            var usages = new List<MetadataUsage>();

            for (uint i = 0; i < words.Length; i++)
            {
                var metadataValue = words[i];
                if (metadataValue < uint.MaxValue)
                {
                    var encodedToken = (uint)metadataValue;
                    var usage = MetadataUsage.FromEncodedIndex(this, encodedToken);

                    if (CheckMetadataUsageSanity(usage) && BinaryImage.TryMapFileOffsetToVA(start + i * wordSize, out var va))
                        usages.Add(MetadataUsage.FromEncodedIndex(this, encodedToken, va));
                }
            }

            return usages;

            bool CheckMetadataUsageSanity(MetadataUsage usage)
            {
                return usage.Type switch
                {
                    MetadataUsageType.TypeInfo or MetadataUsageType.Type => TypeReferences.Length > usage.SourceIndex,
                    MetadataUsageType.MethodDef => Methods.Length > usage.SourceIndex,
                    MetadataUsageType.FieldInfo or MetadataUsageType.FieldRva => FieldRefs.Length > usage.SourceIndex,
                    MetadataUsageType.StringLiteral => StringLiterals.Length > usage.SourceIndex,
                    MetadataUsageType.MethodRef => MethodSpecs.Length > usage.SourceIndex,
                    _ => false,
                };
            }
        }

        // Thumb instruction pointers have the bottom bit set to signify a switch from ARM to Thumb when jumping
        private ulong getDecodedAddress(ulong addr)
        {
            if (BinaryImage is WasmReader wasm)
                return wasm.ResolveFunctionPointer(addr);

            if (BinaryImage.Arch != "ARM" && BinaryImage.Arch != "ARM64")
                return addr;

            return addr & 0xffff_ffff_ffff_fffe;
        }

        public Il2CppInspector(Il2CppBinary binary, Metadata metadata)
        {
            // Store stream representations
            Binary = binary;
            Metadata = metadata;

            // Get all field default values
            foreach (var fdv in Metadata.FieldDefaultValues)
            {
                // Later metadata versions (seen in v106) use -1 for the last entry, which is not used.
                if (fdv.FieldIndex == -1 && fdv.TypeIndex == -1)
                    continue;

                FieldDefaultValue.Add(fdv.FieldIndex, ((ulong, object))getDefaultValue(fdv.TypeIndex, fdv.DataIndex));
            }

            // Get all parameter default values
            foreach (var pdv in Metadata.ParameterDefaultValues)
                ParameterDefaultValue.Add(pdv.ParameterIndex, ((ulong, object))getDefaultValue(pdv.TypeIndex, pdv.DataIndex));

            // Get all field offsets
            if (!Binary.FieldOffsets.IsDefault)
            {
                FieldOffsets = Binary.FieldOffsets.Select(x => (long)x).ToList();
            }
            // Convert pointer list into fields
            else
            {
                var offsets = new Dictionary<int, long>();
                for (var i = 0; i < TypeDefinitions.Length; i++)
                {
                    var def = TypeDefinitions[i];
                    var pFieldOffsets = Binary.FieldOffsetPointers[i];
                    if (pFieldOffsets != 0)
                    {
                        // If the target address range is not mapped in the file, assume zeroes
                        if (BinaryImage.TryMapVATR((ulong)pFieldOffsets, out var fieldOffsetPosition))
                        {
                            BinaryImage.Position = fieldOffsetPosition;
                            var fieldOffsets = BinaryImage.ReadArray<uint>(def.FieldCount);
                            for (var fieldIndex = 0; fieldIndex < def.FieldCount; fieldIndex++)
                                offsets.Add(def.FieldIndex + fieldIndex, fieldOffsets[fieldIndex]);
                        }
                        else
                        {
                            for (var fieldIndex = 0; fieldIndex < def.FieldCount; fieldIndex++)
                                offsets.Add(def.FieldIndex + fieldIndex, 0);
                        }
                    }
                }

                FieldOffsets = offsets.OrderBy(x => x.Key).Select(x => x.Value).ToList();
            }

            // Build list of custom attribute generators
            if (Version < MetadataVersions.V270)
                CustomAttributeGenerators = Binary.CustomAttributeGenerators;
            else if (Version < MetadataVersions.V290)
            {
                var cagCount = Images.Sum(i => i.CustomAttributeCount);
                CustomAttributeGenerators = new ulong[cagCount];

                foreach (var image in Images)
                {
                    // Get CodeGenModule for this image
                    var codeGenModule = Binary.Modules[Strings[image.NameIndex]];
                    var cags = BinaryImage.ReadMappedWordArray(codeGenModule.CustomAttributeCacheGenerator, (int)image.CustomAttributeCount);
                    cags.CopyTo(CustomAttributeGenerators, image.CustomAttributeStart);
                }
            }
            else
                CustomAttributeGenerators = [];

            // Decode addresses for Thumb etc. without altering the Il2CppBinary structure data
            CustomAttributeGenerators = CustomAttributeGenerators.Select(getDecodedAddress).ToArray();
            MethodInvokePointers = Binary.MethodInvokePointers.Select(getDecodedAddress).ToArray();
            GenericMethodPointers = Binary.GenericMethodPointers.ToDictionary(a => a.Key, a => getDecodedAddress(a.Value));

            // Get sorted list of function pointers from all sources
            // TODO: This does not include IL2CPP API functions
            var sortedFunctionPointers =
                (Version <= MetadataVersions.V241)
                    ? Binary.GlobalMethodPointers.Select(getDecodedAddress).ToList()
                    : Binary.ModuleMethodPointers.SelectMany(module => module.Value).Select(getDecodedAddress).ToList();

            sortedFunctionPointers.AddRange(CustomAttributeGenerators);
            sortedFunctionPointers.AddRange(MethodInvokePointers);
            sortedFunctionPointers.AddRange(GenericMethodPointers.Values);
            sortedFunctionPointers.Sort();
            sortedFunctionPointers = sortedFunctionPointers.Distinct().ToList();

            // Wasm encodes exact body lengths; native images use the next known function as an estimate.
            FunctionAddresses = new Dictionary<ulong, ulong>(sortedFunctionPointers.Count);
            for (var i = 0; i < sortedFunctionPointers.Count; i++)
            {
                var start = sortedFunctionPointers[i];
                var end = BinaryImage is WasmReader wasm
                    ? wasm.GetFunctionEnd(start)
                    : sortedFunctionPointers[Math.Min(i + 1, sortedFunctionPointers.Count - 1)];
                FunctionAddresses.Add(start, end);
            }

            // Organize custom attribute indices
            if (Version >= MetadataVersions.V241)
            {
                AttributeIndicesByToken = [];
                foreach (var image in Images)
                {
                    var attsByToken = new Dictionary<uint, int>();
                    for (int i = 0; i < image.CustomAttributeCount; i++)
                    {
                        var index = image.CustomAttributeStart + i;
                        var token = Version >= MetadataVersions.V290 ? AttributeDataRanges[index].Token : AttributeTypeRanges[index].Token;
                        attsByToken.Add(token, index);
                    }

                    if (attsByToken.Count > 0)
                        AttributeIndicesByToken.Add(image.CustomAttributeStart, attsByToken);
                }
            }

            if (Version >= MetadataVersions.V1060)
            {
                TypeInlineArrays = Metadata.TypeInlineArrays.ToDictionary(x => x.TypeIndex, x => x.Length);
            }

            // Merge all metadata usage references into a single distinct list
            MetadataUsages = buildMetadataUsages();
        }

        // Get a method pointer if available
        public (ulong Start, ulong End)? GetMethodPointer(Il2CppCodeGenModule module, Il2CppMethodDefinition methodDef)
        {
            // Find method pointer
            if (methodDef.MethodIndex < 0)
                return null;

            ulong start = 0;

            // Global method pointer array
            if (Version <= MetadataVersions.V241)
            {
                start = Binary.GlobalMethodPointers[methodDef.MethodIndex];
            }

            // Per-module method pointer array uses the bottom 24 bits of the method's metadata token
            // Derived from il2cpp::vm::MetadataCache::GetMethodPointer
            if (Version >= MetadataVersions.V242)
            {
                var method = (methodDef.Token & 0xffffff);
                if (method == 0)
                    return null;

                // In the event of an exception, the method pointer is not set in the file
                // This probably means it has been optimized away by the compiler, or is an unused generic method
                try
                {
                    start = Binary.ModuleMethodPointers[module][method - 1];
                }
                catch (IndexOutOfRangeException)
                {
                    return null;
                }
            }

            if (start == 0)
                return null;

            start = getDecodedAddress(start);
            return start == 0 ? null : (start, FunctionAddresses[start]);
        }

        // Get a concrete generic method pointer if available
        public (ulong Start, ulong End)? GetGenericMethodPointer(Il2CppMethodSpec spec)
        {
            if (GenericMethodPointers.TryGetValue(spec, out var start))
            {
                return (start, FunctionAddresses[start]);
            }
            return null;
        }

        // Get a method invoker index from a method definition
        public int GetInvokerIndex(Il2CppCodeGenModule module, Il2CppMethodDefinition methodDef)
        {
            if (Version <= MetadataVersions.V241)
            {
                return methodDef.InvokerIndex;
            }

            // Version >= 24.2
            var methodInModule = (methodDef.Token & 0xffffff);
            return Binary.MethodInvokerIndices[module][(int)methodInModule - 1];
        }

        public MetadataUsage[] GetVTable(Il2CppTypeDefinition definition)
        {
            MetadataUsage[] res = new MetadataUsage[definition.VTableCount];
            for (int i = 0; i < definition.VTableCount; i++)
            {
                var encodedIndex = VTableMethodIndices[definition.VTableIndex + i];
                MetadataUsage usage = MetadataUsage.FromEncodedIndex(this, encodedIndex);
                if (usage.IsValid)
                    res[i] = usage;
            }
            return res;
        }

        #region Loaders
        // Load from a binary file and metadata file
        public static List<Il2CppInspector> LoadFromFile(
            string binaryFile,
            string metadataFile = null,
            LoadOptions loadOptions = null,
            EventHandler<string> statusCallback = null,
            bool silent = false
        )
        {
            var explicitPlugin = loadOptions?.Game == null ? null : Plugins.GamePlugins.Get(loadOptions.Game);
            loadOptions?.CancellationToken.ThrowIfCancellationRequested();
            using Stream binary =
                explicitPlugin != null && !explicitPlugin.RequiredInputs.HasFlag(Plugins.GamePluginInputs.Binary)
                    ? new MemoryStream()
                    : File.OpenRead(RequireFile(binaryFile, "Binary"));
            var selectedPlugin = explicitPlugin ?? Plugins.GamePlugins.Select(null, [], binary);
            var inputs = selectedPlugin?.RequiredInputs ?? (Plugins.GamePluginInputs.Binary | Plugins.GamePluginInputs.Metadata);
            var metadataData = inputs.HasFlag(Plugins.GamePluginInputs.Metadata) ? File.ReadAllBytes(RequireFile(metadataFile, "Metadata")) : [];
            using var metadata = new MemoryStream(metadataData);
            if (explicitPlugin != null)
                selectedPlugin = Plugins.GamePlugins.Select(explicitPlugin.GameId, metadataData, binary);
            else
                selectedPlugin ??= Plugins.GamePlugins.Select(null, metadataData, binary);
            string startupPath = null;
            if (selectedPlugin?.RequiredInputs.HasFlag(Plugins.GamePluginInputs.StartupMetadata) == true)
            {
                startupPath = loadOptions?.StartupMetadataPath;
                if (startupPath == null && selectedPlugin.StartupMetadataFileName is { } startupFile)
                {
                    var candidate = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(metadataFile ?? binaryFile)), startupFile);
                    if (File.Exists(candidate))
                        startupPath = candidate;
                }
                startupPath = RequireFile(startupPath, "Startup metadata");
            }
            using var startup = startupPath == null ? null : new MemoryStream(File.ReadAllBytes(startupPath));
            return LoadFromStreamCore(binary, metadata, loadOptions, statusCallback, silent, startup, selectedPlugin, pluginResolved: true);

            static string RequireFile(string path, string label)
            {
                if (string.IsNullOrWhiteSpace(path))
                    throw new ArgumentException($"{label} file is required by the selected input format.");
                if (!File.Exists(path))
                    throw new FileNotFoundException($"{label} file not found: {path}", path);
                return path;
            }
        }

        // Load from a binary stream and metadata stream (must be a seekable stream)
        public static List<Il2CppInspector> LoadFromStream(
            Stream binaryStream,
            MemoryStream metadataStream,
            LoadOptions loadOptions = null,
            EventHandler<string> statusCallback = null,
            bool silent = false,
            MemoryStream startupMetadataStream = null
        ) => LoadFromStreamCore(binaryStream, metadataStream, loadOptions, statusCallback, silent, startupMetadataStream);

        private static List<Il2CppInspector> LoadFromStreamCore(
            Stream binaryStream,
            MemoryStream metadataStream,
            LoadOptions loadOptions,
            EventHandler<string> statusCallback,
            bool silent,
            MemoryStream startupMetadataStream,
            Plugins.GamePlugin selectedPlugin = null,
            bool pluginResolved = false
        )
        {
            using var log = silent ? new AnalysisLog(null) : null;
            loadOptions?.CancellationToken.ThrowIfCancellationRequested();
            var metadataData = metadataStream.ToArray();
            if (!pluginResolved)
            {
                selectedPlugin =
                    loadOptions?.Game == null
                        ? Plugins.GamePlugins.Select(null, [], binaryStream) ?? Plugins.GamePlugins.Select(null, metadataData, binaryStream)
                        : Plugins.GamePlugins.Select(loadOptions.Game, metadataData, binaryStream);
            }
            if (selectedPlugin != null)
            {
                return selectedPlugin.LoadAll(
                    binaryStream,
                    selectedPlugin.RequiredInputs.HasFlag(Plugins.GamePluginInputs.Metadata) ? metadataData : [],
                    selectedPlugin.RequiredInputs.HasFlag(Plugins.GamePluginInputs.StartupMetadata) ? startupMetadataStream?.ToArray() : null,
                    loadOptions,
                    statusCallback
                );
            }

            var metadata = Metadata.FromStream(metadataStream, statusCallback);
            AnalysisLog.WriteLine("Detected metadata version " + metadata.Version);
            var stream =
                FileFormatStream.Load(binaryStream, loadOptions, statusCallback)
                ?? throw new NotSupportedException("Unsupported executable file format.");
            return LoadFromStream(stream, metadata, statusCallback);
        }

        public static List<Il2CppInspector> LoadFromStream(IFileFormatStream stream, Metadata metadata, EventHandler<string> statusCallback = null)
        {
            var processors = new List<Il2CppInspector>();
            foreach (var image in stream.Images)
            {
                AnalysisLog.WriteLine("Container format: " + image.Format);
                AnalysisLog.WriteLine("Container endianness: " + ((BinaryObjectStream)image).Endianness);
                AnalysisLog.WriteLine($"Architecture word size: {image.Bits}-bit");
                AnalysisLog.WriteLine("Instruction set: " + image.Arch);
                AnalysisLog.WriteLine($"Global offset: 0x{image.GlobalOffset:X16}");
                var binary =
                    Il2CppBinary.Load(image, metadata, statusCallback)
                    ?? throw new InvalidDataException($"Could not process IL2CPP image ({image.Format}, {image.Arch}).");
                AnalysisLog.WriteLine("IL2CPP binary version " + image.Version);
                processors.Add(new Il2CppInspector(binary, metadata));
            }
            return processors;
        }

        // Savers
        public void SaveMetadataToFile(string pathname) => Metadata.SaveToFile(pathname);

        public void SaveBinaryToFile(string pathname) => Binary.SaveToFile(pathname);
        #endregion
    }
}
