using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using MethodBase = Il2CppInspector.Reflection.MethodBase;

namespace Il2CppInspector.Managed.Frontends.Wasm;

public sealed partial class WasmFrontend
{
    private readonly Lock _internalCallLock = new();
    private ImmutableDictionary<ulong, (IrFunctionTarget Target, ulong Resolver, ulong Name)> _internalCallCaches;

    /// <inheritdoc />
    public bool TryResolveInternalCallCache(ulong address, out IrFunctionTarget target, out ulong resolverIdentity, out ulong nameAddress)
    {
        lock (_internalCallLock)
            _internalCallCaches ??= IndexInternalCallCaches();
        if (_internalCallCaches.TryGetValue(address, out var binding))
        {
            (target, resolverIdentity, nameAddress) = binding;
            return true;
        }
        target = null;
        resolverIdentity = 0;
        nameAddress = 0;
        return false;
    }

    private ImmutableDictionary<ulong, (IrFunctionTarget, ulong, ulong)> IndexInternalCallCaches()
    {
        var result = ImmutableDictionary.CreateBuilder<ulong, (IrFunctionTarget, ulong, ulong)>();
        var conflicting = new HashSet<ulong>();
        if (_model is null)
            return result.ToImmutable();
        foreach (var method in _model.MethodsByDefinitionIndex)
        {
            AnalysisLog.CheckCancellation();
            if (
                (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) == 0
                || method.ContainsGenericParameters
                || method.VirtualAddress is not { Start: > 0 } va
                || !_functionsByAddress.TryGetValue(va.Start, out var index)
            )
                continue;
            var function = Function(index);
            if (function.End - function.Start > 1024)
                continue;
            var translated = Translate(method);
            if (translated.Status != TranslationStatus.Translated)
                continue;
            var body = MethodAnalysis.Simplify(translated.Body).Body;
            if (!TryMatchInternalCallWrapper(method, body, out var key, out var resolver, out var name))
                continue;
            var target = Target(index) with { ManagedMethods = [method] };
            if (result.TryGetValue(key, out var previous) && !ReferenceEquals(previous.Item1.ManagedMethods[0], method))
                conflicting.Add(key);
            result[key] = (target, resolver, name);
        }
        foreach (var address in conflicting)
            result.Remove(address);
        return result.ToImmutable();
    }

    /// <inheritdoc />
    public bool IsRuntimeInternalCallWrapper(MethodBase method, IrMethodBody body) =>
        (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0
        && method.VirtualAddress is { Start: > 0 } va
        && va.Start == body.Function.CodeAddress
        && TryMatchInternalCallWrapper(method, body, out _, out _, out _);

    private bool TryMatchInternalCallWrapper(
        MethodBase method,
        IrMethodBody body,
        out ulong address,
        out ulong resolverIdentity,
        out ulong nameAddress
    )
    {
        address = resolverIdentity = nameAddress = 0;
        if (body.Blocks.Length != 3)
            return false;
        var defs = new DefUseIndex(body);
        var entry = body.Blocks[0];
        if (
            entry.Terminator is not IrConditionalBranch { Condition: var tested, WhenTrue: var fast, WhenFalse: var slow }
            || defs.GetDefinition(tested).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } load
            || fast.Target == entry.Id
            || slow.Target == entry.Id
            || fast.Target == slow.Target
        )
            return false;
        var expression = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
        if (!expression.IsConstant || expression.Offset <= 0)
            return false;
        var initialize = body.Blocks.First(b => b.Id == slow.Target);
        var invoke = body.Blocks.First(b => b.Id == fast.Target);
        var calls = initialize.Instructions.OfType<IrDirectCall>().ToArray();
        var stores = initialize.Instructions.OfType<IrStore>().ToArray();
        if (
            calls is not [{ Arguments: [var name], Results: [var resolved] } resolver]
            || stores is not [var store]
            || store.Value != resolved
            || store.Access is not { MemoryIndex: 0, Width: 4 }
            || AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defs) != expression
            || defs.GetDefinition(name).Instruction is not IrConstant literal
            || !MatchesInternalCallName(literal.Bits, method)
            || entry.Instructions.Any(i => i is not IrConstant && i != load)
            || initialize.Instructions.Any(static i => i is not IrConstant and not IrDirectCall and not IrStore)
            || initialize.Terminator is not IrBranch { Edge: var initializedEdge }
            || initializedEdge.Target != fast.Target
            || invoke.Parameters is not [var functionPointer]
            || fast.Arguments is not [var cached]
            || cached != tested
            || initializedEdge.Arguments is not [var fresh]
            || fresh != resolved
            || invoke.Instructions is not [IrIndirectCall { TableIndex: 0 } call]
            || call.Slot != functionPointer
            || invoke.Terminator is not IrReturn ret
            || !ret.Values.SequenceEqual(call.Results)
        )
            return false;
        var abi = BindMethodSignature(method);
        var parameters = abi
            .Parameters.Select(static (binding, position) => (binding, position))
            .Where(static p => p.binding.Role != AbiParameterRole.MethodInfo)
            .ToArray();
        if (
            !call.Signature.Results.SequenceEqual(body.Signature.Results)
            || parameters.Length != call.Arguments.Length
            || parameters.Where((p, i) => call.Arguments[i] != entry.Parameters[p.position]).Any()
            || !call.Signature.Parameters.SequenceEqual(parameters.Select(static p => p.binding.NativeType))
        )
            return false;
        address = (ulong)expression.Offset;
        resolverIdentity = resolver.Target.Identity;
        nameAddress = literal.Bits;
        return true;
    }

    private bool MatchesInternalCallName(ulong address, MethodBase method)
    {
        if (!_image.TryMapVATR(address, out var offset))
            return false;
        var bytes = _imageBuffer.AsSpan((int)offset, Math.Min(1024, _imageBuffer.Count - (int)offset));
        var length = bytes.IndexOf((byte)0);
        if (length <= 0 || bytes[..length].ContainsAnyExceptInRange((byte)32, (byte)126))
            return false;
        var name = Encoding.ASCII.GetString(bytes[..length]);
        // IL2CPP takes the literal from Cecil's MethodReference.FullName, which
        // separates nested types with '/' in the owner and in parameter types.
        var prefix = method.DeclaringType.FullName.Replace('+', '/') + "::" + method.Name;
        if (name == prefix)
            return method.DeclaringType.DeclaredMethods.Count(m => m.Name == method.Name) == 1;
        return name
            == prefix + "(" + string.Join(",", method.DeclaredParameters.Select(static p => p.ParameterType.FullName.Replace('+', '/'))) + ")";
    }
}
