using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class GuardAndHelperRewriter
{
    private static bool CanEnterClassInitSlowPath(
        IrBlock guard,
        IrEdge slow,
        IrEdge fast,
        TypeInfo type,
        ControlFlowGraph cfg,
        DefUseIndex defs,
        ImmutableArray<ManagedValueType> types,
        Dictionary<int, ulong> constants,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout
    )
    {
        var aliases = new Dictionary<int, IrValue>();
        // LLVM can duplicate a pure expression on each side of the guard.
        // Compare their values at the shared continuation.
        var fastBlocks = new HashSet<int>();
        var fastReads = new List<int>();
        var matchedFastReads = new Dictionary<int, int>();
        while (fastBlocks.Count < 8 && fastBlocks.Add(fast.Target))
        {
            var fastBlock = cfg.GetBlock(fast.Target);
            if (
                fastBlock.Terminator is not IrBranch next
                || fastBlock.Instructions.Any(static i =>
                    i is not (IrFieldLoad or IrStaticFieldLoad or IrArrayLength or IrArrayLoad)
                    && (i is not (IrConstant or IrNumeric) || IrSemantics.MayTrap(i))
                )
            )
                break;
            for (var i = 0; i < fastBlock.Parameters.Length; i++)
                aliases[fastBlock.Parameters[i].Id] = Map(fast.Arguments[i]);
            fastReads.AddRange(
                fastBlock
                    .Instructions.Where(static i => i is IrFieldLoad or IrStaticFieldLoad or IrArrayLength or IrArrayLoad)
                    .SelectMany(static i => IrSemantics.GetResults(i))
                    .Select(static v => v.Id)
            );
            fast = next.Edge with { Arguments = [.. next.Edge.Arguments.Select(Map)] };
        }
        var seen = new HashSet<int>();
        var fieldReads = new HashSet<int>();
        var orderedReads = new List<int>();
        var verifiedReads = new HashSet<int>();
        var initialized = false;
        var edge = slow;
        DominatorTree dominators = null;
        while (seen.Count < 12 && seen.Add(edge.Target))
        {
            if (edge.Target == fast.Target)
                return initialized
                    && edge.Arguments.Length == fast.Arguments.Length
                    && edge.Arguments.Select(Map).Zip(fast.Arguments, Matches).All(static match => match)
                    && fieldReads.IsSubsetOf(verifiedReads)
                    && orderedReads.Where(matchedFastReads.ContainsKey).Select(id => matchedFastReads[id]).SequenceEqual(fastReads);
            var block = cfg.GetBlock(edge.Target);
            for (var i = 0; i < block.Parameters.Length; i++)
                aliases[block.Parameters[i].Id] = Map(edge.Arguments[i]);
            foreach (var instruction in block.Instructions)
            {
                switch (instruction)
                {
                    case IrConstant:
                        break;
                    case IrRuntimeClassInit init when Il2CppRuntimeLayout.TypesMatch(init.TargetType, type):
                        initialized = true;
                        break;
                    case IrDirectCall { Arguments: [var argument], Results.IsEmpty: true } call
                        when ExactClass(Map(argument))
                            && frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out var helper)
                            && helper.Kind == RuntimeHelperKind.RuntimeClassInit:
                        initialized = true;
                        break;
                    case IrLoad load when ExactClass(load.Result) || IsFinishedFlag(load.Result):
                        break;
                    case IrLoad load:
                        fieldReads.Add(load.Result.Id);
                        orderedReads.Add(load.Result.Id);
                        break;
                    case IrFieldLoad load:
                        fieldReads.Add(load.Result.Id);
                        orderedReads.Add(load.Result.Id);
                        break;
                    case IrStaticFieldLoad load:
                        fieldReads.Add(load.Result.Id);
                        orderedReads.Add(load.Result.Id);
                        initialized |= Il2CppRuntimeLayout.TypesMatch(load.FieldChain[0].DeclaringType, type);
                        break;
                    case IrArrayLength length:
                        fieldReads.Add(length.Result.Id);
                        orderedReads.Add(length.Result.Id);
                        break;
                    case IrArrayLoad load:
                        fieldReads.Add(load.Result.Id);
                        orderedReads.Add(load.Result.Id);
                        break;
                    case IrArrayElementAddress address:
                        fieldReads.Add(address.Result.Id);
                        break;
                    case IrNumeric numeric when !IrSemantics.MayTrap(numeric):
                        break;
                    default:
                        return false;
                }
            }
            if (block.Terminator is IrBranch branch)
                edge = branch.Edge;
            else if (block.Terminator is IrConditionalBranch branchIf && Truth(Map(branchIf.Condition)) is { } truth)
                edge = truth ? branchIf.WhenTrue : branchIf.WhenFalse;
            else
                return false;
        }
        return false;

        IrValue Map(IrValue value) => aliases.GetValueOrDefault(value.Id, value);
        bool ExactClass(IrValue value) =>
            types[value.Id] is { IsExactClassPointer: true, Type: { } target } && Il2CppRuntimeLayout.TypesMatch(target, type);
        bool IsFinishedFlag(IrValue value) =>
            defs.GetDefinition(value).Instruction is IrLoad { Pointer: var klass, Access: { MemoryIndex: 0, Width: 4 } } load
            && load.Access.Offset == layout.ClassCctorFinishedOffset
            && ExactClass(Map(klass));

        bool Matches(IrValue left, IrValue right)
        {
            if (MatchExpression(left, right, 0))
                return true;
            dominators ??= DominatorTree.Compute(cfg);
            for (var ancestor = dominators.GetImmediateDominator(guard.Id); ancestor is { } id; ancestor = dominators.GetImmediateDominator(id))
            {
                if (
                    cfg.GetBlock(id).Terminator is not IrConditionalBranch branch
                    || defs.GetDefinition(branch.Condition).Instruction
                        is not IrNumeric { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var a, var b] } comparison
                )
                    continue;
                var equalEdge = comparison.Operation == IrNumericOperation.Equal ? branch.WhenTrue : branch.WhenFalse;
                if (
                    cfg.GetIncomingEdges(equalEdge.Target) is not [{ SourceBlockId: var source }]
                    || source != id
                    || !dominators.Dominates(equalEdge.Target, guard.Id)
                )
                    continue;
                if (right == a && MatchExpression(left, b, 0) || right == b && MatchExpression(left, a, 0))
                    return true;
            }
            return false;
        }

        bool MatchExpression(IrValue left, IrValue right, int depth)
        {
            left = Map(left);
            if (depth > 12)
                return false;
            if (
                left == right
                || ExactClass(left) && ExactClass(right)
                || left.Type == right.Type
                    && constants.TryGetValue(left.Id, out var leftBits)
                    && constants.TryGetValue(right.Id, out var rightBits)
                    && leftBits == rightBits
            )
                return true;
            var leftInstruction = defs.GetDefinition(left).Instruction;
            var rightDefinition = defs.GetDefinition(right);
            var rightInstruction = rightDefinition.Instruction;
            bool Operand(IrValue a, IrValue b) => MatchExpression(a, b, depth + 1);
            if (
                leftInstruction is IrArrayElementAddress leftElement
                && rightInstruction is IrArrayElementAddress rightElement
                && leftElement.ElementType == rightElement.ElementType
                && Operand(leftElement.Array, rightElement.Array)
                && Operand(leftElement.Index, rightElement.Index)
            )
            {
                verifiedReads.Add(left.Id);
                aliases[left.Id] = right;
                return true;
            }
            var sameRead = (leftInstruction, rightInstruction) switch
            {
                (IrFieldLoad a, IrFieldLoad b) => a.FieldChain.SequenceEqual(b.FieldChain) && Operand(a.Instance, b.Instance),
                (IrStaticFieldLoad a, IrStaticFieldLoad b) => a.FieldChain.SequenceEqual(b.FieldChain),
                (IrArrayLoad a, IrArrayLoad b) => a.ElementType == b.ElementType && Operand(a.Array, b.Array) && Operand(a.Index, b.Index),
                (IrArrayLength a, IrArrayLength b) => Operand(a.Array, b.Array),
                (IrLoad a, IrLoad b) => a.Access == b.Access && Operand(a.Pointer, b.Pointer),
                _ => false,
            };
            if (sameRead && (fastReads.Contains(right.Id) || MemoryUnchangedSince(rightDefinition, guard.Id, [])))
            {
                verifiedReads.Add(left.Id);
                if (fastReads.Contains(right.Id))
                    matchedFastReads[left.Id] = right.Id;
                aliases[left.Id] = right;
                return true;
            }
            if (
                leftInstruction is IrNumeric aNumeric
                && rightInstruction is IrNumeric bNumeric
                && aNumeric.Operation == bNumeric.Operation
                && aNumeric.Inputs.Length == bNumeric.Inputs.Length
                && aNumeric.Inputs.Zip(bNumeric.Inputs, Operand).All(static equal => equal)
            )
                return true;
            var matches = leftInstruction switch
            {
                IrFieldLoad load => CurrentFieldValue(guard.Id, right, Map(load.Instance), load.FieldChain, []),
                IrStaticFieldLoad load => CurrentFieldValue(guard.Id, right, null, load.FieldChain, []),
                IrArrayLength length => IsArrayLengthValue(right, Map(length.Array), []),
                _ => false,
            };
            if (!matches)
                return false;
            verifiedReads.Add(left.Id);
            return true;
        }

        bool MemoryUnchangedSince(ValueDefinition definition, int blockId, HashSet<int> visited)
        {
            if (visited.Count > 32 || !visited.Add(blockId))
                return false;
            var block = cfg.GetBlock(blockId);
            for (var i = block.Instructions.Length - 1; i >= 0; i--)
            {
                if (blockId == definition.BlockId && i == definition.InstructionIndex)
                    return true;
                if (IrSemantics.HasSideEffects(block.Instructions[i]) && !DisjointWrite(block.Instructions[i], definition.Instruction))
                    return false;
            }
            var incoming = cfg.GetIncomingEdges(blockId);
            return !incoming.IsEmpty && incoming.All(edge => MemoryUnchangedSince(definition, edge.SourceBlockId, new(visited)));
        }

        bool IsArrayLengthValue(IrValue value, IrValue array, HashSet<int> visited)
        {
            var definition = defs.GetDefinition(value);
            if (definition.Instruction is IrArrayLength length)
                return length.Array == array;
            if (definition.Kind != ValueDefinitionKind.BlockParameter || visited.Count > 32)
                return false;
            if (!visited.Add(value.Id))
                return true;
            var block = cfg.GetBlock(definition.BlockId);
            var parameter = block.Parameters.IndexOf(value);
            return cfg.GetIncomingEdges(block.Id).All(edge => IsArrayLengthValue(edge.Edge.Arguments[parameter], array, visited));
        }

        bool CurrentFieldValue(int blockId, IrValue expected, IrValue? instance, ImmutableArray<FieldInfo> chain, HashSet<int> visited)
        {
            if (visited.Count > 24 || !visited.Add(blockId))
                return false;
            var block = cfg.GetBlock(blockId);
            for (var i = block.Instructions.Length - 1; i >= 0; i--)
            {
                var instruction = block.Instructions[i];
                if (
                    instruction is IrFieldLoad load
                    && instance is { } loadReceiver
                    && Matches(loadReceiver, load.Instance)
                    && load.FieldChain.SequenceEqual(chain)
                )
                    return load.Result == expected;
                if (
                    instruction is IrFieldStore store
                    && instance is { } storeReceiver
                    && Matches(storeReceiver, store.Instance)
                    && store.FieldChain.SequenceEqual(chain)
                )
                    return store.Value == expected;
                if (instance is null && instruction is IrStaticFieldLoad staticLoad && staticLoad.FieldChain.SequenceEqual(chain))
                    return staticLoad.Result == expected;
                if (instance is null && instruction is IrStaticFieldStore staticStore && staticStore.FieldChain.SequenceEqual(chain))
                    return staticStore.Value == expected;
                IrInstruction read = instance is { } receiver
                    ? new IrFieldLoad(0, receiver, chain, expected)
                    : new IrStaticFieldLoad(0, chain, expected);
                if (IrSemantics.HasSideEffects(instruction) && !DisjointWrite(instruction, read))
                    return false;
            }
            var incoming = cfg.GetIncomingEdges(blockId);
            if (incoming.IsEmpty)
                return false;
            var parameter = block.Parameters.IndexOf(expected);
            var instanceParameter = instance is { } instanceValue ? block.Parameters.IndexOf(instanceValue) : -1;
            foreach (var predecessor in incoming)
            {
                var value = parameter < 0 ? expected : predecessor.Edge.Arguments[parameter];
                var receiver = instanceParameter < 0 ? instance : predecessor.Edge.Arguments[instanceParameter];
                if (!CurrentFieldValue(predecessor.SourceBlockId, value, receiver, chain, new(visited)))
                    return false;
            }
            return true;
        }

        bool DisjointWrite(IrInstruction write, IrInstruction read)
        {
            if (write is IrFieldStore fieldStore && read is IrFieldLoad fieldLoad)
            {
                if (Matches(fieldLoad.Instance, fieldStore.Instance))
                    return DisjointChains(fieldStore.FieldChain, fieldLoad.FieldChain);
                if (
                    defs.GetDefinition(Map(fieldLoad.Instance)).Instruction is IrArrayElementAddress left
                    && defs.GetDefinition(fieldStore.Instance).Instruction is IrArrayElementAddress right
                    && Matches(left.Array, right.Array)
                    && constants.TryGetValue(Map(left.Index).Id, out var a)
                    && constants.TryGetValue(right.Index.Id, out var b)
                )
                    return a != b;
            }
            if (write is IrStaticFieldStore staticStore && read is IrStaticFieldLoad staticLoad)
                return DisjointChains(staticStore.FieldChain, staticLoad.FieldChain);
            if (read is not IrStaticFieldLoad)
                return false;
            if (write is IrArrayStore)
                return true;
            if (write is not IrFieldStore store)
                return false;
            var root = store.Instance;
            while (defs.GetDefinition(root).Instruction is IrFieldAddress address)
                root = address.Instance;
            return defs.GetDefinition(root).Instruction is IrArrayElementAddress
                || types[root.Id] is { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: false };
        }

        static bool DisjointChains(ImmutableArray<FieldInfo> left, ImmutableArray<FieldInfo> right)
        {
            for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                if (left[i] == right[i])
                    continue;
                return left[i].DeclaringType == right[i].DeclaringType && !Il2CppRuntimeLayout.IsExplicitLayout(left[i].DeclaringType);
            }
            return false;
        }

        bool? Truth(IrValue value)
        {
            if (constants.TryGetValue(value.Id, out var bits))
                return bits != 0;
            // Only the original fast path assumes cctor_finished is true. The
            // actual slow path and every reload after its helper remain intact.
            if (IsFinishedFlag(value))
                return true;
            dominators ??= DominatorTree.Compute(cfg);
            for (int? ancestor = guard.Id; ancestor is { } id; ancestor = dominators.GetImmediateDominator(id))
            {
                if (cfg.GetBlock(id).Terminator is not IrConditionalBranch branch || id == guard.Id || !Matches(value, branch.Condition))
                    continue;
                bool Dominates(IrEdge candidate) =>
                    cfg.GetIncomingEdges(candidate.Target) is [{ SourceBlockId: var source }]
                    && source == id
                    && dominators.Dominates(candidate.Target, guard.Id);
                if (Dominates(branch.WhenTrue))
                    return true;
                if (Dominates(branch.WhenFalse))
                    return false;
            }
            return null;
        }
    }
}
