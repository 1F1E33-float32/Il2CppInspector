using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Frontends.Wasm;

/// <summary>Validates and translates loaded wasm32 functions into typed, architecture-independent method bodies.</summary>
public sealed partial class WasmFrontend
{
    private readonly WasmReader _image;
    private readonly ArraySegment<byte> _imageBuffer;
    private readonly TypeModel _model;
    private readonly ImmutableArray<IrSignature> _signatures;
    private readonly Dictionary<ulong, uint> _functionsByAddress = [];
    private readonly Dictionary<ulong, ImmutableArray<MethodBase>> _methodsByAddress;

    /// <summary>Uses an existing image and optionally its reflection model; neither borrowed object is modified or disposed.</summary>
    public WasmFrontend(WasmReader image, TypeModel model = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (model is not null && !ReferenceEquals(model.Package.BinaryImage, image))
            throw new ArgumentException("The Wasm reflection model must belong to the supplied binary image.", nameof(model));
        _image = image;
        _imageBuffer = image.GetImageBuffer();
        _model = model;
        _signatures =
        [
            .. image.FunctionTypes.Select(static t => new IrSignature([.. t.Parameters.Select(ValueType)], [.. t.Results.Select(ValueType)])),
        ];
        for (var i = 0; i < image.Functions.Count; i++)
        {
            var function = image.Functions[i];
            if (function.End != 0)
                _functionsByAddress.Add(WasmReader.CodeAddressBase + function.Start, (uint)i);
        }
        _methodsByAddress = model is null
            ? []
            : model
                .MethodsByDefinitionIndex.Concat(model.GenericMethods.Values)
                .Where(static m => m.VirtualAddress is { Start: > 0 })
                .Distinct()
                .GroupBy(static m => m.VirtualAddress.Value.Start)
                .ToDictionary(static g => g.Key, static g => g.ToImmutableArray());
        InitializeHelperMetadata();
    }

    /// <summary>The number of functions, including imported functions, in the Wasm index space.</summary>
    public int FunctionCount => _image.Functions.Count;

    /// <summary>Returns the native signature, including hidden ABI arguments.</summary>
    public IrSignature GetSignature(uint functionIndex) => _signatures[(int)Function(functionIndex).TypeIndex];

    /// <summary>Translates a raw function index. Invalid binaries throw InvalidDataException; unsupported features return a diagnostic.</summary>
    public TranslationResult Translate(uint functionIndex, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var function = Function(functionIndex);
        if (function.End == 0)
        {
            var importDesc = !string.IsNullOrEmpty(function.ImportName)
                ? $"Method targets imported WebAssembly function '{function.ImportModule}::{function.ImportName}' with no body in the binary."
                : $"WebAssembly function #{functionIndex} has no body in the binary.";
            return new(TranslationStatus.NoBody, null, [new(0, importDesc)]);
        }

        var workspace = WasmTranslator.RentWorkspace();
        var translator = new WasmTranslator(
            this,
            _image,
            functionIndex,
            _imageBuffer.Array,
            _imageBuffer.Offset + (int)function.Start,
            _imageBuffer.Offset + (int)function.End,
            workspace,
            cancellationToken
        );
        try
        {
            return new(TranslationStatus.Translated, translator.Translate(), []);
        }
        catch (NotSupportedException ex)
        {
            return new(TranslationStatus.Unsupported, null, [new(translator.Address, ex.Message)]);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"WebAssembly function {functionIndex}, instruction address 0x{translator.Address:X}: {ex.Message}", ex);
        }
        finally
        {
            WasmTranslator.ReturnWorkspace(workspace);
        }
    }

    /// <summary>Translates a managed method after verifying its native parameter mapping.</summary>
    public TranslationResult Translate(MethodBase method, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckMethod(method);
        if (method.IsAbstract)
            return new(TranslationStatus.NoBody, null, []);
        var effectiveAddress = method.VirtualAddress;
        if (effectiveAddress is not { Start: > 0 } && GenericSubstitutionScope.Current is { } subst && ReferenceEquals(subst.OpenMethod, method))
            effectiveAddress = subst.ConcreteMethod.VirtualAddress;
        if (effectiveAddress is not { Start: > 0 })
        {
            var reason =
                (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.InternalCall) != 0
                    ? "InternalCall method has no compiled WebAssembly body in the binary."
                : (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.Runtime) != 0
                    ? "Runtime-implemented method has no compiled WebAssembly body in the binary."
                : "Method has no native code address in the binary (stripped or unreferenced).";
            return new(TranslationStatus.NoBody, null, [new(0, reason)]);
        }
        try
        {
            _ = BindParameters(method);
        }
        catch (NotSupportedException ex)
        {
            return new(TranslationStatus.Unsupported, null, [new(effectiveAddress.Value.Start, ex.Message)]);
        }
        return Translate(FunctionIndex(method), cancellationToken);
    }

    private void CheckMethod(MethodBase method)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (_model is null || !ReferenceEquals(method.Assembly.Model, _model))
            throw new ArgumentException("The method must belong to this Wasm frontend's reflection model.", nameof(method));
    }

    private uint FunctionIndex(MethodBase method)
    {
        var start = method.VirtualAddress?.Start ?? 0;
        if (start == 0 && GenericSubstitutionScope.Current is { } subst && ReferenceEquals(subst.OpenMethod, method))
            start = subst.ConcreteMethod.VirtualAddress?.Start ?? 0;
        if (start == 0 || !_functionsByAddress.TryGetValue(start, out var index))
            throw new InvalidDataException($"WebAssembly method '{method.Name}' does not start at a defined function body.");
        return index;
    }

    internal WasmReader.Function Function(uint index) =>
        index < _image.Functions.Count
            ? _image.Functions[(int)index]
            : throw new InvalidDataException($"WebAssembly function index {index} is outside the function table.");

    internal IrSignature Signature(uint index) =>
        index < _signatures.Length
            ? _signatures[(int)index]
            : throw new InvalidDataException($"WebAssembly type index {index} is outside the type section.");

    internal IrFunctionTarget Target(uint index)
    {
        var function = Function(index);
        ulong? address = function.End == 0 ? null : WasmReader.CodeAddressBase + function.Start;
        return new(
            index,
            address,
            function.ImportModule,
            function.ImportName,
            address.HasValue ? _methodsByAddress.GetValueOrDefault(address.Value, []) : []
        );
    }

    internal static IrType ValueType(byte type) =>
        type switch
        {
            0x7F => IrType.Int32,
            0x7E => IrType.Int64,
            0x7D => IrType.Float32,
            0x7C => IrType.Float64,
            0x7B => IrType.Vector128,
            0x70 => IrType.FunctionReference,
            0x6F => IrType.ExternalReference,
            >= 0x63 and <= 0x74 => throw new NotSupportedException($"WebAssembly extension value type 0x{type:X2} is not supported."),
            _ => throw new InvalidDataException($"Invalid WebAssembly value type 0x{type:X2}."),
        };
}
