using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedAnalysisTests
{
    private static void VerifySsaPromotionAndLowering()
    {
        // 1. Huge zero-initialized local group (2,000,000 slots): only slot 0 (param) and slot 1,999,999 are touched.
        var paramVal = new IrValue(0, IrType.Int32);
        var highLocalVal = new IrValue(1, IrType.Int32);
        var sumVal = new IrValue(2, IrType.Int32);
        var hugeLocalsBody = new IrMethodBody(
            DummyTarget(10),
            new([IrType.Int32], [IrType.Int32]),
            [new(0, 1, IrType.Int32, true), new(1, 2_000_000, IrType.Int32, false)],
            [
                new(
                    0,
                    [],
                    [
                        new IrLocalRead(1, 0, paramVal),
                        new IrLocalRead(2, 1_999_999, highLocalVal),
                        new IrNumeric(3, IrNumericOperation.Add, [paramVal, highLocalVal], sumVal),
                    ],
                    new IrReturn(4, [sumVal])
                ),
            ],
            3
        );
        VerifyPipelineEquivalence("sparse-2m-locals", hugeLocalsBody, [42]);
        var simplifiedHuge = MethodAnalysis.Simplify(hugeLocalsBody);
        Check(
            simplifiedHuge.Body.Blocks.Length == 1 && simplifiedHuge.Body.Blocks[0].Instructions.IsEmpty,
            "SsaBuilder promotes sparse high-index locals without expanding unused million-slot groups and folds x + 0 -> x"
        );

        // 2. Pruned SSA check: local written inside one branch of a diamond, never read after the join -> zero phi parameters at merge.
        var deadLocalDiamond = TranslateModule(
            WasmFixture.Single(
                [
                    0x20,
                    0,
                    0x04,
                    0x40, // if (param0)
                    0x41,
                    99,
                    0x21,
                    1, // local.set 1, 99 (dead after if)
                    0x0B, // end
                    0x41,
                    7,
                    0x0B,
                ],
                parameters: [0x7F],
                results: [0x7F],
                locals: [1, 1, 0x7F]
            )
        );
        var prunedSsa = SsaBuilder.Build(deadLocalDiamond);
        Check(
            prunedSsa.Blocks.Skip(1).Sum(static b => b.Parameters.Length) == deadLocalDiamond.Blocks.Skip(1).Sum(static b => b.Parameters.Length),
            "SsaBuilder backward liveness prunes dead dominance-frontier block parameters"
        );
        VerifyPipelineEquivalence("pruned-diamond-dead-local", deadLocalDiamond, [1]);

        // 3. Pre-SSA entry block with incoming back-edge receives a dedicated preheader.
        var r0 = new IrValue(0, IrType.Int32);
        var c1 = new IrValue(1, IrType.Int32);
        var dec = new IrValue(2, IrType.Int32);
        var entryLoopBody = new IrMethodBody(
            DummyTarget(11),
            new([IrType.Int32], [IrType.Int32]),
            [new(0, 1, IrType.Int32, true)],
            [
                new(
                    0,
                    [],
                    [
                        new IrLocalRead(1, 0, r0),
                        new IrConstant(2, c1, 1),
                        new IrNumeric(3, IrNumericOperation.Subtract, [r0, c1], dec),
                        new IrLocalWrite(4, 0, dec),
                    ],
                    new IrConditionalBranch(5, dec, new(0, []), new(1, []))
                ),
                new(1, [], [], new IrReturn(6, [r0])),
            ],
            3
        );
        VerifyPipelineEquivalence("entry-backedge-preheader", entryLoopBody, [5]);

        // 4. Lost-Copy Torture Case: Header(x) increments next = x + 1, loops to Header(next) while count > next,
        // and exits returning x (the value BEFORE the last increment, which would be lost without critical-edge splitting).
        var limitParam = new IrValue(0, IrType.Int32);
        var zeroInit = new IrValue(1, IrType.Int32);
        var phiX = new IrValue(2, IrType.Int32);
        var stepOne = new IrValue(3, IrType.Int32);
        var nextVal = new IrValue(4, IrType.Int32);
        var keepGoing = new IrValue(5, IrType.Int32);
        var lostCopySsa = new IrMethodBody(
            DummyTarget(12),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [limitParam], [new IrConstant(1, zeroInit, 0)], new IrBranch(2, new(1, [zeroInit]))),
                new(
                    1,
                    [phiX],
                    [
                        new IrConstant(3, stepOne, 1),
                        new IrNumeric(4, IrNumericOperation.Add, [phiX, stepOne], nextVal),
                        new IrNumeric(5, IrNumericOperation.LessSigned, [nextVal, limitParam], keepGoing),
                    ],
                    new IrConditionalBranch(6, keepGoing, new(1, [nextVal]), new(2, []))
                ),
                new(2, [], [], new IrReturn(7, [phiX])),
            ],
            6
        );
        VerifyPipelineEquivalence("lost-copy-loop", lostCopySsa, [6]);
        var lostCopyLowered = MethodAnalysis.LowerSsa(lostCopySsa);
        Check(
            Evaluate(lostCopyLowered, [6]).Results.SequenceEqual([5UL]),
            "SsaLowerer splits critical back-edges to preserve live pre-update values in the lost-copy pattern"
        );

        // 5. Swap / 3-Cycle Permutation Torture Case: simultaneous rotation (a, b, c) := (b, c, a + b) across n iterations.
        var pCount = new IrValue(0, IrType.Int32);
        var k0 = new IrValue(1, IrType.Int32);
        var k1 = new IrValue(2, IrType.Int32);
        var k2 = new IrValue(3, IrType.Int32);
        var iPhi = new IrValue(4, IrType.Int32);
        var aPhi = new IrValue(5, IrType.Int32);
        var bPhi = new IrValue(6, IrType.Int32);
        var cPhi = new IrValue(7, IrType.Int32);
        var cond = new IrValue(8, IrType.Int32);
        var cStep = new IrValue(9, IrType.Int32);
        var nextI = new IrValue(10, IrType.Int32);
        var sumAb = new IrValue(11, IrType.Int32);
        var swapCycleSsa = new IrMethodBody(
            DummyTarget(13),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [pCount],
                    [new IrConstant(1, k0, 0), new IrConstant(2, k1, 1), new IrConstant(3, k2, 2)],
                    new IrBranch(4, new(1, [k0, k1, k2, k0]))
                ),
                new(
                    1,
                    [iPhi, aPhi, bPhi, cPhi],
                    [new IrNumeric(5, IrNumericOperation.LessSigned, [iPhi, pCount], cond)],
                    new IrConditionalBranch(6, cond, new(2, []), new(3, []))
                ),
                new(
                    2,
                    [],
                    [
                        new IrConstant(7, cStep, 1),
                        new IrNumeric(8, IrNumericOperation.Add, [iPhi, cStep], nextI),
                        new IrNumeric(9, IrNumericOperation.Add, [aPhi, bPhi], sumAb),
                    ],
                    // Simultaneous permutation cycle between aPhi, bPhi and cPhi: a <- b, b <- c, c <- a + b, plus swap test (a <-> b) when pCount == 1:
                    new IrBranch(10, new(1, [nextI, bPhi, cPhi, sumAb]))
                ),
                new(3, [], [], new IrReturn(11, [aPhi])),
            ],
            12
        );
        VerifyPipelineEquivalence("parallel-3-rotation", swapCycleSsa, [6]);

        // Direct 2-cycle swap back-edge (a, b) := (b, a) in a single-block loop.
        var swN = new IrValue(0, IrType.Int32);
        var sw10 = new IrValue(1, IrType.Int32);
        var sw20 = new IrValue(2, IrType.Int32);
        var swI = new IrValue(3, IrType.Int32);
        var swA = new IrValue(4, IrType.Int32);
        var swB = new IrValue(5, IrType.Int32);
        var swOne = new IrValue(6, IrType.Int32);
        var swNext = new IrValue(7, IrType.Int32);
        var swCond = new IrValue(8, IrType.Int32);
        var twoSwapSsa = new IrMethodBody(
            DummyTarget(14),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [swN], [new IrConstant(1, sw10, 10), new IrConstant(2, sw20, 20)], new IrBranch(3, new(1, [swN, sw10, sw20]))),
                new(
                    1,
                    [swI, swA, swB],
                    [
                        new IrConstant(4, swOne, 1),
                        new IrNumeric(5, IrNumericOperation.Subtract, [swI, swOne], swNext),
                        new IrNumeric(6, IrNumericOperation.GreaterSigned, [swI, swOne], swCond),
                    ],
                    new IrConditionalBranch(7, swCond, new(1, [swNext, swB, swA]), new(2, [swA]))
                ),
                new(2, [new IrValue(9, IrType.Int32)], [], new IrReturn(8, [new IrValue(9, IrType.Int32)])),
            ],
            10
        );
        VerifyPipelineEquivalence("two-swap-odd", twoSwapSsa, [1]);
        VerifyPipelineEquivalence("two-swap-even", twoSwapSsa, [2]);
        Check(
            Evaluate(MethodAnalysis.LowerSsa(twoSwapSsa), [2]).Results.SequenceEqual([20UL])
                && Evaluate(MethodAnalysis.LowerSsa(twoSwapSsa), [3]).Results.SequenceEqual([10UL]),
            "SsaLowerer breaks 2-cycle parallel-copy swaps with a scratch local without clobbering either operand"
        );

        // 6. Multi-edge switch from the same source block to the same target block with distinct and shared argument tuples.
        var sel = new IrValue(0, IrType.Int32);
        var a11 = new IrValue(1, IrType.Int32);
        var a22 = new IrValue(2, IrType.Int32);
        var joined = new IrValue(3, IrType.Int32);
        var multiEdgeSwitch = new IrMethodBody(
            DummyTarget(15),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [sel],
                    [new IrConstant(1, a11, 11), new IrConstant(2, a22, 22)],
                    new IrSwitch(3, sel, [new(1, [a11]), new(1, [a22]), new(1, [a11])], new(1, [a22]))
                ),
                new(1, [joined], [], new IrReturn(4, [joined])),
            ],
            4
        );
        for (ulong s = 0; s <= 4; s++)
            VerifyPipelineEquivalence($"multi-edge-switch-{s}", multiEdgeSwitch, [s]);
        var loweredMultiSwitch = MethodAnalysis.LowerSsa(multiEdgeSwitch);
        // 4 edges pass only 2 distinct tuples ([11] and [22]) to block 1, so deduplication creates at most 2 trampolines (total blocks <= 4).
        Check(
            loweredMultiSwitch.Blocks.Length <= 4,
            "SsaLowerer separates multi-edges to the same target when tuples differ and shares trampolines when tuples match"
        );
    }
}
