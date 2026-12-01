using System.Collections.Immutable;
using dnlib.DotNet.Emit;

namespace Il2CppInspector.Managed.Emission;

/// <summary>Outcome of translating a recovered method body into validated dnlib CIL.</summary>
public enum EmissionStatus
{
    Emitted,
    BlockedByUnresolved,
    Unsupported,
    ValidationFailed,
}

/// <summary>Describes an unresolved IR construct, unsupported CIL operation or bytecode validation error at a binary address.</summary>
public sealed record EmissionDiagnostic(ulong Address, string Message);

/// <summary>Result of emitting and validating CIL for a single recovered method body.</summary>
public sealed record EmissionResult(EmissionStatus Status, CilBody Body, ImmutableArray<EmissionDiagnostic> Diagnostics);
