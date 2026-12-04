# Analysis

Operate on the shared intermediate representation to construct control-flow graphs, compute dominance and post-dominance, build pruned block-parameter SSA, track definitions/uses and validate value flow across blocks.

| Subdirectory | Responsibility |
| --- | --- |
| `ControlFlow/` | `ControlFlowGraph`, `DominatorTree`, `PostDominatorTree`, natural loops, `IrVerifier` and `CfgSimplifier`. |
| `Ssa/` | `DefUseIndex`, liveness-pruned `SsaBuilder` and interference-checked `SsaLowerer`. |
| `DataFlow/` | Monotone `DataFlowSolver`, `LivenessAnalysis`, `ConstantEvaluator`, `SparseConstantPropagation`, `KnownBitsAnalysis` and `AddressAnalysis`. |
| `Simplification/` | `InstructionSimplifier`, dominator-scoped value numbering, linear worklist `DeadCodeEliminator` and fixed-point `MethodSimplifier`. |

`MethodAnalysis` coordinates SSA construction, fixed-point simplification, lazy analysis queries for `Recovery`, and SSA lowering for `Emission`. All transformations operate on frontend-supplied IR semantics rather than architecture opcodes, preserving side effects, memory widths, floating-point bit patterns and trapping operations. `SsaLowerer` coalesces non-interfering block-parameter equivalence classes, splits critical edges when required and decomposes simultaneous edge copy cycles so lowered local reads are never clobbered while live.

Packed integer projections discard an OR operand only when known-zero bits prove that it cannot contribute to the retained word. Matching left and unsigned-right shifts preserve the low-bit mask and the IR's masked shift count; signed extensions cannot silently become unsigned word packing.
