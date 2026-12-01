using System.Collections.Immutable;

namespace Il2CppInspector.Managed.Intermediate;

/// <summary>An edge whose arguments are assigned simultaneously to the destination block's parameters.</summary>
public sealed record IrEdge(int Target, ImmutableArray<IrValue> Arguments);

/// <summary>A basic block's final control transfer at a source image address.</summary>
public abstract record IrTerminator(ulong Address);

/// <summary>An unconditional control transfer.</summary>
public sealed record IrBranch(ulong Address, IrEdge Edge) : IrTerminator(Address);

/// <summary>A conditional transfer; a nonzero i32 condition selects WhenTrue.</summary>
public sealed record IrConditionalBranch(ulong Address, IrValue Condition, IrEdge WhenTrue, IrEdge WhenFalse) : IrTerminator(Address);

/// <summary>An unsigned, zero-based branch table with an explicit default edge.</summary>
public sealed record IrSwitch(ulong Address, IrValue Selector, ImmutableArray<IrEdge> Cases, IrEdge Default) : IrTerminator(Address);

/// <summary>Returns the native function's result tuple.</summary>
public sealed record IrReturn(ulong Address, ImmutableArray<IrValue> Values) : IrTerminator(Address);

/// <summary>A guaranteed trap; it must not become a no-op or normal return.</summary>
public sealed record IrTrap(ulong Address) : IrTerminator(Address);

/// <summary>A reachable block with typed incoming values and a final control transfer.</summary>
public sealed record IrBlock(int Id, ImmutableArray<IrValue> Parameters, ImmutableArray<IrInstruction> Instructions, IrTerminator Terminator);

/// <summary>A validated native method translation. It has not yet undergone managed semantic recovery or CIL generation.</summary>
public sealed record IrMethodBody(
    IrFunctionTarget Function,
    IrSignature Signature,
    ImmutableArray<IrLocalGroup> Locals,
    ImmutableArray<IrBlock> Blocks,
    int ValueCount
);
