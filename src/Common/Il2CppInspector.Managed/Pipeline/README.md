# Pipeline

`Pipeline` coordinates frontend selection, SSA analysis, managed semantic recovery and validated CIL emission across an `Il2CppInspector.Common` `TypeModel`.

## Components

- `ManagedRecoveryPipeline`:
  - `ValidateSupported(image)` selects the matching architecture frontend (`WasmFrontend` for `WasmReader`) and rejects unsupported binary formats upfront with `NotSupportedException`.
  - Keeps `Il2CppRuntimeLayout`, `MethodRecovery` and `CilMethodEmitter` scoped to a single analysis run and defaults to 8 worker threads (`DefaultMaxDegreeOfParallelism = 8`) with per-thread workspace reuse and reference-counted shared native function translation caching.
  - Preserves abstract, `PinvokeImpl` and delegate declarations. An `InternalCall` with no compiled body or a verified lookup-and-forward wrapper retains its implementation flag and has no CIL body or MethodDef RVA. An unresolved direct wrapper also qualifies when its single native call forwards the exact arguments and results of the same declaration. These declarations are counted as `NoBody`. A successfully recovered CIL implementation clears `InternalCall` so the CLR executes its body.
  - Emits validated CIL for `Complete` bodies and replaces unrecovered concrete bodies with a throw of `Il2CppInspector.DLL.Il2CppInspectorNotSupportedException` carrying the diagnostic reason.
  - `Run(...)` executes in-memory module construction and per-method recovery/emission across selected methods, reporting bounded `OperationProgress` updates and writing run summaries and diagnostics to `AnalysisLog`. `OperationCanceledException` propagates directly to the caller without being recorded as `Failed`.
  - `RecoveryHost` implements Common's `IMethodBodyRecoveryHost` so CLI and GUI hosts opt into method-body recovery via `AnalysisRequest`.
- `PipelineResult`, `MethodPipelineOutcome`, `MethodPipelineStatus` and `PipelineDiagnostic`: Represent run-level counts and per-method outcomes (`Complete`, `Partial`, `NoBody`, `Unsupported`, `Failed`) with source-address diagnostics.
