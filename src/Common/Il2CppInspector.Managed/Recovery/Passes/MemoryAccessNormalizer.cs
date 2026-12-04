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

/// <summary>Exposes conditional native addresses without speculating memory accesses across control flow.</summary>
internal static class MemoryAccessNormalizer
{
    internal static IrMethodBody NormalizeAlignedArrayAddresses(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
    {
        var definitions = new DefUseIndex(body);
        KnownBitsAnalysis knownBits = null;
        var next = body.ValueCount;
        var changed = false;
        var blocks = body.Blocks.ToBuilder();
        for (var b = 0; b < blocks.Count; b++)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in blocks[b].Instructions)
            {
                if (instruction is not IrNumeric { Operation: IrNumericOperation.Add } add)
                {
                    instructions.Add(instruction);
                    continue;
                }
                var expression = AddressAnalysis.DecomposePointer(
                    add.Result,
                    definitions,
                    isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, types.AsSpan())
                );
                if (
                    expression is not { Base: { } receiver, Index: { } indexValue }
                    || types[receiver.Id] is not { Kind: ManagedValueKind.ObjectReference, Type.IsArray: true } arrayType
                    || arrayType.Type.GetArrayRank() != 1
                )
                {
                    instructions.Add(instruction);
                    continue;
                }
                if (
                    expression.Offset == layout.ArrayHeaderSize
                    && expression.Scale == 1
                    && definitions.GetDefinition(indexValue).Instruction
                        is IrNumeric { Operation: IrNumericOperation.Multiply, Inputs: [var left, var right] }
                    && (IsRuntimeStride(left, receiver) || IsRuntimeStride(right, receiver))
                )
                {
                    var runtimeIndex = IsRuntimeStride(left, receiver) ? right : left;
                    instructions.Add(new IrArrayElementAddress(add.Address, receiver, runtimeIndex, arrayType.Type.ElementType, add.Result));
                    changed = true;
                    continue;
                }
                var stride = layout.GetArrayElementStride(arrayType.Type.ElementType);
                if (
                    stride <= 1
                    || (stride & (stride - 1)) != 0
                    || expression.Scale <= 0
                    || expression.Scale >= stride
                    || stride % expression.Scale != 0
                )
                {
                    instructions.Add(instruction);
                    continue;
                }
                var ratio = stride / expression.Scale;
                knownBits ??= KnownBitsAnalysis.Analyze(new ControlFlowGraph(body));
                if ((knownBits.GetKnownBits(indexValue).KnownZero & (uint)(ratio - 1)) != (uint)(ratio - 1))
                {
                    instructions.Add(instruction);
                    continue;
                }
                // LLVM can fold (index / wordBits) * wordBytes into a right shift
                // and an AND. Proven zero low bits permit exact unsigned division
                // of the byte index, exposing the element stride again.
                var shift = new IrValue(next++, indexValue.Type);
                var index = new IrValue(next++, indexValue.Type);
                var factor = new IrValue(next++, indexValue.Type);
                var scaled = new IrValue(next++, indexValue.Type);
                instructions.Add(new IrConstant(add.Address, shift, (ulong)System.Numerics.BitOperations.Log2((uint)ratio)));
                instructions.Add(new IrNumeric(add.Address, IrNumericOperation.ShiftRightUnsigned, [indexValue, shift], index));
                instructions.Add(new IrConstant(add.Address, factor, (ulong)stride));
                instructions.Add(new IrNumeric(add.Address, IrNumericOperation.Multiply, [index, factor], scaled));
                var result = expression.Offset == 0 ? add.Result : new IrValue(next++, add.Result.Type);
                instructions.Add(new IrNumeric(add.Address, IrNumericOperation.Add, [receiver, scaled], result));
                if (expression.Offset != 0)
                {
                    var offset = new IrValue(next++, add.Result.Type);
                    instructions.Add(new IrConstant(add.Address, offset, IrSemantics.MaskBits(unchecked((ulong)expression.Offset), offset.Type)));
                    instructions.Add(new IrNumeric(add.Address, IrNumericOperation.Add, [result, offset], add.Result));
                }
                changed = true;
            }
            blocks[b] = blocks[b] with { Instructions = instructions.ToImmutable() };
        }
        return changed ? body with { Blocks = blocks.ToImmutable(), ValueCount = next } : body;

        bool IsRuntimeStride(IrValue value, IrValue array) =>
            definitions.GetDefinition(value).Instruction is IrLoad { Access: { MemoryIndex: 0, Width: 4, Offset: var offset }, Pointer: var klass }
            && offset == layout.HelperHints.ClassElementSizeOffset
            && definitions.GetDefinition(klass).Instruction is IrLoad { Access: { MemoryIndex: 0, Offset: 0, Width: var width }, Pointer: var owner }
            && width == layout.PointerSize
            && owner == array;
    }

    internal static void ProjectInteger(
        IrLoad load,
        IrValue value,
        int byteOffset,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (byteOffset != 0)
        {
            var shift = new IrValue(nextId++, value.Type);
            var shifted = new IrValue(nextId++, value.Type);
            instructions.Add(new IrConstant(load.Address, shift, (ulong)byteOffset * 8));
            instructions.Add(new IrNumeric(load.Address, IrNumericOperation.ShiftRightUnsigned, [value, shift], shifted));
            value = shifted;
        }
        if (value.Type == IrType.Int64 && load.Result.Type == IrType.Int32)
        {
            var wrapped = load.Access.Width == 4 ? load.Result : new IrValue(nextId++, IrType.Int32);
            instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Wrap, [value], wrapped));
            if (wrapped == load.Result)
                return;
            value = wrapped;
        }
        if (load.Access.Width * 8 == IrSemantics.GetBitWidth(value.Type))
        {
            instructions.Add(
                new IrNumeric(
                    load.Address,
                    load.Access.SignExtend ? IrNumericOperation.ExtendSigned : IrNumericOperation.ExtendUnsigned,
                    [value],
                    load.Result
                )
            );
            return;
        }
        var projected = value.Type == load.Result.Type ? load.Result : new IrValue(nextId++, value.Type);
        if (load.Access.SignExtend)
        {
            var operation = load.Access.Width switch
            {
                1 => IrNumericOperation.SignExtend8,
                2 => IrNumericOperation.SignExtend16,
                _ => IrNumericOperation.SignExtend32,
            };
            instructions.Add(new IrNumeric(load.Address, operation, [value], projected));
        }
        else
        {
            var mask = new IrValue(nextId++, value.Type);
            instructions.Add(new IrConstant(load.Address, mask, (1UL << (load.Access.Width * 8)) - 1));
            instructions.Add(new IrNumeric(load.Address, IrNumericOperation.And, [value, mask], projected));
        }
        if (projected != load.Result)
        {
            instructions.Add(
                new IrNumeric(
                    load.Address,
                    load.Access.SignExtend ? IrNumericOperation.ExtendSigned : IrNumericOperation.ExtendUnsigned,
                    [projected],
                    load.Result
                )
            );
        }
    }

    public static IrMethodBody NormalizeAbiParameters(IrMethodBody body, AbiMethodSignature signature)
    {
        var replacements = new Dictionary<int, IrValue>();
        var prefix = new List<IrInstruction>();
        var nextValue = body.ValueCount;
        var entry = body.Blocks[0];
        for (var index = 0; index < signature.Parameters.Length; index++)
        {
            var binding = signature.Parameters[index];
            if (binding.Role != AbiParameterRole.Parameter || binding.PassedByAddress || !Il2CppRuntimeLayout.IsStructAggregate(binding.ManagedType))
                continue;
            var chain = ImmutableArray.CreateBuilder<FieldInfo>();
            var type = binding.ManagedType;
            while (Il2CppRuntimeLayout.IsStructAggregate(type))
            {
                var fields = type.DeclaredFields.Where(static f => !f.IsStatic).ToArray();
                if (fields.Length != 1)
                    break;
                chain.Add(fields[0]);
                type = fields[0].FieldType;
            }
            if (chain.Count == 0 || Il2CppRuntimeLayout.IsStructAggregate(type))
                continue;
            var value = new IrValue(nextValue++, entry.Parameters[index].Type);
            prefix.Add(new IrFieldLoad(entry.Terminator.Address, entry.Parameters[index], chain.ToImmutable(), value));
            replacements.Add(entry.Parameters[index].Id, value);
        }
        if (replacements.Count == 0)
            return body;
        // Single-field structs are scalar ABI arguments. Preserve the managed wrapper
        // in the signature while exposing its field to native consumers.
        IrValue Map(IrValue value) => replacements.GetValueOrDefault(value.Id, value);
        var blocks = body
            .Blocks.Select(b =>
                b with
                {
                    Instructions = [.. b.Instructions.Select(i => IrSemantics.RewriteOperands(i, Map))],
                    Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                }
            )
            .ToImmutableArray();
        blocks = blocks.SetItem(0, blocks[0] with { Instructions = [.. prefix, .. blocks[0].Instructions] });
        return body with { Blocks = blocks, ValueCount = nextValue };
    }

    public static IrMethodBody NormalizeMergedAddresses(IrMethodBody body, Il2CppRuntimeLayout layout, ImmutableArray<ManagedValueType> types)
    {
        var cfg = new ControlFlowGraph(body);
        var defUse = new DefUseIndex(body);
        var blocks = body.Blocks.ToArray();
        var nextValue = body.ValueCount;
        var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
        var edgeBlocks = new List<IrBlock>();
        foreach (var block in body.Blocks.Skip(1))
        {
            for (var index = 0; index < block.Parameters.Length; index++)
            {
                var parameter = block.Parameters[index];
                var kind = types[parameter.Id].Kind;
                if (kind is not (ManagedValueKind.Conflict or ManagedValueKind.Scalar or ManagedValueKind.ObjectReference))
                    continue;
                var uses = defUse.GetUses(parameter);
                if (TryHoistMergedLoads(body, cfg, defUse, block, index, parameter, uses, layout, types, out var hoisted))
                    return hoisted;
                if (TryDistributeMergedLoad(body, cfg, block, index, parameter, uses, types, out var distributedLoad))
                    return distributedLoad;
                if (kind != ManagedValueKind.Conflict)
                    continue;
                if (TryDistributeMergedStore(body, cfg, block, parameter, uses, types, out var distributed))
                    return distributed;
                var width = 0;
                var compatibleUses = !uses.IsEmpty;
                foreach (var use in uses)
                {
                    var instruction =
                        use.Kind == ValueUseKind.InstructionOperand ? cfg.GetBlock(use.BlockId).Instructions[use.InstructionIndex] : null;
                    var end = instruction switch
                    {
                        IrLoad load when load.Pointer == parameter => (long)load.Access.Offset + load.Access.Width,
                        IrStore store when store.Pointer == parameter && store.Value != parameter => (long)store.Access.Offset + store.Access.Width,
                        _ => 0,
                    };
                    if (end is <= 0 or > int.MaxValue)
                    {
                        compatibleUses = false;
                        break;
                    }
                    width = Math.Max(width, (int)end);
                }
                if (!compatibleUses)
                    continue;

                var incoming = cfg.GetIncomingEdges(block.Id);
                var elementType = incoming
                    .Select(e => types[e.Edge.Arguments[index].Id])
                    .Where(t =>
                        t.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                        && t.Type is not null
                        && layout.GetValueStorageSize(t.Type) >= width
                    )
                    .OrderBy(t => layout.GetValueStorageSize(t.Type))
                    .Select(static t => t.Type)
                    .FirstOrDefault();
                if (elementType is null)
                    continue;
                var elementSize = layout.GetValueStorageSize(elementType);
                var chains = new Dictionary<int, ImmutableArray<FieldInfo>>();
                var staticAddresses = new HashSet<int>();
                foreach (var edge in incoming)
                {
                    var argument = edge.Edge.Arguments[index];
                    var type = types[argument.Id];
                    if (
                        type.Kind is not (ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.StaticFieldsPointer)
                        || type.Type is null
                    )
                    {
                        compatibleUses = false;
                        break;
                    }
                    if (type.Kind != ManagedValueKind.StaticFieldsPointer && Il2CppRuntimeLayout.TypesMatch(type.Type, elementType))
                        continue;
                    var isStatic = type.Kind == ManagedValueKind.StaticFieldsPointer;
                    var found = isStatic
                        ? layout.TryResolveStaticFieldChain(type.Type, 0, elementSize, elementType, out var chain, type.Flag)
                        : layout.TryResolveInstanceFieldChain(type.Type, true, 0, elementSize, elementType, out chain);
                    if (!found || !Il2CppRuntimeLayout.TypesMatch(chain[^1].FieldType, elementType))
                    {
                        compatibleUses = false;
                        break;
                    }
                    if (isStatic)
                        staticAddresses.Add(argument.Id);
                    chains[argument.Id] = chain;
                }
                if (!compatibleUses || chains.Count == 0)
                    continue;

                // Static storage and the first instance field share their container's
                // native address. Materialize the exact field before joining byrefs,
                // including aggregates consumed by several loads at distinct offsets.
                foreach (var sourceId in incoming.Select(static e => e.SourceBlockId).Distinct())
                {
                    var sourceIndex = cfg.GetBlockIndex(sourceId);
                    var source = blocks[sourceIndex];
                    IrEdge Map(IrEdge edge)
                    {
                        if (edge.Target != block.Id || !chains.TryGetValue(edge.Arguments[index].Id, out var chain))
                            return edge;
                        var address = new IrValue(nextValue++, parameter.Type);
                        var edgeBlock = nextBlock++;
                        edgeBlocks.Add(
                            new(
                                edgeBlock,
                                [],
                                [
                                    staticAddresses.Contains(edge.Arguments[index].Id)
                                        ? new IrStaticFieldAddress(source.Terminator.Address, chain, address)
                                        : new IrFieldAddress(source.Terminator.Address, edge.Arguments[index], chain, address),
                                ],
                                new IrBranch(source.Terminator.Address, edge with { Arguments = edge.Arguments.SetItem(index, address) })
                            )
                        );
                        return new(edgeBlock, []);
                    }
                    var terminator = source.Terminator switch
                    {
                        IrBranch branch => branch with { Edge = Map(branch.Edge) },
                        IrConditionalBranch branch => branch with { WhenTrue = Map(branch.WhenTrue), WhenFalse = Map(branch.WhenFalse) },
                        IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Map)], Default = Map(branch.Default) },
                        _ => source.Terminator,
                    };
                    blocks[sourceIndex] = source with { Terminator = terminator };
                }
                // New edge blocks change the incoming tuples. Rebuild the CFG and
                // type facts before normalizing another parameter of this join.
                return body with { Blocks = [.. blocks, .. edgeBlocks], ValueCount = nextValue };
            }
        }
        return body;
    }

    private static bool TryDistributeMergedLoad(
        IrMethodBody body,
        ControlFlowGraph cfg,
        IrBlock block,
        int parameterIndex,
        IrValue parameter,
        ImmutableArray<ValueUse> uses,
        ImmutableArray<ManagedValueType> types,
        out IrMethodBody rewritten
    )
    {
        rewritten = body;
        if (
            uses is not [{ Kind: ValueUseKind.InstructionOperand, BlockId: var id, InstructionIndex: var index }]
            || id != block.Id
            || block.Instructions[index] is not IrLoad { Access.MemoryIndex: 0 } load
            || load.Pointer != parameter
            || block.Instructions[..index].Any(static i => i is not (IrConstant or IrNumeric) || IrSemantics.MayTrap(i))
        )
            return false;
        var incoming = cfg.GetIncomingEdges(block.Id);
        if (
            incoming.Length < 2
            || incoming.Any(e =>
                e.SourceBlockId == block.Id
                || cfg.GetBlock(e.SourceBlockId).Terminator is not (IrBranch or IrConditionalBranch or IrSwitch)
                || types[e.Edge.Arguments[parameterIndex].Id].Kind
                    is not (ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Scalar)
            )
            || !incoming.Any(e => types[e.Edge.Arguments[parameterIndex].Id].Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress)
        )
            return false;
        var next = body.ValueCount;
        var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
        var blocks = body.Blocks.ToBuilder();
        foreach (var sourceId in incoming.Select(static e => e.SourceBlockId).Distinct())
        {
            var sourceIndex = cfg.GetBlockIndex(sourceId);
            var source = blocks[sourceIndex];
            IrEdge Rewrite(IrEdge edge)
            {
                if (edge.Target != block.Id)
                    return edge;
                var result = new IrValue(next++, load.Result.Type);
                var bridge = nextBlock++;
                // Execute the load only after selecting this edge. A shadow-frame
                // address stays on its own path instead of escaping into a phi.
                blocks.Add(
                    new(
                        bridge,
                        [],
                        [load with { Pointer = edge.Arguments[parameterIndex], Result = result }],
                        new IrBranch(source.Terminator.Address, edge with { Arguments = edge.Arguments.SetItem(parameterIndex, result) })
                    )
                );
                return new(bridge, []);
            }
            blocks[sourceIndex] = source with
            {
                Terminator = source.Terminator switch
                {
                    IrBranch branch => branch with { Edge = Rewrite(branch.Edge) },
                    IrConditionalBranch branch => branch with { WhenTrue = Rewrite(branch.WhenTrue), WhenFalse = Rewrite(branch.WhenFalse) },
                    IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Rewrite)], Default = Rewrite(branch.Default) },
                    _ => source.Terminator,
                },
            };
        }
        blocks[cfg.GetBlockIndex(block.Id)] = block with
        {
            Parameters = block.Parameters.SetItem(parameterIndex, load.Result),
            Instructions = block.Instructions.RemoveAt(index),
        };
        rewritten = body with { Blocks = blocks.ToImmutable(), ValueCount = next };
        return true;
    }

    private static bool TryDistributeMergedStore(
        IrMethodBody body,
        ControlFlowGraph cfg,
        IrBlock block,
        IrValue parameter,
        ImmutableArray<ValueUse> uses,
        ImmutableArray<ManagedValueType> types,
        out IrMethodBody rewritten
    )
    {
        rewritten = body;
        if (
            uses is not [{ Kind: ValueUseKind.InstructionOperand, BlockId: var blockId, InstructionIndex: var storeIndex }]
            || blockId != block.Id
            || block.Instructions[storeIndex] is not IrStore { Access.MemoryIndex: 0 } store
            || store.Pointer != parameter
            || store.Value == parameter
            || block
                .Instructions[..storeIndex]
                .Any(static i => i is not (IrConstant or IrNumeric) || IrSemantics.HasSideEffects(i) || IrSemantics.MayTrap(i))
        )
            return false;
        var incoming = cfg.GetIncomingEdges(block.Id);
        var parameterIndex = block.Parameters.IndexOf(parameter);
        if (
            incoming.IsEmpty
            || incoming.Any(e =>
                e.SourceBlockId == block.Id
                || types[e.Edge.Arguments[parameterIndex].Id].Kind is not (ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress)
            )
        )
            return false;
        var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
        var nextValue = body.ValueCount;
        var bridges = new List<IrBlock>();
        var blocks = body.Blocks.ToBuilder();
        foreach (var sourceId in incoming.Select(static e => e.SourceBlockId).Distinct())
        {
            var sourceIndex = cfg.GetBlockIndex(sourceId);
            var source = blocks[sourceIndex];
            IrEdge Map(IrEdge edge)
            {
                if (edge.Target != block.Id)
                    return edge;
                var replacements = new Dictionary<int, IrValue>();
                IrValue Argument(IrValue value)
                {
                    if (replacements.TryGetValue(value.Id, out var replacement))
                        return replacement;
                    var index = block.Parameters.IndexOf(value);
                    return index >= 0 ? edge.Arguments[index] : value;
                }
                var bridge = nextBlock++;
                var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                foreach (var instruction in block.Instructions[..storeIndex])
                {
                    var mapped = IrSemantics.RewriteOperands(instruction, Argument);
                    foreach (var result in IrSemantics.GetResults(instruction))
                        replacements.Add(result.Id, new(nextValue++, result.Type));
                    instructions.Add(IrSemantics.RewriteResults(mapped, Argument));
                }
                instructions.Add(IrSemantics.RewriteOperands(store, Argument));
                // Keep the write on its selected edge, after all predecessor
                // effects and before the join. Each address retains its own field
                // or array-element type instead of forcing incompatible byrefs.
                bridges.Add(new(bridge, [], instructions.ToImmutable(), new IrBranch(store.Address, edge)));
                return new(bridge, []);
            }
            blocks[sourceIndex] = source with
            {
                Terminator = source.Terminator switch
                {
                    IrBranch branch => branch with { Edge = Map(branch.Edge) },
                    IrConditionalBranch branch => branch with { WhenTrue = Map(branch.WhenTrue), WhenFalse = Map(branch.WhenFalse) },
                    IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Map)], Default = Map(branch.Default) },
                    _ => source.Terminator,
                },
            };
        }
        var joinIndex = cfg.GetBlockIndex(block.Id);
        blocks[joinIndex] = block with { Instructions = block.Instructions.RemoveAt(storeIndex) };
        rewritten = body with { Blocks = [.. blocks, .. bridges], ValueCount = nextValue };
        return true;
    }

    private static bool TryHoistMergedLoads(
        IrMethodBody body,
        ControlFlowGraph cfg,
        DefUseIndex defUse,
        IrBlock block,
        int parameterIndex,
        IrValue parameter,
        ImmutableArray<ValueUse> uses,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        out IrMethodBody rewrittenBody
    )
    {
        rewrittenBody = body;
        var objectJoin = types[parameter.Id].Kind == ManagedValueKind.ObjectReference;
        if (uses.IsEmpty || objectJoin && uses.Length != 1)
            return false;
        var blockIndex = cfg.GetBlockIndex(block.Id);
        var loadSet = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
        var replacements = new Dictionary<int, IrValue>();
        var maxLoadIndex = -1;
        IrMemoryAccess templateAccess = default;
        foreach (var use in uses)
        {
            if (
                use.Kind != ValueUseKind.InstructionOperand
                || use.BlockId != block.Id
                || block.Instructions[use.InstructionIndex] is not IrLoad { Access: { MemoryIndex: 0 } access } load
                || !objectJoin && access.Offset != 0
                || access.Width != layout.PointerSize
                || load.Pointer != parameter
                || load.Result.Type != parameter.Type
            )
                return false;
            templateAccess = access;
            loadSet.Add(load);
            replacements[load.Result.Id] = parameter;
            maxLoadIndex = Math.Max(maxLoadIndex, use.InstructionIndex);
        }
        for (var i = 0; i < maxLoadIndex; i++)
        {
            var prior = block.Instructions[i];
            if (!loadSet.Contains(prior) && (IrSemantics.HasSideEffects(prior) || IrSemantics.MayTrap(prior)))
                return false;
        }
        var incoming = cfg.GetIncomingEdges(block.Id);
        if (incoming.IsEmpty || incoming.Any(edge => edge.SourceBlockId == block.Id))
            return false;
        // LLVM can sink a common field read below a phi of unrelated constructed types.
        // If their common base still describes the field, ordinary recovery suffices.
        if (
            objectJoin
            && layout.TryResolveInstanceFieldChain(types[parameter.Id].Type, false, templateAccess.Offset, templateAccess.Width, null, out _)
        )
            return false;
        TypeInfo commonField = null;
        foreach (var edge in incoming)
        {
            var arg = edge.Edge.Arguments[parameterIndex];
            if (arg == parameter || (uint)arg.Id >= (uint)types.Length)
                return false;
            var argType = types[arg.Id];
            var elementType = argType.Type;
            if (objectJoin)
            {
                if (
                    argType is not { Kind: ManagedValueKind.ObjectReference, Type: { IsValueType: false, IsArray: false } owner }
                    || !layout.TryResolveInstanceFieldChain(owner, false, templateAccess.Offset, templateAccess.Width, null, out var fields)
                    || fields.Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
                )
                    return false;
                var field = fields[^1].FieldType;
                if (
                    layout.GetValueStorageSize(field) != templateAccess.Width
                    || GuardAndHelperRewriter.ValueLoadIrType(field, layout.PointerSize) != parameter.Type
                    || commonField is not null && !Il2CppRuntimeLayout.TypesMatch(commonField, field)
                )
                    return false;
                commonField = field;
                continue;
            }
            if (argType.Kind == ManagedValueKind.Scalar)
            {
                var address = AddressAnalysis.DecomposePointer(arg, defUse);
                if (
                    address.IsConstant
                    && address.Offset > 0
                    && layout.TryGetMetadataUsage((ulong)address.Offset, out var usage)
                    && usage.Kind == MetadataUsageKind.StringLiteral
                )
                    continue;
                if (
                    address.Base is not { } array
                    || address.Index is null
                    || address.Scale % layout.PointerSize != 0
                    || types[array.Id] is not { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: true } arrayType }
                    || arrayType.GetArrayRank() != 1
                    || (address.Offset - layout.ArrayHeaderSize) % layout.PointerSize != 0
                )
                    return false;
                elementType = arrayType.ElementType;
            }
            else if (argType.Kind == ManagedValueKind.StaticFieldsPointer)
            {
                if (!layout.TryResolveStaticFieldChain(elementType, 0, layout.PointerSize, null, out var chain, argType.Flag))
                    return false;
                elementType = chain[^1].FieldType;
            }
            else if (argType.Kind is not (ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress))
                return false;
            if (elementType is not { IsValueType: false, IsByRef: false, IsPointer: false, IsGenericParameter: false })
                return false;
        }

        var nextValue = body.ValueCount;
        var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
        var edgeBlocks = new List<IrBlock>();
        var updatedBlocks = body.Blocks.ToArray();
        foreach (var sourceId in incoming.Select(static e => e.SourceBlockId).Distinct())
        {
            var sourceIndex = cfg.GetBlockIndex(sourceId);
            var source = updatedBlocks[sourceIndex];
            IrEdge MapEdge(IrEdge edge)
            {
                if (edge.Target != block.Id)
                    return edge;
                var loaded = new IrValue(nextValue++, parameter.Type);
                var edgeBlock = nextBlock++;
                edgeBlocks.Add(
                    new(
                        edgeBlock,
                        [],
                        [new IrLoad(source.Terminator.Address, templateAccess, edge.Arguments[parameterIndex], loaded)],
                        new IrBranch(source.Terminator.Address, edge with { Arguments = edge.Arguments.SetItem(parameterIndex, loaded) })
                    )
                );
                return new(edgeBlock, []);
            }
            var terminator = source.Terminator switch
            {
                IrBranch branch => branch with { Edge = MapEdge(branch.Edge) },
                IrConditionalBranch branch => branch with { WhenTrue = MapEdge(branch.WhenTrue), WhenFalse = MapEdge(branch.WhenFalse) },
                IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(MapEdge)], Default = MapEdge(branch.Default) },
                _ => source.Terminator,
            };
            updatedBlocks[sourceIndex] = source with { Terminator = terminator };
        }

        updatedBlocks[blockIndex] = block with { Instructions = [.. block.Instructions.Where(i => !loadSet.Contains(i))] };

        IrValue MapValue(IrValue v) => replacements.GetValueOrDefault(v.Id, v);
        var finalBlocks = updatedBlocks
            .Concat(edgeBlocks)
            .Select(b =>
                b with
                {
                    Instructions = [.. b.Instructions.Select(i => IrSemantics.RewriteOperands(i, MapValue))],
                    Terminator = IrSemantics.RewriteTerminator(b.Terminator, MapValue),
                }
            )
            .ToImmutableArray();
        rewrittenBody = body with { Blocks = finalBlocks, ValueCount = nextValue };
        return true;
    }

    public static IrMethodBody NormalizeDisjointBitwiseOffsets(IrMethodBody body)
    {
        if (
            !body.Blocks.Any(static b =>
                b.Instructions.Any(static i => i is IrNumeric { Operation: IrNumericOperation.Or, Result.Type: IrType.Int32 })
            )
        )
            return body;
        var cfg = new ControlFlowGraph(body);
        var knownBits = KnownBitsAnalysis.Analyze(cfg);
        var defUse = new DefUseIndex(body);
        var entryBlockId = body.Blocks[0].Id;
        var changed = false;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length);
            foreach (var inst in block.Instructions)
            {
                if (
                    inst is IrNumeric { Operation: IrNumericOperation.Or, Result.Type: IrType.Int32, Inputs: [var left, var right] } numeric
                    && TryNormalizeDisjointOr(left, right, entryBlockId, defUse, knownBits, out var baseValue, out var offsetValue)
                )
                {
                    instructions.Add(numeric with { Operation = IrNumericOperation.Add, Inputs = [baseValue, offsetValue] });
                    changed = true;
                    continue;
                }
                instructions.Add(inst);
            }
            blocks.Add(block with { Instructions = instructions.ToImmutable() });
        }
        return changed ? body with { Blocks = blocks.MoveToImmutable() } : body;

        static bool TryNormalizeDisjointOr(
            IrValue left,
            IrValue right,
            int entryBlockId,
            DefUseIndex defUse,
            KnownBitsAnalysis knownBits,
            out IrValue baseValue,
            out IrValue offsetValue
        )
        {
            baseValue = left;
            offsetValue = right;
            if (
                defUse.IsDefined(left)
                && defUse.GetDefinition(left).Instruction is IrConstant
                && (!defUse.IsDefined(right) || defUse.GetDefinition(right).Instruction is not IrConstant)
            )
                (baseValue, offsetValue) = (right, left);
            if (!defUse.IsDefined(offsetValue) || defUse.GetDefinition(offsetValue).Instruction is not IrConstant { Bits: var rawBits })
                return false;
            var mask = rawBits & uint.MaxValue;
            if (mask is 0 or > 64 || (knownBits.GetKnownBits(baseValue).KnownZero & mask) != mask || !defUse.IsDefined(baseValue))
                return false;
            var baseDef = defUse.GetDefinition(baseValue);
            return baseDef.Kind == ValueDefinitionKind.BlockParameter && baseDef.BlockId != entryBlockId
                || baseDef.Instruction is IrNumeric { Operation: IrNumericOperation.Add or IrNumericOperation.Multiply }
                || baseDef.Instruction is IrNumeric { Operation: IrNumericOperation.ShiftLeft, Inputs: [_, var shiftVal] }
                    && defUse.IsDefined(shiftVal)
                    && defUse.GetDefinition(shiftVal).Instruction is IrConstant { Bits: var shiftBits }
                    && (shiftBits & 31) < 16;
        }
    }

    public static IrMethodBody SplitSelectedAddresses(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var definitions = GuardAndHelperRewriter.BuildInstructionMap(body);
        var nextValue = body.ValueCount;
        var nextBlock = body.Blocks.Max(static b => b.Id) + 1;
        var blocks = ImmutableArray.CreateBuilder<IrBlock>();
        var changed = false;
        foreach (var block in body.Blocks)
        {
            var id = block.Id;
            var parameters = block.Parameters;
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                var pointer = instruction switch
                {
                    IrLoad load => load.Pointer,
                    IrStore store => store.Pointer,
                    _ => (IrValue?)null,
                };
                var select =
                    pointer is { } address
                    && types[address.Id].Kind is ManagedValueKind.Scalar or ManagedValueKind.Conflict or ManagedValueKind.Unresolved
                        ? FindSelect(address, definitions, 0)
                        : null;
                if (select is null)
                {
                    instructions.Add(instruction);
                    continue;
                }

                // wasm-opt can select field offsets or whole pointers before a single load.
                // Split at the access, not at the select, so effects and traps stay ordered
                // and only the chosen address is dereferenced.
                var trueBlock = nextBlock++;
                var falseBlock = nextBlock++;
                var continuation = nextBlock++;
                blocks.Add(
                    new(
                        id,
                        parameters,
                        instructions.ToImmutable(),
                        new IrConditionalBranch(instruction.Address, select.Condition, new(trueBlock, []), new(falseBlock, []))
                    )
                );
                EmitAccess(trueBlock, select.WhenTrue);
                EmitAccess(falseBlock, select.WhenFalse);
                id = continuation;
                parameters = instruction is IrLoad originalLoad ? [originalLoad.Result] : [];
                instructions.Clear();
                changed = true;

                void EmitAccess(int blockId, IrValue selected)
                {
                    var emitted = ImmutableArray.CreateBuilder<IrInstruction>();
                    var specialized = Specialize(pointer.Value, select.Result, selected, definitions, emitted, ref nextValue, 0);
                    IrEdge edge;
                    if (instruction is IrLoad load)
                    {
                        var result = new IrValue(nextValue++, load.Result.Type);
                        emitted.Add(load with { Pointer = specialized, Result = result });
                        edge = new(continuation, [result]);
                    }
                    else
                    {
                        emitted.Add(((IrStore)instruction) with { Pointer = specialized });
                        edge = new(continuation, []);
                    }
                    blocks.Add(new(blockId, [], emitted.ToImmutable(), new IrBranch(instruction.Address, edge)));
                }
            }
            blocks.Add(new(id, parameters, instructions.ToImmutable(), block.Terminator));
        }
        return changed ? body with { Blocks = blocks.ToImmutable(), ValueCount = nextValue } : body;
    }

    private static IrSelect FindSelect(IrValue value, Dictionary<int, IrInstruction> definitions, int depth)
    {
        if (depth >= 8 || !definitions.TryGetValue(value.Id, out var instruction))
            return null;
        if (instruction is IrSelect select)
            return select;
        if (instruction is IrNumeric numeric && IsAddressArithmetic(numeric))
        {
            foreach (var operand in numeric.Inputs)
            {
                if (FindSelect(operand, definitions, depth + 1) is { } nested)
                    return nested;
            }
        }
        return null;
    }

    private static IrValue Specialize(
        IrValue value,
        IrValue selectedValue,
        IrValue replacement,
        Dictionary<int, IrInstruction> definitions,
        ImmutableArray<IrInstruction>.Builder instructions,
        ref int nextValue,
        int depth
    )
    {
        if (value == selectedValue)
            return replacement;
        if (depth >= 8 || definitions.GetValueOrDefault(value.Id) is not IrNumeric numeric || !IsAddressArithmetic(numeric))
            return value;
        var inputs = numeric.Inputs.ToBuilder();
        var changed = false;
        for (var i = 0; i < inputs.Count; i++)
        {
            inputs[i] = Specialize(inputs[i], selectedValue, replacement, definitions, instructions, ref nextValue, depth + 1);
            changed |= inputs[i] != numeric.Inputs[i];
        }
        if (!changed)
            return value;
        var result = new IrValue(nextValue++, value.Type);
        instructions.Add(numeric with { Inputs = inputs.ToImmutable(), Result = result });
        return result;
    }

    private static bool IsAddressArithmetic(IrNumeric numeric) =>
        numeric.Result.Type is IrType.Int32 or IrType.Int64
        && numeric.Operation is IrNumericOperation.Add or IrNumericOperation.Subtract or IrNumericOperation.Multiply or IrNumericOperation.ShiftLeft;
}
