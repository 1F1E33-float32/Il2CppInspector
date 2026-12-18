using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedAnalysisTests
{
    private static void VerifyControlFlowAndDominance()
    {
        // Graph layout:
        //   0 (entry) -> cond ? 10 : 20
        //   10 -> 30 (loop header)
        //   20 -> 30 (loop header)
        //   30 -> cond ? 40 (latch) : 50 (guard branch)
        //   40 -> 30 (back-edge)
        //   50 -> cond ? 60 (guard init) : 70 (post-dominating merge)
        //   60 -> 70
        //   70 -> return
        //   99 -> unreachable dead block
        var c0 = new IrValue(0, IrType.Int32);
        var p1 = new IrValue(1, IrType.Int32);
        var deadVal = new IrValue(2, IrType.Int32);
        var signature = new IrSignature([IrType.Int32], [IrType.Int32]);
        var body = new IrMethodBody(
            DummyTarget(),
            signature,
            [],
            [
                new(0, [c0], [], new IrConditionalBranch(1, c0, new(10, []), new(20, []))),
                new(10, [], [], new IrBranch(2, new(30, [c0]))),
                new(20, [], [], new IrBranch(3, new(30, [c0]))),
                new(30, [p1], [], new IrConditionalBranch(4, p1, new(40, []), new(50, []))),
                new(40, [], [], new IrBranch(5, new(30, [p1]))),
                new(50, [], [], new IrConditionalBranch(6, c0, new(60, []), new(70, []))),
                new(60, [], [], new IrBranch(7, new(70, []))),
                new(70, [], [], new IrReturn(8, [p1])),
                new(99, [], [new IrConstant(9, deadVal, 123)], new IrReturn(10, [deadVal])),
            ],
            3
        );

        IrVerifier.Verify(body, IrVerificationMode.Ssa);
        var analysis = MethodAnalysis.ForBody(body);
        var cfg = analysis.ControlFlow;
        var dom = analysis.Dominators;
        var pdom = analysis.PostDominators;

        Check(
            cfg.BlockCount == 9
                && cfg.HasBlock(70)
                && !cfg.HasBlock(1234)
                && cfg.IsReachable(70)
                && !cfg.IsReachable(99)
                && cfg.ReversePostOrder[0] == 0
                && cfg.PostOrder[^1] == 0
                && cfg.ExitBlockIds.SequenceEqual([70]),
            "ControlFlowGraph tracks reachable RPO/PO orders, exit blocks and unreachable blocks"
        );

        Check(
            dom.EntryBlockId == 0
                && dom.GetImmediateDominator(0) is null
                && dom.GetImmediateDominator(30) == 0
                && dom.GetImmediateDominator(40) == 30
                && dom.GetImmediateDominator(70) == 50
                && dom.GetDepth(70) == 3
                && dom.GetChildren(0).SequenceEqual([10, 20, 30])
                && dom.StrictlyDominates(30, 70)
                && !dom.Dominates(10, 30)
                && dom.NearestCommonDominator(10, 20) == 0
                && dom.NearestCommonDominator(60, 70) == 50,
            "DominatorTree computes immediate dominators, depths, children, strict dominance and nearest common dominators"
        );

        Check(
            dom.GetDominanceFrontier(10).SequenceEqual([30])
                && dom.GetDominanceFrontier(40).SequenceEqual([30])
                && dom.GetIteratedDominanceFrontier([10, 40]).SequenceEqual([30])
                && dom.DominatesInstruction(30, -1, 30, 0)
                && !dom.DominatesInstruction(30, 0, 30, 0),
            "DominatorTree computes dominance frontiers, iterated frontiers and instruction-level dominance"
        );

        Check(
            pdom.GetImmediatePostDominator(0) == 30
                && pdom.GetImmediatePostDominator(50) == 70
                && pdom.GetImmediatePostDominator(60) == 70
                && pdom.GetImmediatePostDominator(70) is null
                && pdom.StrictlyPostDominates(70, 50)
                && pdom.PostDominates(30, 10)
                && pdom.NearestCommonPostDominator(10, 20) == 30,
            "PostDominatorTree identifies guard-diamond merge blocks and nearest common post-dominators"
        );

        var loops = analysis.NaturalLoops;
        var backEdge = cfg.GetOutgoingEdges(40).Single();
        Check(
            loops.Length == 1
                && loops[0].HeaderBlockId == 30
                && loops[0].BlockIds.SequenceEqual([30, 40])
                && loops[0].BackEdges.SequenceEqual([backEdge])
                && loops[0].Contains(30)
                && loops[0].Contains(40)
                && !loops[0].Contains(50)
                && cfg.IsBackEdge(backEdge, dom),
            "ControlFlowGraph identifies back-edges and natural loop membership"
        );

        // Verify PostDominatorTree handles non-terminating loop sinks alongside normal returns without losing reachability.
        var sinkLoopBody = new IrMethodBody(
            DummyTarget(1),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [c0], [], new IrConditionalBranch(1, c0, new(1, []), new(2, []))),
                new(1, [], [], new IrBranch(2, new(1, []))),
                new(2, [], [], new IrReturn(3, [c0])),
            ],
            1
        );
        var sinkPdom = PostDominatorTree.Compute(new(sinkLoopBody));
        Check(
            sinkPdom.PostDominates(1, 1) && sinkPdom.PostDominates(2, 2) && sinkPdom.NearestCommonPostDominator(1, 2) is null,
            "PostDominatorTree covers non-terminating loop sinks while keeping distinct exit branches separate"
        );
    }

    private static void VerifyVerifierRejections()
    {
        var v0 = new IrValue(0, IrType.Int32);
        var v1 = new IrValue(1, IrType.Int32);
        var v64 = new IrValue(1, IrType.Int64);
        var sig = new IrSignature([], [IrType.Int32]);

        // 1. Duplicate block ID.
        var duplicateBlocks = new IrMethodBody(
            DummyTarget(),
            sig,
            [],
            [new(0, [], [new IrConstant(1, v0, 1)], new IrReturn(2, [v0])), new(0, [], [], new IrTrap(3))],
            1
        );
        Check(Throws<InvalidDataException>(() => IrVerifier.Verify(duplicateBlocks)), "IrVerifier rejects duplicate block IDs");

        // 2. Intra-block use before definition.
        var useBeforeDef = new IrMethodBody(
            DummyTarget(),
            sig,
            [],
            [new(0, [], [new IrNumeric(1, IrNumericOperation.Add, [v1, v1], v0), new IrConstant(2, v1, 5)], new IrReturn(3, [v0]))],
            2
        );
        Check(Throws<InvalidDataException>(() => IrVerifier.Verify(useBeforeDef)), "IrVerifier rejects intra-block use before definition");

        // 3. Cross-block non-dominating value use.
        var nonDominating = new IrMethodBody(
            DummyTarget(),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [v0], [], new IrConditionalBranch(1, v0, new(1, []), new(2, []))),
                new(1, [], [new IrConstant(2, v1, 9)], new IrBranch(3, new(2, []))),
                new(2, [], [], new IrReturn(4, [v1])),
            ],
            2
        );
        Check(
            Throws<InvalidDataException>(() => IrVerifier.Verify(nonDominating)),
            "IrVerifier rejects cross-block uses not dominated by their definition"
        );

        // 4. Edge argument type mismatch.
        var badEdgeType = new IrMethodBody(
            DummyTarget(),
            sig,
            [],
            [new(0, [], [new IrConstant(1, v64, 1)], new IrBranch(2, new(1, [v64]))), new(1, [v0], [], new IrReturn(3, [v0]))],
            2
        );
        Check(Throws<InvalidDataException>(() => IrVerifier.Verify(badEdgeType)), "IrVerifier rejects edge argument type mismatches");

        // 5. SSA mode rejects local instructions.
        var localInSsa = new IrMethodBody(
            DummyTarget(),
            sig,
            [new(0, 1, IrType.Int32, false)],
            [new(0, [], [new IrLocalRead(1, 0, v0)], new IrReturn(2, [v0]))],
            1
        );
        Check(
            Throws<InvalidDataException>(() => IrVerifier.Verify(localInSsa, IrVerificationMode.Ssa)),
            "IrVerifier SSA mode rejects unpromoted locals"
        );

        // 6. Lowered mode detects the classic Lost-Copy bug (overwriting local 0 before branching to an exit that still uses the read value).
        var pCond = new IrValue(0, IrType.Int32);
        var readX = new IrValue(1, IrType.Int32);
        var one = new IrValue(2, IrType.Int32);
        var nextX = new IrValue(3, IrType.Int32);
        var brokenLostCopy = new IrMethodBody(
            DummyTarget(),
            new([IrType.Int32], [IrType.Int32]),
            [new(0, 1, IrType.Int32, true), new(1, 1, IrType.Int32, false)],
            [
                new(0, [], [new IrLocalRead(1, 0, pCond), new IrConstant(2, one, 1), new IrLocalWrite(3, 1, one)], new IrBranch(4, new(1, []))),
                new(
                    1,
                    [],
                    [new IrLocalRead(5, 1, readX), new IrNumeric(6, IrNumericOperation.Add, [readX, one], nextX), new IrLocalWrite(7, 1, nextX)],
                    new IrConditionalBranch(8, pCond, new(1, []), new(2, []))
                ),
                new(2, [], [], new IrReturn(9, [readX])),
            ],
            4
        );
        Check(
            Throws<InvalidDataException>(() => IrVerifier.Verify(brokenLostCopy, IrVerificationMode.Lowered)),
            "IrVerifier Lowered mode rejects clobbering a local while a prior local read remains live across another branch"
        );
    }
}
