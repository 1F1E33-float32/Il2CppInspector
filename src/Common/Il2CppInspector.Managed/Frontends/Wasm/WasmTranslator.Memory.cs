using System.Collections.Immutable;
using System.Numerics;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Frontends.Wasm;

internal sealed partial class WasmTranslator
{
    private void MemoryAccess(byte opcode)
    {
        var (type, width, signed) = opcode switch
        {
            0x28 or 0x36 => (IrType.Int32, 4, false),
            0x29 or 0x37 => (IrType.Int64, 8, false),
            0x2A or 0x38 => (IrType.Float32, 4, false),
            0x2B or 0x39 => (IrType.Float64, 8, false),
            0x2C => (IrType.Int32, 1, true),
            0x2D or 0x3A => (IrType.Int32, 1, false),
            0x2E => (IrType.Int32, 2, true),
            0x2F or 0x3B => (IrType.Int32, 2, false),
            0x30 => (IrType.Int64, 1, true),
            0x31 or 0x3C => (IrType.Int64, 1, false),
            0x32 => (IrType.Int64, 2, true),
            0x33 or 0x3D => (IrType.Int64, 2, false),
            0x34 => (IrType.Int64, 4, true),
            0x35 or 0x3E => (IrType.Int64, 4, false),
            _ => throw Invalid("Unknown WebAssembly memory opcode."),
        };
        var alignment = _reader.U32();
        var offset = _reader.U32();
        if (_image.MemoryCount == 0 || alignment > BitOperations.Log2((uint)width))
            throw Invalid("Memory access requires a valid memory and alignment no larger than its natural alignment.");
        var access = new IrMemoryAccess(0, offset, alignment, width, signed);
        if (opcode < 0x36)
        {
            var pointer = Pop(IrType.Int32);
            Emit(new IrLoad(Address, access, pointer, Push(type)));
        }
        else
        {
            var value = Pop(type);
            Emit(new IrStore(Address, access, Pop(IrType.Int32), value));
        }
    }

    private uint MemoryIndex()
    {
        // Single-memory wasm32 encodes the memory immediate as a single 0x00 byte rather than LEB128.
        if (_reader.Byte() != 0 || _image.MemoryCount == 0)
            throw Invalid("Memory operation requires declared memory 0 and a single zero immediate byte.");
        return 0;
    }

    private uint TableIndex()
    {
        var index = _reader.U32();
        if (index >= _image.Tables.Count)
            throw Invalid($"Table index {index} is outside the module's tables.");
        return index;
    }

    private uint DataIndex()
    {
        var index = _reader.U32();
        if (!_image.DataCount.HasValue || index >= _image.DataCount.Value)
            throw Invalid($"Data index {index} requires a matching data-count section.");
        return index;
    }

    private uint ElementIndex()
    {
        var index = _reader.U32();
        if (index >= _image.ElementTypes.Count)
            throw Invalid($"Element index {index} is outside the module's element segments.");
        return index;
    }

    private void TableAccess(bool read)
    {
        var table = TableIndex();
        var referenceType = WasmFrontend.ValueType(_image.Tables[(int)table].Type);
        Storage(
            read ? IrStorageOperation.TableGet : IrStorageOperation.TableSet,
            table,
            0,
            read ? [IrType.Int32] : [IrType.Int32, referenceType],
            read ? [referenceType] : []
        );
    }

    private void Storage(IrStorageOperation operation, uint index, uint secondary, ImmutableArray<IrType> parameters, ImmutableArray<IrType> results)
    {
        var arguments = Pop(parameters);
        Emit(new IrStorage(Address, operation, index, secondary, arguments, [.. results.Select(Push)]));
    }

    private void Extended()
    {
        var opcode = _reader.U32();
        if (opcode < 8)
        {
            Numeric(
                new(
                    (opcode & 1) == 0 ? IrNumericOperation.SaturatingTruncateSigned : IrNumericOperation.SaturatingTruncateUnsigned,
                    (opcode & 2) == 0 ? IrType.Float32 : IrType.Float64,
                    opcode < 4 ? IrType.Int32 : IrType.Int64,
                    1
                )
            );
            return;
        }
        uint index;
        uint secondary;
        switch (opcode)
        {
            case 8:
                secondary = DataIndex();
                index = MemoryIndex();
                Storage(IrStorageOperation.MemoryInit, index, secondary, [IrType.Int32, IrType.Int32, IrType.Int32], []);
                break;
            case 9:
                Storage(IrStorageOperation.DataDrop, DataIndex(), 0, [], []);
                break;
            case 10:
                index = MemoryIndex();
                secondary = MemoryIndex();
                Storage(IrStorageOperation.MemoryCopy, index, secondary, [IrType.Int32, IrType.Int32, IrType.Int32], []);
                break;
            case 11:
                Storage(IrStorageOperation.MemoryFill, MemoryIndex(), 0, [IrType.Int32, IrType.Int32, IrType.Int32], []);
                break;
            case 12:
                secondary = ElementIndex();
                index = TableIndex();
                if (_image.Tables[(int)index].Type != _image.ElementTypes[(int)secondary])
                    throw Invalid("table.init segment and destination reference types do not match.");
                Storage(IrStorageOperation.TableInit, index, secondary, [IrType.Int32, IrType.Int32, IrType.Int32], []);
                break;
            case 13:
                Storage(IrStorageOperation.ElementDrop, ElementIndex(), 0, [], []);
                break;
            case 14:
                index = TableIndex();
                secondary = TableIndex();
                if (_image.Tables[(int)index].Type != _image.Tables[(int)secondary].Type)
                    throw Invalid("table.copy source and destination reference types do not match.");
                Storage(IrStorageOperation.TableCopy, index, secondary, [IrType.Int32, IrType.Int32, IrType.Int32], []);
                break;
            case 15:
                index = TableIndex();
                Storage(
                    IrStorageOperation.TableGrow,
                    index,
                    0,
                    [WasmFrontend.ValueType(_image.Tables[(int)index].Type), IrType.Int32],
                    [IrType.Int32]
                );
                break;
            case 16:
                Storage(IrStorageOperation.TableSize, TableIndex(), 0, [], [IrType.Int32]);
                break;
            case 17:
                index = TableIndex();
                Storage(
                    IrStorageOperation.TableFill,
                    index,
                    0,
                    [IrType.Int32, WasmFrontend.ValueType(_image.Tables[(int)index].Type), IrType.Int32],
                    []
                );
                break;
            default:
                throw new NotSupportedException($"WebAssembly extension opcode 0xFC:{opcode} is not supported by this frontend.");
        }
    }
}
