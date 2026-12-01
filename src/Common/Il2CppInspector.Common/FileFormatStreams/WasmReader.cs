using System.Collections.Immutable;

namespace Il2CppInspector;

/// <summary>Reads statically linked wasm32 modules and their initialized linear memory.</summary>
public sealed partial class WasmReader : FileFormatStream<WasmReader>
{
    // WebAssembly has separate code and linear-memory address spaces. Keep all wasm32 data
    // pointers intact and tag code offsets above that space for the shared analysis model.
    internal const ulong CodeAddressBase = 0x1_0000_0000;
    private readonly List<Function> _functions = [];
    private readonly List<FunctionType> _types = [];
    private readonly List<Global> _globals = [];
    private readonly List<Table> _tables = [];
    private readonly List<byte> _elementTypes = [];
    private readonly HashSet<uint> _referencedFunctions = [];
    internal IReadOnlyList<Function> Functions => _functions;
    internal IReadOnlyList<FunctionType> FunctionTypes => _types;
    internal IReadOnlyList<Global> Globals => _globals;
    internal IReadOnlyList<Table> Tables => _tables;
    internal IReadOnlyList<byte> ElementTypes => _elementTypes;
    internal int MemoryCount { get; private set; }
    internal ulong InitialMemorySize { get; private set; }
    internal uint? DataCount { get; private set; }
    internal IReadOnlySet<uint> ReferencedFunctions => _referencedFunctions;

    internal readonly record struct FunctionType(ImmutableArray<byte> Parameters, ImmutableArray<byte> Results);

    internal readonly record struct Table(byte Type, uint Minimum);

    internal readonly record struct LocalGroup(uint Count, byte Type);

    private Section _dataSection;
    private readonly Dictionary<uint, uint> _table = [];
    private readonly Dictionary<string, Symbol> _symbols = [];
    private readonly List<Export> _exports = [];
    private readonly Dictionary<ulong, ulong> _functionEnds = [];

    public override string DefaultFilename => "module.wasm";
    public override string Format => "WebAssembly";
    public override string Arch => "WASM";
    public override int Bits => 32;
    public override ulong ImageBase => 0;

    internal sealed record Function(uint TypeIndex, uint Start, uint End, ImmutableArray<LocalGroup> Locals, string ImportModule, string ImportName);

    internal readonly record struct Global(byte Type, bool Mutable, uint? Value);

