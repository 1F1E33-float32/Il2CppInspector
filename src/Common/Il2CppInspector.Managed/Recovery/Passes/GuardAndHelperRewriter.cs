using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Simplification;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

/// <summary>Folds IL2CPP lazy metadata and static-constructor guards and lowers runtime helper calls into managed IR.</summary>
internal static partial class GuardAndHelperRewriter
{
    public static IrMethodBody Rewrite(
        IrMethodBody body,
        MethodBase currentMethod,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        AbiMethodSignature nativeSignature,
        ImmutableArray<ManagedValueType> entryTypes = default
    )
    {
        var working = UnwrapTrampolinesAndConstantIndirectCalls(body, frontend, layout);
        working = InternalCallRecoverer.Rewrite(working, currentMethod, frontend);
        working = FoldLazyMetadataInitGuards(working, frontend, layout);
        working = SpecializeMetadataJoins(working, layout);

        ImmutableArray<ManagedValueType> types;
        while (true)
        {
            types = ManagedTypePropagation.Analyze(working, currentMethod, frontend, layout, nativeSignature, entryTypes: entryTypes);
            var afterArguments = RecoverGenericArgumentAddresses(working, frontend, layout, types, nativeSignature);
            if (!ReferenceEquals(afterArguments, working))
            {
                working = afterArguments;
                continue;
            }
            var afterCopies = RecoverGenericArgumentCopies(working, layout, types);
            if (!ReferenceEquals(afterCopies, working))
            {
                working = afterCopies;
                continue;
            }
            var afterHierarchy = ClassHierarchyRecoverer.Rewrite(working, layout, types);
            if (!ReferenceEquals(afterHierarchy, working))
            {
                working = afterHierarchy;
                continue;
            }
            var afterInterface = InterfaceDispatchRecoverer.Rewrite(working, frontend, layout, types);
            if (!ReferenceEquals(afterInterface, working))
            {
                working = afterInterface;
                continue;
            }
            break;
        }
        working = FoldMethodMetadataGuards(working, frontend, layout, types);
        working = FoldStaticConstructorGuards(working, frontend, layout, types);

        types = ManagedTypePropagation.Analyze(working, currentMethod, frontend, layout, nativeSignature, entryTypes: entryTypes);
        working = FoldExactTypeChecks(working, frontend, layout, types);
        working = RecoverClassPointerComparisons(working, layout, types);
        working = RewriteHelpersInBlocks(working, frontend, layout, types);
        working = FoldInlinedArrayStoreChecks(working, frontend, layout, types);
        return FoldAssignableTypeChecks(working, types);
    }

