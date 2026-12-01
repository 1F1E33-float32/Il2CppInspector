using System.Collections.Immutable;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Intermediate;

/// <summary>Machine and lifted aggregate value representations within intermediate method bodies.</summary>
public enum IrType
{
    Int32,
    Int64,
    Float32,
    Float64,
    Vector128,
    FunctionReference,
    ExternalReference,
    Aggregate,
}

/// <summary>A typed, single-definition value within one method.</summary>
public readonly record struct IrValue(int Id, IrType Type);

/// <summary>A native function signature, including ABI arguments and multiple results.</summary>
public sealed record IrSignature(ImmutableArray<IrType> Parameters, ImmutableArray<IrType> Results);

/// <summary>A contiguous group of locals. Non-parameter locals start at the zero/null value of their type.</summary>
public readonly record struct IrLocalGroup(uint Start, uint Count, IrType Type, bool IsParameter);

/// <summary>A function identity in the source module, its optional code address and all associated managed methods.</summary>
public sealed record IrFunctionTarget(
    ulong Identity,
    ulong? CodeAddress,
    string ImportModule,
    string ImportName,
    ImmutableArray<MethodBase> ManagedMethods
);
