using System.Collections.Immutable;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Il2CppInspector.Analysis;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Outputs;
using Il2CppInspector.Reflection;
using MethodAttributes = System.Reflection.MethodAttributes;
using MethodImplAttributes = System.Reflection.MethodImplAttributes;

namespace Il2CppInspector.Managed.Pipeline;

/// <summary>Coordinates frontend selection, SSA analysis, managed semantic recovery and validated CIL emission across a <see cref="TypeModel"/>.</summary>
public sealed class ManagedRecoveryPipeline
{
    /// <summary>Default worker thread count used for parallel method-body recovery and CIL emission.</summary>
    public const int DefaultMaxDegreeOfParallelism = 8;

    /// <summary>Shared host adapter passed to <see cref="AnalysisRequest.MethodBodyRecovery"/> by CLI and GUI hosts.</summary>
    public static IMethodBodyRecoveryHost RecoveryHost { get; } = new HostAdapter();

    [ThreadStatic]
    private static ReasonFormattingBuffer s_reasonBuffer;

    private sealed class ReasonFormattingBuffer
    {
        public readonly StringBuilder Builder = new(256);
        public readonly HashSet<string> Seen = new(StringComparer.Ordinal);
    }

    private readonly TypeModel _typeModel;
    private readonly MethodRecovery _recovery;
    private readonly CilMethodEmitter _emitter;
    private readonly Lock _outcomeGate = new();
    private readonly List<MethodPipelineOutcome> _outcomes = [];
    private readonly List<(MethodPipelineStatus Status, PipelineDiagnostic Diagnostic)> _sampleDiagnostics = [];
    private int _completeCount;
    private int _partialCount;
    private int _noBodyCount;
    private int _unsupportedCount;
    private int _failedCount;

    /// <summary>Maximum number of concurrent worker threads used during recovery and emission.</summary>
    public int MaxDegreeOfParallelism { get; }

