using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Frontends.Wasm;

internal sealed partial class WasmTranslator
{
    internal sealed class BlockBuilder
    {
        internal int Id { get; private set; }
        internal ImmutableArray<IrValue> Parameters { get; private set; }
        internal List<IrInstruction> Instructions { get; } = new(16);
        internal IrTerminator Terminator { get; set; }
        internal bool Reachable { get; set; }

        internal void Initialize(int id, ImmutableArray<IrValue> parameters)
        {
            Id = id;
            Parameters = parameters;
            Instructions.Clear();
            Terminator = null;
            Reachable = false;
        }

        internal void Release()
        {
            Parameters = default;
            Instructions.Clear();
            Terminator = null;
            Reachable = false;
        }
    }

    internal sealed class ControlFrame(byte kind, int height, IrSignature signature, BlockBuilder target, BlockBuilder end, BlockBuilder alternative)
    {
        internal byte Kind { get; set; } = kind;
        internal int Height { get; } = height;
        internal IrSignature Signature { get; } = signature;
        internal BlockBuilder Target { get; } = target;
        internal BlockBuilder End { get; } = end;
        internal BlockBuilder Alternative { get; } = alternative;
        internal bool Unreachable { get; set; }
        internal ImmutableArray<IrType> BranchTypes => Kind == 0x03 ? Signature.Parameters : Signature.Results;
    }

    private BlockBuilder NewBlock(ImmutableArray<IrType> types)
    {
        BlockBuilder block;
        if (_workspace.PoolCursor < _workspace.BlockPool.Count)
        {
            block = _workspace.BlockPool[_workspace.PoolCursor++];
        }
        else
        {
            block = new();
            _workspace.BlockPool.Add(block);
            _workspace.PoolCursor++;
        }
        block.Initialize(_blocks.Count, types.IsEmpty ? [] : [.. types.Select(Value)]);
        _blocks.Add(block);
        return block;
    }

    private IrEdge Edge(BlockBuilder target, ImmutableArray<IrValue> arguments)
    {
        if (_current is not null)
            target.Reachable = true;
        return new(target.Id, arguments);
    }

    private void Finish(IrTerminator terminator)
    {
        if (_current is not null)
            _current.Terminator = terminator;
        _current = null;
    }

    private void MakeUnreachable()
    {
        var frame = _frames[^1];
        _stack.RemoveRange(frame.Height, _stack.Count - frame.Height);
        frame.Unreachable = true;
    }

    private IrSignature BlockSignature()
    {
        // WebAssembly blocktype is signed LEB128 s33: 0x40, a negative value type, or a u32 type index.
        var value = _reader.Signed(33);
        if (value == -64)
            return new([], []);
        if (value >= 0)
            return _frontend.Signature((uint)value);
        if (value is not (-1 or -2 or -3 or -4 or -5 or -16 or -17))
            throw Invalid($"Invalid WebAssembly block type {value}.");
        return new([], [WasmFrontend.ValueType((byte)(value & 0x7F))]);
    }

    private void OpenControl(byte kind)
    {
        var signature = BlockSignature();
        var condition = kind == 0x04 ? Pop(IrType.Int32) : default;
        var arguments = Pop(signature.Parameters);
        var height = _stack.Count;
        var end = NewBlock(signature.Results);
        var target = end;
        BlockBuilder alternative = null;
        if (kind == 0x03)
        {
            target = NewBlock(signature.Parameters);
            Finish(new IrBranch(Address, Edge(target, arguments)));
            _current = target.Reachable ? target : null;
            arguments = target.Parameters;
        }
        else if (kind == 0x04)
        {
            var then = NewBlock(signature.Parameters);
            alternative = NewBlock(signature.Parameters);
            Finish(new IrConditionalBranch(Address, condition, Edge(then, arguments), Edge(alternative, arguments)));
            _current = then.Reachable ? then : null;
            arguments = then.Parameters;
        }
        _frames.Add(new(kind, height, signature, target, end, alternative));
        Push(arguments);
    }

    private ImmutableArray<IrValue> EndValues(ControlFrame frame)
    {
        var results = Pop(frame.Signature.Results);
        if (_stack.Count != frame.Height)
            throw Invalid("Values remain on the operand stack at the end of a control block.");
        return results;
    }

