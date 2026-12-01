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
internal static class GuardAndHelperRewriter
{
    public static IrMethodBody Rewrite(
        IrMethodBody body,
        MethodBase currentMethod,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        AbiMethodSignature nativeSignature
    )
    {
        var working = UnwrapTrampolinesAndConstantIndirectCalls(body, frontend, layout);
        working = InternalCallRecoverer.Rewrite(working, currentMethod, frontend);
        working = FoldLazyMetadataInitGuards(working, frontend, layout);

        var types = ManagedTypePropagation.Analyze(working, currentMethod, frontend, layout, nativeSignature);
        working = ClassHierarchyRecoverer.Rewrite(working, layout, types);
        working = InterfaceDispatchRecoverer.Rewrite(working, frontend, layout, types);
        working = FoldMethodMetadataGuards(working, frontend, layout, types);
        working = FoldStaticConstructorGuards(working, frontend, layout, types);

        types = ManagedTypePropagation.Analyze(working, currentMethod, frontend, layout, nativeSignature);
        working = FoldExactTypeChecks(working, layout, types);
        working = RecoverClassPointerComparisons(working, layout, types);
        working = RewriteHelpersInBlocks(working, frontend, layout, types);
        return FoldAssignableTypeChecks(working, types);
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

    private static IrMethodBody FoldLazyMetadataInitGuards(IrMethodBody body, IManagedFrontend frontend, Il2CppRuntimeLayout layout)
    {
        var cfg = new ControlFlowGraph(body);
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

            if (
                !defs.TryGetValue(testedValue.Id, out var loadInst)
                || loadInst is not IrLoad { Access.Width: 1 or 4 } flagLoad
                || !TryGetConstantAddress(flagLoad.Pointer, flagLoad.Access.Offset, constants, out var flagAddress)
            )
            {
                continue;
            }

            var initEdge = trueWhenZero ? condBranch.WhenTrue : condBranch.WhenFalse;
            var fastEdge = trueWhenZero ? condBranch.WhenFalse : condBranch.WhenTrue;
            if (initEdge.Target == fastEdge.Target || initEdge.Target == block.Id)
                continue;

            if (cfg.GetPredecessorIds(initEdge.Target).Length != 1)
                continue;

            var initBlock = modifiedBlocks[cfg.GetBlockIndex(initEdge.Target)];
            if (!IsPureMetadataInitBlock(initBlock, flagAddress, frontend, hints, constants))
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

    private static bool IsPureMetadataInitBlock(
        IrBlock initBlock,
        ulong flagAddress,
        IManagedFrontend frontend,
        in RuntimeHelperLayoutHints hints,
        Dictionary<int, ulong> constants
    )
    {
        if (initBlock.Terminator is not IrBranch)
            return false;

        var callsInitHelper = false;
        var setsFlag = false;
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

                default:
                    return false;
            }
        }
        return callsInitHelper || setsFlag;
    }

    private static IrMethodBody FoldExactTypeChecks(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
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
            if (!Match(left, right, out var instance, out var type) && !Match(right, left, out instance, out type))
                continue;
            var failure = comparison.Operation == IrNumericOperation.Equal ? branch.WhenFalse : branch.WhenTrue;
            var success = comparison.Operation == IrNumericOperation.Equal ? branch.WhenTrue : branch.WhenFalse;
            if (
                cfg.GetBlock(failure.Target)
                is not { Instructions.IsEmpty: true, Terminator: IrThrowRuntimeException { Kind: RuntimeExceptionKind.InvalidCast } }
            )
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

    private static IrMethodBody FoldMethodMetadataGuards(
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
                || slowBlock.Instructions.Any(static inst => inst is not IrConstant and not IrDirectCall)
                || GetType(types, argument) is not { Kind: ManagedValueKind.MethodPointer, Method: { } callMethod }
                || !ReferenceEquals(method, callMethod)
                || !frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
                || helper.Kind != RuntimeHelperKind.InitializeMethodMetadata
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

            if (!defs.TryGetValue(testedValue.Id, out var loadInst) || loadInst is not IrLoad cctorLoad)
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

            if (cfg.GetPredecessorIds(slowEdge.Target).Length != 1)
                continue;

            var slowBlock = modifiedBlocks[cfg.GetBlockIndex(slowEdge.Target)];
            if (!IsSingleClassInitBlock(slowBlock, targetType, frontend, hints, valueTypes))
                continue;

            var updatedInsts = block.Instructions.Add(new IrRuntimeClassInit(condBranch.Address, targetType));
            modifiedBlocks[bIdx] = block with { Instructions = updatedInsts, Terminator = new IrBranch(condBranch.Address, fastEdge) };
            anyFolded = true;
        }

        if (!anyFolded)
            return body;

        var updated = normalizedBody with { Blocks = [.. modifiedBlocks] };
        updated = CfgSimplifier.Simplify(updated);
        updated = DeadCodeEliminator.Eliminate(updated);
        return updated;
    }

