using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis.Simplification;

/// <summary>
/// Coordinates sparse conditional constant propagation, CFG canonicalization, known-bits propagation,
/// instruction simplification, dominator-scoped value numbering and dead-code elimination to a fixed point.
/// </summary>
public static class MethodSimplifier
{
    /// <summary>Promotes locals to SSA if required and runs bounded fixed-point simplification while preserving native semantics.</summary>
    public static IrMethodBody Simplify(IrMethodBody body, int maxIterations = 8, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        cancellationToken.ThrowIfCancellationRequested();

        var current = SsaBuilder.IsInSsaForm(body)
            ? CfgSimplifier.Simplify(body, cancellationToken: cancellationToken)
            : SsaBuilder.Build(body, cancellationToken);

        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var changed = false;

            var cfg = new ControlFlowGraph(current);
            var defUse = new DefUseIndex(current);
            var sccp = SparseConstantPropagation.Analyze(cfg, defUse, cancellationToken);

            current = InstructionSimplifier.MaterializeConstants(current, sccp, out var constantsMaterialized);
            changed |= constantsMaterialized;

            var beforeCfg = current;
            current = CfgSimplifier.Simplify(current, sccp.TryGetConstant, cancellationToken);
            changed |= !ReferenceEquals(current, beforeCfg) && !BlocksEqual(current, beforeCfg);

            current = InstructionSimplifier.FoldTrivialBlockParameters(current, out var phisFolded);
            changed |= phisFolded;

            cfg = new ControlFlowGraph(current);
            var knownBits = KnownBitsAnalysis.Analyze(cfg, cancellationToken: cancellationToken);
            current = InstructionSimplifier.Simplify(current, knownBits, out var instSimplified, cancellationToken);
            changed |= instSimplified;

            var beforeDce = current;
            current = DeadCodeEliminator.Eliminate(current, cancellationToken: cancellationToken);
            changed |= !ReferenceEquals(current, beforeDce) && !BlocksEqual(current, beforeDce);

            if (!changed)
                break;
        }

        current = CfgSimplifier.Simplify(current, cancellationToken: cancellationToken);
        return SsaBuilder.CompactValueIds(current);
    }

    private static bool BlocksEqual(IrMethodBody left, IrMethodBody right)
    {
        if (left.Blocks.Length != right.Blocks.Length)
            return false;
        for (var i = 0; i < left.Blocks.Length; i++)
        {
            var a = left.Blocks[i];
            var b = right.Blocks[i];
            if (
                a.Id != b.Id
                || !a.Parameters.SequenceEqual(b.Parameters)
                || !a.Instructions.SequenceEqual(b.Instructions)
                || a.Terminator != b.Terminator
            )
                return false;
        }
        return true;
    }
}
