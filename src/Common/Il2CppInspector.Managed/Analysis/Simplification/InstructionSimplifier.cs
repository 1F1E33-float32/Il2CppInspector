using System.Collections.Immutable;
using System.Numerics;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Simplification;

/// <summary>
/// Canonicalizes and simplifies SSA instructions, block parameters, comparisons, selects,
/// branch conditions, constant memory offsets and redundant dominating expressions.
/// </summary>
public static class InstructionSimplifier
{
    /// <summary>Materializes SCCP constants into explicit <see cref="IrConstant"/> definitions.</summary>
    public static IrMethodBody MaterializeConstants(IrMethodBody body, SparseConstantPropagation sccp, out bool changed)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(sccp);

        var anyChanged = false;
        var nextValueId = body.ValueCount;
        var substitutions = new Dictionary<int, IrValue>();
        IrValue Map(IrValue v) => substitutions.TryGetValue(v.Id, out var mapped) ? mapped : v;

        var blocks = ImmutableArray.CreateBuilder<IrBlock>(body.Blocks.Length);
        for (var b = 0; b < body.Blocks.Length; b++)
        {
            var block = body.Blocks[b];
            if (!sccp.IsBlockExecutable(block.Id))
            {
                blocks.Add(block);
                continue;
            }

            var instBuilder = ImmutableArray.CreateBuilder<IrInstruction>(block.Instructions.Length + 2);
            var startAddr = !block.Instructions.IsEmpty ? block.Instructions[0].Address : block.Terminator.Address;

            if (b > 0)
            {
                foreach (var param in block.Parameters)
                {
                    if (sccp.TryGetConstant(param, out var paramBits))
                    {
                        var constVal = new IrValue(nextValueId++, param.Type);
                        substitutions[param.Id] = constVal;
                        instBuilder.Add(new IrConstant(startAddr, constVal, paramBits));
                        anyChanged = true;
                    }
                }
            }

            foreach (var rawInst in block.Instructions)
            {
                var inst = substitutions.Count == 0 ? rawInst : IrSemantics.RewriteOperands(rawInst, Map);
                if (!ReferenceEquals(inst, rawInst))
                    anyChanged = true;

                if (inst is IrConstant)
                {
                    instBuilder.Add(inst);
                    continue;
                }

                var results = IrSemantics.GetResults(inst);
                if (
                    results.Length == 1
                    && sccp.TryGetConstant(results[0], out var constBits)
                    && IrSemantics.IsRemovableWhenUnused(inst, sccp.TryGetConstant)
                )
                {
                    instBuilder.Add(new IrConstant(inst.Address, results[0], constBits));
                    anyChanged = true;
                    continue;
                }

                instBuilder.Add(inst);
                foreach (var r in results)
                {
                    if (sccp.TryGetConstant(r, out var resultBits))
                    {
                        var materialized = new IrValue(nextValueId++, r.Type);
                        substitutions[r.Id] = materialized;
                        instBuilder.Add(new IrConstant(inst.Address, materialized, resultBits));
                        anyChanged = true;
                    }
                }
            }

            var rewrittenTerminator = substitutions.Count == 0 ? block.Terminator : IrSemantics.RewriteTerminator(block.Terminator, Map);
            if (!ReferenceEquals(rewrittenTerminator, block.Terminator))
                anyChanged = true;
            blocks.Add(block with { Instructions = instBuilder.ToImmutable(), Terminator = rewrittenTerminator });
        }