    private void Else()
    {
        var frame = _frames[^1];
        if (frame.Kind != 0x04)
            throw Invalid("else must match an if with no previous else.");
        var results = EndValues(frame);
        Finish(new IrBranch(Address, Edge(frame.End, results)));
        frame.Kind = 0x05;
        frame.Unreachable = false;
        _current = frame.Alternative.Reachable ? frame.Alternative : null;
        Push(frame.Alternative.Parameters);
    }

    private void End()
    {
        var frame = _frames[^1];
        // An absent else is an identity operation on the block parameters, not an empty result tuple.
        if (frame.Kind == 0x04)
            Else();
        var results = EndValues(frame);
        Finish(new IrBranch(Address, Edge(frame.End, results)));
        _frames.RemoveAt(_frames.Count - 1);
        _current = frame.End.Reachable ? frame.End : null;
        if (_frames.Count == 0)
        {
            Finish(new IrReturn(Address, frame.End.Parameters));
            if (!_reader.AtEnd)
                throw Invalid("Instructions follow the function's final end opcode.");
        }
        else
            Push(frame.End.Parameters);
    }

    private ControlFrame Label(uint depth) =>
        depth < _frames.Count ? _frames[_frames.Count - 1 - (int)depth] : throw Invalid($"Branch label depth {depth} is outside the control stack.");

    private void Branch(bool conditional)
    {
        var label = Label(_reader.U32());
        var condition = conditional ? Pop(IrType.Int32) : default;
        var values = Pop(label.BranchTypes);
        if (conditional)
        {
            var next = NewBlock([]);
            Finish(new IrConditionalBranch(Address, condition, Edge(label.Target, values), Edge(next, [])));
            _current = next.Reachable ? next : null;
            Push(values);
        }
        else
        {
            Finish(new IrBranch(Address, Edge(label.Target, values)));
            MakeUnreachable();
        }
    }

    private void BranchTable()
    {
        var count = _reader.Count();
        var labels = new ControlFrame[count];
        for (var i = 0; i < labels.Length; i++)
            labels[i] = Label(_reader.U32());
        var fallback = Label(_reader.U32());
        if (labels.Any(l => l.BranchTypes.Length != fallback.BranchTypes.Length))
            throw Invalid("br_table labels must have identical arity.");
        var selector = Pop(IrType.Int32);
        // Check each label against the original stack: in unreachable code, a polymorphic
        // value can satisfy different target types. Re-pushing typed values would lose that property.
        foreach (var label in labels.Append(fallback))
        {
            var types = label.BranchTypes;
            for (var i = 0; i < types.Length; i++)
            {
                var slot = _stack.Count - types.Length + i;
                var frame = _frames[^1];
                if (slot < frame.Height)
                {
                    if (!frame.Unreachable)
                        throw Invalid("br_table has insufficient branch arguments.");
                }
                else if (_stack[slot].Type is { } actual && actual != types[i])
                    throw Invalid("br_table argument type does not match every destination.");
            }
        }
        var arguments = Pop(fallback.BranchTypes);
        var cases = labels.Select(l => Edge(l.Target, arguments)).ToImmutableArray();
        Finish(new IrSwitch(Address, selector, cases, Edge(fallback.Target, arguments)));
        MakeUnreachable();
    }

    private void Call(byte opcode)
    {
        var index = _reader.U32();
        var indirect = opcode is 0x11 or 0x13;
        var tail = opcode is 0x12 or 0x13;
        var signature = indirect ? _frontend.Signature(index) : _frontend.GetSignature(index);
        var table = indirect ? TableIndex() : 0;
        if (indirect && _image.Tables[(int)table].Type != 0x70)
            throw Invalid("call_indirect requires a funcref table.");
        var slot = indirect ? Pop(IrType.Int32) : default;
        if (tail && !signature.Results.SequenceEqual(_signature.Results))
            throw Invalid("A tail call's result types must match the current function.");
        var arguments = Pop(signature.Parameters);
        var results = signature.Results.Select(Push).ToImmutableArray();
        if (indirect)
            Emit(new IrIndirectCall(Address, table, slot, signature, arguments, results, tail));
        else
            Emit(new IrDirectCall(Address, _frontend.Target(index), signature, arguments, results, tail));
        if (tail)
        {
            Finish(new IrReturn(Address, results));
            MakeUnreachable();
        }
    }
}
