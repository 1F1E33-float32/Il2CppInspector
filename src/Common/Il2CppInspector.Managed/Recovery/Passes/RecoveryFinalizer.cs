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

/// <summary>Lowers entry ABI parameters, wraps remaining native operations with diagnostics and verifies SSA invariants.</summary>
internal static partial class RecoveryFinalizer
{
    public static RecoveryResult Finalize(
        MethodBase method,
        IrMethodBody body,
        AbiMethodSignature nativeSignature,
        ImmutableArray<ManagedLocalSlot> localSlots,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout
    )
    {
        var working = GuardAndHelperRewriter.ElideRedundantClassInits(body);
        working = SweepDeadRuntimePointerLoads(working, method, frontend, layout, nativeSignature, out _);

        var preTypes = ManagedTypePropagation.Analyze(working, method, frontend, layout, nativeSignature);
        var (abiLowered, managedParameters, paramEntryIndices, hasUnloweredAbiParams, finalSlots) = LowerEntryAbiSignature(
            working,
            nativeSignature,
            localSlots,
            layout,
            preTypes
        );
        working = SweepDeadRuntimePointerLoads(abiLowered, method, frontend, layout, nativeSignature: null, out _, managedParameters);
        while (true)
        {
            var types = ManagedTypePropagation.Analyze(working, method, frontend, layout, managedParameters: managedParameters);
            var normalized = NormalizePackedValueJoins(working, types, layout, ref finalSlots);
            if (ReferenceEquals(working, normalized))
                break;
            working = normalized;
        }
        working = NormalizeBooleanSelects(
            working,
            ManagedTypePropagation.Analyze(working, method, frontend, layout, managedParameters: managedParameters)
        );

        var diagnostics = ImmutableArray.CreateBuilder<RecoveryDiagnostic>();
        if (hasUnloweredAbiParams)
        {
            var startAddr = method.VirtualAddress?.Start ?? working.Blocks[0].Terminator.Address;
            diagnostics.Add(new(startAddr, "Hidden ABI parameter remained live in unrecovered native operations."));
        }
        working = WrapUnresolvedOperations(working, frontend, layout, diagnostics);
        working = SsaBuilder.CompactValueIds(working);

        var compactedEntryParams = working.Blocks[0].Parameters;
        var reboundParams = ImmutableArray.CreateBuilder<ManagedParameter>(managedParameters.Length);
        for (var i = 0; i < managedParameters.Length; i++)
        {
            var entryIdx = paramEntryIndices[i];
            var boundVal = (uint)entryIdx < (uint)compactedEntryParams.Length ? compactedEntryParams[entryIdx] : managedParameters[i].Value;
            reboundParams.Add(managedParameters[i] with { Value = boundVal });
        }
        var finalParameters = reboundParams.ToImmutable();

        var finalValueTypes = ManagedTypePropagation.Analyze(working, method, frontend, layout, managedParameters: finalParameters);
        if (method.ContainsGenericParameters)
        {
            CheckOpenGenericSpecialization(working, finalValueTypes, diagnostics);
            foreach (var value in CollectUsedValueIds(working))
            {
                if (finalValueTypes[value].Kind != ManagedValueKind.Conflict)
                    continue;
                // Reject this compiled candidate before MethodRecovery selects it
                // as the canonical open body, so another instantiation can be tried.
                diagnostics.Add(new(method.VirtualAddress?.Start ?? 0, $"Compiled instantiation left conflicting types at SSA value %{value}."));
                break;
            }
        }
        IrVerifier.Verify(working, IrVerificationMode.Ssa);

        var returnType = nativeSignature.ManagedReturnType ?? layout.SystemVoidType;
        var recoveredBody = new RecoveredMethodBody(method, working, returnType, finalParameters, finalSlots, finalValueTypes);
        var diagArray = diagnostics.ToImmutable();
        var status = diagArray.IsEmpty ? RecoveryStatus.Complete : RecoveryStatus.Partial;
        return new(status, recoveredBody, diagArray);
    }

    internal static IrMethodBody SimplifyGraph(IrMethodBody body)
    {
        var maxVal = Math.Max(body.ValueCount - 1, ManagedTypePropagation.ComputeMaxValueId(body));
        var current = body.ValueCount <= maxVal ? body with { ValueCount = maxVal + 1 } : body;
        current = DeadCodeEliminator.Eliminate(current);
        var sccp = SparseConstantPropagation.Analyze(new ControlFlowGraph(current), new DefUseIndex(current));
        current = InstructionSimplifier.MaterializeConstants(current, sccp, out _);
        var constants = ManagedTypePropagation.BuildConstantMap(current);
        current = CfgSimplifier.Simplify(current, value => constants.TryGetValue(value.Id, out var bits) ? bits : null);
        current = InstructionSimplifier.FoldTrivialBlockParameters(current, out _);
        current = DeadCodeEliminator.Eliminate(current);
        return current;
    }

