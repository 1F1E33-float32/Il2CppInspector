using System.Buffers.Binary;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedAnalysisTests
{
    private static void VerifyDataFlowAndSimplification()
    {
        // 1. Monotone DataFlowSolver forward and backward fixed-point with edge-sensitive transfer.
        var p0 = new IrValue(0, IrType.Int32);
        var solverBody = new IrMethodBody(
            DummyTarget(20),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [p0], [], new IrConditionalBranch(1, p0, new(1, []), new(2, []))),
                new(1, [], [], new IrBranch(2, new(3, []))),
                new(2, [], [], new IrBranch(3, new(3, []))),
                new(3, [], [], new IrReturn(4, [p0])),
            ],
            1
        );
        var solverCfg = new ControlFlowGraph(solverBody);
        var forwardResult = DataFlowSolver.Solve(solverCfg, new PathTagProblem(DataFlowDirection.Forward));
        var backwardResult = DataFlowSolver.Solve(solverCfg, new PathTagProblem(DataFlowDirection.Backward));
        Check(
            forwardResult.GetBlockEntryState(1) == 0b01
                && forwardResult.GetBlockEntryState(2) == 0b10
                && forwardResult.GetBlockEntryState(3) == 0b11
                && backwardResult.GetBlockExitState(0) == 0b11,
            "DataFlowSolver converges forward and backward monotone problems with edge-specific transfer functions"
        );

        // 2. SCCP constant folding across diamond branches + non-null function reference folding.
        var condParam = new IrValue(0, IrType.Int32);
        var c42A = new IrValue(1, IrType.Int32);
        var c42B = new IrValue(2, IrType.Int32);
        var joinedConst = new IrValue(3, IrType.Int32);
        var fnRef = new IrValue(4, IrType.FunctionReference);
        var fnIsNull = new IrValue(5, IrType.Int32);
        var nullRef = new IrValue(6, IrType.ExternalReference);
        var nullCheck = new IrValue(7, IrType.Int32);
        var sum1 = new IrValue(8, IrType.Int32);
        var sum2 = new IrValue(9, IrType.Int32);
        var sccpBody = new IrMethodBody(
            DummyTarget(21),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [condParam], [], new IrConditionalBranch(1, condParam, new(1, []), new(2, []))),
                new(1, [], [new IrConstant(2, c42A, 42)], new IrBranch(3, new(3, [c42A]))),
                new(2, [], [new IrConstant(4, c42B, 42)], new IrBranch(5, new(3, [c42B]))),
                new(
                    3,
                    [joinedConst],
                    [
                        new IrFunctionAddress(6, DummyTarget(99), fnRef),
                        new IrIsNull(7, fnRef, fnIsNull),
                        new IrConstant(8, nullRef, 0),
                        new IrIsNull(9, nullRef, nullCheck),
                        new IrNumeric(10, IrNumericOperation.Add, [joinedConst, fnIsNull], sum1),
                        new IrNumeric(11, IrNumericOperation.Add, [sum1, nullCheck], sum2),
                    ],
                    new IrReturn(12, [sum2])
                ),
            ],
            10
        );
        VerifyPipelineEquivalence("sccp-diamond-and-refs", sccpBody, [0]);
        VerifyPipelineEquivalence("sccp-diamond-and-refs-true", sccpBody, [1]);
        var simplifiedSccp = MethodAnalysis.Simplify(sccpBody);
        Check(
            simplifiedSccp.Body.Blocks.Length == 1
                && simplifiedSccp.Constants.TryGetConstant(((IrReturn)simplifiedSccp.Body.Blocks[0].Terminator).Values[0]) == 43UL,
            "SparseConstantPropagation folds equal constants across diamond joins and resolves ref.is_null on function and null references"
        );

        // 3. Shifted-mask, sign-bit, known-bits range, boolean-mask and double-negation comparison simplifications.
        var xParam = new IrValue(0, IrType.Int32);
        var yParam = new IrValue(1, IrType.Int32);
        var s24 = new IrValue(2, IrType.Int32);
        var shifted = new IrValue(3, IrType.Int32);
        var m128 = new IrValue(4, IrType.Int32);
        var masked = new IrValue(5, IrType.Int32);
        var signNonNeg = new IrValue(6, IrType.Int32);
        var cmpLt = new IrValue(7, IrType.Int32);
        var one = new IrValue(8, IrType.Int32);
        var redundantBoolMask = new IrValue(9, IrType.Int32);
        var invertedCmp = new IrValue(10, IrType.Int32);
        var combined = new IrValue(11, IrType.Int32);
        var m255 = new IrValue(12, IrType.Int32);
        var lowByte = new IrValue(13, IrType.Int32);
        var c256 = new IrValue(14, IrType.Int32);
        var alwaysTrueBound = new IrValue(15, IrType.Int32);
        var cZero = new IrValue(16, IrType.Int32);
        var alwaysFalseNeg = new IrValue(17, IrType.Int32);
        var withRange1 = new IrValue(18, IrType.Int32);
        var withRange2 = new IrValue(19, IrType.Int32);
        var cmpBody = new IrMethodBody(
            DummyTarget(22),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [xParam, yParam],
                    [
                        new IrConstant(1, s24, 24),
                        new IrNumeric(2, IrNumericOperation.ShiftRightUnsigned, [xParam, s24], shifted),
                        new IrConstant(3, m128, 0x80),
                        new IrNumeric(4, IrNumericOperation.And, [shifted, m128], masked),
                        new IrNumeric(5, IrNumericOperation.EqualZero, [masked], signNonNeg),
                        new IrNumeric(6, IrNumericOperation.LessSigned, [xParam, yParam], cmpLt),
                        new IrConstant(7, one, 1),
                        new IrNumeric(8, IrNumericOperation.And, [cmpLt, one], redundantBoolMask),
                        new IrNumeric(9, IrNumericOperation.EqualZero, [redundantBoolMask], invertedCmp),
                        new IrNumeric(10, IrNumericOperation.Add, [signNonNeg, invertedCmp], combined),
                        new IrConstant(11, m255, 0xFF),
                        new IrNumeric(12, IrNumericOperation.And, [xParam, m255], lowByte),
                        new IrConstant(13, c256, 256),
                        new IrNumeric(14, IrNumericOperation.LessUnsigned, [lowByte, c256], alwaysTrueBound),
                        new IrConstant(15, cZero, 0),
                        new IrNumeric(16, IrNumericOperation.LessSigned, [lowByte, cZero], alwaysFalseNeg),
                        new IrNumeric(17, IrNumericOperation.Add, [combined, alwaysTrueBound], withRange1),
                        new IrNumeric(18, IrNumericOperation.Add, [withRange1, alwaysFalseNeg], withRange2),
                    ],
                    new IrReturn(19, [withRange2])
                ),
            ],
            20
        );
        VerifyPipelineEquivalence("comparison-canonicalization-neg", cmpBody, [unchecked((uint)-5), 3]);
        VerifyPipelineEquivalence("comparison-canonicalization-pos", cmpBody, [10, 3]);
        var simplifiedCmp = MethodAnalysis.Simplify(cmpBody);
        var numericOps = simplifiedCmp.Body.Blocks[0].Instructions.OfType<IrNumeric>().Select(static n => n.Operation).ToArray();
        Check(
            numericOps.Contains(IrNumericOperation.GreaterOrEqualSigned)
                && !numericOps.Contains(IrNumericOperation.ShiftRightUnsigned)
                && !numericOps.Contains(IrNumericOperation.And)
                && !numericOps.Contains(IrNumericOperation.LessUnsigned)
                && !numericOps.Contains(IrNumericOperation.LessSigned)
                && simplifiedCmp.KnownBits.IsBoolean(simplifiedCmp.Body.Blocks[0].Instructions.OfType<IrNumeric>().First().Result),
            "InstructionSimplifier and KnownBitsAnalysis fold ((x >>u 24) & 0x80) == 0, known-bits unsigned/signed bounds and masked integer comparisons"
        );

        // 4. Floating-point NaN unordered semantics and negative-zero / NaN payload preservation.
        var fA = new IrValue(0, IrType.Float32);
        var fB = new IrValue(1, IrType.Float32);
        var fLt = new IrValue(2, IrType.Int32);
        var notFLt = new IrValue(3, IrType.Int32);
        var floatCmpBody = new IrMethodBody(
            DummyTarget(23),
            new([IrType.Float32, IrType.Float32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [fA, fB],
                    [new IrNumeric(1, IrNumericOperation.LessFloat, [fA, fB], fLt), new IrNumeric(2, IrNumericOperation.EqualZero, [fLt], notFLt)],
                    new IrReturn(3, [notFLt])
                ),
            ],
            4
        );
        // With NaN (0x7FC00001) and 1.0f (0x3F800000), LessFloat is 0, so EqualZero(LessFloat) MUST remain 1 (not 0 from GreaterOrEqualFloat!).
        VerifyPipelineEquivalence("float-nan-unordered-negation", floatCmpBody, [0x7FC00001UL, 0x3F800000UL]);

        var nanPayloadModule = WasmFixture.Single([0x43, 0x45, 0x23, 0xC1, 0xFF, 0xBC, 0x0B], results: [0x7F]);
        var nanRaw = TranslateModule(nanPayloadModule);
        VerifyPipelineEquivalence("float-nan-payload-bits", nanRaw, []);
        Check(
            Evaluate(MethodAnalysis.Simplify(nanRaw).Body, []).Results.SequenceEqual([0xFFC12345UL]),
            "Simplification preserves exact negative signaling/quiet NaN payload bits across reinterpretations"
        );

        // 5. Trap and side-effect preservation: unused trapping division, unused memory load and store survive DCE;
        // unused division by non-zero constant 4 is proven non-trapping and eliminated; INT_MIN % -1 folds to 0 without trapping.
        var memInit = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(memInit.AsSpan(8, 4), 0xCAFEBABE);
        var ptrArg = new IrValue(0, IrType.Int32);
        var divArg = new IrValue(1, IrType.Int32);
        var unusedLoad = new IrValue(2, IrType.Int32);
        var unusedTrapDiv = new IrValue(3, IrType.Int32);
        var cFour = new IrValue(4, IrType.Int32);
        var unusedSafeDiv = new IrValue(5, IrType.Int32);
        var cMin = new IrValue(6, IrType.Int32);
        var cMinusOne = new IrValue(7, IrType.Int32);
        var remResult = new IrValue(8, IrType.Int32);
        var effectsBody = new IrMethodBody(
            DummyTarget(24),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [ptrArg, divArg],
                    [
                        new IrLoad(1, new(0, 4, 2, 4, false), ptrArg, unusedLoad),
                        new IrNumeric(2, IrNumericOperation.DivideSigned, [ptrArg, divArg], unusedTrapDiv),
                        new IrConstant(3, cFour, 4),
                        new IrNumeric(4, IrNumericOperation.DivideSigned, [ptrArg, cFour], unusedSafeDiv),
                        new IrStore(5, new(0, 0, 2, 4, false), ptrArg, cFour),
                        new IrConstant(6, cMin, unchecked((uint)int.MinValue)),
                        new IrConstant(7, cMinusOne, uint.MaxValue),
                        new IrNumeric(8, IrNumericOperation.RemainderSigned, [cMin, cMinusOne], remResult),
                    ],
                    new IrReturn(9, [remResult])
                ),
            ],
            9
        );
        // Valid pointer 4, non-zero divisor 2 -> succeeds, stores 4 at [4] and returns 0.
        VerifyPipelineEquivalence("effects-in-bounds", effectsBody, [4, 2], memInit);
        // Divisor 0 -> unused DivideSigned MUST still trap!
        VerifyPipelineEquivalence("effects-div-zero-traps", effectsBody, [4, 0], memInit);
        // Out-of-bounds pointer 100 -> unused IrLoad MUST still trap BEFORE store!
        VerifyPipelineEquivalence("effects-oob-load-traps", effectsBody, [100, 2], memInit);
        var simplifiedEffects = MethodAnalysis.Simplify(effectsBody);
        Check(
            simplifiedEffects.Body.Blocks[0].Instructions.OfType<IrNumeric>().Count() == 1
                && Evaluate(simplifiedEffects.Body, [4, 0], memInit).Trapped
                && Evaluate(simplifiedEffects.Body, [100, 2], memInit).Trapped,
            "DeadCodeEliminator removes proven non-trapping unused divisions while preserving trapping divisions, bounds-checked loads and stores"
        );

        // 6. Liveness interference and AddressAnalysis (base + index * scale + offset).
        var objBase = new IrValue(0, IrType.Int32);
        var elemIdx = new IrValue(1, IrType.Int32);
        var shiftTwo = new IrValue(2, IrType.Int32);
        var scaled = new IrValue(3, IrType.Int32);
        var headerOff = new IrValue(4, IrType.Int32);
        var withBase = new IrValue(5, IrType.Int32);
        var finalPtr = new IrValue(6, IrType.Int32);
        var elemVal = new IrValue(7, IrType.Int32);
        var addrBody = new IrMethodBody(
            DummyTarget(25),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [objBase, elemIdx],
                    [
                        new IrConstant(1, shiftTwo, 2),
                        new IrNumeric(2, IrNumericOperation.ShiftLeft, [elemIdx, shiftTwo], scaled),
                        new IrNumeric(3, IrNumericOperation.Add, [objBase, scaled], withBase),
                        new IrConstant(4, headerOff, 16),
                        new IrNumeric(5, IrNumericOperation.Add, [withBase, headerOff], finalPtr),
                        new IrLoad(6, new(0, 16, 2, 4, false), finalPtr, elemVal),
                    ],
                    new IrReturn(7, [elemVal])
                ),
            ],
            8
        );
        var addrAnalysis = MethodAnalysis.Simplify(addrBody);
        var loadInst = addrAnalysis.Body.Blocks[0].Instructions.OfType<IrLoad>().Single();
        var decomposed = addrAnalysis.DecomposeMemoryAccess(loadInst.Access, loadInst.Pointer);
        var entryP0 = addrAnalysis.ControlFlow.EntryBlock.Parameters[0];
        var entryP1 = addrAnalysis.ControlFlow.EntryBlock.Parameters[1];
        Check(
            decomposed.Base == entryP0
                && decomposed.Index == entryP1
                && decomposed.Scale == 4
                && decomposed.Offset == 32
                && addrAnalysis.Liveness.Interferes(entryP0, entryP1),
            "AddressAnalysis recovers Base + Index * 4 + 32 array layout and LivenessAnalysis detects interfering live parameters"
        );

        var unscaled = addrBody with
        {
            Blocks =
            [
                addrBody.Blocks[0] with
                {
                    Instructions =
                    [
                        new IrConstant(1, headerOff, 16),
                        new IrNumeric(2, IrNumericOperation.Add, [elemIdx, objBase], withBase),
                        new IrNumeric(3, IrNumericOperation.Add, [withBase, headerOff], finalPtr),
                        new IrLoad(4, new(0, 0, 0, 1, false), finalPtr, elemVal),
                    ],
                },
            ],
        };
        var unscaledDefs = new DefUseIndex(unscaled);
        var byteAddress = AddressAnalysis.DecomposePointer(
            finalPtr,
            unscaledDefs,
            isUnscaledIndex: (array, index) => array == objBase && index == elemIdx
        );
        Check(
            byteAddress == new AddressExpression(objBase, 16, elemIdx, 1) && AddressAnalysis.DecomposePointer(finalPtr, unscaledDefs).Index is null,
            "Unscaled commuted array indexing requires typed base/index evidence while plain scalar addition remains ambiguous"
        );

        var laneShift = new IrValue(8, IrType.Int32);
        var laneScaled = new IrValue(9, IrType.Int32);
        var laneBias = new IrValue(10, IrType.Int32);
        var laneDisplaced = new IrValue(11, IrType.Int32);
        var baseDisplaced = new IrValue(12, IrType.Int32);
        var unrolledPtr = new IrValue(13, IrType.Int32);
        var unrolledBody = new IrMethodBody(
            DummyTarget(27),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [objBase, elemIdx],
                    [
                        new IrConstant(1, headerOff, 16),
                        new IrNumeric(2, IrNumericOperation.Add, [objBase, headerOff], baseDisplaced),
                        new IrConstant(3, laneShift, 3),
                        new IrNumeric(4, IrNumericOperation.ShiftLeft, [elemIdx, laneShift], laneScaled),
                        new IrConstant(5, laneBias, 8),
                        new IrNumeric(6, IrNumericOperation.Add, [laneScaled, laneBias], laneDisplaced),
                        new IrNumeric(7, IrNumericOperation.Add, [baseDisplaced, laneDisplaced], unrolledPtr),
                        new IrLoad(8, new(0, 0, 2, 4, false), unrolledPtr, elemVal),
                    ],
                    new IrReturn(9, [elemVal])
                ),
            ],
            14
        );
        Check(
            AddressAnalysis.DecomposePointer(unrolledPtr, new DefUseIndex(unrolledBody)) == new AddressExpression(objBase, 24, elemIdx, 8),
            "AddressAnalysis merges pre-biased base pointers and per-lane scaled index displacements from unrolled loops"
        );

        // KnownBitsAnalysis preserves trailing-zero alignment across additive loop phis while widening non-invariant upper bits.
        var bound = new IrValue(0, IrType.Int32);
        var zeroConst = new IrValue(1, IrType.Int32);
        var alignedPhi = new IrValue(2, IrType.Int32);
        var unitPhi = new IrValue(3, IrType.Int32);
        var stepFour = new IrValue(4, IrType.Int32);
        var stepOne = new IrValue(5, IrType.Int32);
        var stepTwo = new IrValue(6, IrType.Int32);
        var alignedPlusTwo = new IrValue(7, IrType.Int32);
        var nextAligned = new IrValue(8, IrType.Int32);
        var nextUnit = new IrValue(9, IrType.Int32);
        var loopCond = new IrValue(10, IrType.Int32);
        var loopKnownBitsBody = new IrMethodBody(
            DummyTarget(28),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [bound], [new IrConstant(1, zeroConst, 0)], new IrBranch(2, new(1, [zeroConst, zeroConst]))),
                new(
                    1,
                    [alignedPhi, unitPhi],
                    [
                        new IrConstant(3, stepTwo, 2),
                        new IrNumeric(4, IrNumericOperation.Add, [alignedPhi, stepTwo], alignedPlusTwo),
                        new IrConstant(5, stepFour, 4),
                        new IrNumeric(6, IrNumericOperation.Add, [alignedPhi, stepFour], nextAligned),
                        new IrConstant(7, stepOne, 1),
                        new IrNumeric(8, IrNumericOperation.Add, [unitPhi, stepOne], nextUnit),
                        new IrNumeric(9, IrNumericOperation.LessSigned, [nextUnit, bound], loopCond),
                    ],
                    new IrConditionalBranch(10, loopCond, new(1, [nextAligned, nextUnit]), new(2, []))
                ),
                new(2, [], [], new IrReturn(11, [alignedPlusTwo])),
            ],
            11
        );
        var loopKb = KnownBitsAnalysis.Analyze(new ControlFlowGraph(loopKnownBitsBody));
        var alignedBits = loopKb.GetKnownBits(alignedPhi);
        var plusTwoBits = loopKb.GetKnownBits(alignedPlusTwo);
        var unitBits = loopKb.GetKnownBits(unitPhi);
        Check(
            alignedBits.KnownZero == 0b11UL
                && alignedBits.KnownOne == 0UL
                && plusTwoBits.KnownZero == 0b01UL
                && plusTwoBits.KnownOne == 0b10UL
                && unitBits.KnownZero == 0UL
                && unitBits.KnownOne == 0UL,
            "KnownBitsAnalysis preserves additive alignment bits across loop back-edges while widening non-invariant upper bits"
        );

        // 7. Loop-preheader empty join block preservation, single-predecessor parameter forwarding and chained CSE resolution.
        var preCond = new IrValue(0, IrType.Int32);
        var preN = new IrValue(1, IrType.Int32);
        var cTen = new IrValue(2, IrType.Int32);
        var cTwenty = new IrValue(3, IrType.Int32);
        var invJoin = new IrValue(4, IrType.Int32);
        var cZeroInit = new IrValue(5, IrType.Int32);
        var loopIdx = new IrValue(6, IrType.Int32);
        var loopAcc = new IrValue(7, IrType.Int32);
        var nextAcc = new IrValue(8, IrType.Int32);
        var cStepOne = new IrValue(9, IrType.Int32);
        var nextIdx = new IrValue(10, IrType.Int32);
        var keepGoing = new IrValue(11, IrType.Int32);
        var cMask0Ff0 = new IrValue(12, IrType.Int32);
        var existingAnd = new IrValue(13, IrType.Int32);
        var cShift4 = new IrValue(14, IrType.Int32);
        var shifted4 = new IrValue(15, IrType.Int32);
        var cMask0Ff = new IrValue(16, IrType.Int32);
        var maskedLow = new IrValue(17, IrType.Int32);
        var eqzShifted = new IrValue(18, IrType.Int32);
        var finalOut = new IrValue(19, IrType.Int32);
        var forwardedAnd = new IrValue(20, IrType.Int32);
        var sumOut = new IrValue(21, IrType.Int32);
        var preheaderLoopBody = new IrMethodBody(
            DummyTarget(26),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [preCond, preN],
                    [
                        new IrConstant(1, cZeroInit, 0),
                        new IrConstant(2, cMask0Ff0, 0xFF0),
                        new IrNumeric(3, IrNumericOperation.And, [preN, cMask0Ff0], existingAnd),
                        new IrConstant(4, cShift4, 4),
                        new IrNumeric(5, IrNumericOperation.ShiftRightUnsigned, [preN, cShift4], shifted4),
                        new IrConstant(6, cMask0Ff, 0xFF),
                        new IrNumeric(7, IrNumericOperation.And, [shifted4, cMask0Ff], maskedLow),
                        new IrNumeric(8, IrNumericOperation.EqualZero, [maskedLow], eqzShifted),
                    ],
                    new IrBranch(9, new(6, [existingAnd]))
                ),
                // Single-predecessor block 6 defines forwardedAnd, which is used across dominated join block 3.
                new(6, [forwardedAnd], [], new IrConditionalBranch(10, preCond, new(1, []), new(2, []))),
                new(1, [], [new IrConstant(11, cTen, 10)], new IrBranch(12, new(3, [cTen]))),
                new(2, [], [new IrConstant(13, cTwenty, 20)], new IrBranch(14, new(3, [cTwenty]))),
                // Empty join block 3 defines invJoin and branches into loop header 4, which uses invJoin directly via dominance.
                new(3, [invJoin], [], new IrBranch(15, new(4, [cZeroInit, forwardedAnd]))),
                new(
                    4,
                    [loopIdx, loopAcc],
                    [
                        new IrNumeric(16, IrNumericOperation.Add, [loopAcc, invJoin], nextAcc),
                        new IrConstant(17, cStepOne, 1),
                        new IrNumeric(18, IrNumericOperation.Add, [loopIdx, cStepOne], nextIdx),
                        new IrNumeric(19, IrNumericOperation.LessSigned, [nextIdx, preN], keepGoing),
                    ],
                    new IrConditionalBranch(20, keepGoing, new(4, [nextIdx, nextAcc]), new(5, [nextAcc]))
                ),
                new(5, [finalOut], [new IrNumeric(21, IrNumericOperation.Add, [finalOut, eqzShifted], sumOut)], new IrReturn(22, [sumOut])),
            ],
            22
        );
        VerifyPipelineEquivalence("preheader-join-and-chained-cse-true", preheaderLoopBody, [1, 3]);
        VerifyPipelineEquivalence("preheader-join-and-chained-cse-false", preheaderLoopBody, [0, 0x120]);

        // 8. Multi-block dead parameter cycles and their pure external inputs are pruned while live loop parameters remain.
        var cycleBound = new IrValue(0, IrType.Int32);
        var cZeroSeed = new IrValue(1, IrType.Int32);
        var cNinetyNine = new IrValue(2, IrType.Int32);
        var deadSeed = new IrValue(3, IrType.Int32);
        var liveP1 = new IrValue(4, IrType.Int32);
        var deadP1 = new IrValue(5, IrType.Int32);
        var liveP2 = new IrValue(6, IrType.Int32);
        var deadP2 = new IrValue(7, IrType.Int32);
        var liveP3 = new IrValue(8, IrType.Int32);
        var deadP3 = new IrValue(9, IrType.Int32);
        var cUnitStep = new IrValue(10, IrType.Int32);
        var nextLive = new IrValue(11, IrType.Int32);
        var nextDead = new IrValue(12, IrType.Int32);
        var cycleCond = new IrValue(13, IrType.Int32);
        var deadCycleBody = new IrMethodBody(
            DummyTarget(29),
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [cycleBound],
                    [
                        new IrConstant(1, cZeroSeed, 0),
                        new IrConstant(2, cNinetyNine, 99),
                        new IrNumeric(3, IrNumericOperation.Add, [cycleBound, cNinetyNine], deadSeed),
                    ],
                    new IrBranch(4, new(1, [cZeroSeed, deadSeed]))
                ),
                new(1, [liveP1, deadP1], [], new IrBranch(5, new(2, [liveP1, deadP1]))),
                new(2, [liveP2, deadP2], [], new IrBranch(6, new(3, [liveP2, deadP2]))),
                new(
                    3,
                    [liveP3, deadP3],
                    [
                        new IrConstant(7, cUnitStep, 1),
                        new IrNumeric(8, IrNumericOperation.Add, [liveP3, cUnitStep], nextLive),
                        new IrNumeric(9, IrNumericOperation.Xor, [deadP3, cUnitStep], nextDead),
                        new IrNumeric(10, IrNumericOperation.LessSigned, [nextLive, cycleBound], cycleCond),
                    ],
                    new IrConditionalBranch(11, cycleCond, new(1, [nextLive, nextDead]), new(4, []))
                ),
                new(4, [], [], new IrReturn(12, [nextLive])),
            ],
            14
        );
        VerifyPipelineEquivalence("multi-block-dead-param-cycle", deadCycleBody, [5]);
        var simplifiedCycle = MethodAnalysis.Simplify(deadCycleBody).Body;
        Check(
            simplifiedCycle.Blocks.All(static b => b.Id == 0 || b.Parameters.Length <= 1)
                && !simplifiedCycle
                    .Blocks.SelectMany(static b => b.Instructions)
                    .OfType<IrNumeric>()
                    .Any(static n => n.Operation == IrNumericOperation.Xor)
                && !simplifiedCycle.Blocks.SelectMany(static b => b.Instructions).OfType<IrConstant>().Any(static c => c.Bits == 99),
            "DeadCodeEliminator prunes multi-block dead parameter cycles and cascades liveness removal to pure external inputs"
        );

        // 9. Cancellation propagates cleanly rather than producing partial or failed output.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Check(
            Throws<OperationCanceledException>(() => MethodAnalysis.BuildSsa(addrBody, cancelled.Token))
                && Throws<OperationCanceledException>(() => MethodAnalysis.Simplify(addrBody, cancelled.Token))
                && Throws<OperationCanceledException>(() => MethodAnalysis.LowerSsa(addrBody, cancelled.Token)),
            "Analysis entry points propagate OperationCanceledException"
        );
    }

    private sealed class PathTagProblem(DataFlowDirection direction) : IDataFlowProblem<int>
    {
        public DataFlowDirection Direction => direction;

        public int CreateInitialState(int blockId) => 0;

        public int CreateBoundaryState(int blockId) => 0;

        public int Meet(int current, int incoming) => current | incoming;

        public bool StateEquals(int left, int right) => left == right;

        public int TransferBlock(int blockId, int input) =>
            blockId switch
            {
                1 => input | 0b01,
                2 => input | 0b10,
                _ => input,
            };

        public int TransferEdge(CfgEdge edge, int state) =>
            direction == DataFlowDirection.Forward && edge.SourceBlockId == 0 ? (edge.EdgeOrdinal == 0 ? 0b01 : 0b10) : state;
    }
}