    protected override bool Init()
    {
        if (Length < 4 || ReadUInt32(0) != 0x6D736100)
            return false;
        if (Length < 8)
            throw new InvalidDataException("WebAssembly header is truncated; expected 8 bytes.");
        var version = ReadUInt32(4);
        if (version != 1)
            throw new NotSupportedException($"WebAssembly version {version} is not supported; expected version 1.");

        GlobalOffset = CodeAddressBase;
        var bytes = ReadBytes(0, (int)Length);
        var reader = new ModuleReader(bytes, 8, bytes.Length);
        var functionTypes = new List<uint>();
        var exports = new List<(string Name, byte Kind, uint Index)>();
        var segments = new List<(uint Address, int Offset, int Length)>();
        var types = 0u;
        var importedFunctions = 0;
        var definedFunctions = 0;
        ulong memorySize = 0;
        var memories = 0;
        var tagCount = 0;
        uint? dataCount = null;
        uint? startFunction = null;
        var segmentCount = 0;
        var seen = new HashSet<byte>();
        var previousOrder = 0;
        while (!reader.AtEnd)
        {
            AnalysisLog.CheckCancellation();
            var id = reader.Byte();
            var section = reader.Slice(reader.U32());
            // DataCount precedes Code; Tag (exception handling) follows Memory.
            var order = id switch
            {
                0 => 0,
                <= 5 => id,
                13 => 6,
                <= 9 => id + 1,
                12 => 11,
                10 => 12,
                11 => 13,
                _ => -1,
            };
            if (order < 0)
                throw new NotSupportedException($"WebAssembly section {id} is not supported.");
            if (id != 0 && (!seen.Add(id) || order < previousOrder))
                throw new InvalidDataException($"WebAssembly section {id} is duplicated or out of order.");
            if (id != 0)
                previousOrder = order;

            switch (id)
            {
                case 0:
                    var name = section.Name();
                    if (name is "dylink" or "dylink.0" or "linking")
                        throw new NotSupportedException(
                            "WebAssembly relocatable and dynamically linked modules require runtime relocation; supply a statically linked module."
                        );
                    section.SkipRemaining();
                    break;
                case 1:
                    types = section.Count();
                    for (var i = 0u; i < types; i++)
                    {
                        if (section.Byte() != 0x60)
                            throw new NotSupportedException("WebAssembly GC/recursive types are not supported; expected a function type.");
                        _types.Add(new FunctionType(ReadValueTypes(section), ReadValueTypes(section)));
                    }
                    break;
                case 2:
                    var imports = section.Count();
                    for (var i = 0u; i < imports; i++)
                    {
                        var importModule = section.Name();
                        var importName = section.Name();
                        switch (section.Byte())
                        {
                            case 0:
                                functionTypes.Add(TypeIndex(section, types));
                                _functions.Add(new Function(functionTypes[^1], 0, 0, [], importModule, importName));
                                importedFunctions++;
                                break;
                            case 1:
                                _tables.Add(ReadTable(section));
                                break;
                            case 2:
                                memorySize = ReadMemory(section, ref memories);
                                break;
                            case 3:
                                _globals.Add(ReadGlobalType(section));
                                break;
                            case 4:
                                ReadTag(section, _types);
                                tagCount++;
                                break;
                            default:
                                throw new InvalidDataException("WebAssembly import has an invalid external kind.");
                        }
                    }
                    break;
                case 3:
                    definedFunctions = (int)section.Count();
                    for (var i = 0; i < definedFunctions; i++)
                        functionTypes.Add(TypeIndex(section, types));
                    break;
                case 4:
                    var tableCount = section.Count();
                    for (var i = 0u; i < tableCount; i++)
                        _tables.Add(ReadTable(section));
                    break;
                case 5:
                    var memoryCount = section.Count();
                    for (var i = 0u; i < memoryCount; i++)
                        memorySize = ReadMemory(section, ref memories);
                    break;
                case 6:
                    var globalCount = section.Count();
                    for (var i = 0u; i < globalCount; i++)
                    {
                        var global = ReadGlobalType(section);
                        var value = ReadConstant(section, functionTypes.Count, out var type);
                        if (type != global.Type)
                            throw new InvalidDataException("WebAssembly global initializer does not match its declared type.");
                        _globals.Add(global with { Value = value });
                    }
                    break;
                case 7:
                    var exportCount = section.Count();
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0u; i < exportCount; i++)
                    {
                        var exportName = section.Name();
                        if (!names.Add(exportName))
                            throw new InvalidDataException($"WebAssembly export '{exportName}' is duplicated.");
                        exports.Add((exportName, section.Byte(), section.U32()));
                    }
                    break;
                case 8:
                    startFunction = section.U32();
                    break;
                case 9:
                    ReadElements(section, functionTypes.Count);
                    break;
                case 10:
                    var bodyCount = section.Count();
                    if (bodyCount != definedFunctions)
                        throw new InvalidDataException("WebAssembly code and function section counts do not match.");
                    for (var i = 0u; i < bodyCount; i++)
                    {
                        AnalysisLog.CheckCancellation();
                        var body = section.Slice(section.U32());
                        var locals = body.Count();
                        ulong localCount = (uint)_types[(int)functionTypes[importedFunctions + (int)i]].Parameters.Length;
                        var localGroups = ImmutableArray.CreateBuilder<LocalGroup>();
                        for (var j = 0u; j < locals; j++)
                        {
                            var count = body.U32();
                            localCount += count;
                            if (localCount > uint.MaxValue)
                                throw new InvalidDataException("WebAssembly function local count exceeds the wasm32 index range.");
                            var localType = ReadValueType(body);
                            if (count != 0)
                                localGroups.Add(new LocalGroup(count, localType));
                        }
                        if (body.AtEnd || bytes[body.End - 1] != 0x0B)
                            throw new InvalidDataException("WebAssembly function body is empty or has no terminating end opcode.");
                        var function = new Function(
                            functionTypes[importedFunctions + (int)i],
                            (uint)body.Position,
                            (uint)body.End,
                            localGroups.ToImmutable(),
                            null,
                            null
                        );
                        _functions.Add(function);
                        _functionEnds.Add(CodeAddressBase + function.Start, CodeAddressBase + function.End);
                        body.SkipRemaining();
                    }
                    break;
                case 11:
                    segmentCount = (int)section.Count();
                    for (var i = 0; i < segmentCount; i++)
                    {
                        var flags = section.U32();
                        if (flags == 1)
                            throw new NotSupportedException(
                                "WebAssembly passive data segments require runtime memory.init; supply a module with active data segments."
                            );
                        if (flags is not (0 or 2))
                            throw new InvalidDataException($"WebAssembly data segment {i} has invalid flags {flags}.");
                        var memory = flags == 2 ? section.U32() : 0;
                        if (memories == 0 || memory != 0)
                            throw new InvalidDataException($"WebAssembly data segment {i} refers to an invalid memory index {memory}.");
                        var address = ReadOffset(section, functionTypes.Count);
                        var length = section.U32();
                        if ((ulong)address + length > memorySize)
                            throw new InvalidDataException($"WebAssembly data segment {i} extends beyond the initial linear memory.");
                        var data = section.Slice(length);
                        if (length != 0)
                            segments.Add((address, data.Position, (int)length));
                    }
                    break;
                case 12:
                    dataCount = section.U32();
                    break;
                case 13:
                    var tags = section.Count();
                    for (var i = 0u; i < tags; i++)
                    {
                        ReadTag(section, _types);
                        tagCount++;
                    }
                    break;
            }
            if (!section.AtEnd)
                throw new InvalidDataException($"WebAssembly section {id} has trailing bytes.");
        }
        if (_functions.Count != functionTypes.Count || (dataCount.HasValue && dataCount.Value != segmentCount))
            throw new InvalidDataException("WebAssembly function/code or data/data-count section counts do not match.");
        if (startFunction.HasValue)
        {
            if (startFunction.Value >= _functions.Count)
                throw new InvalidDataException("WebAssembly start function index is out of range.");
            var startType = _types[(int)_functions[(int)startFunction.Value].TypeIndex];
            if (!startType.Parameters.IsEmpty || !startType.Results.IsEmpty)
                throw new InvalidDataException("WebAssembly start function must have no parameters and no results.");
        }

