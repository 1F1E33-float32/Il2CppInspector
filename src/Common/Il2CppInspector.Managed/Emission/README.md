# CIL emission

`Emission` translates recovered, typed intermediate method bodies into validated dnlib `CilBody` instances resolved against Common's module export mappings.

## Components

- `CilMethodEmitter` (`CilMethodEmitter.cs`, `CilMethodEmitter.Numeric.cs`, `CilMethodEmitter.Managed.cs`):
  - **Pre-emission gate**: Rejects any body retaining `IrUnresolvedInstruction`, `IrUnresolvedTerminator`, `IrTrap`, unlowered native memory/call instructions or `ManagedValueKind.Conflict` / raw runtime metadata pointers (`EmissionStatus.BlockedByUnresolved`).
  - **SSA lowering & local allocation**: Invokes `SsaLowerer.Lower`, propagates managed value and phi-local types across the lowered IR to a fixed point, allocates typed CIL `Local`s for segregated stack slots and lowered phi/parameter variables, and inlines single-use pure expression trees directly onto the evaluation stack when no intervening local write clobbers leaf reads.
  - **Numeric lowering**: Preserves signed/unsigned 32/64-bit arithmetic, masked `int32` shift counts, rotate sequences, branchless SWAR `PopCount`/`CountTrailingZeros`/`CountLeadingZeros`, IEEE-754 unordered-NaN floating-point comparisons, saturating float-to-integer truncations and bit-exact float/int reinterpretations.
  - **Managed lowering**: Emits field/subfield chains (`ldfld`/`ldflda`/`stfld`/`ldsfld`/`ldsflda`/`stsfld`), indirect and byref accesses (`ldind.*`/`ldobj`/`stind.*`/`stobj`/`initobj`), unaligned raw byte fills (`initblk`), single- and multi-dimensional arrays, `newobj`, `RuntimeHelpers.GetUninitializedObject`, `dup`+`ldvirtftn`/`ldftn` delegate construction, `box`/`unbox`/`unbox.any`, `isinst`/`castclass`, `ldtoken` and `Type.GetTypeFromHandle`, `RuntimeHelpers.RunClassConstructor`, direct/virtual/interface/constrained/tail calls, and explicit/runtime exceptions, plus wasm32 single-element scalar struct wrap/unwrap coercions.
- `CilBodyValidator`: Performs forward data-flow verification over emitted CIL instructions, checking local/parameter/token operands, branch and switch targets, exception-handler boundaries and `leave`/`endfinally` rules, `constrained.`/`tail.` prefixes, generic type/method signature substitution, evaluation-stack height and slot-type consistency across control-flow joins, return arity/type compatibility and `MaxStack` calculation before `EmissionStatus.Emitted` is reported.
- `EmissionResult`: Pairs `EmissionStatus` (`Emitted`, `BlockedByUnresolved`, `Unsupported`, `ValidationFailed`) with the validated `CilBody` (non-null only when `Emitted`) and structured `EmissionDiagnostic` entries.

## Assembly Export Integration

`AssemblyShims` in `Il2CppInspector.Common/Outputs/AssemblyShims.cs` owns `.NET` module creation, open/instantiated generic `MemberRef`/`MethodSpec` resolution and DLL serialization, exposing `IAssemblyModuleResolver` and consuming `IMethodBodyProvider` without referencing `Il2CppInspector.Managed`.

`IrMemoryCopy` emits directional byte loops with an unsigned byte count. Both endpoints remain managed byrefs or native pointers throughout the loop; transient address comparisons select the direction without losing GC tracking. Zero-length copies do not dereference either endpoint. Void-pointer locals use `void*`, since a CLR `void&` local is not valid.
