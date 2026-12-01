using System.Collections.Immutable;

namespace Il2CppInspector.Managed.Intermediate;

/// <summary>An operation at a source image address. Operations remain in execution order, including memory and call effects.</summary>
public abstract record IrInstruction(ulong Address);

/// <summary>A literal's exact bits, preserving negative zero and NaN payloads; reference literals represent null.</summary>
public sealed record IrConstant(ulong Address, IrValue Result, ulong Bits) : IrInstruction(Address);

/// <summary>A scalar operation; trapping arithmetic and conversions retain their native semantics.</summary>
public sealed record IrNumeric(ulong Address, IrNumericOperation Operation, ImmutableArray<IrValue> Inputs, IrValue Result) : IrInstruction(Address);

/// <summary>Selects the first value when the i32 condition is nonzero. Both values have already been evaluated.</summary>
public sealed record IrSelect(ulong Address, IrValue Condition, IrValue WhenTrue, IrValue WhenFalse, IrValue Result) : IrInstruction(Address);

/// <summary>Reads a mutable local into a fresh value, snapshotting it before subsequent writes.</summary>
public sealed record IrLocalRead(ulong Address, uint Index, IrValue Result) : IrInstruction(Address);

/// <summary>Writes a local; local SSA construction is deferred to analysis.</summary>
public sealed record IrLocalWrite(ulong Address, uint Index, IrValue Value) : IrInstruction(Address);

/// <summary>Reads a source module global. Its value can be supplied by the runtime.</summary>
public sealed record IrGlobalRead(ulong Address, uint Index, IrValue Result) : IrInstruction(Address);

/// <summary>Writes a mutable source module global.</summary>
public sealed record IrGlobalWrite(ulong Address, uint Index, IrValue Value) : IrInstruction(Address);

/// <summary>A memory access with an unsigned address-plus-offset calculation, byte width and alignment hint.</summary>
public readonly record struct IrMemoryAccess(uint MemoryIndex, uint Offset, uint AlignmentLog2, int Width, bool SignExtend);

/// <summary>A bounds-checked, little-endian linear-memory load, with explicit widening behavior.</summary>
public sealed record IrLoad(ulong Address, IrMemoryAccess Access, IrValue Pointer, IrValue Result) : IrInstruction(Address);

/// <summary>A bounds-checked, little-endian store of the low Access.Width bytes of Value.</summary>
public sealed record IrStore(ulong Address, IrMemoryAccess Access, IrValue Pointer, IrValue Value) : IrInstruction(Address);

/// <summary>A direct call retaining its native signature, arguments and optional tail-call requirement.</summary>
public sealed record IrDirectCall(
    ulong Address,
    IrFunctionTarget Target,
    IrSignature Signature,
    ImmutableArray<IrValue> Arguments,
    ImmutableArray<IrValue> Results,
    bool IsTailCall
) : IrInstruction(Address);

/// <summary>A checked table call. The runtime table slot stays distinct from a direct function identity.</summary>
public sealed record IrIndirectCall(
    ulong Address,
    uint TableIndex,
    IrValue Slot,
    IrSignature Signature,
    ImmutableArray<IrValue> Arguments,
    ImmutableArray<IrValue> Results,
    bool IsTailCall
) : IrInstruction(Address);

/// <summary>Creates a non-null function reference without converting it to a linear-memory address.</summary>
public sealed record IrFunctionAddress(ulong Address, IrFunctionTarget Target, IrValue Result) : IrInstruction(Address);

/// <summary>Checks a reference for null.</summary>
public sealed record IrIsNull(ulong Address, IrValue Reference, IrValue Result) : IrInstruction(Address);

/// <summary>Module storage operations with their original bounds/trap, growth and overlap semantics.</summary>
public enum IrStorageOperation
{
    MemorySize,
    MemoryGrow,
    MemoryInit,
    DataDrop,
    MemoryCopy,
    MemoryFill,
    TableGet,
    TableSet,
    TableInit,
    ElementDrop,
    TableCopy,
    TableGrow,
    TableSize,
    TableFill,
}

/// <summary>
/// A storage intrinsic. Index selects the memory/table (or dropped segment); SecondaryIndex selects
/// the source memory/table or initialization segment. Arguments follow source-language order.
/// </summary>
public sealed record IrStorage(
    ulong Address,
    IrStorageOperation Operation,
    uint Index,
    uint SecondaryIndex,
    ImmutableArray<IrValue> Arguments,
    ImmutableArray<IrValue> Results
) : IrInstruction(Address);
