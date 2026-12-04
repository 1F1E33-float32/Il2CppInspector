using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    internal static IrMethodBody RecoverSlicedSpans(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        MethodBase method,
        AbiMethodSignature signature = null
    )
    {
        if (layout.PointerSize != 4 || !body.Blocks.Any(static b => b.Instructions.Any(static i => i is IrStore { Access.Width: 8 })))
            return body;
        var definitions = GuardAndHelperRewriter.BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var uses = new DefUseIndex(body);
        var cfg = new ControlFlowGraph(body);
        var dominators = DominatorTree.Compute(cfg);
        foreach (var block in body.Blocks)
        foreach (var store in block.Instructions.OfType<IrStore>())
        {
            if (
                store.Access is not { MemoryIndex: 0, Offset: 0, Width: 8 }
                || GetType(types, store.Pointer) is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { } span }
                || !span.IsGenericType
                || span.Assembly != layout.SystemObjectType.Assembly
                || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
                || layout.GetValueStorageSize(span) != 8
                || !TryGetPackedWords(store.Value, definitions, constants, out var pointer, out var length)
            )
                continue;
            var address = AddressAnalysis.DecomposePointer(
                pointer,
                uses,
                isUnscaledIndex: (root, index) =>
                    GetType(types, root) is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" }
                    && GetType(types, index) is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.Int32" or "System.UInt32" }
            );
            if (
                address.Base is { } snapshotPointer
                && definitions.GetValueOrDefault(snapshotPointer.Id) is IrFieldLoad pointerLoad
                && pointerLoad.FieldChain.Length > 2
                && TrySnapshotNestedSpan(body, block, store, pointerLoad, span, layout, uses, cfg, dominators, out var snapshot)
            )
                return snapshot;
            if (
                address is not { Base: { } basePointer, Offset: 0 }
                || address.Index is not null && address.Scale != layout.GetArrayElementStride(span.GetGenericArguments()[0])
                || definitions.GetValueOrDefault(basePointer.Id)
                    is not IrFieldLoad { Instance: var source, FieldChain: [var pointerField, var valueField] }
                || pointerField.DeclaringType != span
                || pointerField.Name != "_pointer"
                || pointerField.FieldType is not { IsGenericType: true } reference
                || reference.Assembly != span.Assembly
                || reference.GetGenericTypeDefinition().FullName != "System.ByReference`1"
                || reference.GetGenericArguments()[0] != span.GetGenericArguments()[0]
                || valueField.DeclaringType != reference
                || valueField.Name != "_value"
                || valueField.FieldType.FullName != "System.IntPtr"
                || !layout.TryResolveInstanceFieldChain(span, true, 0, 4, null, out var pointerFields)
                || !pointerFields.SequenceEqual([pointerField, valueField])
                || !layout.TryResolveInstanceFieldChain(span, true, 4, 4, null, out var lengthFields)
                || lengthFields is not [{ Name: "_length", FieldType.FullName: "System.Int32" }]
                || GetType(types, source) is not { Kind: ManagedValueKind.Value or ManagedValueKind.ByRef, Type: var sourceType }
                || sourceType != span
                || !StableSnapshot(source)
            )
                continue;
            var prefix = address.Index is null;
            var start = address.Index ?? new IrValue(body.ValueCount + 1, IrType.Int32);
            var bounds = prefix ? 1 : 0;
            foreach (var guard in body.Blocks)
            {
                if (guard.Terminator is not IrConditionalBranch branch || !dominators.StrictlyDominates(guard.Id, block.Id))
                    continue;
                if (ProvesEdge(branch.WhenTrue, branch.WhenFalse, block.Id))
                    bounds |= BoundFacts(branch.Condition, true, 0);
                if (ProvesEdge(branch.WhenFalse, branch.WhenTrue, block.Id))
                    bounds |= BoundFacts(branch.Condition, false, 0);
            }
            if ((bounds & 1) == 0 || (bounds & 2) == 0 && !RemainingLength(length))
                continue;
            var slice = span.DeclaredMethods.FirstOrDefault(m =>
                m.Name == "Slice"
                && m.IsPublic
                && !m.IsStatic
                && m.RootDefinition != method.RootDefinition
                && m.ReturnType == span
                && m.DeclaredParameters is [{ ParameterType.FullName: "System.Int32" }, { ParameterType.FullName: "System.Int32" }]
            );
            if (slice is null)
                continue;
            // The pointer and length came from the same immutable span snapshot.
            // Recreate the slice as a value, keeping its GC-tracked reference and
            // the destination write at the original store position.
            var result = new IrValue(body.ValueCount, IrType.Aggregate);
            var instructions = block.Instructions.ToBuilder();
            var index = block.Instructions.IndexOf(store);
            instructions[index] = new IrManagedCall(store.Address, IrManagedCallKind.DirectInstance, slice, source, [start, length], result, false);
            instructions.Insert(index + 1, new IrIndirectStore(store.Address, store.Pointer, span, result));
            if (prefix)
                instructions.Insert(index, new IrConstant(store.Address, start, 0));
            return RecoveryFinalizer.SimplifyGraph(
                body with
                {
                    ValueCount = body.ValueCount + (prefix ? 2 : 1),
                    Blocks = body.Blocks.Replace(block, block with { Instructions = instructions.ToImmutable() }),
                }
            );

            bool OriginalLength(IrValue value) =>
                definitions.GetValueOrDefault(value.Id)
                    is IrFieldLoad
                    {
                        Instance: var receiver,
                        FieldChain: [{ Name: "_length", FieldType.FullName: "System.Int32", DeclaringType: var owner }]
                    }
                && receiver == source
                && owner == span;

            bool RemainingLength(IrValue value) =>
                prefix
                    ? OriginalLength(value)
                    : definitions.GetValueOrDefault(value.Id)
                        is IrNumeric { Operation: IrNumericOperation.Subtract, Inputs: [var original, var removed] }
                        && removed == start
                        && OriginalLength(original);

            int BoundFacts(IrValue condition, bool whenTrue, int depth)
            {
                if (depth > 4 || definitions.GetValueOrDefault(condition.Id) is not IrNumeric numeric)
                    return 0;
                if (numeric is { Operation: IrNumericOperation.EqualZero, Inputs: [var inner] })
                    return BoundFacts(inner, !whenTrue, depth + 1);
                if (numeric.Inputs is not [var left, var right])
                    return 0;
                if (numeric.Operation == IrNumericOperation.And && whenTrue || numeric.Operation == IrNumericOperation.Or && !whenTrue)
                    return BoundFacts(left, whenTrue, depth + 1) | BoundFacts(right, whenTrue, depth + 1);
                var ordered = numeric.Operation switch
                {
                    IrNumericOperation.LessOrEqualUnsigned => whenTrue,
                    IrNumericOperation.GreaterUnsigned => !whenTrue,
                    IrNumericOperation.GreaterOrEqualUnsigned => whenTrue,
                    IrNumericOperation.LessUnsigned => !whenTrue,
                    _ => false,
                };
                if (!ordered)
                    return 0;
                if (numeric.Operation is IrNumericOperation.GreaterOrEqualUnsigned or IrNumericOperation.LessUnsigned)
                    (left, right) = (right, left);
                return left == start && OriginalLength(right) ? 1
                    : left == length && RemainingLength(right) ? 2
                    : 0;
            }
        }
        return body;

        bool StableSnapshot(IrValue source) =>
            (
                GetType(types, source).Kind == ManagedValueKind.Value
                || body.Blocks[0].Parameters.IndexOf(source) is var parameter
                    && parameter >= 0
                    && signature is not null
                    && parameter < signature.Parameters.Length
                    && signature.Parameters[parameter] is { Role: AbiParameterRole.Parameter, ManagedType.IsByRef: false }
            )
            && uses.GetUses(source)
                .All(use =>
                    use.Kind == ValueUseKind.InstructionOperand
                    && cfg.GetBlock(use.BlockId).Instructions[use.InstructionIndex] switch
                    {
                        IrFieldLoad => true,
                        IrIndirectLoad load => load.ValueType == GetType(types, source).Type,
                        IrIndirectStore store => GetType(types, source).Kind == ManagedValueKind.Value
                            && store.Value == source
                            && store.AddressOperand != source,
                        IrFieldStore store => GetType(types, source).Kind == ManagedValueKind.Value
                            && store.Value == source
                            && store.Instance != source,
                        IrSlotStore store => GetType(types, source).Kind == ManagedValueKind.Value && store.Value == source,
                        _ => false,
                    }
                );

        bool ProvesEdge(IrEdge success, IrEdge failure, int target)
        {
            if (success.Target == failure.Target || !dominators.Dominates(success.Target, target) || success.Target == cfg.EntryBlock.Id)
                return false;
            if (cfg.GetIncomingEdges(success.Target) is [{ SourceBlockId: var only }])
                return only != success.Target;
            // ThrowHelper's call remains explicit in IR, although its C# contract
            // never returns. Accept only this exact corlib failure continuation.
            return cfg.GetBlock(failure.Target)
                    is {
                        Instructions: [IrManagedCall { DispatchKind: IrManagedCallKind.Static, Method: var throwing, Arguments.IsEmpty: true }],
                        Terminator: IrBranch { Edge: var continuation },
                    }
                && throwing.Assembly == layout.SystemObjectType.Assembly
                && throwing.DeclaringType.FullName == "System.ThrowHelper"
                && throwing.Name == "ThrowArgumentOutOfRangeException"
                && continuation.Target == success.Target
                && cfg.GetIncomingEdges(success.Target).Length == 2;
        }
    }

    private static bool TrySnapshotNestedSpan(
        IrMethodBody body,
        IrBlock destination,
        IrStore store,
        IrFieldLoad pointer,
        TypeInfo span,
        Il2CppRuntimeLayout layout,
        DefUseIndex uses,
        ControlFlowGraph cfg,
        DominatorTree dominators,
        out IrMethodBody rewritten
    )
    {
        rewritten = body;
        var prefix = pointer.FieldChain[..^2];
        if (prefix[^1].FieldType != span)
            return false;
        var pointerDefinition = uses.GetDefinition(pointer.Result);
        foreach (var candidateBlock in body.Blocks)
        {
            if (!dominators.Dominates(candidateBlock.Id, destination.Id) || !dominators.Dominates(candidateBlock.Id, pointerDefinition.BlockId))
                continue;
            for (var index = 0; index < candidateBlock.Instructions.Length; index++)
            {
                if (
                    candidateBlock.Instructions[index] is not IrFieldLoad length
                    || length.Instance != pointer.Instance
                    || length.FieldChain.Length != prefix.Length + 1
                    || !length.FieldChain[..^1].SequenceEqual(prefix)
                    || length.FieldChain[^1] is not { Name: "_length", FieldType.FullName: "System.Int32" }
                    || candidateBlock.Id == pointerDefinition.BlockId && index >= pointerDefinition.InstructionIndex
                )
                    continue;
                var ranges = new Dictionary<int, (int Start, int End)>();
                var pending = new Stack<(int Block, int End)>();
                pending.Push((destination.Id, destination.Instructions.IndexOf(store)));
                var valid = true;
                while (pending.TryPop(out var item))
                {
                    if (ranges.TryGetValue(item.Block, out var visited))
                    {
                        if (visited.End != item.End)
                            valid = false;
                        if (!valid)
                            break;
                        continue;
                    }
                    if (!dominators.Dominates(candidateBlock.Id, item.Block))
                    {
                        valid = false;
                        break;
                    }
                    var block = cfg.GetBlock(item.Block);
                    var start = block.Id == candidateBlock.Id ? index : 0;
                    if (start > item.End)
                    {
                        valid = false;
                        break;
                    }
                    ranges.Add(block.Id, (start, item.End));
                    foreach (var instruction in block.Instructions.AsSpan()[start..item.End])
                    {
                        // A snapshot can span reads and the validated bounds-failure
                        // helper, but any possible mutation invalidates both fields.
                        if (
                            IrSemantics.HasSideEffects(instruction)
                            && instruction is not IrLoad and not IrFieldLoad and not IrIndirectLoad and not IrSlotLoad
                            && !(
                                instruction is IrManagedCall { DispatchKind: IrManagedCallKind.Static, Arguments.IsEmpty: true, Method: var throwing }
                                && throwing.Assembly == layout.SystemObjectType.Assembly
                                && throwing.DeclaringType.FullName == "System.ThrowHelper"
                                && throwing.Name == "ThrowArgumentOutOfRangeException"
                            )
                        )
                        {
                            valid = false;
                            break;
                        }
                    }
                    if (!valid)
                        break;
                    if (block.Id != candidateBlock.Id)
                        foreach (var incoming in cfg.GetIncomingEdges(block.Id))
                            pending.Push((incoming.SourceBlockId, cfg.GetBlock(incoming.SourceBlockId).Instructions.Length));
                }
                if (!valid || !ranges.ContainsKey(pointerDefinition.BlockId))
                    continue;
                var saved = new IrValue(body.ValueCount, IrType.Aggregate);
                rewritten = body with
                {
                    ValueCount = body.ValueCount + 1,
                    Blocks =
                    [
                        .. body.Blocks.Select(block =>
                        {
                            if (!ranges.TryGetValue(block.Id, out var range))
                                return block;
                            var instructions = block.Instructions.ToBuilder();
                            for (var i = range.Start; i < range.End; i++)
                                if (
                                    instructions[i] is IrFieldLoad load
                                    && load.Instance == pointer.Instance
                                    && load.FieldChain.Length > prefix.Length
                                    && load.FieldChain[..prefix.Length].SequenceEqual(prefix)
                                )
                                    instructions[i] = load with { Instance = saved, FieldChain = load.FieldChain[prefix.Length..] };
                            if (block.Id == candidateBlock.Id)
                                instructions.Insert(index, new IrFieldLoad(length.Address, pointer.Instance, prefix, saved));
                            return block with { Instructions = instructions.ToImmutable() };
                        }),
                    ],
                };
                return true;
            }
        }
        return false;
    }

    internal static IrMethodBody RecoverMergedSpans(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        MethodBase method,
        ref ImmutableArray<ManagedLocalSlot> slots
    )
    {
        if (layout.PointerSize != 4)
            return body;
        var cfg = new ControlFlowGraph(body);
        var dominators = DominatorTree.Compute(cfg);
        var uses = new DefUseIndex(body);
        var defs = GuardAndHelperRewriter.BuildInstructionMap(body);
        foreach (var destination in body.Blocks)
        {
            foreach (var instruction in destination.Instructions)
            {
                if (
                    instruction is not IrStore { Access: { MemoryIndex: 0, Width: 8, Offset: 0 }, Value.Type: IrType.Int64 } store
                    || GetType(types, store.Pointer)
                        is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { IsGenericType: true } span }
                    || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
                )
                    continue;
                var joins = new HashSet<int>();
                FindJoins(store.Value, 0);
                if (joins.Count != 1)
                    continue;
                var join = cfg.GetBlock(joins.Single());
                if (!dominators.Dominates(join.Id, destination.Id))
                    continue;
                var incoming = cfg.GetIncomingEdges(join.Id);
                if (incoming.Length < 2 || join == body.Blocks[0] || uses.GetUses(store.Value).Length != 1)
                    continue;
                var constants = ManagedTypePropagation.BuildConstantMap(body);
                var next = body.ValueCount;
                var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
                var slot = slots.Length;
                var temp = new IrValue(next++, store.Pointer.Type);
                var blocks = body.Blocks.ToBuilder();
                var constructed = false;
                var complete = true;
                foreach (var edge in incoming)
                {
                    var index = cfg.GetBlockIndex(edge.SourceBlockId);
                    var source = blocks[index];
                    if (source.Id == join.Id || source.Terminator is not (IrBranch or IrConditionalBranch))
                    {
                        complete = false;
                        break;
                    }
                    var edgeDefinitions = new Dictionary<int, IrInstruction>(defs);
                    var packed = Specialize(store.Value, 0);
                    var isZero =
                        TryGetPackedWord(packed, 0, edgeDefinitions, constants, out var lowWord, 0)
                        && lowWord.Bits == 0
                        && TryGetPackedWord(packed, 1, edgeDefinitions, constants, out var highWord, 0)
                        && highWord.Bits == 0;
                    var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                    if (isZero)
                        instructions.Add(new IrInitValue(source.Terminator.Address, temp, span));
                    else if (
                        Available(packed)
                        && GetType(types, packed) is { Kind: ManagedValueKind.Value, Type: var incomingSpan }
                        && incomingSpan == span
                    )
                    {
                        instructions.Add(new IrIndirectStore(source.Terminator.Address, temp, span, packed));
                        constructed = true;
                    }
                    else if (
                        TryGetPackedWord(packed, 0, edgeDefinitions, constants, out var pointerWord, 0)
                        && pointerWord.Bits is null
                        && TryGetPackedWord(packed, 1, edgeDefinitions, constants, out var lengthWord, 0)
                        && Available(pointerWord.Source)
                        && (lengthWord.Bits is not null || Available(lengthWord.Source))
                        && TryCreateSpanFromWords(
                            source.Terminator.Address,
                            temp,
                            span,
                            pointerWord.Source,
                            lengthWord.Source,
                            types,
                            layout,
                            method,
                            uses,
                            ref next,
                            instructions,
                            lengthWord.Bits
                        )
                    )
                        constructed = true;
                    else
                    {
                        complete = false;
                        break;
                    }
                    // Split the edge so a default value is initialized only on the
                    // selected path, even when the predecessor has another successor.
                    var edgeId = nextBlock++;
                    blocks.Add(new(edgeId, [], instructions.ToImmutable(), new IrBranch(source.Terminator.Address, edge.Edge)));
                    IrEdge Redirect(IrEdge candidate) => ReferenceEquals(candidate, edge.Edge) ? new(edgeId, []) : candidate;
                    blocks[index] = source with
                    {
                        Terminator = source.Terminator switch
                        {
                            IrBranch branch => branch with { Edge = Redirect(branch.Edge) },
                            IrConditionalBranch branch => branch with
                            {
                                WhenTrue = Redirect(branch.WhenTrue),
                                WhenFalse = Redirect(branch.WhenFalse),
                            },
                            _ => source.Terminator,
                        },
                    };

                    IrValue Specialize(IrValue value, int depth)
                    {
                        var parameter = join.Parameters.IndexOf(value);
                        if (parameter >= 0)
                            return edge.Edge.Arguments[parameter];
                        if (depth > 8 || defs.GetValueOrDefault(value.Id) is not IrNumeric numeric || !IsPacking(numeric))
                            return value;
                        var inputs = numeric.Inputs.Select(v => Specialize(v, depth + 1)).ToImmutableArray();
                        var result = new IrValue(next++, value.Type);
                        edgeDefinitions[result.Id] = numeric with { Inputs = inputs, Result = result };
                        return result;
                    }

                    bool Available(IrValue value)
                    {
                        if (!uses.IsDefined(value))
                            return false;
                        return dominators.Dominates(uses.GetDefinition(value).BlockId, source.Id);
                    }
                }
                if (!complete || !constructed)
                    continue;
                // Capture the incoming byref and length as a GC-tracked value, but
                // perform the actual destination write after any effects at the join.
                var value = new IrValue(next++, IrType.Aggregate);
                var indexOfStore = destination.Instructions.IndexOf(store);
                var destinationIndex = cfg.GetBlockIndex(destination.Id);
                blocks[destinationIndex] = blocks[destinationIndex] with
                {
                    Instructions = destination
                        .Instructions.SetItem(indexOfStore, new IrSlotLoad(store.Address, slot, span, value))
                        .Insert(indexOfStore + 1, new IrIndirectStore(store.Address, store.Pointer, span, value)),
                };
                var entry = blocks[0];
                blocks[0] = entry with { Instructions = entry.Instructions.Insert(0, new IrSlotAddress(store.Address, slot, span, temp)) };
                slots = slots.Add(new(slot, -1, 8, span, true));
                return RecoveryFinalizer.SimplifyGraph(body with { Blocks = blocks.ToImmutable(), ValueCount = next });

                void FindJoins(IrValue value, int depth)
                {
                    if (depth > 8)
                        return;
                    var definition = uses.GetDefinition(value);
                    if (definition.Kind == ValueDefinitionKind.BlockParameter)
                        joins.Add(definition.BlockId);
                    else if (definition.Instruction is IrNumeric numeric && IsPacking(numeric))
                        foreach (var input in numeric.Inputs)
                            FindJoins(input, depth + 1);
                }
            }
        }
        return body;

        static bool IsPacking(IrNumeric numeric) =>
            numeric.Operation
                is IrNumericOperation.Or
                    or IrNumericOperation.And
                    or IrNumericOperation.ShiftLeft
                    or IrNumericOperation.ExtendUnsigned
                    or IrNumericOperation.ExtendSigned;
    }
}
