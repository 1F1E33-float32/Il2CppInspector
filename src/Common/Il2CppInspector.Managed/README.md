# Il2CppInspector.Managed

Framework for recovering managed method bodies from IL2CPP binaries. The Wasm frontend translates loaded wasm32 functions into typed intermediate method bodies, `Analysis` provides control-flow, dominance, pruned block-parameter SSA, monotone data flow, fixed-point simplification and SSA lowering, `Recovery` reconstructs typed managed operations using Common's `TypeModel`, metadata usages and runtime structure layouts, `Emission` lowers recovered IR into validated dnlib CIL bodies, and `Pipeline` coordinates per-method recovery, diagnostics, progress and host integration.

The project references `Il2CppInspector.Common` and inherits the repository's .NET SDK settings. Common owns binary/metadata loading, registration discovery, reflection types and existing exports. Managed consumes those models; Common does not reference Managed. CLI (`-t RecoverIL`) and GUI (`RecoverIL` output target, mutually exclusive with `IDA`, `Ghidra`, `BinaryNinja` and `Debug`) wire `ManagedRecoveryPipeline.RecoveryHost` into `AnalysisRequest.MethodBodyRecovery`, exporting recovered assemblies into `ManagedDll/` through Common's `IMethodBodyProvider` and `IAssemblyModuleResolver` contracts.

The method flow is:

```text
Common: loaded image + TypeModel + MethodBase
    -> Frontends: architecture instructions and calling convention
    -> Intermediate: shared method representation
    -> Analysis: control flow, SSA and data flow
    -> Recovery: managed types, fields, calls and runtime semantics
    -> Emission: validated CIL method body
    -> existing assembly export
```

`Pipeline` coordinates these stages, their diagnostics, progress and cancellation. Analysis and recovery repeat selected passes until the relevant data flow and type information stabilizes.

| Directory | Responsibility |
| --- | --- |
| [Pipeline](Pipeline/README.md) | Method selection, stage ordering, host contract wiring and recovery results. |
| [Frontends](Frontends/README.md) | Architecture-specific instruction decoding and translation; Wasm first. |
| [Intermediate](Intermediate/README.md) | Shared instructions, values, operands and source locations. |
| [Analysis](Analysis/README.md) | Control-flow graphs, SSA, data flow and simplification. |
| [Recovery](Recovery/README.md) | Reconstruct managed operations using Common's metadata and type model. |
| [Emission](Emission/README.md) | Generate and validate CIL using the existing dnlib assembly export model. |

Keep decoding and calling-convention differences in the frontends so later architectures can share analysis, recovery and emission. Preserve integer widths, signedness, floating-point operations, conversions and memory-access sizes in the intermediate representation. Reuse Common's type/member identities rather than creating a second reflection model.

Recovery and pipeline results distinguish complete recovery, partial recovery, missing bodies (`NoBody`), unsupported input and failure. A placeholder body or a method containing unresolved operations never counts as complete recovery; during `ManagedDll/` export, concrete methods that cannot be completely recovered emit `throw new Il2CppInspector.DLL.Il2CppInspectorNotSupportedException(...)` carrying the status and diagnostic reason rather than silent default stubs. Unknown instructions retain diagnostics and block complete CIL emission rather than disappearing from the method.

`WasmFrontend.Translate(functionIndex)` translates raw module functions; supplying the existing `TypeModel` also enables `Translate(method)` and `BindParameters(method)`. `TranslationResult` distinguishes translated bodies, imports/missing bodies and unsupported features.

Open generic pointer arithmetic retains its unit explicitly. `UnsafeIntrinsicRecoverer` checks the `Unsafe.Add`/`Subtract` and byte-offset contracts against the compiled affine expression, then emits `IrPointerOffset`; element offsets use `sizeof(T)` during CIL emission and byte offsets remain unscaled. Other numeric operations on open generic storage remain partial until their specialization can be proved safe.

