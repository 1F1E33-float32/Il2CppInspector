using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyPinnableSpans()
    {
        using var fixture = BuildFixture(pinnableSpanFixture: true);
        var method = fixture.Methods["Widget.StandaloneClassInit"];
        var target = fixture.Frontend.Translate(method).Body.Function;
        var element = fixture.LayoutType("System.Int32");
        var nativeType = fixture.LayoutType("System.IntPtr");
        var array = new IrValue(0, IrType.Int32);
        var offset = new IrValue(1, IrType.Int32);
        var slot = new IrValue(2, IrType.Int32);
        var low = new IrValue(3, IrType.Int64);
        var high = new IrValue(4, IrType.Int64);
        var amount = new IrValue(5, IrType.Int64);
        var shifted = new IrValue(6, IrType.Int64);
        var packed = new IrValue(7, IrType.Int64);
        IrMethodBody Recover(bool wrongElement = false, bool integerOffset = false)
        {
            var span = fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(wrongElement ? fixture.LayoutType("System.String") : element);
            var body = new IrMethodBody(
                target,
                new([IrType.Int32, IrType.Int32], []),
                [],
                [
                    new(
                        0,
                        [array, offset],
                        [
                            new IrSlotAddress(1, 0, span, slot),
                            new IrNumeric(2, IrNumericOperation.ExtendUnsigned, [array], low),
                            new IrNumeric(3, IrNumericOperation.ExtendUnsigned, [offset], high),
                            new IrConstant(4, amount, 32),
                            new IrNumeric(5, IrNumericOperation.ShiftLeft, [high, amount], shifted),
                            new IrNumeric(6, IrNumericOperation.Or, [low, shifted], packed),
                            new IrStore(7, new(0, 0, 2, 8, false), slot, packed),
                        ],
                        new IrReturn(8, [])
                    ),
                ],
                8
            );
            var parameters = ImmutableArray.Create(
                new ManagedParameter(0, false, element.MakeArrayType(1), array),
                new ManagedParameter(1, false, integerOffset ? element : nativeType, offset)
            );
            var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: parameters);
            var (recovered, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, types, method);
            return RecoveryFinalizer.SimplifyGraph(recovered);
        }
        var recovered = Recover();
        IrVerifier.Verify(recovered, IrVerificationMode.Ssa);
        var fields = recovered.Blocks.SelectMany(b => b.Instructions).OfType<IrFieldStore>().ToArray();
        Check(
            fields.Length == 2
                && fields.Single(s => s.FieldChain[^1].Name == "_pinnable").Value == array
                && fields.Single(s => s.FieldChain[^1].Name == "_byteOffset").Value == offset
                && !recovered.Blocks.SelectMany(b => b.Instructions).Any(i => i is IrNumeric or IrStore),
            "A packed legacy Span retains its original array reference and native-width offset without integer pointer reconstruction"
        );
        Check(
            Recover(wrongElement: true).Blocks.SelectMany(b => b.Instructions).OfType<IrStore>().Any()
                && Recover(integerOffset: true).Blocks.SelectMany(b => b.Instructions).OfType<IrStore>().Any(),
            "Pinnable Span packing rejects a mismatched array element and an untyped integer offset"
        );
    }

    private static void VerifySpanSlices()
    {
        using var fixture = BuildFixture(spanFixture: true);
        var method = fixture.Methods["Widget.SumPairViaStack"];
        var target = fixture.Frontend.Translate(method).Body.Function;
        var element = fixture.LayoutType("System.Int32");
        var span = fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(element);
        var pointerField = span.DeclaredFields.Single(f => f.Name == "_pointer");
        var valueField = pointerField.FieldType.DeclaredFields.Single();
        var lengthField = span.DeclaredFields.Single(f => f.Name == "_length");
        var source = new IrValue(0, IrType.Aggregate);
        var start = new IrValue(1, IrType.Int32);
        var length = new IrValue(2, IrType.Int32);
        var parameters = ImmutableArray.Create(
            new ManagedParameter(0, false, span, source),
            new ManagedParameter(1, false, element, start),
            new ManagedParameter(2, false, element, length)
        );
        var destination = new IrValue(3, IrType.Int32);
        var originalLength = new IrValue(4, IrType.Int32);
        var pointer = new IrValue(5, IrType.Int32);
        var enoughStart = new IrValue(6, IrType.Int32);
        var remaining = new IrValue(7, IrType.Int32);
        var enoughLength = new IrValue(8, IrType.Int32);
        var valid = new IrValue(9, IrType.Int32);
        var stride = new IrValue(10, IrType.Int32);
        var scaled = new IrValue(11, IrType.Int32);
        var shiftedPointer = new IrValue(12, IrType.Int32);
        var low = new IrValue(13, IrType.Int64);
        var high = new IrValue(14, IrType.Int64);
        var shift = new IrValue(15, IrType.Int64);
        var shiftedLength = new IrValue(16, IrType.Int64);
        var packed = new IrValue(17, IrType.Int64);
        (IrMethodBody Original, IrMethodBody Rewritten) Recover(
            bool mutate = false,
            bool wrongBound = false,
            int byteStride = 4,
            bool nativeAddress = false,
            bool managedByRef = false,
            bool prefix = false,
            bool nested = false,
            bool effect = false,
            bool loop = false
        )
        {
            var body = new IrMethodBody(
                target,
                new([IrType.Aggregate, IrType.Int32, IrType.Int32], []),
                [],
                [
                    new(
                        0,
                        [source, start, length],
                        [
                            new IrSlotAddress(1, 0, span, destination),
                            new IrFieldLoad(2, source, [lengthField], originalLength),
                            new IrFieldLoad(3, source, [pointerField, valueField], pointer),
                            new IrNumeric(4, IrNumericOperation.LessOrEqualUnsigned, [start, originalLength], enoughStart),
                            new IrNumeric(5, IrNumericOperation.Subtract, [originalLength, start], remaining),
                            new IrNumeric(6, IrNumericOperation.LessOrEqualUnsigned, [length, prefix ? originalLength : remaining], enoughLength),
                            new IrNumeric(7, IrNumericOperation.And, [prefix ? enoughLength : enoughStart, enoughLength], valid),
                        ],
                        new IrConditionalBranch(8, valid, wrongBound ? new(2, []) : new(1, []), wrongBound ? new(1, []) : new(2, []))
                    ),
                    new(
                        1,
                        [],
                        [
                            new IrConstant(9, stride, (ulong)byteStride),
                            new IrNumeric(10, IrNumericOperation.Multiply, [start, stride], scaled),
                            new IrNumeric(11, IrNumericOperation.Add, [pointer, scaled], shiftedPointer),
                            new IrNumeric(12, IrNumericOperation.ExtendUnsigned, [prefix ? pointer : shiftedPointer], low),
                            new IrNumeric(13, IrNumericOperation.ExtendUnsigned, [length], high),
                            new IrConstant(14, shift, 32),
                            new IrNumeric(15, IrNumericOperation.ShiftLeft, [high, shift], shiftedLength),
                            new IrNumeric(16, IrNumericOperation.Or, [low, shiftedLength], packed),
                            .. mutate ? new IrInstruction[] { new IrFieldStore(17, source, [lengthField], start) } : [],
                            new IrStore(18, new(0, 0, 2, 8, false), destination, packed),
                        ],
                        new IrReturn(19, [])
                    ),
                    new(
                        2,
                        [],
                        [new IrManagedCall(20, IrManagedCallKind.Static, fixture.Methods["ThrowHelper.Range"], null, [], null, false)],
                        new IrBranch(21, new(1, []))
                    ),
                ],
                18
            );
            AbiMethodSignature signature = null;
            var activeParameters = parameters;
            if (nativeAddress)
            {
                var pointerSource = source with { Type = IrType.Int32 };
                IrValue Map(IrValue v) => v == source ? pointerSource : v;
                body = body with
                {
                    Signature = body.Signature with { Parameters = body.Signature.Parameters.SetItem(0, IrType.Int32) },
                    Blocks =
                    [
                        .. body.Blocks.Select(b =>
                            b with
                            {
                                Parameters = [.. b.Parameters.Select(Map)],
                                Instructions = [.. b.Instructions.Select(i => IrSemantics.RewriteOperands(i, Map))],
                            }
                        ),
                    ],
                };
                signature = new(
                    [
                        new(AbiParameterRole.Parameter, 0, managedByRef ? span.MakeByRefType() : span, true, IrType.Int32),
                        new(AbiParameterRole.Parameter, 1, element, false, IrType.Int32),
                        new(AbiParameterRole.Parameter, 2, element, false, IrType.Int32),
                    ],
                    fixture.LayoutType("System.Void"),
                    null,
                    false
                );
                activeParameters = [];
            }
            if (nested)
            {
                var owner = fixture.LayoutType("Demo.Widget");
                var field = owner.DeclaredFields.Single(f => f.Name == "Span");
                var instance = source with { Type = IrType.Int32 };
                body = body with
                {
                    Signature = body.Signature with { Parameters = body.Signature.Parameters.SetItem(0, IrType.Int32) },
                    Blocks =
                    [
                        .. body.Blocks.Select(b =>
                            b with
                            {
                                Parameters = [.. b.Parameters.Select(p => p == source ? instance : p)],
                                Instructions =
                                [
                                    .. b.Instructions.Select(i =>
                                        i switch
                                        {
                                            IrFieldLoad load when load.Instance == source => load with
                                            {
                                                Instance = instance,
                                                FieldChain = [field, .. load.FieldChain],
                                            },
                                            IrFieldStore store when store.Instance == source => store with
                                            {
                                                Instance = instance,
                                                FieldChain = [field, .. store.FieldChain],
                                            },
                                            _ => i,
                                        }
                                    ),
                                ],
                            }
                        ),
                    ],
                };
                if (effect)
                    body = body with
                    {
                        Blocks = body.Blocks.SetItem(
                            1,
                            body.Blocks[1] with
                            {
                                Instructions = body.Blocks[1]
                                    .Instructions.Insert(
                                        0,
                                        new IrManagedCall(
                                            8,
                                            IrManagedCallKind.Static,
                                            fixture.Methods["Widget.StandaloneClassInit"],
                                            null,
                                            [],
                                            null,
                                            false
                                        )
                                    ),
                            }
                        ),
                    };
                if (loop)
                    body = body with
                    {
                        Blocks =
                        [
                            .. body.Blocks.Select(b =>
                                b.Id == 1 ? b with { Terminator = new IrConditionalBranch(19, start, new(1, []), new(3, [])) } : b
                            ),
                            new(3, [], [], new IrReturn(22, [])),
                        ],
                    };
                activeParameters = parameters.SetItem(0, new(0, false, owner, instance));
            }
            var current = body;
            while (true)
            {
                var types = ManagedTypePropagation.Analyze(current, method, fixture.Frontend, fixture.Recovery.Layout, signature, activeParameters);
                var rewritten = MemoryAndCallRecoverer.RecoverSlicedSpans(current, types, fixture.Recovery.Layout, method, signature);
                if (ReferenceEquals(current, rewritten))
                    return (body, current);
                current = rewritten;
            }
        }
        var recovered = Recover().Rewritten;
        IrVerifier.Verify(recovered, IrVerificationMode.Ssa);
        var instructions = recovered.Blocks.SelectMany(b => b.Instructions).ToArray();
        Check(
            instructions.OfType<IrManagedCall>().Single(c => c.Method.Name == "Slice")
                is { Receiver: var receiver, Arguments: var arguments, Result: var result }
                && receiver == source
                && arguments.SequenceEqual([start, length])
                && instructions.OfType<IrIndirectStore>().Single().Value == result
                && !instructions.OfType<IrStore>().Any(),
            "A checked packed Span slice uses the original value snapshot and preserves its destination write"
        );
        var prefixSlice = Recover(prefix: true).Rewritten;
        var prefixInstructions = prefixSlice.Blocks.SelectMany(b => b.Instructions).ToArray();
        var prefixCall = prefixInstructions.OfType<IrManagedCall>().Single(c => c.Method.Name == "Slice");
        var invalidPrefix = Recover(prefix: true, wrongBound: true);
        Check(
            prefixInstructions.OfType<IrConstant>().Any(c => c.Result == prefixCall.Arguments[0] && c.Bits == 0)
                && prefixCall.Arguments[1] == length
                && ReferenceEquals(invalidPrefix.Original, invalidPrefix.Rewritten),
            "A prefix Span slice uses start zero and still requires its length bound to hold on the incoming path"
        );
        var copiedArgument = Recover(nativeAddress: true);
        var referencedArgument = Recover(nativeAddress: true, managedByRef: true);
        Check(
            !ReferenceEquals(copiedArgument.Original, copiedArgument.Rewritten)
                && ReferenceEquals(referencedArgument.Original, referencedArgument.Rewritten),
            "The native address of a by-value Span argument is a stable copy, while a managed ref Span may be changed through another alias"
        );
        var changed = Recover(mutate: true);
        var inverted = Recover(wrongBound: true);
        var misaligned = Recover(byteStride: 2);
        Check(
            ReferenceEquals(changed.Original, changed.Rewritten)
                && ReferenceEquals(inverted.Original, inverted.Rewritten)
                && ReferenceEquals(misaligned.Original, misaligned.Rewritten),
            "Span slice recovery rejects a modified snapshot, an inverted bound and a pointer stride that differs from the element size"
        );
        var nestedSpan = Recover(nested: true).Rewritten;
        IrVerifier.Verify(nestedSpan, IrVerificationMode.Ssa);
        var nestedInstructions = nestedSpan.Blocks.SelectMany(b => b.Instructions).ToArray();
        var snapshot = nestedInstructions.OfType<IrFieldLoad>().Single(l => l.FieldChain is [{ Name: "Span" }]).Result;
        Check(
            nestedInstructions.OfType<IrManagedCall>().Single(c => c.Method.Name == "Slice").Receiver == snapshot
                && !nestedInstructions.OfType<IrStore>().Any(),
            "A nested Span slice snapshots the owning field before its length and pointer reads"
        );
        foreach (
            var rejectedSnapshot in new[]
            {
                Recover(nested: true, mutate: true),
                Recover(nested: true, effect: true),
                Recover(nested: true, loop: true),
            }
        )
            Check(
                ReferenceEquals(rejectedSnapshot.Original, rejectedSnapshot.Rewritten),
                "Nested Span snapshots reject intervening mutation, calls and a loop revisiting the store"
            );
        var byrefSource = source with { Type = IrType.Int32 };
        var zero = new IrValue(18, IrType.Int64);
        var joinedHigh = new IrValue(19, IrType.Int64);
        var joinedLow = new IrValue(20, IrType.Int64);
        var effect = new IrValue(21, IrType.Int32);
        (IrMethodBody Original, IrMethodBody Rewritten) MergeHalves(bool mismatchedDefault, bool intoField = false, bool delayed = false)
        {
            var body = new IrMethodBody(
                target,
                new([IrType.Int32, IrType.Int32, IrType.Int32], []),
                [],
                [
                    new(
                        0,
                        [byrefSource, start, length],
                        [new IrSlotAddress(1, 0, span, destination), new IrConstant(2, zero, mismatchedDefault ? 1UL : 0UL)],
                        new IrConditionalBranch(3, start, new(1, []), new(2, [zero, zero]))
                    ),
                    new(
                        1,
                        [],
                        [
                            new IrNumeric(4, IrNumericOperation.ExtendUnsigned, [byrefSource], low),
                            new IrNumeric(5, IrNumericOperation.ExtendUnsigned, [length], high),
                            new IrConstant(6, shift, 32),
                            new IrNumeric(7, IrNumericOperation.ShiftLeft, [high, shift], shiftedLength),
                        ],
                        new IrBranch(8, new(2, [shiftedLength, low]))
                    ),
                    new(
                        2,
                        [joinedHigh, joinedLow],
                        [
                            new IrManagedCall(9, IrManagedCallKind.Static, fixture.Methods["Widget.StandaloneClassInit"], null, [], effect, false),
                            new IrNumeric(10, IrNumericOperation.Or, [joinedLow, joinedHigh], packed),
                            new IrStore(11, new(0, 0, 2, 8, false), destination, packed),
                        ],
                        new IrReturn(12, [])
                    ),
                ],
                22
            );
            var arguments = parameters.SetItem(0, new(0, false, element.MakeByRefType(), byrefSource));
            if (delayed)
            {
                var pointerJoin = joinedLow with { Type = IrType.Int32 };
                var pointerZero = new IrValue(22, IrType.Int32);
                var joinBlock = body.Blocks[2];
                body = body with
                {
                    ValueCount = 23,
                    Blocks =
                    [
                        body.Blocks[0] with
                        {
                            Instructions = body.Blocks[0].Instructions.Add(new IrConstant(2, pointerZero, mismatchedDefault ? 1UL : 0UL)),
                            Terminator = new IrConditionalBranch(3, start, new(1, []), new(2, [zero, pointerZero])),
                        },
                        body.Blocks[1] with
                        {
                            Instructions = body.Blocks[1].Instructions.RemoveAt(0),
                            Terminator = new IrBranch(8, new(2, [shiftedLength, byrefSource])),
                        },
                        joinBlock with
                        {
                            Parameters = [joinedHigh, pointerJoin],
                            Instructions = [joinBlock.Instructions[0]],
                            Terminator = new IrConditionalBranch(9, start, new(3, []), new(4, [])),
                        },
                        new(3, [], [], new IrBranch(10, new(5, []))),
                        new(4, [], [], new IrBranch(10, new(5, []))),
                        new(
                            5,
                            [],
                            [
                                new IrNumeric(10, IrNumericOperation.ExtendUnsigned, [pointerJoin], low),
                                new IrNumeric(10, IrNumericOperation.Or, [low, joinedHigh], packed),
                                joinBlock.Instructions[2],
                            ],
                            joinBlock.Terminator
                        ),
                    ],
                };
            }
            if (intoField)
            {
                var owner = fixture.LayoutType("Demo.Widget");
                var field = owner.DeclaredFields.Single(f => f.Name == "Span");
                var instance = new IrValue(body.ValueCount, IrType.Int32);
                body = body with
                {
                    ValueCount = body.ValueCount + 1,
                    Signature = body.Signature with { Parameters = body.Signature.Parameters.Add(IrType.Int32) },
                    Blocks = body
                        .Blocks.SetItem(0, body.Blocks[0] with { Parameters = body.Blocks[0].Parameters.Add(instance) })
                        .SetItem(
                            2,
                            body.Blocks[2] with
                            {
                                Instructions = body.Blocks[2].Instructions.SetItem(2, new IrFieldStore(11, instance, [field], packed)),
                            }
                        ),
                };
                arguments = arguments.Add(new(3, false, owner, instance));
                var fieldTypes = ManagedTypePropagation.Analyze(
                    body,
                    method,
                    fixture.Frontend,
                    fixture.Recovery.Layout,
                    managedParameters: arguments
                );
                (body, _) = MemoryAndCallRecoverer.Recover(body, fixture.Frontend, fixture.Recovery.Layout, fieldTypes, method);
            }
            var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: arguments);
            ImmutableArray<ManagedLocalSlot> slots = [new(0, -1, 8, span, true)];
            return (body, MemoryAndCallRecoverer.RecoverMergedSpans(body, types, fixture.Recovery.Layout, method, ref slots));
        }
        var fieldMerge = MergeHalves(false, intoField: true).Rewritten;
        IrVerifier.Verify(fieldMerge, IrVerificationMode.Ssa);
        var fieldInstructions = fieldMerge.Blocks.SelectMany(b => b.Instructions).ToArray();
        Check(
            fieldInstructions.OfType<IrFieldAddress>().Single().FieldChain[^1].Name == "Span"
                && fieldInstructions.OfType<IrIndirectStore>().Single().Value.Type == IrType.Aggregate
                && !fieldInstructions.Any(i => i is IrStore or IrFieldStore),
            "A merged packed Span field store exposes its typed address and joins complete values before CIL emission"
        );
        var merged = MergeHalves(false).Rewritten;
        IrVerifier.Verify(merged, IrVerificationMode.Ssa);
        var join = merged.Blocks.Single(b => b.Instructions.OfType<IrIndirectStore>().Any());
        var rejected = MergeHalves(true);
        Check(
            merged.Blocks.SelectMany(b => b.Instructions).OfType<IrInitValue>().Count() == 1
                && join.Instructions[0] is IrManagedCall { Method.Name: "StandaloneClassInit" }
                && join.Instructions.Last() is IrIndirectStore
                && ReferenceEquals(rejected.Original, rejected.Rewritten),
            "Separately merged Span halves become a GC-tracked value on each edge, preserve join effects before the destination write and reject nonzero defaults"
        );
        var delayed = MergeHalves(false, delayed: true).Rewritten;
        IrVerifier.Verify(delayed, IrVerificationMode.Ssa);
        var rejectedDelayed = MergeHalves(true, delayed: true);
        var delayedWrite = delayed.Blocks.Single(b => b.Instructions.OfType<IrIndirectStore>().Any());
        var precedingEffect = delayed.Blocks.Single(b =>
            b.Instructions.OfType<IrManagedCall>().Any(static c => c.Method.Name == "StandaloneClassInit")
        );
        Check(
            !delayed.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any()
                && DominatorTree.Compute(new ControlFlowGraph(delayed)).Dominates(precedingEffect.Id, delayedWrite.Id)
                && (
                    precedingEffect.Id != delayedWrite.Id
                    || precedingEffect.Instructions.IndexOf(
                        precedingEffect.Instructions.OfType<IrManagedCall>().Single(static c => c.Method.Name == "StandaloneClassInit")
                    ) < delayedWrite.Instructions.IndexOf(delayedWrite.Instructions.OfType<IrIndirectStore>().Single())
                )
                && delayed.Blocks.SelectMany(static b => b.Instructions).OfType<IrIndirectStore>().Single().Address == 11
                && ReferenceEquals(rejectedDelayed.Original, rejectedDelayed.Rewritten),
            "Span halves merged before intervening control flow retain the original destination write and reject a nonzero default pointer"
        );
        var incomingSpan = new IrValue(22, IrType.Int64);
        var joinedSpan = new IrValue(23, IrType.Int64);
        (IrMethodBody Original, IrMethodBody Rewritten) MergeTyped(bool wrongType)
        {
            var body = new IrMethodBody(
                target,
                new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int64], []),
                [],
                [
                    new(
                        0,
                        [byrefSource, start, length, incomingSpan],
                        [new IrSlotAddress(1, 0, span, destination)],
                        new IrConditionalBranch(2, start, new(1, []), new(2, [incomingSpan]))
                    ),
                    new(
                        1,
                        [],
                        [
                            new IrNumeric(3, IrNumericOperation.ExtendUnsigned, [byrefSource], low),
                            new IrNumeric(4, IrNumericOperation.ExtendUnsigned, [length], high),
                            new IrConstant(5, shift, 32),
                            new IrNumeric(6, IrNumericOperation.ShiftLeft, [high, shift], shiftedLength),
                            new IrNumeric(7, IrNumericOperation.Or, [low, shiftedLength], packed),
                        ],
                        new IrBranch(8, new(2, [packed]))
                    ),
                    new(
                        2,
                        [joinedSpan],
                        [
                            new IrManagedCall(9, IrManagedCallKind.Static, fixture.Methods["Widget.StandaloneClassInit"], null, [], effect, false),
                            new IrStore(10, new(0, 0, 2, 8, false), destination, joinedSpan),
                        ],
                        new IrReturn(11, [])
                    ),
                ],
                24
            );
            var args = parameters
                .SetItem(0, new(0, false, element.MakeByRefType(), byrefSource))
                .Add(
                    new(
                        3,
                        false,
                        wrongType ? fixture.LayoutType("System.ReadOnlySpan`1").MakeGenericType(fixture.LayoutType("System.Byte")) : span,
                        incomingSpan
                    )
                );
            var types = ManagedTypePropagation.Analyze(body, method, fixture.Frontend, fixture.Recovery.Layout, managedParameters: args);
            ImmutableArray<ManagedLocalSlot> slots = [new(0, -1, 8, span, true)];
            return (body, MemoryAndCallRecoverer.RecoverMergedSpans(body, types, fixture.Recovery.Layout, method, ref slots));
        }
        var typedMerge = MergeTyped(false).Rewritten;
        IrVerifier.Verify(typedMerge, IrVerificationMode.Ssa);
        var wrongMerge = MergeTyped(true);
        Check(
            !typedMerge.Blocks.SelectMany(static b => b.Instructions).OfType<IrStore>().Any()
                && typedMerge
                    .Blocks.SelectMany(static b => b.Instructions)
                    .OfType<IrIndirectStore>()
                    .Any(s => s.Value == typedMerge.Blocks[0].Parameters[3] && s.ValueType == span)
                && ReferenceEquals(wrongMerge.Original, wrongMerge.Rewritten),
            "A Span join accepts an existing typed value beside a packed construction and rejects a different element type"
        );
    }
}
