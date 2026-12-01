using System.Collections.Immutable;
using dnlib.DotNet.Emit;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Pipeline;

/// <summary>End-to-end recovery and CIL emission status of a single method.</summary>
public enum MethodPipelineStatus
{
    Complete,
    Partial,
    NoBody,
    Unsupported,
    Failed,
}

/// <summary>Associates an unsupported, unresolved or validation diagnostic with its method and binary address.</summary>
public sealed record PipelineDiagnostic(MethodBase Method, ulong Address, string Message);

/// <summary>Per-method outcome produced by <see cref="ManagedRecoveryPipeline"/>, carrying a validated <see cref="CilBody"/> only when <see cref="MethodPipelineStatus.Complete"/>.</summary>
public sealed record MethodPipelineOutcome(
    MethodBase Method,
    MethodPipelineStatus Status,
    CilBody Body,
    ImmutableArray<PipelineDiagnostic> Diagnostics
);

/// <summary>Aggregated outcomes and status counts across a single <see cref="ManagedRecoveryPipeline"/> run.</summary>
public sealed record PipelineResult(
    ImmutableArray<MethodPipelineOutcome> Outcomes,
    int CompleteCount,
    int PartialCount,
    int NoBodyCount,
    int UnsupportedCount,
    int FailedCount
);
