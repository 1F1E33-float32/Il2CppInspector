using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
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
        Check(
            recovered.Blocks[0].Instructions.OfType<IrIndirectStore>().Single().ValueType == pairType
                && !recovered.Blocks[0].Instructions.Any(static i => i is IrLoad or IrStore)
                && multiRecovered.Blocks[0].Instructions.OfType<IrIndirectLoad>().Count() == 1
                && multiRecovered.Blocks[0].Instructions.OfType<IrIndirectStore>().Count() == 2
                && !multiRecovered.Blocks[0].Instructions.Any(static i => i is IrLoad or IrStore)
                && ReferenceEquals(incomplete, AggregateCopyRecoverer.Rewrite(incomplete, fixture.Recovery.Layout, types)),
            "Complete single- and multi-destination struct copies become typed transfers; partial copies retain their original width"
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
