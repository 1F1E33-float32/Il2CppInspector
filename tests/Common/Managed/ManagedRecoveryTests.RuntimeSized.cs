using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static RecoveryResult RecoverRuntimeSizedFixture(
        RecoveryFixture fixture,
        bool wrongAlignment = false,
        bool wrongSize = false,
        bool invoke = false,
        bool wrongFlag = false,
        bool overwriteTemporary = false,
        bool splitCall = false,
        bool loopBeforeCall = false,
        bool fixedFrame = true,
        bool escapeStack = false,
        bool copyArgument = false,
        bool changeCopySource = false,
        bool changeCopySnapshot = false,
        bool splitAllocation = false,
        bool changedStackPath = false
    )
    {
        var definition = fixture.Methods["GenericUtil.Identity"];
        var method = definition.MakeGenericMethod(definition.GetGenericArguments());
        var type = method.GetGenericArguments()[0];
        var pair = fixture.LayoutType("Demo.InnerPair");
        var app = new AppModel(fixture.Model, false).Build("2022.3.0f1", silent: true);
        var layout = new Il2CppRuntimeLayout(fixture.Model, app);
        var target = fixture.Frontend.Translate(fixture.GenericIdentityInt).Body.Function;
        var input = new IrValue(0, IrType.Int32);
        var context = new IrValue(1, IrType.Int32);
        var sp = new IrValue(2, IrType.Int32);
        var fixedSize = new IrValue(3, IrType.Int32);
        var frame = new IrValue(4, IrType.Int32);
        var rgctx = new IrValue(5, IrType.Int32);
        var klass = new IrValue(6, IrType.Int32);
        var size = new IrValue(7, IrType.Int32);
        var padding = new IrValue(8, IrType.Int32);
        var rounded = new IrValue(9, IrType.Int32);
        var mask = new IrValue(10, IrType.Int32);
        var aligned = new IrValue(11, IrType.Int32);
        var first = new IrValue(12, IrType.Int32);
        var second = new IrValue(13, IrType.Int32);
        var value = new IrValue(14, IrType.Int32);
        var result = new IrValue(15, IrType.Int32);
        var body = new IrMethodBody(
            target,
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [input, context],
                    [
                        new IrGlobalRead(1, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                        new IrConstant(2, fixedSize, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [sp, fixedSize], frame),
                        new IrGlobalWrite(4, fixture.Frontend.StackPointerGlobalIndex.Value, frame),
                        new IrInitValue(5, frame, pair),
                        new IrLoad(6, new(0, (uint)layout.MethodRgctxDataOffset, 2, 4, false), context, rgctx),
                        new IrLoad(7, new(0, 0, 2, 4, false), rgctx, klass),
                        new IrLoad(8, new(0, (uint)(layout.ClassStackSlotSizeOffset + (wrongSize ? 4 : 0)), 2, 4, false), klass, size),
                        new IrConstant(9, padding, 15),
                        new IrNumeric(10, IrNumericOperation.Add, [size, padding], rounded),
                        new IrConstant(11, mask, wrongAlignment ? unchecked((uint)-8) : unchecked((uint)-16)),
                        new IrNumeric(12, IrNumericOperation.And, [rounded, mask], aligned),
                        new IrNumeric(13, IrNumericOperation.Subtract, [frame, aligned], first),
                        new IrGlobalWrite(14, fixture.Frontend.StackPointerGlobalIndex.Value, first),
                        new IrNumeric(15, IrNumericOperation.Subtract, [first, aligned], second),
                        new IrGlobalWrite(16, fixture.Frontend.StackPointerGlobalIndex.Value, second),
                        new IrIndirectLoad(17, input, type, value),
                        new IrIndirectStore(18, first, type, value),
                        new IrInitValue(19, second, type),
                        new IrIndirectLoad(20, first, type, result),
                        new IrGlobalWrite(21, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                        .. escapeStack ? new IrInstruction[] { new IrGlobalWrite(21, fixture.Frontend.StackPointerGlobalIndex.Value + 1, sp) } : [],
                    ],
                    new IrReturn(22, [result])
                ),
            ],
            16
        );
        if (!fixedFrame)
            body = body with
            {
                Blocks =
                [
                    body.Blocks[0] with
                    {
                        Instructions =
                        [
                            .. body.Blocks[0]
                                .Instructions.Where(i => i.Address is < 2 or > 5)
                                .Select(i => IrSemantics.RewriteOperands(i, v => v == frame ? sp : v)),
                        ],
                    },
                ],
            };
        if (splitAllocation)
        {
            var entry = body.Blocks[0];
            body = body with
            {
                Blocks =
                [
                    entry with
                    {
                        Instructions = [.. entry.Instructions.Where(i => i.Address < 13)],
                        Terminator = new IrConditionalBranch(12, input, new(1, []), new(2, [])),
                    },
                    new(
                        1,
                        [],
                        changedStackPath ? [new IrGlobalWrite(12, fixture.Frontend.StackPointerGlobalIndex.Value, sp)] : [],
                        new IrBranch(12, new(3, []))
                    ),
                    new(2, [], [], new IrBranch(12, new(3, []))),
                    new(3, [], [.. entry.Instructions.Where(i => i.Address >= 13)], entry.Terminator),
                ],
            };
        }
        if (copyArgument)
        {
            var flags = new IrValue(16, IrType.Int32);
            var zero = new IrValue(17, IrType.Int32);
            var condition = new IrValue(18, IrType.Int32);
            var reference = new IrValue(19, IrType.Int32);
            var packed = new IrValue(20, IrType.Int32);
            var copied = new IrValue(21, IrType.Int32);
            body = body with
            {
                ValueCount = 22,
                Blocks =
                [
                    new(
                        0,
                        [input, context],
                        [
                            .. body.Blocks[0]
                                .Instructions.TakeWhile(i => i.Address < 19)
                                .Select(i => i.Address == 18 ? new IrSlotStore(18, 0, type, value) : i),
                            .. changeCopySource ? new IrInstruction[] { new IrInitValue(29, input, type) } : [],
                            .. changeCopySnapshot ? new IrInstruction[] { new IrInitValue(29, first, type) } : [],
                            new IrLoad(30, new(0, (uint)((layout.ClassValueTypeFlagOffset & ~3) + (wrongFlag ? 4 : 0)), 2, 4, false), klass, flags),
                            new IrConstant(31, zero, 0),
                            new IrNumeric(32, IrNumericOperation.LessSigned, [flags, zero], condition),
                        ],
                        new IrConditionalBranch(33, condition, new(1, []), new(2, []))
                    ),
                    new(
                        1,
                        [],
                        [new IrIndirectLoad(34, input, type, copied), new IrSlotStore(35, 1, type, copied)],
                        new IrBranch(36, new(3, [second]))
                    ),
                    new(2, [], [new IrSlotLoad(37, 0, type, reference)], new IrBranch(38, new(3, [reference]))),
                    new(
                        3,
                        [packed],
                        [new IrIndirectLoad(39, packed, type, result), new IrGlobalWrite(40, fixture.Frontend.StackPointerGlobalIndex.Value, sp)],
                        new IrReturn(41, [result])
                    ),
                ],
            };
        }
        if (invoke)
        {
            var flags = new IrValue(16, IrType.Int32);
            var zero = new IrValue(17, IrType.Int32);
            var condition = new IrValue(18, IrType.Int32);
            var reference = new IrValue(19, IrType.Int32);
            var packed = new IrValue(20, IrType.Int32);
            var vectorOffset = new IrValue(21, IrType.Int32);
            var vector = new IrValue(22, IrType.Int32);
            var code = new IrValue(23, IrType.Int32);
            var invoker = new IrValue(24, IrType.Int32);
            body = body with
            {
                ValueCount = 25,
                Blocks =
                [
                    new(
                        0,
                        [input, context],
                        [
                            .. body.Blocks[0].Instructions.TakeWhile(i => i.Address < 20),
                            new IrLoad(30, new(0, (uint)((layout.ClassValueTypeFlagOffset & ~3) + (wrongFlag ? 4 : 0)), 2, 4, false), klass, flags),
                            new IrConstant(31, zero, 0),
                            new IrNumeric(32, IrNumericOperation.LessSigned, [flags, zero], condition),
                        ],
                        new IrConditionalBranch(33, condition, new(2, [first]), new(1, []))
                    ),
                    new(1, [], [new IrLoad(34, new(0, 0, 2, 4, false), first, reference)], new IrBranch(35, new(2, [reference]))),
                    new(
                        2,
                        [packed],
                        [
                            .. overwriteTemporary ? new IrInstruction[] { new IrInitValue(36, first, type) } : [],
                            new IrConstant(37, vectorOffset, 8),
                            new IrNumeric(38, IrNumericOperation.Add, [frame, vectorOffset], vector),
                            new IrStore(39, new(0, 0, 2, 4, false), vector, packed),
                            new IrLoad(40, new(0, (uint)layout.MethodCodeOffset, 2, 4, false), context, code),
                            new IrLoad(41, new(0, (uint)layout.MethodInvokerOffset, 2, 4, false), context, invoker),
                            new IrIndirectCall(
                                42,
                                0,
                                invoker,
                                new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], []),
                                [code, context, zero, vector, second],
                                [],
                                false
                            ),
                            new IrIndirectLoad(43, second, type, result),
                            new IrGlobalWrite(44, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                        ],
                        new IrReturn(45, [result])
                    ),
                ],
            };
        }
        if (splitCall)
        {
            var join = body.Blocks[2];
            var branchValue = new IrValue(body.ValueCount, IrType.Int32);
            var choice = new IrValue(body.ValueCount + 1, IrType.Int32);
            var merged = new IrValue(body.ValueCount + 2, IrType.Int32);
            var flags = new IrValue(body.ValueCount + 3, IrType.Int32);
            body = body with
            {
                ValueCount = body.ValueCount + 4,
                Blocks =
                [
                    .. body.Blocks[..2],
                    join with
                    {
                        Instructions =
                        [
                            new IrConstant(50, branchValue, 1),
                            new IrLoad(51, new(0, (uint)(layout.ClassValueTypeFlagOffset & ~3), 2, 4, false), klass, flags),
                            new IrNumeric(52, IrNumericOperation.And, [flags, branchValue], choice),
                        ],
                        Terminator = new IrConditionalBranch(53, choice, new(3, []), new(4, [branchValue])),
                    },
                    new(
                        3,
                        [],
                        overwriteTemporary ? [new IrInitValue(54, first, type)] : [],
                        loopBeforeCall ? new IrConditionalBranch(55, choice, new(3, []), new(4, [choice])) : new IrBranch(55, new(4, [choice]))
                    ),
                    new(
                        4,
                        [merged],
                        [
                            // Retain the second diamond's result in separate frame
                            // storage until invocation recovery removes the vector.
                            new IrStore(56, new(0, 0, 2, 4, false), frame, merged),
                            .. join.Instructions.Where(i => i.Address != 36),
                        ],
                        join.Terminator
                    ),
                ],
            };
        }
        var signature = new AbiMethodSignature(
            [
                new(AbiParameterRole.Parameter, 0, type.MakeByRefType(), true, IrType.Int32),
                new(AbiParameterRole.MethodInfo, -1, null, true, IrType.Int32),
            ],
            type,
            IrType.Int32,
            false
        );
        ImmutableArray<ManagedLocalSlot> slots = [];
        while (true)
        {
            var before = body;
            body = GuardAndHelperRewriter.Rewrite(body, method, fixture.Frontend, layout, signature);
            var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, layout, signature);
            (body, slots) = StackFrameSegregator.Segregate(body, fixture.Frontend, layout, types, existingSlots: slots);
            types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, layout, signature);
            (body, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, layout, types, method);
            if (ReferenceEquals(body, before))
                break;
            body = RecoveryFinalizer.SimplifyGraph(body);
        }
        return RecoveryFinalizer.Finalize(method, body, signature, slots, fixture.Frontend, layout);
    }

    private static void VerifyRuntimeSizedStorage(RecoveryFixture fixture)
    {
        var result = RecoverRuntimeSizedFixture(fixture);
        Check(
            result.Status == RecoveryStatus.Complete
                && result.Body.LocalSlots.Length == 3
                && result.Body.LocalSlots.Select(s => s.SlotIndex).SequenceEqual([0, 1, 2])
                && result.Body.LocalSlots.Select(s => s.FrameId).Distinct().Count() == 3
                && result.Body.LocalSlots.Count(s => s.SlotType.IsGenericParameter && s.ByteSize == 0) == 2,
            "Runtime-sized T locals retain independent identities alongside a fixed frame without guessing generic byte sizes"
        );
        var invoked = RecoverRuntimeSizedFixture(fixture, invoke: true);
        Check(
            RecoverRuntimeSizedFixture(fixture, splitAllocation: true).Status == RecoveryStatus.Complete,
            "Runtime-sized allocation follows the same current stack pointer through every incoming branch"
        );
        Check(
            RecoverRuntimeSizedFixture(fixture, splitAllocation: true, changedStackPath: true).Status == RecoveryStatus.Partial,
            "Runtime-sized allocation rejects a stack base invalidated on one incoming branch"
        );
        var dynamicOnly = RecoverRuntimeSizedFixture(fixture, fixedFrame: false);
        var argumentCopy = RecoverRuntimeSizedFixture(fixture, fixedFrame: false, copyArgument: true);
        Check(
            argumentCopy.Status == RecoveryStatus.Complete
                && argumentCopy.Body.Body.Blocks.Length == 1
                && AllInstructions(argumentCopy).OfType<IrSlotStore>().Any(s => s.SlotType.IsGenericParameter),
            "The value-copy and reference-snapshot ABI paths collapse into one private typed generic temporary"
        );
        foreach (
            var rejected in new[]
            {
                RecoverRuntimeSizedFixture(fixture, fixedFrame: false, copyArgument: true, changeCopySource: true),
                RecoverRuntimeSizedFixture(fixture, fixedFrame: false, copyArgument: true, changeCopySnapshot: true),
                RecoverRuntimeSizedFixture(fixture, fixedFrame: false, copyArgument: true, wrongFlag: true),
            }
        )
            Check(
                rejected.Status == RecoveryStatus.Partial && rejected.Body.Body.Blocks.Any(b => b.Terminator is IrConditionalBranch),
                "Generic copy diamonds retain the conditional when the source snapshot changed or the class flag is unrelated"
            );
        Check(
            dynamicOnly.Status == RecoveryStatus.Complete
                && dynamicOnly.Body.LocalSlots.Length == 2
                && !AllInstructions(dynamicOnly).Any(i => i is IrGlobalRead or IrGlobalWrite),
            "A purely runtime-sized frame removes its saved SP and restore after all allocations become managed locals"
        );
        Check(
            RecoverRuntimeSizedFixture(fixture, fixedFrame: false, escapeStack: true).Status == RecoveryStatus.Partial,
            "An incoming stack pointer published outside its own restore is still an escape"
        );
        Check(
            invoked.Status == RecoveryStatus.Complete
                && AllInstructions(invoked).OfType<IrManagedCall>().Single().Method.GetGenericArguments()[0].IsGenericParameter,
            "A runtime-sized generic local feeds an invoker through both reference-value and value-address branches"
        );
        Check(
            RecoverRuntimeSizedFixture(fixture, invoke: true, splitCall: true).Status == RecoveryStatus.Complete,
            "A generic invoker preserves its argument snapshot across another conditional join"
        );
        foreach (
            var rejected in new[]
            {
                RecoverRuntimeSizedFixture(fixture, invoke: true, splitCall: true, overwriteTemporary: true),
                RecoverRuntimeSizedFixture(fixture, invoke: true, splitCall: true, loopBeforeCall: true),
            }
        )
            Check(
                rejected.Status == RecoveryStatus.Partial
                    && AllInstructions(rejected).OfType<IrUnresolvedInstruction>().Any(i => i.OriginalInstruction is IrIndirectCall),
                "Cross-block invoker snapshots leave the native invocation unresolved after a mutation or a loop"
            );
        Check(
            RecoverRuntimeSizedFixture(fixture, invoke: true, wrongFlag: true).Status == RecoveryStatus.Partial
                && RecoverRuntimeSizedFixture(fixture, invoke: true, overwriteTemporary: true).Status == RecoveryStatus.Partial,
            "Generic invoker argument joins reject another class flag and mutations after the reference snapshot"
        );
        Check(
            RecoverRuntimeSizedFixture(fixture, wrongAlignment: true).Status == RecoveryStatus.Partial
                && RecoverRuntimeSizedFixture(fixture, wrongSize: true).Status == RecoveryStatus.Partial,
            "Runtime-sized stack recovery rejects another alignment and a class field other than stack_slot_size"
        );
    }
}
