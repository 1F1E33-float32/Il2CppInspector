using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static void Run(string binaryPath, string metadataPath)
    {
        VerifyInternalCallCaches();
        VerifySpanSlices();
        VerifyPinnableSpans();
        VerifyPinnableReferences();
        VerifyConstrainedRuntimeContracts();
        VerifyClassInitHelperIdentity();
        using (var fixture = BuildFixture())
        {
            VerifyTypeLatticeAlgebra(fixture);
            VerifyGuardStaticsStringsAndTokens(fixture);
            VerifySharedClassInit(fixture);
            VerifyClassInitReloads(fixture);
            VerifyPrimitivePointerLoops(fixture);
            VerifySharedMetadataInit(fixture);
            VerifyJoinedMetadataFlags(fixture);
            VerifyFieldsNestedStructsZeroStoresAndBarriers(fixture);
            VerifyAllocationDispatchAndDelegates(fixture);
            VerifyArraysBoxingCastsAndExceptions(fixture);
            VerifyStackSegregationAndReturnBuffers(fixture);
            VerifyStackSpillLiveness(fixture);
            VerifyReturnBufferLiveness(fixture);
            VerifyStackLifetimes(fixture);
            VerifyAlignedStackOffsets(fixture);
            VerifyArrayDimensions(fixture);
            VerifyAggregateCopies(fixture);
            VerifySharedGenericAddresses(fixture);
            VerifySplitConstantStoreBounds(fixture);
            VerifyPaddedScalarStores();
            VerifyDiscardedAggregateReads(fixture);
            VerifyArrayMemoryProjections(fixture);
            VerifyBulkStackCopyAndEscapeGuard(fixture);
            using (var moveFixture = BuildFixture(memoryMoveFixture: true))
            {
                Check(
                    moveFixture.Frontend.TryIdentifyHelper(
                        moveFixture.Frontend.Translate(8).Body.Function,
                        moveFixture.Recovery.Layout.HelperHints,
                        out var moveHelper
                    )
                        && moveHelper.Kind == RuntimeHelperKind.MemoryMove,
                    "A named memmove helper retains its overlap-safe contract during stack recovery"
                );
                VerifyBulkStackCopyAndEscapeGuard(moveFixture);
            }
            VerifyRawMemoryFills(fixture);
            VerifyRawMemoryCopies(fixture);
            VerifyBooleanSelections(fixture);
            VerifyFixedBuffers();
            VerifyFixedBufferSpans();
            VerifyArrayStrides(fixture);
            VerifySpanElements();
            VerifyPackedScalarsPaddingAndStructJoins(fixture);
            VerifyNativeLeafCalls(fixture);
            VerifyNativeControlFlow(fixture);
            VerifyNativeClones();
            VerifyDirectInternalCall();
            VerifyMethodCodePointers(fixture);
            VerifyInvokerCalls(fixture);
            VerifyRuntimeSizedStorage(fixture);
            VerifyDelegateThunks(fixture);
            VerifyClassHierarchyChecks(fixture);
            VerifyDominatedUnboxAndReferenceJoinLoads(fixture);
            VerifyThreadStaticDelegatesAndGuards(fixture);
            VerifyMetadataHelperAndNullGuards(fixture);
            VerifyInlineInterfaceDispatch(fixture);
            VerifySharedGenericsRgctxAndOutcomes(fixture);
        }
        VerifyRuntimeTypeShapes();
        VerifyTrailingReturnBufferCalls();
        if (!string.IsNullOrEmpty(binaryPath) && !string.IsNullOrEmpty(metadataPath))
            VerifySample(binaryPath, metadataPath);
    }

    private static void VerifyTypeLatticeAlgebra(RecoveryFixture fixture)
    {
        var objType = fixture.LayoutType("System.Object");
        var baseWidget = fixture.LayoutType("Demo.BaseWidget");
        var widget = fixture.LayoutType("Demo.Widget");
        var icompute = fixture.LayoutType("Demo.ICompute");

        var joinedSubclasses = ManagedValueType.Join(ManagedValueType.ObjectReference(widget), ManagedValueType.ObjectReference(baseWidget), objType);
        Check(
            joinedSubclasses == ManagedValueType.ObjectReference(baseWidget),
            "ManagedValueType lattice joins subclass and base class to nearest common class ancestor"
        );
        Check(
            ManagedValueType.Join(ManagedValueType.ClassPointer(widget, true), ManagedValueType.ClassPointer(baseWidget, true), objType)
                == ManagedValueType.ClassPointer(baseWidget, false),
            "Joining derived and base runtime class pointers preserves their shared virtual slots without assuming an exact class"
        );

        var joinedInterface = ManagedValueType.Join(ManagedValueType.ObjectReference(widget), ManagedValueType.ObjectReference(icompute), objType);
        Check(
            joinedInterface == ManagedValueType.ObjectReference(icompute),
            "ManagedValueType lattice joins implementing class and interface to the interface type"
        );

        var joinedZeroAndNull = ManagedValueType.Join(
            ManagedValueType.Zero,
            ManagedValueType.Join(ManagedValueType.Null(widget), ManagedValueType.ObjectReference(widget), objType),
            objType
        );
        Check(
            joinedZeroAndNull == ManagedValueType.ObjectReference(widget),
            "ManagedValueType lattice absorbs polymorphic zero and null into concrete object reference"
        );

        var conflict = ManagedValueType.Join(
            ManagedValueType.Scalar(fixture.LayoutType("System.Int32")),
            ManagedValueType.ObjectReference(widget),
            objType
        );
        Check(conflict == ManagedValueType.Conflict, "ManagedValueType lattice joins incompatible scalar and object reference to Conflict");

        var identity = fixture.Methods["GenericUtil.Identity"];
        var other = fixture.Methods["GenericUtil.Uninstantiated"];
        Check(
            ManagedValueType.Join(
                ManagedValueType.StackSlot(0, identity.GetGenericArguments()[0]),
                ManagedValueType.StackSlot(1, other.GetGenericArguments()[0]),
                objType
            ) == ManagedValueType.Conflict,
            "Joining stack addresses does not equate unrelated generic parameters with the same position"
        );
        using var scope = GenericSubstitutionScope.Enter(identity, fixture.GenericIdentityInt);
        Check(
            fixture.Frontend.TryDescribeCallSignature(other.MakeGenericMethod(identity.GetGenericArguments()), out var signature)
                && signature.NativeReturnType == IrType.Int32
                && scope.ToConcrete(other.GetGenericArguments()[0]) == other.GetGenericArguments()[0],
            "Callee ABI substitutes caller-owned generic arguments and rejects an unrelated method's parameter at the same position"
        );
    }

    private static void VerifyNativeLeafCalls(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.Eval"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var result = new IrValue(native.ValueCount, IrType.Int32);
        var target = native.Function with { ManagedMethods = [] };
        var call = new IrDirectCall(1, target, native.Signature, native.Blocks[0].Parameters, [result], false);
        var caller = native with
        {
            ValueCount = native.ValueCount + 1,
            Blocks = [new(0, native.Blocks[0].Parameters, [call], new IrReturn(2, [result]))],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, caller);
        var mismatched = caller with
        {
            Blocks = caller.Blocks.SetItem(
                0,
                caller.Blocks[0] with
                {
                    Instructions = [call with { Target = target with { CodeAddress = target.CodeAddress + 1 } }],
                }
            ),
        };
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered).OfType<IrFieldLoad>().Any(static f => f.FieldChain is [{ Name: "Count" }])
                && AllInstructions(recovered).OfType<IrNumeric>().Any(static n => n.Operation == IrNumericOperation.Add)
                && fixture.Recovery.RecoverTranslatedBody(method, mismatched).Status == RecoveryStatus.Partial,
            "An unlabelled native leaf recovers its field access and arithmetic only when function identity and code address agree"
        );
    }

    private static void VerifyDirectInternalCall()
    {
        using var fixture = BuildFixture(internalCallFixture: true, directInternalCall: true);
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var call = native.Blocks[0].Instructions.OfType<IrDirectCall>().Single();
        var caller = native with { Function = native.Function with { CodeAddress = native.Function.CodeAddress + 1 } };
        var result = fixture.Recovery.RecoverTranslatedBody(method, caller);
        var invalid = caller with
        {
            Blocks =
            [
                caller.Blocks[0] with
                {
                    Instructions = [call with { Target = call.Target with { CodeAddress = call.Target.CodeAddress + 1 } }],
                },
            ],
        };
        Check(
            result.Status == RecoveryStatus.Complete
                && AllInstructions(result).OfType<IrManagedCall>().Single().Method == method
                && fixture.Recovery.Recover(method).Status == RecoveryStatus.NoBody
                && fixture.Recovery.RecoverTranslatedBody(method, invalid with { Function = native.Function }).Status == RecoveryStatus.Partial
                && fixture.Recovery.RecoverTranslatedBody(method, invalid).Status == RecoveryStatus.Partial,
            "Direct InternalCall forwarding restores the runtime declaration and rejects a different native implementation at the same wrapper address"
        );
    }

    private static void VerifyNativeControlFlow(RecoveryFixture fixture)
    {
        var nested = RecoverNestedNativeFrame(fixture);
        Check(
            nested.Status == RecoveryStatus.Complete && !AllInstructions(nested).Any(i => i is IrGlobalRead or IrGlobalWrite or IrDirectCall),
            "Nested caller and callee native frames recover without retaining shared stack-pointer operations"
        );
        var method = fixture.Methods["Widget.GuardStaticsAndTokens"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var result = new IrValue(native.ValueCount, IrType.Int32);
        var call = new IrDirectCall(1, native.Function with { ManagedMethods = [] }, native.Signature, native.Blocks[0].Parameters, [result], false);
        var caller = native with
        {
            ValueCount = native.ValueCount + 1,
            Blocks = [new(0, native.Blocks[0].Parameters, [call], new IrReturn(2, [result]))],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, caller);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered).OfType<IrStaticFieldStore>().Any()
                && AllInstructions(recovered).OfType<IrStringLiteral>().Any(),
            "Bounded native CFG expansion preserves guarded side effects, call operands and return-value flow in verified SSA"
        );

        method = fixture.Methods["Widget.SumPairViaStack"];
        native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var first = new IrValue(native.ValueCount, IrType.Int32);
        var second = new IrValue(native.ValueCount + 1, IrType.Int32);
        call = new IrDirectCall(1, native.Function with { ManagedMethods = [] }, native.Signature, native.Blocks[0].Parameters, [first], false);
        caller = native with
        {
            ValueCount = native.ValueCount + 2,
            Blocks = [new(0, native.Blocks[0].Parameters, [call, call with { Address = 2, Results = [second] }], new IrReturn(3, [second]))],
        };
        recovered = fixture.Recovery.RecoverTranslatedBody(method, caller);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && recovered.Body.LocalSlots.Length >= 2
                && AllInstructions(recovered).OfType<IrSlotAddress>().Select(static a => a.SlotIndex).Distinct().Count() >= 2
                && !AllInstructions(recovered).Any(static i => i is IrGlobalRead or IrGlobalWrite or IrDirectCall),
            "Repeated native calls isolate each callee shadow frame and remap local slots without aliasing caller storage"
        );

        var escaped = MethodAnalysis.Simplify(fixture.Frontend.Translate(fixture.Methods["Widget.EscapedStackAndTrap"]).Body).Body;
        var input = new IrValue(0, IrType.Int32);
        var literal = new IrValue(1, IrType.Int32);
        var context = new IrValue(2, IrType.Int32);
        var returned = new IrValue(3, IrType.Int32);
        foreach (var flag in new ulong?[] { 0, 1, null })
        {
            var callSite = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [input],
                        [
                            new IrConstant(1, literal, flag ?? 0),
                            new IrConstant(2, context, 0),
                            new IrDirectCall(
                                3,
                                escaped.Function with
                                {
                                    ManagedMethods = [],
                                },
                                escaped.Signature,
                                [flag is null ? input : literal, context],
                                [returned],
                                false
                            ),
                        ],
                        new IrReturn(4, [returned])
                    ),
                ],
                4
            );
            ImmutableArray<ManagedValueType> types = [ManagedValueType.Scalar(fixture.LayoutType("System.Int32")), default, default, default];
            ImmutableArray<ManagedLocalSlot> slots = [];
            var expanded = new NativeControlFlowInliner().Rewrite(
                callSite,
                fixture.Frontend,
                fixture.Recovery.Layout,
                types,
                ref slots,
                callerMethod: method
            );
            IrVerifier.Verify(expanded, IrVerificationMode.Ssa);
            Check(
                flag == 0
                    ? expanded.Blocks.Any(static b => b.Terminator is IrTrap)
                        && !expanded.Blocks.SelectMany(static b => b.Instructions).Any(static i => i is IrDirectCall or IrGlobalRead or IrGlobalWrite)
                    : ReferenceEquals(callSite, expanded),
                "Native preparation eliminates an unreachable escaping frame only for a proven zero argument and retains the selected trap"
            );
        }
    }

    private static void VerifyInternalCallCaches()
    {
        using var fixture = BuildFixture(internalCallFixture: true);
        var nativeMethod = fixture.Methods["Widget.StandaloneClassInit"];
        var translated = MethodAnalysis.Simplify(fixture.Frontend.Translate(nativeMethod).Body).Body;
        var extra = new IrValue(translated.ValueCount, IrType.Int32);
        var caller = translated with
        {
            Signature = translated.Signature with { Parameters = translated.Signature.Parameters.Add(IrType.Int32) },
            Blocks = translated.Blocks.SetItem(0, translated.Blocks[0] with { Parameters = translated.Blocks[0].Parameters.Add(extra) }),
            ValueCount = translated.ValueCount + 1,
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(fixture.Methods["Widget.CallResolvedGeneric"], caller);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered).OfType<IrManagedCall>().Single().Method == nativeMethod
                && fixture.Recovery.Recover(nativeMethod).Status == RecoveryStatus.NoBody,
            "Verified internal-call cache restores the caller's managed call and preserves the runtime implementation of the declaration"
        );
        var mismatchedCache = caller with
        {
            Blocks =
            [
                .. caller.Blocks.Select(static b =>
                    b with
                    {
                        Instructions =
                        [
                            .. b.Instructions.Select(static i => i is IrStore store ? store with { Access = store.Access with { Offset = 4 } } : i),
                        ],
                    }
                ),
            ],
        };
        Check(
            fixture.Recovery.RecoverTranslatedBody(fixture.Methods["Widget.CallResolvedGeneric"], mismatchedCache).Status == RecoveryStatus.Partial
                && !fixture.Frontend.IsRuntimeInternalCallWrapper(
                    nativeMethod,
                    translated with
                    {
                        Blocks = translated.Blocks.SetItem(
                            0,
                            translated.Blocks[0] with
                            {
                                Instructions = translated.Blocks[0].Instructions.Add(new IrGlobalWrite(1, 0, translated.Blocks[0].Parameters[0])),
                            }
                        ),
                    }
                ),
            "Internal-call recovery rejects a resolver result stored into a different cache slot"
        );
    }

    private static void VerifyGuardStaticsStringsAndTokens(RecoveryFixture fixture)
    {
        var result = fixture.Recovery.Recover(fixture.Methods["Widget.GuardStaticsAndTokens"]);
        Check(
            result.Status == RecoveryStatus.Complete && result.Diagnostics.IsEmpty,
            "Lazy metadata guard, cctor guard, static field update, field token and inline string init recover completely"
        );

        var insts = AllInstructions(result);
        Check(
            !insts.Any(static i => i is IrLoad or IrStore or IrDirectCall or IrRuntimeClassInit),
            "Lazy metadata flag load, InitializeRuntimeMetadata calls and implied cctor guard are completely eliminated"
        );
        Check(
            insts.OfType<IrStaticFieldLoad>().Any(static f => f.FieldChain is [{ Name: "SharedTotal" }])
                && insts.OfType<IrStaticFieldStore>().Any(static f => f.FieldChain is [{ Name: "SharedTotal" }]),
            "Static field load and store resolve through Il2CppClass.static_fields"
        );
        Check(
            insts.OfType<IrFieldToken>().Any(static f => f.Field.Name == "SharedTotal")
                && insts.OfType<IrStringLiteral>().Any(static s => s.Value == "HelloRecovery"),
            "RuntimeFieldHandle argument and inline metadata-initialized string literal recover to typed IR tokens"
        );
        var stringRes = insts.OfType<IrStringLiteral>().Single().Result;
        Check(
            result.Body.Parameters is [{ ParameterIndex: 0, IsThis: false, ParameterType.FullName: "System.Int32" }]
                && result.Body.Body.Blocks[0].Parameters.Length == 1
                && result.Body.ValueTypes[stringRes.Id].Type.FullName == "System.String",
            "Entry signature strips unused hidden MethodInfo parameter and preserves compacted ValueTypes"
        );

        var standalone = fixture.Recovery.Recover(fixture.Methods["Widget.StandaloneClassInit"]);
        Check(
            standalone.Status == RecoveryStatus.Complete
                && AllInstructions(standalone).OfType<IrRuntimeClassInit>().Any(static c => c.TargetType.FullName == "Demo.Widget"),
            "Standalone cctor guard without subsequent static member access preserves explicit IrRuntimeClassInit"
        );
    }

    private static void VerifySharedClassInit(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = body.Blocks[0].Parameters;
        var init = fixture.Frontend.Translate(5).Body.Function;
        var next = body.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var usage = Value();
        var klass = Value();
        var firstFlag = Value();
        var secondFlag = Value();
        var forwarded = Value();
        var result = Value();
        var flagAccess = new IrMemoryAccess(0, (uint)fixture.Recovery.Layout.ClassCctorFinishedOffset, 2, 4, false);
        var guards = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    args,
                    [new IrConstant(1, usage, UsageTypeWidget), new IrLoad(2, new(0, 0, 2, 4, false), usage, klass)],
                    new IrConditionalBranch(3, args[0], new(1, []), new(2, []))
                ),
                new(
                    1,
                    [],
                    [new IrLoad(4, flagAccess, klass, firstFlag)],
                    new IrConditionalBranch(5, firstFlag, new(4, [args[0]]), new(3, [args[0]]))
                ),
                new(
                    2,
                    [],
                    [new IrLoad(6, flagAccess, klass, secondFlag)],
                    new IrConditionalBranch(7, secondFlag, new(4, [args[1]]), new(3, [args[1]]))
                ),
                new(3, [forwarded], [new IrDirectCall(8, init, new([IrType.Int32], []), [klass], [], false)], new IrBranch(9, new(4, [forwarded]))),
                new(4, [result], [], new IrReturn(10, [result])),
            ],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, guards);
        Check(
            recovered.Status == RecoveryStatus.Complete && AllInstructions(recovered).OfType<IrRuntimeClassInit>().Any(),
            "Shared static constructor guards preserve initialization and forward each caller's argument"
        );
        var mismatch = guards with { Blocks = guards.Blocks.SetItem(3, guards.Blocks[3] with { Terminator = new IrBranch(9, new(4, [args[0]])) }) };
        Check(
            fixture.Recovery.RecoverTranslatedBody(method, mismatch).Status == RecoveryStatus.Partial,
            "A slow path returning a different value from its fast path cannot be folded as a class initialization guard"
        );
    }

    private static void VerifySharedMetadataInit(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = body.Blocks[0].Parameters;
        var init = fixture.Frontend.Translate(3).Body.Function;
        var next = body.ValueCount;
        IrValue V() => new(next++, IrType.Int32);
        var flagA = V();
        var flagB = V();
        var typeA = V();
        var typeB = V();
        var testedA = V();
        var testedB = V();
        var flag = V();
        var usage = V();
        var one = V();
        var selected = V();
        var klass = V();
        var obj = V();
        var result = V();
        var word = new IrMemoryAccess(0, 0, 2, 4, false);
        var flagByte = new IrMemoryAccess(0, 0, 0, 1, false);
        IrMethodBody Build(bool mismatchedFlag) =>
            body with
            {
                ValueCount = next,
                Blocks =
                [
                    new(
                        0,
                        args,
                        [
                            new IrConstant(1, flagA, BssInitFlagA),
                            new IrConstant(2, flagB, BssInitFlagA + 1),
                            new IrConstant(3, typeA, UsageTypeWidget),
                            new IrConstant(4, typeB, UsageTypeException),
                        ],
                        new IrConditionalBranch(5, args[0], new(1, []), new(2, []))
                    ),
                    new(
                        1,
                        [],
                        [new IrLoad(6, flagByte, flagA, testedA)],
                        new IrConditionalBranch(7, testedA, new(4, [typeA]), new(3, [mismatchedFlag ? flagB : flagA, typeA]))
                    ),
                    new(
                        2,
                        [],
                        [new IrLoad(8, flagByte, flagB, testedB)],
                        new IrConditionalBranch(9, testedB, new(4, [typeB]), new(3, [flagB, typeB]))
                    ),
                    new(
                        3,
                        [flag, usage],
                        [
                            new IrDirectCall(10, init, new([IrType.Int32], []), [usage], [], false),
                            new IrConstant(11, one, 1),
                            new IrStore(12, flagByte, flag, one),
                        ],
                        new IrBranch(13, new(4, [usage]))
                    ),
                    new(
                        4,
                        [selected],
                        [
                            new IrLoad(14, word, selected, klass),
                            new IrDirectCall(
                                15,
                                fixture.Frontend.Translate(6).Body.Function,
                                new([IrType.Int32], [IrType.Int32]),
                                [klass],
                                [obj],
                                false
                            ),
                            new IrNumeric(16, IrNumericOperation.EqualZero, [obj], result),
                        ],
                        new IrReturn(17, [result])
                    ),
                ],
            };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, Build(false));
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered)
                    .OfType<IrNewObject>()
                    .Select(static i => i.ObjectType.FullName)
                    .Order()
                    .SequenceEqual(["Demo.Widget", "System.Exception"])
                && fixture.Recovery.RecoverTranslatedBody(method, Build(true)).Status == RecoveryStatus.Partial,
            "Shared metadata initialization binds each class and requires the tested flag to match the stored flag"
        );
        RecoveryResult MaskedFlag(ulong bits)
        {
            var sample = Build(false);
            var guard = sample.Blocks[1];
            var mask = V();
            var masked = V();
            var branch = (IrConditionalBranch)guard.Terminator;
            return fixture.Recovery.RecoverTranslatedBody(
                method,
                sample with
                {
                    ValueCount = next,
                    Blocks = sample.Blocks.SetItem(
                        1,
                        guard with
                        {
                            Instructions =
                            [
                                .. guard.Instructions,
                                new IrConstant(6, mask, bits),
                                new IrNumeric(6, IrNumericOperation.And, [testedA, mask], masked),
                            ],
                            Terminator = branch with { Condition = masked },
                        }
                    ),
                }
            );
        }
        Check(
            MaskedFlag(1).Status == RecoveryStatus.Complete && MaskedFlag(2).Status == RecoveryStatus.Partial,
            "The mask of an initialization guard must select the bit set by the verified metadata helper path"
        );
    }

    private static void VerifyFieldsNestedStructsZeroStoresAndBarriers(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.MutateFieldsAndBarriers"];
        var result = fixture.Recovery.Recover(method);
        Check(
            result.Status == RecoveryStatus.Complete && result.Diagnostics.IsEmpty,
            "Inherited fields, nested struct subfield chains, coalesced zero stores and GC write barriers recover completely"
        );

        var insts = AllInstructions(result);
        var fieldStores = insts.OfType<IrFieldStore>().ToArray();
        var fieldLoads = insts.OfType<IrFieldLoad>().ToArray();

        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = native.Blocks[0].Parameters;
        var zero = new IrValue(native.ValueCount, IrType.Int64);
        var zeroWord = new IrValue(native.ValueCount + 1, IrType.Int32);
        var countOffset = (uint)method.DeclaringType.DeclaredFields.Single(static f => f.Name == "Count").Offset;
        var labelOffset = (uint)method.DeclaringType.DeclaredFields.Single(static f => f.Name == "Label").Offset;
        RecoveryResult Clear(uint lastOffset, bool displaced = false, bool readBetween = false)
        {
            var delta = new IrValue(native.ValueCount + 2, IrType.Int32);
            var pointer = new IrValue(native.ValueCount + 3, IrType.Int32);
            var observed = new IrValue(native.ValueCount + 4, IrType.Int32);
            var instructions = new List<IrInstruction>
            {
                new IrConstant(1, zero, 0),
                new IrConstant(2, zeroWord, 0),
                new IrConstant(2, delta, 4),
                new IrNumeric(2, IrNumericOperation.Add, [args[0], delta], pointer),
                new IrStore(3, new(0, displaced ? countOffset - 3 : countOffset + 1, 0, 4, false), displaced ? pointer : args[0], zeroWord),
            };
            if (readBetween)
                instructions.Add(new IrLoad(3, new(0, countOffset, 2, 4, false), args[0], observed));
            instructions.Add(new IrStore(4, new(0, lastOffset, 0, 8, false), args[0], zero));
            return fixture.Recovery.RecoverTranslatedBody(
                method,
                native with
                {
                    ValueCount = native.ValueCount + 5,
                    Blocks = [new(0, args, [.. instructions], new IrReturn(5, [readBetween ? observed : zeroWord]))],
                }
            );
        }
        var completeClear = Clear(countOffset);
        Check(
            completeClear.Status == RecoveryStatus.Complete
                && AllInstructions(completeClear)
                    .OfType<IrFieldStore>()
                    .Select(static s => s.FieldChain[^1].Name)
                    .Order()
                    .SequenceEqual(["Count", "Label"])
                && Clear(labelOffset + 1).Status == RecoveryStatus.Partial,
            "Overlapping zero stores can clear a complete scalar and reference, while a partial reference remains unresolved"
        );

        Check(
            Clear(countOffset, displaced: true).Status == RecoveryStatus.Complete
                && Clear(countOffset, readBetween: true).Status == RecoveryStatus.Partial,
            "Overlapping clears recognize equivalent displaced bases but cannot cross an observable read"
        );

        RecoveryResult PackedFields(bool corruptReference, bool maskedJoin = false)
        {
            var extended = new IrValue(native.ValueCount, IrType.Int64);
            var shift = new IrValue(native.ValueCount + 1, IrType.Int64);
            var shifted = new IrValue(native.ValueCount + 2, IrType.Int64);
            var lowBits = new IrValue(native.ValueCount + 3, IrType.Int64);
            var packed = new IrValue(native.ValueCount + 4, IrType.Int64);
            var spilled = new IrValue(native.ValueCount + 5, IrType.Int64);
            var count = new IrValue(native.ValueCount + 6, IrType.Int32);
            var joined = new IrValue(native.ValueCount + 7, IrType.Int64);
            var lowMask = new IrValue(native.ValueCount + 8, IrType.Int64);
            var highMask = new IrValue(native.ValueCount + 9, IrType.Int64);
            var unknownLow = new IrValue(native.ValueCount + 10, IrType.Int64);
            var merged = new IrValue(native.ValueCount + 11, IrType.Int64);
            return fixture.Recovery.RecoverTranslatedBody(
                method,
                native with
                {
                    ValueCount = native.ValueCount + 12,
                    Blocks =
                    [
                        new(
                            0,
                            args,
                            [
                                new IrNumeric(1, IrNumericOperation.ExtendUnsigned, [args[1]], extended),
                                new IrConstant(2, shift, 32),
                                new IrNumeric(3, IrNumericOperation.ShiftLeft, [extended, shift], shifted),
                                new IrConstant(4, lowBits, corruptReference ? 0x100000003UL : 3UL),
                                new IrNumeric(5, IrNumericOperation.Or, [shifted, lowBits], packed),
                                .. maskedJoin ? Array.Empty<IrInstruction>() : [new IrSlotStore(6, 0, fixture.LayoutType("System.Int64"), packed)],
                            ],
                            maskedJoin ? new IrConditionalBranch(7, args[0], new(1, [packed]), new(2, [])) : new IrBranch(7, new(1, []))
                        ),
                        new(
                            1,
                            maskedJoin ? [joined] : [],
                            [
                                .. maskedJoin
                                    ? new IrInstruction[]
                                    {
                                        new IrConstant(8, lowMask, uint.MaxValue),
                                        new IrConstant(8, highMask, 0xFFFFFFFF00000000UL),
                                        new IrNumeric(8, IrNumericOperation.And, [joined, lowMask], unknownLow),
                                        new IrNumeric(8, IrNumericOperation.Or, [unknownLow, shifted], merged),
                                        new IrNumeric(8, IrNumericOperation.And, [merged, highMask], spilled),
                                    }
                                    : [new IrSlotLoad(8, 0, fixture.LayoutType("System.Int64"), spilled)],
                                new IrStore(9, new(0, countOffset, 2, 8, false), args[0], spilled),
                                new IrLoad(10, new(0, countOffset, 2, 4, false), args[0], count),
                            ],
                            new IrReturn(11, [count])
                        ),
                        .. maskedJoin ? new IrBlock[] { new(2, [], [], new IrBranch(12, new(1, [lowBits]))) } : [],
                    ],
                }
            );
        }
        var packedFields = PackedFields(false);
        Check(
            packedFields.Status == RecoveryStatus.Complete
                && AllInstructions(packedFields)
                    .OfType<IrFieldStore>()
                    .Any(s => s.FieldChain[^1].Name == "Label" && s.Value == packedFields.Body.Body.Blocks[0].Parameters[1])
                && !AllInstructions(packedFields).Any(i => i is IrSlotLoad or IrSlotStore)
                && PackedFields(true).Status == RecoveryStatus.Partial,
            "Spilled packed fields retain the original object reference; bitwise modification of a reference word stays unresolved"
        );

        var maskedFields = PackedFields(false, maskedJoin: true);
        Check(
            maskedFields.Status == RecoveryStatus.Complete
                && AllInstructions(maskedFields)
                    .OfType<IrFieldStore>()
                    .Any(s => s.FieldChain[^1].Name == "Label" && s.Value == maskedFields.Body.Body.Blocks[0].Parameters[1]),
            "A fully masked unknown join word cannot hide the surviving original object reference"
        );

        Check(
            fieldStores.Any(static s => s.FieldChain is [{ Name: "Count" }])
                && fieldStores.Count(static s => s.FieldChain is [{ Name: "Label" }]) == 2
                && insts.OfType<IrNullConstant>().Any(static n => n.ReferenceType.FullName == "System.String"),
            "Coalesced 64-bit zero store splits into scalar 0 field store and typed IrNullConstant reference field store, followed by write-barrier store"
        );
        Check(
            fieldLoads.Any(static l => l.FieldChain is [{ DeclaringType.Name: "BaseWidget", Name: "BaseId" }])
                && fieldStores.Any(static s => s.FieldChain is [{ Name: "Coords" }, { Name: "Y" }])
                && fieldLoads.Any(static l => l.FieldChain is [{ Name: "Coords" }, { Name: "Y" }]),
            "BestTraversal resolves inherited BaseWidget field and nested Widget.Coords.Y struct subfield chain"
        );
    }

    private static void VerifyAllocationDispatchAndDelegates(RecoveryFixture fixture)
    {
        var result = fixture.Recovery.Recover(fixture.Methods["Widget.ConstructAndDispatch"]);
        Check(
            result.Status == RecoveryStatus.Complete && result.Diagnostics.IsEmpty,
            "Object newobj fusion, delegate construction, virtual dispatch, interface dispatch and delegate invoke recover completely"
        );

        var insts = AllInstructions(result);
        Check(
            insts
                .OfType<IrNewObject>()
                .Any(static n => n.ObjectType.FullName == "Demo.Widget" && n.Constructor is not null && n.Arguments.Length == 1),
            "ObjectNew allocation fuses with matching instance constructor into IrNewObject"
        );
        Check(
            insts
                .OfType<IrNewDelegate>()
                .Any(static d => d.DelegateType.FullName == "Demo.IntCallback" && d.TargetMethod.Name == "Eval" && d.IsVirtualTarget),
            "Delegate allocation and constructor fuse into IrNewDelegate with virtual target method metadata"
        );
        Check(
            insts.OfType<IrManagedCall>().Any(static c => c.DispatchKind == IrManagedCallKind.Virtual && c.Method.Name == "Eval")
                && insts.OfType<IrManagedCall>().Any(static c => c.DispatchKind == IrManagedCallKind.Interface && c.Method.Name == "Compute")
                && insts.OfType<IrManagedCall>().Any(static c => c.DispatchKind == IrManagedCallKind.DelegateInvoke && c.Method.Name == "Invoke"),
            "Virtual vtable slot, interface lookup invoker and delegate Invoke recover distinct IrManagedCallKind dispatches"
        );
        Check(
            !insts.Any(static i => i is IrLoad or IrIndirectCall or IrDirectCall),
            "Dead vtable, VirtualInvokeData and InterfaceLookup instructions are swept after dispatch recovery"
        );
    }

    private static void VerifyArraysBoxingCastsAndExceptions(RecoveryFixture fixture)
    {
        var result = fixture.Recovery.Recover(fixture.Methods["Widget.ArraysBoxingCastsAndThrows"]);
        Check(
            result.Status == RecoveryStatus.Complete && result.Diagnostics.IsEmpty,
            "SZArray allocation, array length/element/subfield access, boxing, type checks, unboxing, typeof and throws recover completely"
        );

        var insts = AllInstructions(result);
        var terms = result.Body.Body.Blocks.Select(static b => b.Terminator).ToArray();

        Check(
            insts.OfType<IrNewArray>().Any(static a => a.ArrayType.FullName == "System.Int32[]" && a.Lengths.Length == 1)
                && insts.OfType<IrArrayLength>().Any()
                && insts.OfType<IrArrayStore>().Any(static s => s.ElementType.FullName == "System.Int32")
                && insts.OfType<IrArrayLoad>().Any(static l => l.ElementType.FullName == "System.Int32")
                && insts.OfType<IrArrayElementAddress>().Any(static a => a.ElementType.FullName == "Demo.InnerPair")
                && insts.OfType<IrFieldLoad>().Any(static f => f.FieldChain is [{ Name: "Y" }]),
            "Array newarr, ldlen, stelem, ldelem and struct-element subfield ldelema+ldfld recover accurately"
        );
        Check(
            insts.OfType<IrBox>().Any(static b => b.ValueType.FullName == "System.Int32")
                && insts.OfType<IrTypeCheck>().Any(static t => t.Kind == IrTypeCheckKind.IsInst && t.TargetType.FullName == "System.Int32")
                && insts.OfType<IrTypeCheck>().Any(static t => t.Kind == IrTypeCheckKind.CastClass && t.TargetType.FullName == "System.Int32")
                && insts.OfType<IrUnbox>().Any(static u => u.ValueType.FullName == "System.Int32")
                && insts.OfType<IrTypeToken>().Any(static t => t.AsSystemType && t.TargetType.FullName == "Demo.Widget"),
            "ValueBox (including BSS primitive class), IsInst, CastClass, ObjectUnbox and typeof(Widget) recover to typed operations"
        );
        Check(
            terms.OfType<IrThrowRuntimeException>().Any(static t => t.Kind == RuntimeExceptionKind.NullReference)
                && terms.OfType<IrThrow>().Any()
                && !terms.Any(static t => t is IrTrap or IrUnresolvedTerminator),
            "Noreturn exception helpers replace trailing native traps with IrThrowRuntimeException and IrThrow terminators"
        );
    }

    private static void VerifyStackSegregationAndReturnBuffers(RecoveryFixture fixture)
    {
        var makePair = fixture.Recovery.Recover(fixture.Methods["Widget.MakePair"]);
        Check(
            makePair.Status == RecoveryStatus.Complete
                && makePair.Body.ReturnType.FullName == "Demo.InnerPair"
                && makePair.Body.Parameters.Length == 2
                && makePair.Body.Body.Signature.Results is [IrType.Aggregate]
                && makePair.Body.LocalSlots is [{ SlotType.FullName: "Demo.InnerPair" }],
            "Struct-returning MakePair promotes hidden ReturnBuffer parameter into a typed local slot and Aggregate return value"
        );

        var makePairMethod = fixture.Methods["Widget.MakePair"];
        var nativePair = MethodAnalysis.Simplify(fixture.Frontend.Translate(makePairMethod).Body).Body;
        var packed = new IrValue(nativePair.ValueCount, IrType.Int64);
        var packedBody = nativePair with
        {
            Blocks =
            [
                nativePair.Blocks[0] with
                {
                    Instructions =
                    [
                        new IrConstant(1, packed, 0x11223344FFFFFFF9),
                        new IrStore(2, new(0, 0, 2, 8, false), nativePair.Blocks[0].Parameters[0], packed),
                    ],
                    Terminator = new IrReturn(3, []),
                },
            ],
            ValueCount = nativePair.ValueCount + 1,
        };
        var packedPair = fixture.Recovery.RecoverTranslatedBody(makePairMethod, packedBody);
        var packedInstructions = AllInstructions(packedPair);
        var constants = packedInstructions.OfType<IrConstant>().ToDictionary(static c => c.Result, static c => c.Bits);
        Check(
            packedPair.Status == RecoveryStatus.Complete
                && packedInstructions
                    .OfType<IrFieldStore>()
                    .Any(s => s.FieldChain[^1].Name == "X" && constants.GetValueOrDefault(s.Value) == 0xFFFFFFF9)
                && packedInstructions
                    .OfType<IrFieldStore>()
                    .Any(s => s.FieldChain[^1].Name == "Y" && constants.GetValueOrDefault(s.Value) == 0x11223344),
            "Coalesced struct-return store preserves both nonzero field bit patterns and promotes the hidden return buffer"
        );

        var sumPair = fixture.Recovery.Recover(fixture.Methods["Widget.SumPairViaStack"]);
        Check(
            sumPair.Status == RecoveryStatus.Complete
                && sumPair.Diagnostics.IsEmpty
                && sumPair.Body.LocalSlots is [{ SlotType.FullName: "Demo.InnerPair" }],
            "Caller SumPairViaStack segregates shadow-stack frame into InnerPair local slot and eliminates stack-pointer globals"
        );
        var sumInsts = AllInstructions(sumPair);
        Check(
            !sumInsts.Any(static i => i is IrGlobalRead or IrGlobalWrite or IrLoad or IrStore)
                && sumInsts.OfType<IrInitValue>().Any(static z => z.ValueType.FullName == "Demo.InnerPair")
                && sumInsts.OfType<IrManagedCall>().Any(static c => c.Method.Name == "MakePair" && c.Result is { Type: IrType.Aggregate })
                && sumInsts.OfType<IrSlotStore>().Any(static s => s.SlotType.FullName == "Demo.InnerPair"),
            "Shadow-stack MemoryZero, ReturnBuffer call argument and struct field reads lower into IrInitValue, IrManagedCall+IrSlotStore and IrFieldLoad"
        );
    }

    private static void VerifyStackSpillLiveness(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        var oldSp = new IrValue(next++, IrType.Int32);
        var size = new IrValue(next++, IrType.Int32);
        var frame = new IrValue(next++, IrType.Int32);
        var wide = new IrValue(next++, IrType.Int64);
        var observed = new IrValue(next++, IrType.Int64);
        var copied = new IrValue(next++, IrType.Int64);
        var combined = new IrValue(next++, IrType.Int64);
        var result = new IrValue(next++, IrType.Int32);
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        var body = native with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    args,
                    [
                        new IrGlobalRead(1, global, oldSp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, size], frame),
                        new IrGlobalWrite(4, global, frame),
                        new IrNumeric(5, IrNumericOperation.ExtendUnsigned, [args[0]], wide),
                        new IrStore(6, new(0, 0, 3, 8, false), frame, wide),
                    ],
                    new IrConditionalBranch(7, args[0], new(1, []), new(2, []))
                ),
                new(1, [], [new IrStore(8, new(0, 1, 0, 1, false), frame, args[1])], new IrBranch(9, new(2, []))),
                new(
                    2,
                    [],
                    [new IrLoad(10, new(0, 0, 3, 8, false), frame, observed), new IrStore(11, new(0, 0, 3, 8, false), frame, wide)],
                    new IrBranch(12, new(3, []))
                ),
                new(
                    3,
                    [],
                    [
                        new IrLoad(13, new(0, 0, 3, 8, false), frame, copied),
                        new IrNumeric(14, IrNumericOperation.Xor, [observed, copied], combined),
                        new IrNumeric(15, IrNumericOperation.Wrap, [combined], result),
                        new IrGlobalWrite(16, global, oldSp),
                    ],
                    new IrReturn(17, [result])
                ),
            ],
        };
        var (promoted, _) = StackFrameSegregator.Segregate(body, fixture.Frontend, fixture.Recovery.Layout, []);
        IrVerifier.Verify(promoted, IrVerificationMode.Ssa);
        var instructions = promoted.Blocks.SelectMany(static b => b.Instructions).ToArray();
        Check(
            instructions.OfType<IrStore>().Select(static s => s.Address).SequenceEqual([6UL, 8UL])
                && instructions.OfType<IrLoad>().Select(static l => l.Result).SequenceEqual([observed])
                && instructions.OfType<IrNumeric>().Single(static n => n.Operation == IrNumericOperation.Xor).Inputs.SequenceEqual([observed, wide]),
            "Stack spill promotion forwards across blocks, retains a partially overwritten value at a branch join, and removes only unobservable stores"
        );

        var aggregate = new IrValue(next++, IrType.Aggregate);
        var pairType = fixture.LayoutType("Demo.InnerPair");
        var typedCopy = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    args,
                    [
                        new IrGlobalRead(1, global, oldSp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, size], frame),
                        new IrGlobalWrite(4, global, frame),
                        new IrManagedCall(
                            5,
                            IrManagedCallKind.Static,
                            fixture.Methods["Widget.MakePair"],
                            null,
                            [args[0], args[1]],
                            aggregate,
                            false
                        ),
                        new IrIndirectStore(6, frame, pairType, aggregate),
                        new IrLoad(7, new(0, 4, 2, 4, false), frame, result),
                        new IrGlobalWrite(8, global, oldSp),
                    ],
                    new IrReturn(9, [result])
                ),
            ],
        };
        var typedResult = fixture.Recovery.RecoverTranslatedBody(method, typedCopy);
        Check(
            typedResult.Status == RecoveryStatus.Complete
                && AllInstructions(typedResult).OfType<IrFieldLoad>().Any(static f => f.FieldChain is [{ Name: "Y" }])
                && !AllInstructions(typedResult).Any(static i => i is IrLoad or IrStore or IrIndirectStore),
            "A field read uses the reaching aggregate value and removes its unobserved shadow-stack copy"
        );
    }

    private static void VerifyMetadataHelperAndNullGuards(RecoveryFixture fixture)
    {
        var hints = fixture.Recovery.Layout.HelperHints;
        var wasm = new WasmFixture { Memory = true };
        wasm.Types.Add(([0x7F, 0x7F, 0x7F, 0x7F], [0x7F]));
        wasm.Types.Add(([0x7F], [0x7F]));
        wasm.Imports.Add(0);
        foreach (var tokenOffset in new[] { hints.MethodTokenOffset, hints.MethodTokenOffset + 4 })
        {
            wasm.Functions.Add(
                (
                    1,
                    Bytes(w =>
                    {
                        LocalGet(w, 0);
                        Load32(w, (uint)hints.MethodRgctxDataOffset);
                        w.Write(new byte[] { 0x04, 0x40, 0x05 });
                        LocalGet(w, 0);
                        Load32(w, (uint)hints.MethodGenericMethodOffset);
                        LocalTee(w, 1);
                        Load32(w, (uint)hints.GenericMethodDefinitionOffset);
                        LocalSet(w, 2);
                        LocalGet(w, 0);
                        LocalGet(w, 2);
                        Load32(w, (uint)hints.MethodKlassOffset);
                        Load32(w, (uint)hints.ClassImageOffset);
                        LocalGet(w, 2);
                        Load32(w, (uint)tokenOffset);
                        LocalGet(w, 1);
                        I32Const(w, hints.GenericMethodContextOffset);
                        w.Write((byte)0x6A);
                        I32Const(w, 0);
                        Call(w, 0);
                        Store32(w, (uint)hints.MethodRgctxDataOffset);
                        w.Write((byte)0x0B);
                        LocalGet(w, 0);
                        w.Write((byte)0x0B);
                    }),
                    [1, 2, 0x7F]
                )
            );
        }
        using var stream = new MemoryStream(wasm.Build());
        using var image = WasmReader.Load(stream);
        var frontend = new WasmFrontend(image);
        Check(
            frontend.TryIdentifyHelper(frontend.Translate(1).Body.Function, hints, out var helper)
                && helper.Kind == RuntimeHelperKind.InitializeMethodMetadata
                && !frontend.TryIdentifyHelper(frontend.Translate(2).Body.Function, hints, out _),
            "Method RGCTX initialization requires the matching MethodInfo token, generic context and class image provenance"
        );

        {
            var metadataContext = new IrValue(0, IrType.Int32);
            var initial = new IrValue(1, IrType.Int32);
            var initialized = new IrValue(2, IrType.Int32);
            var reloaded = new IrValue(3, IrType.Int32);
            var joined = new IrValue(4, IrType.Int32);
            var metadataMethod = fixture.GenericIdentityInt;
            var initializer = frontend.Translate(1).Body.Function;
            ImmutableArray<ManagedValueType> metadataTypes = [ManagedValueType.MethodPointer(metadataMethod), default, default, default, default];
            IrMethodBody MetadataReload(bool wrongOffset = false, bool wrongEdge = false, uint memory = 0) =>
                new(
                    initializer,
                    new([IrType.Int32], [IrType.Int32]),
                    [],
                    [
                        new(
                            0,
                            [metadataContext],
                            [new IrLoad(1, new(memory, (uint)hints.MethodRgctxDataOffset, 2, 4, false), metadataContext, initial)],
                            new IrConditionalBranch(2, initial, new(2, [initial]), new(1, []))
                        ),
                        new(
                            1,
                            [],
                            [
                                new IrDirectCall(3, initializer, new([IrType.Int32], [IrType.Int32]), [metadataContext], [initialized], false),
                                new IrLoad(
                                    4,
                                    new(memory, (uint)(hints.MethodRgctxDataOffset + (wrongOffset ? 4 : 0)), 2, 4, false),
                                    metadataContext,
                                    reloaded
                                ),
                            ],
                            new IrBranch(5, new(2, [wrongEdge ? initialized : reloaded]))
                        ),
                        new(2, [joined], [], new IrReturn(6, [joined])),
                    ],
                    5
                );
            var reloadGuard = MetadataReload();
            var folded = GuardAndHelperRewriter.FoldMethodMetadataGuards(reloadGuard, frontend, fixture.Recovery.Layout, metadataTypes);
            IrVerifier.Verify(folded, IrVerificationMode.Ssa);
            Check(
                !ReferenceEquals(folded, reloadGuard)
                    && !folded.Blocks.Any(b => b.Terminator is IrConditionalBranch)
                    && !folded.Blocks.SelectMany(b => b.Instructions).OfType<IrDirectCall>().Any(),
                "Method metadata initialization folds a slow-path reload of the same RGCTX field"
            );
            foreach (var rejected in new[] { MetadataReload(wrongOffset: true), MetadataReload(wrongEdge: true), MetadataReload(memory: 1) })
                Check(
                    ReferenceEquals(
                        rejected,
                        GuardAndHelperRewriter.FoldMethodMetadataGuards(rejected, frontend, fixture.Recovery.Layout, metadataTypes)
                    ),
                    "Metadata guard folding preserves another field, a different joined value and another linear memory"
                );
        }

        var method = fixture.Methods["BaseWidget.Eval"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = native.Blocks[0].Parameters;
        var result = new IrValue(native.ValueCount, IrType.Int32);
        var klass = new IrValue(native.ValueCount + 1, IrType.Int32);
        var guarded = native with
        {
            ValueCount = native.ValueCount + 2,
            Blocks =
            [
                new(0, args, [new IrConstant(1, result, 7)], new IrConditionalBranch(2, args[0], new(1, []), new(2, []))),
                new(1, [], [new IrLoad(3, new(0, 0, 2, 4, false), args[0], klass)], new IrBranch(4, new(2, []))),
                new(2, [], [], new IrReturn(5, [result])),
            ],
        };
        var unrelatedGuard = guarded with
        {
            Blocks = guarded.Blocks.SetItem(0, guarded.Blocks[0] with { Terminator = new IrConditionalBranch(2, args[1], new(1, []), new(2, [])) }),
        };
        var unguarded = fixture.Recovery.RecoverTranslatedBody(method, unrelatedGuard);
        Check(
            fixture.Recovery.RecoverTranslatedBody(method, guarded).Status == RecoveryStatus.Complete
                && unguarded.Status == RecoveryStatus.Complete
                && unguarded.Body.Body.Blocks.Any(static b => b.Terminator is IrThrowRuntimeException { Kind: RuntimeExceptionKind.NullReference }),
            "Dead object-header loads use dominating null proofs or preserve an explicit null exception at the original access"
        );

        var field = fixture.LayoutType("Demo.Widget").DeclaredFields.First(static f => !f.IsStatic);
        method = fixture.Methods["Widget.Eval"];
        native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        args = native.Blocks[0].Parameters;
        var loaded = new IrValue(native.ValueCount, IrType.Int32);
        klass = new IrValue(native.ValueCount + 1, IrType.Int32);
        var dominating = native with
        {
            ValueCount = native.ValueCount + 2,
            Blocks =
            [
                new(0, args, [new IrFieldLoad(1, args[0], [field], loaded)], new IrConditionalBranch(2, args[1], new(1, []), new(2, []))),
                new(1, [], [new IrLoad(3, new(0, 0, 2, 4, false), args[0], klass)], new IrBranch(4, new(2, []))),
                new(2, [], [], new IrReturn(5, [args[1]])),
            ],
        };
        var dominated = fixture.Recovery.RecoverTranslatedBody(method, dominating);
        Check(
            dominated.Status == RecoveryStatus.Complete && !dominated.Body.Body.Blocks.Any(static b => b.Terminator is IrThrowRuntimeException),
            "A completed field dereference proves the same SSA object non-null in dominated successor blocks"
        );
    }

    private static void VerifyInlineInterfaceDispatch(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.ConstructAndDispatch"];
        var translated = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var parameters = translated.Blocks[0].Parameters;
        var fields = fixture.Recovery.Layout.InterfaceDispatchLayout;
        var next = translated.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var usage = Value();
        var iface = Value();
        var klass = Value();
        var count = Value();
        var table = Value();
        var zero = Value();
        var one = Value();
        var stride = Value();
        var vtableStride = Value();
        var vtableOffset = Value();
        var index = Value();
        var scaled = Value();
        var entry = Value();
        var entryType = Value();
        var unequal = Value();
        var advanced = Value();
        var more = Value();
        var offset = Value();
        var scaledOffset = Value();
        var slotBase = Value();
        var fast = Value();
        var slow = Value();
        var merged = Value();
        var methodInfo = Value();
        var slot = Value();
        var result = Value();
        var helper = fixture.Frontend.Translate(16).Body.Function;
        var body = translated with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    parameters,
                    [
                        new IrConstant(1, usage, UsageTypeICompute),
                        new IrLoad(2, new(0, 0, 2, 4, false), usage, iface),
                        new IrConstant(3, zero, 0),
                        new IrConstant(4, one, 1),
                        new IrConstant(5, stride, (ulong)fields.EntrySize),
                        new IrConstant(6, vtableStride, (ulong)fields.VTableEntry),
                        new IrConstant(7, vtableOffset, (ulong)fields.VTable),
                        new IrLoad(8, new(0, 0, 2, 4, false), parameters[1], klass),
                        new IrLoad(9, new(0, (uint)fields.Count, 1, 2, false), klass, count),
                    ],
                    new IrConditionalBranch(10, count, new(1, []), new(5, []))
                ),
                new(1, [], [new IrLoad(11, new(0, (uint)fields.Table, 2, 4, false), klass, table)], new IrBranch(12, new(2, [zero]))),
                new(
                    2,
                    [index],
                    [
                        new IrNumeric(13, IrNumericOperation.Multiply, [index, stride], scaled),
                        new IrNumeric(14, IrNumericOperation.Add, [table, scaled], entry),
                        new IrLoad(15, new(0, (uint)fields.Interface, 2, 4, false), entry, entryType),
                        new IrNumeric(16, IrNumericOperation.NotEqual, [entryType, iface], unequal),
                    ],
                    new IrConditionalBranch(17, unequal, new(3, []), new(4, []))
                ),
                new(
                    3,
                    [],
                    [
                        new IrNumeric(18, IrNumericOperation.Add, [index, one], advanced),
                        new IrNumeric(19, IrNumericOperation.NotEqual, [advanced, count], more),
                    ],
                    new IrConditionalBranch(20, more, new(2, [advanced]), new(5, []))
                ),
                new(
                    4,
                    [],
                    [
                        new IrLoad(21, new(0, (uint)fields.Offset, 2, 4, false), entry, offset),
                        new IrNumeric(22, IrNumericOperation.Multiply, [offset, vtableStride], scaledOffset),
                        new IrNumeric(23, IrNumericOperation.Add, [klass, scaledOffset], slotBase),
                        new IrNumeric(24, IrNumericOperation.Add, [slotBase, vtableOffset], fast),
                    ],
                    new IrBranch(25, new(6, [fast]))
                ),
                new(
                    5,
                    [],
                    [
                        new IrDirectCall(
                            26,
                            helper,
                            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [parameters[1], iface, zero],
                            [slow],
                            false
                        ),
                    ],
                    new IrBranch(27, new(6, [slow]))
                ),
                new(
                    6,
                    [merged],
                    [
                        new IrLoad(28, new(0, 4, 2, 4, false), merged, methodInfo),
                        new IrLoad(29, new(0, 0, 2, 4, false), merged, slot),
                        new IrIndirectCall(
                            30,
                            0,
                            slot,
                            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [parameters[1], zero, methodInfo],
                            [result],
                            false
                        ),
                    ],
                    new IrReturn(31, [result])
                ),
            ],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, body);
        var wrongOffset = body with
        {
            Blocks = body.Blocks.SetItem(
                4,
                body.Blocks[4] with
                {
                    Instructions = body.Blocks[4]
                        .Instructions.SetItem(0, new IrLoad(21, new(0, (uint)fields.Offset + 4, 2, 4, false), entry, offset)),
                }
            ),
        };
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered)
                    .OfType<IrManagedCall>()
                    .Any(static c => c.DispatchKind == IrManagedCallKind.Interface && c.Method.Name == "Compute")
                && fixture.Recovery.RecoverTranslatedBody(method, wrongOffset).Status == RecoveryStatus.Partial,
            "Inline interface search recovers callvirt only when the table search and vtable slot agree with the runtime layout"
        );

        var carried = Value();
        var carriedCall = (IrIndirectCall)body.Blocks[6].Instructions[2];
        IrMethodBody WithCarriedArgument(IrValue slowArgument) =>
            body with
            {
                ValueCount = next,
                Blocks = body
                    .Blocks.SetItem(4, body.Blocks[4] with { Terminator = new IrBranch(25, new(6, [fast, zero])) })
                    .SetItem(5, body.Blocks[5] with { Terminator = new IrBranch(27, new(6, [slow, slowArgument])) })
                    .SetItem(
                        6,
                        body.Blocks[6] with
                        {
                            Parameters = [merged, carried],
                            Instructions = body.Blocks[6]
                                .Instructions.SetItem(2, carriedCall with { Arguments = [parameters[1], carried, methodInfo] }),
                        }
                    ),
            };
        var carriedDispatch = fixture.Recovery.RecoverTranslatedBody(method, WithCarriedArgument(zero));
        Check(
            carriedDispatch.Status == RecoveryStatus.Complete
                && AllInstructions(carriedDispatch).OfType<IrManagedCall>().Any(static c => c.DispatchKind == IrManagedCallKind.Interface)
                && fixture.Recovery.RecoverTranslatedBody(method, WithCarriedArgument(one)).Status == RecoveryStatus.Partial,
            "Shared interface dispatch preserves additional join operands and rejects a different argument on the fallback path"
        );

        // Receiver produced by a branchless hierarchy check (`IrSelect` -> initially Scalar/Conflict) recovers via fixed-point type refresh.
        var hFields = fixture.Recovery.Layout.ClassHierarchyLayout;
        var wUsage = Value();
        var wTarget = Value();
        var wTargetDepth = Value();
        var objKlass = Value();
        var objDepth = Value();
        var depthOk = Value();
        var hPtr = Value();
        var hShift = Value();
        var hScaled = Value();
        var hSum = Value();
        var hStride = Value();
        var hRec = Value();
        var hFound = Value();
        var hEq = Value();
        var selRecv = Value();
        var recvParam = Value();
        var chainedDispatch = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(10, parameters, [new IrConstant(40, zero, 0)], new IrConditionalBranch(41, parameters[0], new(11, []), new(0, [parameters[1]]))),
                new(
                    11,
                    [],
                    [
                        new IrConstant(42, wUsage, UsageTypeWidget),
                        new IrLoad(43, new(0, 0, 2, 4, false), wUsage, wTarget),
                        new IrLoad(44, new(0, (uint)hFields.Depth, 0, 1, false), wTarget, wTargetDepth),
                        new IrLoad(45, new(0, 0, 2, 4, false), parameters[0], objKlass),
                        new IrLoad(46, new(0, (uint)hFields.Depth, 0, 1, false), objKlass, objDepth),
                        new IrNumeric(47, IrNumericOperation.LessOrEqualUnsigned, [wTargetDepth, objDepth], depthOk),
                    ],
                    new IrConditionalBranch(48, depthOk, new(12, []), new(0, [zero]))
                ),
                new(
                    12,
                    [],
                    [
                        new IrLoad(49, new(0, (uint)hFields.Hierarchy, 2, 4, false), objKlass, hPtr),
                        new IrConstant(50, hShift, 2),
                        new IrNumeric(51, IrNumericOperation.ShiftLeft, [wTargetDepth, hShift], hScaled),
                        new IrNumeric(52, IrNumericOperation.Add, [hPtr, hScaled], hSum),
                        new IrConstant(53, hStride, 4),
                        new IrNumeric(54, IrNumericOperation.Subtract, [hSum, hStride], hRec),
                        new IrLoad(55, new(0, 0, 2, 4, false), hRec, hFound),
                        new IrNumeric(56, IrNumericOperation.Equal, [hFound, wTarget], hEq),
                        new IrSelect(57, hEq, parameters[0], zero, selRecv),
                    ],
                    new IrBranch(58, new(0, [selRecv]))
                ),
                body.Blocks[0] with
                {
                    Parameters = [recvParam],
                    Instructions =
                    [
                        new IrConstant(1, usage, UsageTypeICompute),
                        new IrLoad(2, new(0, 0, 2, 4, false), usage, iface),
                        new IrConstant(4, one, 1),
                        new IrConstant(5, stride, (ulong)fields.EntrySize),
                        new IrConstant(6, vtableStride, (ulong)fields.VTableEntry),
                        new IrConstant(7, vtableOffset, (ulong)fields.VTable),
                        new IrLoad(8, new(0, 0, 2, 4, false), recvParam, klass),
                        new IrLoad(9, new(0, (uint)fields.Count, 1, 2, false), klass, count),
                    ],
                },
                body.Blocks[1],
                body.Blocks[2],
                body.Blocks[3],
                body.Blocks[4],
                body.Blocks[5] with
                {
                    Instructions =
                    [
                        new IrDirectCall(
                            26,
                            helper,
                            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [recvParam, iface, zero],
                            [slow],
                            false
                        ),
                    ],
                },
                body.Blocks[6] with
                {
                    Instructions =
                    [
                        new IrLoad(28, new(0, 4, 2, 4, false), merged, methodInfo),
                        new IrLoad(29, new(0, 0, 2, 4, false), merged, slot),
                        new IrIndirectCall(
                            30,
                            0,
                            slot,
                            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [recvParam, zero, methodInfo],
                            [result],
                            false
                        ),
                    ],
                },
            ],
        };
        var recoveredChained = fixture.Recovery.RecoverTranslatedBody(method, chainedDispatch);
        Check(
            recoveredChained.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredChained).OfType<IrTypeCheck>().Single().TargetType.FullName == "Demo.Widget"
                && AllInstructions(recoveredChained)
                    .OfType<IrManagedCall>()
                    .Any(static c => c.DispatchKind == IrManagedCallKind.Interface && c.Method.Name == "Compute"),
            "Fixed-point hierarchy and interface dispatch recovery resolves callvirt when the receiver originates from a joined branchless cast"
        );
    }

    private static void VerifySharedGenericsRgctxAndOutcomes(RecoveryFixture fixture)
    {
        // 1. Concrete generic instantiations sharing one native body recover distinct RGCTX types.
        var idInt = fixture.Recovery.Recover(fixture.GenericIdentityInt);
        var idObj = fixture.Recovery.Recover(fixture.GenericIdentityObject);
        Check(
            idInt.Status == RecoveryStatus.Complete
                && idObj.Status == RecoveryStatus.Complete
                && AllInstructions(idInt).OfType<IrRuntimeClassInit>().Single().TargetType.FullName == "System.Int32"
                && AllInstructions(idObj).OfType<IrRuntimeClassInit>().Single().TargetType.FullName == "System.Object",
            "Shared generic body recovers distinct concrete RGCTX types (System.Int32 vs System.Object) per instantiation"
        );

        // 2. Direct call to shared generic method WITH MethodInfo* disambiguates; WITHOUT MethodInfo* stays Partial (AmbiguousSharedGenericCall).
        var resolvedCall = fixture.Recovery.Recover(fixture.Methods["Widget.CallResolvedGeneric"]);
        Check(
            resolvedCall.Status == RecoveryStatus.Complete
                && AllInstructions(resolvedCall).OfType<IrManagedCall>().Any(c => ReferenceEquals(c.Method, fixture.GenericIdentityInt)),
            "Shared generic direct call disambiguates concrete target via trailing MethodInfo metadata usage"
        );

        var ambiguousCall = fixture.Recovery.Recover(fixture.Methods["Widget.CallAmbiguousGeneric"]);
        Check(
            ambiguousCall.Status == RecoveryStatus.Partial
                && !ambiguousCall.Diagnostics.IsEmpty
                && AllInstructions(ambiguousCall)
                    .OfType<IrUnresolvedInstruction>()
                    .Any(static u => u.Reason == IrUnresolvedReason.AmbiguousSharedGenericCall),
            "Shared generic direct call without MethodInfo refuses to guess and reports AmbiguousSharedGenericCall"
        );

        // 3. NoBody, Unsupported (open generic), Partial (escaped stack + raw trap), and cancellation propagation.
        var abstractResult = fixture.Recovery.Recover(fixture.Methods["BaseWidget.AbstractPing"]);
        Check(
            abstractResult.Status == RecoveryStatus.NoBody && abstractResult.Body is null,
            "Abstract method without native code returns RecoveryStatus.NoBody"
        );

        var openGenericResult = fixture.Recovery.Recover(fixture.Methods["GenericUtil.Identity"]);
        Check(
            openGenericResult.Status == RecoveryStatus.Complete
                && openGenericResult.Diagnostics.IsEmpty
                && AllInstructions(openGenericResult).OfType<IrRuntimeClassInit>().Single().TargetType
                    is { IsGenericMethodParameter: true, Name: "T" },
            "Open generic method definition with compiled MethodSpec recovers completely using open generic type parameters"
        );

        using (GenericSubstitutionScope.Enter(fixture.Methods["GenericUtil.Identity"], fixture.GenericIdentityInt))
        {
            var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(fixture.Methods["GenericUtil.Identity"]).Body).Body;
            var value = native.Blocks[0].Parameters[0];
            var literal = new IrValue(native.ValueCount, IrType.Int32);
            var merged = new IrValue(native.ValueCount + 1, IrType.Int32);
            var conflicting = native with
            {
                ValueCount = native.ValueCount + 2,
                Blocks =
                [
                    new(
                        0,
                        native.Blocks[0].Parameters,
                        [new IrConstant(1, literal, 1)],
                        new IrConditionalBranch(2, value, new(1, [value]), new(1, [literal]))
                    ),
                    new(1, [merged], [], new IrReturn(3, [merged])),
                ],
            };
            Check(
                fixture.Recovery.RecoverTranslatedBody(fixture.Methods["GenericUtil.Identity"], conflicting).Status == RecoveryStatus.Partial,
                "Open generic candidates with live type conflicts remain Partial before CIL emission and candidate selection"
            );
        }

        var uninstantiatedGenericResult = fixture.Recovery.Recover(fixture.Methods["GenericUtil.Uninstantiated"]);
        Check(
            uninstantiatedGenericResult.Status == RecoveryStatus.Unsupported && !uninstantiatedGenericResult.Diagnostics.IsEmpty,
            "Open generic method definition without compiled MethodSpecs returns RecoveryStatus.Unsupported"
        );

        var escapedResult = fixture.Recovery.Recover(fixture.Methods["Widget.EscapedStackAndTrap"]);
        var escapedInsts = AllInstructions(escapedResult);
        var escapedTerms = escapedResult.Body.Body.Blocks.Select(static b => b.Terminator).ToArray();
        IrVerifier.Verify(escapedResult.Body.Body, IrVerificationMode.Ssa);
        Check(
            escapedResult.Status == RecoveryStatus.Partial
                && escapedInsts.OfType<IrUnresolvedInstruction>().Any(static u => u.Reason == IrUnresolvedReason.EscapedStackFrame)
                && escapedInsts.OfType<IrUnresolvedInstruction>().Any(static u => u.Reason == IrUnresolvedReason.UnresolvedNativeCall)
                && escapedTerms.OfType<IrUnresolvedTerminator>().Any(static t => t.Reason == IrUnresolvedReason.UnresolvedTrap),
            "Escaped shadow-stack frame and raw trap produce SSA-verified Partial body with explicit unresolved instructions and terminators"
        );

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Check(
            Throws<OperationCanceledException>(() => fixture.Recovery.Recover(fixture.Methods["Widget.GuardStaticsAndTokens"], cts.Token)),
            "MethodRecovery propagates OperationCanceledException without wrapping it as RecoveryStatus.Failed"
        );

        var standaloneMethod = fixture.Methods["Widget.StandaloneClassInit"];
        var preTranslated = MethodAnalysis.Simplify(fixture.Frontend.Translate(standaloneMethod).Body).Body;
        var fromPreTranslated = fixture.Recovery.RecoverTranslatedBody(standaloneMethod, preTranslated);
        Check(
            fromPreTranslated.Status == RecoveryStatus.Complete && fromPreTranslated.Body.Body.Blocks.Length == 1,
            "RecoverTranslatedBody recovers pre-simplified SSA bodies directly for pipeline composition"
        );

        // Regression: dead-argument-eliminated constructor call passing newObj as an argument must not self-fuse (`%1 = new T(%1)`).
        var widgetType = fixture.LayoutType("Demo.Widget");
        var widgetCtor = widgetType.DeclaredConstructors.Single();
        var selfArgBody = new IrMethodBody(
            preTranslated.Function,
            new([IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [new(0, IrType.Int32)],
                    [
                        new IrNewObject(1, widgetType, null, [], new(1, IrType.Int32)),
                        new IrManagedCall(2, IrManagedCallKind.DirectInstance, widgetCtor, new(1, IrType.Int32), [new(1, IrType.Int32)], null, false),
                        new IrConstant(3, new(2, IrType.Int32), 0),
                    ],
                    new IrReturn(4, [new(2, IrType.Int32)])
                ),
            ],
            3
        );
        var selfArgRecovered = fixture.Recovery.RecoverTranslatedBody(standaloneMethod, selfArgBody);
        Check(
            selfArgRecovered.Status == RecoveryStatus.Complete
                && AllInstructions(selfArgRecovered).OfType<IrNewObject>().Any(static n => n.Constructor is null)
                && AllInstructions(selfArgRecovered).OfType<IrManagedCall>().Any(static c => c.Method.Name == ".ctor"),
            "Self-referential constructor argument keeps allocation and .ctor call separate without violating SSA dominance"
        );

        // Regression: raw `this + fieldOffset` pointer passed to MemoryFill/InitValue materializes IrFieldAddress instead of staying IrNumeric.
        var mutateMethod = fixture.Methods["Widget.MutateFieldsAndBarriers"];
        var coordsField = widgetType.DeclaredFields.Single(static f => f.Name == "Coords");
        var coordsSize = fixture.Recovery.Layout.GetValueStorageSize(coordsField.FieldType);
        var interiorFieldAddrBody = new IrMethodBody(
            preTranslated.Function,
            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [new(0, IrType.Int32), new(1, IrType.Int32), new(2, IrType.Int32)],
                    [
                        new IrConstant(1, new(3, IrType.Int32), (ulong)coordsField.Offset),
                        new IrNumeric(2, IrNumericOperation.Add, [new(0, IrType.Int32), new(3, IrType.Int32)], new(4, IrType.Int32)),
                        new IrConstant(3, new(5, IrType.Int32), 0),
                        new IrConstant(4, new(6, IrType.Int32), (ulong)coordsSize),
                        new IrStorage(5, IrStorageOperation.MemoryFill, 0, 0, [new(4, IrType.Int32), new(5, IrType.Int32), new(6, IrType.Int32)], []),
                        new IrConstant(6, new(7, IrType.Int32), 0),
                    ],
                    new IrReturn(7, [new(7, IrType.Int32)])
                ),
            ],
            8
        );
        var interiorRecovered = fixture.Recovery.RecoverTranslatedBody(mutateMethod, interiorFieldAddrBody);
        var interiorInsts = AllInstructions(interiorRecovered);
        Check(
            interiorRecovered.Status == RecoveryStatus.Complete
                && interiorInsts.OfType<IrFieldAddress>().Any(static f => f.FieldChain is [{ Name: "Coords" }])
                && interiorInsts.OfType<IrInitValue>().Any()
                && !interiorInsts.OfType<IrNumeric>().Any(),
            "Interior struct field address arithmetic materializes IrFieldAddress and eliminates raw pointer addition"
        );
    }

    private static void VerifySample(string binaryPath, string metadataPath)
    {
        var package = Inspector.LoadFromFile(binaryPath, metadataPath, silent: true).Single();
        using ((IDisposable)package.BinaryImage)
        using (package.Metadata)
        {
            var model = new TypeModel(package);
            var frontend = new WasmFrontend((WasmReader)package.BinaryImage, model);
            var recovery = new MethodRecovery(frontend);

            var methods = model
                .MethodsByDefinitionIndex.Where(static m => m.VirtualAddress is { Start: > 0 } && !m.IsAbstract && !m.ContainsGenericParameters)
                .Take(1500)
                .Concat(
                    model
                        .GenericMethods.Values.Where(static m => m.VirtualAddress is { Start: > 0 } && !m.IsAbstract && !m.ContainsGenericParameters)
                        .Take(500)
                )
                .ToArray();

            var complete = 0;
            var partial = 0;
            var unsupported = 0;
            var failed = 0;

            foreach (var method in methods)
            {
                var res = recovery.Recover(method);
                switch (res.Status)
                {
                    case RecoveryStatus.Complete:
                        complete++;
                        IrVerifier.Verify(res.Body.Body, IrVerificationMode.Ssa);
                        if (
                            !res.Diagnostics.IsEmpty
                            || AllInstructions(res).Any(static i => i is IrUnresolvedInstruction)
                            || res.Body.Body.Blocks.Any(static b => b.Terminator is IrUnresolvedTerminator)
                        )
                        {
                            throw new InvalidOperationException($"Complete method {method.Name} retained unresolved operations or diagnostics.");
                        }
                        break;

                    case RecoveryStatus.Partial:
                        partial++;
                        IrVerifier.Verify(res.Body.Body, IrVerificationMode.Ssa);
                        if (res.Diagnostics.IsEmpty)
                            throw new InvalidOperationException($"Partial method {method.Name} reported zero diagnostics.");
                        break;

                    case RecoveryStatus.Unsupported:
                        unsupported++;
                        break;

                    case RecoveryStatus.Failed:
                        failed++;
                        break;
                }
            }

            Check(
                failed == 0 && complete > 500 && complete + partial + unsupported == methods.Length,
                $"Sample Wasm recovery validated {methods.Length} methods ({complete} Complete, {partial} Partial, {unsupported} Unsupported, 0 Failed)"
            );
        }
    }

    private static TypeInfo LayoutType(this RecoveryFixture fixture, string fullName) => fixture.Model.TypesByFullName[fullName];

    private static IrInstruction[] AllInstructions(RecoveryResult result) => result.Body.Body.Blocks.SelectMany(static b => b.Instructions).ToArray();
}