Exact runtime class comparisons recover as `Object.GetType()` compared with a type token, preserving exact equality for unsealed types. The `GetType()` call stays at the original object-header load so null exceptions retain their order relative to side effects.

Array address recovery accepts unscaled base-plus-index expressions only with an array base and scalar index established by managed type propagation, including commuted additions. Delegate thunk recovery verifies `invoke_impl`, `method_code` and `method` on the same delegate instance and checks the complete native ABI before restoring `Invoke`. Dead thunk field reads are removed only when the recovered invocation preserves their null-dereference ordering.

Wide reads from byte arrays reconstruct only the requested little-endian byte range with explicit sign extension and floating-point bit reinterpretation. Packed multi-field scalar transfers (2, 4 or 8 bytes) split into exact scalar-field coverage; reference fields and uncovered ExplicitLayout bytes are not reinterpreted, while proven unoccupied alignment padding on SequentialLayout structs elides cleanly. Emscripten stack offsets encoded with bitwise OR become additions only within the ABI alignment mask and only where the original offset proves those bits zero.

Exact array-allocation provenance permits element-class recovery without confusing a covariant array parameter with an exact runtime array type. Assignable type checks preserve the source object/null, and dominated repeated branch conditions prune impossible exits without removing block effects. Address joins materialize static first-field addresses; by-value aggregate parameters that join pointers receive a managed local copy during ABI lowering.

Packed projections preserve raw copy patterns until the existing aggregate and stack recovery passes can determine complete storage types. Address joins prefer the smallest compatible storage type, and read-only joins of incompatible reference `ByRef` addresses hoist dereferences onto incoming edges so covariant object references join cleanly; unresolved specialization of a generic value into concrete local storage remains Partial rather than entering CIL emission. Live generic type conflicts are also rejected before canonical candidate selection, allowing other compiled instantiations to be tried.

Runtime exception factories that construct and return `System.Exception` subclasses by corlib namespace, name and optional UTF-8 message literal lift to typed `newobj` allocations before `throw`, while single-block `[DllImport]` P/Invoke wrappers participate alongside `[MethodImpl(InternalCall)]` thunks as managed call boundaries. Dominated exact value-type checks supply unboxing types on the proven non-null branch, inlined `ArrayTypeMismatchException` element checks preceding `stelem` fold into the array store's runtime check, and zero or byte-valued `memset` slices on single-dimensional arrays recover to `Array.Clear` or `Array.Fill<T>`. Shadow-stack segregation tracks exact byte ranges and aggregate types across `memcpy`/`memset`, refusing to strip frame pointer updates if any unmapped stack address escapes, and aggregate copy recovery handles multi-destination fan-out and local-versus-nonlocal disjoint storage.

Thread-static field storage (`il2cpp_codegen_get_thread_static_data` via `Il2CppClass_1.thread_static_fields_offset`) computes sequential TLS layouts distinct from `static_fields` and sweeps dead TLS base lookups once loads and stores resolve. Branchless `IrSelect`/equality class-hierarchy checks and inline interface table searches iterate to a fixed point with refreshed type propagation, constant `MethodInfo` header loads fold through sparse constant propagation so inlined `System.Delegate` field initializations collapse into `IrNewDelegate`, coalesced wide primitive stores split across 1D array elements, and conflicting scalar-versus-struct block parameters unpack packable struct fields along incoming edges.

Shared slow-path static-constructor and metadata-initialization guards fold when incoming edges preserve matching target flags and arguments, while dead unreferenced object-header loads lower to explicit null-check branches at their original position when non-null provenance is not already proven. Constructed generic virtual calls (`ResolveGenericVirtualMethod`), runtime-sized shared-generic `memmove` field transfers, packed `Span<T>`/`ReadOnlySpan<T>` constructions across branches, layout-verified embedded/array/static-field struct chunk copies, profile-exception `NotSupportedException` helpers, and verified `InternalCall` lookup-or-forwarding runtime declarations (`NoBody` with zero MethodDef RVA) all recover with preserved evaluation and exception ordering.