        MemoryCount = memories;
        InitialMemorySize = memorySize;
        DataCount = dataCount;
        foreach (var (name, kind, index) in exports)
        {
            var count = kind switch
            {
                0 => _functions.Count,
                1 => _tables.Count,
                2 => memories,
                3 => _globals.Count,
                4 => tagCount,
                _ => -1,
            };
            if (index >= count)
                throw new InvalidDataException($"WebAssembly export '{name}' has an invalid kind or index.");
            if (kind == 0)
                _referencedFunctions.Add(index);
            if (kind == 0 && index >= importedFunctions)
            {
                if (name.StartsWith("dynCall_", StringComparison.Ordinal))
                    ValidateDynCall(bytes, _functions[(int)index], name);
                var address = CodeAddressBase + _functions[(int)index].Start;
                _exports.Add(
                    new Export
                    {
                        Name = name,
                        Ordinal = (int)index,
                        VirtualAddress = address,
                    }
                );
                _symbols.Add(
                    name,
                    new Symbol
                    {
                        Name = name,
                        Type = SymbolType.Function,
                        VirtualAddress = address,
                    }
                );
            }
            else if (kind == 3 && _globals[(int)index] is { Type: 0x7F, Mutable: false, Value: uint address })
                _symbols.Add(
                    name,
                    new Symbol
                    {
                        Name = name,
                        Type = SymbolType.Name,
                        VirtualAddress = address,
                    }
                );
        }

