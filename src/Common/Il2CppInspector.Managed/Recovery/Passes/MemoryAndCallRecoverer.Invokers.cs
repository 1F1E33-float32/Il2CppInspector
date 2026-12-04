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
    private static bool TryRecoverInvokerCall(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        Dictionary<int, IrInstruction> definitions,
        DefUseIndex uses,
        Dictionary<int, ulong> constants,
        out IrMethodBody rewritten
    )
    {
        rewritten = body;
        foreach (var block in body.Blocks)
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                if (
                    block.Instructions[index]
                        is not IrIndirectCall
                        {
                            TableIndex: 0,
                            Arguments: [var code, var context, var receiver, var arguments, var returnAddress],
                            Results.IsEmpty: true
                        } call
                    || call.Signature.Parameters.Length != 5
                    || !call.Signature.Results.IsEmpty
                    || call.Arguments.Any(v => v.Type != (layout.PointerSize == 4 ? IrType.Int32 : IrType.Int64))
                    || GetType(types, call.Slot) is not { Kind: ManagedValueKind.MethodInvokerPointer, Method: { } method }
                    || GetType(types, code) is not { Kind: ManagedValueKind.MethodCodePointer, Method: var codeMethod }
                    || codeMethod != method
                    || GetType(types, context) is not { Kind: ManagedValueKind.MethodPointer, Method: var contextMethod }
                    || contextMethod != method
                    || !ContextLoad(call.Slot, context, layout.MethodInvokerOffset)
                    || !(ContextLoad(code, context, layout.MethodCodeOffset) || ContextLoad(code, context, layout.MethodVirtualCodeOffset))
                    || !TryDispatch(method, context, receiver, out var dispatch)
                    || !FindArguments(block, index, arguments, method.DeclaredParameters.Count, out var packedArguments)
                )
                    continue;
                var next = body.ValueCount;
                var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                var managedArguments = ImmutableArray.CreateBuilder<IrValue>();
                var removedLoads = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
                var replacements = new Dictionary<int, IrValue>();
                var valid = true;
                for (var parameter = 0; parameter < method.DeclaredParameters.Count; parameter++)
                {
                    var type = method.DeclaredParameters[parameter].ParameterType;
                    var packed = packedArguments[parameter];
                    if (type.IsGenericParameter && TryGenericStorage(packed, type, block, index, out var storage, out var referenceLoad))
                    {
                        removedLoads.Add(referenceLoad);
                        replacements[IrSemantics.GetResults(referenceLoad)[0].Id] = storage;
                        packed = storage;
                    }
                    var actual = GetType(types, packed);
                    if (type.IsByRef)
                    {
                        if (!IsStorage(packed, type.ElementType))
                        {
                            valid = false;
                            break;
                        }
                        managedArguments.Add(
                            MaterializeByRefOperand(call.Address, packed, type.ElementType, uses, layout, types, ref next, instructions)
                        );
                    }
                    else if (
                        type.IsValueType
                        || type.IsGenericParameter && actual.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                    )
                    {
                        if (!IsStorage(packed, type))
                        {
                            valid = false;
                            break;
                        }
                        var pointer = MaterializeByRefOperand(call.Address, packed, type, uses, layout, types, ref next, instructions);
                        var value = new IrValue(next++, GuardAndHelperRewriter.ValueLoadIrType(type, layout.PointerSize));
                        instructions.Add(new IrIndirectLoad(call.Address, pointer, type, value));
                        managedArguments.Add(value);
                    }
                    else if (
                        type.IsPointer
                            && (
                                actual is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
                                || actual.Kind is ManagedValueKind.ByRef or ManagedValueKind.ZeroConstant
                            )
                        || actual.Kind == ManagedValueKind.ZeroConstant && !type.IsGenericParameter
                        || actual is { Kind: ManagedValueKind.ObjectReference or ManagedValueKind.Null or ManagedValueKind.Value, Type: { } source }
                            && (Il2CppRuntimeLayout.TypesMatch(source, type) || ManagedValueType.IsAssignableToClassOrInterface(source, type))
                    )
                        managedArguments.Add(CoerceManagedOperand(call.Address, packed, type, definitions, constants, types, ref next, instructions));
                    else
                    {
                        valid = false;
                        break;
                    }
                }
                if (!valid)
                    continue;
                IrValue? instance = null;
                if (!method.IsStatic)
                {
                    if (method.DeclaringType.IsValueType)
                    {
                        if (!IsStorage(receiver, method.DeclaringType))
                            continue;
                        instance = MaterializeByRefOperand(call.Address, receiver, method.DeclaringType, uses, layout, types, ref next, instructions);
                    }
                    else if (
                        GetType(types, receiver) is { Kind: ManagedValueKind.ObjectReference or ManagedValueKind.Null, Type: { } receiverType }
                        && ManagedValueType.IsAssignableToClassOrInterface(receiverType, method.DeclaringType)
                    )
                        instance = receiver;
                    else
                        continue;
                }
                var returnType = method is MethodInfo info ? info.ReturnType : layout.SystemVoidType;
                IrValue? result = null;
                if (returnType != layout.SystemVoidType)
                {
                    if (!IsStorage(returnAddress, returnType))
                        continue;
                    result = new(next++, GuardAndHelperRewriter.ValueLoadIrType(returnType, layout.PointerSize));
                }
                // InvokerWriter passes references directly but dereferences scalar
                // and struct argument cells. Capture those values at the call site,
                // then perform the invoker's separate return-buffer write.
                instructions.Add(new IrManagedCall(call.Address, dispatch, method, instance, managedArguments.ToImmutable(), result, false));
                if (result is { } returned)
                {
                    var destination = MaterializeByRefOperand(call.Address, returnAddress, returnType, uses, layout, types, ref next, instructions);
                    instructions.Add(new IrIndirectStore(call.Address, destination, returnType, returned));
                }
                var blocks = body.Blocks.Replace(
                    block,
                    block with
                    {
                        Instructions = block.Instructions.RemoveAt(index).InsertRange(index, instructions),
                    }
                );
                IrValue Map(IrValue value) => replacements.GetValueOrDefault(value.Id, value);
                rewritten = body with
                {
                    ValueCount = next,
                    Blocks =
                    [
                        .. blocks.Select(b =>
                            b with
                            {
                                Instructions =
                                [
                                    .. b.Instructions.Where(i => !removedLoads.Contains(i)).Select(i => IrSemantics.RewriteOperands(i, Map)),
                                ],
                                Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                            }
                        ),
                    ],
                };
                return true;
            }
        return false;

        bool TryGenericStorage(IrValue value, TypeInfo type, IrBlock callBlock, int callIndex, out IrValue storage, out IrInstruction referenceLoad)
        {
            storage = default;
            referenceLoad = null;
            var definition = uses.GetDefinition(value);
            if (definition.Kind != ValueDefinitionKind.BlockParameter)
                return false;
            var cfg = new ControlFlowGraph(body);
            var join = cfg.GetBlock(definition.BlockId);
            var incoming = cfg.GetIncomingEdges(join.Id);
            if (incoming.Length != 2)
                return false;
            var parameter = join.Parameters.IndexOf(value);
            for (var candidate = 0; candidate < 2; candidate++)
            {
                var valueEdge = incoming[candidate];
                var referenceEdge = incoming[1 - candidate];
                var address = valueEdge.Edge.Arguments[parameter];
                if (GetType(types, address) is not { Kind: ManagedValueKind.StackSlotAddress, Type: var element, Index: var slot } || element != type)
                    continue;
                var reference = referenceEdge.Edge.Arguments[parameter];
                var referenceBlock = cfg.GetBlock(referenceEdge.SourceBlockId);
                if (
                    !referenceBlock.Parameters.IsEmpty
                    || referenceBlock.Instructions is not [var load]
                    || referenceBlock.Terminator is not IrBranch
                    || uses.GetUses(reference) is not [{ Kind: ValueUseKind.EdgeArgument, BlockId: var referenceUse }]
                    || referenceUse != referenceBlock.Id
                    || !valueEdge
                        .Edge.Arguments.Where((_, i) => i != parameter)
                        .SequenceEqual(referenceEdge.Edge.Arguments.Where((_, i) => i != parameter))
                )
                    continue;
                var matched = load switch
                {
                    IrSlotLoad read => read.SlotIndex == slot && read.SlotType == type && read.Result == reference,
                    IrIndirectLoad read => read.AddressOperand == address && read.ValueType == type && read.Result == reference,
                    IrLoad read => read.Pointer == address
                        && read.Access is { MemoryIndex: 0, Offset: 0 }
                        && read.Access.Width == layout.PointerSize
                        && read.Result == reference,
                    _ => false,
                };
                if (
                    !matched
                    || cfg.GetIncomingEdges(referenceBlock.Id) is not [{ SourceBlockId: var predecessor }]
                    || predecessor != valueEdge.SourceBlockId
                    || cfg.GetBlock(predecessor).Terminator is not IrConditionalBranch branch
                    || !GuardAndHelperRewriter.TryMatchClassValueTypeTest(
                        branch.Condition,
                        definitions,
                        constants,
                        uses,
                        layout,
                        types,
                        out var testedType,
                        out var whenTrue
                    )
                    || testedType != type
                )
                    continue;
                var valuePath = whenTrue ? branch.WhenTrue : branch.WhenFalse;
                var referencePath = whenTrue ? branch.WhenFalse : branch.WhenTrue;
                if (valuePath.Target != join.Id || referencePath.Target != referenceBlock.Id)
                    continue;
                var visited = new HashSet<int>();
                var pending = new HashSet<int>();
                if (!StablePath(callBlock.Id, callIndex))
                    continue;
                // VariableSizedAnyForArgPassing loads references but passes value
                // addresses. Each argument can have its own diamond before the
                // invocation; every intervening path must preserve its snapshot.
                storage = address;
                referenceLoad = load;
                return true;

                bool StablePath(int blockId, int end)
                {
                    if (visited.Contains(blockId))
                        return true;
                    if (!pending.Add(blockId))
                        return false;
                    var current = cfg.GetBlock(blockId);
                    foreach (var instruction in current.Instructions.AsSpan()[..end])
                    {
                        if (instruction is IrStore store)
                        {
                            var target = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, uses);
                            if (
                                target.Base is not { } root
                                || definitions.GetValueOrDefault(root.Id) is not IrGlobalRead { Index: var global }
                                || global != frontend.StackPointerGlobalIndex
                            )
                                return false;
                        }
                        else if (instruction is IrSlotStore write && write.SlotIndex != slot)
                            continue;
                        else if (IrSemantics.HasSideEffects(instruction) && instruction is not IrLoad and not IrGlobalWrite)
                            return false;
                    }
                    if (blockId != join.Id)
                    {
                        var predecessors = cfg.GetPredecessorIds(blockId);
                        if (predecessors.IsEmpty || predecessors.Any(id => !StablePath(id, cfg.GetBlock(id).Instructions.Length)))
                            return false;
                    }
                    pending.Remove(blockId);
                    visited.Add(blockId);
                    return true;
                }
            }
            return false;
        }

        bool ContextLoad(IrValue value, IrValue context, int offset)
        {
            if (
                offset < 0
                || definitions.GetValueOrDefault(value.Id) is not IrLoad { Access.MemoryIndex: 0 } load
                || load.Access.Width != layout.PointerSize
            )
                return false;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, uses);
            return address.Base == context && address.Index is null && address.Offset == offset;
        }

        bool TryDispatch(MethodBase method, IrValue context, IrValue receiver, out IrManagedCallKind dispatch)
        {
            dispatch = method.IsStatic ? IrManagedCallKind.Static : IrManagedCallKind.DirectInstance;
            if (Il2CppRuntimeLayout.TryResolveDelegateInvoke(method.DeclaringType, out var invoke) && invoke.RootDefinition == method.RootDefinition)
            {
                dispatch = IrManagedCallKind.DelegateInvoke;
                return true;
            }
            if (!method.IsVirtual || !method.DeclaringType.IsInterface && (method.IsFinal || method.DeclaringType.IsSealed))
                return true;
            if (definitions.GetValueOrDefault(context.Id) is not IrLoad { Access.MemoryIndex: 0 } load)
                return false;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, uses);
            if (address is not { Base: { } root, Index: null })
                return false;
            var origin = GetType(types, root);
            if (
                origin.Kind == ManagedValueKind.InterfaceInvokeDataPointer
                && address.Offset == layout.PointerSize
                && definitions.GetValueOrDefault(root.Id) is IrDirectCall { Arguments: [var instance, _, _] } lookup
                && instance == receiver
                && frontend.TryIdentifyHelper(lookup.Target, layout.HelperHints, out var helper)
                && helper.Kind == RuntimeHelperKind.InterfaceLookup
            )
            {
                dispatch = IrManagedCallKind.Interface;
                return method.DeclaringType.IsInterface;
            }
            if (
                origin is not { Kind: ManagedValueKind.ClassPointer, Type: { } owner }
                || address.Offset is < 0 or > int.MaxValue
                || !layout.TryResolveVirtualSlot(owner, (int)address.Offset, out _, out var isMethodInfo, out var target)
                || !isMethodInfo
                || target != method
            )
                return false;
            if (origin.IsExactClassPointer)
                return true;
            if (
                definitions.GetValueOrDefault(root.Id) is not IrLoad { Access: { MemoryIndex: 0, Offset: 0 }, Pointer: var instanceObject }
                || instanceObject != receiver
            )
                return false;
            dispatch = IrManagedCallKind.Virtual;
            return true;
        }

        bool IsStorage(IrValue value, TypeInfo type)
        {
            if (GetType(types, value) is { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: var element })
                return Il2CppRuntimeLayout.TypesMatch(element, type);
            var address = AddressAnalysis.DecomposePointer(value, uses);
            return address is { Base: { } root, Index: null, Offset: < 0 }
                && definitions.GetValueOrDefault(root.Id) is IrGlobalRead { Index: var global }
                && global == frontend.StackPointerGlobalIndex;
        }

        bool FindArguments(IrBlock block, int callIndex, IrValue pointer, int count, out IrValue[] values)
        {
            values = new IrValue[count];
            if (count == 0)
                return true;
            var address = AddressAnalysis.DecomposePointer(pointer, uses);
            if (
                address is not { Base: { } root, Index: null, Offset: < 0 }
                || definitions.GetValueOrDefault(root.Id) is not IrGlobalRead { Index: var global }
                || global != frontend.StackPointerGlobalIndex
            )
                return false;
            ControlFlowGraph cfg = null;
            for (var parameter = 0; parameter < count; parameter++)
            {
                var cache = new Dictionary<(int Block, int End), IrValue?>();
                var pending = new HashSet<int>();
                if (FindCell(block.Id, callIndex) is not { } value)
                    return false;
                values[parameter] = value;

                IrValue? FindCell(int blockId, int end)
                {
                    if (cache.TryGetValue((blockId, end), out var cached))
                        return cached;
                    if (!pending.Add(blockId))
                        return null;
                    var current = blockId == block.Id ? block : cfg.GetBlock(blockId);
                    for (var index = end - 1; index >= 0; index--)
                    {
                        var instruction = current.Instructions[index];
                        if (instruction is IrStore store)
                        {
                            var at = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, uses);
                            if (store.Access.MemoryIndex != 0 || at.Base != root || at.Index is not null)
                                return null;
                            var offset = at.Offset - address.Offset - parameter * layout.PointerSize;
                            if (offset >= layout.PointerSize || offset + store.Access.Width <= 0)
                                continue;
                            if (offset != 0 || store.Access.Width != layout.PointerSize)
                                return null;
                            pending.Remove(blockId);
                            return cache[(blockId, end)] = store.Value;
                        }
                        if (IrSemantics.HasSideEffects(instruction) && instruction is not IrLoad and not IrGlobalWrite)
                            return null;
                    }
                    cfg ??= new ControlFlowGraph(body);
                    IrValue? reaching = null;
                    foreach (var predecessor in cfg.GetPredecessorIds(blockId))
                    {
                        var incoming = FindCell(predecessor, cfg.GetBlock(predecessor).Instructions.Length);
                        if (incoming is null || reaching is not null && reaching != incoming)
                            return null;
                        reaching = incoming;
                    }
                    pending.Remove(blockId);
                    // Only a single SSA value stored on every incoming path can
                    // replace the native vector cell at this invocation.
                    return cache[(blockId, end)] = reaching;
                }
            }
            return true;
        }
    }
}
