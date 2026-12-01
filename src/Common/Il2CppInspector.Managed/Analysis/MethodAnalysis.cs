using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Simplification;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Analysis;

/// <summary>
/// Immutable analysis snapshot for an <see cref="IrMethodBody"/> exposing synchronized control-flow,
/// dominance, post-dominance, def-use, constant, known-bits, liveness, loop and address views for semantic recovery.
/// </summary>
public sealed class MethodAnalysis
{
    private DominatorTree _dominators;
    private PostDominatorTree _postDominators;
    private DefUseIndex _defUse;
    private SparseConstantPropagation _constants;
    private KnownBitsAnalysis _knownBits;
    private LivenessAnalysis _liveness;
    private ImmutableArray<NaturalLoop>? _naturalLoops;

    private MethodAnalysis(IrMethodBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        Body = body;
        ControlFlow = new(body);
    }

    /// <summary>The analyzed intermediate method body.</summary>
    public IrMethodBody Body { get; }

    /// <summary>The indexed control-flow graph of <see cref="Body"/>.</summary>
    public ControlFlowGraph ControlFlow { get; }

    /// <summary>Gets the lazily computed dominator tree and dominance frontiers.</summary>
    public DominatorTree Dominators => _dominators ??= DominatorTree.Compute(ControlFlow);

    /// <summary>Gets the lazily computed post-dominator tree.</summary>
    public PostDominatorTree PostDominators => _postDominators ??= PostDominatorTree.Compute(ControlFlow);

    /// <summary>Gets the lazily computed definition-use and use-definition index.</summary>
    public DefUseIndex DefUse => _defUse ??= new(Body);

    /// <summary>Gets the lazily computed sparse conditional constant propagation facts.</summary>
    public SparseConstantPropagation Constants => _constants ??= SparseConstantPropagation.Analyze(ControlFlow, DefUse);

    /// <summary>Gets the lazily computed per-value known zero and one bitmasks.</summary>
    public KnownBitsAnalysis KnownBits => _knownBits ??= KnownBitsAnalysis.Analyze(ControlFlow, Constants);

    /// <summary>Gets the lazily computed cross-block value liveness and interference relations.</summary>
    public LivenessAnalysis Liveness => _liveness ??= new(ControlFlow, DefUse);

    /// <summary>Gets the lazily computed natural loops in reverse-post-order of their headers.</summary>
    public ImmutableArray<NaturalLoop> NaturalLoops => _naturalLoops ??= ControlFlow.ComputeNaturalLoops(Dominators);

    /// <summary>Decomposes a pointer value into base object, scaled element index and constant byte displacement.</summary>
    public AddressExpression DecomposePointer(IrValue pointer) => AddressAnalysis.DecomposePointer(pointer, DefUse, Constants.TryGetConstant);

    /// <summary>Decomposes a linear-memory load or store address including its unsigned access offset.</summary>
    public AddressExpression DecomposeMemoryAccess(IrMemoryAccess access, IrValue pointer) =>
        AddressAnalysis.DecomposeMemoryAccess(access, pointer, DefUse, Constants.TryGetConstant);

    /// <summary>Creates an analysis snapshot over an existing validated method body without transforming it.</summary>
    public static MethodAnalysis ForBody(IrMethodBody body) => new(body);

    /// <summary>Promotes mutable locals into pruned SSA form, validates SSA invariants and returns its analysis snapshot.</summary>
    public static MethodAnalysis BuildSsa(IrMethodBody body, CancellationToken cancellationToken = default)
    {
        var ssa = SsaBuilder.Build(body, cancellationToken);
        IrVerifier.Verify(ssa, IrVerificationMode.Ssa);
        return new(ssa);
    }

    /// <summary>Builds SSA, runs fixed-point simplification, validates SSA invariants and returns the snapshot for semantic recovery.</summary>
    public static MethodAnalysis Simplify(IrMethodBody body, CancellationToken cancellationToken = default)
    {
        var simplified = MethodSimplifier.Simplify(body, cancellationToken: cancellationToken);
        IrVerifier.Verify(simplified, IrVerificationMode.Ssa);
        return new(simplified);
    }

    /// <summary>Lowers SSA block parameters into coalesced locals while preserving simultaneous branch-edge assignments for emission.</summary>
    public static IrMethodBody LowerSsa(IrMethodBody body, CancellationToken cancellationToken = default)
    {
        var lowered = SsaLowerer.Lower(body, cancellationToken);
        IrVerifier.Verify(lowered, IrVerificationMode.Lowered);
        return lowered;
    }
}
