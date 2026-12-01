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
            if (body.Blocks.Length != 3)
                continue;
            var defs = new DefUseIndex(body);
            var entry = body.Blocks[0];
            if (
                entry.Terminator is not IrConditionalBranch { Condition: var tested, WhenTrue: var fast, WhenFalse: var slow }
                || defs.GetDefinition(tested).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } load
                || fast.Target == entry.Id
                || slow.Target == entry.Id
                || fast.Target == slow.Target
            )
                continue;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
            if (!address.IsConstant || address.Offset <= 0)
                continue;
            var initialize = body.Blocks.First(b => b.Id == slow.Target);
            var invoke = body.Blocks.First(b => b.Id == fast.Target);
            var calls = initialize.Instructions.OfType<IrDirectCall>().ToArray();
            var stores = initialize.Instructions.OfType<IrStore>().ToArray();
            if (
                calls is not [{ Arguments: [var name], Results: [var resolved] } resolver]
                || stores is not [var store]
                || store.Value != resolved
                || store.Access is not { MemoryIndex: 0, Width: 4 }
                || AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defs) != address
                || defs.GetDefinition(name).Instruction is not IrConstant literal
                || !MatchesInternalCallName(literal.Bits, method)
                || entry.Instructions.Any(static i => i is not IrConstant and not IrLoad)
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
                continue;
            var abi = BindMethodSignature(method);
            var parameters = abi
                .Parameters.Select(static (binding, position) => (binding, position))
                .Where(static p => p.binding.Role != AbiParameterRole.MethodInfo)
                .ToArray();
            if (
                parameters.Length != call.Arguments.Length
                || parameters.Where((p, i) => call.Arguments[i] != entry.Parameters[p.position]).Any()
                || !call.Signature.Parameters.SequenceEqual(parameters.Select(static p => p.binding.NativeType))
            )
                continue;
            var target = Target(index) with { ManagedMethods = [method] };
            var key = (ulong)address.Offset;
            if (result.TryGetValue(key, out var previous) && !ReferenceEquals(previous.Item1.ManagedMethods[0], method))
                conflicting.Add(key);
            result[key] = (target, resolver.Target.Identity, literal.Bits);
        }
        foreach (var address in conflicting)
            result.Remove(address);
        return result.ToImmutable();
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
        var prefix = method.DeclaringType.FullName + "::" + method.Name;
        return name == prefix
            || name == prefix + "(" + string.Join(",", method.DeclaredParameters.Select(static p => p.ParameterType.FullName)) + ")";
    }
}
