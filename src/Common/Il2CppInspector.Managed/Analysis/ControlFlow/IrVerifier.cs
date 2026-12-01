using System.Collections.Immutable;
using System.Numerics;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.ControlFlow;

/// <summary>Selects the representation invariants enforced by <see cref="IrVerifier"/>.</summary>
public enum IrVerificationMode
{
    /// <summary>Validates general typed CFG, edge-tuple, local-range and single-definition dominance invariants.</summary>
    General,

    /// <summary>Requires pure SSA form: entry parameters on <c>Blocks[0]</c>, no incoming edges to entry and zero local instructions.</summary>
    Ssa,

    /// <summary>Requires lowered form: no block parameters or edge arguments, and no local read value clobbered while still live.</summary>
    Lowered,
}

/// <summary>Validates control-flow targets, block-parameter value flow, operand types, dominance and SSA/lowered form invariants.</summary>
public static class IrVerifier
{
    /// <summary>Validates an intermediate method body and throws <see cref="InvalidDataException"/> on any invariant violation.</summary>
    public static void Verify(IrMethodBody body, IrVerificationMode mode = IrVerificationMode.General)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.Function is null || body.Signature is null)
            throw new InvalidDataException("IR method body must specify a function target and signature.");
        if (body.ValueCount < 0)
            throw new InvalidDataException($"IR method body has negative ValueCount {body.ValueCount}.");

        var cfg = new ControlFlowGraph(body);
        var dominators = DominatorTree.Compute(cfg);
        var localTypes = ValidateLocals(body, mode);

        if (mode == IrVerificationMode.Ssa)
        {
            if (!cfg.GetIncomingEdges(cfg.EntryBlock.Id).IsEmpty)
                throw new InvalidDataException("SSA entry block must not have incoming control-flow edges.");
            if (!cfg.EntryBlock.Parameters.Select(static p => p.Type).SequenceEqual(body.Signature.Parameters))
                throw new InvalidDataException("SSA entry block parameters must match the native function signature.");
        }
        else if (mode == IrVerificationMode.Lowered)
        {
            if (body.Blocks.Any(static b => !b.Parameters.IsEmpty))
                throw new InvalidDataException("Lowered IR must not retain block parameters.");
        }

        var defBlock = new int[body.ValueCount];
        var defInstruction = new int[body.ValueCount];
        var defTypes = new IrType[body.ValueCount];
        Array.Fill(defBlock, -1);

        void Define(IrValue value, int blockId, int instructionIndex)
        {
            if (value.Id < 0 || value.Id >= body.ValueCount)
                throw new InvalidDataException($"IR value {value.Id} is outside [0, {body.ValueCount}).");
            if (defBlock[value.Id] >= 0)
                throw new InvalidDataException($"IR value {value.Id} is defined more than once.");
            defBlock[value.Id] = blockId;
            defInstruction[value.Id] = instructionIndex;
            defTypes[value.Id] = value.Type;
        }

        foreach (var block in body.Blocks)
        {
            foreach (var parameter in block.Parameters)
                Define(parameter, block.Id, -1);
            for (var i = 0; i < block.Instructions.Length; i++)
            {
                var instruction = block.Instructions[i];
                if (instruction is null)
                    throw new InvalidDataException($"IR block {block.Id} contains a null instruction at index {i}.");
                foreach (var result in IrSemantics.GetResults(instruction))
                    Define(result, block.Id, i);
            }
        }

        void CheckUse(IrValue value, int useBlockId, int useInstructionIndex, bool useReachable)
        {
            if (value.Id < 0 || value.Id >= body.ValueCount || defBlock[value.Id] < 0)
                throw new InvalidDataException($"IR operand {value.Id} refers to an undefined value.");
            if (defTypes[value.Id] != value.Type)
                throw new InvalidDataException($"IR operand {value.Id} has type {value.Type}, expected {defTypes[value.Id]}.");
            if (useReachable && !dominators.DominatesInstruction(defBlock[value.Id], defInstruction[value.Id], useBlockId, useInstructionIndex))
            {
                throw new InvalidDataException(
                    $"IR value {value.Id} defined in block {defBlock[value.Id]}@{defInstruction[value.Id]} does not dominate use in block {useBlockId}@{useInstructionIndex}."
                );
            }
        }

        foreach (var block in body.Blocks)
        {
            var reachable = cfg.IsReachable(block.Id);
            for (var i = 0; i < block.Instructions.Length; i++)
            {
                var instruction = block.Instructions[i];
                if (mode == IrVerificationMode.Ssa && instruction is IrLocalRead or IrLocalWrite)
                    throw new InvalidDataException("SSA IR must not contain local read or write instructions.");
                foreach (var operand in IrSemantics.GetOperands(instruction))
                    CheckUse(operand, block.Id, i, reachable);
                ValidateInstructionTypes(instruction, localTypes);
            }

            foreach (var operand in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                CheckUse(operand, block.Id, int.MaxValue, reachable);
            ValidateTerminatorTypes(block.Terminator, body.Signature);

            foreach (var edge in IrSemantics.GetEdges(block.Terminator))
            {
                var target = cfg.GetBlock(edge.Target);
                if (mode == IrVerificationMode.Lowered && !edge.Arguments.IsEmpty)
                    throw new InvalidDataException("Lowered IR edges must not carry block-parameter arguments.");
                if (edge.Arguments.Length != target.Parameters.Length)
                {
                    throw new InvalidDataException(
                        $"IR edge {block.Id} -> {edge.Target} passes {edge.Arguments.Length} arguments to {target.Parameters.Length} parameters."
                    );
                }
                for (var i = 0; i < edge.Arguments.Length; i++)
                {
                    var argument = edge.Arguments[i];
                    if (argument.Type != target.Parameters[i].Type)
                    {
                        throw new InvalidDataException(
                            $"IR edge {block.Id} -> {edge.Target} argument {i} has type {argument.Type}, expected {target.Parameters[i].Type}."
                        );
                    }
                    CheckUse(argument, block.Id, int.MaxValue, reachable);
                }
            }
        }

        if (mode == IrVerificationMode.Lowered)
            VerifyNoClobberedLiveLocalReads(cfg);
    }

    private static List<IrLocalGroup> ValidateLocals(IrMethodBody body, IrVerificationMode mode)
    {
        if (mode == IrVerificationMode.Ssa)
        {
            if (!body.Locals.IsEmpty)
                throw new InvalidDataException("SSA IR must have an empty local group table.");
            return [];
        }

        var groups = new List<IrLocalGroup>(body.Locals.Length);
        uint expectedStart = 0;
        var seenNonParameter = false;
        var parameterTypes = new List<IrType>();
        foreach (var group in body.Locals)
        {
            if (group.Count == 0)
                throw new InvalidDataException("IR local group must have a non-zero count.");
            if (group.Start != expectedStart)
                throw new InvalidDataException($"IR local group starts at {group.Start}, expected contiguous start {expectedStart}.");
            if (group.IsParameter)
            {
                if (seenNonParameter)
                    throw new InvalidDataException("Parameter local groups must precede non-parameter local groups.");
                if (group.Count > (uint)body.Signature.Parameters.Length)
                    throw new InvalidDataException("Parameter local count exceeds signature parameter count.");
                for (uint i = 0; i < group.Count; i++)
                    parameterTypes.Add(group.Type);
            }
            else
            {
                seenNonParameter = true;
            }
            expectedStart = checked(expectedStart + group.Count);
            groups.Add(group);
        }

        if (parameterTypes.Count != 0 && !parameterTypes.SequenceEqual(body.Signature.Parameters))
            throw new InvalidDataException("Parameter local groups do not match the native function signature.");
        return groups;
    }

    private static IrType LookupLocalType(List<IrLocalGroup> groups, uint index)
    {
        var lo = 0;
        var hi = groups.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var group = groups[mid];
            if (index < group.Start)
                hi = mid - 1;
            else if ((ulong)index >= (ulong)group.Start + group.Count)
                lo = mid + 1;
            else
                return group.Type;
        }
        throw new InvalidDataException($"Local index {index} is outside declared local groups.");
    }

    private static void ValidateInstructionTypes(IrInstruction instruction, List<IrLocalGroup> localTypes)
    {
        switch (instruction)
        {
            case IrConstant c:
                if (
                    c.Result.Type is IrType.FunctionReference or IrType.ExternalReference && c.Bits != 0
                    || c.Result.Type is IrType.Int32 or IrType.Float32 && (c.Bits >> 32) != 0
                )
                    throw new InvalidDataException($"Invalid constant bit representation for {c.Result.Type}.");
                break;
            case IrNumeric n:
                ValidateNumeric(n);
                break;
            case IrSelect s:
                if (s.Condition.Type != IrType.Int32 || s.WhenTrue.Type != s.Result.Type || s.WhenFalse.Type != s.Result.Type)
                    throw new InvalidDataException("Select requires an Int32 condition and matching branch/result types.");
                break;
            case IrLocalRead r:
                if (LookupLocalType(localTypes, r.Index) != r.Result.Type)
                    throw new InvalidDataException($"Local read {r.Index} type mismatch.");
                break;
            case IrLocalWrite w:
                if (LookupLocalType(localTypes, w.Index) != w.Value.Type)
                    throw new InvalidDataException($"Local write {w.Index} type mismatch.");
                break;
            case IrLoad l:
                ValidateMemoryAccess(l.Access, l.Pointer.Type, l.Result.Type, isStore: false);
                break;
            case IrStore s:
                ValidateMemoryAccess(s.Access, s.Pointer.Type, s.Value.Type, isStore: true);
                break;
            case IrDirectCall c:
                if (
                    c.Signature is null
                    || !c.Arguments.Select(static a => a.Type).SequenceEqual(c.Signature.Parameters)
                    || !c.Results.Select(static r => r.Type).SequenceEqual(c.Signature.Results)
                )
                    throw new InvalidDataException("Direct call arguments or results do not match call signature.");
                break;
            case IrIndirectCall c:
                if (
                    c.Signature is null
                    || c.Slot.Type != IrType.Int32
                    || !c.Arguments.Select(static a => a.Type).SequenceEqual(c.Signature.Parameters)
                    || !c.Results.Select(static r => r.Type).SequenceEqual(c.Signature.Results)
                )
                    throw new InvalidDataException("Indirect call slot, arguments or results do not match call signature.");
                break;
            case IrFunctionAddress f:
                if (f.Target is null || f.Result.Type != IrType.FunctionReference)
                    throw new InvalidDataException("Function address instruction must produce a FunctionReference.");
                break;
            case IrIsNull n:
                if (n.Reference.Type is not (IrType.FunctionReference or IrType.ExternalReference) || n.Result.Type != IrType.Int32)
                    throw new InvalidDataException("ref.is_null requires a reference operand and Int32 result.");
                break;
            case IrStorage s:
                ValidateStorage(s);
                break;
            case IrFieldLoad { FieldChain.IsEmpty: true }:
            case IrFieldStore { FieldChain.IsEmpty: true }:
            case IrFieldAddress { FieldChain.IsEmpty: true }:
            case IrStaticFieldLoad { FieldChain.IsEmpty: true }:
            case IrStaticFieldStore { FieldChain.IsEmpty: true }:
            case IrStaticFieldAddress { FieldChain.IsEmpty: true }:
                throw new InvalidDataException("Managed field operation requires a non-empty field chain.");
            case IrManagedCall c when c.Method is null || (c.DispatchKind != IrManagedCallKind.Static && c.Receiver is null):
                throw new InvalidDataException("Managed call requires a resolved MethodBase and a receiver for non-static dispatch.");
            case IrUnresolvedInstruction u when string.IsNullOrWhiteSpace(u.Diagnostic) || u.OriginalInstruction is null:
                throw new InvalidDataException("Unresolved instruction must retain its original instruction and diagnostic.");
        }
    }

    private static void ValidateMemoryAccess(IrMemoryAccess access, IrType pointerType, IrType valueType, bool isStore)
    {
        if (pointerType is not (IrType.Int32 or IrType.Int64))
            throw new InvalidDataException($"Memory pointer must be Int32 or Int64, got {pointerType}.");
        if (access.Width is not (1 or 2 or 4 or 8) || access.AlignmentLog2 > BitOperations.Log2((uint)access.Width))
            throw new InvalidDataException($"Invalid memory access width {access.Width} or alignment {access.AlignmentLog2}.");
        if (isStore && access.SignExtend)
            throw new InvalidDataException("Memory store cannot specify sign extension.");
        var valid = valueType switch
        {
            IrType.Int32 => access.Width is 1 or 2 or 4 && (access.Width < 4 || !access.SignExtend),
            IrType.Int64 => access.Width is 1 or 2 or 4 or 8 && (access.Width < 8 || !access.SignExtend),
            IrType.Float32 => access.Width == 4 && !access.SignExtend,
            IrType.Float64 => access.Width == 8 && !access.SignExtend,
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException($"Memory access width {access.Width} is invalid for value type {valueType}.");
    }

    private static void ValidateNumeric(IrNumeric numeric)
    {
        var inputs = numeric.Inputs;
        var result = numeric.Result.Type;
        var valid = numeric.Operation switch
        {
            IrNumericOperation.EqualZero => inputs.Length == 1 && inputs[0].Type is IrType.Int32 or IrType.Int64 && result == IrType.Int32,
            IrNumericOperation.Equal or IrNumericOperation.NotEqual => inputs.Length == 2
                && inputs[0].Type == inputs[1].Type
                && inputs[0].Type is IrType.Int32 or IrType.Int64 or IrType.Float32 or IrType.Float64
                && result == IrType.Int32,
            IrNumericOperation.LessSigned
            or IrNumericOperation.LessUnsigned
            or IrNumericOperation.GreaterSigned
            or IrNumericOperation.GreaterUnsigned
            or IrNumericOperation.LessOrEqualSigned
            or IrNumericOperation.LessOrEqualUnsigned
            or IrNumericOperation.GreaterOrEqualSigned
            or IrNumericOperation.GreaterOrEqualUnsigned => inputs.Length == 2
                && inputs[0].Type == inputs[1].Type
                && inputs[0].Type is IrType.Int32 or IrType.Int64
                && result == IrType.Int32,
            IrNumericOperation.LessFloat
            or IrNumericOperation.GreaterFloat
            or IrNumericOperation.LessOrEqualFloat
            or IrNumericOperation.GreaterOrEqualFloat => inputs.Length == 2
                && inputs[0].Type == inputs[1].Type
                && inputs[0].Type is IrType.Float32 or IrType.Float64
                && result == IrType.Int32,
            IrNumericOperation.CountLeadingZeros or IrNumericOperation.CountTrailingZeros or IrNumericOperation.PopulationCount => inputs.Length == 1
                && inputs[0].Type == result
                && result is IrType.Int32 or IrType.Int64,
            IrNumericOperation.Add or IrNumericOperation.Subtract or IrNumericOperation.Multiply => inputs.Length == 2
                && inputs[0].Type == inputs[1].Type
                && inputs[0].Type == result
                && result is IrType.Int32 or IrType.Int64 or IrType.Float32 or IrType.Float64,
            IrNumericOperation.DivideSigned
            or IrNumericOperation.DivideUnsigned
            or IrNumericOperation.RemainderSigned
            or IrNumericOperation.RemainderUnsigned
            or IrNumericOperation.And
            or IrNumericOperation.Or
            or IrNumericOperation.Xor
            or IrNumericOperation.ShiftLeft
            or IrNumericOperation.ShiftRightSigned
            or IrNumericOperation.ShiftRightUnsigned
            or IrNumericOperation.RotateLeft
            or IrNumericOperation.RotateRight => inputs.Length == 2
                && inputs[0].Type == inputs[1].Type
                && inputs[0].Type == result
                && result is IrType.Int32 or IrType.Int64,
            IrNumericOperation.DivideFloat or IrNumericOperation.Minimum or IrNumericOperation.Maximum or IrNumericOperation.CopySign => inputs.Length
                == 2
                && inputs[0].Type == inputs[1].Type
                && inputs[0].Type == result
                && result is IrType.Float32 or IrType.Float64,
            IrNumericOperation.Abs
            or IrNumericOperation.Negate
            or IrNumericOperation.Ceiling
            or IrNumericOperation.Floor
            or IrNumericOperation.TruncateFloat
            or IrNumericOperation.NearestEven
            or IrNumericOperation.SquareRoot => inputs.Length == 1 && inputs[0].Type == result && result is IrType.Float32 or IrType.Float64,
            IrNumericOperation.Wrap => inputs.Length == 1 && inputs[0].Type == IrType.Int64 && result == IrType.Int32,
            IrNumericOperation.ExtendSigned or IrNumericOperation.ExtendUnsigned => inputs.Length == 1
                && inputs[0].Type == IrType.Int32
                && result == IrType.Int64,
            IrNumericOperation.TruncateSigned
            or IrNumericOperation.TruncateUnsigned
            or IrNumericOperation.SaturatingTruncateSigned
            or IrNumericOperation.SaturatingTruncateUnsigned => inputs.Length == 1
                && inputs[0].Type is IrType.Float32 or IrType.Float64
                && result is IrType.Int32 or IrType.Int64,
            IrNumericOperation.ConvertSigned or IrNumericOperation.ConvertUnsigned => inputs.Length == 1
                && inputs[0].Type is IrType.Int32 or IrType.Int64
                && result is IrType.Float32 or IrType.Float64,
            IrNumericOperation.Demote => inputs.Length == 1 && inputs[0].Type == IrType.Float64 && result == IrType.Float32,
            IrNumericOperation.Promote => inputs.Length == 1 && inputs[0].Type == IrType.Float32 && result == IrType.Float64,
            IrNumericOperation.Reinterpret => inputs.Length == 1
                && (
                    (inputs[0].Type == IrType.Float32 && result == IrType.Int32)
                    || (inputs[0].Type == IrType.Int32 && result == IrType.Float32)
                    || (inputs[0].Type == IrType.Float64 && result == IrType.Int64)
                    || (inputs[0].Type == IrType.Int64 && result == IrType.Float64)
                ),
            IrNumericOperation.SignExtend8 or IrNumericOperation.SignExtend16 => inputs.Length == 1
                && inputs[0].Type == result
                && result is IrType.Int32 or IrType.Int64,
            IrNumericOperation.SignExtend32 => inputs.Length == 1 && inputs[0].Type == IrType.Int64 && result == IrType.Int64,
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException($"Invalid operand or result types for numeric operation {numeric.Operation}.");
    }

    private static void ValidateStorage(IrStorage storage)
    {
        var args = storage.Arguments;
        var res = storage.Results;
        static bool IsRef(IrType t) => t is IrType.FunctionReference or IrType.ExternalReference;
        var valid = storage.Operation switch
        {
            IrStorageOperation.MemorySize or IrStorageOperation.TableSize => args.IsEmpty && res.Length == 1 && res[0].Type == IrType.Int32,
            IrStorageOperation.MemoryGrow => args.Length == 1 && args[0].Type == IrType.Int32 && res.Length == 1 && res[0].Type == IrType.Int32,
            IrStorageOperation.DataDrop or IrStorageOperation.ElementDrop => args.IsEmpty && res.IsEmpty,
            IrStorageOperation.MemoryInit
            or IrStorageOperation.MemoryCopy
            or IrStorageOperation.MemoryFill
            or IrStorageOperation.TableInit
            or IrStorageOperation.TableCopy => args.Length == 3 && args.All(static a => a.Type == IrType.Int32) && res.IsEmpty,
            IrStorageOperation.TableGet => args.Length == 1 && args[0].Type == IrType.Int32 && res.Length == 1 && IsRef(res[0].Type),
            IrStorageOperation.TableSet => args.Length == 2 && args[0].Type == IrType.Int32 && IsRef(args[1].Type) && res.IsEmpty,
            IrStorageOperation.TableGrow => args.Length == 2
                && IsRef(args[0].Type)
                && args[1].Type == IrType.Int32
                && res.Length == 1
                && res[0].Type == IrType.Int32,
            IrStorageOperation.TableFill => args.Length == 3
                && args[0].Type == IrType.Int32
                && IsRef(args[1].Type)
                && args[2].Type == IrType.Int32
                && res.IsEmpty,
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException($"Invalid operand or result types for storage operation {storage.Operation}.");
    }

    private static void ValidateTerminatorTypes(IrTerminator terminator, IrSignature signature)
    {
        switch (terminator)
        {
            case IrConditionalBranch b when b.Condition.Type != IrType.Int32:
                throw new InvalidDataException("Conditional branch condition must have type Int32.");
            case IrSwitch s when s.Selector.Type != IrType.Int32:
                throw new InvalidDataException("Switch selector must have type Int32.");
            case IrReturn r when !r.Values.Select(static v => v.Type).SequenceEqual(signature.Results):
                throw new InvalidDataException("Return operand types must match the function signature result types.");
            case IrUnresolvedTerminator u when string.IsNullOrWhiteSpace(u.Diagnostic) || u.OriginalTerminator is null:
                throw new InvalidDataException("Unresolved terminator must retain its original terminator and diagnostic.");
        }
    }

    private static void VerifyNoClobberedLiveLocalReads(ControlFlowGraph cfg)
    {
        var writesByLocal = new Dictionary<uint, List<(int BlockIndex, int InstructionIndex)>>();
        var reads = new List<(IrValue Value, int BlockIndex, int InstructionIndex, uint LocalIndex)>();
        var usesByValue = new List<(int BlockIndex, int InstructionIndex)>[cfg.Body.ValueCount];

        for (var b = 0; b < cfg.BlockCount; b++)
        {
            var block = cfg.Blocks[b];
            if (!cfg.IsReachable(block.Id))
                continue;
            for (var i = 0; i < block.Instructions.Length; i++)
            {
                var inst = block.Instructions[i];
                if (inst is IrLocalRead read)
                    reads.Add((read.Result, b, i, read.Index));
                else if (inst is IrLocalWrite write)
                {
                    if (!writesByLocal.TryGetValue(write.Index, out var list))
                    {
                        list = [];
                        writesByLocal.Add(write.Index, list);
                    }
                    list.Add((b, i));
                }
                foreach (var operand in IrSemantics.GetOperands(inst))
                    (usesByValue[operand.Id] ??= []).Add((b, i));
            }
            foreach (var operand in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                (usesByValue[operand.Id] ??= []).Add((b, block.Instructions.Length));
        }

        if (reads.Count == 0 || writesByLocal.Count == 0)
            return;

        var liveIn = new bool[cfg.BlockCount];
        var liveOut = new bool[cfg.BlockCount];
        var worklist = new Queue<int>();

        foreach (var (value, defBlock, defInst, localIndex) in reads)
        {
            if (!writesByLocal.TryGetValue(localIndex, out var writes))
                continue;
            var uses = usesByValue[value.Id];
            if (uses is null || uses.Count == 0)
                continue;

            Array.Clear(liveIn);
            Array.Clear(liveOut);
            var maxSameBlockUse = -1;
            var maxUseInBlock = new Dictionary<int, int>();

            foreach (var (useBlock, useInst) in uses)
            {
                if (useBlock == defBlock)
                {
                    if (useInst > maxSameBlockUse)
                        maxSameBlockUse = useInst;
                }
                else
                {
                    if (!maxUseInBlock.TryGetValue(useBlock, out var prev) || useInst > prev)
                        maxUseInBlock[useBlock] = useInst;
                    if (!liveIn[useBlock])
                    {
                        liveIn[useBlock] = true;
                        worklist.Enqueue(useBlock);
                    }
                }
            }

            while (worklist.Count > 0)
            {
                var currentIdx = worklist.Dequeue();
                foreach (var predId in cfg.GetPredecessorIds(cfg.Blocks[currentIdx].Id))
                {
                    if (!cfg.IsReachable(predId))
                        continue;
                    var predIdx = cfg.GetBlockIndex(predId);
                    liveOut[predIdx] = true;
                    if (predIdx != defBlock && !liveIn[predIdx])
                    {
                        liveIn[predIdx] = true;
                        worklist.Enqueue(predIdx);
                    }
                }
            }

            foreach (var (writeBlock, writeInst) in writes)
            {
                var clobbers = false;
                if (writeBlock == defBlock)
                {
                    if (writeInst > defInst && (liveOut[defBlock] || writeInst < maxSameBlockUse))
                        clobbers = true;
                }
                else if (liveOut[writeBlock])
                {
                    clobbers = true;
                }
                else if (maxUseInBlock.TryGetValue(writeBlock, out var lastUse) && writeInst < lastUse)
                {
                    clobbers = true;
                }

                if (clobbers)
                {
                    throw new InvalidDataException(
                        $"Lowered IR clobbers local {localIndex} in block {cfg.Blocks[writeBlock].Id}@{writeInst} while value {value.Id} read in block {cfg.Blocks[defBlock].Id}@{defInst} remains live."
                    );
                }
            }
        }
    }
}
