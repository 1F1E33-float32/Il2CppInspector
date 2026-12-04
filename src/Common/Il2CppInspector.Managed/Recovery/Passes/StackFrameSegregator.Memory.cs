using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Simplification;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    private readonly record struct StackMemoryAccess(int Offset, int Width, bool Reads, bool Writes);

    private static IrMethodBody PromoteFrameMemory(
        IrMethodBody body,
        Dictionary<IrInstruction, ImmutableArray<StackMemoryAccess>> memoryUses,
        Il2CppRuntimeLayout layout,
        DefUseIndex defUse,
        ImmutableArray<ManagedValueType> types,
        bool splitReferenceCopies
    )
    {
        var cfg = new ControlFlowGraph(body);
        var outgoing = new Dictionary<int, Dictionary<(int Offset, int Width), IrInstruction>>();
        foreach (var block in body.Blocks)
            outgoing.Add(block.Id, []);

        // A load can reuse an SSA definition only when every incoming path carries
        // the same full-width store and no intervening access can overwrite it.
        bool changed;
        do
        {
            changed = false;
            foreach (var id in cfg.ReversePostOrder)
            {
                var state = Incoming(id);
                foreach (var inst in cfg.GetBlock(id).Instructions)
                    Transfer(inst, state);
                if (
                    state.Count != outgoing[id].Count
                    || state.Any(kv => !outgoing[id].TryGetValue(kv.Key, out var s) || !ReferenceEquals(kv.Value, s))
                )
                {
                    outgoing[id] = state;
                    changed = true;
                }
            }
        } while (changed);

        var replacements = new Dictionary<int, IrValue>();
        var projections = new Dictionary<IrInstruction, ImmutableArray<IrInstruction>>(ReferenceEqualityComparer.Instance);
        var nextId = body.ValueCount;
        foreach (var block in body.Blocks)
        {
            var state = Incoming(block.Id);
            foreach (var inst in block.Instructions)
            {
                if (
                    inst is IrLoad load
                    && memoryUses.TryGetValue(load, out var uses)
                    && state.TryGetValue((uses[0].Offset, uses[0].Width), out var stored)
                    && stored is IrStore store
                    && load.Result.Type == store.Value.Type
                    && load.Access.Width * 8 == IrSemantics.GetBitWidth(load.Result.Type)
                )
                    replacements.Add(load.Result.Id, store.Value);
                else if (
                    inst is IrIndirectLoad typedLoad
                    && !Il2CppRuntimeLayout.IsStructAggregate(typedLoad.ValueType)
                    && !typedLoad.ValueType.IsGenericParameter
                    && memoryUses.TryGetValue(inst, out var typedReads)
                    && state.TryGetValue((typedReads[0].Offset, typedReads[0].Width), out var typedSource)
                    && typedSource is IrStore scalarSource
                    && scalarSource.Value.Type == typedLoad.Result.Type
                    && typedReads[0].Width * 8 == IrSemantics.GetBitWidth(typedLoad.Result.Type)
                )
                    replacements.Add(typedLoad.Result.Id, scalarSource.Value);
                else if (inst is IrLoad narrow && memoryUses.TryGetValue(narrow, out var reads))
                {
                    var read = reads[0];
                    if (
                        splitReferenceCopies
                        && read.Width == 8
                        && state.TryGetValue((read.Offset, 4), out var low)
                        && low is IrStore lowStore
                        && state.TryGetValue((read.Offset + 4, 4), out var high)
                        && high is IrStore highStore
                        && lowStore.Value.Type is IrType.Int32 or IrType.Float32
                        && highStore.Value.Type is IrType.Int32 or IrType.Float32
                        && (
                            types[lowStore.Value.Id].Kind == ManagedValueKind.ObjectReference
                            || types[highStore.Value.Id].Kind == ManagedValueKind.ObjectReference
                        )
                        && defUse.GetUses(narrow.Result) is [{ Kind: ValueUseKind.InstructionOperand } use]
                        && cfg.GetBlock(use.BlockId).Instructions[use.InstructionIndex] is IrStore target
                        && target.Value == narrow.Result
                        && target.Pointer != narrow.Result
                        && target.Access.Width == 8
                        && target.Access.Offset <= uint.MaxValue - 4
                        && memoryUses.ContainsKey(target)
                    )
                    {
                        // A wide stack copy may move references along with scalar words.
                        // Snapshot the two reaching SSA values at the load and store
                        // them at the original destination, even for overlapping slots.
                        var access = target.Access with
                        {
                            Width = 4,
                            AlignmentLog2 = Math.Min(2u, target.Access.AlignmentLog2),
                        };
                        var destination = cfg.GetBlock(use.BlockId);
                        var rewritten = body.Blocks.ToBuilder();
                        rewritten[cfg.GetBlockIndex(destination.Id)] = destination with
                        {
                            Instructions = destination
                                .Instructions.SetItem(use.InstructionIndex, target with { Access = access, Value = lowStore.Value })
                                .Insert(
                                    use.InstructionIndex + 1,
                                    target with
                                    {
                                        Access = access with { Offset = access.Offset + 4 },
                                        Value = highStore.Value,
                                    }
                                ),
                        };
                        var sourceIndex = cfg.GetBlockIndex(block.Id);
                        rewritten[sourceIndex] = rewritten[sourceIndex] with { Instructions = rewritten[sourceIndex].Instructions.Remove(narrow) };
                        return body with { Blocks = rewritten.ToImmutable() };
                    }
                    foreach (var (cell, source) in state)
                    {
                        if (
                            source is IrIndirectStore packedStore
                            && read.Offset >= cell.Offset
                            && read.Offset + read.Width <= cell.Offset + cell.Width
                            && read.Width < cell.Width
                        )
                        {
                            var access = narrow.Access with { Offset = (uint)(read.Offset - cell.Offset) };
                            var packedFields = ImmutableArray.CreateBuilder<IrInstruction>();
                            if (
                                MemoryAndCallRecoverer.TryRecoverPackedScalarAccess(
                                    narrow,
                                    access,
                                    packedStore.Value,
                                    narrow.Result,
                                    defUse,
                                    layout,
                                    types,
                                    ref nextId,
                                    packedFields,
                                    preserveCopy: MemoryAndCallRecoverer.IsSameWidthCopyLoad(narrow, body, defUse)
                                )
                            )
                            {
                                projections.Add(narrow, packedFields.ToImmutable());
                                break;
                            }
                        }
                        if (
                            source is IrIndirectStore primitive
                            && primitive.ValueType.IsValueType
                            && !primitive.ValueType.IsGenericParameter
                            && !Il2CppRuntimeLayout.IsStructAggregate(primitive.ValueType)
                            && read.Offset == cell.Offset
                            && read.Width == cell.Width
                        )
                        {
                            // A complete primitive store already holds the scalar
                            // value. Its runtime backing field is not an object to
                            // dereference after forwarding the return buffer.
                            if (primitive.Value.Type == narrow.Result.Type && read.Width * 8 == IrSemantics.GetBitWidth(narrow.Result.Type))
                                replacements.Add(narrow.Result.Id, primitive.Value);
                            else
                            {
                                var primitiveProjection = ImmutableArray.CreateBuilder<IrInstruction>();
                                var value = primitive.Value;
                                if (value.Type is IrType.Float32 or IrType.Float64)
                                {
                                    var raw = new IrValue(nextId++, value.Type == IrType.Float32 ? IrType.Int32 : IrType.Int64);
                                    primitiveProjection.Add(new IrNumeric(narrow.Address, IrNumericOperation.Reinterpret, [value], raw));
                                    value = raw;
                                }
                                if (narrow.Result.Type is IrType.Float32 or IrType.Float64)
                                    primitiveProjection.Add(new IrNumeric(narrow.Address, IrNumericOperation.Reinterpret, [value], narrow.Result));
                                else
                                    MemoryAccessNormalizer.ProjectInteger(narrow, value, 0, ref nextId, primitiveProjection);
                                projections.Add(narrow, primitiveProjection.ToImmutable());
                            }
                            break;
                        }
                        if (
                            source is IrIndirectStore typed
                            && read.Offset >= cell.Offset
                            && read.Offset + read.Width <= cell.Offset + cell.Width
                            && layout.TryResolveInstanceFieldChain(typed.ValueType, true, read.Offset - cell.Offset, read.Width, null, out var fields)
                        )
                        {
                            if (read.Width < 4 || read.Width == 4 && narrow.Result.Type == IrType.Int64)
                            {
                                var fieldType = fields[^1].FieldType;
                                if (!fieldType.IsValueType || fieldType.FullName is "System.IntPtr" or "System.UIntPtr")
                                    continue;
                                var extendedFields = ImmutableArray.CreateBuilder<IrInstruction>();
                                var loaded = new IrValue(nextId++, fieldType.FullName == "System.Single" ? IrType.Float32 : IrType.Int32);
                                extendedFields.Add(new IrFieldLoad(narrow.Address, typed.Value, fields, loaded));
                                if (loaded.Type == IrType.Float32)
                                {
                                    var bits = new IrValue(nextId++, IrType.Int32);
                                    extendedFields.Add(new IrNumeric(narrow.Address, IrNumericOperation.Reinterpret, [loaded], bits));
                                    loaded = bits;
                                }
                                MemoryAccessNormalizer.ProjectInteger(narrow, loaded, 0, ref nextId, extendedFields);
                                projections.Add(narrow, extendedFields.ToImmutable());
                            }
                            else
                                projections.Add(narrow, [new IrFieldLoad(narrow.Address, typed.Value, fields, narrow.Result)]);
                            break;
                        }
                        if (
                            source is not IrStore scalar
                            || narrow.Result.Type is not (IrType.Int32 or IrType.Int64 or IrType.Float32)
                            || narrow.Result.Type == IrType.Float32 && read.Width != 4
                            || scalar.Value.Type is not (IrType.Int32 or IrType.Int64)
                            || cell.Width <= read.Width
                            || read.Offset < cell.Offset
                            || read.Offset + read.Width > cell.Offset + cell.Width
                        )
                            continue;
                        var projected = ImmutableArray.CreateBuilder<IrInstruction>();
                        if (narrow.Result.Type == IrType.Float32)
                        {
                            var bits = new IrValue(nextId++, IrType.Int32);
                            MemoryAccessNormalizer.ProjectInteger(
                                narrow with
                                {
                                    Result = bits,
                                },
                                scalar.Value,
                                read.Offset - cell.Offset,
                                ref nextId,
                                projected
                            );
                            projected.Add(new IrNumeric(narrow.Address, IrNumericOperation.Reinterpret, [bits], narrow.Result));
                        }
                        else
                        {
                            MemoryAccessNormalizer.ProjectInteger(narrow, scalar.Value, read.Offset - cell.Offset, ref nextId, projected);
                        }
                        projections.Add(narrow, projected.ToImmutable());
                        break;
                    }
                }
                Transfer(inst, state);
            }
        }

        // Track reads of overlapping byte intervals, including calls taking frame
        // addresses. Removing a spill is valid only if all paths overwrite or leave
        // the non-escaping frame before any remaining read can observe its bytes.
        // Partition at every access boundary so several small writes can kill a
        // preceding aggregate store without retaining already-overwritten bytes.
        var boundaries = memoryUses
            .Values.SelectMany(static uses => uses)
            .SelectMany(static use => new[] { use.Offset, use.Offset + use.Width })
            .Distinct()
            .Order()
            .ToArray();
        var cells = boundaries.Zip(boundaries.Skip(1), static (start, end) => (Offset: start, Width: end - start)).ToArray();
        var liveIn = body.Blocks.ToDictionary(static b => b.Id, static _ => new HashSet<(int Offset, int Width)>());
        do
        {
            changed = false;
            foreach (var id in cfg.PostOrder)
            {
                var live = LiveOut(id);
                foreach (var inst in cfg.GetBlock(id).Instructions.Reverse())
                    UpdateLive(inst, live);
                if (!live.SetEquals(liveIn[id]))
                {
                    liveIn[id] = live;
                    changed = true;
                }
            }
        } while (changed);

        var removed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance);
        foreach (var block in body.Blocks)
        {
            var live = LiveOut(block.Id);
            foreach (var inst in block.Instructions.Reverse())
            {
                if (inst is IrStore or IrIndirectStore && memoryUses.TryGetValue(inst, out var uses) && !live.Any(c => Overlaps(c, uses[0])))
                    removed.Add(inst);
                UpdateLive(inst, live);
            }
        }
        if (replacements.Count == 0 && removed.Count == 0 && projections.Count == 0)
            return body;

        return DeadCodeEliminator.Eliminate(
            body with
            {
                Blocks =
                [
                    .. body.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b
                                    .Instructions.Where(i => !removed.Contains(i) && !IsForwarded(i))
                                    .SelectMany(i => projections.TryGetValue(i, out var projected) ? projected : [i])
                                    .Select(i => IrSemantics.RewriteOperands(i, Map)),
                            ],
                            Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                        }
                    ),
                ],
                ValueCount = nextId,
            }
        );

        IrValue Map(IrValue value)
        {
            while (replacements.TryGetValue(value.Id, out var next))
                value = next;
            return value;
        }

        bool IsForwarded(IrInstruction instruction) =>
            instruction switch
            {
                IrLoad load => replacements.ContainsKey(load.Result.Id),
                IrIndirectLoad load => replacements.ContainsKey(load.Result.Id),
                _ => false,
            };

        Dictionary<(int Offset, int Width), IrInstruction> Incoming(int id)
        {
            var incoming = new Dictionary<(int Offset, int Width), IrInstruction>();
            if (id == cfg.EntryBlock.Id)
                return incoming;
            var predecessors = cfg.GetPredecessorIds(id).Where(cfg.IsReachable).ToArray();
            if (predecessors.Length == 0)
                return incoming;
            foreach (var (cell, store) in outgoing[predecessors[0]])
            {
                if (predecessors.Skip(1).All(p => outgoing[p].TryGetValue(cell, out var other) && ReferenceEquals(store, other)))
                    incoming.Add(cell, store);
            }
            return incoming;
        }

        void Transfer(IrInstruction inst, Dictionary<(int Offset, int Width), IrInstruction> state)
        {
            if (!memoryUses.TryGetValue(inst, out var uses))
                return;
            foreach (var use in uses)
            {
                if (!use.Writes)
                    continue;
                foreach (var cell in state.Keys.Where(c => Overlaps(c, use)).ToArray())
                    state.Remove(cell);
            }
            if (inst is IrStore store && store.Access.Width * 8 == IrSemantics.GetBitWidth(store.Value.Type))
                state[(uses[0].Offset, uses[0].Width)] = store;
            else if (inst is IrIndirectStore)
                state[(uses[0].Offset, uses[0].Width)] = inst;
        }

        HashSet<(int Offset, int Width)> LiveOut(int id) => [.. cfg.GetSuccessorIds(id).SelectMany(s => liveIn[s])];

        void UpdateLive(IrInstruction inst, HashSet<(int Offset, int Width)> live)
        {
            if (IsForwarded(inst) || projections.ContainsKey(inst) || !memoryUses.TryGetValue(inst, out var uses))
                return;
            foreach (var use in uses)
            {
                if (use.Writes && !use.Reads)
                    live.RemoveWhere(c => use.Offset <= c.Offset && use.Offset + use.Width >= c.Offset + c.Width);
            }
            // A call can read an input that aliases its return buffer. Account
            // for all reads before the instruction, independent of ABI ordering.
            foreach (var use in uses)
            {
                if (use.Reads)
                    live.UnionWith(cells.Where(c => Overlaps(c, use)));
            }
        }

        static bool Overlaps((int Offset, int Width) cell, StackMemoryAccess use) =>
            cell.Offset < use.Offset + use.Width && use.Offset < cell.Offset + cell.Width;
    }
}
