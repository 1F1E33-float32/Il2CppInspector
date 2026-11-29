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

    private static void ReadTag(ModuleReader reader, uint types)
    {
        if (reader.Byte() != 0)
            throw new InvalidDataException("WebAssembly exception tag has an invalid attribute; expected zero.");
        _ = TypeIndex(reader, types);
    }

    private static byte ReadValueType(ModuleReader reader)
    {
        var type = reader.Byte();
        if (type is not (0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F))
            throw new NotSupportedException($"WebAssembly value type 0x{type:X2} is not supported.");
        return type;
    }

    private static void ReadValueTypes(ModuleReader reader)
    {
        var count = reader.Count();
        for (var i = 0u; i < count; i++)
            ReadValueType(reader);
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
        var flags = reader.U32();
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

    private static uint ReadTable(ModuleReader reader)
    {
        if (reader.Byte() != 0x70)
            throw new NotSupportedException("WebAssembly tables must contain funcref entries.");
        return ReadLimits(reader, memory: false);
    }

    private static ulong ReadMemory(ModuleReader reader, ref int memories)
    {
        if (++memories != 1)
            throw new NotSupportedException("WebAssembly multi-memory modules are not supported.");
        return (ulong)ReadLimits(reader, memory: true) * 65536;
    }

    private static uint? ReadConstant(ModuleReader reader, List<Global> globals, int functions, out byte type)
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
                if (index >= globals.Count || globals[(int)index].Mutable)
                    throw new InvalidDataException("WebAssembly constant expression requires an existing immutable global.");
                var global = globals[(int)index];
                type = global.Type;
                value = global.Value;
                break;
            case 0xD0: // ref.null
                type = reader.Byte();
                if (type is not (0x70 or 0x6F))
                    throw new NotSupportedException("WebAssembly typed null references are not supported.");
                break;
            case 0xD2: // ref.func
                type = 0x70;
                value = reader.U32();
                if (value >= functions)
                    throw new InvalidDataException("WebAssembly ref.func index is out of range.");
                break;
            default:
                throw new NotSupportedException("WebAssembly initializer is not a supported constant expression.");
        }
        if (reader.Byte() != 0x0B)
            throw new NotSupportedException("WebAssembly extended constant expressions are not supported; expected end after the initializer.");
        return value;
    }

    private static uint ReadOffset(ModuleReader reader, List<Global> globals, int functions)
    {
        var value = ReadConstant(reader, globals, functions, out var type);
        if (type != 0x7F)
            throw new InvalidDataException("WebAssembly segment offset must be an i32 constant expression.");
        return value ?? throw new NotSupportedException("WebAssembly segment offset depends on an imported global whose value is unavailable.");
    }

    private void ReadElements(ModuleReader reader, List<Global> globals, List<uint> tables, int functions)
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
            var offset = active ? ReadOffset(reader, globals, functions) : 0;
            if (active && table >= tables.Count)
                throw new InvalidDataException("WebAssembly element segment table index is out of range.");
            if (active && table != 0)
                throw new NotSupportedException("WebAssembly function pointers require the primary indirect function table (table 0).");
            var expressions = (flags & 4) != 0;
            if (flags is not (0 or 4) && reader.Byte() != (expressions ? 0x70 : 0))
                throw new InvalidDataException("WebAssembly element segment must contain function references.");
            var entries = reader.Count();
            if (active && (ulong)offset + entries > tables[(int)table])
                throw new InvalidDataException("WebAssembly element segment extends beyond its initial table.");
            for (var j = 0u; j < entries; j++)
            {
                uint? index;
                if (expressions)
                {
                    index = ReadConstant(reader, globals, functions, out var type);
                    if (type != 0x70)
                        throw new InvalidDataException("WebAssembly element initializer must produce a function reference.");
                }
                else
                    index = reader.U32();
                if (index.HasValue && index.Value >= functions)
                    throw new InvalidDataException("WebAssembly element function index is out of range.");
                if (active)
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
