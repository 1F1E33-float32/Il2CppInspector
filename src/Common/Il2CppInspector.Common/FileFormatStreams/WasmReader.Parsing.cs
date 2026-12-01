using System.Collections.Immutable;
using System.Text;

namespace Il2CppInspector;

public sealed partial class WasmReader
{
    private static void ValidateDynCall(byte[] bytes, Function function, string name)
    {
        var reader = new ModuleReader(bytes, (int)function.Start, (int)function.End);
        var previousWasIndex = false;
        var foundCall = false;
        // Emscripten dynCall wrappers may legalize i64 parameters/results, but modern wrappers
        // pass local 0 directly to table 0. Older signature-dependent masks/offsets need an ABI
        // signature to resolve and must not silently turn into unrelated function-table entries.
        while (!reader.AtEnd)
        {
            var directIndex = false;
            var opcode = reader.Byte();
            switch (opcode)
            {
                case >= 0x20 and <= 0x24:
                    var local = reader.U32();
                    if (opcode is 0x21 or 0x22 && local == 0)
                        throw Unsupported();
                    directIndex = opcode == 0x20 && local == 0;
                    break;
                case 0x41:
                    _ = reader.Signed(32);
                    break;
                case 0x42:
                    _ = reader.Signed(64);
                    break;
                case 0x43:
                    _ = reader.Slice(4);
                    break;
                case 0x44:
                    _ = reader.Slice(8);
                    break;
                case 0x11:
                    _ = reader.U32();
                    if (reader.U32() != 0 || !previousWasIndex)
                        throw Unsupported();
                    foundCall = true;
                    break;
                case 0x01 or 0x0B or 0x0F or 0x1A or 0x1B:
                case >= 0x45 and <= 0xC4:
                    break;
                default:
                    throw Unsupported();
            }
            previousWasIndex = directIndex;
        }
        if (!foundCall)
            throw Unsupported();

        NotSupportedException Unsupported() =>
            new(
                $"WebAssembly export '{name}' does not use a supported direct table-0 function pointer; signature-dependent dynCall remapping is not supported."
            );
    }

    private static uint TypeIndex(ModuleReader reader, uint count)
    {
        var index = reader.U32();
        if (index >= count)
            throw new InvalidDataException("WebAssembly function type index is out of range.");
        return index;
    }

    private static void ReadTag(ModuleReader reader, List<FunctionType> types)
    {
        if (reader.Byte() != 0)
            throw new InvalidDataException("WebAssembly exception tag has an invalid attribute; expected zero.");
        if (!types[(int)TypeIndex(reader, (uint)types.Count)].Results.IsEmpty)
            throw new InvalidDataException("WebAssembly exception tag signature must have no results.");
    }

    private static byte ReadValueType(ModuleReader reader)
    {
        var type = reader.Byte();
        return type switch
        {
            0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F => type,
            >= 0x63 and <= 0x74 => throw new NotSupportedException($"WebAssembly extension value type 0x{type:X2} is not supported."),
            _ => throw new InvalidDataException($"Invalid WebAssembly value type 0x{type:X2}."),
        };
    }

    private static ImmutableArray<byte> ReadValueTypes(ModuleReader reader)
    {
        var count = reader.Count();
        var types = ImmutableArray.CreateBuilder<byte>((int)count);
        for (var i = 0u; i < count; i++)
            types.Add(ReadValueType(reader));
        return types.MoveToImmutable();
    }

    private static Global ReadGlobalType(ModuleReader reader)
    {
        var type = ReadValueType(reader);
        var mutable = reader.Byte();
        if (mutable > 1)
            throw new InvalidDataException("WebAssembly global mutability must be zero or one.");
        return new Global(type, mutable == 1, null);
    }

    private static uint ReadLimits(ModuleReader reader, bool memory)
    {
        var flags = reader.Byte();
        if ((flags & 4) != 0)
            throw new NotSupportedException("WebAssembly memory64/table64 is not supported; expected wasm32 limits.");
        if (flags > 3 || (!memory && flags > 1) || flags == 2)
            throw new InvalidDataException("WebAssembly limits have invalid flags; shared memory must have a maximum.");
        var minimum = reader.U32();
        var maximum = (flags & 1) != 0 ? reader.U32() : uint.MaxValue;
        if (minimum > maximum || (memory && (minimum > 65536 || ((flags & 1) != 0 && maximum > 65536))))
            throw new InvalidDataException("WebAssembly limits are reversed or exceed the wasm32 memory page limit.");
        return minimum;
    }

