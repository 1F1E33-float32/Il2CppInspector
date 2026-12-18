using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static RecoveryResult RecoverPreparedClassPointer(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var arguments = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        var usage = new IrValue(next++, IrType.Int32);
        var klass = new IrValue(next++, IrType.Int32);
        var result = new IrValue(next++, IrType.Int32);
        var body = native with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    arguments,
                    [
                        new IrConstant(1, usage, UsageTypeWidget),
                        new IrLoad(2, new(0, 0, 2, 4, false), usage, klass),
                        new IrDirectCall(
                            3,
                            fixture.Frontend.Translate(44).Body.Function,
                            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [klass, arguments[0]],
                            [result],
                            false
                        ),
                    ],
                    new IrReturn(4, [result])
                ),
            ],
        };
        var types = ManagedTypePropagation.Analyze(
            body,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        ImmutableArray<ManagedLocalSlot> slots = [];
        var prepared = new NativeControlFlowInliner().Rewrite(
            body,
            fixture.Frontend,
            fixture.Recovery.Layout,
            types,
            ref slots,
            callerMethod: method
        );
        Check(
            prepared.Blocks.SelectMany(b => b.Instructions).OfType<IrStaticFieldLoad>().Any(f => f.FieldChain is [{ Name: "SharedTotal" }]),
            "Native preparation retains the exact class-pointer fact before restoring its static field read"
        );
        return fixture.Recovery.RecoverTranslatedBody(method, prepared);
    }

    internal static RecoveryResult RecoverFlagCheckingMutation(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var arguments = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var sp = Value();
        var size = Value();
        var frame = Value();
        var result = Value();
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        var body = native with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    arguments,
                    [
                        new IrGlobalRead(1, global, sp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [sp, size], frame),
                        new IrGlobalWrite(4, global, frame),
                        new IrStore(5, new(0, 0, 2, 4, false), frame, arguments[0]),
                        new IrDirectCall(6, fixture.Frontend.Translate(5).Body.Function, new([IrType.Int32], []), [frame], [], false),
                        new IrLoad(7, new(0, 0, 2, 4, false), frame, result),
                        new IrGlobalWrite(8, global, sp),
                    ],
                    new IrReturn(9, [result])
                ),
            ],
        };
        return fixture.Recovery.RecoverTranslatedBody(method, body);
    }

    internal static RecoveryResult RecoverRepeatedNativeFrames(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var arguments = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        var total = new IrValue(next++, IrType.Int32);
        var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
        instructions.Add(new IrConstant(1, total, 0));
        for (var i = 0; i < 160; i++)
        {
            var value = new IrValue(next++, IrType.Int32);
            var sum = new IrValue(next++, IrType.Int32);
            instructions.Add(
                new IrDirectCall((ulong)(i + 2), native.Function with { ManagedMethods = [] }, native.Signature, arguments, [value], false)
            );
            instructions.Add(new IrNumeric((ulong)(i + 2), IrNumericOperation.Add, [total, value], sum));
            total = sum;
        }
        var body = native with { ValueCount = next, Blocks = [new(0, arguments, instructions.ToImmutable(), new IrReturn(200, [total]))] };
        return fixture.Recovery.RecoverTranslatedBody(method, body);
    }

    internal static RecoveryResult RecoverNestedNativeFrame(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var arguments = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var sp = Value();
        var size = Value();
        var frame = Value();
        var called = Value();
        var saved = Value();
        var result = Value();
        var caller = native with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    arguments,
                    [
                        new IrGlobalRead(1, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [sp, size], frame),
                        new IrGlobalWrite(4, fixture.Frontend.StackPointerGlobalIndex.Value, frame),
                        new IrStore(5, new(0, 0, 2, 4, false), frame, arguments[0]),
                        new IrDirectCall(6, native.Function with { ManagedMethods = [] }, native.Signature, arguments, [called], false),
                        new IrLoad(7, new(0, 0, 2, 4, false), frame, saved),
                        new IrNumeric(8, IrNumericOperation.Add, [saved, called], result),
                        new IrGlobalWrite(9, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                    ],
                    new IrReturn(10, [result])
                ),
            ],
        };
        var types = ManagedTypePropagation.Analyze(
            caller,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        ImmutableArray<ManagedLocalSlot> slots = [];
        var inlined = new NativeControlFlowInliner().Rewrite(caller, fixture.Frontend, fixture.Recovery.Layout, types, ref slots);
        Check(
            !ReferenceEquals(inlined, caller) && !slots.IsEmpty && inlined.Blocks.SelectMany(b => b.Instructions).OfType<IrGlobalRead>().Count() == 1,
            "Native frame isolation can expand a callee while the caller still owns an unsegregated shadow frame"
        );
        return fixture.Recovery.RecoverTranslatedBody(method, caller);
    }

    internal static RecoveryResult RecoverStackMemmove(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var entry = native.Blocks[0].Parameters;
        var makePair = native
            .Blocks.SelectMany(b => b.Instructions)
            .OfType<IrDirectCall>()
            .Single(c => c.Target.ManagedMethods.Contains(fixture.Methods["Widget.MakePair"]));
        var next = native.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var sp = Value();
        var size = Value();
        var frame = Value();
        var width = Value();
        var second = Value();
        var copy = Value();
        var x = Value();
        var y = Value();
        var result = Value();
        var body = native with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    entry,
                    [
                        new IrGlobalRead(1, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [sp, size], frame),
                        new IrGlobalWrite(4, fixture.Frontend.StackPointerGlobalIndex.Value, frame),
                        makePair with
                        {
                            Arguments = [frame, entry[0], entry[1], entry[2]],
                        },
                        new IrConstant(5, width, 8),
                        new IrNumeric(6, IrNumericOperation.Add, [frame, width], second),
                        new IrDirectCall(
                            7,
                            fixture.Frontend.Translate(8).Body.Function,
                            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                            [second, frame, width],
                            [copy],
                            false
                        ),
                        new IrLoad(8, new(0, 0, 2, 4, false), copy, x),
                        new IrLoad(9, new(0, 4, 2, 4, false), copy, y),
                        new IrNumeric(10, IrNumericOperation.Subtract, [x, y], result),
                        new IrGlobalWrite(11, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                    ],
                    new IrReturn(12, [result])
                ),
            ],
        };
        return fixture.Recovery.RecoverTranslatedBody(method, body);
    }

    internal static RecoveryResult RecoverReturnBufferFixture(RecoveryFixture fixture, bool observePrevious)
    {
        var caller = fixture.Methods["Widget.SumPairViaStack"];
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(caller).Body).Body;
        var callee = fixture.Methods["Widget.MakePair"];
        var target = fixture.Frontend.Translate(callee).Body.Function;
        var abi = fixture.Frontend.BindMethodSignature(callee);
        var entry = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var sp = Value();
        var size = Value();
        var frame = Value();
        var zero = Value();
        var previous = Value();
        var readPrevious = Value();
        var result = Value();
        var sum = Value();
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        return fixture.Recovery.RecoverTranslatedBody(
            caller,
            native with
            {
                ValueCount = next,
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [
                            new IrGlobalRead(1, global, sp),
                            new IrConstant(2, size, 16),
                            new IrNumeric(3, IrNumericOperation.Subtract, [sp, size], frame),
                            new IrGlobalWrite(4, global, frame),
                            new IrConstant(5, zero, 0),
                            observePrevious ? new IrConstant(6, previous, 31) : new IrStringLiteral(6, "temporary argument", previous),
                            new IrStore(7, new(0, 0, 2, 4, false), frame, previous),
                            .. observePrevious ? new IrInstruction[] { new IrLoad(8, new(0, 0, 2, 4, false), frame, readPrevious) } : [],
                            new IrDirectCall(
                                9,
                                target,
                                new([.. abi.Parameters.Select(p => p.NativeType)], []),
                                [frame, entry[0], entry[1], zero],
                                [],
                                false
                            ),
                            new IrLoad(10, new(0, 0, 2, 4, false), frame, result),
                            .. observePrevious ? new IrInstruction[] { new IrNumeric(11, IrNumericOperation.Add, [result, readPrevious], sum) } : [],
                            new IrGlobalWrite(12, global, sp),
                        ],
                        new IrReturn(13, [observePrevious ? sum : result])
                    ),
                ],
            }
        );
    }

    private static void VerifyReturnBufferLiveness(RecoveryFixture fixture)
    {
        var reused = RecoverReturnBufferFixture(fixture, false);
        Check(
            reused.Status == RecoveryStatus.Complete
                && !AllInstructions(reused).OfType<IrStringLiteral>().Any()
                && AllInstructions(reused).OfType<IrManagedCall>().Single().Method == fixture.Methods["Widget.MakePair"],
            "A return buffer overwrites an unobserved temporary argument without assigning that argument to returned struct fields"
        );
        Check(
            RecoverReturnBufferFixture(fixture, true).Status == RecoveryStatus.Complete,
            "A pre-call read preserves the previous frame contents across return-buffer reuse"
        );

        using var shared = BuildFixture(runtimeTypeFixture: true, spanFixture: true);
        var placeholder = shared.LayoutType("Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericType");
        var wrapper = shared.LayoutType("Demo.GenericValue`1").MakeGenericType(placeholder);
        var method = wrapper.DeclaredMethods.Single(m => m.Name == "Copy");
        var sp = new IrValue(0, IrType.Int32);
        var size = new IrValue(1, IrType.Int32);
        var frame = new IrValue(2, IrType.Int32);
        var zero = new IrValue(3, IrType.Int32);
        var initial = new IrValue(4, IrType.Int32);
        var result = new IrValue(5, IrType.Int32);
        var global = shared.Frontend.StackPointerGlobalIndex.Value;
        var body = new IrMethodBody(
            new(0, 0x1000, null, null, []),
            new([], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [],
                    [
                        new IrGlobalRead(1, global, sp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [sp, size], frame),
                        new IrGlobalWrite(4, global, frame),
                        new IrConstant(5, zero, 0),
                        new IrNullConstant(6, placeholder, initial),
                        new IrStore(7, new(0, 0, 2, 4, false), frame, initial),
                        new IrDirectCall(
                            8,
                            new(0, 0x1000, null, null, [method]),
                            new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], []),
                            [frame, zero, frame, zero],
                            [],
                            false
                        ),
                        new IrLoad(9, new(0, 0, 2, 4, false), frame, result),
                        new IrGlobalWrite(10, global, sp),
                    ],
                    new IrReturn(11, [result])
                ),
            ],
            6
        );
        var types = new ManagedValueType[body.ValueCount];
        types[initial.Id] = ManagedValueType.Null(placeholder);
        var (rewritten, slots) = StackFrameSegregator.Segregate(body, shared.Frontend, shared.Recovery.Layout, [.. types]);
        IrVerifier.Verify(rewritten, IrVerificationMode.Ssa);
        Check(
            slots.Length == 1 && rewritten.Blocks.SelectMany(b => b.Instructions).OfType<IrStore>().Any(s => s.Address == 7),
            "A trailing return buffer cannot kill the initial value also read through an aliased this parameter"
        );
    }

    private static void VerifyArrayMemoryProjections(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var template = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var int32 = fixture.LayoutType("System.Int32");
        var pair = fixture.LayoutType("Demo.InnerPair");
        var array = new IrValue(0, IrType.Int32);
        var index = new IrValue(1, IrType.Int32);
        var size = new IrValue(2, IrType.Int32);
        var scaled = new IrValue(3, IrType.Int32);
        var address = new IrValue(4, IrType.Int32);
        var result = new IrValue(5, IrType.Int32);
        var parameters = ImmutableArray.Create(
            new ManagedParameter(0, false, pair.MakeArrayType(1), array),
            new ManagedParameter(1, false, int32, index)
        );
        IrMethodBody Recover(uint offset, int width)
        {
            var body = template with
            {
                Signature = new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                Locals = [],
                ValueCount = 6,
                Blocks =
                [
                    new(
                        0,
                        [array, index],
                        [
                            new IrConstant(1, size, 8),
                            new IrNumeric(2, IrNumericOperation.Multiply, [index, size], scaled),
                            new IrNumeric(3, IrNumericOperation.Add, [array, scaled], address),
                            new IrLoad(4, new(0, (uint)fixture.Recovery.Layout.ArrayHeaderSize + offset, 0, width, false), address, result),
                        ],
                        new IrReturn(5, [result])
                    ),
                ],
            };
            for (var round = 0; round < 3; round++)
            {
                var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
                (body, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types);
                body = RecoveryFinalizer.SimplifyGraph(body);
            }
            IrVerifier.Verify(body, IrVerificationMode.Ssa);
            return body;
        }
        var narrowed = Recover(5, 1).Blocks.SelectMany(b => b.Instructions).ToArray();
        Check(
            narrowed.OfType<IrArrayElementAddress>().Any(a => a.Index == index)
                && narrowed.OfType<IrFieldLoad>().Any(l => l.FieldChain[^1].Name == "Y")
                && !narrowed.OfType<IrLoad>().Any()
                && Recover(7, 2).Blocks.SelectMany(b => b.Instructions).OfType<IrLoad>().Any(),
            "Struct-array byte projections retain the selected element and reject intervals crossing its boundary"
        );

        var padded = fixture.LayoutType("Demo.PaddedRecord");
        var receiver = new IrValue(0, IrType.Int32);
        var zero = new IrValue(1, IrType.Int32);
        var observed = new IrValue(2, IrType.Int32);
        bool Removed(uint offset, bool observe)
        {
            var instructions = new List<IrInstruction> { new IrConstant(1, zero, 0), new IrStore(2, new(0, offset, 0, 4, false), receiver, zero) };
            if (observe)
                instructions.Add(new IrLoad(3, new(0, 4, 2, 4, false), receiver, observed));
            instructions.Add(new IrStore(4, new(0, 4, 2, 4, false), receiver, zero));
            var body = template with
            {
                Signature = new([IrType.Int32], [IrType.Int32]),
                Locals = [],
                ValueCount = 3,
                Blocks = [new(0, [receiver], [.. instructions], new IrReturn(5, [observe ? observed : zero]))],
            };
            var types = ManagedTypePropagation.Analyze(
                body,
                method,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: [new(0, false, padded.MakeByRefType(), receiver)]
            );
            var (recovered, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types);
            return !recovered.Blocks.SelectMany(b => b.Instructions).Any(i => i.Address == 2);
        }
        Check(
            Removed(1, false) && !Removed(0, false) && !Removed(1, true),
            "A partial store vanishes only when all non-padding bytes are overwritten before an observable read"
        );
    }

    private static void VerifyDiscardedAggregateReads(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var original = fixture.Frontend.Translate(method).Body;
        var source = new IrValue(0, IrType.Int32);
        var unused = new IrValue(1, IrType.Int64);
        var result = new IrValue(2, IrType.Int32);
        var record = fixture.LayoutType("Demo.OuterBox");
        bool Removed(TypeInfo sourceType, uint offset, uint memory = 0)
        {
            var body = original with
            {
                Signature = new([IrType.Int32], [IrType.Int32]),
                Locals = [],
                ValueCount = 3,
                Blocks =
                [
                    new(
                        0,
                        [source],
                        [new IrLoad(1, new(memory, offset, 0, 8, false), source, unused), new IrConstant(2, result, 7)],
                        new IrReturn(3, [result])
                    ),
                ],
            };
            var rewritten = RecoveryFinalizer.SweepDeadRuntimePointerLoads(
                body,
                method,
                fixture.Frontend,
                fixture.Recovery.Layout,
                null,
                out _,
                [new(0, false, sourceType, source)]
            );
            IrVerifier.Verify(rewritten, IrVerificationMode.Ssa);
            return !rewritten.Blocks.SelectMany(b => b.Instructions).OfType<IrLoad>().Any();
        }
        Check(
            Removed(record, 4)
                && !Removed(record.MakeByRefType(), 4)
                && !Removed(record, (uint)fixture.Recovery.Layout.GetValueStorageSize(record) - 4)
                && !Removed(record, 4, 1),
            "Unused wide reads inside a by-value struct can disappear, while nullable byrefs, out-of-range bytes and other memories retain their traps"
        );
    }

    private static void VerifyArrayDimensions(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var input = body.Blocks[0].Parameters;
        var array = fixture.LayoutType("System.Int32").MakeArrayType(2);
        var next = body.ValueCount;
        IrValue Word() => new(next++, IrType.Int32);
        var old = Word();
        var size = Word();
        var frame = Word();
        var dimensions = new IrValue(next++, IrType.Int64);
        var template = Word();
        var klass = Word();
        var result = Word();
        var length = Word();
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        RecoveryResult Allocate(bool explicitBounds)
        {
            var helper = fixture.Frontend.Translate(explicitBounds ? 42u : 43u).Body;
            return fixture.Recovery.RecoverTranslatedBody(
                method,
                body with
                {
                    ValueCount = next,
                    Blocks =
                    [
                        new(
                            0,
                            input,
                            [
                                new IrGlobalRead(1, global, old),
                                new IrConstant(2, size, 16),
                                new IrNumeric(3, IrNumericOperation.Subtract, [old, size], frame),
                                new IrGlobalWrite(4, global, frame),
                                new IrConstant(5, dimensions, 0x500000003),
                                new IrStore(6, new(0, 0, 3, 8, false), frame, dimensions),
                                new IrNewArray(7, array, [input[0], input[1]], template),
                                new IrLoad(8, new(0, 0, 2, 4, false), template, klass),
                                new IrDirectCall(
                                    9,
                                    helper.Function,
                                    helper.Signature,
                                    explicitBounds ? [klass, frame, frame] : [klass, frame],
                                    [result],
                                    false
                                ),
                                new IrArrayLength(10, result, length),
                                new IrGlobalWrite(11, global, old),
                            ],
                            new IrReturn(12, [length])
                        ),
                    ],
                }
            );
        }
        var recovered = Allocate(false);
        var instructions = AllInstructions(recovered).ToArray();
        var sizes = instructions.OfType<IrConstant>().ToDictionary(static c => c.Result, static c => c.Bits);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && instructions.OfType<IrNewArray>().Single(static i => i.Address == 9).Lengths.Select(v => sizes[v]).SequenceEqual([3UL, 5UL])
                && Allocate(true).Status == RecoveryStatus.Partial,
            "Rectangular array allocation reads each native dimension in order and distinguishes a caller-supplied lower-bound buffer"
        );
    }

    private static void VerifyAlignedStackOffsets(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var original = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var entry = original.Blocks[0].Parameters;
        var old = new IrValue(3, IrType.Int32);
        var size = new IrValue(4, IrType.Int32);
        var frame = new IrValue(5, IrType.Int32);
        var mask = new IrValue(6, IrType.Int32);
        var pointer = new IrValue(7, IrType.Int32);
        var loaded = new IrValue(8, IrType.Int32);
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        IrMethodBody Body(ulong frameSize) =>
            original with
            {
                ValueCount = 9,
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [
                            new IrGlobalRead(1, global, old),
                            new IrConstant(2, size, frameSize),
                            new IrNumeric(3, IrNumericOperation.Subtract, [old, size], frame),
                            new IrGlobalWrite(4, global, frame),
                            new IrConstant(5, mask, 4),
                            new IrNumeric(6, IrNumericOperation.Or, [frame, mask], pointer),
                            new IrStore(7, new(0, 0, 2, 4, false), pointer, entry[0]),
                            new IrLoad(8, new(0, 0, 2, 4, false), pointer, loaded),
                            new IrGlobalWrite(9, global, old),
                        ],
                        new IrReturn(10, [loaded])
                    ),
                ],
            };
        var valid = fixture.Recovery.RecoverTranslatedBody(method, Body(16));
        var occupied = fixture.Recovery.RecoverTranslatedBody(method, Body(12));
        Check(
            valid.Status == RecoveryStatus.Complete && occupied.Status == RecoveryStatus.Partial,
            "Aligned stack OR offsets become addition only when the selected address bits are proven zero"
        );
        RecoveryStatus WithRestore(IrValue offset)
        {
            var body = Body(16);
            var block = body.Blocks[0];
            var restored = new IrValue(body.ValueCount, IrType.Int32);
            return fixture
                .Recovery.RecoverTranslatedBody(
                    method,
                    body with
                    {
                        ValueCount = body.ValueCount + 1,
                        Blocks =
                        [
                            block with
                            {
                                Instructions =
                                [
                                    .. block.Instructions[..^1],
                                    new IrNumeric(9, IrNumericOperation.Add, [frame, offset], restored),
                                    new IrGlobalWrite(10, global, restored),
                                ],
                            },
                        ],
                    }
                )
                .Status;
        }
        Check(
            WithRestore(size) == RecoveryStatus.Complete && WithRestore(mask) == RecoveryStatus.Partial,
            "A computed stack restore must equal the incoming SP, including the full frame displacement"
        );
    }

    private static void VerifySplitConstantStoreBounds(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        var target = fixture.Frontend.Translate(method).Body.Function;
        var pointer = new IrValue(0, IrType.Int32);
        var bits = new IrValue(1, IrType.Int32);
        var owner = fixture.LayoutType("Demo.Widget");
        var label = owner.DeclaredFields.Single(f => f.Name == "Label");
        foreach (
            var (type, offset, value) in new[]
            {
                (owner, (uint)label.Offset - 1, 0UL),
                (fixture.LayoutType("Demo.PaddedRecord"), 1U, 1UL),
                (fixture.LayoutType("Demo.PaddedRecord"), 7U, 0UL),
            }
        )
        {
            var body = new IrMethodBody(
                target,
                new([IrType.Int32], []),
                [],
                [
                    new(
                        0,
                        [pointer],
                        [new IrConstant(1, bits, value), new IrStore(2, new(0, offset, 0, 4, false), pointer, bits)],
                        new IrReturn(3, [])
                    ),
                ],
                2
            );
            var parameters = ImmutableArray.Create(new ManagedParameter(0, false, type.IsValueType ? type.MakeByRefType() : type, pointer));
            var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
            var (recovered, changed) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types);
            Check(
                !changed && recovered.Blocks[0].Instructions.OfType<IrStore>().Any(),
                $"Constant store splitting rejects reference fragments, nonzero padding or out-of-range bytes ({type.Name}, offset {offset})"
            );
        }
    }

    private static void VerifyAggregateCopies(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var next = body.ValueCount;
        var source = new IrValue(next++, IrType.Int32);
        var destination = new IrValue(next++, IrType.Int32);
        var low = new IrValue(next++, IrType.Int32);
        var high = new IrValue(next++, IrType.Int32);
        var pairType = fixture.LayoutType("Demo.InnerPair");
        var copied = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    body.Blocks[0].Parameters,
                    [
                        new IrSlotAddress(1, 0, pairType, source),
                        new IrSlotAddress(2, 1, pairType, destination),
                        new IrInitValue(3, source, pairType),
                        new IrLoad(4, new(0, 0, 2, 4, false), source, low),
                        new IrStore(5, new(0, 0, 2, 4, false), destination, low),
                        new IrLoad(6, new(0, 4, 2, 4, false), source, high),
                        new IrStore(7, new(0, 4, 2, 4, false), destination, high),
                    ],
                    new IrReturn(8, [body.Blocks[0].Parameters[0]])
                ),
            ],
        };
        var types = ManagedTypePropagation.Analyze(
            copied,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        var recovered = AggregateCopyRecoverer.Rewrite(copied, fixture.Recovery.Layout, types);
        IrVerifier.Verify(recovered, IrVerificationMode.Ssa);
        var incomplete = copied with
        {
            Blocks = copied.Blocks.SetItem(0, copied.Blocks[0] with { Instructions = copied.Blocks[0].Instructions.RemoveRange(5, 2) }),
        };
        var fanOut = new IrValue(copied.ValueCount, IrType.Int32);
        var multiCopied = copied with
        {
            ValueCount = copied.ValueCount + 1,
            Blocks =
            [
                copied.Blocks[0] with
                {
                    Instructions =
                    [
                        new IrSlotAddress(1, 0, pairType, source),
                        new IrSlotAddress(2, 1, pairType, destination),
                        new IrSlotAddress(3, 2, pairType, fanOut),
                        new IrInitValue(4, source, pairType),
                        new IrLoad(5, new(0, 0, 2, 4, false), source, low),
                        new IrStore(6, new(0, 0, 2, 4, false), destination, low),
                        new IrStore(7, new(0, 0, 2, 4, false), fanOut, low),
                        new IrLoad(8, new(0, 4, 2, 4, false), source, high),
                        new IrStore(9, new(0, 4, 2, 4, false), fanOut, high),
                        new IrStore(10, new(0, 4, 2, 4, false), destination, high),
                    ],
                },
            ],
        };
        var multiTypes = ManagedTypePropagation.Analyze(
            multiCopied,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        var multiRecovered = AggregateCopyRecoverer.Rewrite(multiCopied, fixture.Recovery.Layout, multiTypes);
        IrVerifier.Verify(multiRecovered, IrVerificationMode.Ssa);
        var partialCopy = AggregateCopyRecoverer.Rewrite(incomplete, fixture.Recovery.Layout, types);
        Check(
            recovered.Blocks[0].Instructions.OfType<IrIndirectStore>().Single().ValueType == pairType
                && !recovered.Blocks[0].Instructions.Any(static i => i is IrLoad or IrStore)
                && multiRecovered.Blocks[0].Instructions.OfType<IrIndirectLoad>().Count() == 1
                && multiRecovered.Blocks[0].Instructions.OfType<IrIndirectStore>().Count() == 2
                && !multiRecovered.Blocks[0].Instructions.Any(static i => i is IrLoad or IrStore)
                && partialCopy.Blocks[0].Instructions.OfType<IrFieldStore>().Single().FieldChain[^1].Name == "X",
            "Complete single- and multi-destination struct copies become typed transfers; a partial copy writes only the covered field"
        );

        var snapshotBits = new IrValue(multiCopied.ValueCount, IrType.Int64);
        var snapshotCopy = multiCopied with
        {
            ValueCount = snapshotBits.Id + 1,
            Blocks =
            [
                new(
                    0,
                    body.Blocks[0].Parameters,
                    [
                        new IrSlotAddress(1, 0, pairType, source),
                        new IrSlotAddress(2, 1, pairType, destination),
                        new IrSlotAddress(3, 2, pairType, fanOut),
                        new IrInitValue(4, source, pairType),
                        new IrLoad(5, new(0, 0, 2, 8, false), source, snapshotBits),
                        new IrInitValue(6, source, pairType),
                    ],
                    new IrConditionalBranch(7, body.Blocks[0].Parameters[0], new(1, []), new(2, []))
                ),
                new(1, [], [new IrStore(8, new(0, 0, 2, 8, false), destination, snapshotBits)], new IrBranch(9, new(3, []))),
                new(2, [], [new IrStore(8, new(0, 0, 2, 8, false), destination, snapshotBits)], new IrBranch(11, new(3, []))),
                new(3, [], [], new IrReturn(12, [body.Blocks[0].Parameters[0]])),
            ],
        };
        var snapshotTypes = ManagedTypePropagation.Analyze(
            snapshotCopy,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        var sharedSnapshot = AggregateCopyRecoverer.Rewrite(snapshotCopy, fixture.Recovery.Layout, snapshotTypes);
        IrVerifier.Verify(sharedSnapshot, IrVerificationMode.Ssa);
        var read = sharedSnapshot.Blocks[0].Instructions.OfType<IrIndirectLoad>().Single();
        Check(
            sharedSnapshot.Blocks[0].Instructions.IndexOf(read)
                < sharedSnapshot.Blocks[0].Instructions.IndexOf(sharedSnapshot.Blocks[0].Instructions.OfType<IrInitValue>().Last())
                && sharedSnapshot.Blocks.SelectMany(b => b.Instructions).OfType<IrIndirectStore>().Count(s => s.Value == read.Result) == 2,
            "Conditional aggregate destinations share one typed snapshot taken before an aliasing source write"
        );
        var scalarUse = new IrValue(snapshotCopy.ValueCount, IrType.Int32);
        var mixedSnapshot = snapshotCopy with
        {
            ValueCount = scalarUse.Id + 1,
            Blocks = snapshotCopy.Blocks.SetItem(
                3,
                snapshotCopy.Blocks[3] with
                {
                    Instructions = [new IrNumeric(12, IrNumericOperation.Wrap, [snapshotBits], scalarUse)],
                    Terminator = new IrReturn(13, [scalarUse]),
                }
            ),
        };
        Check(
            ReferenceEquals(mixedSnapshot, AggregateCopyRecoverer.Rewrite(mixedSnapshot, fixture.Recovery.Layout, snapshotTypes)),
            "An aggregate snapshot with an integer consumer remains available to scalar recovery"
        );

        var ownerMethod = fixture.Methods["Widget.MutateFieldsAndBarriers"];
        var ownerBody = MethodAnalysis.Simplify(fixture.Frontend.Translate(ownerMethod).Body).Body;
        var ownerArgs = ownerBody.Blocks[0].Parameters;
        var coords = ownerMethod.DeclaringType.DeclaredFields.Single(static field => field.Name == "Coords");
        var slot = new IrValue(ownerBody.ValueCount, IrType.Int32);
        var chunk = new IrValue(slot.Id + 1, IrType.Int64);
        var zero = new IrValue(chunk.Id + 1, IrType.Int32);
        var outerType = fixture.LayoutType("Demo.OuterBox");
        var outerSlot = new IrValue(zero.Id + 1, IrType.Int32);
        IrMethodBody CopyField(bool intoField, uint fieldOffset, bool useOuterSlot = false)
        {
            var owner = useOuterSlot ? outerSlot : ownerArgs[0];
            var from = intoField ? slot : owner;
            var to = intoField ? owner : slot;
            var testBody = ownerBody with
            {
                ValueCount = outerSlot.Id + 1,
                Blocks =
                [
                    new(
                        0,
                        ownerArgs,
                        [
                            new IrSlotAddress(1, 0, pairType, slot),
                            .. (useOuterSlot ? new IrInstruction[] { new IrSlotAddress(1, 1, outerType, outerSlot) } : []),
                            new IrConstant(2, zero, 0),
                            new IrLoad(3, new(0, intoField ? 0 : fieldOffset, 2, 8, false), from, chunk),
                            new IrInitValue(4, slot, pairType),
                            new IrStore(5, new(0, intoField ? fieldOffset : 0, 2, 8, false), to, chunk),
                        ],
                        new IrReturn(6, [zero])
                    ),
                ],
            };
            var facts = ManagedTypePropagation.Analyze(
                testBody,
                ownerMethod,
                fixture.Frontend,
                fixture.Recovery.Layout,
                fixture.Frontend.BindMethodSignature(ownerMethod)
            );
            return AggregateCopyRecoverer.Rewrite(testBody, fixture.Recovery.Layout, facts);
        }
        foreach (var intoField in new[] { true, false })
        {
            foreach (var useOuterSlot in new[] { true, false })
            {
                var field = useOuterSlot ? outerType.DeclaredFields[0] : coords;
                var copy = CopyField(intoField, (uint)field.Offset, useOuterSlot);
                IrVerifier.Verify(copy, IrVerificationMode.Ssa);
                Check(
                    copy.Blocks[0].Instructions is [.., IrFieldLoad first, IrFieldLoad second, IrInitValue, IrFieldStore a, IrFieldStore b]
                        && a.Value == first.Result
                        && b.Value == second.Result
                        && (intoField ? a.FieldChain : first.FieldChain).SequenceEqual([field, pairType.DeclaredFields[0]])
                        && (intoField ? b.FieldChain : second.FieldChain).SequenceEqual([field, pairType.DeclaredFields[1]]),
                    $"Copy {(intoField ? "into" : "out of")} {field.Name} at offset {field.Offset} snapshots both members before the intervening write"
                );
            }
        }
        Check(
            CopyField(true, (uint)coords.Offset + 1).Blocks[0].Instructions.OfType<IrStore>().Any(),
            "A shifted native copy cannot be assigned to a neighboring struct field"
        );
    }

    private static void VerifyBulkStackCopyAndEscapeGuard(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.MutateFieldsAndBarriers"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var parameters = body.Blocks[0].Parameters;
        var widgetType = fixture.LayoutType("Demo.Widget");
        var countField = widgetType.DeclaredFields.Single(static f => f.Name == "Count");
        RecoveryResult ClearFields(uint bytes, uint memoryIndex = 0)
        {
            var address = new IrValue(body.ValueCount, IrType.Int32);
            var zero = new IrValue(address.Id + 1, IrType.Int32);
            var size = new IrValue(zero.Id + 1, IrType.Int32);
            var clearBody = body with
            {
                ValueCount = size.Id + 1,
                Blocks =
                [
                    new(
                        0,
                        parameters,
                        [
                            new IrFieldAddress(1, parameters[0], [countField], address),
                            new IrConstant(2, zero, 0),
                            new IrConstant(3, size, bytes),
                            new IrStorage(4, IrStorageOperation.MemoryFill, memoryIndex, 0, [address, zero, size], []),
                        ],
                        new IrReturn(5, [zero])
                    ),
                ],
            };
            return fixture.Recovery.RecoverTranslatedBody(method, clearBody);
        }
        var cleared = ClearFields(8);
        Check(
            cleared.Status == RecoveryStatus.Complete
                && AllInstructions(cleared).OfType<IrFieldStore>().Select(static s => s.FieldChain.Single().Name).SequenceEqual(["Count", "Label"])
                && AllInstructions(cleared).OfType<IrNullConstant>().Single().ReferenceType.FullName == "System.String"
                && ClearFields(7).Status == RecoveryStatus.Partial
                && ClearFields(8, 1).Status == RecoveryStatus.Partial,
            "A zero fill clears consecutive whole scalar and reference fields only in the managed heap memory"
        );
        var coordsField = widgetType.DeclaredFields.Single(static f => f.Name == "Coords");
        var pairType = coordsField.FieldType;
        var pairSize = (ulong)fixture.Recovery.Layout.GetValueStorageSize(pairType);
        var memcpyTarget = fixture.Frontend.Translate(8).Body.Function;
        var escapedCall = MethodAnalysis
            .Simplify(fixture.Frontend.Translate(fixture.Methods["Widget.EscapedStackAndTrap"]).Body)
            .Body.Blocks.SelectMany(static b => b.Instructions)
            .OfType<IrDirectCall>()
            .First(static c => c.Target.ImportName == "ext_unknown")
            .Target;
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;

        IrMethodBody BuildBody(bool escapeUnmappedSubpointer)
        {
            var next = body.ValueCount;
            IrValue Val() => new(next++, IrType.Int32);
            var oldSp = Val();
            var frameBytes = Val();
            var frame = Val();
            var fieldOff = Val();
            var srcPtr = Val();
            var copyLen = Val();
            var copyRet = Val();
            var readY = Val();
            var subOff = Val();
            var subPtr = Val();
            var insts = new List<IrInstruction>
            {
                new IrGlobalRead(1, global, oldSp),
                new IrConstant(2, frameBytes, 16),
                new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, frameBytes], frame),
                new IrGlobalWrite(4, global, frame),
                new IrConstant(5, fieldOff, (ulong)coordsField.Offset),
                new IrNumeric(6, IrNumericOperation.Add, [parameters[0], fieldOff], srcPtr),
                new IrConstant(7, copyLen, pairSize),
                new IrDirectCall(
                    8,
                    memcpyTarget,
                    new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                    [frame, srcPtr, copyLen],
                    [copyRet],
                    false
                ),
                new IrLoad(9, new(0, 4, 2, 4, false), copyRet, readY),
            };
            if (escapeUnmappedSubpointer)
            {
                insts.Add(new IrConstant(10, subOff, 12));
                insts.Add(new IrNumeric(11, IrNumericOperation.Add, [frame, subOff], subPtr));
                insts.Add(new IrDirectCall(12, escapedCall, new([IrType.Int32], []), [subPtr], [], false));
            }
            insts.Add(new IrGlobalWrite(13, global, oldSp));
            return body with { ValueCount = next, Blocks = [new(0, parameters, [.. insts], new IrReturn(14, [readY]))] };
        }

        var clean = fixture.Recovery.RecoverTranslatedBody(method, BuildBody(false));
        var escaped = fixture.Recovery.RecoverTranslatedBody(method, BuildBody(true));
        IrVerifier.Verify(clean.Body.Body, IrVerificationMode.Ssa);
        IrVerifier.Verify(escaped.Body.Body, IrVerificationMode.Ssa);
        Check(
            clean.Status == RecoveryStatus.Complete
                && AllInstructions(clean).OfType<IrFieldAddress>().Any(static f => f.FieldChain is [{ Name: "Coords" }])
                && AllInstructions(clean).OfType<IrFieldLoad>().Any(static f => f.FieldChain is [{ Name: "Y" }])
                && escaped.Status == RecoveryStatus.Partial
                && escaped.Body.LocalSlots.IsEmpty
                && AllInstructions(escaped).OfType<IrUnresolvedInstruction>().Any(static u => u.Reason == IrUnresolvedReason.EscapedStackFrame),
            "Shadow-frame memcpy propagates aggregate slot types and forwards dst, while unmapped escaping frame pointers preserve SP intact"
        );
    }

    private static void VerifyStackLifetimes(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var body = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var parameters = body.Blocks[0].Parameters;
        var next = body.ValueCount;
        var oldSp = new IrValue(next++, IrType.Int32);
        var size = new IrValue(next++, IrType.Int32);
        var frame = new IrValue(next++, IrType.Int32);
        var doubleValue = new IrValue(next++, IrType.Float64);
        var bits = new IrValue(next++, IrType.Int64);
        var low = new IrValue(next++, IrType.Int32);
        var pair = new IrValue(next++, IrType.Aggregate);
        var fieldValue = new IrValue(next++, IrType.Int32);
        var result = new IrValue(next++, IrType.Int32);
        var global = fixture.Frontend.StackPointerGlobalIndex.Value;
        var pairType = fixture.LayoutType("Demo.InnerPair");
        var doubleType = fixture.LayoutType("System.Double");
        var rewritten = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    parameters,
                    [
                        new IrGlobalRead(1, global, oldSp),
                        new IrConstant(2, size, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, size], frame),
                        new IrGlobalWrite(4, global, frame),
                        new IrInitValue(5, frame, doubleType),
                        new IrIndirectLoad(6, frame, doubleType, doubleValue),
                        new IrNumeric(7, IrNumericOperation.Reinterpret, [doubleValue], bits),
                        new IrNumeric(8, IrNumericOperation.Wrap, [bits], low),
                    ],
                    new IrBranch(9, new(1, []))
                ),
                new(1, [], [new IrInitValue(10, frame, pairType)], new IrBranch(11, new(2, []))),
                new(
                    2,
                    [],
                    [
                        new IrIndirectLoad(12, frame, pairType, pair),
                        new IrFieldLoad(13, pair, [pairType.DeclaredFields.Single(static f => f.Name == "Y")], fieldValue),
                        new IrNumeric(14, IrNumericOperation.Add, [low, fieldValue], result),
                        new IrGlobalWrite(15, global, oldSp),
                    ],
                    new IrReturn(16, [result])
                ),
            ],
        };
        var recovered = fixture.Recovery.RecoverTranslatedBody(method, rewritten);
        Check(
            recovered.Status == RecoveryStatus.Complete
                && recovered.Body.LocalSlots.Length == 2
                && recovered.Body.LocalSlots.Select(static s => s.FrameOffset).Distinct().Count() == 1
                && recovered.Body.LocalSlots.Select(static s => s.SlotType.FullName).ToHashSet().SetEquals(["System.Double", "Demo.InnerPair"]),
            "Distinct typed lifetimes at the same frame address become independent CLR locals across blocks"
        );

        var oldLifetime = recovered.Body.LocalSlots.Single(s => s.SlotType == doubleType);
        var currentLifetime = recovered.Body.LocalSlots.Single(s => s.SlotType == pairType);
        var int32 = fixture.LayoutType("System.Int32");
        ImmutableArray<ManagedLocalSlot> cells =
        [
            oldLifetime with
            {
                SlotIndex = 0,
            },
            currentLifetime with
            {
                SlotIndex = 1,
                SlotType = int32,
                ByteSize = 4,
            },
            currentLifetime with
            {
                SlotIndex = 2,
                SlotType = int32,
                ByteSize = 4,
                FrameOffset = 4,
            },
        ];
        var cell = new IrValue(next++, IrType.Int32);
        var loadedCell = new IrValue(next++, IrType.Int32);
        var lateStore = body with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    parameters,
                    [
                        new IrSlotAddress(1, 1, int32, cell),
                        new IrStore(2, new(0, 4, 2, 4, false), cell, parameters[0]),
                        new IrSlotLoad(3, 2, int32, loadedCell),
                    ],
                    new IrReturn(4, [loadedCell])
                ),
            ],
        };
        var rebased = StackFrameSegregator.RebaseSlotAccesses(lateStore, cells, fixture.Recovery.Layout);
        var pendingCall = lateStore with
        {
            Blocks =
            [
                lateStore.Blocks[0] with
                {
                    Instructions = lateStore
                        .Blocks[0]
                        .Instructions.SetItem(1, new IrDirectCall(2, new(0, 0x1000, null, null, []), new([IrType.Int32], []), [cell], [], false)),
                },
            ],
        };
        Check(
            ReferenceEquals(StackFrameSegregator.PromoteScalarSlots(pendingCall, cells), pendingCall),
            "An unexpanded native helper keeps adjacent scalar cells live through their shared frame identity"
        );
        foreach (var beforeCall in new[] { true, false })
        {
            var nativeCall = pendingCall.Blocks[0].Instructions[1];
            var safeLoads = pendingCall with
            {
                Blocks =
                [
                    pendingCall.Blocks[0] with
                    {
                        Instructions =
                        [
                            pendingCall.Blocks[0].Instructions[0],
                            .. beforeCall ? [] : new IrInstruction[] { nativeCall },
                            new IrSlotStore(2, 2, int32, parameters[0]),
                            pendingCall.Blocks[0].Instructions[2],
                            .. beforeCall ? new IrInstruction[] { nativeCall } : [],
                        ],
                    },
                ],
            };
            var promotedLoads = StackFrameSegregator.PromoteScalarSlots(safeLoads, cells);
            IrVerifier.Verify(promotedLoads, IrVerificationMode.Ssa);
            Check(
                !promotedLoads.Blocks.SelectMany(b => b.Instructions).OfType<IrSlotLoad>().Any()
                    && promotedLoads.Blocks.Single().Terminator is IrReturn { Values: [var returned] }
                    && returned == parameters[0],
                "Scalar promotion preserves values captured before a native call or explicitly rewritten after it"
            );
        }
        var cellTypes = ManagedTypePropagation.Analyze(
            rebased,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        var (typedCells, _) = MemoryAndCallRecoverer.Recover(rebased, fixture.Frontend, fixture.Recovery.Layout, cellTypes, method);
        IrVerifier.Verify(typedCells, IrVerificationMode.Ssa);
        Check(
            typedCells.Blocks[0].Instructions.OfType<IrSlotStore>().Single().SlotIndex == 2,
            "A late-inlined adjacent-cell write follows its own lifetime despite another local occupying the same physical bytes"
        );

        var joined = rewritten with
        {
            Blocks = rewritten.Blocks.SetItem(
                0,
                rewritten.Blocks[0] with
                {
                    Terminator = new IrConditionalBranch(9, parameters[0], new(1, []), new(2, [])),
                }
            ),
        };
        Check(
            fixture.Recovery.RecoverTranslatedBody(method, joined).Status == RecoveryStatus.Partial,
            "A branch retaining bytes from the previous type prevents unsafe lifetime separation at the join"
        );
    }

    private static void VerifyPackedScalarsPaddingAndStructJoins(RecoveryFixture fixture)
    {
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var baseBody = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var entry = baseBody.Blocks[0].Parameters;
        var quadType = fixture.LayoutType("Demo.PackedQuad");
        var paddedType = fixture.LayoutType("Demo.PaddedRecord");
        var explicitType = fixture.LayoutType("Demo.ExplicitRecord");
        var intType = fixture.LayoutType("System.Int32");
        var intArrayType = intType.MakeArrayType(1);

        // 1. 4-byte packed Float32/Int32 read & write on PackedQuad + wide 8-byte coalesced store into int[] + narrow 1-byte store into int slot.
        var spGlobal = fixture.Frontend.StackPointerGlobalIndex.Value;
        var next = baseBody.ValueCount;
        IrValue Val(IrType t = IrType.Int32) => new(next++, t);
        var oldSp = Val();
        var frameSize = Val();
        var quadSlot = Val();
        var offFour = Val();
        var intSlot = Val();
        var floatBits = Val();
        var floatCarrier = Val(IrType.Float32);
        var packedRead = Val();
        var arrLen = Val();
        var intArr = Val();
        var wideConst = Val(IrType.Int64);
        var zeroIdx = Val();
        var oneIdx = Val();
        var arrElem0 = Val();
        var arrElem1 = Val();
        var sum01 = Val();
        var updatedInt = Val();
        var finalSum = Val();
        var arrHeader = (uint)fixture.Recovery.Layout.ArrayHeaderSize;
        var packedBody = baseBody with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    entry,
                    [
                        new IrGlobalRead(1, spGlobal, oldSp),
                        new IrConstant(2, frameSize, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [oldSp, frameSize], quadSlot),
                        new IrGlobalWrite(4, spGlobal, quadSlot),
                        new IrInitValue(5, quadSlot, quadType),
                        new IrNumeric(6, IrNumericOperation.Reinterpret, [entry[0]], floatCarrier),
                        new IrStore(7, new(0, 0, 2, 4, false), quadSlot, floatCarrier),
                        new IrLoad(8, new(0, 0, 2, 4, false), quadSlot, packedRead),
                        new IrConstant(9, offFour, 4),
                        new IrNumeric(10, IrNumericOperation.Add, [quadSlot, offFour], intSlot),
                        new IrIndirectStore(11, intSlot, intType, entry[1]),
                        new IrStore(12, new(0, 1, 0, 1, false), intSlot, entry[0]),
                        new IrIndirectLoad(13, intSlot, intType, updatedInt),
                        new IrConstant(14, arrLen, 2),
                        new IrNewArray(15, intArrayType, [arrLen], intArr),
                        new IrConstant(16, wideConst, 0x00000007_00000005UL),
                        new IrStore(17, new(0, arrHeader, 2, 8, false), intArr, wideConst),
                        new IrConstant(18, zeroIdx, 0),
                        new IrConstant(19, oneIdx, 1),
                        new IrArrayLoad(20, intArr, zeroIdx, intType, arrElem0),
                        new IrArrayLoad(21, intArr, oneIdx, intType, arrElem1),
                        new IrNumeric(22, IrNumericOperation.Add, [packedRead, updatedInt], floatBits),
                        new IrNumeric(23, IrNumericOperation.Add, [arrElem0, arrElem1], sum01),
                        new IrNumeric(24, IrNumericOperation.Add, [floatBits, sum01], finalSum),
                        new IrGlobalWrite(25, spGlobal, oldSp),
                    ],
                    new IrReturn(26, [finalSum])
                ),
            ],
        };
        var recoveredPacked = fixture.Recovery.RecoverTranslatedBody(method, packedBody);
        Check(
            recoveredPacked.Status == RecoveryStatus.Complete
                && AllInstructions(recoveredPacked).OfType<IrArrayStore>().Count() == 2
                && AllInstructions(recoveredPacked).OfType<IrFieldStore>().Count() == 3
                && !AllInstructions(recoveredPacked).Any(static i => i is IrLoad or IrStore),
            "Packed scalar struct accesses, sub-word narrow stores and wide primitive array stores recover without raw memory ops"
        );

        // 2. Pure sequential-struct alignment padding load/store elides cleanly, while ExplicitLayout padding is rejected.
        IrMethodBody BuildPaddingBody(TypeInfo recordType)
        {
            var vNext = baseBody.ValueCount;
            var pOldSp = new IrValue(vNext++, IrType.Int32);
            var pFrameSz = new IrValue(vNext++, IrType.Int32);
            var slotPtr = new IrValue(vNext++, IrType.Int32);
            var padByte = new IrValue(vNext++, IrType.Int32);
            var padRead = new IrValue(vNext++, IrType.Int32);
            var outVal = new IrValue(vNext++, IrType.Int32);
            return baseBody with
            {
                ValueCount = vNext,
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [
                            new IrGlobalRead(1, spGlobal, pOldSp),
                            new IrConstant(2, pFrameSz, 16),
                            new IrNumeric(3, IrNumericOperation.Subtract, [pOldSp, pFrameSz], slotPtr),
                            new IrGlobalWrite(4, spGlobal, slotPtr),
                            new IrInitValue(5, slotPtr, recordType),
                            new IrConstant(6, padByte, 0xAA),
                            new IrStore(7, new(0, 2, 0, 2, false), slotPtr, padByte),
                            new IrLoad(8, new(0, 1, 0, 2, false), slotPtr, padRead),
                            new IrNumeric(9, IrNumericOperation.Add, [entry[0], padRead], outVal),
                            new IrGlobalWrite(10, spGlobal, pOldSp),
                        ],
                        new IrReturn(11, [outVal])
                    ),
                ],
            };
        }

        Check(
            fixture.Recovery.RecoverTranslatedBody(method, BuildPaddingBody(paddedType)).Status == RecoveryStatus.Complete
                && fixture.Recovery.RecoverTranslatedBody(method, BuildPaddingBody(explicitType)).Status == RecoveryStatus.Partial,
            "Unoccupied alignment padding accesses elide on SequentialLayout structs and remain rejected on ExplicitLayout structs"
        );

        var sourceArray = Val();
        var destinationArray = Val();
        var snapshot = Val();
        (IrMethodBody Original, IrMethodBody Rewritten) CopyAcrossBranch(uint fieldOffset)
        {
            var arrayType = paddedType.MakeArrayType(1);
            var access = new IrMemoryAccess(0, arrHeader + fieldOffset, 0, 4, false);
            var original = baseBody with
            {
                ValueCount = next,
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [new IrNewArray(1, arrayType, [entry[0]], sourceArray), new IrLoad(2, access, sourceArray, snapshot)],
                        new IrConditionalBranch(3, entry[1], new(1, []), new(2, []))
                    ),
                    new(
                        1,
                        [],
                        [new IrNewArray(4, arrayType, [entry[0]], destinationArray), new IrStore(5, access, destinationArray, snapshot)],
                        new IrBranch(6, new(2, []))
                    ),
                    new(2, [], [], new IrReturn(7, [entry[0]])),
                ],
            };
            var layout = fixture.Recovery.Layout;
            var types = ManagedTypePropagation.Analyze(original, method, fixture.Frontend, layout, fixture.Frontend.BindMethodSignature(method));
            return (original, AggregateCopyRecoverer.Rewrite(original, layout, types));
        }
        var fieldCopy = CopyAcrossBranch(0).Rewritten;
        var cutField = CopyAcrossBranch(3);
        Check(
            fieldCopy.Blocks[0].Instructions.OfType<IrFieldLoad>().Single().FieldChain[^1].Name == "Flag"
                && fieldCopy.Blocks[1].Instructions.OfType<IrFieldStore>().Single().FieldChain[^1].Name == "Flag"
                && ReferenceEquals(cutField.Original, cutField.Rewritten),
            "Struct-array copies snapshot fields before branching, write only on the original path and reject a truncated field"
        );

        var sourceSlot = Val();
        var destinationSlot = Val();
        (IrMethodBody Original, IrMethodBody Rewritten) CopyPaddedScalar(TypeInfo recordType, uint offset)
        {
            var original = baseBody with
            {
                ValueCount = next,
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [
                            new IrSlotAddress(1, 0, recordType, sourceSlot),
                            new IrSlotAddress(2, 1, recordType, destinationSlot),
                            new IrLoad(3, new(0, offset, 0, 4, false), sourceSlot, snapshot),
                            new IrFieldStore(4, sourceSlot, [recordType.DeclaredFields.Single(f => f.Name == "Flag")], entry[0]),
                            new IrStore(5, new(0, offset, 0, 4, false), destinationSlot, snapshot),
                        ],
                        new IrReturn(6, [entry[0]])
                    ),
                ],
            };
            var layout = fixture.Recovery.Layout;
            var types = ManagedTypePropagation.Analyze(original, method, fixture.Frontend, layout, fixture.Frontend.BindMethodSignature(method));
            return (original, AggregateCopyRecoverer.Rewrite(original, layout, types));
        }
        var copyPending = CopyPaddedScalar(paddedType, 0).Original;
        var copyTypes = ManagedTypePropagation.Analyze(
            copyPending,
            method,
            fixture.Frontend,
            fixture.Recovery.Layout,
            fixture.Frontend.BindMethodSignature(method)
        );
        var pendingStore = copyPending.Blocks[0].Instructions.OfType<IrStore>().Single();
        var generated = ImmutableArray.CreateBuilder<IrInstruction>();
        var nextProjection = copyPending.ValueCount;
        Check(
            !MemoryAndCallRecoverer.TryRecoverPackedScalarAccess(
                pendingStore,
                pendingStore.Access,
                pendingStore.Pointer,
                pendingStore.Value,
                new DefUseIndex(copyPending),
                fixture.Recovery.Layout,
                copyTypes,
                ref nextProjection,
                generated
            ),
            "A padding-bearing store keeps its raw load source intact for typed aggregate-copy recovery"
        );
        var scalarStore = pendingStore with { Value = entry[0] };
        Check(
            MemoryAndCallRecoverer.TryRecoverPackedScalarAccess(
                scalarStore,
                scalarStore.Access,
                scalarStore.Pointer,
                scalarStore.Value,
                new DefUseIndex(copyPending),
                fixture.Recovery.Layout,
                copyTypes,
                ref nextProjection,
                generated
            )
                && generated.OfType<IrFieldStore>().Single().FieldChain[^1].Name == "Flag",
            "An independent scalar store writes its complete field while omitting only proven sequential padding"
        );

        var paddedCopy = CopyPaddedScalar(paddedType, 0).Rewritten.Blocks[0].Instructions;
        var explicitCopy = CopyPaddedScalar(explicitType, 0);
        var truncatedCopy = CopyPaddedScalar(paddedType, 3);
        Check(
            paddedCopy.OfType<IrFieldLoad>().Single() is { Result: var saved, FieldChain: [{ Name: "Flag" }] }
                && paddedCopy.OfType<IrFieldStore>().Last().Value == saved
                && paddedCopy.IndexOf(paddedCopy.OfType<IrFieldLoad>().Single()) < paddedCopy.IndexOf(paddedCopy.OfType<IrFieldStore>().First())
                && ReferenceEquals(explicitCopy.Original, explicitCopy.Rewritten)
                && ReferenceEquals(truncatedCopy.Original, truncatedCopy.Rewritten),
            "A single scalar plus sequential padding copies its original value across a source mutation and rejects explicit or partial fields"
        );

        // 3. Conflicting block-parameter join between Value(PackedQuad) and Scalar(Int32) unpacks struct fields on incoming edges.
        next = baseBody.ValueCount;
        var jOldSp = Val();
        var jFrameSz = Val();
        var joinSlot = Val();
        var loadedQuad = Val(IrType.Int32);
        var joinedBits = Val();
        var conflictJoinBody = baseBody with
        {
            ValueCount = next,
            Blocks =
            [
                new(
                    0,
                    entry,
                    [
                        new IrGlobalRead(1, spGlobal, jOldSp),
                        new IrConstant(2, jFrameSz, 16),
                        new IrNumeric(3, IrNumericOperation.Subtract, [jOldSp, jFrameSz], joinSlot),
                        new IrGlobalWrite(4, spGlobal, joinSlot),
                        new IrInitValue(5, joinSlot, quadType),
                    ],
                    new IrConditionalBranch(6, entry[0], new(1, []), new(2, [entry[1]]))
                ),
                new(1, [], [new IrIndirectLoad(7, joinSlot, quadType, loadedQuad)], new IrBranch(8, new(2, [loadedQuad]))),
                new(2, [joinedBits], [new IrGlobalWrite(9, spGlobal, jOldSp)], new IrReturn(10, [joinedBits])),
            ],
        };
        var recoveredConflictJoin = fixture.Recovery.RecoverTranslatedBody(method, conflictJoinBody);
        Check(
            recoveredConflictJoin.Status == RecoveryStatus.Complete
                && !recoveredConflictJoin.Body.ValueTypes.Any(static t => t.Kind == ManagedValueKind.Conflict),
            "Scalar-packable struct values unpack into integer bit-carriers along edges feeding conflicting scalar join parameters"
        );

        // 4. Indexed struct-array subfield loads infer the subfield type rather than the enclosing struct aggregate.
        var arrMethod = fixture.Methods["Widget.ArraysBoxingCastsAndThrows"];
        var arrSig = fixture.Frontend.BindMethodSignature(arrMethod);
        var arrParams = MethodAnalysis.Simplify(fixture.Frontend.Translate(arrMethod).Body).Body.Blocks[0].Parameters;
        var scaledIdx = new IrValue(arrParams.Length, IrType.Int32);
        var shiftThree = new IrValue(arrParams.Length + 1, IrType.Int32);
        var elemPtr = new IrValue(arrParams.Length + 2, IrType.Int32);
        var firstFieldVal = new IrValue(arrParams.Length + 3, IrType.Int32);
        var subfieldLoadBody = baseBody with
        {
            ValueCount = arrParams.Length + 4,
            Blocks =
            [
                new(
                    0,
                    arrParams,
                    [
                        new IrConstant(1, shiftThree, 3),
                        new IrNumeric(2, IrNumericOperation.ShiftLeft, [arrParams[0], shiftThree], scaledIdx),
                        new IrNumeric(3, IrNumericOperation.Add, [arrParams[1], scaledIdx], elemPtr),
                        new IrLoad(4, new(0, arrHeader, 2, 4, true), elemPtr, firstFieldVal),
                    ],
                    new IrReturn(5, [firstFieldVal])
                ),
            ],
        };
        var inferredSubfieldTypes = ManagedTypePropagation.Analyze(subfieldLoadBody, arrMethod, fixture.Frontend, fixture.Recovery.Layout, arrSig);
        Check(
            inferredSubfieldTypes[firstFieldVal.Id] == ManagedValueType.Scalar(intType),
            "Indexed struct-array subfield load infers the resolved field type instead of the enclosing struct aggregate"
        );
        var pairWord = firstFieldVal with { Type = IrType.Int64 };
        var copyBlock = subfieldLoadBody.Blocks[0];
        var pairCopy = fixture.Recovery.RecoverTranslatedBody(
            arrMethod,
            subfieldLoadBody with
            {
                Blocks =
                [
                    copyBlock with
                    {
                        Instructions =
                        [
                            .. copyBlock.Instructions[..3],
                            new IrLoad(4, new(0, arrHeader, 2, 8, false), elemPtr, pairWord),
                            new IrStore(5, new(0, arrHeader, 2, 8, false), arrParams[1], pairWord),
                        ],
                        Terminator = new IrReturn(6, [arrParams[2]]),
                    },
                ],
            }
        );
        Check(
            pairCopy.Status == RecoveryStatus.Complete
                && AllInstructions(pairCopy).OfType<IrArrayLoad>().Single() is { ElementType.FullName: "Demo.InnerPair" } load
                && AllInstructions(pairCopy).OfType<IrArrayStore>().Single() is { ElementType.FullName: "Demo.InnerPair" } store
                && store.Value == load.Result,
            "An eight-byte copy from an indexed struct element to element zero retains the whole value"
        );
        RecoveryResult RecoverStridedLoad(uint byteScale)
        {
            var block = subfieldLoadBody.Blocks[0];
            var instructions = block
                .Instructions.SetItem(0, new IrConstant(1, shiftThree, byteScale))
                .SetItem(1, new IrNumeric(2, IrNumericOperation.Multiply, [arrParams[0], shiftThree], scaledIdx));
            return fixture.Recovery.RecoverTranslatedBody(arrMethod, subfieldLoadBody with { Blocks = [block with { Instructions = instructions }] });
        }
        var strided = RecoverStridedLoad(152);
        var recoveredInstructions = AllInstructions(strided).ToArray();
        Check(
            strided.Status == RecoveryStatus.Complete
                && recoveredInstructions.OfType<IrArrayElementAddress>().Single() is { Index: var elementIndex }
                && recoveredInstructions.OfType<IrNumeric>().Single(n => n.Result == elementIndex)
                    is { Operation: IrNumericOperation.Multiply, Inputs: [_, var factor] }
                && recoveredInstructions.OfType<IrConstant>().Any(c => c.Result == factor && c.Bits == 19)
                && RecoverStridedLoad(150).Status == RecoveryStatus.Partial,
            "Struct array byte scales become element steps only for exact multiples of the layout stride"
        );
    }
}