        // Data segments may omit zero bytes even inside pointer arrays and registration records.
        // Materialize their entire linear-memory span so existing sequential reads see those zeros.
        // Keep the original code offsets and avoid allocating the unused heap/stack reservation.
        if (segments.Count > 0)
        {
            var start = (ulong)segments.Min(static s => s.Address) & ~3ul;
            var end = (segments.Max(static s => (ulong)s.Address + (uint)s.Length) + 3) & ~3ul;
            _dataSection = new Section
            {
                Name = ".data",
                VirtualStart = start,
                VirtualEnd = end - 1,
                IsData = true,
            };
            var offset = ((ulong)Length + 3) & ~3ul;
            if (offset + _dataSection.VirtualLength > int.MaxValue)
                throw new NotSupportedException("WebAssembly initialized image exceeds the supported 2 GiB stream size.");
            _dataSection.ImageStart = (uint)offset;
            _dataSection.ImageEnd = (uint)(offset + _dataSection.VirtualLength - 1);
            SetLength(_dataSection.ImageEnd + 1L);
        }
        foreach (var segment in segments)
        {
            AnalysisLog.CheckCancellation();
            Position = MapVATR(segment.Address);
            Write(bytes, segment.Offset, segment.Length);
        }
        Position = 0;
        return true;
    }

    internal ulong ResolveFunctionPointer(ulong pointer)
    {
        if (pointer == 0)
            return 0;
        if (pointer > uint.MaxValue || !_table.TryGetValue((uint)pointer, out var index))
            throw new InvalidDataException($"WebAssembly function pointer {pointer} does not identify an initialized function-table entry.");
        var function = _functions[(int)index];
        // Imported functions have no body in this module.
        return function.End == 0 ? 0 : CodeAddressBase + function.Start;
    }

    internal ulong GetFunctionEnd(ulong address) => address == 0 ? 0 : _functionEnds[address];

    internal bool TryGetTableFunction(uint slot, out uint functionIndex) => _table.TryGetValue(slot, out functionIndex);

    internal bool IsFunctionIndex(uint index) => index < _functions.Count;

    internal ArraySegment<byte> GetImageBuffer() => TryGetBuffer(out var buffer) ? buffer : new(ToArray());

    public override uint[] GetFunctionTable() => _functions.Where(static f => f.End != 0).Select(static f => f.Start).ToArray();

    public override Dictionary<string, Symbol> GetSymbolTable() => _symbols;

    public override IEnumerable<Export> GetExports() => _exports;

    public override IEnumerable<Section> GetSections()
    {
        if (_dataSection is not null)
            yield return _dataSection;
        foreach (var function in _functions)
        {
            if (function.End != 0)
                yield return new Section
                {
                    Name = ".code",
                    IsExec = true,
                    ImageStart = function.Start,
                    ImageEnd = function.End - 1,
                    VirtualStart = CodeAddressBase + function.Start,
                    VirtualEnd = CodeAddressBase + function.End - 1,
                };
        }
    }

    public override uint MapVATR(ulong uiAddr)
    {
        if (TryMapVATR(uiAddr, out var offset))
            return offset;
        throw new InvalidOperationException($"WebAssembly address 0x{uiAddr:X} is outside the initialized image.");
    }

    public override bool TryMapVATR(ulong uiAddr, out uint fileOffset)
    {
        if (uiAddr >= CodeAddressBase && uiAddr - CodeAddressBase <= uint.MaxValue && ContainsCode((uint)(uiAddr - CodeAddressBase)))
        {
            fileOffset = (uint)(uiAddr - CodeAddressBase);
            return true;
        }
        if (_dataSection is { } section && uiAddr >= section.VirtualStart && uiAddr <= section.VirtualEnd)
        {
            fileOffset = section.ImageStart + (uint)(uiAddr - section.VirtualStart);
            return true;
        }
        fileOffset = 0;
        return false;
    }

    public override ulong MapFileOffsetToVA(uint offset)
    {
        if (_dataSection is { } section && offset >= section.ImageStart && offset <= section.ImageEnd)
            return section.VirtualStart + offset - section.ImageStart;
        if (ContainsCode(offset))
            return CodeAddressBase + offset;
        throw new InvalidOperationException($"WebAssembly image offset 0x{offset:X} is outside code and initialized memory.");
    }

    private bool ContainsCode(uint offset)
    {
        var low = 0;
        var high = _functions.Count - 1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var function = _functions[mid];
            if (offset < function.Start)
                high = mid - 1;
            else if (offset >= function.End)
                low = mid + 1;
            else
                return true;
        }
        return false;
    }
}