    private static bool IsSingleClassInitBlock(
        IrBlock slowBlock,
        TypeInfo expectedType,
        IManagedFrontend frontend,
        in RuntimeHelperLayoutHints hints,
        ImmutableArray<ManagedValueType> valueTypes
    )
    {
        if (slowBlock.Terminator is not IrBranch)
            return false;

        var sawClassInit = false;
        foreach (var inst in slowBlock.Instructions)
        {
            switch (inst)
            {
                case IrConstant:
                case IrLoad:
                case IrNumeric n when !IrSemantics.MayTrap(n):
                    continue;

                case IrDirectCall call
                    when call.Arguments.Length == 1
                        && frontend.TryIdentifyHelper(call.Target, hints, out var helper)
                        && helper.Kind == RuntimeHelperKind.RuntimeClassInit
                        && GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { } argType }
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
        var defs = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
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
                        && defs.GetValueOrDefault(flagValue.Id) is IrLoad { Access: { Width: 1, Offset: var offset }, Pointer: var klass }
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

                if (inst is IrStorage { Operation: IrStorageOperation.MemoryFill } fill && fill.Arguments.Length == 3)
                {
                    if (
                        constants.TryGetValue(fill.Arguments[1].Id, out var fillByte)
                        && fillByte == 0
                        && constants.TryGetValue(fill.Arguments[2].Id, out var fillSize)
                        && TryResolvePointedValueType(fill.Arguments[0], (int)fillSize, layout, valueTypes, out var zeroType)
                    )
                    {
                        insts.Add(new IrInitValue(fill.Address, fill.Arguments[0], zeroType));
                        changed = true;
                        continue;
                    }
                }

                if (inst is IrStorage { Operation: IrStorageOperation.MemoryCopy } bulkCopy && bulkCopy.Arguments.Length == 3)
                {
                    if (
                        constants.TryGetValue(bulkCopy.Arguments[2].Id, out var copyBytes)
                        && TryEmitTypedMemoryCopy(
                            bulkCopy.Address,
                            bulkCopy.Arguments[0],
                            bulkCopy.Arguments[1],
                            (int)copyBytes,
                            defs,
                            layout,
                            valueTypes,
                            ref nextId,
                            insts
                        )
                    )
                    {
                        changed = true;
                        continue;
                    }
                }

                if (inst is not IrDirectCall call || !call.Target.ManagedMethods.IsEmpty)
                {
                    insts.Add(inst);
                    continue;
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
                        if (
                            GetType(valueTypes, call.Arguments[0])
                                is { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { } exchangedType }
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
                                insts.Add(
                                    new IrManagedCall(
                                        call.Address,
                                        IrManagedCallKind.Static,
                                        exchange,
                                        null,
                                        call.Arguments,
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
                        if (GetType(valueTypes, call.Arguments[0]) is { Kind: ManagedValueKind.ClassPointer, Type: { IsArray: true } szArrType })
                        {
                            insts.Add(new IrNewArray(call.Address, szArrType, [call.Arguments[1]], call.Results[0]));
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
                        if (
                            GetType(valueTypes, call.Arguments[0]) is
                            { Kind: ManagedValueKind.ObjectReference, Type: { IsValueType: true } unboxType }
                        )
                        {
                            insts.Add(new IrUnbox(call.Address, unboxType, call.Arguments[0], UnboxAny: false, call.Results[0]));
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
                        if (
                            constants.TryGetValue(call.Arguments[1].Id, out var mzVal)
                            && mzVal == 0
                            && constants.TryGetValue(call.Arguments[2].Id, out var mzSize)
                            && TryResolvePointedValueType(call.Arguments[0], (int)mzSize, layout, valueTypes, out var mzType)
                        )
                        {
                            insts.Add(new IrInitValue(call.Address, call.Arguments[0], mzType));
                            if (call.Results.Length == 1)
                                replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.MemoryCopy when call.Arguments.Length == 3:
                        if (
                            constants.TryGetValue(call.Arguments[2].Id, out var mcSize)
                            && TryEmitTypedMemoryCopy(
                                call.Address,
                                call.Arguments[0],
                                call.Arguments[1],
                                (int)mcSize,
                                defs,
                                layout,
                                valueTypes,
                                ref nextId,
                                insts
                            )
                        )
                        {
                            if (call.Results.Length == 1)
                                replacements[call.Results[0].Id] = call.Arguments[0];
                            changed = true;
                            continue;
                        }
                        break;

                    case RuntimeHelperKind.RaiseException when call.Arguments.Length >= 1 && block.Terminator is IrTrap:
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
        IrValue dstPtr,
        IrValue srcPtr,
        int copyBytes,
        Dictionary<int, IrInstruction> defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder insts
    )
    {
        if (
            !TryResolvePointedValueType(dstPtr, copyBytes, layout, valueTypes, out var valType)
            && !TryResolvePointedValueType(srcPtr, copyBytes, layout, valueTypes, out valType)
        )
        {
            return false;
        }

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
