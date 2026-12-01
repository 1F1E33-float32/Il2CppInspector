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

/// <summary>Exposes conditional native addresses without speculating memory accesses across control flow.</summary>
internal static class MemoryAccessNormalizer
{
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
                if (types[parameter.Id].Kind != ManagedValueKind.Conflict)
                    continue;
                var uses = defUse.GetUses(parameter);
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
                        ? layout.TryResolveStaticFieldChain(type.Type, 0, elementSize, elementType, out var chain)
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
            }
        }
        return nextValue == body.ValueCount ? body : body with { Blocks = [.. blocks, .. edgeBlocks], ValueCount = nextValue };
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