    internal static IrMethodBody RefineCheckedReceivers(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var defs = BuildInstructionMap(body);
        ControlFlowGraph cfg = null;
        Dictionary<int, ulong> constants = null;
        DominatorTree dominators = null;
        DefUseIndex uses = null;
        foreach (var block in body.Blocks)
        {
            if (block.Terminator is not IrConditionalBranch branch)
                continue;
            constants ??= ManagedTypePropagation.BuildConstantMap(body);
            var (tested, trueWhenZero) = MatchZeroComparison(branch.Condition, defs, constants);
            var matchWhenTrue = !trueWhenZero;
            IrValue instance;
            TypeInfo target;
            IrValue? checkedValue = null;
            switch (defs.GetValueOrDefault(tested.Id))
            {
                case IrTypeCheck { Kind: IrTypeCheckKind.IsInst } check:
                    instance = check.Object;
                    target = check.TargetType;
                    checkedValue = check.Result;
                    break;
                case IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var a, var b] } comparison
                    when TryMatchExactTypeEquality(a, b, defs, out instance, out target)
                        || TryMatchExactTypeEquality(b, a, defs, out instance, out target):
                    matchWhenTrue = (comparison.Operation == IrNumericOperation.Equal) != trueWhenZero;
                    break;
                default:
                    continue;
            }
            if (
                target.IsValueType
                || target.IsInterface
                || target.IsGenericParameter
                || GetType(types, instance) is not { Kind: ManagedValueKind.ObjectReference, Type: { } source }
                || ReferenceEquals(source, target)
                || !ManagedValueType.IsAssignableToClassOrInterface(target, source)
            )
                continue;
            cfg ??= new ControlFlowGraph(body);
            if (!cfg.IsReachable(block.Id))
                continue;
            uses ??= new DefUseIndex(body);
            // Castclass accepts a null reference on a bypass edge as well as a
            // successful type check. Trace paths still admitting an unchecked
            // object, starting at its SSA definition (also on loop re-entry).
            var unproven = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(uses.GetDefinition(instance).BlockId);
            while (pending.TryPop(out var id))
            {
                if (!unproven.Add(id))
                    continue;
                if (cfg.GetBlock(id).Terminator is IrConditionalBranch condition)
                {
                    var (compared, nullOnTrue) = MatchZeroComparison(condition.Condition, defs, constants);
                    if ((id != block.Id || !matchWhenTrue) && !(compared == instance && nullOnTrue))
                        pending.Push(condition.WhenTrue.Target);
                    if ((id != block.Id || matchWhenTrue) && !(compared == instance && !nullOnTrue))
                        pending.Push(condition.WhenFalse.Target);
                }
                else
                    foreach (var edge in cfg.GetOutgoingEdges(id))
                        pending.Push(edge.TargetBlockId);
            }
            dominators ??= DominatorTree.Compute(cfg);
            var next = body.ValueCount;
            var blocks = body.Blocks.ToBuilder();
            var changed = false;
            var matchingEdge = matchWhenTrue ? branch.WhenTrue : branch.WhenFalse;
            if (checkedValue is { } proven && matchingEdge.Arguments.Contains(instance))
            {
                var edge = matchingEdge with { Arguments = [.. matchingEdge.Arguments.Select(v => v == instance ? proven : v)] };
                var index = cfg.GetBlockIndex(block.Id);
                blocks[index] = block with
                {
                    Terminator = branch with
                    {
                        WhenTrue = matchWhenTrue ? edge : branch.WhenTrue,
                        WhenFalse = matchWhenTrue ? branch.WhenFalse : edge,
                    },
                };
                changed = true;
            }
            for (var i = 0; i < blocks.Count; i++)
            {
                var dominated = blocks[i];
                if (!cfg.IsReachable(dominated.Id) || unproven.Contains(dominated.Id))
                    continue;
                var reuse = checkedValue.HasValue && dominators.StrictlyDominates(block.Id, dominated.Id);
                var typed = reuse ? checkedValue.Value : new IrValue(next, instance.Type);
                var instructions = dominated.Instructions.ToBuilder();
                var replaced = false;
                for (var j = 0; j < instructions.Count; j++)
                {
                    var instruction = instructions[j];
                    if (
                        instruction
                            is not (IrLoad or IrStore or IrIndirectCall or IrDirectCall or IrNumeric)
                                and not IrFieldLoad { FieldChain: [{ DeclaringType.FullName: "System.Delegate" }] }
                        || !IrSemantics.GetOperands(instruction).Contains(instance)
                    )
                        continue;
                    instructions[j] = IrSemantics.RewriteOperands(instruction, v => v == instance ? typed : v);
                    replaced = true;
                }
                var terminator = dominated.Terminator;
                if (IrSemantics.GetEdges(terminator).Any(e => e.Arguments.Contains(instance)))
                {
                    IrEdge Map(IrEdge edge) => edge with { Arguments = [.. edge.Arguments.Select(v => v == instance ? typed : v)] };
                    terminator = terminator switch
                    {
                        IrBranch forward => forward with { Edge = Map(forward.Edge) },
                        IrConditionalBranch conditional => conditional with
                        {
                            WhenTrue = Map(conditional.WhenTrue),
                            WhenFalse = Map(conditional.WhenFalse),
                        },
                        IrSwitch choice => choice with { Cases = [.. choice.Cases.Select(Map)], Default = Map(choice.Default) },
                        _ => terminator,
                    };
                    replaced = true;
                }
                if (!replaced)
                    continue;
                changed = true;
                if (!reuse)
                {
                    next++;
                    instructions.Insert(0, new IrTypeCheck(branch.Address, IrTypeCheckKind.CastClass, instance, target, typed));
                }
                blocks[i] = dominated with { Instructions = instructions.ToImmutable(), Terminator = terminator };
            }
            if (!changed)
                continue;
            return body with { Blocks = blocks.ToImmutable(), ValueCount = next };
        }
        return body;
    }

    private static IrMethodBody FoldAssignableTypeChecks(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var replacements = new Dictionary<int, IrValue>();
        foreach (var check in body.Blocks.SelectMany(static b => b.Instructions).OfType<IrTypeCheck>())
        {
            if (
                GetType(types, check.Object) is { Kind: ManagedValueKind.ObjectReference, Type: { IsGenericParameter: false } source }
                && !source.IsValueType
                && !check.TargetType.IsGenericParameter
                && ManagedValueType.IsAssignableToClassOrInterface(source, check.TargetType)
            )
                replacements.Add(check.Result.Id, check.Object);
        }
        if (replacements.Count == 0)
            return body;
        // A successful upcast preserves both object identity and null. Exact
        // allocation provenance is required earlier when resolving array klass
        // metadata, since an arbitrary object[] can hold a covariant string[].
        return body with
        {
            Blocks =
            [
                .. body.Blocks.Select(b =>
                    b with
                    {
                        Instructions =
                        [
                            .. b
                                .Instructions.Where(i => i is not IrTypeCheck check || !replacements.ContainsKey(check.Result.Id))
                                .Select(i => IrSemantics.RewriteOperands(i, Map)),
                        ],
                        Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                    }
                ),
            ],
        };
        IrValue Map(IrValue value)
        {
            while (replacements.TryGetValue(value.Id, out var original))
                value = original;
            return value;
        }
    }

    /// <summary>Removes <see cref="IrRuntimeClassInit"/> instructions whose target type is immediately initialized by an adjacent static access or allocation.</summary>
    public static IrMethodBody ElideRedundantClassInits(IrMethodBody body)
    {
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            var insts = block.Instructions;
            if (!insts.Any(static i => i is IrRuntimeClassInit))
            {
                blocks.Add(block);
                continue;
            }

            var filtered = ImmutableArray.CreateBuilder<IrInstruction>(insts.Length);
            for (var i = 0; i < insts.Length; i++)
            {
                if (insts[i] is IrRuntimeClassInit classInit && IsImpliedByFollowingInstruction(insts, i + 1, classInit.TargetType))
                {
                    changed = true;
                    continue;
                }
                filtered.Add(insts[i]);
            }
            blocks.Add(block with { Instructions = filtered.ToImmutable() });
        }
        return changed ? body with { Blocks = blocks.ToImmutable() } : body;
    }

    private static bool IsImpliedByFollowingInstruction(ImmutableArray<IrInstruction> insts, int startIndex, TypeInfo targetType)
    {
        for (var j = startIndex; j < insts.Length; j++)
        {
            var next = insts[j];
            switch (next)
            {
                case IrStaticFieldLoad sf when Il2CppRuntimeLayout.TypesMatch(sf.FieldChain[0].DeclaringType, targetType):
                case IrStaticFieldStore sfs when Il2CppRuntimeLayout.TypesMatch(sfs.FieldChain[0].DeclaringType, targetType):
                case IrStaticFieldAddress sfa when Il2CppRuntimeLayout.TypesMatch(sfa.FieldChain[0].DeclaringType, targetType):
                case IrNewObject no when Il2CppRuntimeLayout.TypesMatch(no.ObjectType, targetType):
                case IrManagedCall { DispatchKind: IrManagedCallKind.Static } mc
                    when Il2CppRuntimeLayout.TypesMatch(mc.Method.DeclaringType, targetType):
                case IrRuntimeClassInit dup when Il2CppRuntimeLayout.TypesMatch(dup.TargetType, targetType):
                    return true;
            }

            if (IrSemantics.HasSideEffects(next) || IrSemantics.MayTrap(next))
                return false;
        }
        return false;
    }

    private static IrMethodBody UnwrapTrampolinesAndConstantIndirectCalls(IrMethodBody body, IManagedFrontend frontend, Il2CppRuntimeLayout layout)
    {
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var hints = layout.HelperHints;
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);

        foreach (var block in body.Blocks)
        {
            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
            {
                if (
                    inst is IrDirectCall call
                    && call.Arguments.Length >= 1
                    && frontend.TryIdentifyHelper(call.Target, hints, out var helper)
                    && helper.Kind == RuntimeHelperKind.EmscriptenInvoke
                )
                {
                    var fnSlot = call.Arguments[0];
                    var innerArgs = call.Arguments[1..];
                    var innerSig = new IrSignature([.. innerArgs.Select(static a => a.Type)], [.. call.Results.Select(static r => r.Type)]);
                    if (constants.TryGetValue(fnSlot.Id, out var slotBits) && frontend.TryResolveIndirectTarget(0, slotBits, out var target))
                        insts.Add(new IrDirectCall(call.Address, target, innerSig, innerArgs, call.Results, call.IsTailCall));
                    else
                        insts.Add(new IrIndirectCall(call.Address, 0, fnSlot, innerSig, innerArgs, call.Results, call.IsTailCall));
                    changed = true;
                    continue;
                }

                if (
                    inst is IrIndirectCall icall
                    && constants.TryGetValue(icall.Slot.Id, out var constSlot)
                    && frontend.TryResolveIndirectTarget(icall.TableIndex, constSlot, out var directTarget)
                )
                {
                    insts.Add(new IrDirectCall(icall.Address, directTarget, icall.Signature, icall.Arguments, icall.Results, icall.IsTailCall));
                    changed = true;
                    continue;
                }

                insts.Add(inst);
            }
            blocks.Add(block with { Instructions = insts.ToImmutable() });
        }

        return changed ? body with { Blocks = blocks.ToImmutable() } : body;
    }

    private static IrMethodBody SpecializeMetadataJoins(IrMethodBody body, Il2CppRuntimeLayout layout)
    {
        var cfg = new ControlFlowGraph(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        DefUseIndex defs = null;
        foreach (var join in body.Blocks.Skip(1))
        {
            if (join.Parameters.IsEmpty || join.Instructions.Length is 0 or > 16 || join.Terminator is not (IrBranch or IrReturn))
                continue;
            var incoming = cfg.GetIncomingEdges(join.Id);
            if (incoming.Length is < 2 or > 8 || incoming.Any(e => e.SourceBlockId == join.Id))
                continue;
            // LLVM can share the same metadata loader between switch arms. The
            // runtime handle is constant on each edge, but has no single CLR type.
            var consumesMetadata = false;
            foreach (var load in join.Instructions.OfType<IrLoad>())
            {
                if (load.Access.MemoryIndex != 0 || load.Access.Width != layout.PointerSize)
                    continue;
                var index = join.Parameters.IndexOf(load.Pointer);
                if (index < 0)
                    continue;
                // Tail merging also shares hierarchy lookups whose object, class,
                // and target depth came from distinct checked predecessor paths.
                // Clone the lookup to expose those correlated SSA definitions.
                if (
                    load.Access.Offset == layout.ClassHierarchyLayout.Hierarchy
                        && join.Instructions.Any(static i => i is IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual })
                    || load.Access.Offset == 0
                        && incoming.All(e =>
                            constants.TryGetValue(e.Edge.Arguments[index].Id, out var bits) && layout.TryGetMetadataUsage(bits, out _)
                        )
                )
                {
                    consumesMetadata = true;
                    break;
                }
            }
            if (!consumesMetadata)
                continue;
            defs ??= new DefUseIndex(body);
            if (
                join
                    .Parameters.Concat(join.Instructions.SelectMany(static i => IrSemantics.GetResults(i).AsEnumerable()))
                    .Any(v => defs.GetUses(v).Any(use => use.BlockId != join.Id))
            )
                continue;
            var blocks = body.Blocks.ToBuilder();
            var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
            var nextValue = body.ValueCount;
            foreach (var sourceId in incoming.Select(static e => e.SourceBlockId).Distinct())
            {
                var sourceIndex = cfg.GetBlockIndex(sourceId);
                var source = blocks[sourceIndex];
                IrEdge Clone(IrEdge edge)
                {
                    if (edge.Target != join.Id)
                        return edge;
                    var map = new Dictionary<int, IrValue>();
                    for (var i = 0; i < join.Parameters.Length; i++)
                        map[join.Parameters[i].Id] = edge.Arguments[i];
                    IrValue Operand(IrValue v) => map.GetValueOrDefault(v.Id, v);
                    IrValue Result(IrValue v) => map[v.Id] = new(nextValue++, v.Type);
                    var id = nextBlock++;
                    blocks.Add(
                        new(
                            id,
                            [],
                            [.. join.Instructions.Select(i => IrSemantics.RewriteResults(IrSemantics.RewriteOperands(i, Operand), Result))],
                            IrSemantics.RewriteTerminator(join.Terminator, Operand)
                        )
                    );
                    return new(id, []);
                }
                blocks[sourceIndex] = source with
                {
                    Terminator = source.Terminator switch
                    {
                        IrBranch b => b with { Edge = Clone(b.Edge) },
                        IrConditionalBranch b => b with { WhenTrue = Clone(b.WhenTrue), WhenFalse = Clone(b.WhenFalse) },
                        IrSwitch s => s with { Cases = [.. s.Cases.Select(Clone)], Default = Clone(s.Default) },
                        _ => source.Terminator,
                    },
                };
            }
            blocks.RemoveAt(cfg.GetBlockIndex(join.Id));
            return body with { Blocks = blocks.ToImmutable(), ValueCount = nextValue };
        }
        return body;
    }

    internal static IrMethodBody FoldLazyMetadataInitGuards(IrMethodBody body, IManagedFrontend frontend, Il2CppRuntimeLayout layout)
    {
        var cfg = new ControlFlowGraph(body);
        DefUseIndex uses = null;
        var defs = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var hints = layout.HelperHints;
        var modifiedBlocks = body.Blocks.ToArray();
        var anyFolded = false;

        for (var bIdx = 0; bIdx < modifiedBlocks.Length; bIdx++)
        {
            var block = modifiedBlocks[bIdx];
            if (!cfg.IsReachable(block.Id) || block.Terminator is not IrConditionalBranch condBranch)
                continue;

            var (testedValue, trueWhenZero) = MatchZeroComparison(condBranch.Condition, defs, constants);

            var masked = false;
            if (defs.GetValueOrDefault(testedValue.Id) is IrNumeric { Operation: IrNumericOperation.And, Inputs: [var left, var right] })
            {
                if (constants.GetValueOrDefault(right.Id) == 1)
                    testedValue = left;
                else if (constants.GetValueOrDefault(left.Id) == 1)
                    testedValue = right;
                else
                    continue;
                masked = true;
            }
            var flagLoad = defs.GetValueOrDefault(testedValue.Id) as IrLoad;
            ulong flagAddress;
            if (
                flagLoad is not { Access.Width: 1 or 4 }
                || !TryGetConstantAddress(flagLoad.Pointer, flagLoad.Access.Offset, constants, out flagAddress)
            )
            {
                if (
                    !TryMatchJoinedMetadataFlag(
                        condBranch.Condition,
                        cfg,
                        uses ??= new(body),
                        defs,
                        constants,
                        out flagLoad,
                        out flagAddress,
                        out trueWhenZero
                    )
                )
                    continue;
            }

            var initEdge = trueWhenZero ? condBranch.WhenTrue : condBranch.WhenFalse;
            var fastEdge = trueWhenZero ? condBranch.WhenFalse : condBranch.WhenTrue;
            if (initEdge.Target == fastEdge.Target || initEdge.Target == block.Id)
                continue;

            var initBlock = modifiedBlocks[cfg.GetBlockIndex(initEdge.Target)];
            if (
                masked
                || cfg.GetPredecessorIds(initEdge.Target).Length != 1
                || initBlock.Terminator is IrBranch next && next.Edge.Target != fastEdge.Target
            )
            {
                if (
                    flagLoad.Access is not { MemoryIndex: 0, Width: 1 }
                    || !IsForwardedMetadataInit(cfg, initEdge, fastEdge, flagAddress, frontend, layout, constants)
                )
                    continue;
            }
            else if (
                !IsPureMetadataInitBlock(block, initBlock, fastEdge, flagAddress, frontend, hints, constants)
                && !(
                    flagLoad.Access.Width == 1
                    && layout.IsMappedDataAddress(flagAddress, 1)
                    && !layout.TryGetMetadataUsage(flagAddress, out _)
                    && HasLeadingMetadataInitPrefix(initBlock, flagAddress, frontend, layout, hints, constants)
                )
            )
                continue;

            modifiedBlocks[bIdx] = block with { Terminator = new IrBranch(condBranch.Address, fastEdge) };
            anyFolded = true;
        }

        if (!anyFolded)
            return body;

        var updated = body with { Blocks = [.. modifiedBlocks] };
        updated = CfgSimplifier.Simplify(updated);
        updated = DeadCodeEliminator.Eliminate(updated);
        return updated;
    }

    private static bool TryMatchJoinedMetadataFlag(
        IrValue condition,
        ControlFlowGraph cfg,
        DefUseIndex uses,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        out IrLoad load,
        out ulong address,
        out bool trueWhenZero
    )
    {
        IrLoad matchedLoad = null;
        ulong matchedAddress = 0;
        bool? inversion = null;
        var visited = new HashSet<(int, bool)>();
        var valid = Match(condition, false) && matchedLoad is not null;
        load = matchedLoad;
        address = matchedAddress;
        trueWhenZero = inversion == true;
        return valid;

        bool Match(IrValue value, bool invert)
        {
            if (visited.Count > 32)
                return false;
            if (!visited.Add((value.Id, invert)))
                return true;
            if (constants.TryGetValue(value.Id, out var bits))
                return bits is 0 or 1;
            var (tested, negated) = MatchZeroComparison(value, defs, constants);
            if (tested != value)
                return Match(tested, invert != negated);
            var definition = uses.GetDefinition(value);
            if (definition.Kind == ValueDefinitionKind.BlockParameter)
            {
                var block = cfg.GetBlock(definition.BlockId);
                var index = block.Parameters.IndexOf(value);
                return cfg.GetIncomingEdges(block.Id).All(edge => Match(edge.Edge.Arguments[index], invert));
            }
            if (
                definition.Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 1 } } flag
                || !TryGetConstantAddress(flag.Pointer, flag.Access.Offset, constants, out var pointer)
            )
                return false;
            if (matchedLoad is not null)
                return pointer == matchedAddress && invert == inversion;
            matchedLoad = flag;
            matchedAddress = pointer;
            inversion = invert;
            return true;
        }
    }

    private static bool IsForwardedMetadataInit(
        ControlFlowGraph cfg,
        IrEdge edge,
        IrEdge fast,
        ulong flagAddress,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        Dictionary<int, ulong> constants
    )
    {
        if (!layout.IsMappedDataAddress(flagAddress) || layout.TryGetMetadataUsage(flagAddress, out _))
            return false;
        var arguments = edge.Arguments;
        var initialized = false;
        var setFlag = false;
        // Inlined guards may share the initialization call and flag store. Bind
        // parameters on this edge before comparing the guard and continuation.
        for (var depth = 0; depth < 3 && edge.Target != fast.Target; depth++)
        {
            var block = cfg.GetBlock(edge.Target);
            if (block.Terminator is not IrBranch exit)
                return false;
            IrValue Bind(IrValue value)
            {
                var index = block.Parameters.IndexOf(value);
                return index < 0 ? value : arguments[index];
            }
            foreach (var inst in block.Instructions)
            {
                switch (inst)
                {
                    case IrConstant:
                        break;
                    case IrDirectCall { Arguments: [var slot], Results.IsEmpty: true } call
                        when !setFlag
                            && constants.TryGetValue(Bind(slot).Id, out var address)
                            && layout.TryGetMetadataUsage(address, out _)
                            && frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
                            && helper.Kind == RuntimeHelperKind.InitializeRuntimeMetadata:
                        initialized = true;
                        break;
                    case IrStore { Access: { MemoryIndex: 0, Width: 1, Offset: 0 } } store
                        when initialized
                            && !setFlag
                            && constants.TryGetValue(Bind(store.Pointer).Id, out var flag)
                            && flag == flagAddress
                            && constants.GetValueOrDefault(Bind(store.Value).Id) == 1:
                        setFlag = true;
                        break;
                    default:
                        return false;
                }
            }
            arguments = [.. exit.Edge.Arguments.Select(Bind)];
            edge = exit.Edge;
        }
        if (!setFlag || edge.Target != fast.Target)
            return false;
        for (var i = 0; i < arguments.Length; i++)
        {
            if (
                arguments[i] != fast.Arguments[i]
                && !(constants.TryGetValue(arguments[i].Id, out var a) && constants.TryGetValue(fast.Arguments[i].Id, out var b) && a == b)
            )
                return false;
        }
        return true;
    }

    private static bool IsPureMetadataInitBlock(
        IrBlock guardBlock,
        IrBlock initBlock,
        IrEdge fastEdge,
        ulong flagAddress,
        IManagedFrontend frontend,
        in RuntimeHelperLayoutHints hints,
        Dictionary<int, ulong> constants
    )
    {
        if (initBlock.Terminator is not IrBranch { Edge: var initExit })
            return false;

        var callsInitHelper = false;
        var setsFlag = false;
        var reloadedValues = new Dictionary<int, IrInstruction>();
        foreach (var inst in initBlock.Instructions)
        {
            switch (inst)
            {
                case IrConstant:
                case IrNumeric n when !IrSemantics.MayTrap(n):
                    continue;

                case IrLoad ld when TryGetConstantAddress(ld.Pointer, ld.Access.Offset, constants, out _):
                    continue;

                case IrDirectCall call
                    when frontend.TryIdentifyHelper(call.Target, hints, out var helper) && helper.Kind == RuntimeHelperKind.InitializeRuntimeMetadata:
                    callsInitHelper = true;
                    continue;

                case IrStore st
                    when TryGetConstantAddress(st.Pointer, st.Access.Offset, constants, out var storeAddr)
                        && storeAddr == flagAddress
                        && constants.TryGetValue(st.Value.Id, out var storedVal)
                        && storedVal == 1:
                    setsFlag = true;
                    continue;

                case IrFieldLoad fieldLoad:
                    reloadedValues[fieldLoad.Result.Id] = fieldLoad;
                    continue;

                case IrStaticFieldLoad staticLoad:
                    reloadedValues[staticLoad.Result.Id] = staticLoad;
                    continue;

                case IrSlotLoad slotLoad:
                    reloadedValues[slotLoad.Result.Id] = slotLoad;
                    continue;

                default:
                    return false;
            }
        }
        if (!callsInitHelper && !setsFlag)
            return false;

        if (reloadedValues.Count > 0)
        {
            if (initExit.Target != fastEdge.Target || initExit.Arguments.Length != fastEdge.Arguments.Length)
                return false;
            foreach (var reloadedId in reloadedValues.Keys)
            {
                if (!initExit.Arguments.Any(a => a.Id == reloadedId))
                    return false;
            }
            for (var i = 0; i < initExit.Arguments.Length; i++)
            {
                if (
                    reloadedValues.TryGetValue(initExit.Arguments[i].Id, out var reload)
                    && !MatchesGuardBlockValue(guardBlock, reload, fastEdge.Arguments[i])
                )
                    return false;
            }
        }

        return true;
    }

    private static bool HasLeadingMetadataInitPrefix(
        IrBlock initBlock,
        ulong flagAddress,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        in RuntimeHelperLayoutHints hints,
        Dictionary<int, ulong> constants
    )
    {
        if (!initBlock.Parameters.IsEmpty)
            return false;
        var sawInitHelper = false;
        foreach (var inst in initBlock.Instructions)
        {
            switch (inst)
            {
                case IrConstant:
                case IrNumeric n when !IrSemantics.MayTrap(n):
                    continue;

                case IrLoad ld
                    when TryGetConstantAddress(ld.Pointer, ld.Access.Offset, constants, out var ldAddr)
                        && layout.IsMappedDataAddress(ldAddr, ld.Access.Width):
                    continue;

                case IrDirectCall call
                    when frontend.TryIdentifyHelper(call.Target, hints, out var helper) && helper.Kind == RuntimeHelperKind.InitializeRuntimeMetadata:
                    sawInitHelper = true;
                    continue;

                case IrStore { Access.Width: 1 } st
                    when TryGetConstantAddress(st.Pointer, st.Access.Offset, constants, out var storeAddr)
                        && storeAddr == flagAddress
                        && constants.TryGetValue(st.Value.Id, out var storedVal)
                        && storedVal == 1:
                    return sawInitHelper;

                default:
                    return false;
            }
        }
        return false;
    }

    private static bool MatchesGuardBlockValue(IrBlock guardBlock, IrInstruction reload, IrValue expected)
    {
        for (var i = guardBlock.Instructions.Length - 1; i >= 0; i--)
        {
            var inst = guardBlock.Instructions[i];
            switch (reload)
            {
                case IrFieldLoad fl:
                    if (inst is IrFieldStore fs)
                    {
                        if (fs.Instance == fl.Instance && fs.FieldChain.SequenceEqual(fl.FieldChain))
                            return fs.Value == expected;
                        if (HasDisjointFieldChain(fs.FieldChain, fl.FieldChain))
                            continue;
                    }
                    if (inst is IrFieldLoad prevFl && prevFl.Instance == fl.Instance && prevFl.FieldChain.SequenceEqual(fl.FieldChain))
                        return prevFl.Result == expected;
                    if (inst is IrStaticFieldStore or IrSlotStore)
                        continue;
                    break;

                case IrStaticFieldLoad sfl:
                    if (inst is IrStaticFieldStore sfs)
                    {
                        if (sfs.FieldChain.SequenceEqual(sfl.FieldChain))
                            return sfs.Value == expected;
                        if (
                            !Il2CppRuntimeLayout.TypesMatch(sfs.FieldChain[0].DeclaringType, sfl.FieldChain[0].DeclaringType)
                            || HasDisjointFieldChain(sfs.FieldChain, sfl.FieldChain)
                        )
                            continue;
                    }
                    if (inst is IrStaticFieldLoad prevSfl && prevSfl.FieldChain.SequenceEqual(sfl.FieldChain))
                        return prevSfl.Result == expected;
                    if (inst is IrFieldStore or IrSlotStore)
                        continue;
                    break;

                case IrSlotLoad sl:
                    if (inst is IrSlotStore ss)
                    {
                        if (ss.SlotIndex == sl.SlotIndex)
                            return ss.Value == expected;
                        continue;
                    }
                    if (inst is IrSlotLoad prevSl && prevSl.SlotIndex == sl.SlotIndex)
                        return prevSl.Result == expected;
                    if (inst is IrFieldStore or IrStaticFieldStore)
                        continue;
                    break;
            }
            if (IrSemantics.HasSideEffects(inst))
                return false;
        }
        return false;

        static bool HasDisjointFieldChain(ImmutableArray<FieldInfo> left, ImmutableArray<FieldInfo> right)
        {
            var min = Math.Min(left.Length, right.Length);
            for (var k = 0; k < min; k++)
            {
                if (left[k] == right[k])
                    continue;
                var declaring = left[k].DeclaringType;
                if (declaring.IsGenericType)
                    declaring = declaring.GetGenericTypeDefinition();
                return (declaring.Attributes & System.Reflection.TypeAttributes.LayoutMask) != System.Reflection.TypeAttributes.ExplicitLayout;
            }
            return false;
        }
    }

    private static IrMethodBody FoldExactTypeChecks(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        var defs = BuildInstructionMap(body);
        var cfg = new ControlFlowGraph(body);
        var blocks = body.Blocks.ToArray();
        var nextId = body.ValueCount;
        var changed = false;
        for (var i = 0; i < blocks.Length; i++)
        {
            var block = blocks[i];
            if (
                block.Terminator is not IrConditionalBranch branch
                || defs.GetValueOrDefault(branch.Condition.Id)
                    is not IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var left, var right] } comparison
            )
                continue;
            var failure = comparison.Operation == IrNumericOperation.Equal ? branch.WhenFalse : branch.WhenTrue;
            var success = comparison.Operation == IrNumericOperation.Equal ? branch.WhenTrue : branch.WhenFalse;
            if (
                cfg.GetBlock(failure.Target)
                is not { Instructions.IsEmpty: true, Terminator: IrThrowRuntimeException { Kind: RuntimeExceptionKind.InvalidCast } }
            )
                continue;
            // A preceding type check can prove both operands name the same class before
            // the inlined unbox compares its immutable element_class pointers.
            if (
                defs.GetValueOrDefault(left.Id) is IrLoad lhs
                && defs.GetValueOrDefault(right.Id) is IrLoad rhs
                && IsPointerLoad(lhs, layout.HelperHints.ClassElementClassOffset)
                && IsPointerLoad(rhs, layout.HelperHints.ClassElementClassOffset)
                && GetType(types, lhs.Pointer) is { IsExactClassPointer: true, Type: { } lhsType }
                && GetType(types, rhs.Pointer) is { IsExactClassPointer: true, Type: { } rhsType }
                && Il2CppRuntimeLayout.TypesMatch(lhsType, rhsType)
            )
            {
                blocks[i] = block with { Terminator = new IrBranch(branch.Address, success) };
                changed = true;
                continue;
            }
            // IL2CPP checks the two Il2CppClass::element_class pointers before
            // unboxing a struct. CLR unbox checks the type and returns its byref.
            var successIndex = cfg.GetBlockIndex(success.Target);
            var continuation = blocks[successIndex];
            if (cfg.GetIncomingEdges(success.Target).Length == 1 && successIndex != i)
            {
                var unboxIndex = -1;
                for (var n = 0; n < continuation.Instructions.Length; n++)
                {
                    IrValue boxed;
                    IrValue result;
                    TypeInfo recoveredType = null;
                    switch (continuation.Instructions[n])
                    {
                        case IrDirectCall { Arguments: [var receiver], Results: [var address] } call
                            when frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
                                && helper.Kind == RuntimeHelperKind.ObjectUnbox:
                            boxed = receiver;
                            result = address;
                            break;
                        case IrUnbox { UnboxAny: false } unbox:
                            boxed = unbox.Object;
                            result = unbox.Result;
                            recoveredType = unbox.ValueType;
                            break;
                        default:
                            continue;
                    }
                    if (
                        (CheckedUnbox(left, right, boxed) ?? CheckedUnbox(right, left, boxed)) is not { } unboxedType
                        || recoveredType is not null && !Il2CppRuntimeLayout.TypesMatch(recoveredType, unboxedType)
                    )
                        continue;
                    // The check can throw before other loads or calls on the success edge.
                    // Put the managed unbox at the guard, where the object already dominates.
                    blocks[i] = block with
                    {
                        Instructions = block.Instructions.Add(new IrUnbox(branch.Address, unboxedType, boxed, false, result)),
                        Terminator = new IrBranch(branch.Address, success),
                    };
                    unboxIndex = n;
                    break;
                }
                if (unboxIndex >= 0)
                {
                    blocks[successIndex] = continuation with { Instructions = continuation.Instructions.RemoveAt(unboxIndex) };
                    changed = true;
                    continue;
                }
            }
            if (!Match(left, right, out var instance, out var type) && !Match(right, left, out instance, out type))
                continue;
            // Exact class equality is equivalent to castclass only for a sealed
            // reference type. Null bypasses are preserved by the surrounding CFG.
            var cast = new IrValue(nextId++, instance.Type);
            blocks[i] = block with
            {
                Instructions = block.Instructions.Add(new IrTypeCheck(branch.Address, IrTypeCheckKind.CastClass, instance, type, cast)),
                Terminator = new IrBranch(branch.Address, success),
            };
            changed = true;
        }
        return changed ? body with { Blocks = [.. blocks], ValueCount = nextId } : body;

        TypeInfo CheckedUnbox(IrValue expected, IrValue actual, IrValue boxed)
        {
            var offset = layout.HelperHints.ClassElementClassOffset;
            if (
                defs.GetValueOrDefault(expected.Id) is not IrLoad expectedElement
                || defs.GetValueOrDefault(actual.Id) is not IrLoad actualElement
                || !IsPointerLoad(expectedElement, offset)
                || !IsPointerLoad(actualElement, offset)
                || defs.GetValueOrDefault(actualElement.Pointer.Id) is not IrLoad objectClass
                || !IsPointerLoad(objectClass, 0)
                || objectClass.Pointer != boxed
                || GetType(types, boxed).Kind != ManagedValueKind.ObjectReference
                || GetType(types, expectedElement.Pointer) is not { IsExactClassPointer: true, Type: { } target }
                || !target.IsValueType
                || target.FullName == "System.Void"
                || target.IsGenericParameter
                || target.FullName == "System.Nullable`1"
            )
                return null;
            return target;
        }

        bool IsPointerLoad(IrLoad load, int offset) =>
            load.Access.MemoryIndex == 0 && load.Access.Offset == offset && load.Access.Width == layout.PointerSize;

        bool Match(IrValue exact, IrValue actual, out IrValue instance, out TypeInfo type)
        {
            instance = default;
            type = null;
            if (
                GetType(types, exact)
                    is not { Kind: ManagedValueKind.ClassPointer, IsExactClassPointer: true, Type: { IsSealed: true, IsValueType: false } targetType }
                || defs.GetValueOrDefault(actual.Id) is not IrLoad { Access: { MemoryIndex: 0, Offset: 0 }, Pointer: var obj } load
                || load.Access.Width != layout.PointerSize
                || GetType(types, obj).Kind != ManagedValueKind.ObjectReference
            )
                return false;
            instance = obj;
            type = targetType;
            return true;
        }
    }

    private static IrMethodBody RecoverClassPointerComparisons(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
    {
        var getType = layout.SystemObjectType.DeclaredMethods.FirstOrDefault(static m =>
            m.Name == "GetType" && !m.IsStatic && m.DeclaredParameters.Count == 0
        );
        if (getType is null)
            return body;
        var defs = BuildInstructionMap(body);
        var next = body.ValueCount;
        var objectTypes = new Dictionary<int, IrManagedCall>();
        var comparisons = new Dictionary<int, (IrTypeToken Token, IrNumeric Comparison)>();
        foreach (var comparison in body.Blocks.SelectMany(static b => b.Instructions).OfType<IrNumeric>())
        {
            if (
                comparison.Operation is not (IrNumericOperation.Equal or IrNumericOperation.NotEqual)
                || comparison.Inputs is not [var left, var right]
            )
                continue;
            if (!Match(left, right, out var load, out var targetType) && !Match(right, left, out load, out targetType))
                continue;
            if (!objectTypes.TryGetValue(load.Result.Id, out var call))
            {
                call = new IrManagedCall(
                    load.Address,
                    IrManagedCallKind.Virtual,
                    getType,
                    load.Pointer,
                    [],
                    new IrValue(next++, load.Result.Type),
                    false
                );
                objectTypes.Add(load.Result.Id, call);
            }
            var token = new IrTypeToken(comparison.Address, targetType, true, new(next++, load.Result.Type));
            comparisons.Add(comparison.Result.Id, (token, comparison with { Inputs = [call.Result.Value, token.Result] }));
        }
        if (comparisons.Count == 0)
            return body;

        // Keep GetType at the original object-header read: a null receiver must
        // still throw before any intervening side effects. Exact equality must
        // also reject derived classes, unlike an isinst test on an unsealed type.
        return body with
        {
            ValueCount = next,
            Blocks =
            [
                .. body.Blocks.Select(block =>
                    block with
                    {
                        Instructions =
                        [
                            .. block.Instructions.SelectMany(instruction =>
                                instruction switch
                                {
                                    IrLoad load when objectTypes.TryGetValue(load.Result.Id, out var call) => new IrInstruction[]
                                    {
                                        instruction,
                                        call,
                                    },
                                    IrNumeric numeric when comparisons.TryGetValue(numeric.Result.Id, out var replacement) =>
                                    [
                                        replacement.Token,
                                        replacement.Comparison,
                                    ],
                                    _ => [instruction],
                                }
                            ),
                        ],
                    }
                ),
            ],
        };

        bool Match(IrValue actual, IrValue exact, out IrLoad load, out TypeInfo type)
        {
            load = null;
            type = null;
            if (
                GetType(types, exact) is not { Kind: ManagedValueKind.ClassPointer, IsExactClassPointer: true, Type: { } target }
                || defs.GetValueOrDefault(actual.Id) is not IrLoad { Access: { MemoryIndex: 0, Offset: 0, SignExtend: false } } candidate
                || candidate.Access.Width != layout.PointerSize
                || GetType(types, candidate.Pointer).Kind != ManagedValueKind.ObjectReference
            )
                return false;
            load = candidate;
            type = target;
            return true;
        }
    }

    internal static IrMethodBody FoldMethodMetadataGuards(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        var defs = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var cfg = new ControlFlowGraph(body);
        var changed = false;
        var blocks = body.Blocks.ToArray();
        for (var i = 0; i < blocks.Length; i++)
        {
            var block = blocks[i];
            if (block.Terminator is not IrConditionalBranch branch)
                continue;
            var (tested, trueWhenZero) = MatchZeroComparison(branch.Condition, defs, constants);
            if (
                defs.GetValueOrDefault(tested.Id) is not IrLoad load
                || load.Access.MemoryIndex != 0
                || load.Access.Width != layout.PointerSize
                || load.Access.Offset != layout.MethodRgctxDataOffset
                || GetType(types, load.Pointer) is not { Kind: ManagedValueKind.MethodPointer, Method: { } method }
            )
                continue;
            var slow = trueWhenZero ? branch.WhenTrue : branch.WhenFalse;
            var fast = trueWhenZero ? branch.WhenFalse : branch.WhenTrue;
            var slowBlock = cfg.GetBlock(slow.Target);
            if (slowBlock.Terminator is not IrBranch exit || exit.Edge.Target != fast.Target)
                continue;
            var calls = slowBlock.Instructions.OfType<IrDirectCall>().ToArray();
            if (
                calls is not [{ Arguments: [var argument] } call]
                || slowBlock.Instructions.Any(inst =>
                    inst is not IrConstant and not IrDirectCall
                    && !(inst is IrLoad reload && reload.Pointer == load.Pointer && reload.Access == load.Access)
                )
                || GetType(types, argument) is not { Kind: ManagedValueKind.MethodPointer, Method: { } callMethod }
                || !ReferenceEquals(method, callMethod)
                || !frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
                || helper.Kind != RuntimeHelperKind.InitializeMethodMetadata
            )
                continue;
            if (
                fast
                    .Arguments.Where(
                        (argument, position) =>
                            argument != exit.Edge.Arguments[position]
                            && !(
                                argument == load.Result
                                && defs.GetValueOrDefault(exit.Edge.Arguments[position].Id) is IrLoad reload
                                && reload.Pointer == load.Pointer
                                && reload.Access == load.Access
                            )
                    )
                    .Any()
            )
                continue;
            blocks[i] = block with { Terminator = new IrBranch(branch.Address, fast) };
            changed = true;
        }
        return changed ? CfgSimplifier.Simplify(body with { Blocks = [.. blocks] }) : body;
    }

    private static IrMethodBody FoldStaticConstructorGuards(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes
    )
    {
        if (layout.ClassCctorFinishedOffset < 0)
            return body;

        var maxVal = Math.Max(body.ValueCount - 1, ManagedTypePropagation.ComputeMaxValueId(body));
        var normalizedBody = body.ValueCount <= maxVal ? body with { ValueCount = maxVal + 1 } : body;
        var cfg = new ControlFlowGraph(normalizedBody);
        var defUse = new DefUseIndex(normalizedBody);
        var defs = BuildInstructionMap(normalizedBody);
        var constants = ManagedTypePropagation.BuildConstantMap(normalizedBody);
        var hints = layout.HelperHints;
        var modifiedBlocks = normalizedBody.Blocks.ToArray();
        var anyFolded = false;

        for (var bIdx = 0; bIdx < modifiedBlocks.Length; bIdx++)
        {
            var block = modifiedBlocks[bIdx];
            if (!cfg.IsReachable(block.Id) || block.Terminator is not IrConditionalBranch condBranch)
                continue;

            var (testedValue, trueWhenZero) = MatchZeroComparison(condBranch.Condition, defs, constants);

            if (!defs.TryGetValue(testedValue.Id, out var loadInst) || loadInst is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } cctorLoad)
                continue;

            var loadAddr = AddressAnalysis.DecomposeMemoryAccess(cctorLoad.Access, cctorLoad.Pointer, defUse);
            if (
                loadAddr.Base is not { } klassVal
                || loadAddr.Index is not null
                || loadAddr.Offset != layout.ClassCctorFinishedOffset
                || GetType(valueTypes, klassVal) is not { Kind: ManagedValueKind.ClassPointer, IsExactClassPointer: true, Type: { } targetType }
            )
            {
                continue;
            }

            var slowEdge = trueWhenZero ? condBranch.WhenTrue : condBranch.WhenFalse;
            var fastEdge = trueWhenZero ? condBranch.WhenFalse : condBranch.WhenTrue;
            if (slowEdge.Target == fastEdge.Target || slowEdge.Target == block.Id)
                continue;

            var slowBlock = modifiedBlocks[cfg.GetBlockIndex(slowEdge.Target)];
            if (
                IsSharedClassInitPath(slowBlock, slowEdge, fastEdge, klassVal, targetType, frontend, hints)
                || CanEnterClassInitSlowPath(block, slowEdge, fastEdge, targetType, cfg, defUse, valueTypes, constants, frontend, layout)
            )
            {
                // The helper already handles initialized classes. Keep the shared
                // call and its parameters, including those from other predecessors.
                modifiedBlocks[bIdx] = block with
                {
                    Terminator = new IrBranch(condBranch.Address, slowEdge),
                };
            }
            else
            {
                if (
                    cfg.GetPredecessorIds(slowBlock.Id).Length != 1
                    || !IsSingleClassInitBlock(slowBlock, slowEdge, fastEdge, targetType, frontend, hints, valueTypes, constants)
                )
                    continue;
                var updatedInsts = block.Instructions.Add(new IrRuntimeClassInit(condBranch.Address, targetType));
                modifiedBlocks[bIdx] = block with { Instructions = updatedInsts, Terminator = new IrBranch(condBranch.Address, fastEdge) };
            }
            anyFolded = true;
        }

        if (!anyFolded)
            return body;

        var updated = normalizedBody with { Blocks = [.. modifiedBlocks] };
        updated = CfgSimplifier.Simplify(updated);
        updated = DeadCodeEliminator.Eliminate(updated);
        return updated;
    }

    private static bool IsSharedClassInitPath(
        IrBlock slowBlock,
        IrEdge slowEdge,
        IrEdge fastEdge,
        IrValue testedClass,
        TypeInfo targetType,
        IManagedFrontend frontend,
        in RuntimeHelperLayoutHints hints
    )
    {
        if (slowBlock.Terminator is not IrBranch { Edge: var exit } || exit.Target != fastEdge.Target)
            return false;

        IrValue Incoming(IrValue value)
        {
            var parameter = slowBlock.Parameters.IndexOf(value);
            return parameter < 0 ? value : slowEdge.Arguments[parameter];
        }
        // A shared slow path receives a different tuple from each guard. Compare
        // the values delivered to the join in this predecessor's SSA context.
        if (!exit.Arguments.Select(Incoming).SequenceEqual(fastEdge.Arguments))
            return false;
        return slowBlock.Instructions switch
        {
            [IrDirectCall { Arguments: [var argument], Results.IsEmpty: true } call] => Incoming(argument) == testedClass
                && frontend.TryIdentifyHelper(call.Target, hints, out var helper)
                && helper.Kind == RuntimeHelperKind.RuntimeClassInit,
            [IrRuntimeClassInit init] => ReferenceEquals(init.TargetType, targetType),
            _ => false,
        };
    }

    private static bool IsSingleClassInitBlock(
        IrBlock slowBlock,
        IrEdge incoming,
        IrEdge fast,
        TypeInfo expectedType,
        IManagedFrontend frontend,
        in RuntimeHelperLayoutHints hints,
        ImmutableArray<ManagedValueType> valueTypes,
        Dictionary<int, ulong> constants
    )
    {
        if (slowBlock.Terminator is not IrBranch { Edge: var exit })
            return false;
        // A previously recovered initializer can expose new joins. Before using
        // that additional shape, validate the values supplied by both paths.
        if (slowBlock.Instructions.Any(static i => i is IrRuntimeClassInit) && !SameContinuation())
            return false;
        bool SameContinuation()
        {
            if (exit.Target != fast.Target || exit.Arguments.Length != fast.Arguments.Length)
                return false;
            for (var i = 0; i < exit.Arguments.Length; i++)
            {
                var value = exit.Arguments[i];
                var parameter = slowBlock.Parameters.IndexOf(value);
                if (parameter >= 0)
                    value = incoming.Arguments[parameter];
                var other = fast.Arguments[i];
                if (
                    value == other
                    || value.Type == other.Type && constants.TryGetValue(value.Id, out var a) && constants.TryGetValue(other.Id, out var b) && a == b
                )
                    continue;
                if (
                    GetType(valueTypes, value) is not { IsExactClassPointer: true, Type: { } left }
                    || GetType(valueTypes, other) is not { IsExactClassPointer: true, Type: { } right }
                    || !Il2CppRuntimeLayout.TypesMatch(left, right)
                )
                    return false;
            }
            return true;
        }
        var sawClassInit = false;
        foreach (var inst in slowBlock.Instructions)
        {
            switch (inst)
            {
                case IrConstant:
                case IrLoad:
                case IrNumeric n when !IrSemantics.MayTrap(n):
                    continue;

                case IrRuntimeClassInit init when Il2CppRuntimeLayout.TypesMatch(init.TargetType, expectedType):
                    sawClassInit = true;
                    continue;

                case IrDirectCall call
                    when call.Arguments.Length == 1
                        && frontend.TryIdentifyHelper(call.Target, hints, out var helper)
                        && helper.Kind == RuntimeHelperKind.RuntimeClassInit
                        && GetType(valueTypes, call.Arguments[0]) is { IsExactClassPointer: true, Type: { } argType }
                        && Il2CppRuntimeLayout.TypesMatch(argType, expectedType):
                    sawClassInit = true;
                    continue;

                default:
                    return false;
            }
        }
        return sawClassInit;
    }

    private static IrMethodBody RewriteHelpersInBlocks(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes
    )
    {
        var nextId = Math.Max(body.ValueCount, ManagedTypePropagation.ComputeMaxValueId(body) + 1);
        var cfg = new ControlFlowGraph(body);
        var dominators = DominatorTree.Compute(cfg);
        var defUse = new DefUseIndex(body);
        var defs = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var dominatedValueTypes = CollectDominatedBoxedValueTypes(cfg, defs, constants);
        var hints = layout.HelperHints;
        var ptrAlignLog2 = layout.PointerSize == 8 ? 3u : 2u;
        var replacements = new Dictionary<int, IrValue>();
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);

        foreach (var block in body.Blocks)
        {
            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            var newTerminator = block.Terminator;
            var terminatedByThrow = false;

            for (var i = 0; i < block.Instructions.Length; i++)
            {
                var inst = block.Instructions[i];

                if (
                    inst is IrLoad { Access: { MemoryIndex: 0, Width: 4, Offset: var strideOffset } } strideLoad
                    && strideOffset == hints.ClassElementSizeOffset
                    && GetType(valueTypes, strideLoad.Pointer) is { Kind: ManagedValueKind.ClassPointer, Type: { IsArray: true } strideArray }
                    && strideArray.ElementType is { IsValueType: true, ContainsGenericParameters: false } elementType
                    && !Il2CppRuntimeLayout.IsStructAggregate(elementType)
                    && elementType.FullName is not ("System.IntPtr" or "System.UIntPtr")
                    && layout.GetArrayElementStride(elementType) is > 0 and var elementStride
                )
                {
                    // Value-type arrays are invariant. Their fixed element width
                    // does not depend on the runtime class of the array instance.
                    insts.Add(new IrConstant(strideLoad.Address, strideLoad.Result, (ulong)elementStride));
                    changed = true;
                    continue;
                }

                if (
                    inst is IrNumeric { Operation: IrNumericOperation.And, Inputs: [var left, var right] } flagTest
                    && hints.ClassInitializedFlagMask != 0
                )
                {
                    var flag =
                        constants.GetValueOrDefault(right.Id) == hints.ClassInitializedFlagMask ? left
                        : constants.GetValueOrDefault(left.Id) == hints.ClassInitializedFlagMask ? right
                        : (IrValue?)null;
                    if (
                        flag is { } flagValue
                        && defs.GetValueOrDefault(flagValue.Id)
                            is IrLoad { Access: { MemoryIndex: 0, Width: 1 or 2 or 4, Offset: var offset }, Pointer: var klass }
                        && offset == hints.ClassInitializedFlagOffset
                        && GetType(valueTypes, klass).Kind == ManagedValueKind.ClassPointer
                    )
                    {
                        // CLR type tokens already provide initialized metadata. This bit is
                        // Il2CppClass::initialized_and_no_error, not its separate .cctor state.
                        insts.Add(new IrConstant(flagTest.Address, flagTest.Result, hints.ClassInitializedFlagMask));
                        changed = true;
                        continue;
                    }
                }

                if (
                    inst is IrLoad { Access: { MemoryIndex: 0, SignExtend: false } } methodMetaLoad
                    && GetType(valueTypes, methodMetaLoad.Pointer) is { Kind: ManagedValueKind.MethodPointer, Method: { } knownMethod }
                )
                {
                    if (
                        hints.MethodParametersCountOffset > 0
                        && methodMetaLoad.Access.Offset == (uint)hints.MethodParametersCountOffset
                        && methodMetaLoad.Access.Width == 1
                        && knownMethod.DeclaredParameters.Count <= byte.MaxValue
                    )
                    {
                        insts.Add(new IrConstant(methodMetaLoad.Address, methodMetaLoad.Result, (ulong)knownMethod.DeclaredParameters.Count));
                        changed = true;
                        continue;
                    }
                    if (
                        hints.MethodFlagsOffset > 0
                        && methodMetaLoad.Access.Offset == (uint)hints.MethodFlagsOffset
                        && methodMetaLoad.Access.Width is 1 or 2
                    )
                    {
                        var rawFlags = (ulong)(ushort)knownMethod.Attributes;
                        if (methodMetaLoad.Access.Width == 1)
                            rawFlags &= 0xFF;
                        insts.Add(new IrConstant(methodMetaLoad.Address, methodMetaLoad.Result, rawFlags));
                        changed = true;
                        continue;
                    }
                }

                if (inst is IrStorage { Operation: IrStorageOperation.MemoryFill, Index: 0 } fill && fill.Arguments.Length == 3)
                {
                    if (
                        TryEmitZeroRange(fill.Address, fill.Arguments, constants, defs, layout, valueTypes, ref nextId, insts)
                        || TryEmitArrayClearOrFill(fill.Address, fill.Arguments, defs, constants, layout, valueTypes, ref nextId, insts)
                        || TryEmitUnmanagedFill(fill.Address, fill.Arguments, valueTypes, defUse, insts)
                    )
                    {
                        changed = true;
                        continue;
                    }
                }

                if (
                    inst is IrStorage { Operation: IrStorageOperation.MemoryCopy, Index: 0, SecondaryIndex: 0 } bulkCopy
                    && bulkCopy.Arguments.Length == 3
                    && (
                        TryEmitTypedMemoryCopy(bulkCopy.Address, bulkCopy.Arguments, constants, defs, layout, valueTypes, ref nextId, insts)
                        || TryEmitUnmanagedCopy(bulkCopy.Address, bulkCopy.Arguments, valueTypes, defUse, insts)
                    )
                )
                {
                    changed = true;
                    continue;
                }

                if (inst is not IrDirectCall call || !call.Target.ManagedMethods.IsEmpty)
                {
                    insts.Add(inst);
                    continue;
                }

                if (
                    frontend.TryResolveExceptionFactory(
                        call,
                        hints,
                        v => constants.TryGetValue(v.Id, out var c) ? c : null,
                        v =>
                            defs.GetValueOrDefault(v.Id) is IrLoad { Access: { MemoryIndex: 0, Width: var w } } ld
                            && w == layout.PointerSize
                            && TryGetConstantAddress(ld.Pointer, ld.Access.Offset, constants, out var va)
                                ? va
                                : null,
                        out var exType,
                        out var exMessage,
                        out var hasExMessage
                    )
                )
                {
                    var ctor = exType.DeclaredConstructors.FirstOrDefault(c =>
                        !c.IsStatic
                        && (
                            hasExMessage
                                ? c.DeclaredParameters.Count == 1 && c.DeclaredParameters[0].ParameterType.FullName == "System.String"
                                : c.DeclaredParameters.Count == 0
                        )
                    );
                    if (ctor is not null)
                    {
                        ImmutableArray<IrValue> ctorArgs = [];
                        if (hasExMessage)
                        {
                            var msgVal = new IrValue(nextId++, call.Results[0].Type);
                            insts.Add(new IrStringLiteral(call.Address, exMessage, msgVal));
                            ctorArgs = [msgVal];
                        }
                        insts.Add(new IrNewObject(call.Address, exType, ctor, ctorArgs, call.Results[0]));
                        changed = true;
                        continue;
                    }
                }

                if (!frontend.TryIdentifyHelper(call.Target, hints, out var helper))
                {
                    insts.Add(inst);
                    continue;
                }

                switch (helper.Kind)
                {
                    case RuntimeHelperKind.ArrayStoreCheck when call.Arguments is [var checkedArray, var checkedValue] && call.Results.IsEmpty:
                        var remaining = block.Instructions.AsSpan()[(i + 1)..];
                        var checkedLiteral = defs.GetValueOrDefault(checkedValue.Id) as IrStringLiteral;
                        var covered = false;
                        foreach (var next in remaining)
                        {
                            if (
                                next is IrArrayStore { ElementType.IsValueType: false } store
                                && store.Array == checkedArray
                                && (
                                    store.Value == checkedValue
                                    || GetType(valueTypes, checkedValue).Kind is ManagedValueKind.Null or ManagedValueKind.ZeroConstant
                                        && GetType(valueTypes, store.Value).Kind is ManagedValueKind.Null or ManagedValueKind.ZeroConstant
                                    || checkedLiteral is not null
                                        && defs.GetValueOrDefault(store.Value.Id) is IrStringLiteral storedLiteral
                                        && storedLiteral.Value == checkedLiteral.Value
                                )
                            )
                            {
                                covered = true;
                                break;
                            }
                            if (IrSemantics.HasSideEffects(next) || IrSemantics.MayTrap(next))
                                break;
                        }
                        if (covered)
                        {
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.CompareExchange when call.Arguments.Length == 3 && call.Results.Length == 1:
                        var location = GetType(valueTypes, call.Arguments[0]);
                        ImmutableArray<FieldInfo> exchangeField = [];
                        var exchangedType = location.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress ? location.Type : null;
                        if (
                            location.Kind == ManagedValueKind.StaticFieldsPointer
                            && layout.TryResolveStaticFieldChain(location.Type, 0, 4, null, out var firstField, location.Flag)
                            && firstField.All(static f => !Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
                            && call.Arguments.Skip(1)
                                .All(arg =>
                                    GetType(valueTypes, arg) switch
                                    {
                                        { Kind: ManagedValueKind.ZeroConstant } => true,
                                        { Kind: ManagedValueKind.Null } => !firstField[^1].FieldType.IsValueType,
                                        { Kind: ManagedValueKind.ObjectReference, Type: var reference } => !firstField[^1].FieldType.IsValueType
                                            && ManagedValueType.IsAssignableToClassOrInterface(reference, firstField[^1].FieldType),
                                        { Kind: ManagedValueKind.Scalar, Type: var scalar } => Il2CppRuntimeLayout.TypesMatch(
                                            scalar,
                                            firstField[^1].FieldType
                                        ),
                                        _ => false,
                                    }
                                )
                        )
                        {
                            exchangedType = firstField[^1].FieldType;
                            exchangeField = firstField;
                        }
                        if (
                            exchangedType is not null
                            && layout.GetValueStorageSize(exchangedType) == 4
                            && (!exchangedType.IsValueType || exchangedType.FullName is "System.Int32" or "System.IntPtr")
                            && layout.TypeModel.TypesByFullName.TryGetValue("System.Threading.Interlocked", out var interlockedType)
                        )
                        {
                            var candidates = interlockedType.DeclaredMethods.Where(static m =>
                                m.Name == "CompareExchange" && m.IsStatic && m.DeclaredParameters.Count == 3
                            );
                            MethodBase exchange = candidates.FirstOrDefault(m =>
                                !m.IsGenericMethod
                                && Il2CppRuntimeLayout.TypesMatch(m.DeclaredParameters[0].ParameterType, exchangedType.MakeByRefType())
                                && Il2CppRuntimeLayout.TypesMatch(m.DeclaredParameters[1].ParameterType, exchangedType)
                                && Il2CppRuntimeLayout.TypesMatch(m.DeclaredParameters[2].ParameterType, exchangedType)
                            );
                            if (
                                exchange is null
                                && !exchangedType.IsValueType
                                && !exchangedType.IsPointer
                                && !exchangedType.IsByRef
                                && (
                                    !exchangedType.IsGenericParameter
                                    || (
                                        exchangedType.GenericParameterAttributes
                                        & System.Reflection.GenericParameterAttributes.ReferenceTypeConstraint
                                    ) != 0
                                )
                                && candidates.FirstOrDefault(static m =>
                                    m.IsGenericMethodDefinition
                                    && m.GetGenericArguments().Length == 1
                                    && m.DeclaredParameters[0].ParameterType.IsByRef
                                    && m.DeclaredParameters[0].ParameterType.ElementType.IsGenericMethodParameter
                                    && m.DeclaredParameters[1].ParameterType.IsGenericMethodParameter
                                    && m.DeclaredParameters[2].ParameterType.IsGenericMethodParameter
                                )
                                    is { } genericExchange
                            )
                                exchange = genericExchange.MakeGenericMethod(exchangedType);
                            if (exchange is not null)
                            {
                                var arguments = call.Arguments;
                                if (!exchangeField.IsEmpty)
                                {
                                    var fieldAddress = new IrValue(nextId++, arguments[0].Type);
                                    insts.Add(new IrStaticFieldAddress(call.Address, exchangeField, fieldAddress));
                                    arguments = arguments.SetItem(0, fieldAddress);
                                }
                                insts.Add(
                                    new IrManagedCall(
                                        call.Address,
                                        IrManagedCallKind.Static,
                                        exchange,
                                        null,
                                        arguments,
                                        call.Results[0],
                                        call.IsTailCall
                                    )
                                );
                                changed = true;
                                continue;
                            }
                        }
                        break;

                    case RuntimeHelperKind.InitializeMethodMetadata
                        when call.Arguments is [var methodInfo] && call.Results is [var initializedMethod]:
                        if (GetType(valueTypes, methodInfo).Kind == ManagedValueKind.MethodPointer)
                        {
                            replacements[initializedMethod.Id] = methodInfo;
                            changed = true;
                            continue;
                        }
                        break;
                    case RuntimeHelperKind.InitializeClassMetadata when call.Arguments is [var klass] && call.Results is [var initialized]:
                        if (GetType(valueTypes, klass).Kind == ManagedValueKind.ClassPointer)
                        {
                            replacements[initialized.Id] = klass;
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.InitializeRuntimeMetadata:
                        if (call.Results.IsEmpty)
                        {
                            changed = true;
                            continue;
                        }
                        if (call.Results.Length == 1 && call.Arguments.Length == 1)
                        {
                            insts.Add(
                                new IrLoad(call.Address, new(0, 0, ptrAlignLog2, layout.PointerSize, false), call.Arguments[0], call.Results[0])
                            );
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.RuntimeClassInit when call.Arguments.Length == 1 && call.Results.IsEmpty:
                        if (GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { } initType })
                        {
                            insts.Add(new IrRuntimeClassInit(call.Address, initType));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.GcWriteBarrier:
                        if (
                            helper.StoresValueInBarrier
                            && helper.TargetPointerArgumentIndex < call.Arguments.Length
                            && helper.ValueArgumentIndex < call.Arguments.Length
                        )
                        {
                            var dstPtr = call.Arguments[helper.TargetPointerArgumentIndex];
                            var srcVal = call.Arguments[helper.ValueArgumentIndex];
                            insts.Add(new IrStore(call.Address, new(0, 0, ptrAlignLog2, layout.PointerSize, false), dstPtr, srcVal));
                            changed = true;
                            continue;
                        }
                        if (!helper.StoresValueInBarrier && HasPrecedingStoreToTarget(insts, call, helper.TargetPointerArgumentIndex))
                        {
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.ObjectNew when call.Arguments.Length == 1 && call.Results.Length == 1:
                        if (GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { } newType })
                        {
                            insts.Add(new IrNewObject(call.Address, newType, null, [], call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.SZArrayNew when call.Arguments.Length == 2 && call.Results.Length == 1:
                        if (
                            GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { IsArray: true } szArrType }
                            && szArrType.GetArrayRank() == 1
                        )
                        {
                            insts.Add(new IrNewArray(call.Address, szArrType, [call.Arguments[1]], call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.ArrayNewFull when layout.PointerSize == 4 && call.Results.Length == 1:
                        if (
                            (
                                call.Arguments.Length == 2
                                || (
                                    call.Arguments.Length == 3 && constants.TryGetValue(call.Arguments[2].Id, out var lowerBounds) && lowerBounds == 0
                                )
                            )
                            && GetType(valueTypes, call.Arguments[0]) is { IsExactClassPointer: true, Type: { IsArray: true } arrayType }
                            && arrayType.GetArrayRank() is > 0 and <= 32
                        )
                        {
                            // il2cpp_array_new_full takes a native-size length for each
                            // dimension. Its two-argument wrapper supplies null lower bounds.
                            var lengths = ImmutableArray.CreateBuilder<IrValue>(arrayType.GetArrayRank());
                            for (var dimension = 0; dimension < lengths.Capacity; dimension++)
                            {
                                var length = new IrValue(nextId++, IrType.Int32);
                                insts.Add(
                                    new IrLoad(
                                        call.Address,
                                        new(0, (uint)(dimension * layout.PointerSize), 2, layout.PointerSize, false),
                                        call.Arguments[1],
                                        length
                                    )
                                );
                                lengths.Add(length);
                            }
                            insts.Add(new IrNewArray(call.Address, arrayType, lengths.MoveToImmutable(), call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.ValueBox when call.Arguments.Length == 2 && call.Results.Length == 1:
                        var resolvedBoxType =
                            GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { } bt } ? bt
                            : GetType(valueTypes, call.Arguments[1])
                                is { Kind: ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef, Type: { IsValueType: true } ptrBt }
                                ? ptrBt
                            : null;
                        if (resolvedBoxType is not null)
                        {
                            var valIrType = ValueLoadIrType(resolvedBoxType, layout.PointerSize);
                            var loadedVal = new IrValue(nextId++, valIrType);
                            var dataPtr = call.Arguments[1];
                            if (
                                defs.TryGetValue(dataPtr.Id, out var ptrDef)
                                && ptrDef is IrSlotAddress slotAddr
                                && Il2CppRuntimeLayout.TypesMatch(slotAddr.SlotType, resolvedBoxType)
                            )
                                insts.Add(new IrSlotLoad(call.Address, slotAddr.SlotIndex, resolvedBoxType, loadedVal));
                            else
                                insts.Add(new IrIndirectLoad(call.Address, dataPtr, resolvedBoxType, loadedVal));
                            insts.Add(new IrBox(call.Address, resolvedBoxType, loadedVal, call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.ObjectUnbox when call.Arguments.Length == 1 && call.Results.Length == 1:
                        var unboxCandidate = GetType(valueTypes, call.Arguments[0])
                            is { Kind: ManagedValueKind.ObjectReference, Type: { IsValueType: true } ut }
                            ? ut
                            : ResolveDominatedBoxedValueType(block.Id, call.Arguments[0], dominators, defs, dominatedValueTypes);
                        if (unboxCandidate is not null)
                        {
                            insts.Add(new IrUnbox(call.Address, unboxCandidate, call.Arguments[0], UnboxAny: false, call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.NullableUnbox when call.Arguments.Length == 3 && call.Results.IsEmpty:
                        if (TryRewriteNullableUnbox(call, defs, layout, valueTypes, ref nextId, insts))
                        {
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.IsInst:
                    case RuntimeHelperKind.CastClass:
                        if (
                            call.Arguments.Length == 2
                            && call.Results.Length == 1
                            && GetType(valueTypes, call.Arguments[1]) is { Kind: ManagedValueKind.ClassPointer, Type: { } checkType }
                        )
                        {
                            var kind = helper.Kind == RuntimeHelperKind.IsInst ? IrTypeCheckKind.IsInst : IrTypeCheckKind.CastClass;
                            insts.Add(new IrTypeCheck(call.Address, kind, call.Arguments[0], checkType, call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.GetObjectType when call.Arguments is [var obj] && call.Results is [var objectType]:
                        if (
                            GetType(valueTypes, obj).Kind == ManagedValueKind.ObjectReference
                            && layout.SystemObjectType.DeclaredMethods.FirstOrDefault(static m =>
                                m.Name == "GetType" && !m.IsStatic && m.DeclaredParameters.Count == 0
                            )
                                is { } getType
                        )
                        {
                            insts.Add(new IrManagedCall(call.Address, IrManagedCallKind.Virtual, getType, obj, [], objectType, call.IsTailCall));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.GetTypeObject when call.Arguments.Length == 1 && call.Results.Length == 1:
                        var handleType = GetType(valueTypes, call.Arguments[0]);
                        if (
                            handleType.Kind is ManagedValueKind.TypeHandlePointer or ManagedValueKind.ClassPointer
                            && handleType.Type is not null
                            && handleType.Flag
                        )
                        {
                            insts.Add(new IrTypeToken(call.Address, handleType.Type, AsSystemType: true, call.Results[0]));
                            changed = true;
                            continue;
                        }
                        if (handleType.Kind == ManagedValueKind.TypeHandlePointer && !handleType.Flag)
                        {
                            var typePointer = call.Arguments[0];
                            IrValue? classPointer = null;
                            if (
                                defs.GetValueOrDefault(typePointer.Id) is IrNumeric
                                {
                                    Operation: IrNumericOperation.Add,
                                    Inputs: [var handleLeft, var handleRight]
                                }
                            )
                            {
                                if (constants.GetValueOrDefault(handleRight.Id, ulong.MaxValue) == (ulong)layout.ClassByvalArgOffset)
                                    classPointer = handleLeft;
                                else if (constants.GetValueOrDefault(handleLeft.Id, ulong.MaxValue) == (ulong)layout.ClassByvalArgOffset)
                                    classPointer = handleRight;
                            }
                            if (
                                classPointer is { } dynamicClass
                                && defs.GetValueOrDefault(dynamicClass.Id)
                                    is IrLoad { Access: { MemoryIndex: 0, Offset: 0, Width: 4 }, Pointer: var receiver }
                                && GetType(valueTypes, receiver).Kind == ManagedValueKind.ObjectReference
                                && layout.SystemObjectType.DeclaredMethods.FirstOrDefault(static m =>
                                    m.Name == "GetType" && !m.IsStatic && m.DeclaredParameters.Count == 0
                                )
                                    is { } runtimeGetType
                            )
                            {
                                insts.Add(
                                    new IrManagedCall(
                                        call.Address,
                                        IrManagedCallKind.Virtual,
                                        runtimeGetType,
                                        receiver,
                                        [],
                                        call.Results[0],
                                        call.IsTailCall
                                    )
                                );
                                changed = true;
                                continue;
                            }
                        }
                        break;

                    case RuntimeHelperKind.GetStaticFieldData when call.Arguments.Length == 1 && call.Results.Length == 1:
                        if (GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.FieldPointer, Field: { IsStatic: true } sField })
                        {
                            insts.Add(new IrStaticFieldAddress(call.Address, [sField], call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.GetInstanceFieldData when call.Arguments.Length == 2 && call.Results.Length == 1:
                        if (GetType(valueTypes, call.Arguments[1]) is { Kind: ManagedValueKind.FieldPointer, Field: { IsStatic: false } iField })
                        {
                            insts.Add(new IrFieldAddress(call.Address, call.Arguments[0], [iField], call.Results[0]));
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.MemoryZero when call.Arguments.Length == 3:
                        if (TryEmitZeroRange(call.Address, call.Arguments, constants, defs, layout, valueTypes, ref nextId, insts))
                        {
                            if (call.Results.Length == 1)
                                replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                            continue;
                        }
                        if (
                            TryEmitArrayClearOrFill(call.Address, call.Arguments, defs, constants, layout, valueTypes, ref nextId, insts)
                            || TryEmitUnmanagedFill(call.Address, call.Arguments, valueTypes, defUse, insts)
                        )
                        {
                            if (call.Results.Length == 1)
                                replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                            continue;
                        }
                        if (call.Results.Length == 1 && call.Results[0].Type == call.Arguments[0].Type && !defUse.GetUses(call.Results[0]).IsEmpty)
                        {
                            replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                        }
                        break;

                    case RuntimeHelperKind.MemoryMove when call.Arguments.Length == 3:
                    case RuntimeHelperKind.MemoryCopy when call.Arguments.Length == 3:
                        if (
                            TryEmitTypedMemoryCopy(
                                call.Address,
                                call.Arguments,
                                constants,
                                defs,
                                layout,
                                valueTypes,
                                ref nextId,
                                insts,
                                helper.Kind == RuntimeHelperKind.MemoryMove
                            ) || TryEmitUnmanagedCopy(call.Address, call.Arguments, valueTypes, defUse, insts)
                        )
                        {
                            if (call.Results.Length == 1)
                                replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                            continue;
                        }
                        if (call.Results.Length == 1 && call.Results[0].Type == call.Arguments[0].Type && !defUse.GetUses(call.Results[0]).IsEmpty)
                        {
                            replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                        }
                        break;

                    case RuntimeHelperKind.RaiseProfileException when call.Arguments is [var metadata] && block.Terminator is IrTrap:
                        if (
                            GetType(valueTypes, metadata)
                                is not {
                                    Kind: ManagedValueKind.MethodPointer,
                                    Method: { IsGenericMethod: false, DeclaringType.IsGenericType: false } named
                                }
                            || named.DeclaringType.ContainsGenericParameters
                            || !layout.TypeModel.TypesByFullName.TryGetValue("System.NotSupportedException", out var exception)
                            || exception.Assembly != layout.SystemObjectType.Assembly
                            || exception.DeclaredConstructors.FirstOrDefault(static c =>
                                c.IsPublic && !c.IsStatic && c.DeclaredParameters is [{ ParameterType.FullName: "System.String" }]
                            )
                                is not { } exceptionCtor
                        )
                            break;
                        var message = new IrValue(nextId++, metadata.Type);
                        var thrown = new IrValue(nextId++, metadata.Type);
                        insts.Add(new IrStringLiteral(call.Address, named.DeclaringType.FullName + "::" + named.Name, message));
                        insts.Add(new IrNewObject(call.Address, exception, exceptionCtor, [message], thrown));
                        newTerminator = new IrThrow(call.Address, thrown);
                        terminatedByThrow = true;
                        changed = true;
                        break;

                    case RuntimeHelperKind.RaiseException
                        when call.Arguments.Length >= 1
                            && block.Terminator is IrTrap
                            && GetType(valueTypes, call.Arguments[0]).Kind != ManagedValueKind.MethodPointer:
                        newTerminator = new IrThrow(call.Address, call.Arguments[0]);
                        terminatedByThrow = true;
                        changed = true;
                        break;

                    case RuntimeHelperKind.RaiseNullReferenceException
                    or RuntimeHelperKind.RaiseIndexOutOfRangeException
                    or RuntimeHelperKind.RaiseInvalidCastException
                    or RuntimeHelperKind.RaiseDivideByZeroException
                    or RuntimeHelperKind.RaiseOverflowException
                    or RuntimeHelperKind.RaiseArrayTypeMismatchException when block.Terminator is IrTrap:
                        var runtimeEx = helper.Kind switch
                        {
                            RuntimeHelperKind.RaiseIndexOutOfRangeException => RuntimeExceptionKind.IndexOutOfRange,
                            RuntimeHelperKind.RaiseInvalidCastException => RuntimeExceptionKind.InvalidCast,
                            RuntimeHelperKind.RaiseDivideByZeroException => RuntimeExceptionKind.DivideByZero,
                            RuntimeHelperKind.RaiseOverflowException => RuntimeExceptionKind.Overflow,
                            RuntimeHelperKind.RaiseArrayTypeMismatchException => RuntimeExceptionKind.ArrayTypeMismatch,
                            _ => RuntimeExceptionKind.NullReference,
                        };
                        newTerminator = new IrThrowRuntimeException(call.Address, runtimeEx);
                        terminatedByThrow = true;
                        changed = true;
                        break;
                }

                if (terminatedByThrow)
                    break;
                insts.Add(inst);
            }

            blocks.Add(block with { Instructions = insts.ToImmutable(), Terminator = newTerminator });
        }

        if (!changed)
            return body;

        var result = body with { Blocks = blocks.ToImmutable(), ValueCount = nextId };
        if (replacements.Count > 0)
            result = ApplyValueReplacements(result, replacements);
        return result;
    }

    private static bool TryRewriteNullableUnbox(
        IrDirectCall call,
        Dictionary<int, IrInstruction> defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var classArgIdx = -1;
        TypeInfo nullableType = null;
        for (var i = 0; i < 3; i++)
        {
            if (GetType(valueTypes, call.Arguments[i]) is { Kind: ManagedValueKind.ClassPointer, Type: { } nt })
            {
                classArgIdx = i;
                nullableType = nt;
                break;
            }
        }
        if (nullableType is null)
            return false;

        var dstIdx = -1;
        var objIdx = -1;
        for (var i = 0; i < 3; i++)
        {
            if (i == classArgIdx)
                continue;
            var t = GetType(valueTypes, call.Arguments[i]);
            if (dstIdx < 0 && t.Kind is ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef)
                dstIdx = i;
            else if (objIdx < 0)
                objIdx = i;
        }
        if (dstIdx < 0 || objIdx < 0)
            return false;

        var unboxedVal = new IrValue(nextId++, ValueLoadIrType(nullableType, layout.PointerSize));
        insts.Add(new IrUnbox(call.Address, nullableType, call.Arguments[objIdx], UnboxAny: true, unboxedVal));

        var dstPtr = call.Arguments[dstIdx];
        if (
            defs.TryGetValue(dstPtr.Id, out var dstDef)
            && dstDef is IrSlotAddress slotAddr
            && Il2CppRuntimeLayout.TypesMatch(slotAddr.SlotType, nullableType)
        )
            insts.Add(new IrSlotStore(call.Address, slotAddr.SlotIndex, nullableType, unboxedVal));
        else
            insts.Add(new IrIndirectStore(call.Address, dstPtr, nullableType, unboxedVal));
        return true;
    }

    private static bool TryEmitTypedMemoryCopy(
        ulong address,
        ImmutableArray<IrValue> arguments,
        Dictionary<int, ulong> constants,
        Dictionary<int, IrInstruction> defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts,
        bool requireMatchingTypes = false
    )
    {
        var dstPtr = arguments[0];
        var srcPtr = arguments[1];
        ImmutableArray<FieldInfo> destinationFields = [],
            sourceFields = [];
        TypeInfo valType;
        if (constants.TryGetValue(arguments[2].Id, out var bytes))
        {
            if (bytes is 0 or > int.MaxValue)
                return false;
            var hasDestination = TryResolvePointedValueType(dstPtr, (int)bytes, layout, valueTypes, out var destType);
            var hasSource = TryResolvePointedValueType(srcPtr, (int)bytes, layout, valueTypes, out var sourceType);
            if (!hasDestination && !hasSource)
                hasDestination = TryResolveCopyField(dstPtr, null, (int)bytes, out destType, out destinationFields);
            if (hasSource && destType != sourceType && TryResolveCopyField(dstPtr, sourceType, (int)bytes, out var nestedDest, out destinationFields))
            {
                destType = nestedDest;
                hasDestination = true;
            }
            if (hasDestination && sourceType != destType && TryResolveCopyField(srcPtr, destType, (int)bytes, out var nestedSource, out sourceFields))
            {
                sourceType = nestedSource;
                hasSource = true;
            }
            valType = destType ?? sourceType;
            if (valType is null || requireMatchingTypes && (!hasDestination || !hasSource || destType != sourceType))
                return false;
        }
        else
        {
            valType = RuntimeStorageType(arguments[2], defs, valueTypes, layout);
            if (
                valType is null
                || GetType(valueTypes, dstPtr) is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: var dstType }
                || GetType(valueTypes, srcPtr) is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: var srcType }
                || dstType != valType
                || srcType != valType
            )
                return false;
        }
        dstPtr = FieldAddress(dstPtr, destinationFields, ref nextId);
        srcPtr = FieldAddress(srcPtr, sourceFields, ref nextId);
        var tempVal = new IrValue(nextId++, ValueLoadIrType(valType, layout.PointerSize));
        if (
            defs.TryGetValue(srcPtr.Id, out var srcDef)
            && srcDef is IrSlotAddress srcSlot
            && Il2CppRuntimeLayout.TypesMatch(srcSlot.SlotType, valType)
        )
            insts.Add(new IrSlotLoad(address, srcSlot.SlotIndex, valType, tempVal));
        else
            insts.Add(new IrIndirectLoad(address, srcPtr, valType, tempVal));

        if (
            defs.TryGetValue(dstPtr.Id, out var dstDef)
            && dstDef is IrSlotAddress dstSlot
            && Il2CppRuntimeLayout.TypesMatch(dstSlot.SlotType, valType)
        )
            insts.Add(new IrSlotStore(address, dstSlot.SlotIndex, valType, tempVal));
        else
            insts.Add(new IrIndirectStore(address, dstPtr, valType, tempVal));
        return true;

        bool TryResolveCopyField(IrValue pointer, TypeInfo expected, int size, out TypeInfo resolved, out ImmutableArray<FieldInfo> fields)
        {
            resolved = null;
            fields = [];
            var type = GetType(valueTypes, pointer);
            ImmutableArray<FieldInfo> chain = [];
            var found =
                type.Kind == ManagedValueKind.StaticFieldsPointer
                    ? layout.TryResolveStaticFieldChain(type.Type, 0, size, expected, out chain, type.Flag)
                    : type is { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { IsValueType: true } owner }
                        && layout.TryResolveInstanceFieldChain(owner, true, 0, size, expected, out chain);
            if (
                !found
                || expected is not null && !Il2CppRuntimeLayout.TypesMatch(chain[^1].FieldType, expected)
                || chain.Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
            )
                return false;
            fields = chain;
            resolved = fields[^1].FieldType;
            return true;
        }

        IrValue FieldAddress(IrValue pointer, ImmutableArray<FieldInfo> fields, ref int valueId)
        {
            if (fields.IsEmpty)
                return pointer;
            var result = new IrValue(valueId++, pointer.Type);
            insts.Add(
                GetType(valueTypes, pointer).Kind == ManagedValueKind.StaticFieldsPointer
                    ? new IrStaticFieldAddress(address, fields, result)
                    : new IrFieldAddress(address, pointer, fields, result)
            );
            return result;
        }
    }

    // Fully shared IL2CPP code loads the storage size from the actual class.
    // Keep the type parameter itself so the exported IL works at every instantiation.
    private static TypeInfo RuntimeStorageType(
        IrValue size,
        Dictionary<int, IrInstruction> defs,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout
    ) =>
        defs.GetValueOrDefault(size.Id) is IrLoad { Access: { MemoryIndex: 0, Width: 4, Offset: var offset }, Pointer: var klass }
        && offset == layout.ClassStackSlotSizeOffset
        && GetType(types, klass) is { IsExactClassPointer: true, Type: var type }
            ? type
            : null;

    private static bool TryEmitZeroRange(
        ulong address,
        ImmutableArray<IrValue> arguments,
        Dictionary<int, ulong> constants,
        Dictionary<int, IrInstruction> defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (!constants.TryGetValue(arguments[1].Id, out var fill) || (byte)fill != 0)
            return false;
        var destination = arguments[0];
        if (!constants.TryGetValue(arguments[2].Id, out var byteCount))
        {
            var type = RuntimeStorageType(arguments[2], defs, types, layout);
            if (
                type is null
                || GetType(types, destination) is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: var pointed }
                || type != pointed
            )
                return false;
            instructions.Add(new IrInitValue(address, destination, type));
            return true;
        }
        if (byteCount is 0 or > int.MaxValue)
            return false;
        var size = (int)byteCount;
        if (TryResolvePointedValueType(destination, size, layout, types, out var valueType))
        {
            instructions.Add(new IrInitValue(address, destination, valueType));
            return true;
        }
        var receiver = destination;
        var target = GetType(types, receiver);
        long offset = 0;
        if (defs.GetValueOrDefault(destination.Id) is IrFieldAddress { Instance: var instance, FieldChain: var chain })
        {
            receiver = instance;
            target = GetType(types, receiver);
            if (target.Type is null || !layout.TryGetInstanceFieldChainOffset(target.Type, chain, out offset))
                return false;
        }
        var isStatic = target.Kind == ManagedValueKind.StaticFieldsPointer;
        var isValueAddress = target.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
        if (
            (!isStatic && !isValueAddress && (target.Kind != ManagedValueKind.ObjectReference || offset < layout.ObjectHeaderSize))
            || isValueAddress && target.Type is not { IsValueType: true }
            || !layout.TryResolveCoveredFields(target.Type, isStatic, isValueAddress, offset, size, out var fields, target.Flag)
            || fields.Any(static f => f.Chain.Any(static field => Il2CppRuntimeLayout.IsExplicitLayout(field.DeclaringType)))
        )
            return false;
        MemoryAndCallRecoverer.EmitZeroFieldStores(address, receiver, null, isStatic, fields, layout, ref nextId, instructions);
        return true;
    }

    private static bool TryResolvePointedValueType(
        IrValue ptr,
        int byteSize,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        out TypeInfo resolvedType
    )
    {
        var t = GetType(valueTypes, ptr);
        if (
            t.Kind is ManagedValueKind.StackSlotAddress or ManagedValueKind.ByRef
            && t.Type is not null
            && layout.GetValueStorageSize(t.Type) == byteSize
        )
        {
            resolvedType = t.Type;
            return true;
        }
        resolvedType = null;
        return false;
    }

    private static bool HasPrecedingStoreToTarget(ImmutableArray<IrInstruction>.Builder insts, IrDirectCall barrierCall, int targetPtrArgIndex)
    {
        if (targetPtrArgIndex >= barrierCall.Arguments.Length)
            return false;
        var ptr = barrierCall.Arguments[targetPtrArgIndex];
        for (var i = insts.Count - 1; i >= Math.Max(0, insts.Count - 4); i--)
        {
            if (insts[i] is IrStore st && st.Pointer == ptr)
                return true;
        }
        return false;
    }

    internal static IrType ValueLoadIrType(TypeInfo type, int pointerSize)
    {
        if (type is null)
            return IrType.Int32;
        if (Il2CppRuntimeLayout.IsStructAggregate(type))
            return IrType.Aggregate;
        if (type.IsEnum)
            return ValueLoadIrType(type.GetEnumUnderlyingType(), pointerSize);
        if (type.IsByRef || type.IsPointer || !type.IsValueType)
            return pointerSize == 8 ? IrType.Int64 : IrType.Int32;
        return type.FullName switch
        {
            "System.Int64" or "System.UInt64" => IrType.Int64,
            "System.Single" => IrType.Float32,
            "System.Double" => IrType.Float64,
            "System.IntPtr" or "System.UIntPtr" => pointerSize == 8 ? IrType.Int64 : IrType.Int32,
            _ => IrType.Int32,
        };
    }

    private static IrMethodBody ApplyValueReplacements(IrMethodBody body, Dictionary<int, IrValue> replacements)
    {
        IrValue Map(IrValue v)
        {
            while (replacements.TryGetValue(v.Id, out var next) && next != v)
                v = next;
            return v;
        }

        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
                insts.Add(IrSemantics.RewriteOperands(inst, Map));
            blocks.Add(block with { Instructions = insts.ToImmutable(), Terminator = IrSemantics.RewriteTerminator(block.Terminator, Map) });
        }
        return body with { Blocks = blocks.ToImmutable() };
    }

    private static List<(int EntryBlockId, int ValueId, TypeInfo ValueType)> CollectDominatedBoxedValueTypes(
        ControlFlowGraph cfg,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants
    )
    {
        var result = new List<(int, int, TypeInfo)>();
        foreach (var block in cfg.Blocks)
        {
            if (!cfg.IsReachable(block.Id) || block.Terminator is not IrConditionalBranch branch)
                continue;
            var (compared, trueWhenZero) = MatchZeroComparison(branch.Condition, defs, constants);
            if (
                defs.GetValueOrDefault(compared.Id) is IrNumeric
                {
                    Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual,
                    Inputs: [var left, var right]
                } cmp
            )
            {
                var equalOnTrue = (cmp.Operation == IrNumericOperation.Equal) != trueWhenZero;
                var provenEdge = equalOnTrue ? branch.WhenTrue : branch.WhenFalse;
                if (provenEdge.Target != cfg.EntryBlock.Id && cfg.GetIncomingEdges(provenEdge.Target).Length == 1)
                {
                    if (
                        (
                            TryMatchExactTypeEquality(left, right, defs, out var recv, out var vt)
                            || TryMatchExactTypeEquality(right, left, defs, out recv, out vt)
                        ) && vt.IsValueType
                    )
                        result.Add((provenEdge.Target, recv.Id, vt));
                }
            }
            else if (
                defs.GetValueOrDefault(compared.Id) is IrTypeCheck
                {
                    Kind: IrTypeCheckKind.IsInst,
                    Object: var tcObj,
                    TargetType: { IsValueType: true } tcType
                }
            )
            {
                var provenEdge = trueWhenZero ? branch.WhenFalse : branch.WhenTrue;
                if (provenEdge.Target != cfg.EntryBlock.Id && cfg.GetIncomingEdges(provenEdge.Target).Length == 1)
                    result.Add((provenEdge.Target, tcObj.Id, tcType));
            }
        }
        return result;
    }

    private static bool TryMatchExactTypeEquality(
        IrValue getTypeCandidate,
        IrValue tokenCandidate,
        Dictionary<int, IrInstruction> defs,
        out IrValue receiver,
        out TypeInfo type
    )
    {
        receiver = default;
        type = null;
        if (
            defs.GetValueOrDefault(getTypeCandidate.Id)
                is IrManagedCall { Method: { Name: "GetType", DeclaringType.FullName: "System.Object" }, Receiver: { } recv, Arguments.IsEmpty: true }
            && defs.GetValueOrDefault(tokenCandidate.Id) is IrTypeToken { AsSystemType: true, TargetType: var target }
        )
        {
            receiver = recv;
            type = target;
            return true;
        }
        return false;
    }

    private static TypeInfo ResolveDominatedBoxedValueType(
        int blockId,
        IrValue boxedObject,
        DominatorTree dominators,
        Dictionary<int, IrInstruction> defs,
        List<(int EntryBlockId, int ValueId, TypeInfo ValueType)> dominatedValueTypes
    )
    {
        if (defs.GetValueOrDefault(boxedObject.Id) is IrTypeCheck { TargetType: { IsValueType: true } checkedType })
            return checkedType;
        foreach (var (entry, valId, vt) in dominatedValueTypes)
        {
            if (valId == boxedObject.Id && dominators.Dominates(entry, blockId))
                return vt;
        }
        return null;
    }

    private static bool TryEmitUnmanagedFill(
        ulong address,
        ImmutableArray<IrValue> arguments,
        ImmutableArray<ManagedValueType> types,
        DefUseIndex uses,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (arguments[1].Type != IrType.Int32 || arguments[2].Type != IrType.Int32 || !IsRawByteRange(arguments[0], types, uses))
            return false;
        instructions.Add(new IrMemoryFill(address, arguments[0], arguments[1], arguments[2]));
        return true;
    }

    private static bool TryEmitUnmanagedCopy(
        ulong address,
        ImmutableArray<IrValue> arguments,
        ImmutableArray<ManagedValueType> types,
        DefUseIndex uses,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (arguments[2].Type != IrType.Int32 || !IsRawByteRange(arguments[0], types, uses) || !IsRawByteRange(arguments[1], types, uses))
            return false;
        instructions.Add(new IrMemoryCopy(address, arguments[0], arguments[1], arguments[2]));
        return true;
    }

    private static bool IsRawByteRange(IrValue pointer, ImmutableArray<ManagedValueType> types, DefUseIndex uses)
    {
        var target = GetType(types, pointer);
        if (
            !(target is { Kind: ManagedValueKind.ByRef, Type: { } element } && (element.FullName == "System.Void" || IsFixedPrimitive(element)))
            && target is not { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
        )
            return false;
        while (uses.GetDefinition(pointer).Instruction is IrPointerOffset offset)
            pointer = offset.Pointer;
        var definition = uses.GetDefinition(pointer);
        if (
            target.Kind == ManagedValueKind.ByRef
            && target.Type.FullName != "System.Void"
            && definition.Kind != ValueDefinitionKind.EntryParameter
            && definition.Instruction is not IrArrayElementAddress
        )
            return false;
        if (definition.Instruction is IrArrayElementAddress array && !IsFixedPrimitive(array.ElementType))
            return false;
        // A fixed-width primitive byref or native pointer denotes a raw byte range.
        // Reference storage and open generic values require typed transfers or
        // initialization so that CLR field layout and write barriers are preserved.
        return true;

        static bool IsFixedPrimitive(TypeInfo type) =>
            type.IsPrimitive && !Il2CppRuntimeLayout.IsStructAggregate(type) && type.FullName is not ("System.IntPtr" or "System.UIntPtr");
    }

    private static bool TryEmitArrayClearOrFill(
        ulong address,
        ImmutableArray<IrValue> arguments,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        var constantFill = constants.TryGetValue(arguments[1].Id, out var fillBits);
        var fillByte = (byte)fillBits;
        var isZeroFill = constantFill && fillByte == 0;
        if (
            defs.GetValueOrDefault(arguments[0].Id) is not IrArrayElementAddress { Array: var arr, Index: var startIndex, ElementType: var elemType }
            || elemType.IsGenericParameter
            || (
                !isZeroFill
                && elemType.FullName is not ("System.Byte" or "System.SByte")
                && !(elemType.FullName == "System.Boolean" && constantFill && fillByte == 1)
            )
            || GetType(valueTypes, arr) is not { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: true } arrType }
            || arrType.GetArrayRank() != 1
        )
            return false;

        var stride = layout.GetArrayElementStride(elemType);
        if (stride <= 0)
            return false;

        IrValue? elementCount = null;
        var byteLength = arguments[2];
        if (stride == 1 && byteLength.Type == IrType.Int32)
        {
            elementCount = byteLength;
        }
        else if (constants.TryGetValue(byteLength.Id, out var constBytes) && constBytes <= int.MaxValue && constBytes % (ulong)stride == 0)
        {
            var countVal = new IrValue(nextId++, IrType.Int32);
            insts.Add(new IrConstant(address, countVal, constBytes / (ulong)stride));
            elementCount = countVal;
        }
        else if (
            defs.GetValueOrDefault(byteLength.Id) is IrNumeric { Operation: IrNumericOperation.ShiftLeft, Inputs: [var shVal, var shAmt] }
            && shVal.Type == IrType.Int32
            && constants.TryGetValue(shAmt.Id, out var shBits)
            && shBits is > 0 and <= 4
            && (1 << (int)shBits) == stride
        )
        {
            elementCount = shVal;
        }
        else if (
            defs.GetValueOrDefault(byteLength.Id) is IrNumeric { Operation: IrNumericOperation.Multiply, Inputs: [var mulL, var mulR] }
            && mulL.Type == IrType.Int32
        )
        {
            if (constants.TryGetValue(mulR.Id, out var mr) && mr == (ulong)stride)
                elementCount = mulL;
            else if (constants.TryGetValue(mulL.Id, out var ml) && ml == (ulong)stride)
                elementCount = mulR;
        }

        if (elementCount is not { } count || !layout.TypeModel.TypesByFullName.TryGetValue("System.Array", out var systemArray))
            return false;

        if (isZeroFill)
        {
            if (
                systemArray.DeclaredMethods.FirstOrDefault(static m =>
                    m.Name == "Clear"
                    && m.IsStatic
                    && !m.IsGenericMethod
                    && m.DeclaredParameters.Count == 3
                    && m.DeclaredParameters[0].ParameterType.FullName == "System.Array"
                    && m.DeclaredParameters[1].ParameterType.FullName == "System.Int32"
                    && m.DeclaredParameters[2].ParameterType.FullName == "System.Int32"
                )
                is not { } clearMethod
            )
                return false;

            insts.Add(new IrManagedCall(address, IrManagedCallKind.Static, clearMethod, null, [arr, startIndex, count], null, false));
            return true;
        }

        if (
            systemArray.DeclaredMethods.FirstOrDefault(static m =>
                m.Name == "Fill"
                && m.IsStatic
                && m.IsGenericMethodDefinition
                && m.GetGenericArguments().Length == 1
                && m.DeclaredParameters.Count == 4
                && m.DeclaredParameters[2].ParameterType.FullName == "System.Int32"
                && m.DeclaredParameters[3].ParameterType.FullName == "System.Int32"
            )
            is not { } openFill
        )
            return false;

        var fillValue = arguments[1];
        if (elemType.FullName == "System.Boolean")
        {
            fillValue = new IrValue(nextId++, IrType.Int32);
            insts.Add(new IrConstant(address, fillValue, 1));
        }
        else if (elemType.FullName == "System.Byte")
        {
            var mask = new IrValue(nextId++, IrType.Int32);
            var masked = new IrValue(nextId++, IrType.Int32);
            insts.Add(new IrConstant(address, mask, 0xFF));
            insts.Add(new IrNumeric(address, IrNumericOperation.And, [fillValue, mask], masked));
            fillValue = masked;
        }
        else
        {
            var signedByte = new IrValue(nextId++, IrType.Int32);
            insts.Add(new IrNumeric(address, IrNumericOperation.SignExtend8, [fillValue], signedByte));
            fillValue = signedByte;
        }

        var closedFill = openFill.MakeGenericMethod([elemType]);
        insts.Add(new IrManagedCall(address, IrManagedCallKind.Static, closedFill, null, [arr, fillValue, startIndex, count], null, false));
        return true;
    }

    internal static IrMethodBody RecoverArrayElementTypeTest(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        // A covariant array's element_class is a runtime type. Preserve the type
        // test even when control flow separates it from a subsequent array store.
        foreach (var block in body.Blocks)
        {
            if (block.Terminator is not IrConditionalBranch branch)
                continue;
            for (var i = 2; i < block.Instructions.Length; i++)
            {
                if (
                    block.Instructions[i]
                        is not IrDirectCall { Target.ManagedMethods.IsEmpty: true, Arguments: [var value, var element], Results: [var tested] } call
                    || branch.Condition != tested
                    || GetType(types, value).Kind != ManagedValueKind.ObjectReference
                    || block.Instructions[i - 1]
                        is not IrLoad { Access: { MemoryIndex: 0, Width: var ew }, Result: var actualElement, Pointer: var klass } elementLoad
                    || actualElement != element
                    || ew != layout.PointerSize
                    || elementLoad.Access.Offset != layout.HelperHints.ClassElementClassOffset
                    || block.Instructions[i - 2]
                        is not IrLoad { Access: { MemoryIndex: 0, Width: var kw, Offset: 0 }, Result: var actualClass, Pointer: var array } header
                    || actualClass != klass
                    || kw != layout.PointerSize
                    || GetType(types, array) is not { Kind: ManagedValueKind.ObjectReference, Type.IsArray: true }
                    || !frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
                    || helper.Kind != RuntimeHelperKind.IsInst
                )
                    continue;
                var defs = new DefUseIndex(body);
                if (defs.GetUses(klass).Length != 1 || defs.GetUses(element).Length != 1 || defs.GetUses(tested).Length != 1)
                    continue;
                var objectType = layout.SystemObjectType;
                var type = layout.SystemTypeType;
                var getType = objectType.DeclaredMethods.FirstOrDefault(m =>
                    m.Name == "GetType" && m.IsPublic && !m.IsStatic && m.DeclaredParameters.Count == 0 && m.ReturnType == type
                );
                var getElement = type?.DeclaredMethods.FirstOrDefault(m =>
                    m.Name == "GetElementType" && m.IsPublic && m.IsVirtual && m.DeclaredParameters.Count == 0 && m.ReturnType == type
                );
                var isInstance = type?.DeclaredMethods.FirstOrDefault(m =>
                    m.Name == "IsInstanceOfType"
                    && m.IsPublic
                    && !m.IsStatic
                    && m.DeclaredParameters is [{ ParameterType: var parameter }]
                    && parameter == objectType
                    && m.ReturnType == layout.SystemBooleanType
                );
                if (getType is null || getElement is null || isInstance is null)
                    continue;
                var instructions = block
                    .Instructions.SetItem(i - 2, new IrManagedCall(header.Address, IrManagedCallKind.Virtual, getType, array, [], klass, false))
                    .SetItem(i - 1, new IrManagedCall(elementLoad.Address, IrManagedCallKind.Virtual, getElement, klass, [], element, false))
                    .SetItem(i, new IrManagedCall(call.Address, IrManagedCallKind.Virtual, isInstance, element, [value], tested, false));
                return body with { Blocks = body.Blocks.Replace(block, block with { Instructions = instructions }) };
            }
        }
        return body;
    }

    private static IrMethodBody FoldInlinedArrayStoreChecks(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        var hints = layout.HelperHints;
        if (hints.ClassElementClassOffset < 0)
            return body;

        var cfg = new ControlFlowGraph(body);
        var defUse = new DefUseIndex(body);
        var defs = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var blocks = body.Blocks.ToArray();
        var anyFolded = false;

        for (var bIdx = 0; bIdx < blocks.Length; bIdx++)
        {
            var checkBlock = blocks[bIdx];
            if (!cfg.IsReachable(checkBlock.Id) || checkBlock.Terminator is not IrConditionalBranch checkBranch)
                continue;

            var (tested, trueWhenZero) = MatchZeroComparison(checkBranch.Condition, defs, constants);
            if (
                defs.GetValueOrDefault(tested.Id)
                    is not IrDirectCall { Arguments: [var storedValue, var elemKlass], Results: [var isInstRes] } isInstCall
                || isInstRes != tested
                || !isInstCall.Target.ManagedMethods.IsEmpty
                || !frontend.TryIdentifyHelper(isInstCall.Target, hints, out var helper)
                || helper.Kind != RuntimeHelperKind.IsInst
                || defs.GetValueOrDefault(elemKlass.Id)
                    is not IrLoad { Access: { MemoryIndex: 0, Offset: var elemOff, Width: var w1 }, Pointer: var arrKlass } elemKlassLoad
                || w1 != layout.PointerSize
                || elemOff != (uint)hints.ClassElementClassOffset
                || defs.GetValueOrDefault(arrKlass.Id)
                    is not IrLoad { Access: { MemoryIndex: 0, Offset: 0, Width: var w0 }, Pointer: var arrayVal } arrKlassLoad
                || w0 != layout.PointerSize
                || GetType(types, arrayVal) is not { Kind: ManagedValueKind.ObjectReference, Type.IsArray: true }
                || defUse.GetUses(isInstRes).Length != 1
                || defUse.GetUses(elemKlass).Length != 1
                || defUse.GetUses(arrKlass).Length != 1
            )
                continue;

            var arrKlassIdx = checkBlock.Instructions.IndexOf(arrKlassLoad);
            var elemKlassIdx = checkBlock.Instructions.IndexOf(elemKlassLoad);
            var isInstIdx = checkBlock.Instructions.IndexOf(isInstCall);
            if (arrKlassIdx < 0 || elemKlassIdx < arrKlassIdx || isInstIdx < elemKlassIdx)
                continue;

            var tailPure = true;
            for (var k = arrKlassIdx; k < checkBlock.Instructions.Length; k++)
            {
                var tailInst = checkBlock.Instructions[k];
                if (
                    !ReferenceEquals(tailInst, arrKlassLoad)
                    && !ReferenceEquals(tailInst, elemKlassLoad)
                    && !ReferenceEquals(tailInst, isInstCall)
                    && tailInst is not IrConstant
                    && !(tailInst is IrNumeric n && !IrSemantics.MayTrap(n))
                )
                {
                    tailPure = false;
                    break;
                }
            }
            if (!tailPure)
                continue;

            var failEdge = trueWhenZero ? checkBranch.WhenTrue : checkBranch.WhenFalse;
            var passEdge = trueWhenZero ? checkBranch.WhenFalse : checkBranch.WhenTrue;
            if (
                failEdge.Target == passEdge.Target
                || cfg.GetPredecessorIds(failEdge.Target) is not [var failPred]
                || failPred != checkBlock.Id
                || !IsArrayTypeMismatchThrowBlock(cfg.GetBlock(failEdge.Target))
            )
                continue;

            var storeBlock = blocks[cfg.GetBlockIndex(passEdge.Target)];
            IrValue MapToStoreBlock(IrValue val)
            {
                for (var p = 0; p < passEdge.Arguments.Length && p < storeBlock.Parameters.Length; p++)
                {
                    if (passEdge.Arguments[p] == val)
                        return storeBlock.Parameters[p];
                }
                return val;
            }
            var expectedArray = MapToStoreBlock(arrayVal);
            var expectedValue = MapToStoreBlock(storedValue);
            var coversStore = false;
            foreach (var next in storeBlock.Instructions)
            {
                if (next is IrArrayStore { ElementType.IsValueType: false } store && store.Array == expectedArray && store.Value == expectedValue)
                {
                    coversStore = true;
                    break;
                }
                if (IrSemantics.HasSideEffects(next) || IrSemantics.MayTrap(next))
                    break;
            }
            if (!coversStore)
                continue;

            var isStandaloneCheckBlock =
                checkBlock.Parameters.IsEmpty
                && checkBlock.Instructions[..arrKlassIdx].All(static i => i is IrConstant || (i is IrNumeric n && !IrSemantics.MayTrap(n)));

            if (isStandaloneCheckBlock && cfg.GetPredecessorIds(checkBlock.Id) is [var predId])
            {
                var predIdx = cfg.GetBlockIndex(predId);
                var predBlock = blocks[predIdx];
                if (predBlock.Terminator is IrConditionalBranch predBranch)
                {
                    var (nullTested, nullTrueWhenZero) = MatchZeroComparison(predBranch.Condition, defs, constants);
                    var nullBypass = nullTrueWhenZero ? predBranch.WhenTrue : predBranch.WhenFalse;
                    var nonNullEdge = nullTrueWhenZero ? predBranch.WhenFalse : predBranch.WhenTrue;
                    if (
                        nullTested == storedValue
                        && nonNullEdge.Target == checkBlock.Id
                        && nullBypass.Target == passEdge.Target
                        && nullBypass.Arguments.SequenceEqual(passEdge.Arguments)
                    )
                    {
                        blocks[predIdx] = predBlock with { Terminator = new IrBranch(predBranch.Address, passEdge) };
                        anyFolded = true;
                        continue;
                    }
                }
            }

            blocks[bIdx] = checkBlock with
            {
                Instructions =
                [
                    .. checkBlock.Instructions.Where(i =>
                        !ReferenceEquals(i, arrKlassLoad) && !ReferenceEquals(i, elemKlassLoad) && !ReferenceEquals(i, isInstCall)
                    ),
                ],
                Terminator = new IrBranch(checkBranch.Address, passEdge),
            };
            anyFolded = true;
        }

        if (!anyFolded)
            return body;

        var updated = body with { Blocks = [.. blocks] };
        updated = CfgSimplifier.Simplify(updated);
        updated = DeadCodeEliminator.Eliminate(updated);
        return updated;
    }

    private static bool IsArrayTypeMismatchThrowBlock(IrBlock block)
    {
        if (block.Terminator is IrThrowRuntimeException { Kind: RuntimeExceptionKind.ArrayTypeMismatch })
            return block.Instructions.All(static i => !IrSemantics.HasSideEffects(i) && !IrSemantics.MayTrap(i));
        if (block.Terminator is IrThrow { Exception: var thrown } && !block.Instructions.IsEmpty)
        {
            return block.Instructions[^1] is IrNewObject { ObjectType.FullName: "System.ArrayTypeMismatchException" } alloc
                && alloc.Result == thrown
                && block.Instructions[..^1].All(static i => !IrSemantics.HasSideEffects(i) && !IrSemantics.MayTrap(i));
        }
        return false;
    }

    internal static Dictionary<int, IrInstruction> BuildInstructionMap(IrMethodBody body)
    {
        var map = new Dictionary<int, IrInstruction>();
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            foreach (var res in IrSemantics.GetResults(inst))
                map[res.Id] = inst;
        }
        return map;
    }

    private static (IrValue ComparedValue, bool TrueWhenZero) MatchZeroComparison(
        IrValue condition,
        Dictionary<int, IrInstruction> defs,
        Dictionary<int, ulong> constants
    )
    {
        if (!defs.TryGetValue(condition.Id, out var def) || def is not IrNumeric num)
            return (condition, false);

        if (num.Operation == IrNumericOperation.EqualZero && num.Inputs.Length == 1)
            return (num.Inputs[0], true);

        if (num.Operation is IrNumericOperation.Equal or IrNumericOperation.NotEqual && num.Inputs.Length == 2)
        {
            var eq = num.Operation == IrNumericOperation.Equal;
            if (constants.TryGetValue(num.Inputs[1].Id, out var r) && r == 0)
                return (num.Inputs[0], eq);
            if (constants.TryGetValue(num.Inputs[0].Id, out var l) && l == 0)
                return (num.Inputs[1], eq);
        }

        return (condition, false);
    }

    private static bool TryGetConstantAddress(IrValue pointer, uint accessOffset, Dictionary<int, ulong> constants, out ulong address)
    {
        if (constants.TryGetValue(pointer.Id, out var baseAddr))
        {
            address = baseAddr + accessOffset;
            return true;
        }
        address = 0;
        return false;
    }

    private static ManagedValueType GetType(ImmutableArray<ManagedValueType> types, IrValue value) =>
        !types.IsDefault && (uint)value.Id < (uint)types.Length ? types[value.Id] : ManagedValueType.Unresolved;
}
