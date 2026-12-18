using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyConstrainedRuntimeContracts()
    {
        using var fixture = BuildFixture(constrainedGenericFixture: true);
        var identity = fixture.Methods["GenericUtil.Identity"];
        var parameter = identity.GetGenericArguments()[0];
        var owner = fixture.LayoutType("Demo.Widget");
        var implementation = fixture.Methods["Widget.Compute"];
        var contract = fixture.Methods["ICompute.Compute"];
        using var scope = GenericSubstitutionScope.Enter(identity, identity.MakeGenericMethod([owner]));
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(implementation).Body).Body;
        var arguments = native.Blocks[0].Parameters;
        var result = new IrValue(arguments.Length, IrType.Int32);
        var target = native.Function with { ManagedMethods = [implementation, fixture.Methods["Widget.Eval"]] };
        var call = new IrDirectCall(1, target, native.Signature, arguments, [result], false);
        var types = new ManagedValueType[arguments.Length + 1];
        types[arguments[0].Id] = ManagedValueType.ByRef(parameter);
        types[arguments[1].Id] = ManagedValueType.Scalar(fixture.LayoutType("System.Int32"));
        types[arguments[^1].Id] = ManagedValueType.MethodPointer(contract);
        Check(
            ManagedTypePropagation.TryResolveDirectCallee(call, fixture.Frontend, types) == contract,
            "An interface MethodInfo resolves a concrete native target through the generic receiver's constraint and vtable"
        );
        types[arguments[0].Id] = ManagedValueType.ObjectReference(fixture.LayoutType("System.String"));
        Check(
            ManagedTypePropagation.TryResolveDirectCallee(call, fixture.Frontend, types) != contract,
            "A constrained interface MethodInfo cannot authorize a call on an unrelated receiver"
        );
        types[arguments[0].Id] = ManagedValueType.ByRef(parameter);
        var other = fixture.Frontend.Translate(fixture.Methods["Widget.Eval"]).Body;
        var wrongImplementation = call with
        {
            Target = other.Function with { ManagedMethods = [fixture.Methods["Widget.Eval"], fixture.Methods["BaseWidget.Eval"]] },
        };
        Check(
            ManagedTypePropagation.TryResolveDirectCallee(wrongImplementation, fixture.Frontend, types) != contract,
            "Matching native signatures do not replace the interface vtable's actual implementation"
        );
    }

    private static void VerifySharedGenericAddresses(RecoveryFixture fixture)
    {
        var method = fixture.Methods["GenericUtil.Identity"];
        var type = method.GetGenericArguments()[0];
        var layout = fixture.Recovery.Layout;
        var target = fixture.Frontend.Translate(fixture.GenericIdentityInt).Body.Function;
        var argument = new IrValue(0, IrType.Int32);
        var klass = new IrValue(1, IrType.Int32);
        var sp = new IrValue(2, IrType.Int32);
        var delta = new IrValue(3, IrType.Int32);
        var spill = new IrValue(4, IrType.Int32);
        var flags = new IrValue(5, IrType.Int32);
        var zero = new IrValue(6, IrType.Int32);
        var condition = new IrValue(7, IrType.Int32);
        var selected = new IrValue(8, IrType.Int32);
        var loaded = new IrValue(9, IrType.Int32);
        var mask = new IrValue(10, IrType.Int32);
        var callerReceiver = new IrValue(11, IrType.Int32);
        var fieldAddress = new IrValue(12, IrType.Int32);
        var callResult = new IrValue(13, IrType.Int32);
        var owner = fixture.LayoutType("Demo.InnerPair");
        var signature = new AbiMethodSignature(
            [
                new(AbiParameterRole.Parameter, 0, type, true, IrType.Int32),
                new(AbiParameterRole.Parameter, 1, owner.MakeByRefType(), true, IrType.Int32),
                new(AbiParameterRole.MethodInfo, -1, null, true, IrType.Int32),
            ],
            type,
            IrType.Int32,
            false
        );
        (IrMethodBody Original, IrMethodBody Rewritten) ArgumentAddress(
            bool byteFlag = false,
            bool inverted = false,
            bool wrongType = false,
            bool wrongFlag = false,
            bool wrongValue = false,
            bool overwrite = false,
            bool interveningCall = false,
            bool nonStack = false,
            bool copyOtherArgument = false,
            bool storeCallerField = false,
            bool storeSpill = false,
            bool crossBlock = false,
            bool onePathOverwrite = false,
            bool onePathMissing = false,
            bool loopBeforeUse = false,
            bool publishBeforeSpill = false,
            bool publishOtherPath = false,
            bool passFrame = false,
            bool publishAfterUse = false
        )
        {
            var flagOffset = byteFlag ? layout.ClassValueTypeFlagOffset : layout.ClassValueTypeFlagOffset & ~3;
            var expectedMask = layout.ClassValueTypeFlagMask << ((layout.ClassValueTypeFlagOffset - flagOffset) * 8);
            var body = new IrMethodBody(
                target,
                new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [argument, callerReceiver, klass],
                        [
                            new IrGlobalRead(1, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
                            new IrConstant(2, delta, unchecked((uint)-4)),
                            new IrConstant(2, zero, 0),
                            new IrNumeric(3, IrNumericOperation.Add, [nonStack ? klass : sp, delta], spill),
                            .. publishBeforeSpill
                                ? new IrInstruction[] { new IrGlobalWrite(3, fixture.Frontend.StackPointerGlobalIndex.Value + 1, spill) }
                                : [],
                            new IrStore(4, new(0, 0, 2, 4, false), spill, wrongValue ? zero : argument),
                            .. copyOtherArgument ? new IrInstruction[] { new IrSlotStore(5, 0, layout.SystemInt32Type, zero) } : [],
                            .. storeCallerField || storeSpill
                                ? new IrInstruction[]
                                {
                                    new IrFieldAddress(5, callerReceiver, [owner.DeclaredFields[0]], fieldAddress),
                                    new IrIndirectStore(5, storeSpill ? spill : fieldAddress, layout.SystemInt32Type, zero),
                                }
                                : [],
                            .. overwrite ? new IrInstruction[] { new IrStore(5, new(0, 1, 0, 1, false), spill, zero) } : [],
                            .. interveningCall
                                ? new IrInstruction[]
                                {
                                    new IrManagedCall(
                                        5,
                                        IrManagedCallKind.Static,
                                        passFrame ? fixture.GenericIdentityInt : fixture.Methods["Widget.StandaloneClassInit"],
                                        null,
                                        passFrame ? [spill] : [],
                                        callResult,
                                        false
                                    ),
                                }
                                : [],
                            new IrLoad(6, new(0, (uint)flagOffset, 0, byteFlag ? 1 : 4, byteFlag), klass, flags),
                            new IrConstant(7, mask, wrongFlag ? expectedMask >> 1 : expectedMask),
                            new IrNumeric(
                                8,
                                wrongFlag ? IrNumericOperation.And
                                    : inverted ? IrNumericOperation.GreaterOrEqualSigned
                                    : IrNumericOperation.LessSigned,
                                [flags, wrongFlag ? mask : zero],
                                condition
                            ),
                            new IrSelect(9, condition, inverted ? spill : argument, inverted ? argument : spill, selected),
                            new IrIndirectLoad(10, selected, type, loaded),
                            .. publishAfterUse
                                ? new IrInstruction[] { new IrGlobalWrite(10, fixture.Frontend.StackPointerGlobalIndex.Value + 1, spill) }
                                : [],
                        ],
                        new IrReturn(11, [loaded])
                    ),
                ],
                14
            );
            if (crossBlock)
            {
                var entry = body.Blocks[0];
                body = body with
                {
                    Blocks =
                    [
                        entry with
                        {
                            Instructions =
                            [
                                .. entry.Instructions.Where(i =>
                                    i.Address < 6 && !(onePathMissing && i.Address == 4) && !(publishOtherPath && i is IrManagedCall)
                                ),
                            ],
                            Terminator = new IrConditionalBranch(5, callerReceiver, new(1, []), new(2, [])),
                        },
                        new(
                            1,
                            [],
                            [
                                .. onePathMissing ? new IrInstruction[] { new IrStore(5, new(0, 0, 2, 4, false), spill, argument) } : [],
                                .. onePathOverwrite ? new IrInstruction[] { new IrStore(5, new(0, 1, 0, 1, false), spill, zero) } : [],
                                .. publishOtherPath
                                    ? new IrInstruction[] { new IrGlobalWrite(5, fixture.Frontend.StackPointerGlobalIndex.Value + 1, spill) }
                                    : [],
                            ],
                            loopBeforeUse ? new IrConditionalBranch(5, callerReceiver, new(1, []), new(3, [])) : new IrBranch(5, new(3, []))
                        ),
                        new(2, [], [], new IrBranch(5, new(3, []))),
                        new(
                            3,
                            [],
                            [.. publishOtherPath ? entry.Instructions.OfType<IrManagedCall>() : [], .. entry.Instructions.Where(i => i.Address >= 6)],
                            entry.Terminator
                        ),
                    ],
                };
            }
            var types = new ManagedValueType[body.ValueCount];
            types[argument.Id] = ManagedValueType.ByRef(type);
            types[callerReceiver.Id] = ManagedValueType.ByRef(owner);
            types[klass.Id] = ManagedValueType.ClassPointer(wrongType ? fixture.LayoutType("System.Int32") : type, isExact: true);
            return (body, GuardAndHelperRewriter.RecoverGenericArgumentAddresses(body, fixture.Frontend, layout, [.. types], signature));
        }
        foreach (
            var recovered in new[]
            {
                ArgumentAddress(),
                ArgumentAddress(byteFlag: true),
                ArgumentAddress(inverted: true),
                ArgumentAddress(copyOtherArgument: true),
                ArgumentAddress(storeCallerField: true),
                ArgumentAddress(crossBlock: true),
                ArgumentAddress(interveningCall: true),
                ArgumentAddress(interveningCall: true, publishAfterUse: true),
                ArgumentAddress(interveningCall: true, crossBlock: true),
            }
        )
        {
            IrVerifier.Verify(recovered.Rewritten, IrVerificationMode.Ssa);
            Check(
                !ReferenceEquals(recovered.Original, recovered.Rewritten)
                    && recovered.Rewritten.Blocks.SelectMany(b => b.Instructions).OfType<IrIndirectLoad>().Single().AddressOperand == argument
                    && !recovered.Rewritten.Blocks.SelectMany(b => b.Instructions).OfType<IrSelect>().Any(),
                "A shared generic argument address uses the same T slot for value and reference instantiations"
            );
        }
        foreach (
            var rejected in new[]
            {
                ArgumentAddress(wrongType: true),
                ArgumentAddress(wrongFlag: true),
                ArgumentAddress(wrongValue: true),
                ArgumentAddress(overwrite: true),
                ArgumentAddress(interveningCall: true, publishBeforeSpill: true),
                ArgumentAddress(interveningCall: true, passFrame: true),
                ArgumentAddress(interveningCall: true, crossBlock: true, publishOtherPath: true),
                ArgumentAddress(nonStack: true),
                ArgumentAddress(storeSpill: true),
                ArgumentAddress(crossBlock: true, onePathOverwrite: true),
                ArgumentAddress(crossBlock: true, onePathMissing: true),
                ArgumentAddress(crossBlock: true, loopBeforeUse: true),
            }
        )
            Check(
                ReferenceEquals(rejected.Original, rejected.Rewritten),
                "Shared generic argument normalization rejects an unrelated type/flag, changed spill or unproven storage"
            );

        var array = argument;
        var index = klass;
        var otherArray = sp;
        var arrayClass = delta;
        var stride = spill;
        var scaled = flags;
        var data = zero;
        var header = condition;
        var address = selected;
        IrMethodBody ArrayAddress(bool other = false, bool wrongOffset = false, uint memory = 0)
        {
            var body = new IrMethodBody(
                target,
                new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [array, index, otherArray],
                        [
                            new IrLoad(1, new(memory, 0, 2, 4, false), other ? otherArray : array, arrayClass),
                            new IrLoad(
                                2,
                                new(memory, (uint)(layout.HelperHints.ClassElementSizeOffset + (wrongOffset ? 4 : 0)), 2, 4, false),
                                arrayClass,
                                stride
                            ),
                            new IrNumeric(3, IrNumericOperation.Multiply, [index, stride], scaled),
                            new IrNumeric(4, IrNumericOperation.Add, [array, scaled], data),
                            new IrConstant(5, header, (ulong)layout.ArrayHeaderSize),
                            new IrNumeric(6, IrNumericOperation.Add, [data, header], address),
                        ],
                        new IrReturn(7, [address])
                    ),
                ],
                9
            );
            var types = Enumerable.Repeat(ManagedValueType.Scalar(layout.SystemInt32Type), body.ValueCount).ToArray();
            types[array.Id] = types[otherArray.Id] = ManagedValueType.ObjectReference(type.MakeArrayType(1));
            return MemoryAccessNormalizer.NormalizeAlignedArrayAddresses(body, layout, [.. types]);
        }
        var arrayBody = ArrayAddress();
        IrVerifier.Verify(arrayBody, IrVerificationMode.Ssa);
        Check(
            arrayBody.Blocks[0].Instructions.OfType<IrArrayElementAddress>().Single()
                is { Array: var receiver, Index: var actualIndex, ElementType: var element }
                && receiver == array
                && actualIndex == index
                && element == type,
            "A generic array uses the element stride read from that same array's class"
        );
        Check(
            !ArrayAddress(other: true).Blocks[0].Instructions.OfType<IrArrayElementAddress>().Any()
                && !ArrayAddress(wrongOffset: true).Blocks[0].Instructions.OfType<IrArrayElementAddress>().Any()
                && !ArrayAddress(memory: 1).Blocks[0].Instructions.OfType<IrArrayElementAddress>().Any(),
            "Runtime array stride recovery rejects another array, another class field and another memory"
        );
    }
}
