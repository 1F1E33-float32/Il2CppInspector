using System.Collections.Immutable;
using System.Text;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Frontends.Wasm;

public sealed partial class WasmFrontend
{
    private ImmutableDictionary<ulong, TypeInfo> _runtimeTypeGlobals;
    private readonly Lock _runtimeGlobalsLock = new();
    private ImmutableHashSet<ulong> _classLookupFunctions = [];
    private ImmutableHashSet<ulong> _corlibImageGlobals = [];

    /// <inheritdoc />
    public bool IsCorlibImageGlobal(ulong address) => _corlibImageGlobals.Contains(address);

    /// <inheritdoc />
    public ImmutableDictionary<ulong, TypeInfo> FindRuntimeTypeGlobals(ImmutableDictionary<string, int> classOffsets, int corlibOffset)
    {
        lock (_runtimeGlobalsLock)
        {
            if (_runtimeTypeGlobals is null)
            {
                _runtimeTypeGlobals = ScanRuntimeTypeGlobals(classOffsets, corlibOffset);
                // Exception-factory classification can now use proven class lookups.
                _helperCache.Clear();
            }
            return _runtimeTypeGlobals;
        }
    }

    private ImmutableDictionary<ulong, TypeInfo> ScanRuntimeTypeGlobals(ImmutableDictionary<string, int> classOffsets, int corlibOffset)
    {
        if (_model is null || corlibOffset < 0)
            return ImmutableDictionary<ulong, TypeInfo>.Empty;

        string[] anchors = ["Object", "Boolean", "Int32", "String"];
        if (anchors.Any(n => !classOffsets.ContainsKey("System." + n)))
            return ImmutableDictionary<ulong, TypeInfo>.Empty;
        var patterns = new List<byte[]>[anchors.Length];
        for (var i = 0; i < anchors.Length; i++)
        {
            patterns[i] = [];
            var nameBytes = Encoding.ASCII.GetBytes(anchors[i] + "\0");
            foreach (var section in _image.GetSections().Where(static s => s.IsData))
            {
                var data = _imageBuffer.AsSpan((int)section.ImageStart, section.ImageLength);
                for (var offset = 0; offset < data.Length; )
                {
                    var found = data[offset..].IndexOf(nameBytes);
                    if (found < 0)
                        break;
                    offset += found;
                    patterns[i].Add(EncodeI32Constant(unchecked((int)(section.VirtualStart + (uint)offset))));
                    offset++;
                }
            }
            if (patterns[i].Count == 0)
                return ImmutableDictionary<ulong, TypeInfo>.Empty;
        }

        var result = ImmutableDictionary.CreateBuilder<ulong, TypeInfo>();
        var lookupFunctions = ImmutableHashSet.CreateBuilder<ulong>();
        var corlibGlobals = ImmutableHashSet.CreateBuilder<ulong>();
        var conflicting = new HashSet<ulong>();
        for (var index = 0u; index < _image.Functions.Count; index++)
        {
            AnalysisLog.CheckCancellation();
            var fn = _image.Functions[(int)index];
            if (fn.End == 0)
                continue;
            var matched = true;
            foreach (var alternatives in patterns)
            {
                if (!alternatives.Any(p => _imageBuffer.AsSpan((int)fn.Start, (int)(fn.End - fn.Start)).IndexOf(p) >= 0))
                {
                    matched = false;
                    break;
                }
            }
            if (!matched)
                continue;

            // The byte scan only selects candidates. All evidence below is decoded
            // SSA: class-name arguments, common lookup target, corlib source, and
            // Il2CppDefaults member offsets supplied by the matching Unity header.
            var translated = Translate(index);
            if (translated.Status != TranslationStatus.Translated)
                continue;
            var body = MethodAnalysis.Simplify(translated.Body).Body;
            var defs = new DefUseIndex(body);
            var constants = body
                .Blocks.SelectMany(static b => b.Instructions)
                .OfType<IrConstant>()
                .ToDictionary(static c => c.Result.Id, static c => c.Bits);
            var groups = new Dictionary<(ulong Base, ulong Lookup), Dictionary<ulong, TypeInfo>>();
            foreach (var store in body.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>())
            {
                if (store.Access is not { MemoryIndex: 0, Width: 4 } || defs.GetDefinition(store.Value).Instruction is not IrDirectCall call)
                    continue;
                var address = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defs);
                if (!address.IsConstant || address.Offset <= 0)
                    continue;
                var args = call.Arguments;
                var target = call.Target;
                if (target.ImportName?.StartsWith("invoke_", StringComparison.Ordinal) == true)
                {
                    if (args.IsEmpty || !constants.TryGetValue(args[0].Id, out var slot) || !TryResolveIndirectTarget(0, slot, out target))
                        continue;
                    args = args[1..];
                }
                if (
                    args.Length != 3
                    || call.Results is not [var returned]
                    || returned != store.Value
                    || !constants.TryGetValue(args[1].Id, out var namespaceAddress)
                    || !constants.TryGetValue(args[2].Id, out var nameAddress)
                    || !TryReadRuntimeTypeName(namespaceAddress, out var ns)
                    || ns != "System"
                    || !TryReadRuntimeTypeName(nameAddress, out var name)
                    || !classOffsets.TryGetValue(ns + "." + name, out var memberOffset)
                    || !_model.TypesByFullName.TryGetValue(ns + "." + name, out var type)
                    || defs.GetDefinition(args[0]).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } imageLoad
                )
                    continue;
                var baseAddress = address.Offset - memberOffset;
                var imageAddress = AddressAnalysis.DecomposeMemoryAccess(imageLoad.Access, imageLoad.Pointer, defs);
                if (baseAddress <= 0 || !imageAddress.IsConstant || imageAddress.Offset != baseAddress + corlibOffset)
                    continue;
                var key = ((ulong)baseAddress, target.Identity);
                if (!groups.TryGetValue(key, out var group))
                    groups.Add(key, group = []);
                group[(ulong)address.Offset] = type;
            }
            foreach (var ((baseAddress, lookup), group) in groups)
            {
                if (!anchors.All(n => group.TryGetValue(baseAddress + (uint)classOffsets["System." + n], out var t) && t.FullName == "System." + n))
                    continue;
                lookupFunctions.Add(lookup);
                corlibGlobals.Add(baseAddress + (ulong)corlibOffset);
                foreach (var (address, type) in group)
                {
                    if (result.TryGetValue(address, out var previous) && previous != type)
                        conflicting.Add(address);
                    result[address] = type;
                }
            }
        }
        foreach (var address in conflicting)
            result.Remove(address);
        _classLookupFunctions = lookupFunctions.ToImmutable();
        _corlibImageGlobals = corlibGlobals.ToImmutable();
        return result.ToImmutable();
    }

    private bool TryReadUtf8CString(ulong address, out string value)
    {
        value = null;
        if (!_image.TryMapVATR(address, out var offset))
            return false;
        var bytes = _imageBuffer.AsSpan((int)offset, Math.Min(1024, _imageBuffer.Count - (int)offset));
        var length = bytes.IndexOf((byte)0);
        if (length < 0)
            return false;
        try
        {
            value = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes[..length]);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private bool TryReadRuntimeTypeName(ulong address, out string value)
    {
        value = null;
        if (!_image.TryMapVATR(address, out var offset))
            return false;
        var bytes = _imageBuffer.AsSpan((int)offset, Math.Min(128, _imageBuffer.Count - (int)offset));
        var length = bytes.IndexOf((byte)0);
        if (length <= 0 || bytes[..length].ContainsAnyExceptInRange((byte)32, (byte)126))
            return false;
        value = Encoding.ASCII.GetString(bytes[..length]);
        return true;
    }

    private static byte[] EncodeI32Constant(int value)
    {
        var bytes = new List<byte> { 0x41 };
        while (true)
        {
            var part = (byte)(value & 0x7F);
            value >>= 7;
            if (value == 0 && (part & 0x40) == 0 || value == -1 && (part & 0x40) != 0)
            {
                bytes.Add(part);
                return [.. bytes];
            }
            bytes.Add((byte)(part | 0x80));
        }
    }
}
