using System.Collections.Immutable;
using System.Reflection;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using MethodBase = Il2CppInspector.Reflection.MethodBase;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal sealed class NativeCallBoundaryRecoverer(IManagedFrontend frontend)
{
    private sealed record Boundary(IrFunctionTarget Wrapper, IrDirectCall NativeCall, AbiMethodSignature Signature);

    private readonly Lazy<ImmutableDictionary<ulong, ImmutableArray<Boundary>>> _boundaries = new(() => Index(frontend));

    public IrMethodBody Rewrite(IrMethodBody body, ImmutableArray<ManagedValueType> types, MethodBase callerMethod = null)
    {
        var callerIsCoreAssembly =
            callerMethod?.DeclaringType.Assembly.ShortName is "mscorlib" or "System.Private.CoreLib" or "System.Runtime" or "netstandard" or "System";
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
                        candidate.NativeCall.Target.CodeAddress != call.Target.CodeAddress
                        || !candidate.NativeCall.Signature.Parameters.SequenceEqual(call.Signature.Parameters)
                        || !candidate.NativeCall.Signature.Results.SequenceEqual(call.Signature.Results)
                    )
                        continue;
                    var method = candidate.Wrapper.ManagedMethods[0];
                    if (candidate.Wrapper.CodeAddress == body.Function.CodeAddress)
                    {
                        // ICF can merge a managed forwarding method with a runtime
                        // declaration. Only that distinct declaration breaks recursion.
                        if (
                            callerMethod is null
                            || ReferenceEquals(method.RootDefinition, callerMethod.RootDefinition)
                            || (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) == 0
                            || (callerMethod.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0
                            || !CanCallFoldedDeclaration(method, callerMethod, call, candidate.Signature, types)
                        )
                            continue;
                    }
                    if (callerIsCoreAssembly && method.DeclaringType.Namespace != "System")
                        continue;
                    var distance = 0;
                    if (!method.IsStatic)
                    {
                        var thisIndex = candidate.Signature.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0;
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
                    distance = distance * 4 + (method.IsPublic ? 0 : 2) + (method.DeclaringType.Namespace == "System" ? 0 : 1);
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

    private static bool CanCallFoldedDeclaration(
        MethodBase method,
        MethodBase caller,
        IrDirectCall call,
        AbiMethodSignature signature,
        ImmutableArray<ManagedValueType> types
    )
    {
        var sameAssembly = method.Assembly == caller.Assembly;
        if (method.IsPublic || method.DeclaringType == caller.DeclaringType || sameAssembly && (method.IsAssembly || method.IsFamilyOrAssembly))
            return true;
        if (
            !(method.IsFamily || method.IsFamilyOrAssembly || sameAssembly && method.IsFamilyAndAssembly)
            || !ManagedValueType.IsAssignableToClassOrInterface(caller.DeclaringType, method.DeclaringType)
        )
            return false;
        var thisIndex = signature.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0;
        return method.IsStatic
            || types[call.Arguments[thisIndex].Id].Type is { } receiver
                && ManagedValueType.IsAssignableToClassOrInterface(receiver, caller.DeclaringType);
    }

    public bool IsDirectRuntimeDeclaration(MethodBase method, IrMethodBody body, AbiMethodSignature abi)
    {
        if (
            (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) == 0
            || method.VirtualAddress is not { Start: > 0 } address
            || address.Start != body.Function.CodeAddress
            || !TryGetForwardedCall(body, out var native)
            || !ForwardsSignature(abi, native, body.Blocks[0])
        )
            return false;
        return _boundaries.Value.TryGetValue(native.Target.Identity, out var candidates)
            && candidates.Any(candidate =>
                candidate.Wrapper.CodeAddress == address.Start
                && candidate.Wrapper.ManagedMethods[0] == method
                && candidate.NativeCall.Target.CodeAddress == native.Target.CodeAddress
            );
    }

    private static bool TryGetForwardedCall(IrMethodBody body, out IrDirectCall native)
    {
        native = null;
        if (
            body.Blocks
                is not [
                    {
                        Parameters.IsEmpty: false,
                        Instructions: [IrDirectCall { Target.ManagedMethods.IsEmpty: true } call],
                        Terminator: IrReturn returned
                    } entry,
                ]
            || !returned.Values.SequenceEqual(call.Results)
            || !call.Arguments.SequenceEqual(entry.Parameters[..^1])
            || !call.Signature.Results.SequenceEqual(body.Signature.Results)
        )
            return false;
        native = call;
        return true;
    }

    private static bool ForwardsSignature(AbiMethodSignature abi, IrDirectCall call, IrBlock entry) =>
        abi.Parameters.Length == entry.Parameters.Length
        && abi.Parameters[^1].Role == AbiParameterRole.MethodInfo
        && abi.Parameters[..^1].Select(static p => p.NativeType).SequenceEqual(call.Signature.Parameters);

    private static ImmutableDictionary<ulong, ImmutableArray<Boundary>> Index(IManagedFrontend frontend)
    {
        var result = new Dictionary<ulong, List<Boundary>>();
        var visited = new HashSet<ulong>();
        foreach (var method in frontend.TypeModel.MethodsByDefinitionIndex)
        {
            AnalysisLog.CheckCancellation();
            var isIntrinsicMathWrapper = method.DeclaringType.FullName is "System.Math" or "System.MathF" or "UnityEngine.Mathf";
            if (
                (
                    (method.MethodImplementationFlags & MethodImplAttributes.InternalCall) == 0
                    && (method.Attributes & MethodAttributes.PinvokeImpl) == 0
                    && !isIntrinsicMathWrapper
                )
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
            if (!TryGetForwardedCall(body, out var nativeCall))
                continue;
            // ICF may fold public managed forwarding methods into an InternalCall wrapper.
            // Each alias must independently describe the same pass-through ABI.
            foreach (var alias in body.Function.ManagedMethods)
            {
                if (
                    alias.ContainsGenericParameters
                    || !frontend.TryDescribeCallSignature(alias, out var abi)
                    || !ForwardsSignature(abi, nativeCall, body.Blocks[0])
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
