using System.Buffers.Binary;
using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Frontends.Wasm;

internal sealed partial class WasmTranslator
{
    [ThreadStatic]
    private static TranslatorWorkspace s_threadWorkspace;

    internal sealed class TranslatorWorkspace
    {
        internal readonly List<IrLocalGroup> Locals = new(16);
        internal readonly List<StackValue> Stack = new(32);
        internal readonly List<ControlFrame> Frames = new(16);
        internal readonly List<BlockBuilder> Blocks = new(16);
        internal readonly List<BlockBuilder> BlockPool = new(32);
        internal int PoolCursor;
        internal bool InUse;

        internal void Reset()
        {
            for (var i = 0; i < Blocks.Count; i++)
                Blocks[i].Release();
            if (BlockPool.Count > 256)
                BlockPool.RemoveRange(256, BlockPool.Count - 256);
            PoolCursor = 0;
            Locals.Clear();
            Stack.Clear();
            Frames.Clear();
            Blocks.Clear();
        }
    }

    internal static TranslatorWorkspace RentWorkspace()
    {
        var ws = s_threadWorkspace ??= new();
        if (ws.InUse)
            return new();
        ws.InUse = true;
        return ws;
    }

    internal static void ReturnWorkspace(TranslatorWorkspace ws)
    {
        ws.Reset();
        if (ReferenceEquals(ws, s_threadWorkspace))
            ws.InUse = false;
    }

    private readonly WasmFrontend _frontend;
    private readonly WasmReader _image;
    private readonly uint _functionIndex;
    private readonly WasmReader.Function _function;
    private readonly IrSignature _signature;
    private readonly WasmReader.ModuleReader _reader;
    private readonly TranslatorWorkspace _workspace;
    private readonly CancellationToken _cancellation;
    private readonly List<IrLocalGroup> _locals;
    private readonly List<StackValue> _stack;
    private readonly List<ControlFrame> _frames;
    private readonly List<BlockBuilder> _blocks;
    private BlockBuilder _current;
    private int _nextValue;
    internal ulong Address { get; private set; }

    internal readonly record struct StackValue(IrType? Type, IrValue Value);

    internal WasmTranslator(
        WasmFrontend frontend,
        WasmReader image,
        uint index,
        byte[] buffer,
        int startOffset,
        int endOffset,
        TranslatorWorkspace workspace,
        CancellationToken cancellation
    )
    {
        _frontend = frontend;
        _image = image;
        _functionIndex = index;
        _function = frontend.Function(index);
        _signature = frontend.GetSignature(index);
        _reader = new(buffer, startOffset, endOffset);
        _workspace = workspace;
        _locals = workspace.Locals;
        _stack = workspace.Stack;
        _frames = workspace.Frames;
        _blocks = workspace.Blocks;
        _cancellation = cancellation;
        Address = WasmReader.CodeAddressBase + _function.Start;
    }