    public ManagedRecoveryPipeline(
        TypeModel model,
        IManagedFrontend frontend = null,
        Il2CppRuntimeLayout layout = null,
        int maxDegreeOfParallelism = DefaultMaxDegreeOfParallelism
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);
        _typeModel = model;
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
        var resolvedFrontend = frontend ?? CreateFrontend(model);
        var resolvedLayout = layout ?? new Il2CppRuntimeLayout(model);
        _recovery = new MethodRecovery(resolvedFrontend, resolvedLayout);
        _emitter = new CilMethodEmitter(resolvedLayout);
    }

    /// <summary>Validates that <paramref name="image"/> is supported for managed method-body recovery.</summary>
    public static void ValidateSupported(IFileFormatStream image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is not WasmReader)
        {
            throw new NotSupportedException(
                $"Managed method-body recovery does not support binary format {image.Format} ({image.Arch}); supply a WebAssembly (.wasm) binary."
            );
        }
    }

    /// <summary>Runs the complete recovery and CIL emission pipeline in memory across matching methods in <see cref="TypeModel"/>.</summary>
    public PipelineResult Run(
        Func<MethodBase, bool> methodFilter = null,
        Action<OperationProgress> progress = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ResetCounters();

        var candidates = _typeModel.MethodsByDefinitionIndex.Where(m => m is not null && (methodFilter is null || methodFilter(m))).ToHashSet();
        _recovery.PrepareSharedTranslations(candidates);
        var total = candidates.Count;
        var completed = 0;
        var progressGate = new Lock();

        void Report(int current, string detail)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(new OperationProgress("Recovering method bodies", current, total, detail));
        }

        lock (progressGate)
            Report(0, "Preparing modules");

        using (
            var provider = new PipelineBodyProvider(
                this,
                candidates.Contains,
                method =>
                {
                    lock (progressGate)
                    {
                        completed++;
                        Report(completed, $"{method.DeclaringType.FullName}.{method.Name}");
                    }
                },
                cancellationToken,
                retainOutcomes: true,
                logSummaryOnDispose: false
            )
        )
        {
            var shims = new AssemblyShims(_typeModel) { SuppressMetadata = true, BodyProvider = provider };
            _ = shims.BuildModules();
        }

        lock (progressGate)
            Report(total, "done");

        var result = GetResult();
        WriteSummaryToLog(
            result.CompleteCount,
            result.PartialCount,
            result.UnsupportedCount,
            result.NoBodyCount,
            result.FailedCount,
            _sampleDiagnostics
        );
        return result;
    }

    private void ResetCounters()
    {
        lock (_outcomeGate)
        {
            _outcomes.Clear();
            _sampleDiagnostics.Clear();
        }
        _completeCount = 0;
        _partialCount = 0;
        _noBodyCount = 0;
        _unsupportedCount = 0;
        _failedCount = 0;
    }

    private static IManagedFrontend CreateFrontend(TypeModel model)
    {
        ValidateSupported(model.Package.BinaryImage);
        return new WasmFrontend((WasmReader)model.Package.BinaryImage, model);
    }

    private MethodPipelineOutcome ProcessMethod(
        MethodBase method,
        MethodDef destinationMethod,
        IAssemblyModuleResolver resolver,
        bool retainOutcomes,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (
            method.IsAbstract
            || (method.Attributes & MethodAttributes.PinvokeImpl) != 0
            || method.DeclaringType.BaseType?.FullName == "System.MulticastDelegate"
        )
        {
            return RecordOutcome(new(method, MethodPipelineStatus.NoBody, null, []), retainOutcomes);
        }

        var recoveryResult = _recovery.Recover(method, cancellationToken);
        switch (recoveryResult.Status)
        {
            case RecoveryStatus.NoBody:
                // An InternalCall declaration is implemented by the runtime and has a zero MethodDef RVA.
                if (destinationMethod.IsInternalCall)
                    destinationMethod.Body = null;
                return RecordOutcome(
                    new(method, MethodPipelineStatus.NoBody, null, MapRecoveryDiagnostics(method, recoveryResult.Diagnostics)),
                    retainOutcomes
                );

            case RecoveryStatus.Unsupported:
                return RecordOutcome(
                    new(method, MethodPipelineStatus.Unsupported, null, MapRecoveryDiagnostics(method, recoveryResult.Diagnostics)),
                    retainOutcomes
                );

            case RecoveryStatus.Failed:
                return RecordOutcome(
                    new(method, MethodPipelineStatus.Failed, null, MapRecoveryDiagnostics(method, recoveryResult.Diagnostics)),
                    retainOutcomes
                );

            case RecoveryStatus.Partial:
                return RecordOutcome(
                    new(method, MethodPipelineStatus.Partial, null, MapRecoveryDiagnostics(method, recoveryResult.Diagnostics)),
                    retainOutcomes
                );

            case RecoveryStatus.Complete:
                var emission = _emitter.Emit(recoveryResult.Body, destinationMethod, resolver, cancellationToken);
                if (emission.Status == EmissionStatus.Emitted)
                {
                    // A recovered implementation is executable CIL. Retaining the
                    // runtime declaration flag would make the CLR ignore its body.
                    destinationMethod.IsInternalCall = false;
                    return RecordOutcome(new(method, MethodPipelineStatus.Complete, emission.Body, []), retainOutcomes);
                }
                return emission.Status switch
                {
                    EmissionStatus.BlockedByUnresolved => RecordOutcome(
                        new(method, MethodPipelineStatus.Partial, null, MapEmissionDiagnostics(method, emission.Diagnostics)),
                        retainOutcomes
                    ),
                    EmissionStatus.Unsupported => RecordOutcome(
                        new(method, MethodPipelineStatus.Unsupported, null, MapEmissionDiagnostics(method, emission.Diagnostics)),
                        retainOutcomes
                    ),
                    _ => RecordOutcome(
                        new(method, MethodPipelineStatus.Failed, null, MapEmissionDiagnostics(method, emission.Diagnostics)),
                        retainOutcomes
                    ),
                };

            default:
                return RecordOutcome(new(method, MethodPipelineStatus.Failed, null, []), retainOutcomes);
        }
    }

    private PipelineResult GetResult()
    {
        ImmutableArray<MethodPipelineOutcome> ordered;
        lock (_outcomeGate)
            ordered = [.. _outcomes.OrderBy(static o => o.Method.Index)];
        return new(ordered, _completeCount, _partialCount, _noBodyCount, _unsupportedCount, _failedCount);
    }

    private static void WriteSummaryToLog(
        int completeCount,
        int partialCount,
        int unsupportedCount,
        int noBodyCount,
        int failedCount,
        IReadOnlyList<(MethodPipelineStatus Status, PipelineDiagnostic Diagnostic)> sampleDiagnostics
    )
    {
        AnalysisLog.WriteLine(
            $"Method recovery: {completeCount} complete, {partialCount} partial, {unsupportedCount} unsupported, {noBodyCount} without body, {failedCount} failed."
        );
        foreach (var (status, diag) in sampleDiagnostics)
        {
            AnalysisLog.WriteLine($"  [{status}] {diag.Method.DeclaringType.FullName}.{diag.Method.Name} @ 0x{diag.Address:X}: {diag.Message}");
        }
    }

    private MethodPipelineOutcome RecordOutcome(MethodPipelineOutcome outcome, bool retainOutcomes)
    {
        switch (outcome.Status)
        {
            case MethodPipelineStatus.Complete:
                Interlocked.Increment(ref _completeCount);
                break;
            case MethodPipelineStatus.Partial:
                Interlocked.Increment(ref _partialCount);
                break;
            case MethodPipelineStatus.NoBody:
                Interlocked.Increment(ref _noBodyCount);
                break;
            case MethodPipelineStatus.Unsupported:
                Interlocked.Increment(ref _unsupportedCount);
                break;
            case MethodPipelineStatus.Failed:
                Interlocked.Increment(ref _failedCount);
                break;
        }

        if (retainOutcomes || (outcome.Status is MethodPipelineStatus.Unsupported or MethodPipelineStatus.Failed && !outcome.Diagnostics.IsEmpty))
        {
            lock (_outcomeGate)
            {
                if (retainOutcomes)
                    _outcomes.Add(outcome);
                if (outcome.Status is MethodPipelineStatus.Unsupported or MethodPipelineStatus.Failed && _sampleDiagnostics.Count < 25)
                {
                    foreach (var diag in outcome.Diagnostics)
                    {
                        if (_sampleDiagnostics.Count >= 25)
                            break;
                        _sampleDiagnostics.Add((outcome.Status, diag));
                    }
                }
            }
        }

        return outcome;
    }

    private static string FormatUnsupportedReason(MethodPipelineOutcome outcome)
    {
        if (outcome.Diagnostics.IsEmpty)
        {
            var fallback = outcome.Status switch
            {
                MethodPipelineStatus.NoBody when (outcome.Method.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0 =>
                    "InternalCall method has no compiled WebAssembly body in the binary.",
                MethodPipelineStatus.NoBody when (outcome.Method.MethodImplementationFlags & MethodImplAttributes.Runtime) != 0 =>
                    "Runtime-implemented method has no compiled WebAssembly body in the binary.",
                MethodPipelineStatus.NoBody => "Method has no native code address in the binary (stripped or unreferenced).",
                MethodPipelineStatus.Unsupported => "Method uses constructs not supported by Il2CppInspector.",
                MethodPipelineStatus.Partial => "Method contains unrecovered native operations.",
                _ => "Method body recovery failed.",
            };
            return $"[{outcome.Status}] {fallback}";
        }

        if (outcome.Diagnostics.Length == 1)
            return $"[{outcome.Status}] {outcome.Diagnostics[0].Message}";

        var buf = s_reasonBuffer ??= new();
        buf.Builder.Clear();
        buf.Seen.Clear();
        buf.Builder.Append('[').Append(outcome.Status).Append("] ");

        var shown = 0;
        for (var i = 0; i < outcome.Diagnostics.Length; i++)
        {
            var msg = outcome.Diagnostics[i].Message;
            if (!buf.Seen.Add(msg))
                continue;
            if (shown < 3)
            {
                if (shown > 0)
                    buf.Builder.Append(" | ");
                buf.Builder.Append(msg);
                shown++;
            }
        }

        var extra = outcome.Diagnostics.Length - shown;
        if (extra > 0)
            buf.Builder.Append(" (+").Append(extra).Append(" more)");

        return buf.Builder.ToString();
    }

    private static ImmutableArray<PipelineDiagnostic> MapRecoveryDiagnostics(MethodBase method, ImmutableArray<RecoveryDiagnostic> diagnostics) =>
        diagnostics.IsEmpty ? [] : [.. diagnostics.Select(d => new PipelineDiagnostic(method, d.Address, d.Message))];

    private static ImmutableArray<PipelineDiagnostic> MapEmissionDiagnostics(MethodBase method, ImmutableArray<EmissionDiagnostic> diagnostics) =>
        diagnostics.IsEmpty ? [] : [.. diagnostics.Select(d => new PipelineDiagnostic(method, d.Address, d.Message))];

    private sealed class PipelineBodyProvider(
        ManagedRecoveryPipeline pipeline,
        Func<MethodBase, bool> filter,
        Action<MethodBase> onProcessed,
        CancellationToken cancellationToken,
        bool retainOutcomes,
        bool logSummaryOnDispose
    ) : IMethodBodyProvider
    {
        public int MaxDegreeOfParallelism => pipeline.MaxDegreeOfParallelism;

        public CilBody TryCreateBody(MethodBase method, MethodDef destinationMethod, IAssemblyModuleResolver resolver)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (filter is not null && !filter(method))
                return null;
            var outcome = pipeline.ProcessMethod(method, destinationMethod, resolver, retainOutcomes, cancellationToken);
            onProcessed?.Invoke(method);
            if (outcome.Status == MethodPipelineStatus.Complete)
                return outcome.Body;
            return destinationMethod?.Body is not null ? resolver.CreateUnsupportedBody(FormatUnsupportedReason(outcome)) : null;
        }

        public void Dispose()
        {
            if (logSummaryOnDispose)
            {
                List<(MethodPipelineStatus Status, PipelineDiagnostic Diagnostic)> samples;
                lock (pipeline._outcomeGate)
                    samples = [.. pipeline._sampleDiagnostics];
                WriteSummaryToLog(
                    pipeline._completeCount,
                    pipeline._partialCount,
                    pipeline._unsupportedCount,
                    pipeline._noBodyCount,
                    pipeline._failedCount,
                    samples
                );
            }
        }
    }

    private sealed class HostAdapter : IMethodBodyRecoveryHost
    {
        public void ValidateSupported(IFileFormatStream image) => ManagedRecoveryPipeline.ValidateSupported(image);

        public IMethodBodyProvider CreateProvider(TypeModel model, CancellationToken cancellationToken)
        {
            var pipeline = new ManagedRecoveryPipeline(model);
            pipeline._recovery.PrepareSharedTranslations(model.MethodsByDefinitionIndex);
            return new PipelineBodyProvider(
                pipeline,
                filter: null,
                onProcessed: null,
                cancellationToken,
                retainOutcomes: false,
                logSummaryOnDispose: true
            );
        }
    }
}
