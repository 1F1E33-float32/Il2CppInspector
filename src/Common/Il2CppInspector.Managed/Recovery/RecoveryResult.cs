using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery;

/// <summary>Distinguishes complete managed recovery from partial, missing, unsupported or failed outcomes.</summary>
public enum RecoveryStatus
{
    Complete,
    Partial,
    NoBody,
    Unsupported,
    Failed,
}

/// <summary>Describes an unrecovered instruction, unsupported ABI signature or recovery failure at a binary address.</summary>
public sealed record RecoveryDiagnostic(ulong Address, string Message);

/// <summary>Maps an entry block parameter in a recovered body to its managed receiver or declared parameter.</summary>
public sealed record ManagedParameter(int ParameterIndex, bool IsThis, TypeInfo ParameterType, IrValue Value);

/// <summary>Describes a segregated stack local. ByteSize is zero when an open generic type determines its size at runtime.</summary>
public sealed record ManagedLocalSlot(int SlotIndex, int FrameOffset, int ByteSize, TypeInfo SlotType, bool AddressTaken, int FrameId = 0);

/// <summary>Holds a recovered SSA method body together with its managed signature, local slots and inferred value types.</summary>
public sealed record RecoveredMethodBody(
    MethodBase Method,
    IrMethodBody Body,
    TypeInfo ReturnType,
    ImmutableArray<ManagedParameter> Parameters,
    ImmutableArray<ManagedLocalSlot> LocalSlots,
    ImmutableArray<ManagedValueType> ValueTypes
);

/// <summary>Result of running managed semantic recovery on a single method.</summary>
public sealed record RecoveryResult(RecoveryStatus Status, RecoveredMethodBody Body, ImmutableArray<RecoveryDiagnostic> Diagnostics);