    internal IrMethodBody Translate()
    {
        uint localStart = 0;
        foreach (var type in _signature.Parameters)
            _locals.Add(new(localStart++, 1, type, true));
        foreach (var local in _function.Locals)
        {
            _locals.Add(new(localStart, local.Count, WasmFrontend.ValueType(local.Type), false));
            localStart = checked(localStart + local.Count);
        }
        _current = NewBlock([]);
        _current.Reachable = true;
        var exit = NewBlock(_signature.Results);
        _frames.Add(new ControlFrame(0xFF, 0, _signature, exit, exit, null));

        while (!_reader.AtEnd)
        {
            _cancellation.ThrowIfCancellationRequested();
            Address = WasmReader.CodeAddressBase + _function.Start + (uint)_reader.Position;
            if (_frames.Count == 0)
                throw Invalid("Instructions follow the function's final end opcode.");
            var opcode = _reader.Byte();
            if (TryNumeric(opcode))
                continue;
            if (opcode is >= 0x28 and <= 0x3E)
            {
                MemoryAccess(opcode);
                continue;
            }
            switch (opcode)
            {
                case 0x00:
                    Finish(new IrTrap(Address));
                    MakeUnreachable();
                    break;
                case 0x01:
                    break;
                case 0x02 or 0x03 or 0x04:
                    OpenControl(opcode);
                    break;
                case 0x05:
                    Else();
                    break;
                case 0x0B:
                    End();
                    break;
                case 0x0C or 0x0D:
                    Branch(opcode == 0x0D);
                    break;
                case 0x0E:
                    BranchTable();
                    break;
                case 0x0F:
                    Finish(new IrReturn(Address, Pop(_signature.Results)));
                    MakeUnreachable();
                    break;
                case 0x10 or 0x11 or 0x12 or 0x13:
                    Call(opcode);
                    break;
                case 0x1A:
                    _ = PopAny();
                    break;
                case 0x1B or 0x1C:
                    Select(opcode == 0x1C);
                    break;
                case 0x20 or 0x21 or 0x22:
                    Local(opcode);
                    break;
                case 0x23 or 0x24:
                    Global(opcode);
                    break;
                case 0x25 or 0x26:
                    TableAccess(opcode == 0x25);
                    break;
                case 0x3F or 0x40:
                    var memory = MemoryIndex();
                    Storage(
                        opcode == 0x3F ? IrStorageOperation.MemorySize : IrStorageOperation.MemoryGrow,
                        memory,
                        0,
                        opcode == 0x3F ? [] : [IrType.Int32],
                        [IrType.Int32]
                    );
                    break;
                case 0x41:
                    Constant(IrType.Int32, unchecked((uint)_reader.Signed(32)));
                    break;
                case 0x42:
                    Constant(IrType.Int64, unchecked((ulong)_reader.Signed(64)));
                    break;
                case 0x43:
                    Constant(IrType.Float32, BinaryPrimitives.ReadUInt32LittleEndian(_reader.Bytes(4)));
                    break;
                case 0x44:
                    Constant(IrType.Float64, BinaryPrimitives.ReadUInt64LittleEndian(_reader.Bytes(8)));
                    break;
                case 0xD0:
                    var heapType = _reader.Signed(33);
                    if (heapType is -16 or -17)
                    {
                        Constant(heapType == -16 ? IrType.FunctionReference : IrType.ExternalReference, 0);
                        break;
                    }
                    if ((heapType >= 0 && heapType < _image.FunctionTypes.Count) || heapType is >= -28 and <= -12)
                        throw new NotSupportedException("WebAssembly typed/GC references are not supported by this frontend.");
                    throw Invalid($"Invalid WebAssembly reference heap type {heapType}.");
                case 0xD1:
                    var reference = PopAny();
                    if (reference.Type is not (null or IrType.FunctionReference or IrType.ExternalReference))
                        throw Invalid("ref.is_null requires a reference operand.");
                    var isNull = Push(IrType.Int32);
                    Emit(new IrIsNull(Address, reference.Value, isNull));
                    break;
                case 0xD2:
                    var target = _reader.U32();
                    _ = _frontend.Function(target);
                    if (!_image.ReferencedFunctions.Contains(target))
                        throw Invalid($"ref.func target {target} was not declared by a module reference.");
                    Emit(new IrFunctionAddress(Address, _frontend.Target(target), Push(IrType.FunctionReference)));
                    break;
                case 0xFC:
                    Extended();
                    break;
                case 0xFD or 0xFE or 0xFB:
                    var extension = _reader.U32();
                    throw new NotSupportedException(
                        $"WebAssembly extension opcode 0x{opcode:X2}:{extension} requires SIMD, atomics or GC semantics not supported by this frontend."
                    );
                case 0x06 or 0x07 or 0x08 or 0x09 or 0x0A or 0x18 or 0x19 or 0x1F:
                    throw new NotSupportedException($"WebAssembly exception-handling opcode 0x{opcode:X2} is not supported by this frontend.");
                case 0x14 or 0x15 or 0xD3 or 0xD4 or 0xD5 or 0xD6:
                    throw new NotSupportedException($"WebAssembly typed-reference opcode 0x{opcode:X2} is not supported by this frontend.");
                default:
                    throw Invalid($"Unknown WebAssembly opcode 0x{opcode:X2}.");
            }
        }
        if (_frames.Count != 0)
            throw Invalid("The function or a nested control block has no terminating end opcode.");
        return new(
            _frontend.Target(_functionIndex),
            _signature,
            [.. _locals],
            [.. _blocks.Where(static b => b.Reachable).Select(static b => new IrBlock(b.Id, b.Parameters, [.. b.Instructions], b.Terminator))],
            _nextValue
        );
    }

