using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;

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
    }
}
