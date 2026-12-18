using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Frontends.Wasm;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyMethodCodePointers(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.CallResolvedGeneric"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var pointer = new IrValue(body.ValueCount, IrType.Int32);
        IrMethodBody Indirect(uint offset) =>
            body with
            {
                ValueCount = body.ValueCount + 1,
                Blocks =
                [
                    .. body.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b.Instructions.SelectMany(i =>
                                    i is IrDirectCall { Target.ManagedMethods.IsEmpty: false } call
                                        ? new IrInstruction[]
                                        {
                                            new IrLoad(call.Address, new(0, offset, 2, 4, false), call.Arguments[^1], pointer),
                                            new IrIndirectCall(call.Address, 0, pointer, call.Signature, call.Arguments, call.Results, false),
                                        }
                                        : [i]
                                ),
                            ],
                        }
                    ),
                ],
            };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, Indirect((uint)fixture.Recovery.Layout.MethodCodeOffset));
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered).OfType<IrManagedCall>().Single().Method == fixture.GenericIdentityInt
                && fixture.Recovery.RecoverTranslatedBody(method, Indirect((uint)fixture.Recovery.Layout.MethodKlassOffset)).Status
                    == RecoveryStatus.Partial,
            "Only MethodInfo.methodPointer recovers a generic indirect call; its declaring-class pointer cannot become executable code"
        );
    }

    private static void VerifyDelegateThunks(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.ConstructAndDispatch"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var original = body
            .Blocks.SelectMany(static b => b.Instructions)
            .OfType<IrDirectCall>()
            .Single(static c => c.Target.ManagedMethods.Any(static m => m.DeclaringType.FullName == "Demo.IntCallback" && m.Name == "Invoke"));
        var closure = new IrValue(body.ValueCount, IrType.Int32);
        var context = new IrValue(body.ValueCount + 1, IrType.Int32);
        var slot = new IrValue(body.ValueCount + 2, IrType.Int32);
        IrMethodBody Indirect(bool mixedReceiver, uint closureOffset) =>
            body with
            {
                ValueCount = body.ValueCount + 3,
                Blocks =
                [
                    .. body.Blocks.Select(b =>
                        b with
                        {
                            Instructions =
                            [
                                .. b.Instructions.SelectMany(i =>
                                    i == original
                                        ? new IrInstruction[]
                                        {
                                            new IrLoad(
                                                original.Address,
                                                new(0, closureOffset, 2, 4, false),
                                                mixedReceiver ? body.Blocks[0].Parameters[2] : original.Arguments[0],
                                                closure
                                            ),
                                            new IrLoad(original.Address, new(0, 20, 2, 4, false), original.Arguments[0], context),
                                            new IrLoad(original.Address, new(0, 12, 2, 4, false), original.Arguments[0], slot),
                                            new IrIndirectCall(
                                                original.Address,
                                                0,
                                                slot,
                                                original.Signature,
                                                [closure, original.Arguments[1], context],
                                                original.Results,
                                                false
                                            ),
                                        }
                                        : [i]
                                ),
                            ],
                        }
                    ),
                ],
            };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, Indirect(false, 32));
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered)
                    .OfType<IrManagedCall>()
                    .Single(static c => c.DispatchKind == IrManagedCallKind.DelegateInvoke)
                    .Arguments.Length == 1
                && !AllInstructions(recovered)
                    .OfType<IrFieldLoad>()
                    .Any(static f => f.FieldChain.Any(static field => field.DeclaringType.FullName == "System.Delegate"))
                && fixture.Recovery.RecoverTranslatedBody(method, Indirect(true, 32)).Status == RecoveryStatus.Partial
                && fixture.Recovery.RecoverTranslatedBody(method, Indirect(false, 20)).Status == RecoveryStatus.Partial,
            "Delegate invoke_impl recovers Invoke only when closure, method and target are matching fields of the same delegate"
        );
    }

    private static void VerifyClassHierarchyChecks(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.ArraysBoxingCastsAndThrows"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var parameters = body.Blocks[0].Parameters;
        var instance = parameters[2];
        var next = body.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var usage = Value();
        var target = Value();
        var targetDepth = Value();
        var klass = Value();
        var actualDepth = Value();
        var enough = Value();
        var hierarchy = Value();
        var shift = Value();
        var scaled = Value();
        var sum = Value();
        var stride = Value();
        var record = Value();
        var found = Value();
        var matches = Value();
        var yes = Value();
        var no = Value();
        var fields = fixture.Recovery.Layout.ClassHierarchyLayout;
        var check = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(0, parameters, [], new IrConditionalBranch(1, instance, new(1, []), new(4, []))),
                new(
                    1,
                    [],
                    [
                        new IrConstant(2, usage, UsageTypeWidget),
                        new IrLoad(3, new(0, 0, 2, 4, false), usage, target),
                        new IrLoad(4, new(0, (uint)fields.Depth, 0, 1, false), target, targetDepth),
                        new IrLoad(5, new(0, 0, 2, 4, false), instance, klass),
                        new IrLoad(6, new(0, (uint)fields.Depth, 0, 1, false), klass, actualDepth),
                        new IrNumeric(7, IrNumericOperation.LessOrEqualUnsigned, [targetDepth, actualDepth], enough),
                    ],
                    new IrConditionalBranch(8, enough, new(2, []), new(4, []))
                ),
                new(
                    2,
                    [],
                    [
                        new IrLoad(9, new(0, (uint)fields.Hierarchy, 2, 4, false), klass, hierarchy),
                        new IrConstant(10, shift, 2),
                        new IrNumeric(11, IrNumericOperation.ShiftLeft, [targetDepth, shift], scaled),
                        new IrNumeric(12, IrNumericOperation.Add, [hierarchy, scaled], sum),
                        new IrConstant(13, stride, 4),
                        new IrNumeric(14, IrNumericOperation.Subtract, [sum, stride], record),
                        new IrLoad(15, new(0, 0, 2, 4, false), record, found),
                        new IrNumeric(16, IrNumericOperation.Equal, [found, target], matches),
                    ],
                    new IrConditionalBranch(17, matches, new(3, []), new(4, []))
                ),
                new(3, [], [new IrConstant(18, yes, 1)], new IrReturn(19, [yes])),
                new(4, [], [new IrConstant(20, no, 0)], new IrReturn(21, [no])),
            ],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, check);
        var malformed = check with
        {
            Blocks = check.Blocks.SetItem(
                2,
                check.Blocks[2] with
                {
                    Instructions = check.Blocks[2].Instructions.SetItem(4, new IrConstant(13, stride, 8)),
                }
            ),
        };
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered).OfType<IrTypeCheck>().Single().TargetType.FullName == "Demo.Widget"
                && fixture.Recovery.RecoverTranslatedBody(method, malformed).Status == RecoveryStatus.Partial,
            "A guarded hierarchy lookup becomes isinst only when depth, pointer stride and hierarchy entry offset match"
        );
        var unconditional = check with { Blocks = check.Blocks.SetItem(0, check.Blocks[0] with { Terminator = new IrBranch(1, new(1, [])) }) };
        var withoutNullGuard = fixture.Recovery.RecoverTranslatedBody(method, unconditional);
        Check(
            withoutNullGuard.Status == RecoveryStatus.Complete
                && withoutNullGuard.Body.Body.Blocks.Any(static b =>
                    b.Terminator is IrThrowRuntimeException { Kind: RuntimeExceptionKind.NullReference }
                )
                && AllInstructions(withoutNullGuard).OfType<IrTypeCheck>().Single().Kind == IrTypeCheckKind.IsInst,
            "An unguarded object header read still throws on null before testing the class hierarchy"
        );

        var typedMethod = fixture.Methods["Widget.MutateFieldsAndBarriers"];
        var typedBody = MethodAnalysis.Simplify(fixture.Frontend.Translate(typedMethod).Body).Body;
        var typedParameters = typedBody.Blocks[0].Parameters;
        var count = fixture.LayoutType("Demo.Widget").DeclaredFields.Single(f => f.Name == "Count");
        var unguarded = typedBody with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    typedParameters,
                    [
                        .. check.Blocks[1].Instructions[..3],
                        new IrLoad(5, new(0, 0, 2, 4, false), typedParameters[0], klass),
                        new IrFieldStore(6, typedParameters[0], [count], typedParameters[1]),
                        .. check.Blocks[2].Instructions,
                    ],
                    new IrReturn(18, [matches])
                ),
            ],
        };
        var typedCheck = fixture.Recovery.RecoverTranslatedBody(typedMethod, unguarded);
        var unknownDepth = check with
        {
            Blocks = [new(0, parameters, [.. check.Blocks[1].Instructions[..4], .. check.Blocks[2].Instructions], new IrReturn(18, [matches]))],
        };
        Check(
            typedCheck.Status == RecoveryStatus.Complete
                && !AllInstructions(typedCheck).Any(i => i is IrLoad or IrUnresolvedInstruction)
                && typedCheck.Body.Body.Blocks[0].Terminator is IrConditionalBranch
                && typedCheck.Body.Body.Blocks.Any(b => b.Terminator is IrThrowRuntimeException { Kind: RuntimeExceptionKind.NullReference })
                && fixture.Recovery.RecoverTranslatedBody(method, unknownDepth).Status == RecoveryStatus.Partial,
            "Static class ancestry proves an omitted hierarchy bound while preserving the null trap before side effects; object alone is insufficient"
        );

        var guardedTypedBlocks = check.Blocks.Select(b =>
            b with
            {
                Parameters = b.Id == 0 ? typedParameters : b.Parameters,
                Instructions = [.. b.Instructions.Select(i => IrSemantics.RewriteOperands(i, v => v == instance ? typedParameters[0] : v))],
                Terminator = IrSemantics.RewriteTerminator(b.Terminator, v => v == instance ? typedParameters[0] : v),
            }
        );
        Check(
            fixture.Recovery.RecoverTranslatedBody(typedMethod, typedBody with { ValueCount = next, Blocks = [.. guardedTypedBlocks] }).Status
                == RecoveryStatus.Complete,
            "An explicit hierarchy depth guard is removed together with its lookup even when the receiver's static ancestry also proves the bound"
        );

        // Branchless hierarchy checks (`IrSelect(matches, instance, 0)` for `as`, and `matches` for `is`) joined at a return block.
        var zeroNull = Value();
        var selectedAs = Value();
        var joinedOut = Value();
        var branchlessAs = check with
        {
            ValueCount = next,
            Blocks =
            [
                new(0, parameters, [new IrConstant(1, zeroNull, 0)], new IrConditionalBranch(2, instance, new(1, []), new(3, [zeroNull]))),
                check.Blocks[1] with
                {
                    Terminator = new IrConditionalBranch(8, enough, new(2, []), new(3, [zeroNull])),
                },
                check.Blocks[2] with
                {
                    Instructions = [.. check.Blocks[2].Instructions, new IrSelect(17, matches, instance, zeroNull, selectedAs)],
                    Terminator = new IrBranch(18, new(3, [selectedAs])),
                },
                new(3, [joinedOut], [], new IrReturn(19, [joinedOut])),
            ],
        };
        var branchlessIs = branchlessAs with
        {
            Blocks = branchlessAs.Blocks.SetItem(2, check.Blocks[2] with { Terminator = new IrBranch(18, new(3, [matches])) }),
        };
        var recoveredAs = fixture.Recovery.RecoverTranslatedBody(method, branchlessAs);
        var recoveredIs = fixture.Recovery.RecoverTranslatedBody(method, branchlessIs);
        Check(
            recoveredAs.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredAs).OfType<IrTypeCheck>().Single().TargetType.FullName == "Demo.Widget"
                && recoveredIs.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredIs).OfType<IrTypeCheck>().Single().TargetType.FullName == "Demo.Widget",
            "Branchless IrSelect and boolean equality hierarchy checks recover as IrTypeCheck across join edges"
        );
        var joinedObject = Value();
        var joinedDepth = Value();
        var joinedClass = Value();
        var joinedTarget = Value();
        var secondParameters = check
            .Blocks[1]
            .Instructions.SelectMany(i => IrSemantics.GetResults(i).AsEnumerable())
            .ToDictionary(v => v.Id, _ => Value());
        IrValue Other(IrValue value) => secondParameters.GetValueOrDefault(value.Id, value);
        var sharedMap = new Dictionary<int, IrValue>
        {
            [instance.Id] = joinedObject,
            [targetDepth.Id] = joinedDepth,
            [klass.Id] = joinedClass,
            [target.Id] = joinedTarget,
        };
        IrValue Shared(IrValue value) => sharedMap.GetValueOrDefault(value.Id, value);
        IrMethodBody SharedLookup(bool validSecondBound) =>
            branchlessAs with
            {
                ValueCount = next,
                Blocks =
                [
                    branchlessAs.Blocks[0] with
                    {
                        Terminator = new IrConditionalBranch(1, parameters[0], new(1, []), new(4, [])),
                    },
                    check.Blocks[1] with
                    {
                        Terminator = new IrConditionalBranch(8, enough, new(2, [instance, targetDepth, klass, target]), new(3, [zeroNull])),
                    },
                    branchlessAs.Blocks[2] with
                    {
                        Parameters = [joinedObject, joinedDepth, joinedClass, joinedTarget],
                        Instructions = [.. branchlessAs.Blocks[2].Instructions.Select(i => IrSemantics.RewriteOperands(i, Shared))],
                    },
                    branchlessAs.Blocks[3],
                    new(
                        4,
                        [],
                        [.. check.Blocks[1].Instructions.Select(i => IrSemantics.RewriteResults(IrSemantics.RewriteOperands(i, Other), Other))],
                        new IrConditionalBranch(
                            8,
                            Other(enough),
                            validSecondBound ? new(2, [instance, Other(targetDepth), Other(klass), Other(target)]) : new(3, [zeroNull]),
                            validSecondBound ? new(3, [zeroNull]) : new(2, [instance, Other(targetDepth), Other(klass), Other(target)])
                        )
                    ),
                ],
            };
        var sharedCheck = fixture.Recovery.RecoverTranslatedBody(method, SharedLookup(true));
        Check(
            sharedCheck.Status == RecoveryStatus.Complete
                && AllInstructions(sharedCheck).OfType<IrTypeCheck>().Any()
                && fixture.Recovery.RecoverTranslatedBody(method, SharedLookup(false)).Status == RecoveryStatus.Partial,
            "Tail-merged hierarchy checks retain each predecessor's correlated class and depth; an inverted incoming bound stays unresolved"
        );

        var matchValue = Value();
        var fallback = Value();
        RecoveryResult SelectValue(IrValue shallow)
        {
            var blocks = branchlessAs.Blocks;
            blocks = blocks.SetItem(
                0,
                blocks[0] with
                {
                    Instructions = [.. blocks[0].Instructions, new IrConstant(1, matchValue, 2), new IrConstant(1, fallback, 10)],
                }
            );
            blocks = blocks.SetItem(1, blocks[1] with { Terminator = new IrConditionalBranch(8, enough, new(2, []), new(3, [shallow])) });
            blocks = blocks.SetItem(
                2,
                blocks[2] with
                {
                    Instructions = [.. check.Blocks[2].Instructions, new IrSelect(17, matches, matchValue, fallback, selectedAs)],
                }
            );
            return fixture.Recovery.RecoverTranslatedBody(method, branchlessAs with { Blocks = blocks, ValueCount = next });
        }
        var selectedValue = SelectValue(fallback);
        Check(
            selectedValue.Status == RecoveryStatus.Complete
                && AllInstructions(selectedValue).OfType<IrSelect>().Any()
                && SelectValue(matchValue).Status == RecoveryStatus.Partial,
            "A hierarchy test with numeric results preserves the selected values and requires identical mismatch and shallow fallbacks"
        );
        var localFallback = Value();
        RecoveryResult SplitFallback(ulong bits)
        {
            var blocks = branchlessAs
                .Blocks.SetItem(1, branchlessAs.Blocks[1] with { Terminator = new IrConditionalBranch(8, enough, new(2, []), new(4, [])) })
                .Add(new(4, [], [new IrConstant(19, localFallback, bits)], new IrBranch(20, new(3, [localFallback]))));
            return fixture.Recovery.RecoverTranslatedBody(method, branchlessAs with { Blocks = blocks, ValueCount = next });
        }
        Check(
            SplitFallback(0).Status == RecoveryStatus.Complete && SplitFallback(1).Status == RecoveryStatus.Partial,
            "Hierarchy lookup follows a constant-only fallback block only when it supplies the matching value"
        );
    }

    private static void VerifyDominatedUnboxAndReferenceJoinLoads(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.ConstructAndDispatch"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var parameters = body.Blocks[0].Parameters;
        var isInstTarget = fixture.Frontend.Translate(12).Body.Function;
        var unboxTarget = fixture.Frontend.Translate(11).Body.Function;

        // 1. Dominated IsInst on boxed value type proves ObjectUnbox element type on the non-null branch only.
        IrMethodBody BuildUnboxBody(bool unboxOnProvenBranch)
        {
            var next = body.ValueCount;
            IrValue Val() => new(next++, IrType.Int32);
            var usagePtr = Val();
            var intKlass = Val();
            var checkedBox = Val();
            var unboxedPtr = Val();
            var unboxedVal = Val();
            var fallbackZero = Val();
            var trueTarget = unboxOnProvenBranch ? 1 : 2;
            var falseTarget = unboxOnProvenBranch ? 2 : 1;
            return body with
            {
                ValueCount = next,
                Blocks =
                [
                    new(
                        0,
                        parameters,
                        [
                            new IrConstant(1, usagePtr, UsageTypeInt32),
                            new IrLoad(2, new(0, 0, 2, 4, false), usagePtr, intKlass),
                            new IrDirectCall(
                                3,
                                isInstTarget,
                                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                                [parameters[0], intKlass],
                                [checkedBox],
                                false
                            ),
                        ],
                        new IrConditionalBranch(4, checkedBox, new(trueTarget, []), new(falseTarget, []))
                    ),
                    new(
                        1,
                        [],
                        [
                            new IrDirectCall(5, unboxTarget, new([IrType.Int32], [IrType.Int32]), [parameters[0]], [unboxedPtr], false),
                            new IrLoad(6, new(0, 0, 2, 4, true), unboxedPtr, unboxedVal),
                        ],
                        new IrReturn(7, [unboxedVal])
                    ),
                    new(2, [], [new IrConstant(8, fallbackZero, 0)], new IrReturn(9, [fallbackZero])),
                ],
            };
        }

        var provenUnbox = fixture.Recovery.RecoverTranslatedBody(method, BuildUnboxBody(true));
        var unprovenUnbox = fixture.Recovery.RecoverTranslatedBody(method, BuildUnboxBody(false));
        Check(
            provenUnbox.Status == RecoveryStatus.Complete
                && AllInstructions(provenUnbox).OfType<IrUnbox>().Any(static u => u.ValueType.FullName == "System.Int32")
                && unprovenUnbox.Status == RecoveryStatus.Partial,
            "Dominated value-type checks supply exact unboxing types only along the proven non-null branch"
        );

        var nextId = body.ValueCount;
        var tested = new IrValue(nextId++, IrType.Int32);
        var fieldValue = new IrValue(nextId++, IrType.Int32);
        var fallback = new IrValue(nextId++, IrType.Int32);
        var widget = fixture.LayoutType("Demo.Widget");
        var baseWidget = fixture.LayoutType("Demo.BaseWidget");
        RecoveryResult AfterTest(TypeInfo type, uint offset, bool useOnMatch) =>
            fixture.Recovery.RecoverTranslatedBody(
                method,
                body with
                {
                    ValueCount = nextId,
                    Blocks =
                    [
                        new(
                            0,
                            parameters,
                            [new IrTypeCheck(1, IrTypeCheckKind.IsInst, parameters[0], type, tested)],
                            new IrConditionalBranch(2, tested, new(useOnMatch ? 1 : 2, []), new(useOnMatch ? 2 : 1, []))
                        ),
                        new(1, [], [new IrLoad(3, new(0, offset, 2, 4, false), parameters[0], fieldValue)], new IrReturn(4, [fieldValue])),
                        new(2, [], [new IrConstant(5, fallback, 0)], new IrReturn(6, [fallback])),
                    ],
                }
            );
        var countOffset = (uint)widget.DeclaredFields.Single(static f => f.Name == "Count").Offset;
        var zeroReference = new IrValue(nextId++, IrType.Int32);
        var testedNull = new IrValue(nextId++, IrType.Int32);
        RecoveryResult NullableJoin(IrValue bypassTest) =>
            fixture.Recovery.RecoverTranslatedBody(
                method,
                body with
                {
                    ValueCount = nextId,
                    Blocks =
                    [
                        new(0, parameters, [], new IrConditionalBranch(1, bypassTest, new(1, []), new(2, []))),
                        new(
                            1,
                            [],
                            [
                                new IrTypeCheck(2, IrTypeCheckKind.IsInst, parameters[0], widget, tested),
                                new IrConstant(2, zeroReference, 0),
                                new IrNumeric(2, IrNumericOperation.Equal, [zeroReference, tested], testedNull),
                            ],
                            new IrConditionalBranch(3, testedNull, new(3, []), new(2, []))
                        ),
                        new(2, [], [new IrLoad(4, new(0, countOffset, 2, 4, false), parameters[0], fieldValue)], new IrReturn(5, [fieldValue])),
                        new(3, [], [new IrConstant(6, fallback, 0)], new IrReturn(7, [fallback])),
                    ],
                }
            );
        var nullableJoin = NullableJoin(parameters[0]);
        Check(
            nullableJoin.Status == RecoveryStatus.Complete
                && AllInstructions(nullableJoin).OfType<IrFieldLoad>().Single().FieldChain is [{ Name: "Count" }]
                && NullableJoin(parameters[1]).Status == RecoveryStatus.Partial,
            "A checked subclass can join with null only when the bypass proves the same receiver is null"
        );
        var refined = AfterTest(widget, countOffset, true);
        var throughInterface = AfterTest(fixture.LayoutType("Demo.ICompute"), (uint)baseWidget.DeclaredFields.Single().Offset, true);
        Check(
            refined.Status == RecoveryStatus.Complete
                && AllInstructions(refined).OfType<IrFieldLoad>().Single().FieldChain is [{ Name: "Count" }]
                && AfterTest(widget, countOffset, false).Status == RecoveryStatus.Partial
                && throughInterface.Status == RecoveryStatus.Complete
                && AllInstructions(throughInterface).OfType<IrFieldLoad>().Single().FieldChain is [{ Name: "BaseId" }],
            "A positive subclass test refines native field access only on the match path and an interface test retains the class layout"
        );

        var ptr = new IrMemoryAccess(0, 0, 2, 4, false);
        var unboxMethod = fixture.Methods["Widget.ArraysBoxingCastsAndThrows"];
        var unboxBody = MethodAnalysis.Simplify(fixture.Frontend.Translate(unboxMethod).Body).Body;
        var unboxArgs = unboxBody.Blocks[0].Parameters;
        var arg = unboxArgs[2];
        var n = unboxBody.ValueCount;
        IrValue Temp() => new(n++, IrType.Int32);
        var usage = Temp();
        var expected = Temp();
        var actual = Temp();
        var expectedElement = Temp();
        var actualElement = Temp();
        var equal = Temp();
        var valueAddress = Temp();
        var returnType = Temp();
        var elem = ptr with { Offset = (uint)fixture.Recovery.Layout.HelperHints.ClassElementClassOffset };
        IrMethodBody CheckedUnbox(IrValue unboxArg, uint typeUsage = UsageTypeInnerPair) =>
            unboxBody with
            {
                ValueCount = n,
                Blocks =
                [
                    new(0, unboxArgs, [], new IrConditionalBranch(1, arg, new(1, []), new(4, []))),
                    new(
                        1,
                        [],
                        [
                            new IrConstant(2, usage, typeUsage),
                            new IrLoad(3, ptr, usage, expected),
                            new IrLoad(4, ptr, arg, actual),
                            new IrLoad(5, elem, actual, actualElement),
                            new IrLoad(6, elem, expected, expectedElement),
                            new IrNumeric(7, IrNumericOperation.Equal, [actualElement, expectedElement], equal),
                        ],
                        new IrConditionalBranch(8, equal, new(2, []), new(3, []))
                    ),
                    new(
                        2,
                        [],
                        [
                            new IrDirectCall(9, unboxTarget, new([IrType.Int32], [IrType.Int32]), [unboxArg], [valueAddress], false),
                            new IrStore(10, ptr, valueAddress, unboxArgs[0]),
                            new IrTypeToken(11, fixture.LayoutType("Demo.InnerPair"), true, returnType),
                        ],
                        new IrReturn(11, [returnType])
                    ),
                    new(3, [], [], new IrThrowRuntimeException(12, RuntimeExceptionKind.InvalidCast)),
                    new(4, [], [], new IrThrowRuntimeException(13, RuntimeExceptionKind.NullReference)),
                ],
            };
        var checkedPair = fixture.Recovery.RecoverTranslatedBody(unboxMethod, CheckedUnbox(arg));
        var delayed = CheckedUnbox(arg);
        var success = delayed.Blocks[2];
        RecoveryResult AlreadyUnboxed(TypeInfo valueType) =>
            fixture.Recovery.RecoverTranslatedBody(
                unboxMethod,
                delayed with
                {
                    Blocks = delayed.Blocks.SetItem(
                        2,
                        success with
                        {
                            Instructions = success.Instructions.SetItem(0, new IrUnbox(9, valueType, arg, false, valueAddress)),
                        }
                    ),
                }
            );
        Check(
            AlreadyUnboxed(fixture.LayoutType("Demo.InnerPair")).Status == RecoveryStatus.Complete
                && AlreadyUnboxed(fixture.LayoutType("System.Int32")).Status == RecoveryStatus.Partial,
            "An existing managed unbox consumes its matching native type guard and rejects a different boxed type"
        );
        var delayedUnbox = fixture.Recovery.RecoverTranslatedBody(
            unboxMethod,
            delayed with
            {
                Blocks = delayed.Blocks.SetItem(
                    2,
                    success with
                    {
                        Instructions = success.Instructions.Insert(0, new IrRuntimeClassInit(8, fixture.LayoutType("Demo.Widget"))),
                    }
                ),
            }
        );
        var ordered = AllInstructions(delayedUnbox).ToList();
        var unboxIndex = ordered.FindIndex(static i => i is IrUnbox);
        Check(
            delayedUnbox.Status == RecoveryStatus.Complete && unboxIndex >= 0 && ordered.FindIndex(static i => i is IrRuntimeClassInit) > unboxIndex,
            "Invalid unboxing still throws before the static initializer on its success path"
        );
        var checkedInt32 = fixture.Recovery.RecoverTranslatedBody(unboxMethod, CheckedUnbox(arg, UsageTypeInt32));
        Check(
            checkedInt32.Status == RecoveryStatus.Complete
                && AllInstructions(checkedInt32).OfType<IrUnbox>().Single().ValueType.FullName == "System.Int32",
            "Checked primitive unboxing retains the exact metadata type of the boxed value"
        );
        Check(
            checkedPair.Status == RecoveryStatus.Complete
                && AllInstructions(checkedPair).OfType<IrUnbox>().Single().ValueType.FullName == "Demo.InnerPair"
                && fixture.Recovery.RecoverTranslatedBody(unboxMethod, CheckedUnbox(unboxArgs[1])).Status == RecoveryStatus.Partial,
            "Matching element_class checks recover struct unboxing only for the tested object"
        );

        // 2. Conflicting reference ByRefs (String& vs IntCallback&) joined strictly for a pointer-width read hoist loads to incoming edges.
        var widgetType = fixture.LayoutType("Demo.Widget");
        var labelField = widgetType.DeclaredFields.Single(static f => f.Name == "Label");
        var cbType = fixture.LayoutType("Demo.IntCallback");
        var cbArrayType = cbType.MakeArrayType(1);
        var joinParams = parameters;
        var jNext = body.ValueCount;
        IrValue JVal() => new(jNext++, IrType.Int32);
        var oneLen = JVal();
        var zeroIdx = JVal();
        var cbArr = JVal();
        var cbElemAddr = JVal();
        var widgetUsage = JVal();
        var widgetKlass = JVal();
        var widgetInst = JVal();
        var labelOff = JVal();
        var labelAddr = JVal();
        var mergedPtr = JVal();
        var loadedObj = JVal();
        var isNull = JVal();
        var newObjTarget = fixture.Frontend.Translate(6).Body.Function;
        var refJoinBody = body with
        {
            ValueCount = jNext,
            Blocks =
            [
                new(
                    0,
                    joinParams,
                    [
                        new IrConstant(1, oneLen, 1),
                        new IrConstant(2, zeroIdx, 0),
                        new IrNewArray(3, cbArrayType, [oneLen], cbArr),
                        new IrConstant(4, widgetUsage, UsageTypeWidget),
                        new IrLoad(5, new(0, 0, 2, 4, false), widgetUsage, widgetKlass),
                        new IrDirectCall(6, newObjTarget, new([IrType.Int32], [IrType.Int32]), [widgetKlass], [widgetInst], false),
                    ],
                    new IrConditionalBranch(7, joinParams[0], new(1, []), new(2, []))
                ),
                new(
                    1,
                    [],
                    [
                        new IrConstant(8, labelOff, (ulong)labelField.Offset),
                        new IrNumeric(9, IrNumericOperation.Add, [widgetInst, labelOff], labelAddr),
                    ],
                    new IrBranch(10, new(3, [labelAddr]))
                ),
                new(2, [], [new IrArrayElementAddress(11, cbArr, zeroIdx, cbType, cbElemAddr)], new IrBranch(12, new(3, [cbElemAddr]))),
                new(
                    3,
                    [mergedPtr],
                    [
                        new IrLoad(13, new(0, 0, 2, 4, false), mergedPtr, loadedObj),
                        new IrNumeric(14, IrNumericOperation.EqualZero, [loadedObj], isNull),
                    ],
                    new IrReturn(15, [isNull])
                ),
            ],
        };
        var recoveredJoin = fixture.Recovery.RecoverTranslatedBody(method, refJoinBody);
        Check(
            recoveredJoin.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredJoin).OfType<IrFieldLoad>().Any(static f => f.FieldChain is [{ Name: "Label" }]),
            "Read-only conflicting reference ByRef block parameters hoist dereferences onto incoming edges into covariant object joins"
        );
        // One arm now supplies the entire static storage area. Its offset-zero
        // reference and the array element still need distinct managed loads.
        var staticBase = JVal();
        IrMethodBody WithStaticStorage(uint usage) =>
            refJoinBody with
            {
                ValueCount = jNext,
                Blocks = refJoinBody.Blocks.SetItem(
                    1,
                    new(
                        1,
                        [],
                        [
                            new IrConstant(8, labelOff, usage),
                            new IrLoad(9, new(0, 0, 2, 4, false), labelOff, labelAddr),
                            new IrLoad(10, new(0, (uint)fixture.Recovery.Layout.ClassStaticFieldsOffset, 2, 4, false), labelAddr, staticBase),
                        ],
                        new IrBranch(11, new(3, [staticBase]))
                    )
                ),
            };
        var staticJoin = fixture.Recovery.RecoverTranslatedBody(method, WithStaticStorage(UsageTypeIntCallback));
        Check(
            staticJoin.Status == RecoveryStatus.Complete
                && AllInstructions(staticJoin).OfType<IrStaticFieldLoad>().Single().FieldChain is [{ Name: "Tag" }]
                && fixture.Recovery.RecoverTranslatedBody(method, WithStaticStorage(UsageTypeWidget)).Status == RecoveryStatus.Partial,
            "A merged static base and reference address load their references on the selected edge and reject an integer static field"
        );
    }

    private static void VerifyThreadStaticDelegatesAndGuards(RecoveryFixture fixture)
    {
        var hints = fixture.Recovery.Layout.HelperHints;
        var tlsTarget = fixture.Frontend.Translate(41).Body.Function;

        // 1. GetThreadStaticData vs GetTypeObject wrapper disambiguation.
        var helperWasm = new WasmFixture { Memory = true };
        helperWasm.Types.Add(([0x7F], [0x7F]));
        helperWasm.Imports.Add(0);
        helperWasm.Functions.Add((0, [0x20, 0x00, 0x0B], null)); // fn#1: exported il2cpp_type_get_object
        helperWasm.Functions.Add((0, [0x20, 0x00, 0x0B], null)); // fn#2: unlabelled TLS lookup
        foreach (
            var (loadOff, callee) in new[]
            {
                ((uint)hints.ClassByvalArgOffset, 1u),
                ((uint)hints.ClassThreadStaticFieldsOffset, 2u),
                ((uint)hints.ClassByvalArgOffset, 2u),
                ((uint)hints.ClassThreadStaticFieldsOffset + 4u, 2u),
            }
        )
        {
            helperWasm.Functions.Add(
                (
                    0,
                    Bytes(w =>
                    {
                        LocalGet(w, 0);
                        Load32(w, loadOff);
                        Call(w, callee);
                        w.Write((byte)0x0B);
                    }),
                    null
                )
            );
        }
        helperWasm.CustomExports.Add(("il2cpp_type_get_object", 1));
        using (var helperStream = new MemoryStream(helperWasm.Build()))
        using (var helperImage = WasmReader.Load(helperStream))
        {
            var probeFrontend = new WasmFrontend(helperImage);
            Check(
                probeFrontend.TryIdentifyHelper(probeFrontend.Translate(3).Body.Function, hints, out var byvalHelper)
                    && byvalHelper.Kind == RuntimeHelperKind.GetTypeObject
                    && probeFrontend.TryIdentifyHelper(probeFrontend.Translate(4).Body.Function, hints, out var tlsHelper)
                    && tlsHelper.Kind == RuntimeHelperKind.GetThreadStaticData
                    && !probeFrontend.TryIdentifyHelper(probeFrontend.Translate(5).Body.Function, hints, out _)
                    && !probeFrontend.TryIdentifyHelper(probeFrontend.Translate(6).Body.Function, hints, out _),
                "Wrapper classification distinguishes ClassByvalArgOffset -> GetTypeObject from ClassThreadStaticFieldsOffset -> GetThreadStaticData"
            );
        }

        // 2. [ThreadStatic] field load/store recovery and unused GetThreadStaticData sweep.
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        var baseBody = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var next = baseBody.ValueCount;
        IrValue Val() => new(next++, IrType.Int32);
        var usagePtr = Val();
        var widgetKlass = Val();
        var tlsData = Val();
        var unusedTls = Val();
        var curThreadVal = Val();
        var oneConst = Val();
        var nextThreadVal = Val();
        var tlsBody = baseBody with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    baseBody.Blocks[0].Parameters,
                    [
                        new IrConstant(1, usagePtr, UsageTypeWidget),
                        new IrLoad(2, new(0, 0, 2, 4, false), usagePtr, widgetKlass),
                        new IrDirectCall(3, tlsTarget, new([IrType.Int32], [IrType.Int32]), [widgetKlass], [tlsData], false),
                        new IrDirectCall(4, tlsTarget, new([IrType.Int32], [IrType.Int32]), [widgetKlass], [unusedTls], false),
                        new IrLoad(5, new(0, 0, 2, 4, true), tlsData, curThreadVal),
                        new IrConstant(6, oneConst, 1),
                        new IrNumeric(7, IrNumericOperation.Add, [curThreadVal, oneConst], nextThreadVal),
                        new IrStore(8, new(0, 0, 2, 4, false), tlsData, nextThreadVal),
                    ],
                    new IrReturn(9, [nextThreadVal])
                ),
            ],
        };
        var recoveredTls = fixture.Recovery.RecoverTranslatedBody(method, tlsBody);
        Check(
            recoveredTls.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredTls).OfType<IrStaticFieldLoad>().Single().FieldChain.Single().Name == "ThreadTotal"
                && AllInstructions(recoveredTls).OfType<IrStaticFieldStore>().Single().FieldChain.Single().Name == "ThreadTotal"
                && !AllInstructions(recoveredTls).OfType<IrDirectCall>().Any(),
            "[ThreadStatic] field layout resolves sequentially from GetThreadStaticData and sweeps unused TLS base lookups"
        );

        // 3. Post-inlining tail-merged .bss metadata init prefix + merged-block inlined array-store check.
        var initVoidTarget = fixture.Frontend.Translate(3).Body.Function;
        var isInstTarget = fixture.Frontend.Translate(12).Body.Function;
        var cbType = fixture.LayoutType("Demo.IntCallback");
        var cbArrayType = cbType.MakeArrayType(1);
        var dispatchMethod = fixture.Methods["Widget.ConstructAndDispatch"];
        var dispatchBody = MethodAnalysis.Simplify(fixture.Frontend.Translate(dispatchMethod).Body).Body;
        var dParams = dispatchBody.Blocks[0].Parameters;
        next = dispatchBody.ValueCount;
        var flagAddr = Val();
        var flagByte = Val();
        var flagOne = Val();
        var usageAddr = Val();
        var zeroIdx = Val();
        var allocArr = Val();
        var arrParam = Val();
        var arrKlass = Val();
        var elemKlass = Val();
        var checkRes = Val();
        var retZero = Val();
        var guardAndArrayBody = dispatchBody with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    dParams,
                    [new IrConstant(1, flagAddr, BssInitFlagA), new IrLoad(2, new(0, 0, 0, 1, false), flagAddr, flagByte)],
                    new IrConditionalBranch(3, flagByte, new(2, []), new(1, []))
                ),
                // Tail-merged init block: begins with InitializeRuntimeMetadata + *(uint8*)flagAddr = 1, then branches into body!
                new(
                    1,
                    [],
                    [
                        new IrConstant(4, usageAddr, UsageTypeIntCallback),
                        new IrDirectCall(5, initVoidTarget, new([IrType.Int32], []), [usageAddr], [], false),
                        new IrConstant(6, flagOne, 1),
                        new IrStore(7, new(0, 0, 0, 1, false), flagAddr, flagOne),
                    ],
                    new IrConditionalBranch(8, dParams[2], new(2, []), new(5, []))
                ),
                new(2, [], [new IrTypeCheck(10, IrTypeCheckKind.CastClass, dParams[0], cbArrayType, allocArr)], new IrBranch(11, new(3, [allocArr]))),
                // Non-standalone checkBlock (has block parameter arrParam):
                new(
                    3,
                    [arrParam],
                    [
                        new IrLoad(12, new(0, 0, 2, 4, false), arrParam, arrKlass),
                        new IrLoad(13, new(0, (uint)hints.ClassElementClassOffset, 2, 4, false), arrKlass, elemKlass),
                        new IrDirectCall(
                            14,
                            isInstTarget,
                            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [dParams[2], elemKlass],
                            [checkRes],
                            false
                        ),
                    ],
                    new IrConditionalBranch(15, checkRes, new(5, []), new(4, []))
                ),
                new(4, [], [], new IrThrowRuntimeException(16, RuntimeExceptionKind.ArrayTypeMismatch)),
                new(
                    5,
                    [],
                    [new IrConstant(17, zeroIdx, 0), new IrArrayStore(18, arrParam, zeroIdx, cbType, dParams[2]), new IrConstant(19, retZero, 0)],
                    new IrReturn(20, [retZero])
                ),
            ],
        };
        // Give block 1 -> 5 a valid argument by branching block 1 to 2 on both arms or returning on false:
        guardAndArrayBody = guardAndArrayBody with
        {
            Blocks = guardAndArrayBody
                .Blocks.SetItem(1, guardAndArrayBody.Blocks[1] with { Terminator = new IrConditionalBranch(8, dParams[2], new(2, []), new(6, [])) })
                .Add(new(6, [], [new IrConstant(21, Val(), 0)], new IrReturn(22, [new(next - 1, IrType.Int32)]))),
            ValueCount = next,
        };
        var recoveredGuards = fixture.Recovery.RecoverTranslatedBody(dispatchMethod, guardAndArrayBody);
        Check(
            recoveredGuards.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredGuards).OfType<IrArrayStore>().Count() == 1
                && !recoveredGuards.Body.Body.Blocks.Any(static b => b.Terminator is IrThrowRuntimeException),
            "Tail-merged .bss metadata guards and parameterized array-store type-check blocks fold cleanly to managed array stores"
        );

        // 4. Inlined Delegate constructor (`MethodInfo.flags` / `parameters_count` + `System.Delegate` stores -> `IrNewDelegate`).
        var evalMethodUsage = Val();
        var evalMethodPtr = Val();
        var methodFlags = Val();
        var staticMask = Val();
        var isStaticBits = Val();
        var paramCount = Val();
        var rawDel = Val();
        var codePtr = Val();
        var nullTarget = Val();
        var delFields = fixture.LayoutType("System.Delegate").DeclaredFields.ToDictionary(static f => f.Name);
        var newObjTarget = fixture.Frontend.Translate(6).Body.Function;
        var delUsage = Val();
        var delKlass = Val();
        var inlinedDelBody = dispatchBody with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    dParams,
                    [
                        new IrConstant(1, delUsage, UsageTypeIntCallback),
                        new IrLoad(2, new(0, 0, 2, 4, false), delUsage, delKlass),
                        new IrDirectCall(3, newObjTarget, new([IrType.Int32], [IrType.Int32]), [delKlass], [rawDel], false),
                        new IrConstant(4, evalMethodUsage, UsageMethodWidgetEval),
                        new IrLoad(5, new(0, 0, 2, 4, false), evalMethodUsage, evalMethodPtr),
                        new IrLoad(6, new(0, (uint)hints.MethodFlagsOffset, 1, 2, false), evalMethodPtr, methodFlags),
                        new IrConstant(7, staticMask, 0x0010),
                        new IrNumeric(8, IrNumericOperation.And, [methodFlags, staticMask], isStaticBits),
                        new IrLoad(9, new(0, (uint)hints.MethodParametersCountOffset, 0, 1, false), evalMethodPtr, paramCount),
                        new IrLoad(10, new(0, (uint)fixture.Recovery.Layout.MethodCodeOffset, 2, 4, false), evalMethodPtr, codePtr),
                        new IrFieldStore(11, rawDel, [delFields["method_ptr"]], codePtr),
                        new IrFieldStore(12, rawDel, [delFields["invoke_impl"]], codePtr),
                        new IrFieldStore(13, rawDel, [delFields["method"]], evalMethodPtr),
                    ],
                    new IrConditionalBranch(14, isStaticBits, new(2, []), new(1, []))
                ),
                new(
                    1,
                    [],
                    [
                        // Define target after rawDel allocation and branch on folded paramCount == 1:
                        new IrNullConstant(15, fixture.LayoutType("System.Object"), nullTarget),
                        new IrFieldStore(16, rawDel, [delFields["m_target"]], nullTarget),
                        new IrFieldStore(17, rawDel, [delFields["method_code"]], nullTarget),
                    ],
                    new IrConditionalBranch(18, paramCount, new(3, []), new(2, []))
                ),
                new(2, [], [], new IrThrowRuntimeException(19, RuntimeExceptionKind.InvalidCast)),
                new(
                    3,
                    [],
                    [
                        new IrManagedCall(
                            20,
                            IrManagedCallKind.DelegateInvoke,
                            cbType.DeclaredMethods.Single(static m => m.Name == "Invoke"),
                            rawDel,
                            [paramCount],
                            retZero,
                            false
                        ),
                    ],
                    new IrReturn(21, [retZero])
                ),
            ],
        };
        var recoveredDel = fixture.Recovery.RecoverTranslatedBody(dispatchMethod, inlinedDelBody);
        Check(
            recoveredDel.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredDel).OfType<IrNewDelegate>().Single().TargetMethod.Name == "Eval"
                && !AllInstructions(recoveredDel).OfType<IrFieldStore>().Any(),
            "Constant MethodInfo header folds and inlined System.Delegate field stores collapse into SSA-valid IrNewDelegate"
        );

        // 5. Proven noreturn IrManagedCall + IrTrap recovers as IrThrow, while a returning callee + IrTrap stays Partial.
        using var noreturnFixture = BuildFixture(noreturnAcceptFieldToken: true);
        IrResultPair CheckNoreturnCall(RecoveryFixture f)
        {
            var caller = f.Methods["Widget.StandaloneClassInit"];
            var callee = f.Methods["Widget.AcceptFieldToken"];
            var handleType = f.LayoutType("System.RuntimeFieldHandle");
            var spGlobal = f.Frontend.StackPointerGlobalIndex.Value;
            var b = MethodAnalysis.Simplify(f.Frontend.Translate(caller).Body).Body;
            var vNext = b.ValueCount;
            var oldSp = new IrValue(vNext++, IrType.Int32);
            var frameBytes = new IrValue(vNext++, IrType.Int32);
            var framePtr = new IrValue(vNext++, IrType.Int32);
            var handleVal = new IrValue(vNext++, IrType.Aggregate);
            var trapBody = b with
            {
                ValueCount = vNext,
                Blocks =
                [
                    new(
                        0,
                        b.Blocks[0].Parameters,
                        [
                            new IrGlobalRead(1, spGlobal, oldSp),
                            new IrConstant(2, frameBytes, 16),
                            new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, frameBytes], framePtr),
                            new IrGlobalWrite(4, spGlobal, framePtr),
                            new IrInitValue(5, framePtr, handleType),
                            new IrIndirectLoad(6, framePtr, handleType, handleVal),
                            new IrManagedCall(7, IrManagedCallKind.Static, callee, null, [handleVal], null, false),
                        ],
                        new IrTrap(8)
                    ),
                ],
            };
            var res = f.Recovery.RecoverTranslatedBody(caller, trapBody);
            return new(res.Status, res.Body.Body.Blocks.Any(static blk => blk.Terminator is IrThrow));
        }

        var provenNoreturn = CheckNoreturnCall(noreturnFixture);
        var returningTrap = CheckNoreturnCall(fixture);
        Check(
            provenNoreturn == new IrResultPair(RecoveryStatus.Complete, true) && returningTrap == new IrResultPair(RecoveryStatus.Partial, false),
            "IrTrap after a managed call becomes IrThrow only when the callee native body has no return path"
        );
    }

    private readonly record struct IrResultPair(RecoveryStatus Status, bool HasThrow);
}