    private void Local(byte opcode)
    {
        var index = _reader.U32();
        var group = _locals.FindLast(g => g.Start <= index);
        if (index < group.Start || (ulong)index >= (ulong)group.Start + group.Count)
            throw Invalid($"Local index {index} is outside the function's parameters and locals.");
        if (opcode == 0x20)
            Emit(new IrLocalRead(Address, index, Push(group.Type)));
        else
        {
            var value = Pop(group.Type);
            Emit(new IrLocalWrite(Address, index, value));
            if (opcode == 0x22)
                Push(value);
        }
    }

    private void Global(byte opcode)
    {
        var index = _reader.U32();
        if (index >= _image.Globals.Count)
            throw Invalid($"Global index {index} is outside the module's globals.");
        var global = _image.Globals[(int)index];
        var type = WasmFrontend.ValueType(global.Type);
        if (opcode == 0x23)
            Emit(new IrGlobalRead(Address, index, Push(type)));
        else
        {
            if (!global.Mutable)
                throw Invalid($"global.set cannot write immutable global {index}.");
            Emit(new IrGlobalWrite(Address, index, Pop(type)));
        }
    }

    private void Select(bool typed)
    {
        IrType? type = null;
        if (typed)
        {
            if (_reader.U32() != 1)
                throw Invalid("Typed select must declare exactly one result type.");
            type = WasmFrontend.ValueType(_reader.Byte());
        }
        var condition = Pop(IrType.Int32);
        var right = PopAny();
        var left = PopAny();
        type ??= left.Type ?? right.Type;
        if (!typed && type is IrType.FunctionReference or IrType.ExternalReference)
            throw Invalid("Reference values require a typed select.");
        if ((left.Type.HasValue && left.Type != type) || (right.Type.HasValue && right.Type != type))
            throw Invalid("Select operands must have the same declared type.");
        if (!type.HasValue)
        {
            _stack.Add(default);
            return;
        }
        Emit(new IrSelect(Address, condition, left.Value, right.Value, Push(type.Value)));
    }

    private void Constant(IrType type, ulong bits) => Emit(new IrConstant(Address, Push(type), bits));

    private IrValue Value(IrType type) => new(_nextValue++, type);

    private IrValue Push(IrType type)
    {
        var value = Value(type);
        Push(value);
        return value;
    }

    private void Push(IrValue value) => _stack.Add(new(value.Type, value));

    private void Push(IEnumerable<IrValue> values)
    {
        foreach (var value in values)
            Push(value);
    }

    private void Emit(IrInstruction instruction) => _current?.Instructions.Add(instruction);

    private StackValue PopAny()
    {
        var frame = _frames[^1];
        if (_stack.Count == frame.Height && frame.Unreachable)
            return default;
        if (_stack.Count <= frame.Height)
            throw Invalid("Operand stack underflow at the current control block boundary.");
        var value = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return value;
    }

    private IrValue Pop(IrType expected)
    {
        var value = PopAny();
        if (value.Type.HasValue && value.Type.Value != expected)
            throw Invalid($"Operand type mismatch: expected {expected}, found {value.Type.Value}.");
        return value.Type.HasValue ? value.Value : new IrValue(-1, expected);
    }

    private ImmutableArray<IrValue> Pop(ImmutableArray<IrType> types)
    {
        var values = new IrValue[types.Length];
        for (var i = types.Length - 1; i >= 0; i--)
            values[i] = Pop(types[i]);
        return [.. values];
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