    internal static IrMethodBody NormalizeBooleanSelects(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var uses = new DefUseIndex(body);
        var blocks = body.Blocks.ToDictionary(static b => b.Id);
        var cfg = new ControlFlowGraph(body);
        var booleanJoins = new HashSet<int>();
        foreach (var block in body.Blocks.Skip(1))
            for (var p = 0; p < block.Parameters.Length; p++)
            {
                var parameter = block.Parameters[p];
                if (
                    parameter.Type == IrType.Int32
                    && types[parameter.Id].Kind == ManagedValueKind.Conflict
                    && !uses.GetUses(parameter).IsEmpty
                    && uses.GetUses(parameter)
                        .All(u =>
                            u.Kind == ValueUseKind.TerminatorCondition && blocks[u.BlockId].Terminator is IrConditionalBranch
                            || u.Kind == ValueUseKind.InstructionOperand
                                && blocks[u.BlockId].Instructions[u.InstructionIndex] is IrNumeric { Operation: IrNumericOperation.EqualZero }
                        )
                    && cfg.GetIncomingEdges(block.Id).All(e => IsTruthOperand(types[e.Edge.Arguments[p].Id]))
                )
                    booleanJoins.Add(parameter.Id);
            }
        var next = body.ValueCount;
        var changed = false;
        var result = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                if (
                    instruction is not IrSelect select
                    || select.Result.Type is not (IrType.Int32 or IrType.Int64)
                    || types[select.Result.Id].Kind != ManagedValueKind.Conflict
                    || !IsTruthOperand(types[select.WhenTrue.Id])
                    || !IsTruthOperand(types[select.WhenFalse.Id])
                    || uses.GetUses(select.Result).IsEmpty
                    || !uses.GetUses(select.Result)
                        .All(u => u.Kind == ValueUseKind.TerminatorCondition && blocks[u.BlockId].Terminator is IrConditionalBranch)
                )
                {
                    instructions.Add(instruction);
                    continue;
                }
                // Wasm selects can mix an object address with an integer sentinel.
                // Only a truth test observes this result, so each arm can retain its
                // managed representation and contribute its nonzero predicate.
                var zero = new IrValue(next++, select.Result.Type);
                var whenTrue = new IrValue(next++, IrType.Int32);
                var whenFalse = new IrValue(next++, IrType.Int32);
                var predicate = new IrValue(next++, IrType.Int32);
                instructions.Add(new IrConstant(select.Address, zero, 0));
                instructions.Add(new IrNumeric(select.Address, IrNumericOperation.NotEqual, [select.WhenTrue, zero], whenTrue));
                instructions.Add(new IrNumeric(select.Address, IrNumericOperation.NotEqual, [select.WhenFalse, zero], whenFalse));
                instructions.Add(select with { WhenTrue = whenTrue, WhenFalse = whenFalse, Result = predicate });
                foreach (var use in uses.GetUses(select.Result))
                {
                    var consumer = blocks[use.BlockId];
                    blocks[use.BlockId] = consumer with { Terminator = ((IrConditionalBranch)consumer.Terminator) with { Condition = predicate } };
                }
                changed = true;
            }
            var source = blocks[block.Id];
            blocks[block.Id] = source with
            {
                Terminator = source.Terminator switch
                {
                    IrBranch branch => branch with { Edge = Edge(branch.Edge) },
                    IrConditionalBranch branch => branch with { WhenTrue = Edge(branch.WhenTrue), WhenFalse = Edge(branch.WhenFalse) },
                    IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Edge)], Default = Edge(branch.Default) },
                    _ => source.Terminator,
                },
            };
            result.Add(block with { Instructions = instructions.ToImmutable() });

            IrEdge Edge(IrEdge edge)
            {
                var arguments = edge.Arguments.ToBuilder();
                for (var p = 0; p < arguments.Count; p++)
                {
                    if (!booleanJoins.Contains(blocks[edge.Target].Parameters[p].Id))
                        continue;
                    var zero = new IrValue(next++, IrType.Int32);
                    var predicate = new IrValue(next++, IrType.Int32);
                    instructions.Add(new IrConstant(block.Terminator.Address, zero, 0));
                    instructions.Add(new IrNumeric(block.Terminator.Address, IrNumericOperation.NotEqual, [arguments[p], zero], predicate));
                    arguments[p] = predicate;
                    changed = true;
                }
                return edge with { Arguments = arguments.ToImmutable() };
            }
        }
        return changed ? body with { Blocks = [.. result.Select(b => b with { Terminator = blocks[b.Id].Terminator })], ValueCount = next } : body;

        static bool IsTruthOperand(ManagedValueType type) =>
            type.Kind
                is ManagedValueKind.ObjectReference
                    or ManagedValueKind.ByRef
                    or ManagedValueKind.StackSlotAddress
                    or ManagedValueKind.Null
                    or ManagedValueKind.ZeroConstant
            || type is { Kind: ManagedValueKind.Scalar, Type.FullName: not ("System.Single" or "System.Double" or "System.Decimal") };
    }

    internal static IrMethodBody SweepDeadRuntimePointerLoads(
        IrMethodBody body,
        MethodBase method,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        AbiMethodSignature nativeSignature,
        out bool removedLoads,
        ImmutableArray<ManagedParameter> managedParameters = default
    )
    {
        removedLoads = false;
        var current = SimplifyGraph(body);
        while (true)
        {
            var maxVal = Math.Max(current.ValueCount - 1, ManagedTypePropagation.ComputeMaxValueId(current));
            var normalized = current.ValueCount <= maxVal ? current with { ValueCount = maxVal + 1 } : current;
            var types = ManagedTypePropagation.Analyze(normalized, method, frontend, layout, nativeSignature, managedParameters);
            var defUse = new DefUseIndex(normalized);
            var constants = ManagedTypePropagation.BuildConstantMap(normalized);
            var usedIds = CollectUsedValueIds(normalized);
            var changed = false;
            var cfg = new ControlFlowGraph(normalized);
            var dominators = DominatorTree.Compute(cfg);
            var nonNullEntries = new List<(int Block, int Value)>();
            foreach (var candidate in normalized.Blocks)
            {
                if (candidate.Terminator is not IrConditionalBranch branch || !cfg.IsReachable(candidate.Id))
                    continue;
                var tested = branch.Condition;
                var nonNullEdge = branch.WhenTrue;
                if (defUse.GetDefinition(tested).Instruction is IrNumeric { Operation: IrNumericOperation.EqualZero, Inputs: [var input] })
                {
                    tested = input;
                    nonNullEdge = branch.WhenFalse;
                }
                if (
                    types[tested.Id].Kind == ManagedValueKind.ObjectReference
                    && nonNullEdge.Target != cfg.EntryBlock.Id
                    && cfg.GetIncomingEdges(nonNullEdge.Target).Length == 1
                )
                    nonNullEntries.Add((nonNullEdge.Target, tested.Id));
            }

            var blocks = ImmutableArray.CreateBuilder<IrBlock>(normalized.Blocks.Length);
            var dereferencedByBlock = normalized.Blocks.ToDictionary(static b => b.Id, CollectManagedDereferencedReceivers);
            foreach (var block in normalized.Blocks)
            {
                var dereferencedReceivers = new HashSet<int>();
                for (var parent = dominators.GetImmediateDominator(block.Id); parent is { } id; parent = dominators.GetImmediateDominator(id))
                    dereferencedReceivers.UnionWith(dereferencedByBlock[id]);
                foreach (var (entry, value) in nonNullEntries)
                    if (dominators.Dominates(entry, block.Id))
                        dereferencedReceivers.Add(value);
                var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
                for (var i = 0; i < block.Instructions.Length; i++)
                {
                    var inst = block.Instructions[i];
                    if (
                        inst is IrLoad ld
                        && !usedIds.Contains(ld.Result.Id)
                        && IsRemovableDeadMetadataOrVTableLoad(ld, block, i, constants, defUse, types, dereferencedReceivers, frontend, layout)
                    )
                    {
                        changed = true;
                        continue;
                    }
                    insts.Add(inst);
                    if (GetManagedDereferencedReceiver(inst) is { } receiver)
                        dereferencedReceivers.Add(receiver.Id);
                }
                blocks.Add(block with { Instructions = insts.ToImmutable() });
            }

            if (!changed)
            {
                var checkedBody = LowerDeadObjectHeaderCheck(normalized, usedIds, defUse, types, layout);
                if (ReferenceEquals(checkedBody, normalized))
                    break;
                removedLoads = true;
                current = SimplifyGraph(checkedBody);
                continue;
            }

            removedLoads = true;
            current = normalized with { Blocks = blocks.ToImmutable() };
            current = MemoryAndCallRecoverer.SweepUnusedInterfaceLookups(current, frontend, layout);
            current = SimplifyGraph(current);
        }
        return current;
    }

    private static IrMethodBody LowerDeadObjectHeaderCheck(
        IrMethodBody body,
        HashSet<int> usedIds,
        DefUseIndex definitions,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout
    )
    {
        foreach (var block in body.Blocks)
        {
            for (var i = 0; i < block.Instructions.Length; i++)
            {
                if (
                    block.Instructions[i] is not IrLoad load
                    || usedIds.Contains(load.Result.Id)
                    || load.Access.MemoryIndex != 0
                    || load.Access.Width != layout.PointerSize
                )
                    continue;
                var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, definitions);
                if (
                    address.Base is not { } receiver
                    || address.Index is not null
                    || address.Offset != 0
                    || types[receiver.Id].Kind != ManagedValueKind.ObjectReference
                )
                    continue;
                // The unused klass pointer still performs a null check. Retain
                // that check at the original instruction, including its order
                // relative to side effects, instead of requiring a native load.
                var continuation = body.Blocks.Max(static b => b.Id) + 1;
                var failed = continuation + 1;
                var checkedBlock = block with
                {
                    Instructions = block.Instructions[..i],
                    Terminator = new IrConditionalBranch(load.Address, receiver, new(continuation, []), new(failed, [])),
                };
                return body with
                {
                    Blocks = body
                        .Blocks.SetItem(body.Blocks.IndexOf(block), checkedBlock)
                        .Add(new(continuation, [], block.Instructions[(i + 1)..], block.Terminator))
                        .Add(new(failed, [], [], new IrThrowRuntimeException(load.Address, RuntimeExceptionKind.NullReference))),
                };
            }
        }
        return body;
    }

    private static bool IsRemovableDeadMetadataOrVTableLoad(
        IrLoad load,
        IrBlock block,
        int loadIndex,
        Dictionary<int, ulong> constants,
        DefUseIndex defUse,
        ImmutableArray<ManagedValueType> types,
        HashSet<int> dereferencedReceivers,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout
    )
    {
        if (
            constants.TryGetValue(load.Pointer.Id, out var constPtr)
            && (
                layout.IsMappedDataAddress(constPtr + load.Access.Offset, load.Access.Width)
                || load.Access.Width == layout.PointerSize && frontend.IsCorlibImageGlobal(constPtr + load.Access.Offset)
            )
        )
            return true;

        var addr = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defUse);
        if (
            addr.IsConstant
            && addr.Offset > 0
            && (
                layout.IsMappedDataAddress((ulong)addr.Offset, load.Access.Width)
                || load.Access.Width == layout.PointerSize && frontend.IsCorlibImageGlobal((ulong)addr.Offset)
            )
        )
            return true;

        if (addr.Base is not { } baseVal || addr.Index is not null || (uint)baseVal.Id >= (uint)types.Length)
            return false;

        var baseKind = types[baseVal.Id].Kind;
        if (
            load.Access.MemoryIndex == 0
            && baseKind is ManagedValueKind.Value or ManagedValueKind.StackSlotAddress
            && types[baseVal.Id].Type is { } valueType
            && Il2CppRuntimeLayout.IsStructAggregate(valueType)
            && !Il2CppRuntimeLayout.IsExplicitLayout(valueType)
            && addr.Offset >= 0
            && addr.Offset <= layout.GetValueStorageSize(valueType) - load.Access.Width
        )
        {
            // Copies can leave unused packed reads of references and padding.
            // A local or by-value aggregate already supplies valid storage; its
            // discarded native bits need no integer representation in the CLR.
            return true;
        }
        if (
            baseKind
            is ManagedValueKind.ClassPointer
                or ManagedValueKind.MethodPointer
                or ManagedValueKind.FieldPointer
                or ManagedValueKind.TypeHandlePointer
                or ManagedValueKind.RgctxPointer
                or ManagedValueKind.VTableMethodPointer
                or ManagedValueKind.InterfaceInvokeDataPointer
        )
        {
            return true;
        }

        // A managed dereference on the dominating normal path, or the next observable
        // instruction in this block, already checks this SSA object for null.
        return baseKind == ManagedValueKind.ObjectReference
            && addr.Offset == 0
            && load.Access.Width == layout.PointerSize
            && (
                dereferencedReceivers.Contains(baseVal.Id)
                || defUse.GetDefinition(baseVal).Instruction is IrNewArray or IrNewObject
                || IsImmediatelyDereferenced(block, loadIndex, baseVal)
            );
    }

    private static bool IsImmediatelyDereferenced(IrBlock block, int loadIndex, IrValue receiver)
    {
        for (var j = loadIndex + 1; j < block.Instructions.Length; j++)
        {
            var next = block.Instructions[j];
            if (GetManagedDereferencedReceiver(next) is { } nextReceiver && nextReceiver.Id == receiver.Id)
                return true;
            if (!IrSemantics.IsPureExpression(next))
                return false;
        }
        return false;
    }

    private static HashSet<int> CollectManagedDereferencedReceivers(IrBlock block)
    {
        var set = new HashSet<int>();
        foreach (var inst in block.Instructions)
        {
            if (GetManagedDereferencedReceiver(inst) is { } receiver)
                set.Add(receiver.Id);
        }
        return set;
    }

    private static IrValue? GetManagedDereferencedReceiver(IrInstruction instruction) =>
        instruction switch
        {
            IrManagedCall
            {
                DispatchKind: IrManagedCallKind.Virtual or IrManagedCallKind.Interface or IrManagedCallKind.DelegateInvoke,
                Receiver: { } r
            } => r,
            IrFieldLoad field => field.Instance,
            IrFieldStore field => field.Instance,
            IrArrayLength array => array.Array,
            IrArrayLoad array => array.Array,
            IrArrayStore array => array.Array,
            IrArrayElementAddress array => array.Array,
            _ => null,
        };

    private static void CheckOpenGenericSpecialization(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> valueTypes,
        ImmutableArray<RecoveryDiagnostic>.Builder diagnostics
    )
    {
        foreach (var block in body.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                if (
                    inst is IrSlotStore store
                    && valueTypes[store.Value.Id].Type is { IsGenericParameter: true } parameter
                    && store.SlotType.IsValueType
                    && !store.SlotType.ContainsGenericParameters
                )
                {
                    diagnostics.Add(
                        new(
                            store.Address,
                            $"Compiled instantiation specialized generic parameter '{parameter.Name}' into local storage '{store.SlotType.FullName}'."
                        )
                    );
                    return;
                }
                if (
                    inst is IrNumeric num
                    && num.Operation is not (IrNumericOperation.Equal or IrNumericOperation.NotEqual or IrNumericOperation.EqualZero)
                )
                {
                    foreach (var op in num.Inputs)
                    {
                        if ((uint)op.Id < (uint)valueTypes.Length && valueTypes[op.Id].Type is { IsGenericParameter: true } gp)
                        {
                            diagnostics.Add(
                                new(num.Address, $"Compiled instantiation specialized numeric '{num.Operation}' on generic parameter '{gp.Name}'.")
                            );
                            return;
                        }
                    }
                }
            }
        }
    }

    private static (
        IrMethodBody Body,
        ImmutableArray<ManagedParameter> ManagedParameters,
        ImmutableArray<int> ParameterEntryIndices,
        bool HasUnloweredAbiParameters,
        ImmutableArray<ManagedLocalSlot> LocalSlots
    ) LowerEntryAbiSignature(
        IrMethodBody body,
        AbiMethodSignature nativeSignature,
        ImmutableArray<ManagedLocalSlot> existingSlots,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> valueTypes
    )
    {
        var nextId = Math.Max(body.ValueCount, ManagedTypePropagation.ComputeMaxValueId(body) + 1);
        var working = body.ValueCount < nextId ? body with { ValueCount = nextId } : body;
        var slots = existingSlots;
        var entryParams = working.Blocks[0].Parameters;

        var retBufBindingIdx = -1;
        for (var i = 0; i < nativeSignature.Parameters.Length && i < entryParams.Length; i++)
        {
            if (nativeSignature.Parameters[i].Role == AbiParameterRole.ReturnBuffer)
            {
                retBufBindingIdx = i;
                break;
            }
        }

        var returnBufferLifted = false;
        if (retBufBindingIdx >= 0 && nativeSignature.ManagedReturnType is { } retStructType)
        {
            var retBufParam = entryParams[retBufBindingIdx];
            if (CanLiftReturnBufferParameter(working, retBufParam))
            {
                (working, slots) = PromoteReturnBufferToSlotAndReturns(working, retBufParam, retStructType, slots, layout, ref nextId);
                returnBufferLifted = true;
            }
        }

        if (
            !nativeSignature.UsesReturnBuffer
            && nativeSignature.ManagedReturnType is { IsValueType: false, IsByRef: false, IsPointer: false } refRetType
            && refRetType.FullName != "System.Void"
        )
        {
            working = MaterializeNullReturnConstants(working, refRetType, valueTypes, ref nextId);
        }

        var parameterAddresses = new Dictionary<int, IrValue>();
        var parameterCopies = ImmutableArray.CreateBuilder<IrInstruction>();
        foreach (var (binding, index) in nativeSignature.Parameters.Select(static (binding, index) => (binding, index)))
        {
            if (binding.Role != AbiParameterRole.Parameter || !binding.PassedByAddress || !Il2CppRuntimeLayout.IsStructAggregate(binding.ManagedType))
                continue;
            var parameter = entryParams[index];
            if (
                !working.Blocks.Any(b =>
                    IrSemantics.GetEdges(b.Terminator).Any(e => e.Arguments.Contains(parameter))
                    || b.Instructions.OfType<IrManagedCall>()
                        .Any(call =>
                            call.Receiver == parameter
                            || call.Arguments.Where(
                                    (argument, i) =>
                                        argument == parameter
                                        && call.Method.DeclaredParameters[i].ParameterType is { IsByRef: true } or { IsPointer: true }
                                )
                                .Any()
                        )
                )
            )
                continue;
            // The native ABI passes a by-value struct through a pointer. Once
            // that pointer joins another address or is passed to a managed call,
            // retain one local copy so address identity and mutations survive.
            var slotIndex = slots.Length;
            var size = layout.GetValueStorageSize(binding.ManagedType);
            var frameOffset = slots.IsEmpty ? 0 : slots.Max(static s => s.FrameOffset + s.ByteSize);
            var address = new IrValue(nextId++, parameter.Type);
            var sourceAddress = working.Blocks[0].Terminator.Address;
            parameterCopies.Add(new IrSlotStore(sourceAddress, slotIndex, binding.ManagedType, parameter));
            parameterCopies.Add(new IrSlotAddress(sourceAddress, slotIndex, binding.ManagedType, address));
            parameterAddresses.Add(parameter.Id, address);
            slots = slots.Add(new(slotIndex, frameOffset, size, binding.ManagedType, true));
        }
        if (parameterAddresses.Count != 0)
        {
            IrValue Map(IrValue value) => parameterAddresses.GetValueOrDefault(value.Id, value);
            working = working with
            {
                Blocks =
                [
                    .. working.Blocks.Select(b =>
                        b with
                        {
                            Instructions = [.. b.Instructions.Select(i => IrSemantics.RewriteOperands(i, Map))],
                            Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                        }
                    ),
                ],
                ValueCount = nextId,
            };
            working = working with
            {
                Blocks = working.Blocks.SetItem(0, working.Blocks[0] with { Instructions = [.. parameterCopies, .. working.Blocks[0].Instructions] }),
            };
        }

        var usedIds = CollectUsedValueIds(working);
        var currentEntry = working.Blocks[0];
        var keptEntryParams = ImmutableArray.CreateBuilder<IrValue>(currentEntry.Parameters.Length);
        var keptSigParams = ImmutableArray.CreateBuilder<IrType>(currentEntry.Parameters.Length);
        var managedParams = ImmutableArray.CreateBuilder<ManagedParameter>(currentEntry.Parameters.Length);
        var paramEntryIndices = ImmutableArray.CreateBuilder<int>(currentEntry.Parameters.Length);
        var hasUnloweredAbi = nativeSignature.UsesReturnBuffer && !returnBufferLifted;

        for (var i = 0; i < currentEntry.Parameters.Length; i++)
        {
            var paramVal = currentEntry.Parameters[i];
            if (i < nativeSignature.Parameters.Length)
            {
                var binding = nativeSignature.Parameters[i];
                if (binding.Role is AbiParameterRole.MethodInfo or AbiParameterRole.ReturnBuffer)
                {
                    if (!usedIds.Contains(paramVal.Id))
                        continue;
                    hasUnloweredAbi = true;
                }
                else
                {
                    paramEntryIndices.Add(keptEntryParams.Count);
                    managedParams.Add(new(binding.ParameterIndex, binding.Role == AbiParameterRole.This, binding.ManagedType, paramVal));
                }
            }

            keptEntryParams.Add(paramVal);
            keptSigParams.Add(paramVal.Type);
        }

        var newResults = returnBufferLifted
            ? ImmutableArray.Create(GuardAndHelperRewriter.ValueLoadIrType(nativeSignature.ManagedReturnType, layout.PointerSize))
            : working.Signature.Results;

        var updatedBlocks = working.Blocks.SetItem(0, currentEntry with { Parameters = keptEntryParams.ToImmutable() });
        var updatedSig = new IrSignature(keptSigParams.ToImmutable(), newResults);
        var finalBody = working with { Signature = updatedSig, Blocks = updatedBlocks, ValueCount = Math.Max(working.ValueCount, nextId) };
        return (finalBody, managedParams.ToImmutable(), paramEntryIndices.ToImmutable(), hasUnloweredAbi, slots);
    }

    private static bool CanLiftReturnBufferParameter(IrMethodBody body, IrValue retBufParam)
    {
        foreach (var block in body.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                var ops = IrSemantics.GetOperands(inst);
                if (!ops.Contains(retBufParam))
                    continue;

                var allowed = inst switch
                {
                    IrIndirectStore s => s.AddressOperand == retBufParam && s.Value != retBufParam,
                    IrIndirectLoad l => l.AddressOperand == retBufParam,
                    IrInitValue i => i.TargetAddress == retBufParam,
                    IrFieldLoad f => f.Instance == retBufParam,
                    IrFieldStore f => f.Instance == retBufParam && f.Value != retBufParam,
                    IrFieldAddress f => f.Instance == retBufParam,
                    IrManagedCall c => IsAllowedReturnBufferCallUse(c, retBufParam),
                    _ => false,
                };
                if (!allowed)
                    return false;
            }

            if (IrSemantics.GetDirectTerminatorOperands(block.Terminator).Contains(retBufParam))
                return false;
            foreach (var edge in IrSemantics.GetEdges(block.Terminator))
            {
                if (edge.Arguments.Contains(retBufParam))
                    return false;
            }
        }
        return true;
    }

    private static bool IsAllowedReturnBufferCallUse(IrManagedCall call, IrValue retBufParam)
    {
        if (call.Receiver == retBufParam && !call.Method.DeclaringType.IsValueType && !call.Method.DeclaringType.IsGenericParameter)
            return false;

        var declared = call.Method.DeclaredParameters;
        for (var i = 0; i < call.Arguments.Length; i++)
        {
            if (call.Arguments[i] != retBufParam)
                continue;
            if (i >= declared.Count)
                return false;
            var pType = declared[i].ParameterType;
            if (!pType.IsByRef && !pType.IsPointer)
                return false;
        }
        return true;
    }

    private static (IrMethodBody Body, ImmutableArray<ManagedLocalSlot> Slots) PromoteReturnBufferToSlotAndReturns(
        IrMethodBody body,
        IrValue retBufParam,
        TypeInfo retType,
        ImmutableArray<ManagedLocalSlot> existingSlots,
        Il2CppRuntimeLayout layout,
        ref int nextId
    )
    {
        var slotIdx = existingSlots.Length;
        var slotByteSize = Math.Max(1, layout.GetValueStorageSize(retType));
        var nextFrameOffset = existingSlots.IsEmpty ? 0 : existingSlots[^1].FrameOffset + existingSlots[^1].ByteSize;
        var retIrType = GuardAndHelperRewriter.ValueLoadIrType(retType, layout.PointerSize);
        var ptrIrType = layout.PointerSize == 8 ? IrType.Int64 : IrType.Int32;

        if (TryLiftDirectReturnStores(body, retBufParam, retType, retIrType, out var directBody))
            return (directBody, existingSlots);

        var slotAddrVal = new IrValue(nextId++, ptrIrType);
        var needsAddress = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);

        for (var bIdx = 0; bIdx < body.Blocks.Length; bIdx++)
        {
            var block = body.Blocks[bIdx];
            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length + 2);

            foreach (var inst in block.Instructions)
            {
                if (inst is IrIndirectStore st && st.AddressOperand == retBufParam && Il2CppRuntimeLayout.TypesMatch(st.ValueType, retType))
                {
                    insts.Add(new IrSlotStore(st.Address, slotIdx, retType, st.Value));
                    continue;
                }
                if (inst is IrIndirectLoad ld && ld.AddressOperand == retBufParam && Il2CppRuntimeLayout.TypesMatch(ld.ValueType, retType))
                {
                    insts.Add(new IrSlotLoad(ld.Address, slotIdx, retType, ld.Result));
                    continue;
                }

                if (IrSemantics.GetOperands(inst).Contains(retBufParam))
                {
                    needsAddress = true;
                    insts.Add(IrSemantics.RewriteOperands(inst, v => v == retBufParam ? slotAddrVal : v));
                    continue;
                }

                insts.Add(inst);
            }

            var term = block.Terminator;
            if (term is IrReturn { Values.IsEmpty: true } retTerm)
            {
                var retVal = new IrValue(nextId++, retIrType);
                insts.Add(new IrSlotLoad(retTerm.Address, slotIdx, retType, retVal));
                term = new IrReturn(retTerm.Address, [retVal]);
            }

            blocks.Add(block with { Instructions = insts.ToImmutable(), Terminator = term });
        }

        if (needsAddress)
        {
            var entry = blocks[0];
            var entryAddr = entry.Instructions.FirstOrDefault()?.Address ?? entry.Terminator.Address;
            blocks[0] = entry with { Instructions = entry.Instructions.Insert(0, new IrSlotAddress(entryAddr, slotIdx, retType, slotAddrVal)) };
        }

        var newSlot = new ManagedLocalSlot(slotIdx, nextFrameOffset, slotByteSize, retType, needsAddress);
        return (body with { Blocks = blocks.ToImmutable(), ValueCount = nextId }, existingSlots.Add(newSlot));
    }

    private static bool TryLiftDirectReturnStores(IrMethodBody body, IrValue retBufParam, TypeInfo retType, IrType retIrType, out IrMethodBody lifted)
    {
        lifted = null;
        var totalUses = 0;
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
            totalUses += IrSemantics.GetOperands(inst).Count(v => v == retBufParam);

        var returnStores = 0;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            if (block.Terminator is not IrReturn { Values.IsEmpty: true } ret)
            {
                blocks.Add(block);
                continue;
            }
            if (
                block.Instructions.IsEmpty
                || block.Instructions[^1] is not IrIndirectStore st
                || st.AddressOperand != retBufParam
                || st.Value.Type != retIrType
                || !Il2CppRuntimeLayout.TypesMatch(st.ValueType, retType)
            )
            {
                return false;
            }

            returnStores++;
            blocks.Add(
                block with
                {
                    Instructions = block.Instructions.RemoveAt(block.Instructions.Length - 1),
                    Terminator = new IrReturn(ret.Address, [st.Value]),
                }
            );
        }

        if (returnStores == 0 || returnStores != totalUses)
            return false;

        lifted = body with { Blocks = blocks.ToImmutable() };
        return true;
    }

    private static IrMethodBody MaterializeNullReturnConstants(
        IrMethodBody body,
        TypeInfo returnType,
        ImmutableArray<ManagedValueType> valueTypes,
        ref int nextId
    )
    {
        var defs = GuardAndHelperRewriter.BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);

        foreach (var block in body.Blocks)
        {
            if (block.Terminator is IrReturn { Values: [var rv] } ret)
            {
                var isZero =
                    (!valueTypes.IsDefault && (uint)rv.Id < (uint)valueTypes.Length && valueTypes[rv.Id].Kind == ManagedValueKind.ZeroConstant)
                    || (constants.TryGetValue(rv.Id, out var bits) && bits == 0);
                if (isZero && (!defs.TryGetValue(rv.Id, out var def) || def is not IrNullConstant))
                {
                    var nullVal = new IrValue(nextId++, rv.Type);
                    var insts = block.Instructions.Add(new IrNullConstant(ret.Address, returnType, nullVal));
                    blocks.Add(block with { Instructions = insts, Terminator = new IrReturn(ret.Address, [nullVal]) });
                    changed = true;
                    continue;
                }
            }
            blocks.Add(block);
        }

        return changed ? body with { Blocks = blocks.ToImmutable(), ValueCount = nextId } : body;
    }

    private static IrMethodBody WrapUnresolvedOperations(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<RecoveryDiagnostic>.Builder diagnostics
    )
    {
        var cfg = new ControlFlowGraph(body);
        var spGlobal = frontend.StackPointerGlobalIndex;
        var hints = layout.HelperHints;
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);

        foreach (var block in body.Blocks)
        {
            if (!cfg.IsReachable(block.Id))
            {
                blocks.Add(block);
                continue;
            }

            var insts = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
            {
                if (TryClassifyUnresolvedInstruction(inst, spGlobal, frontend, hints, out var reason, out var message))
                {
                    diagnostics.Add(new(inst.Address, message));
                    insts.Add(
                        new IrUnresolvedInstruction(inst.Address, reason, message, inst, IrSemantics.GetOperands(inst), IrSemantics.GetResults(inst))
                    );
                    changed = true;
                }
                else
                {
                    insts.Add(inst);
                }
            }

            var term = block.Terminator;
            if (term is IrTrap trap)
            {
                var msg = $"Unrecovered native trap at 0x{trap.Address:X}.";
                diagnostics.Add(new(trap.Address, msg));
                term = new IrUnresolvedTerminator(trap.Address, IrUnresolvedReason.UnresolvedTrap, msg, trap);
                changed = true;
            }

            blocks.Add(block with { Instructions = insts.ToImmutable(), Terminator = term });
        }

        return changed ? body with { Blocks = blocks.ToImmutable() } : body;
    }

    private static bool TryClassifyUnresolvedInstruction(
        IrInstruction inst,
        uint? spGlobal,
        IManagedFrontend frontend,
        in RuntimeHelperLayoutHints hints,
        out IrUnresolvedReason reason,
        out string message
    )
    {
        switch (inst)
        {
            case IrLoad ld:
                reason = IrUnresolvedReason.UnresolvedMemoryAccess;
                message = $"Unresolved native {ld.Access.Width}-byte load (+0x{ld.Access.Offset:X}) at 0x{ld.Address:X}.";
                return true;

            case IrStore st:
                reason = IrUnresolvedReason.UnresolvedMemoryAccess;
                message = $"Unresolved native {st.Access.Width}-byte store (+0x{st.Access.Offset:X}) at 0x{st.Address:X}.";
                return true;

            case IrGlobalRead gr:
                reason = spGlobal == gr.Index ? IrUnresolvedReason.EscapedStackFrame : IrUnresolvedReason.UnresolvedGlobalAccess;
                message =
                    reason == IrUnresolvedReason.EscapedStackFrame
                        ? $"Shadow stack frame pointer global {gr.Index} escaped or could not be segregated at 0x{gr.Address:X}."
                        : $"Unresolved native global read #{gr.Index} at 0x{gr.Address:X}.";
                return true;

            case IrGlobalWrite gw:
                reason = spGlobal == gw.Index ? IrUnresolvedReason.EscapedStackFrame : IrUnresolvedReason.UnresolvedGlobalAccess;
                message =
                    reason == IrUnresolvedReason.EscapedStackFrame
                        ? $"Shadow stack frame pointer write #{gw.Index} remained after stack segregation at 0x{gw.Address:X}."
                        : $"Unresolved native global write #{gw.Index} at 0x{gw.Address:X}.";
                return true;

            case IrDirectCall call:
                if (call.Target.ManagedMethods.Length > 1)
                {
                    reason = IrUnresolvedReason.AmbiguousSharedGenericCall;
                    message =
                        $"Shared generic call at 0x{call.Address:X} has {call.Target.ManagedMethods.Length} candidate instantiations and could not be disambiguated via MethodInfo.";
                    return true;
                }
                reason = IrUnresolvedReason.UnresolvedNativeCall;
                var targetDesc =
                    frontend.TryIdentifyHelper(call.Target, hints, out var helper) ? $"runtime helper '{helper.Name}'"
                    : !string.IsNullOrEmpty(call.Target.ImportName) ? $"import '{call.Target.ImportModule}::{call.Target.ImportName}'"
                    : $"native function #{call.Target.Identity}";
                message = $"Unresolved call to {targetDesc} at 0x{call.Address:X}.";
                return true;

            case IrIndirectCall icall:
                reason = IrUnresolvedReason.UnresolvedIndirectCall;
                message = $"Unresolved indirect call through table #{icall.TableIndex} at 0x{icall.Address:X}.";
                return true;

            case IrFunctionAddress fnAddr:
                reason = IrUnresolvedReason.UnresolvedFunctionReference;
                message = $"Unresolved native function reference #{fnAddr.Target.Identity} at 0x{fnAddr.Address:X}.";
                return true;

            case IrStorage storage:
                reason = IrUnresolvedReason.UnresolvedStorageOperation;
                message = $"Unresolved bulk storage/table operation '{storage.Operation}' at 0x{storage.Address:X}.";
                return true;

            case IrLocalRead
            or IrLocalWrite:
                reason = IrUnresolvedReason.UnresolvedStorageOperation;
                message = $"Unlowered non-SSA local access at 0x{inst.Address:X}.";
                return true;

            default:
                reason = default;
                message = null;
                return false;
        }
    }

    private static HashSet<int> CollectUsedValueIds(IrMethodBody body)
    {
        var set = new HashSet<int>();
        IrSemantics.CollectUsedValueIds(body, set);
        return set;
    }
}
