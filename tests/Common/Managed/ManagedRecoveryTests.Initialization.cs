using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyClassInitHelperIdentity()
    {
        foreach (var pattern in new[] { 0, 1, 2, 3, 4 })
        {
            using var fixture = BuildFixture(classInitPattern: pattern);
            var recognized =
                fixture.Frontend.TryIdentifyHelper(
                    fixture.Frontend.Translate(pattern >= 3 ? 44u : 5u).Body.Function,
                    fixture.Recovery.Layout.HelperHints,
                    out var helper
                )
                && helper.Kind == RuntimeHelperKind.RuntimeClassInit;
            Check(
                recognized == (pattern is 0 or 3),
                "Class initialization requires reading and writing the cctor flag of its own argument; nested class checks and flag queries keep their bodies"
            );
        }
    }

    private static void VerifyClassInitReloads(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.Eval"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = body.Blocks[0].Parameters;
        var widget = method.DeclaringType;
        var count = widget.DeclaredFields.Single(static f => f.Name == "Count");
        var different = widget.BaseType.DeclaredFields.Single(static f => f.Name == "BaseId");
        var next = body.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var usage = Value();
        var klass = Value();
        var snapshot = Value();
        var finished = Value();
        var reread = Value();
        var joined = Value();
        RecoveryResult Reload(bool sameField, bool interveningCall, bool isStatic = false)
        {
            var field = isStatic ? widget.DeclaredFields.Single(static f => f.Name == "SharedTotal") : count;
            var instructions = new List<IrInstruction>
            {
                new IrConstant(1, usage, UsageTypeWidget),
                new IrLoad(2, new(0, 0, 2, 4, false), usage, klass),
                isStatic ? new IrStaticFieldLoad(3, [field], snapshot) : new IrFieldLoad(3, args[0], [field], snapshot),
            };
            if (interveningCall)
                instructions.Add(
                    new IrManagedCall(4, IrManagedCallKind.DirectInstance, fixture.Methods["Widget.Compute"], args[0], [args[1]], null, false)
                );
            instructions.Add(new IrLoad(5, new(0, (uint)fixture.Recovery.Layout.ClassCctorFinishedOffset, 2, 4, false), klass, finished));
            return fixture.Recovery.RecoverTranslatedBody(
                method,
                body with
                {
                    ValueCount = next,
                    Blocks =
                    [
                        new(0, args, [.. instructions], new IrConditionalBranch(6, finished, new(2, [snapshot]), new(1, []))),
                        new(
                            1,
                            [],
                            [
                                new IrRuntimeClassInit(7, widget),
                                isStatic
                                    ? new IrStaticFieldLoad(8, [field], reread)
                                    : new IrFieldLoad(8, args[0], [sameField ? count : different], reread),
                            ],
                            new IrBranch(9, new(2, [reread]))
                        ),
                        new(2, [joined], [], new IrReturn(10, [joined])),
                    ],
                }
            );
        }
        var recovered = Reload(true, false);
        var result = AllInstructions(recovered).ToArray();
        var initIndex = Array.FindIndex(result, static i => i is IrRuntimeClassInit);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && initIndex >= 0
                && result.Skip(initIndex + 1).OfType<IrFieldLoad>().Any(f => f.FieldChain.SequenceEqual([count]))
                && Reload(false, false).Status == RecoveryStatus.Partial
                && Reload(true, true).Status == RecoveryStatus.Partial,
            "Constructor guards retain the post-initialization field reload and reject a different field or an intervening mutating call"
        );
        Check(
            Reload(true, false, true).Status == RecoveryStatus.Complete && Reload(true, true, true).Status == RecoveryStatus.Partial,
            "Static field reloads remain after initialization and cannot reuse a value across an intervening call"
        );
        var fastSecond = Value();
        var slowSecond = Value();
        var combined = Value();
        var otherObject = Value();
        var slowCombined = Value();
        RecoveryResult ParallelReads(bool reverse = false, bool unusedTrap = false, bool wrongField = false)
        {
            return fixture.Recovery.RecoverTranslatedBody(
                method,
                body with
                {
                    ValueCount = next,
                    Blocks =
                    [
                        new(
                            0,
                            args,
                            [
                                new IrConstant(1, usage, UsageTypeWidget),
                                new IrLoad(2, new(0, 0, 2, 4, false), usage, klass),
                                new IrLoad(3, new(0, (uint)fixture.Recovery.Layout.ClassCctorFinishedOffset, 2, 4, false), klass, finished),
                            ],
                            new IrConditionalBranch(4, finished, new(1, []), new(2, []))
                        ),
                        new(
                            1,
                            [],
                            [
                                new IrFieldLoad(5, args[0], [count], snapshot),
                                .. unusedTrap
                                    ? new IrInstruction[]
                                    {
                                        new IrNullConstant(6, widget, otherObject),
                                        new IrFieldLoad(7, otherObject, [count], fastSecond),
                                    }
                                    : new IrInstruction[]
                                    {
                                        new IrFieldLoad(6, args[0], [different], fastSecond),
                                        new IrNumeric(7, IrNumericOperation.Add, [snapshot, fastSecond], combined),
                                    },
                            ],
                            new IrBranch(8, new(3, [unusedTrap ? snapshot : combined]))
                        ),
                        new(
                            2,
                            [],
                            [
                                new IrRuntimeClassInit(9, widget),
                                .. reverse
                                    ? new IrInstruction[]
                                    {
                                        new IrFieldLoad(10, args[0], [different], slowSecond),
                                        new IrFieldLoad(11, args[0], [count], reread),
                                    }
                                : unusedTrap ? new IrInstruction[] { new IrFieldLoad(10, args[0], [count], reread) }
                                : new IrInstruction[]
                                {
                                    new IrFieldLoad(10, args[0], [wrongField ? different : count], reread),
                                    new IrFieldLoad(11, args[0], [different], slowSecond),
                                },
                            ],
                            new IrBranch(12, new(4, []))
                        ),
                        new(
                            4,
                            [],
                            unusedTrap ? [] : [new IrNumeric(13, IrNumericOperation.Add, [reread, slowSecond], slowCombined)],
                            new IrBranch(14, new(3, [unusedTrap ? reread : slowCombined]))
                        ),
                        new(3, [joined], [], new IrReturn(15, [joined])),
                    ],
                }
            );
        }
        Check(
            ParallelReads().Status == RecoveryStatus.Complete,
            "Class initialization guards can retain the slow path when both paths read the same fields in the same order before joining"
        );
        foreach (var rejected in new[] { ParallelReads(reverse: true), ParallelReads(unusedTrap: true), ParallelReads(wrongField: true) })
            Check(
                rejected.Status == RecoveryStatus.Partial,
                "Class initialization preserves the guard when field reads differ, change order or include an unmatched trapping read"
            );
    }

    private static void VerifyPrimitivePointerLoops(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var next = body.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var length = Value();
        var zero = Value();
        var array = Value();
        var start = Value();
        var pointer = Value();
        var remaining = Value();
        var total = Value();
        var loaded = Value();
        var sum = Value();
        var width = Value();
        var one = Value();
        var advance = Value();
        var count = Value();
        var integer = fixture.LayoutType("System.Int32");
        var loop = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    body.Blocks[0].Parameters,
                    [
                        new IrConstant(1, length, 2),
                        new IrConstant(2, zero, 0),
                        new IrNewArray(3, integer.MakeArrayType(1), [length], array),
                        new IrArrayElementAddress(4, array, zero, integer, start),
                    ],
                    new IrBranch(5, new(1, [start, length, zero]))
                ),
                new(
                    1,
                    [pointer, remaining, total],
                    [
                        new IrLoad(6, new(0, 0, 2, 4, true), pointer, loaded),
                        new IrNumeric(7, IrNumericOperation.Add, [total, loaded], sum),
                        new IrConstant(8, width, 4),
                        new IrNumeric(9, IrNumericOperation.Add, [pointer, width], advance),
                        new IrConstant(10, one, 1),
                        new IrNumeric(11, IrNumericOperation.Subtract, [remaining, one], count),
                    ],
                    new IrConditionalBranch(12, count, new(1, [advance, count, sum]), new(2, []))
                ),
                new(2, [], [], new IrReturn(13, [sum])),
            ],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, loop);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && AllInstructions(recovered).OfType<IrPointerOffset>().Single() is { InBytes: true, ElementType.FullName: "System.Int32" }
                && AllInstructions(recovered).OfType<IrIndirectLoad>().Any(static i => i.ValueType.FullName == "System.Int32"),
            "A loop-carried pointer keeps its primitive referent through byte offsets and indirect loads"
        );
    }

    private static void VerifyJoinedMetadataFlags(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var args = body.Blocks[0].Parameters;
        var next = body.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var flag = Value();
        var other = Value();
        var usage = Value();
        var loaded = Value();
        var alternative = Value();
        var joined = Value();
        var one = Value();
        var access = new IrMemoryAccess(0, 0, 0, 1, false);
        RecoveryResult Recover(bool mixedFlag) =>
            fixture.Recovery.RecoverTranslatedBody(
                method,
                body with
                {
                    ValueCount = next,
                    Blocks =
                    [
                        new(
                            0,
                            args,
                            [
                                new IrConstant(1, flag, BssInitFlagA),
                                new IrConstant(2, other, BssInitFlagA + 1),
                                new IrConstant(3, usage, UsageTypeWidget),
                            ],
                            new IrConditionalBranch(4, args[0], new(1, []), new(2, []))
                        ),
                        new(1, [], [new IrLoad(5, access, flag, loaded)], new IrBranch(6, new(3, [loaded]))),
                        new(
                            2,
                            [],
                            [mixedFlag ? new IrLoad(7, access, other, alternative) : new IrConstant(7, alternative, 0)],
                            new IrBranch(8, new(3, [alternative]))
                        ),
                        new(3, [joined], [], new IrConditionalBranch(9, joined, new(5, []), new(4, []))),
                        new(
                            4,
                            [],
                            [
                                new IrDirectCall(10, fixture.Frontend.Translate(3).Body.Function, new([IrType.Int32], []), [usage], [], false),
                                new IrConstant(11, one, 1),
                                new IrStore(12, access, flag, one),
                            ],
                            new IrBranch(13, new(5, []))
                        ),
                        new(5, [], [], new IrReturn(14, [args[1]])),
                    ],
                }
            );
        Check(
            Recover(false).Status == RecoveryStatus.Complete && Recover(true).Status == RecoveryStatus.Partial,
            "A metadata flag merged with a constant folds only when all loaded alternatives name the same initialization flag"
        );
    }
}
