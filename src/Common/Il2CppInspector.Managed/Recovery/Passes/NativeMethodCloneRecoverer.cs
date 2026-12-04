using System.Collections.Concurrent;
using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal sealed class NativeMethodCloneRecoverer(IManagedFrontend frontend, Il2CppRuntimeLayout layout)
{
    private readonly Lazy<Dictionary<string, List<MethodBase>>> _candidates = new(() => Index(frontend));
    private readonly ConcurrentDictionary<IrFunctionTarget, ImmutableArray<IrFunctionTarget>> _matches = new();
    private readonly ConcurrentDictionary<ulong, IrMethodBody> _bodies = new();

    internal IrMethodBody Rewrite(IrMethodBody body, ImmutableArray<ManagedValueType> types, MethodBase caller)
    {
        foreach (var block in body.Blocks)
        foreach (var call in block.Instructions.OfType<IrDirectCall>())
        {
            if (
                !call.Target.ManagedMethods.IsEmpty
                || frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out _)
                || !frontend.TryGetNativeBody(call.Target, out var native)
            )
                continue;
            var matches = _matches.GetOrAdd(call.Target, _ => Find(native));
            foreach (var target in matches)
            {
                var methods = target
                    .ManagedMethods.Where(m =>
                        m.RootDefinition != caller.RootDefinition
                        && IsTypeAccessible(m.DeclaringType, caller.DeclaringType)
                        && (
                            m.IsPublic
                            || m.DeclaringType == caller.DeclaringType
                            || m.Assembly == caller.Assembly && (m.IsAssembly || m.IsFamilyOrAssembly)
                        )
                    )
                    .ToImmutableArray();
                if (methods.IsEmpty || target.CodeAddress == body.Function.CodeAddress)
                    continue;
                var context = new IrValue(body.ValueCount, IrType.Int32);
                var replaced = call with
                {
                    Target = target with { ManagedMethods = methods },
                    Arguments = call.Arguments.Add(context),
                    Signature = call.Signature with { Parameters = call.Signature.Parameters.Add(IrType.Int32) },
                };
                var withContext = types.Add(ManagedValueType.Zero);
                if (ManagedTypePropagation.TryResolveDirectCallee(replaced, frontend, withContext.AsSpan()) is null)
                    continue;
                var callIndex = block.Instructions.IndexOf(call);
                var instructions = block.Instructions.SetItem(callIndex, replaced);
                instructions = instructions.Insert(callIndex, new IrConstant(call.Address, context, 0));
                return body with
                {
                    Blocks = body.Blocks.Replace(block, block with { Instructions = instructions }),
                    ValueCount = body.ValueCount + 1,
                };
            }
        }
        return body;
    }

    private ImmutableArray<IrFunctionTarget> Find(IrMethodBody native)
    {
        if (!_candidates.Value.TryGetValue(Key(native.Signature), out var candidates))
            return [];
        var normalized = Normalize(native);
        var addresses = native.Blocks.SelectMany(static b => b.Instructions.Select(static i => i.Address).Append(b.Terminator.Address)).ToArray();
        var length = addresses.Max() - addresses.Min();
        var matches = ImmutableArray.CreateBuilder<IrFunctionTarget>();
        foreach (var group in candidates.GroupBy(static c => c.VirtualAddress.Value.Start))
        {
            var representative = group.First();
            var range = representative.VirtualAddress.Value;
            var candidateLength = range.End - range.Start;
            if (candidateLength + 256 < length || candidateLength > length + 256)
                continue;
            AnalysisLog.CheckCancellation();
            var candidate = _bodies.GetOrAdd(
                range.Start,
                _ =>
                {
                    var translated = frontend.Translate(representative);
                    return translated.Status == TranslationStatus.Translated ? Normalize(MethodAnalysis.Simplify(translated.Body).Body) : null;
                }
            );
            if (candidate is null || !Equivalent(normalized, candidate))
                continue;
            matches.Add(candidate.Function with { ManagedMethods = [.. group] });
        }
        return matches.ToImmutable();
    }

    private IrMethodBody Normalize(IrMethodBody body)
    {
        body = MethodAnalysis.Simplify(GuardAndHelperRewriter.FoldLazyMetadataInitGuards(body, frontend, layout)).Body;
        // LLVM may inline a small native leaf in only one copy. Expand the same
        // verified instructions on both sides before comparing their effects.
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var stripped = body with
            {
                Blocks =
                [
                    .. body.Blocks.Select(static block =>
                        block with
                        {
                            Instructions =
                            [
                                .. block.Instructions.Select(static i =>
                                    i is IrDirectCall call ? call with { Target = call.Target with { ManagedMethods = [] } } : i
                                ),
                            ],
                        }
                    ),
                ],
            };
            var expanded = NativeLeafInliner.Rewrite(
                stripped,
                frontend,
                layout,
                [.. Enumerable.Repeat(ManagedValueType.Unresolved, stripped.ValueCount)]
            );
            if (ReferenceEquals(expanded, stripped))
                break;
            body = MethodAnalysis.Simplify(expanded).Body;
        }
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var uses = new DefUseIndex(body);
        return MethodAnalysis
            .Simplify(
                body with
                {
                    Blocks =
                    [
                        .. body.Blocks.Select(block =>
                            block with
                            {
                                Instructions =
                                [
                                    .. block.Instructions.Where(i =>
                                        i is not IrLoad { Access.MemoryIndex: 0 } load
                                        || !uses.GetUses(load.Result).IsEmpty
                                        || !constants.TryGetValue(load.Pointer.Id, out var pointer)
                                        || pointer > ulong.MaxValue - load.Access.Offset
                                        || !layout.IsMappedDataAddress(pointer + load.Access.Offset, load.Access.Width)
                                    ),
                                ],
                            }
                        ),
                    ],
                }
            )
            .Body;
    }

    private static bool IsTypeAccessible(TypeInfo type, TypeInfo caller)
    {
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            if (current == caller)
                return true;
            if (current.IsPublic || current.IsNestedPublic)
                continue;
            if (current.Assembly == caller.Assembly && (!current.IsNested || current.IsNestedAssembly || current.IsNestedFamORAssem))
                continue;
            for (var enclosing = caller.DeclaringType; enclosing is not null; enclosing = enclosing.DeclaringType)
                if (enclosing == current)
                    return true;
            return false;
        }
        return true;
    }

    private static Dictionary<string, List<MethodBase>> Index(IManagedFrontend frontend)
    {
        var result = new Dictionary<string, List<MethodBase>>();
        foreach (var method in frontend.TypeModel.MethodsByDefinitionIndex)
        {
            if (
                method.ContainsGenericParameters
                || method.VirtualAddress is not { Start: > 0 } range
                || range.End - range.Start > 4096
                || !frontend.TryDescribeCallSignature(method, out var signature)
                || signature.Parameters is not [.., { Role: AbiParameterRole.MethodInfo, NativeType: IrType.Int32 }]
            )
                continue;
            var native = new IrSignature(
                [.. signature.Parameters[..^1].Select(static p => p.NativeType)],
                signature.NativeReturnType is { } returned ? [returned] : []
            );
            var key = Key(native);
            if (!result.TryGetValue(key, out var list))
                result.Add(key, list = []);
            list.Add(method);
        }
        return result;
    }

    private static string Key(IrSignature signature) => string.Join(',', signature.Parameters) + ":" + string.Join(',', signature.Results);

    internal static bool Equivalent(IrMethodBody native, IrMethodBody managed)
    {
        if (
            managed.Signature.Parameters.Length != native.Signature.Parameters.Length + 1
            || !managed.Signature.Parameters[..^1].SequenceEqual(native.Signature.Parameters)
            || !managed.Signature.Results.SequenceEqual(native.Signature.Results)
        )
            return false;
        var nativeBlocks = native.Blocks.ToDictionary(static b => b.Id);
        var managedBlocks = managed.Blocks.ToDictionary(static b => b.Id);
        var blocks = new Dictionary<int, int>();
        var reverseBlocks = new HashSet<int>();
        var values = new Dictionary<int, IrValue>();
        var reverseValues = new HashSet<int>();
        var pending = new Queue<(IrBlock Native, IrBlock Managed)>();
        pending.Enqueue((native.Blocks[0], managed.Blocks[0]));
        var pairs = new List<(IrBlock Native, IrBlock Managed)>();
        while (pending.TryDequeue(out var pair))
        {
            var (left, right) = pair;
            if (blocks.TryGetValue(left.Id, out var mapped))
            {
                if (mapped != right.Id)
                    return false;
                continue;
            }
            if (!reverseBlocks.Add(right.Id))
                return false;
            blocks.Add(left.Id, right.Id);
            var parameters = right.Id == managed.Blocks[0].Id ? right.Parameters[..^1] : right.Parameters;
            if (!Bind(left.Parameters, parameters) || left.Instructions.Length != right.Instructions.Length)
                return false;
            for (var i = 0; i < left.Instructions.Length; i++)
                if (!Bind(IrSemantics.GetResults(left.Instructions[i]), IrSemantics.GetResults(right.Instructions[i])))
                    return false;
            var leftEdges = IrSemantics.GetEdges(left.Terminator);
            var rightEdges = IrSemantics.GetEdges(right.Terminator);
            if (leftEdges.Length != rightEdges.Length || left.Terminator.GetType() != right.Terminator.GetType())
                return false;
            for (var i = 0; i < leftEdges.Length; i++)
                pending.Enqueue((nativeBlocks[leftEdges[i].Target], managedBlocks[rightEdges[i].Target]));
            pairs.Add(pair);
        }
        foreach (var (left, right) in pairs)
        {
            for (var i = 0; i < left.Instructions.Length; i++)
                if (!SameInstruction(left.Instructions[i], right.Instructions[i]))
                    return false;
            if (!SameValues(IrSemantics.GetDirectTerminatorOperands(left.Terminator), IrSemantics.GetDirectTerminatorOperands(right.Terminator)))
                return false;
            if (left.Terminator is not (IrBranch or IrConditionalBranch or IrSwitch or IrReturn or IrTrap))
                return false;
            var leftEdges = IrSemantics.GetEdges(left.Terminator);
            var rightEdges = IrSemantics.GetEdges(right.Terminator);
            for (var i = 0; i < leftEdges.Length; i++)
                if (!SameValues(leftEdges[i].Arguments, rightEdges[i].Arguments))
                    return false;
        }
        return true;

        bool Bind(ImmutableArray<IrValue> left, ImmutableArray<IrValue> right)
        {
            if (left.Length != right.Length)
                return false;
            for (var i = 0; i < left.Length; i++)
            {
                if (left[i].Type != right[i].Type || !reverseValues.Add(right[i].Id) || !values.TryAdd(left[i].Id, right[i]))
                    return false;
            }
            return true;
        }
        bool SameValues(ImmutableArray<IrValue> left, ImmutableArray<IrValue> right) =>
            left.Length == right.Length
            && left.Select((value, i) => values.TryGetValue(value.Id, out var mapped) && mapped == right[i]).All(static same => same);
        static bool SameSignature(IrSignature left, IrSignature right) =>
            left.Parameters.SequenceEqual(right.Parameters) && left.Results.SequenceEqual(right.Results);
        static bool SameTarget(IrFunctionTarget left, IrFunctionTarget right) =>
            left.Identity == right.Identity
            && left.CodeAddress == right.CodeAddress
            && left.ImportModule == right.ImportModule
            && left.ImportName == right.ImportName;
        bool SameInstruction(IrInstruction left, IrInstruction right)
        {
            if (!SameValues(IrSemantics.GetOperands(left), IrSemantics.GetOperands(right)))
                return false;
            return (left, right) switch
            {
                (IrConstant a, IrConstant b) => a.Bits == b.Bits,
                (IrNumeric a, IrNumeric b) => a.Operation == b.Operation,
                (IrSelect, IrSelect) => true,
                (IrLoad a, IrLoad b) => a.Access == b.Access,
                (IrStore a, IrStore b) => a.Access == b.Access,
                (IrGlobalRead a, IrGlobalRead b) => a.Index == b.Index,
                (IrGlobalWrite a, IrGlobalWrite b) => a.Index == b.Index,
                (IrDirectCall a, IrDirectCall b) => a.IsTailCall == b.IsTailCall
                    && SameTarget(a.Target, b.Target)
                    && SameSignature(a.Signature, b.Signature),
                (IrIndirectCall a, IrIndirectCall b) => a.TableIndex == b.TableIndex
                    && a.IsTailCall == b.IsTailCall
                    && SameSignature(a.Signature, b.Signature),
                (IrStorage a, IrStorage b) => a.Operation == b.Operation && a.Index == b.Index && a.SecondaryIndex == b.SecondaryIndex,
                (IrFunctionAddress a, IrFunctionAddress b) => SameTarget(a.Target, b.Target),
                (IrIsNull, IrIsNull) => true,
                _ => false,
            };
        }
    }
}