    private static Table ReadTable(ModuleReader reader)
    {
        var type = reader.Byte();
        if (type is not (0x70 or 0x6F))
            throw new NotSupportedException("WebAssembly tables must contain funcref or externref entries.");
        return new Table(type, ReadLimits(reader, memory: false));
    }

    private static ulong ReadMemory(ModuleReader reader, ref int memories)
    {
        if (++memories != 1)
            throw new NotSupportedException("WebAssembly multi-memory modules are not supported.");
        return (ulong)ReadLimits(reader, memory: true) * 65536;
    }

    private uint? ReadConstant(ModuleReader reader, int functions, out byte type)
    {
        uint? value = null;
        switch (reader.Byte())
        {
            case 0x41: // i32.const
                type = 0x7F;
                value = unchecked((uint)reader.Signed(32));
                break;
            case 0x42: // i64.const
                type = 0x7E;
                _ = reader.Signed(64);
                break;
            case 0x43: // f32.const
                type = 0x7D;
                _ = reader.Slice(4);
                break;
            case 0x44: // f64.const
                type = 0x7C;
                _ = reader.Slice(8);
                break;
            case 0x23: // global.get
                var index = reader.U32();
                if (index >= _globals.Count || _globals[(int)index].Mutable)
                    throw new InvalidDataException("WebAssembly constant expression requires an existing immutable global.");
                var global = _globals[(int)index];
                type = global.Type;
                value = global.Value;
                break;
            case 0xD0: // ref.null
                var heapType = reader.Signed(33);
                type = heapType switch
                {
                    -16 => 0x70,
                    -17 => 0x6F,
                    >= 0 when heapType < _types.Count => throw new NotSupportedException("WebAssembly typed null references are not supported."),
                    >= -28 and <= -12 => throw new NotSupportedException("WebAssembly GC/exception null references are not supported."),
                    _ => throw new InvalidDataException($"Invalid WebAssembly reference heap type {heapType}."),
                };
                break;
            case 0xD2: // ref.func
                type = 0x70;
                value = reader.U32();
                if (value >= functions)
                    throw new InvalidDataException("WebAssembly ref.func index is out of range.");
                _referencedFunctions.Add(value.Value);
                break;
            case 0x0B:
                throw new InvalidDataException("WebAssembly constant expression cannot be empty.");
            default:
                throw new InvalidDataException("WebAssembly initializer is not a valid constant expression.");
        }
        if (reader.Byte() != 0x0B)
            throw new InvalidDataException("WebAssembly constant expression must contain a single instruction followed by end.");
        return value;
    }

    private uint ReadOffset(ModuleReader reader, int functions)
    {
        var value = ReadConstant(reader, functions, out var type);
        if (type != 0x7F)
            throw new InvalidDataException("WebAssembly segment offset must be an i32 constant expression.");
        return value ?? throw new NotSupportedException("WebAssembly segment offset depends on an imported global whose value is unavailable.");
    }