        changed = anyChanged;
        return anyChanged ? body with { Blocks = blocks.MoveToImmutable(), ValueCount = nextValueId } : body;
    }

    /// <summary>Eliminates trivial and self-referential non-entry block parameters (`p = phi(v, p) -> v`).</summary>
    public static IrMethodBody FoldTrivialBlockParameters(IrMethodBody body, out bool changed)
    {
        ArgumentNullException.ThrowIfNull(body);
        var cfg = new ControlFlowGraph(body);
        var substitutions = new Dictionary<int, IrValue>();

        IrValue Resolve(IrValue value)
        {
            while (substitutions.TryGetValue(value.Id, out var next))
                value = next;
            return value;
        }

        var progress = true;
        while (progress)
        {
            progress = false;
            for (var b = 1; b < cfg.BlockCount; b++)
            {
                var block = cfg.Blocks[b];
                if (!cfg.IsReachable(block.Id) || block.Parameters.IsEmpty)
                    continue;
                var incoming = cfg.GetIncomingEdges(block.Id);
                for (var p = 0; p < block.Parameters.Length; p++)
                {
                    var param = block.Parameters[p];
                    if (substitutions.ContainsKey(param.Id))
                        continue;

                    IrValue? unique = null;
                    var trivial = true;
                    foreach (var edge in incoming)
                    {
                        if (!cfg.IsReachable(edge.SourceBlockId))
                            continue;
                        var arg = Resolve(edge.Edge.Arguments[p]);
                        if (arg.Id == param.Id)
                            continue;
                        if (unique is null)
                            unique = arg;
                        else if (unique.Value.Id != arg.Id)
                        {
                            trivial = false;
                            break;
                        }
                    }

                    if (trivial && unique is { } resolved)
                    {
                        substitutions.Add(param.Id, resolved);
                        progress = true;
                    }
                }
            }
        }

        if (substitutions.Count == 0)
        {
            changed = false;
            return body;
        }

        var blocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.BlockCount);
        foreach (var block in cfg.Blocks)
        {
            var newInsts = block.Instructions.Select(i => IrSemantics.RewriteOperands(i, Resolve)).ToImmutableArray();
            var newTerm = IrSemantics.RewriteTerminator(block.Terminator, Resolve);
            blocks.Add(block with { Instructions = newInsts, Terminator = newTerm });
        }
        changed = true;
        return body with { Blocks = blocks.MoveToImmutable() };
    }

    /// <summary>Applies algebraic, bitwise, comparison, select, branch-negation, offset and dominator-scoped CSE rewrites.</summary>
    public static IrMethodBody Simplify(
        IrMethodBody body,
        KnownBitsAnalysis knownBits,
        out bool changed,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(knownBits);
        cancellationToken.ThrowIfCancellationRequested();

        var cfg = new ControlFlowGraph(body);
        var dominators = DominatorTree.Compute(cfg);
        var defByValueId = new IrInstruction[body.ValueCount];
        foreach (var block in cfg.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                foreach (var res in IrSemantics.GetResults(inst))
                    defByValueId[res.Id] = inst;
            }
        }

        var nextValueId = body.ValueCount;
        var valueMap = new Dictionary<int, IrValue>();
        IrValue Resolve(IrValue v)
        {
            while (valueMap.TryGetValue(v.Id, out var mapped))
                v = mapped;
            return v;
        }

        ulong? TryGetConstant(IrValue v)
        {
            v = Resolve(v);
            if ((uint)v.Id < (uint)defByValueId.Length && defByValueId[v.Id] is IrConstant c)
                return IrSemantics.MaskBits(c.Bits, v.Type);
            var kb = knownBits.GetKnownBits(v);
            return kb.IsConstant ? kb.KnownOne : null;
        }

        bool IsKnownBoolean(IrValue v)
        {
            v = Resolve(v);
            if (v.Type != IrType.Int32)
                return false;
            if (knownBits.IsBoolean(v))
                return true;
            if ((uint)v.Id < (uint)defByValueId.Length)
            {
                return defByValueId[v.Id] switch
                {
                    IrIsNull => true,
                    IrNumeric { Result.Type: IrType.Int32, Operation: var op } when IsComparisonOperation(op) => true,
                    _ => false,
                };
            }
            return false;
        }

        var anyChanged = false;
        var rewrittenBlocks = new IrBlock[cfg.BlockCount];
        var expressionScope = new Dictionary<ExpressionKey, IrValue>();
        var equalityFacts = new Dictionary<(int, int), bool>();
        var introducedFacts = new Dictionary<int, (int, int)>();
        var stack = new Stack<(int BlockIndex, bool Exiting, List<ExpressionKey> AddedKeys)>();
        stack.Push((0, false, null));

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (blockIndex, exiting, addedKeys) = stack.Pop();
            if (exiting)
            {
                if (introducedFacts.Remove(blockIndex, out var introduced))
                    equalityFacts.Remove(introduced);
                for (var i = addedKeys.Count - 1; i >= 0; i--)
                    expressionScope.Remove(addedKeys[i]);
                continue;
            }

            var keysHere = new List<ExpressionKey>();
            stack.Push((blockIndex, true, keysHere));

            var block = cfg.Blocks[blockIndex];
            var emitted = new List<IrInstruction>(block.Instructions.Length);
            // A single incoming branch edge fixes its comparison throughout this
            // dominator subtree, including comparisons with reversed operands.
            if (
                blockIndex != 0
                && cfg.GetIncomingEdges(block.Id) is [var incoming]
                && rewrittenBlocks[cfg.GetBlockIndex(incoming.SourceBlockId)]?.Terminator is IrConditionalBranch branch
                && defByValueId[branch.Condition.Id] is IrNumeric predicate
                && TryEqualityKey(predicate, out var predicateKey)
                && equalityFacts.TryAdd(predicateKey, (predicate.Operation == IrNumericOperation.Equal) == (branch.WhenTrue.Target == block.Id))
            )
                introducedFacts.Add(blockIndex, predicateKey);

            IrValue EmitConstant(ulong address, IrType type, ulong bits)
            {
                var masked = IrSemantics.MaskBits(bits, type);
                var key = ExpressionKey.ForConstant(type, masked);
                if (expressionScope.TryGetValue(key, out var existing))
                    return existing;
                var val = new IrValue(nextValueId++, type);
                var inst = new IrConstant(address, val, masked);
                if (val.Id >= defByValueId.Length)
                    Array.Resize(ref defByValueId, Math.Max(val.Id + 1, defByValueId.Length * 2));
                defByValueId[val.Id] = inst;
                emitted.Add(inst);
                expressionScope.Add(key, val);
                keysHere.Add(key);
                return val;
            }

            void RecordAndEmit(IrInstruction inst)
            {
                inst = IrSemantics.RewriteOperands(inst, Resolve);
                var results = IrSemantics.GetResults(inst);
                if (results.Length == 1)
                {
                    var res = results[0];
                    if (res.Id >= defByValueId.Length)
                        Array.Resize(ref defByValueId, Math.Max(res.Id + 1, defByValueId.Length * 2));
                    defByValueId[res.Id] = inst;

                    if (TryBuildExpressionKey(inst, TryGetConstant, out var key))
                    {
                        if (expressionScope.TryGetValue(key, out var dominatingValue))
                        {
                            valueMap[res.Id] = dominatingValue;
                            anyChanged = true;
                            return;
                        }
                        expressionScope.Add(key, res);
                        keysHere.Add(key);
                    }
                }
                emitted.Add(inst);
            }

            foreach (var originalInst in block.Instructions)
            {
                var inst = IrSemantics.RewriteOperands(originalInst, Resolve);
                if (!ReferenceEquals(inst, originalInst))
                    anyChanged = true;

                if (inst is IrNumeric comparison && TryEqualityKey(comparison, out var factKey) && equalityFacts.TryGetValue(factKey, out var equal))
                {
                    valueMap[comparison.Result.Id] = EmitConstant(
                        inst.Address,
                        IrType.Int32,
                        (comparison.Operation == IrNumericOperation.Equal) == equal ? 1UL : 0UL
                    );
                    anyChanged = true;
                    continue;
                }
                if (
                    TrySimplifyInstruction(
                        inst,
                        defByValueId,
                        knownBits,
                        TryGetConstant,
                        IsKnownBoolean,
                        EmitConstant,
                        RecordAndEmit,
                        ref nextValueId,
                        out var replacementValue
                    )
                )
                {
                    anyChanged = true;
                    if (replacementValue is { } rep)
                        valueMap[IrSemantics.GetResults(inst)[0].Id] = rep;
                    continue;
                }

                RecordAndEmit(inst);
            }

            var term = IrSemantics.RewriteTerminator(block.Terminator, Resolve);
            if (!ReferenceEquals(term, block.Terminator))
                anyChanged = true;

            // Simplify conditional branch on i32.eqz(cond) -> swap arms and branch directly on cond.
            if (
                term is IrConditionalBranch condBranch
                && (uint)condBranch.Condition.Id < (uint)defByValueId.Length
                && defByValueId[condBranch.Condition.Id] is IrNumeric { Operation: IrNumericOperation.EqualZero, Inputs: [var innerCond] }
                && innerCond.Type == IrType.Int32
            )
            {
                term = new IrConditionalBranch(condBranch.Address, Resolve(innerCond), condBranch.WhenFalse, condBranch.WhenTrue);
                anyChanged = true;
            }

            rewrittenBlocks[blockIndex] = block with { Instructions = [.. emitted], Terminator = term };

            var children = dominators.GetChildren(block.Id);
            for (var c = children.Length - 1; c >= 0; c--)
                stack.Push((cfg.GetBlockIndex(children[c]), false, null));
        }

        var orderedBlocks = ImmutableArray.CreateBuilder<IrBlock>(cfg.ReversePostOrder.Length);
        foreach (var blockId in cfg.ReversePostOrder)
            orderedBlocks.Add(rewrittenBlocks[cfg.GetBlockIndex(blockId)]);
        if (cfg.ReversePostOrder.Length != cfg.BlockCount)
            anyChanged = true;

        changed = anyChanged;
        return anyChanged ? body with { Blocks = orderedBlocks.MoveToImmutable(), ValueCount = nextValueId } : body;

        static bool TryEqualityKey(IrNumeric numeric, out (int, int) key)
        {
            key = default;
            if (
                numeric is not { Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual, Inputs: [var left, var right] }
                || left.Type is not (IrType.Int32 or IrType.Int64)
            )
                return false;
            key = left.Id < right.Id ? (left.Id, right.Id) : (right.Id, left.Id);
            return true;
        }
    }

    private static bool TrySimplifyInstruction(
        IrInstruction inst,
        IrInstruction[] defByValueId,
        KnownBitsAnalysis knownBits,
        Func<IrValue, ulong?> tryGetConstant,
        Func<IrValue, bool> isKnownBoolean,
        Func<ulong, IrType, ulong, IrValue> emitConstant,
        Action<IrInstruction> emitInstruction,
        ref int nextValueId,
        out IrValue? replacement
    )
    {
        replacement = null;

        switch (inst)
        {
            case IrSelect select:
                if (tryGetConstant(select.Condition) is { } condConst)
                {
                    replacement = (uint)condConst != 0 ? select.WhenTrue : select.WhenFalse;
                    return true;
                }
                if (select.WhenTrue.Id == select.WhenFalse.Id)
                {
                    replacement = select.WhenTrue;
                    return true;
                }
                if (
                    (uint)select.Condition.Id < (uint)defByValueId.Length
                    && defByValueId[select.Condition.Id] is IrNumeric { Operation: IrNumericOperation.EqualZero, Inputs: [var inner] }
                    && inner.Type == IrType.Int32
                )
                {
                    emitInstruction(select with { Condition = inner, WhenTrue = select.WhenFalse, WhenFalse = select.WhenTrue });
                    return true;
                }
                return false;

            case IrIsNull isNull:
                if (tryGetConstant(isNull.Reference) is not null)
                {
                    replacement = emitConstant(isNull.Address, IrType.Int32, 1);
                    return true;
                }
                if ((uint)isNull.Reference.Id < (uint)defByValueId.Length && defByValueId[isNull.Reference.Id] is IrFunctionAddress)
                {
                    replacement = emitConstant(isNull.Address, IrType.Int32, 0);
                    return true;
                }
                return false;

            case IrLoad load when load.Access.Offset != 0 && load.Pointer.Type == IrType.Int32 && tryGetConstant(load.Pointer) is { } ptrBits:
                if ((ulong)(uint)ptrBits + load.Access.Offset <= uint.MaxValue)
                {
                    var combined = emitConstant(load.Address, IrType.Int32, (uint)ptrBits + load.Access.Offset);
                    emitInstruction(load with { Access = load.Access with { Offset = 0 }, Pointer = combined });
                    return true;
                }
                return false;

            case IrStore store when store.Access.Offset != 0 && store.Pointer.Type == IrType.Int32 && tryGetConstant(store.Pointer) is { } ptrBits:
                if ((ulong)(uint)ptrBits + store.Access.Offset <= uint.MaxValue)
                {
                    var combined = emitConstant(store.Address, IrType.Int32, (uint)ptrBits + store.Access.Offset);
                    emitInstruction(store with { Access = store.Access with { Offset = 0 }, Pointer = combined });
                    return true;
                }
                return false;

            case IrNumeric numeric:
                return TrySimplifyNumeric(
                    numeric,
                    defByValueId,
                    knownBits,
                    tryGetConstant,
                    isKnownBoolean,
                    emitConstant,
                    emitInstruction,
                    ref nextValueId,
                    out replacement
                );

            default:
                return false;
        }
    }

    private static bool TrySimplifyNumeric(
        IrNumeric numeric,
        IrInstruction[] defByValueId,
        KnownBitsAnalysis knownBits,
        Func<IrValue, ulong?> tryGetConstant,
        Func<IrValue, bool> isKnownBoolean,
        Func<ulong, IrType, ulong, IrValue> emitConstant,
        Action<IrInstruction> emitInstruction,
        ref int nextValueId,
        out IrValue? replacement
    )
    {
        replacement = null;
        var op = numeric.Operation;
        var inputType = numeric.Inputs[0].Type;
        var resultType = numeric.Result.Type;

        // 1. Fold all-constant inputs when non-trapping.
        if (numeric.Inputs.Length == 1 && tryGetConstant(numeric.Inputs[0]) is { } c0)
        {
            Span<ulong> single = [c0];
            if (ConstantEvaluator.TryEvaluateNumeric(op, inputType, resultType, single) is { } folded)
            {
                replacement = emitConstant(numeric.Address, resultType, folded);
                return true;
            }
        }
        else if (
            numeric.Inputs.Length == 2
            && tryGetConstant(numeric.Inputs[0]) is { } leftConst
            && tryGetConstant(numeric.Inputs[1]) is { } rightConst
        )
        {
            Span<ulong> pair = [leftConst, rightConst];
            if (ConstantEvaluator.TryEvaluateNumeric(op, inputType, resultType, pair) is { } folded)
            {
                replacement = emitConstant(numeric.Address, resultType, folded);
                return true;
            }
        }

        // 2. Canonicalize commutative integer operations so constants sit on the right.
        if (
            numeric.Inputs.Length == 2
            && inputType is IrType.Int32 or IrType.Int64
            && IsCommutativeInteger(op)
            && tryGetConstant(numeric.Inputs[0]) is not null
            && tryGetConstant(numeric.Inputs[1]) is null
        )
        {
            numeric = numeric with { Inputs = [numeric.Inputs[1], numeric.Inputs[0]] };
            if (
                !TrySimplifyNumeric(
                    numeric,
                    defByValueId,
                    knownBits,
                    tryGetConstant,
                    isKnownBoolean,
                    emitConstant,
                    emitInstruction,
                    ref nextValueId,
                    out replacement
                )
            )
                emitInstruction(numeric);
            return true;
        }

        // 3. Unary conversions, reinterpretations, sign extensions and EqualZero simplifications.
        if (numeric.Inputs.Length == 1)
        {
            var x = numeric.Inputs[0];
            var xDef = (uint)x.Id < (uint)defByValueId.Length ? defByValueId[x.Id] : null;

            switch (op)
            {
                case IrNumericOperation.Wrap
                    when xDef is IrNumeric { Operation: IrNumericOperation.ExtendSigned or IrNumericOperation.ExtendUnsigned, Inputs: [var inner] }:
                    replacement = inner;
                    return true;

                case IrNumericOperation.Wrap when xDef is IrNumeric { Operation: IrNumericOperation.Or, Inputs: [var a, var b] }:
                    if ((knownBits.GetKnownBits(a).KnownZero & uint.MaxValue) == uint.MaxValue)
                    {
                        emitInstruction(numeric with { Inputs = [b] });
                        return true;
                    }
                    if ((knownBits.GetKnownBits(b).KnownZero & uint.MaxValue) == uint.MaxValue)
                    {
                        emitInstruction(numeric with { Inputs = [a] });
                        return true;
                    }
                    return false;

                case IrNumericOperation.Reinterpret
                    when xDef is IrNumeric { Operation: IrNumericOperation.Reinterpret, Inputs: [var inner] } && inner.Type == resultType:
                    replacement = inner;
                    return true;

                case IrNumericOperation.SignExtend8 when HasZeroBitsAboveSignedWidth(knownBits, x, 7):
                case IrNumericOperation.SignExtend16 when HasZeroBitsAboveSignedWidth(knownBits, x, 15):
                case IrNumericOperation.SignExtend32 when HasZeroBitsAboveSignedWidth(knownBits, x, 31):
                    replacement = x;
                    return true;

                case IrNumericOperation.EqualZero:
                    if (xDef is IrNumeric { Operation: IrNumericOperation.EqualZero, Inputs: [var eqzInner] } && isKnownBoolean(eqzInner))
                    {
                        replacement = eqzInner;
                        return true;
                    }
                    if (xDef is IrNumeric innerCmp && TryInvertIntegerComparison(innerCmp.Operation, out var inverted))
                    {
                        emitInstruction(new IrNumeric(numeric.Address, inverted, innerCmp.Inputs, numeric.Result));
                        return true;
                    }
                    // Canonicalize ((u >> shift) & mask) == 0 -> (u & (mask << shift)) == 0 and sign-bit tests -> signed < 0 / >= 0.
                    if (
                        xDef is IrNumeric { Operation: IrNumericOperation.And, Inputs: [var andLeft, var andRight] }
                        && tryGetConstant(andRight) is { } maskBits
                    )
                    {
                        var width = IrSemantics.GetBitWidth(andLeft.Type);
                        var typeMask = width == 32 ? uint.MaxValue : ulong.MaxValue;
                        var mask = maskBits & typeMask;
                        var signMask = 1UL << (width - 1);
                        if (
                            (uint)andLeft.Id < (uint)defByValueId.Length
                            && defByValueId[andLeft.Id]
                                is IrNumeric { Operation: IrNumericOperation.ShiftRightUnsigned, Inputs: [var unshifted, var shiftVal] }
                            && tryGetConstant(shiftVal) is { } shiftConst
                        )
                        {
                            var shift = (int)(shiftConst & (uint)(width - 1));
                            if (shift > 0 && mask != 0 && ((mask << shift) & typeMask) >> shift == mask)
                            {
                                var shiftedBits = (mask << shift) & typeMask;
                                if (shiftedBits == signMask)
                                {
                                    var zero = emitConstant(numeric.Address, unshifted.Type, 0);
                                    emitInstruction(
                                        new IrNumeric(numeric.Address, IrNumericOperation.GreaterOrEqualSigned, [unshifted, zero], numeric.Result)
                                    );
                                    return true;
                                }
                                var shiftedMask = emitConstant(numeric.Address, unshifted.Type, shiftedBits);
                                var newMaskedVal = new IrValue(nextValueId++, unshifted.Type);
                                emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.And, [unshifted, shiftedMask], newMaskedVal));
                                emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.EqualZero, [newMaskedVal], numeric.Result));
                                return true;
                            }
                        }

                        if (mask == signMask)
                        {
                            var zero = emitConstant(numeric.Address, andLeft.Type, 0);
                            emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.GreaterOrEqualSigned, [andLeft, zero], numeric.Result));
                            return true;
                        }
                    }
                    return false;
            }
            return false;
        }

        // 4. Binary integer simplifications (never applied to floating-point operands).
        if (inputType is not (IrType.Int32 or IrType.Int64))
            return false;

        var left = numeric.Inputs[0];
        var right = numeric.Inputs[1];
        var widthBits = IrSemantics.GetBitWidth(inputType);
        var allOnes = widthBits == 32 ? uint.MaxValue : ulong.MaxValue;
        var leftDef = (uint)left.Id < (uint)defByValueId.Length ? defByValueId[left.Id] : null;
        var rightConstOpt = tryGetConstant(right);

        if (left.Id == right.Id)
        {
            switch (op)
            {
                case IrNumericOperation.Subtract
                or IrNumericOperation.Xor
                or IrNumericOperation.NotEqual
                or IrNumericOperation.LessSigned
                or IrNumericOperation.LessUnsigned
                or IrNumericOperation.GreaterSigned
                or IrNumericOperation.GreaterUnsigned:
                    replacement = emitConstant(numeric.Address, resultType, 0);
                    return true;
                case IrNumericOperation.And or IrNumericOperation.Or:
                    replacement = left;
                    return true;
                case IrNumericOperation.Equal
                or IrNumericOperation.LessOrEqualSigned
                or IrNumericOperation.LessOrEqualUnsigned
                or IrNumericOperation.GreaterOrEqualSigned
                or IrNumericOperation.GreaterOrEqualUnsigned:
                    replacement = emitConstant(numeric.Address, resultType, 1);
                    return true;
            }
        }

        if (rightConstOpt is not { } rc)
            return false;
        rc &= allOnes;

        switch (op)
        {
            case IrNumericOperation.Add:
                if (rc == 0)
                {
                    replacement = left;
                    return true;
                }
                if (
                    leftDef is IrNumeric { Operation: IrNumericOperation.Add, Inputs: [var innerAddX, var innerAddC] }
                    && tryGetConstant(innerAddC) is { } c1
                )
                {
                    var sum = (c1 + rc) & allOnes;
                    if (sum == 0)
                    {
                        replacement = innerAddX;
                        return true;
                    }
                    var combined = emitConstant(numeric.Address, inputType, sum);
                    emitInstruction(numeric with { Inputs = [innerAddX, combined] });
                    return true;
                }
                if (
                    leftDef is IrNumeric { Operation: IrNumericOperation.Subtract, Inputs: [var innerSubX, var innerSubC] }
                    && tryGetConstant(innerSubC) is { } subC1
                )
                {
                    var diff = (rc - subC1) & allOnes;
                    if (diff == 0)
                    {
                        replacement = innerSubX;
                        return true;
                    }
                    var combined = emitConstant(numeric.Address, inputType, diff);
                    emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.Add, [innerSubX, combined], numeric.Result));
                    return true;
                }
                return false;

            case IrNumericOperation.Subtract:
                if (rc == 0)
                {
                    replacement = left;
                    return true;
                }
                if (leftDef is IrNumeric { Operation: IrNumericOperation.Add, Inputs: [var addX, var addC] } && tryGetConstant(addC) is { } ac)
                {
                    var diff = (ac - rc) & allOnes;
                    if (diff == 0)
                    {
                        replacement = addX;
                        return true;
                    }
                    var combined = emitConstant(numeric.Address, inputType, diff);
                    emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.Add, [addX, combined], numeric.Result));
                    return true;
                }
                if (leftDef is IrNumeric { Operation: IrNumericOperation.Subtract, Inputs: [var subX, var subC] } && tryGetConstant(subC) is { } sc)
                {
                    var sum = (sc + rc) & allOnes;
                    if (sum == 0)
                    {
                        replacement = subX;
                        return true;
                    }
                    var combined = emitConstant(numeric.Address, inputType, sum);
                    emitInstruction(numeric with { Inputs = [subX, combined] });
                    return true;
                }
                return false;

            case IrNumericOperation.Multiply:
                if (rc == 0)
                {
                    replacement = emitConstant(numeric.Address, resultType, 0);
                    return true;
                }
                if (rc == 1)
                {
                    replacement = left;
                    return true;
                }
                return false;

            case IrNumericOperation.DivideSigned
            or IrNumericOperation.DivideUnsigned when rc == 1:
                replacement = left;
                return true;

            case IrNumericOperation.RemainderSigned when rc == 1 || rc == allOnes:
            case IrNumericOperation.RemainderUnsigned when rc == 1:
                replacement = emitConstant(numeric.Address, resultType, 0);
                return true;

            case IrNumericOperation.And:
                if (rc == 0)
                {
                    replacement = emitConstant(numeric.Address, resultType, 0);
                    return true;
                }
                if (rc == allOnes)
                {
                    replacement = left;
                    return true;
                }
                var kbAnd = knownBits.GetKnownBits(left);
                if (kbAnd.BitWidth == widthBits)
                {
                    if ((rc & ~kbAnd.KnownZero & allOnes) == 0)
                    {
                        replacement = emitConstant(numeric.Address, resultType, 0);
                        return true;
                    }
                    if (((~rc & allOnes) & ~kbAnd.KnownZero) == 0)
                    {
                        replacement = left;
                        return true;
                    }
                }
                if (
                    leftDef is IrNumeric { Operation: IrNumericOperation.And, Inputs: [var andInnerX, var andInnerC] }
                    && tryGetConstant(andInnerC) is { } ac1
                )
                {
                    var combinedMask = emitConstant(numeric.Address, inputType, (ac1 & rc) & allOnes);
                    emitInstruction(numeric with { Inputs = [andInnerX, combinedMask] });
                    return true;
                }
                return false;

            case IrNumericOperation.Or:
                if (rc == 0)
                {
                    replacement = left;
                    return true;
                }
                if (rc == allOnes)
                {
                    replacement = emitConstant(numeric.Address, resultType, allOnes);
                    return true;
                }
                var kbOr = knownBits.GetKnownBits(left);
                if (kbOr.BitWidth == widthBits && (rc & ~kbOr.KnownOne & allOnes) == 0)
                {
                    replacement = left;
                    return true;
                }
                if (
                    leftDef is IrNumeric { Operation: IrNumericOperation.Or, Inputs: [var orInnerX, var orInnerC] }
                    && tryGetConstant(orInnerC) is { } oc1
                )
                {
                    var combinedMask = emitConstant(numeric.Address, inputType, (oc1 | rc) & allOnes);
                    emitInstruction(numeric with { Inputs = [orInnerX, combinedMask] });
                    return true;
                }
                return false;

            case IrNumericOperation.Xor:
                if (rc == 0)
                {
                    replacement = left;
                    return true;
                }
                if (rc == 1 && isKnownBoolean(left))
                {
                    emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.EqualZero, [left], numeric.Result));
                    return true;
                }
                if (
                    leftDef is IrNumeric { Operation: IrNumericOperation.Xor, Inputs: [var xorInnerX, var xorInnerC] }
                    && tryGetConstant(xorInnerC) is { } xc1
                )
                {
                    var combinedMask = (xc1 ^ rc) & allOnes;
                    if (combinedMask == 0)
                    {
                        replacement = xorInnerX;
                        return true;
                    }
                    var constVal = emitConstant(numeric.Address, inputType, combinedMask);
                    emitInstruction(numeric with { Inputs = [xorInnerX, constVal] });
                    return true;
                }
                return false;

            case IrNumericOperation.ShiftLeft
            or IrNumericOperation.ShiftRightSigned
            or IrNumericOperation.ShiftRightUnsigned
            or IrNumericOperation.RotateLeft
            or IrNumericOperation.RotateRight when (rc & (uint)(widthBits - 1)) == 0:
                replacement = left;
                return true;

            case IrNumericOperation.ShiftRightUnsigned:
                var rightShift = (int)(rc & (uint)(widthBits - 1));
                var survivingMask = (allOnes << rightShift) & allOnes;
                if (leftDef is IrNumeric { Operation: IrNumericOperation.Or, Inputs: [var orLeft, var orRight] })
                {
                    if ((knownBits.GetKnownBits(orLeft).KnownZero & survivingMask) == survivingMask)
                    {
                        emitInstruction(numeric with { Inputs = [orRight, right] });
                        return true;
                    }
                    if ((knownBits.GetKnownBits(orRight).KnownZero & survivingMask) == survivingMask)
                    {
                        emitInstruction(numeric with { Inputs = [orLeft, right] });
                        return true;
                    }
                }
                if (
                    leftDef is IrNumeric { Operation: IrNumericOperation.ShiftLeft, Inputs: [var unshifted, var shiftAmount] }
                    && tryGetConstant(shiftAmount) is { } leftShift
                    && (leftShift & (uint)(widthBits - 1)) == (uint)rightShift
                )
                {
                    // The matching shifts retain only the original low bits. Keep
                    // that mask unless known-bits proves the discarded bits zero.
                    var mask = emitConstant(numeric.Address, inputType, allOnes >> rightShift);
                    emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.And, [unshifted, mask], numeric.Result));
                    return true;
                }
                return false;

            case IrNumericOperation.Equal:
                if (rc == 0)
                {
                    emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.EqualZero, [left], numeric.Result));
                    return true;
                }
                if (rc == 1 && isKnownBoolean(left))
                {
                    replacement = left;
                    return true;
                }
                return false;

            case IrNumericOperation.NotEqual:
                if (rc == 0 && isKnownBoolean(left))
                {
                    replacement = left;
                    return true;
                }
                if (rc == 1 && isKnownBoolean(left))
                {
                    emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.EqualZero, [left], numeric.Result));
                    return true;
                }
                if (
                    rc == 0
                    && leftDef is IrNumeric { Operation: IrNumericOperation.And, Inputs: [var signSrc, var signMaskVal] }
                    && tryGetConstant(signMaskVal) is { } sm
                )
                {
                    var signBit = 1UL << (widthBits - 1);
                    if ((sm & allOnes) == signBit)
                    {
                        var zero = emitConstant(numeric.Address, inputType, 0);
                        emitInstruction(new IrNumeric(numeric.Address, IrNumericOperation.LessSigned, [signSrc, zero], numeric.Result));
                        return true;
                    }
                }
                return false;

            case IrNumericOperation.LessSigned when rc == 0 && knownBits.GetKnownBits(left).IsNonNegativeSigned:
                replacement = emitConstant(numeric.Address, IrType.Int32, 0);
                return true;

            case IrNumericOperation.GreaterOrEqualSigned when rc == 0 && knownBits.GetKnownBits(left).IsNonNegativeSigned:
                replacement = emitConstant(numeric.Address, IrType.Int32, 1);
                return true;

            case IrNumericOperation.LessUnsigned:
                if (rc == 0)
                {
                    replacement = emitConstant(numeric.Address, IrType.Int32, 0);
                    return true;
                }
                if (knownBits.GetKnownBits(left) is { BitWidth: var kbLtW } kbLt && kbLtW == widthBits && kbLt.MaxUnsignedValue < rc)
                {
                    replacement = emitConstant(numeric.Address, IrType.Int32, 1);
                    return true;
                }
                return false;

            case IrNumericOperation.GreaterOrEqualUnsigned:
                if (rc == 0)
                {
                    replacement = emitConstant(numeric.Address, IrType.Int32, 1);
                    return true;
                }
                if (knownBits.GetKnownBits(left) is { BitWidth: var kbGeW } kbGe && kbGeW == widthBits && kbGe.MaxUnsignedValue < rc)
                {
                    replacement = emitConstant(numeric.Address, IrType.Int32, 0);
                    return true;
                }
                return false;

            case IrNumericOperation.LessOrEqualUnsigned
                when knownBits.GetKnownBits(left) is { BitWidth: var kbLeW } kbLe && kbLeW == widthBits && kbLe.MaxUnsignedValue <= rc:
                replacement = emitConstant(numeric.Address, IrType.Int32, 1);
                return true;

            case IrNumericOperation.GreaterUnsigned
                when knownBits.GetKnownBits(left) is { BitWidth: var kbGtW } kbGt && kbGtW == widthBits && kbGt.MaxUnsignedValue <= rc:
                replacement = emitConstant(numeric.Address, IrType.Int32, 0);
                return true;

            default:
                return false;
        }
    }

    private static bool HasZeroBitsAboveSignedWidth(KnownBitsAnalysis knownBits, IrValue value, int signBitIndex)
    {
        var kb = knownBits.GetKnownBits(value);
        if (kb.BitWidth is not (32 or 64))
            return false;
        var mustBeZeroMask = kb.WidthMask & ~((1UL << signBitIndex) - 1);
        return (kb.KnownZero & mustBeZeroMask) == mustBeZeroMask;
    }

    private static bool IsCommutativeInteger(IrNumericOperation op) =>
        op
            is IrNumericOperation.Add
                or IrNumericOperation.Multiply
                or IrNumericOperation.And
                or IrNumericOperation.Or
                or IrNumericOperation.Xor
                or IrNumericOperation.Equal
                or IrNumericOperation.NotEqual;

    private static bool IsComparisonOperation(IrNumericOperation op) =>
        op
            is IrNumericOperation.EqualZero
                or IrNumericOperation.Equal
                or IrNumericOperation.NotEqual
                or IrNumericOperation.LessSigned
                or IrNumericOperation.LessUnsigned
                or IrNumericOperation.LessFloat
                or IrNumericOperation.GreaterSigned
                or IrNumericOperation.GreaterUnsigned
                or IrNumericOperation.GreaterFloat
                or IrNumericOperation.LessOrEqualSigned
                or IrNumericOperation.LessOrEqualUnsigned
                or IrNumericOperation.LessOrEqualFloat
                or IrNumericOperation.GreaterOrEqualSigned
                or IrNumericOperation.GreaterOrEqualUnsigned
                or IrNumericOperation.GreaterOrEqualFloat;

    private static bool TryInvertIntegerComparison(IrNumericOperation op, out IrNumericOperation inverted)
    {
        switch (op)
        {
            case IrNumericOperation.LessSigned:
                inverted = IrNumericOperation.GreaterOrEqualSigned;
                return true;
            case IrNumericOperation.GreaterOrEqualSigned:
                inverted = IrNumericOperation.LessSigned;
                return true;
            case IrNumericOperation.GreaterSigned:
                inverted = IrNumericOperation.LessOrEqualSigned;
                return true;
            case IrNumericOperation.LessOrEqualSigned:
                inverted = IrNumericOperation.GreaterSigned;
                return true;
            case IrNumericOperation.LessUnsigned:
                inverted = IrNumericOperation.GreaterOrEqualUnsigned;
                return true;
            case IrNumericOperation.GreaterOrEqualUnsigned:
                inverted = IrNumericOperation.LessUnsigned;
                return true;
            case IrNumericOperation.GreaterUnsigned:
                inverted = IrNumericOperation.LessOrEqualUnsigned;
                return true;
            case IrNumericOperation.LessOrEqualUnsigned:
                inverted = IrNumericOperation.GreaterUnsigned;
                return true;
            default:
                inverted = default;
                return false;
        }
    }

    private readonly record struct ExpressionKey(byte Kind, int Op, IrType ResultType, ulong Bits, int Op0, int Op1, int Op2)
    {
        internal static ExpressionKey ForConstant(IrType type, ulong bits) => new(1, 0, type, bits, -1, -1, -1);
    }

    private static bool TryBuildExpressionKey(IrInstruction inst, Func<IrValue, ulong?> tryGetConstant, out ExpressionKey key)
    {
        if (!IrSemantics.IsPureExpression(inst, tryGetConstant))
        {
            key = default;
            return false;
        }

        switch (inst)
        {
            case IrConstant c:
                key = ExpressionKey.ForConstant(c.Result.Type, IrSemantics.MaskBits(c.Bits, c.Result.Type));
                return true;
            case IrNumeric n:
                var a = n.Inputs[0].Id;
                var b = n.Inputs.Length > 1 ? n.Inputs[1].Id : -1;
                if (n.Inputs.Length == 2 && n.Inputs[0].Type is IrType.Int32 or IrType.Int64 && IsCommutativeInteger(n.Operation) && a > b)
                    (a, b) = (b, a);
                key = new(2, (int)n.Operation, n.Result.Type, 0, a, b, -1);
                return true;
            case IrSelect s:
                key = new(3, 0, s.Result.Type, 0, s.Condition.Id, s.WhenTrue.Id, s.WhenFalse.Id);
                return true;
            case IrFunctionAddress f:
                key = new(4, 0, f.Result.Type, f.Target.Identity, -1, -1, -1);
                return true;
            case IrIsNull n:
                key = new(5, 0, n.Result.Type, 0, n.Reference.Id, -1, -1);
                return true;
            default:
                key = default;
                return false;
        }
    }
}
