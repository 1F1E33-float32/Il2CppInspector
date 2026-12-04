# Wasm frontend

`WasmFrontend` consumes Common's `WasmReader`, with an optional existing `TypeModel`. The loader retains signatures, local declaration groups, global/table types and import names. The frontend copies one function's instruction bytes while restoring the image cursor; it does not parse module sections again.

`Translate(uint functionIndex, CancellationToken)` validates and translates a raw function. `Translate(MethodBase, CancellationToken)` additionally verifies the IL2CPP wasm32 parameter mapping. `BindParameters` associates native locals with `this`, managed arguments, an optional return buffer and the trailing `MethodInfo` argument. It handles scalar/enum/byref parameters and returns, plus scalar single-field aggregates (including nested and generic ones, while keeping C++ union and padded aggregates indirect); unsupported ABI signatures produce explicit diagnostics. Shared native code retains all associated Common method identities.

Fully shared returns place their buffer before `MethodInfo` only when their runtime storage is variable-sized. This follows the instance fields recursively: a shared `T` field changes value storage, while references, arrays, pointers and byrefs retain fixed width. Fixed-layout generic structs still use the ordinary leading aggregate return buffer or scalar single-field ABI, even when their generic arguments contain shared placeholders. Entry parameter binding and call descriptors use the same storage classification.

| File | Responsibility |
| --- | --- |
| `WasmFrontend.cs` | Public entrypoints, signatures, function/managed-method mapping and outcomes. |
| `WasmFrontend.Parameters.cs` | IL2CPP wasm32 ABI parameter bindings. |
| `WasmFrontend.Helpers.cs` | `IManagedFrontend` ABI call descriptors, indirect table lookup and symbol/structural runtime helper identification. |
| `WasmFrontend.MetadataHelpers.cs` | Structural recognition of method RGCTX initialization, cached runtime type objects, Object.GetType wrappers and compare-exchange. |
| `WasmFrontend.InternalCalls.cs` | Indexes metadata-declared InternalCall wrappers by verified cache, resolver, literal method name and native argument forwarding. |
| `WasmFrontend.ProfileExceptions.cs` | Recognizes IL2CPP profile-exception helpers formatting `Method::GetFullName` into `System.NotSupportedException`. |
| `WasmFrontend.RuntimeGlobals.cs` | Candidate scanning and SSA verification of `Il2CppDefaults` initialization, including Emscripten invoke wrappers and common corlib provenance. |
| `WasmTranslator.cs` | Bounded instruction reading, operand validation, locals, globals, constants and references. |
| `WasmTranslator.Control.cs` | Structured blocks, branches, loops, multi-value joins, direct/indirect calls and tail calls. |
| `WasmTranslator.Numeric.cs` | All scalar numeric instructions, signedness, conversions and bit reinterpretations. |
| `WasmTranslator.Memory.cs` | Load/store widths and extension, alignment, memory/table operations and bulk operations. |

The frontend implements the scalar Core instruction set, sign extension, saturating conversions, multi-value blocks, reference types, table operations, bulk memory and tail calls within the loader's supported module formats. Block types use signed 33-bit LEB128; integer immediates use bounded 32/64-bit decoding and accept valid padded encodings. Validation checks control nesting, branch depths/arity, stack types, local/global/function/type/table/memory indices, global mutability, alignment and segment references. Unreachable stack polymorphism is validated independently of executable reachability, including `br_table` targets with different types satisfied by bottom values.

The IR uses single-definition stack values and typed block parameters. Branch arguments are assigned simultaneously on the selected edge, preserving loop parameters and multi-value results. Locals remain explicit mutable slots with zero/null initialization for later SSA analysis; reads snapshot values before subsequent writes. `unreachable` emits a trap. Loads/stores retain effective-address offset, width, signed extension and alignment. Integer signedness, floating-point rounding/NaN behavior, trapping/saturating conversions, reinterpretation and memory effects are not collapsed into generic moves.

Direct function identities, tagged code addresses, linear-memory addresses and indirect-table slots remain distinct. An indirect call retains its table and expected signature for runtime null/bounds/type checks, even when the table slot is a constant. Runtime-dependent storage and calls are represented explicitly for later recovery rather than executed during translation.

`Translated` means complete native IR translation, not managed recovery. Imports and missing method bodies return `NoBody`. SIMD/relaxed SIMD, atomics, exception-handling instructions, typed function references and GC extensions return `Unsupported` with the original instruction address and no partial body. Invalid encodings or validation failures throw `InvalidDataException` naming the function and address. Cancellation propagates as `OperationCanceledException`. The frontend does not remove runtime helpers or emit CIL.

Run `--wasm-frontend` in the existing integration test runner. Optional tool, sample and specification-manifest arguments are documented in the test README. Tests execute emitted control-flow graphs, check scalar and memory semantics, compare validation/execution against standard tools and can translate every function in a supplied module.

Call ABI inference substitutes caller-owned generic parameters inside RGCTX-resolved callee types, independent of the callee's declaring type. Substitution is used only for the native ABI; managed signatures and generic field chains retain their open parameters.

`TryGetNativeBody` supplies cached simplified IR for defined targets whose function index and code address agree, with a 4 KiB native-body bound. Recovery uses this architecture-neutral entrypoint for bounded native leaf expansion.