    private void ReadElements(ModuleReader reader, int functions)
    {
        var count = reader.Count();
        for (var i = 0u; i < count; i++)
        {
            var flags = reader.U32();
            if (flags > 7)
                throw new InvalidDataException($"WebAssembly element segment {i} has invalid flags {flags}.");
            if (flags is 1 or 5)
                throw new NotSupportedException(
                    "WebAssembly passive element segments require runtime table.init; supply an initialized function table."
                );
            var active = (flags & 1) == 0;
            var table = active && (flags & 2) != 0 ? reader.U32() : 0;
            var offset = active ? ReadOffset(reader, functions) : 0;
            if (active && table >= _tables.Count)
                throw new InvalidDataException("WebAssembly element segment table index is out of range.");
            var expressions = (flags & 4) != 0;
            var elementType = (byte)0x70;
            if (flags is not (0 or 4))
            {
                var encodedType = reader.Byte();
                if (expressions)
                {
                    if (encodedType is not (0x70 or 0x6F))
                        throw new NotSupportedException("WebAssembly element segment reference type is not supported.");
                    elementType = encodedType;
                }
                else if (encodedType != 0)
                    throw new InvalidDataException("WebAssembly element kind must be zero (function).");
            }
            _elementTypes.Add(elementType);
            if (active && elementType != _tables[(int)table].Type)
                throw new InvalidDataException("WebAssembly element segment type does not match its table.");
            var entries = reader.Count();
            if (active && (ulong)offset + entries > _tables[(int)table].Minimum)
                throw new InvalidDataException("WebAssembly element segment extends beyond its initial table.");
            for (var j = 0u; j < entries; j++)
            {
                uint? index;
                if (expressions)
                {
                    index = ReadConstant(reader, functions, out var type);
                    if (type != elementType)
                        throw new InvalidDataException("WebAssembly element initializer must match its segment reference type.");
                }
                else
                    index = reader.U32();
                if (index.HasValue && index.Value >= functions)
                    throw new InvalidDataException("WebAssembly element function index is out of range.");
                if (index.HasValue)
                    _referencedFunctions.Add(index.Value);
                if (active && table == 0 && elementType == 0x70)
                {
                    if (index.HasValue)
                        _table[offset + j] = index.Value;
                    else
                        _table.Remove(offset + j);
                }
            }
        }
    }

    // Bounded readers ensure malformed lengths/LEBs cannot read into the following section.
    internal sealed class ModuleReader(byte[] bytes, int start, int end)
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        internal int Position { get; private set; } = start;
        internal int End { get; } = end;
        internal bool AtEnd => Position == End;

        internal byte Byte()
        {
            if (Position >= End)
                throw new InvalidDataException("WebAssembly section, function body or LEB128 integer is truncated.");
            return bytes[Position++];
        }

        internal uint U32()
        {
            uint value = 0;
            for (var shift = 0; shift < 35; shift += 7)
            {
                var part = Byte();
                if (shift == 28 && (part & 0xF0) != 0)
                    throw new InvalidDataException("WebAssembly unsigned LEB128 integer exceeds 32 bits.");
                value |= (uint)(part & 0x7F) << shift;
                if ((part & 0x80) == 0)
                    return value;
            }
            throw new InvalidDataException("WebAssembly unsigned LEB128 integer is too long.");
        }

        internal long Signed(int bits)
        {
            ulong value = 0;
            for (var shift = 0; shift < bits; shift += 7)
            {
                var part = Byte();
                var remaining = bits - shift;
                if (remaining < 7)
                {
                    var mask = 0x7F & ~((1 << (remaining - 1)) - 1);
                    if ((part & 0x80) != 0 || ((part & mask) != 0 && (part & mask) != mask))
                        throw new InvalidDataException($"WebAssembly signed LEB128 integer exceeds {bits} bits.");
                }
                value |= (ulong)(part & 0x7F) << shift;
                if ((part & 0x80) == 0)
                {
                    if (shift + 7 < 64 && (part & 0x40) != 0)
                        value |= ulong.MaxValue << (shift + 7);
                    return bits == 32 ? unchecked((int)value) : unchecked((long)value);
                }
            }
            throw new InvalidDataException("WebAssembly signed LEB128 integer is too long.");
        }

        internal uint Count()
        {
            var count = U32();
            if (count > End - Position)
                throw new InvalidDataException("WebAssembly vector count exceeds its containing section.");
            return count;
        }

        internal ModuleReader Slice(uint length)
        {
            if (length > End - Position)
                throw new InvalidDataException("WebAssembly declared length exceeds its containing section or file.");
            var result = new ModuleReader(bytes, Position, Position + (int)length);
            Position += (int)length;
            return result;
        }

        internal ReadOnlySpan<byte> Bytes(uint length)
        {
            var slice = Slice(length);
            return bytes.AsSpan(slice.Position, (int)length);
        }

        internal string Name()
        {
            var name = Slice(U32());
            try
            {
                return StrictUtf8.GetString(bytes, name.Position, name.End - name.Position);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("WebAssembly name contains invalid UTF-8.", ex);
            }
        }

        internal void SkipRemaining() => Position = End;
    }
}
