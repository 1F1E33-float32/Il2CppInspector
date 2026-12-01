using System.Collections.Immutable;
using System.Reflection;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal sealed class NativeCallBoundaryRecoverer(IManagedFrontend frontend)
{
    private sealed record Boundary(IrFunctionTarget Wrapper, IrDirectCall NativeCall, AbiMethodSignature Signature);

    private readonly Lazy<ImmutableDictionary<ulong, ImmutableArray<Boundary>>> _boundaries = new(() => Index(frontend));

    public IrMethodBody Rewrite(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var nextValue = body.ValueCount;
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>();
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                if (
                    instruction is not IrDirectCall { Target.ManagedMethods.IsEmpty: true } call
                    || !_boundaries.Value.TryGetValue(call.Target.Identity, out var candidates)
                )
                {
                    instructions.Add(instruction);
                    continue;
                }
                Boundary selected = null;
                var bestDistance = int.MaxValue;
                foreach (var candidate in candidates)
                {
                    if (
                        candidate.Wrapper.CodeAddress == body.Function.CodeAddress
                        || candidate.NativeCall.Target.CodeAddress != call.Target.CodeAddress
                        || !candidate.NativeCall.Signature.Parameters.SequenceEqual(call.Signature.Parameters)
                        || !candidate.NativeCall.Signature.Results.SequenceEqual(call.Signature.Results)
                    )
                        continue;
                    var method = candidate.Wrapper.ManagedMethods[0];
                    var distance = 0;
                    if (!method.IsStatic)
                    {
                        var thisIndex = candidate.Signature.UsesReturnBuffer ? 1 : 0;
                        var receiver = types[call.Arguments[thisIndex].Id];
                        if (receiver.Type is null)
                            continue;
                        var owner = receiver.Type;
                        while (owner is not null && !Il2CppRuntimeLayout.TypesMatch(owner, method.DeclaringType))
                        {
                            owner = owner.BaseType;
                            distance++;
                        }
                        if (owner is null)
                            continue;
                    }
                    distance = distance * 2 + (method.IsPublic ? 0 : 1);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        selected = candidate;
                    }
                    else if (distance == bestDistance)
                        selected = null;
                }
                if (selected is null)
                {
                    instructions.Add(instruction);
                    continue;
                }
                // The verified wrapper passes these exact operands through and only drops
                // MethodInfo. Restore the managed boundary, excluding the wrapper itself.
                var context = new IrValue(nextValue++, selected.Signature.Parameters[^1].NativeType);
                instructions.Add(new IrConstant(call.Address, context, 0));
                instructions.Add(
                    call with
                    {
                        Target = selected.Wrapper,
                        Signature = call.Signature with { Parameters = call.Signature.Parameters.Add(context.Type) },
                        Arguments = call.Arguments.Add(context),
                    }
                );
                changed = true;
            }
            blocks.Add(block with { Instructions = instructions.ToImmutable() });
        }
        return changed ? body with { Blocks = blocks.ToImmutable(), ValueCount = nextValue } : body;
    }

    private static ImmutableDictionary<ulong, ImmutableArray<Boundary>> Index(IManagedFrontend frontend)
    {
        var result = new Dictionary<ulong, List<Boundary>>();
        var visited = new HashSet<ulong>();
        foreach (var method in frontend.TypeModel.MethodsByDefinitionIndex)
        {
            AnalysisLog.CheckCancellation();
            if (
                (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) == 0
                || method.ContainsGenericParameters
                || method.VirtualAddress is not { Start: > 0 } address
                || address.End - address.Start > 64
                || !visited.Add(address.Start)
            )
                continue;
            var translated = frontend.Translate(method);
            if (translated.Status != TranslationStatus.Translated)
                continue;
            var body = MethodAnalysis.Simplify(translated.Body).Body;
            if (
                body.Blocks
                    is not [{ Instructions: [IrDirectCall { Target.ManagedMethods.IsEmpty: true } nativeCall], Terminator: IrReturn returned } entry]
                || !returned.Values.SequenceEqual(nativeCall.Results)
                || !nativeCall.Arguments.SequenceEqual(entry.Parameters[..^1])
                || !nativeCall.Signature.Results.SequenceEqual(body.Signature.Results)
            )
                continue;
            // ICF may fold public managed forwarding methods into an InternalCall wrapper.
            // Each alias must independently describe the same pass-through ABI.
            foreach (var alias in body.Function.ManagedMethods)
            {
                if (
                    alias.ContainsGenericParameters
                    || !frontend.TryDescribeCallSignature(alias, out var abi)
                    || abi.Parameters.Length != entry.Parameters.Length
                    || abi.Parameters[^1].Role != AbiParameterRole.MethodInfo
                    || !abi.Parameters[..^1].Select(static p => p.NativeType).SequenceEqual(nativeCall.Signature.Parameters)
                )
                    continue;
                if (!result.TryGetValue(nativeCall.Target.Identity, out var list))
                    result.Add(nativeCall.Target.Identity, list = []);
                list.Add(new(body.Function with { ManagedMethods = [alias] }, nativeCall, abi));
            }
        }
        return result.ToImmutableDictionary(static p => p.Key, static p => p.Value.ToImmutableArray());
    }
}
