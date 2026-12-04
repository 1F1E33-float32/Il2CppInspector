using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using dnlib.DotNet.Emit;
using Il2CppInspector.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Pipeline;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    internal static void Run(string binaryPath, string metadataPath)
    {
        VerifyCilValidatorRejections();
        VerifyNumericAndControlFlowJitExecution();
        VerifyJoinJitExecution();
        VerifyFieldCopyJitExecution();
        VerifyProjectedLoadJitExecution();
        VerifySpanElementJitExecution();
        VerifySpanConstructionJitExecution();
        VerifyPinnableSpanJitExecution();
        VerifyPackedReferenceJitExecution();
        VerifyNullAccessJitExecution();
        VerifyOverlappingZeroJitExecution();
        VerifyReferenceJoinJitExecution();
        VerifyFieldRvaJitExecution();
        VerifyNativeValueArgumentJitExecution();
        VerifyWideStackScalarJitExecution();
        VerifyFrameJoinJitExecution();
        VerifyPipelineOutcomesAndAssemblyExport();
        if (!string.IsNullOrEmpty(binaryPath) && !string.IsNullOrEmpty(metadataPath))
            VerifySample(binaryPath, metadataPath);
    }

    private static void VerifyCilValidatorRejections()
    {
        var module = new ModuleDefUser("ValidatorFixture.dll") { Kind = ModuleKind.Dll };
        var asm = new AssemblyDefUser("ValidatorFixture", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);
        var holder = new TypeDefUser("Demo", "ValidatorHost", module.CorLibTypes.Object.TypeDefOrRef);
        module.Types.Add(holder);

        MethodDef MakeMethod(string name, TypeSig retType, params TypeSig[] paramTypes)
        {
            var m = new MethodDefUser(name, MethodSig.CreateStatic(retType, paramTypes), MethodAttributes.Public | MethodAttributes.Static);
            holder.Methods.Add(m);
            return m;
        }

        // 1. Evaluation-stack underflow.
        var underflow = MakeMethod("Underflow", module.CorLibTypes.Int32);
        var b1 = new CilBody { Instructions = { OpCodes.Ldc_I4_1.ToInstruction(), OpCodes.Add.ToInstruction(), OpCodes.Ret.ToInstruction() } };
        Check(!CilBodyValidator.Validate(underflow, b1, null, out var d1) && !d1.IsEmpty, "CilBodyValidator rejects evaluation-stack underflow");

        // 2. Stack height mismatch across branch join.
        var mismatch = MakeMethod("HeightMismatch", module.CorLibTypes.Void, module.CorLibTypes.Int32);
        var joinInst = OpCodes.Ret.ToInstruction();
        var b2 = new CilBody
        {
            Instructions = { OpCodes.Ldarg_0.ToInstruction(), OpCodes.Brfalse.ToInstruction(joinInst), OpCodes.Ldc_I4_1.ToInstruction(), joinInst },
        };
        Check(
            !CilBodyValidator.Validate(mismatch, b2, null, out var d2) && !d2.IsEmpty,
            "CilBodyValidator rejects evaluation-stack height mismatch at branch target"
        );

        // 3. Invalid shift count type (I8 << I8 without conv.i4) and invalid int32 return for object reference.
        var badShift = MakeMethod("BadShift", module.CorLibTypes.Int64, module.CorLibTypes.Int64);
        var b3 = new CilBody
        {
            Instructions =
            {
                OpCodes.Ldarg_0.ToInstruction(),
                OpCodes.Ldc_I8.ToInstruction(2L),
                OpCodes.Shl.ToInstruction(),
                OpCodes.Ret.ToInstruction(),
            },
        };
        Check(!CilBodyValidator.Validate(badShift, b3, null, out _), "CilBodyValidator rejects int64 shift count without conv.i4");

        var badRefRet = MakeMethod("BadRefReturn", module.CorLibTypes.Object);
        var b4 = new CilBody { Instructions = { OpCodes.Ldc_I4_0.ToInstruction(), OpCodes.Ret.ToInstruction() } };
        Check(
            !CilBodyValidator.Validate(badRefRet, b4, null, out _),
            "CilBodyValidator rejects returning raw int32 0 instead of ldnull for object return"
        );

        // 4. Non-empty stack at void return and falling off end of method / exception region.
        var extraVoid = MakeMethod("ExtraOnVoidRet", module.CorLibTypes.Void);
        var b5 = new CilBody { Instructions = { OpCodes.Ldc_I4_1.ToInstruction(), OpCodes.Ret.ToInstruction() } };
        Check(!CilBodyValidator.Validate(extraVoid, b5, null, out _), "CilBodyValidator rejects leftover stack value on void return");

        var falloff = MakeMethod("Falloff", module.CorLibTypes.Void);
        var b6 = new CilBody { Instructions = { OpCodes.Nop.ToInstruction() } };
        Check(!CilBodyValidator.Validate(falloff, b6, null, out _), "CilBodyValidator rejects falling off the end of a method body");

        var fillMethod = MakeMethod("Fill", module.CorLibTypes.Void, new ByRefSig(module.CorLibTypes.Byte));
        foreach (var invalidOperand in new[] { -1, 0, 1, 2 })
        {
            var fillBody = new CilBody();
            fillBody.Instructions.Add(invalidOperand == 0 ? OpCodes.Ldnull.ToInstruction() : OpCodes.Ldarg_0.ToInstruction());
            fillBody.Instructions.Add(invalidOperand == 1 ? OpCodes.Ldc_I8.ToInstruction(1L) : OpCodes.Ldc_I4_1.ToInstruction());
            fillBody.Instructions.Add(invalidOperand == 2 ? OpCodes.Ldc_I8.ToInstruction(4L) : OpCodes.Ldc_I4_4.ToInstruction());
            fillBody.Instructions.Add(OpCodes.Unaligned.ToInstruction((byte)1));
            fillBody.Instructions.Add(OpCodes.Initblk.ToInstruction());
            fillBody.Instructions.Add(OpCodes.Ret.ToInstruction());
            Check(
                CilBodyValidator.Validate(fillMethod, fillBody, null, out _) == (invalidOperand < 0),
                "initblk validates its pointer, byte value and unsigned native count independently"
            );
        }

        var badEh = MakeMethod("BadTryFallthrough", module.CorLibTypes.Void);
        var tryNop = OpCodes.Nop.ToInstruction();
        var handlerPop = OpCodes.Pop.ToInstruction();
        var handlerRet = OpCodes.Ret.ToInstruction();
        var b7 = new CilBody
        {
            Instructions = { tryNop, handlerPop, handlerRet },
            ExceptionHandlers =
            {
                new ExceptionHandler(ExceptionHandlerType.Catch)
                {
                    TryStart = tryNop,
                    TryEnd = handlerPop,
                    HandlerStart = handlerPop,
                    HandlerEnd = null,
                    CatchType = module.CorLibTypes.Object.TypeDefOrRef,
                },
            },
        };
        Check(
            !CilBodyValidator.Validate(badEh, b7, null, out _),
            "CilBodyValidator rejects falling through an exception-region boundary without leave/throw"
        );

        // 5. MemberRef implements both IMethod and IField in dnlib: ldtoken/ldftn must inspect IsMethod/IsField.
        var rmhRef = new TypeRefUser(module, "System", "RuntimeMethodHandle", module.CorLibTypes.AssemblyRef);
        var rmhSig = new ValueTypeSig(rmhRef);
        var extMethodRef = new MemberRefUser(module, "GetTypeFromHandle", MethodSig.CreateStatic(module.CorLibTypes.Object, rmhSig), holder);
        var extFieldRef = new MemberRefUser(module, "SharedField", new FieldSig(module.CorLibTypes.Int32), holder);
        var takeMethodHandle = MakeMethod("TakeMethodHandle", module.CorLibTypes.Void, rmhSig);
        var validMemberRefToken = new CilBody
        {
            Instructions = { OpCodes.Ldtoken.ToInstruction(extMethodRef), OpCodes.Call.ToInstruction(takeMethodHandle), OpCodes.Ret.ToInstruction() },
        };
        var wrongFieldMemberRefToken = new CilBody
        {
            Instructions = { OpCodes.Ldtoken.ToInstruction(extFieldRef), OpCodes.Call.ToInstruction(takeMethodHandle), OpCodes.Ret.ToInstruction() },
        };
        var invalidFieldLdftn = new CilBody
        {
            Instructions = { OpCodes.Ldftn.ToInstruction(extFieldRef), OpCodes.Pop.ToInstruction(), OpCodes.Ret.ToInstruction() },
        };
        Check(
            CilBodyValidator.Validate(takeMethodHandle, validMemberRefToken, null, out _)
                && !CilBodyValidator.Validate(takeMethodHandle, wrongFieldMemberRefToken, null, out _)
                && !CilBodyValidator.Validate(takeMethodHandle, invalidFieldLdftn, null, out _),
            "CilBodyValidator distinguishes method MemberRefs from field MemberRefs in ldtoken and ldftn"
        );
    }

    private static void VerifyNumericAndControlFlowJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(spanFixture: true);
        var model = fixture.Model;
        var int32Info = model.TypesByFullName["System.Int32"];
        var int64Info = model.TypesByFullName["System.Int64"];
        var singleInfo = model.TypesByFullName["System.Single"];
        var boolInfo = model.TypesByFullName["System.Boolean"];
        var objInfo = model.TypesByFullName["System.Object"];
        var voidInfo = model.TypesByFullName["System.Void"];

        var coreAsmName = typeof(object).Assembly.GetName();
        var coreRef = new AssemblyRefUser(
            coreAsmName.Name,
            coreAsmName.Version,
            PublicKeyBase.CreatePublicKeyToken(coreAsmName.GetPublicKeyToken()),
            coreAsmName.CultureName ?? string.Empty
        );
        var module = new ModuleDefUser("JitExecModule.dll", Guid.NewGuid(), coreRef) { Kind = ModuleKind.Dll };
        var asm = new AssemblyDefUser("JitExecModule", new Version(1, 0, 0, 0));
        asm.Modules.Add(module);
        var execType = new TypeDefUser("Demo", "JitKernels", module.CorLibTypes.Object.TypeDefOrRef)
        {
            Attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
        };
        module.Types.Add(execType);

        var resolver = new RuntimeCorLibResolver(module);
        var emitter = new CilMethodEmitter();
        var dummyMethodContext = fixture.Methods["Widget.StandaloneClassInit"];

        void EmitKernel(
            string name,
            TypeInfo retTypeInfo,
            TypeSig retSig,
            (TypeInfo Info, TypeSig Sig)[] parameters,
            IrMethodBody ssaBody,
            ManagedValueType[] valueTypes,
            bool generic = false,
            ImmutableArray<ManagedLocalSlot> slots = default
        )
        {
            var mDef = new MethodDefUser(
                name,
                MethodSig.CreateStatic(retSig, parameters.Select(static p => p.Sig).ToArray()),
                MethodAttributes.Public | MethodAttributes.Static
            );
            if (generic)
            {
                mDef.MethodSig.CallingConvention |= dnlib.DotNet.CallingConvention.Generic;
                mDef.MethodSig.GenParamCount = 1;
                mDef.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
            }
            execType.Methods.Add(mDef);
            var managedParams = ImmutableArray.CreateBuilder<ManagedParameter>(parameters.Length);
            for (var i = 0; i < parameters.Length; i++)
                managedParams.Add(new(i, false, parameters[i].Info, ssaBody.Blocks[0].Parameters[i]));

            var recovered = new RecoveredMethodBody(
                dummyMethodContext,
                ssaBody,
                retTypeInfo,
                managedParams.MoveToImmutable(),
                slots.IsDefault ? [] : slots,
                [.. valueTypes]
            );
            var emitted = emitter.Emit(recovered, mDef, resolver);
            Check(
                emitted.Status == EmissionStatus.Emitted && emitted.Body is not null && emitted.Diagnostics.IsEmpty,
                $"CilMethodEmitter emits and validates JIT kernel '{name}'"
            );
            mDef.Body = emitted.Body;
        }

        var dummyTarget = new IrFunctionTarget(1, 0x1000, null, null, []);

        // Kernel 1: Loop + SSA block-parameter phi + IrSelect: sums 1..n and adds (n > 5 ? 100 : 10).
        {
            var vN = new IrValue(0, IrType.Int32);
            var vI = new IrValue(1, IrType.Int32);
            var vAcc = new IrValue(2, IrType.Int32);
            var vZero = new IrValue(3, IrType.Int32);
            var vOne = new IrValue(4, IrType.Int32);
            var vCond = new IrValue(5, IrType.Int32);
            var vNextAcc = new IrValue(6, IrType.Int32);
            var vNextI = new IrValue(7, IrType.Int32);
            var vFive = new IrValue(8, IrType.Int32);
            var vBonusCond = new IrValue(9, IrType.Int32);
            var vHundred = new IrValue(10, IrType.Int32);
            var vTen = new IrValue(11, IrType.Int32);
            var vBonus = new IrValue(12, IrType.Int32);
            var vFinal = new IrValue(13, IrType.Int32);

            var bEntry = new IrBlock(0, [vN], [new IrConstant(1, vZero, 0), new IrConstant(2, vOne, 1)], new IrBranch(3, new(1, [vOne, vZero])));
            var bHeader = new IrBlock(
                1,
                [vI, vAcc],
                [new IrNumeric(4, IrNumericOperation.LessOrEqualSigned, [vI, vN], vCond)],
                new IrConditionalBranch(5, vCond, new(2, []), new(3, []))
            );
            var bLatch = new IrBlock(
                2,
                [],
                [
                    new IrConstant(6, new IrValue(14, IrType.Int32), 1),
                    new IrNumeric(7, IrNumericOperation.Add, [vAcc, vI], vNextAcc),
                    new IrNumeric(8, IrNumericOperation.Add, [vI, new IrValue(14, IrType.Int32)], vNextI),
                ],
                new IrBranch(9, new(1, [vNextI, vNextAcc]))
            );
            var bExit = new IrBlock(
                3,
                [],
                [
                    new IrConstant(10, vFive, 5),
                    new IrNumeric(11, IrNumericOperation.GreaterSigned, [vN, vFive], vBonusCond),
                    new IrConstant(12, vHundred, 100),
                    new IrConstant(13, vTen, 10),
                    new IrSelect(14, vBonusCond, vHundred, vTen, vBonus),
                    new IrNumeric(15, IrNumericOperation.Add, [vAcc, vBonus], vFinal),
                ],
                new IrReturn(16, [vFinal])
            );
            var ssa = new IrMethodBody(dummyTarget, new([IrType.Int32], [IrType.Int32]), [], [bEntry, bHeader, bLatch, bExit], 15);
            var vts = Enumerable.Repeat(ManagedValueType.Scalar(int32Info), 15).ToArray();
            EmitKernel("LoopSumWithSelect", int32Info, module.CorLibTypes.Int32, [(int32Info, module.CorLibTypes.Int32)], ssa, vts);
        }

        {
            var limit = new IrValue(0, IrType.Int32);
            var one = new IrValue(1, IrType.Int32);
            var index = new IrValue(2, IrType.Int32);
            var sum = new IrValue(3, IrType.Int32);
            var condition = new IrValue(4, IrType.Int32);
            var added = new IrValue(5, IrType.Int32);
            var advanced = new IrValue(6, IrType.Int32);
            var spilled = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(0, [limit], [new IrConstant(1, one, 1)], new IrBranch(2, new(1, []))),
                    new(
                        1,
                        [],
                        [
                            new IrSlotLoad(3, 0, int32Info, index),
                            new IrSlotLoad(4, 1, int32Info, sum),
                            new IrNumeric(5, IrNumericOperation.LessSigned, [index, limit], condition),
                        ],
                        new IrConditionalBranch(6, condition, new(2, []), new(3, []))
                    ),
                    new(
                        2,
                        [],
                        [
                            new IrNumeric(7, IrNumericOperation.Add, [sum, index], added),
                            new IrSlotStore(8, 1, int32Info, added),
                            new IrNumeric(9, IrNumericOperation.Add, [index, one], advanced),
                            new IrSlotStore(10, 0, int32Info, advanced),
                        ],
                        new IrBranch(11, new(1, []))
                    ),
                    new(3, [], [], new IrReturn(12, [sum])),
                ],
                7
            );
            var promoted = StackFrameSegregator.PromoteScalarSlots(spilled);
            IrVerifier.Verify(promoted, IrVerificationMode.Ssa);
            var slotAddress = new IrValue(7, IrType.Int32);
            var addressed = spilled with
            {
                ValueCount = 8,
                Blocks = spilled.Blocks.SetItem(
                    0,
                    spilled.Blocks[0] with
                    {
                        Instructions =
                        [
                            .. spilled.Blocks[0].Instructions,
                            new IrSlotAddress(1, 0, int32Info, slotAddress),
                            new IrIndirectStore(1, slotAddress, int32Info, one),
                        ],
                    }
                ),
            };
            var retained = StackFrameSegregator.PromoteScalarSlots(addressed);
            IrVerifier.Verify(retained, IrVerificationMode.Ssa);
            Check(
                retained.Blocks.SelectMany(b => b.Instructions).OfType<IrSlotLoad>().Any(l => l.SlotIndex == 0)
                    && retained.Blocks.SelectMany(b => b.Instructions).OfType<IrIndirectStore>().Any(),
                "Addressed slots retain reads and aliased writes when independent scalar spills are promoted"
            );
            Check(
                !promoted.Blocks.SelectMany(b => b.Instructions).Any(i => i is IrSlotLoad or IrSlotStore),
                "Non-addressed spill slots become SSA loop parameters with explicit initial values"
            );
            EmitKernel(
                "PromotedSlotLoop",
                int32Info,
                module.CorLibTypes.Int32,
                [(int32Info, module.CorLibTypes.Int32)],
                promoted,
                Enumerable.Repeat(ManagedValueType.Scalar(int32Info), promoted.ValueCount).ToArray()
            );
        }

        // Kernel 2: 64-bit shifts, rotates, popcnt, clz and ctz (including zero inputs).
        {
            var pVal = new IrValue(0, IrType.Int64);
            var pShift = new IrValue(1, IrType.Int64);
            var vShl = new IrValue(2, IrType.Int64);
            var vRotl = new IrValue(3, IrType.Int64);
            var vRotr = new IrValue(4, IrType.Int64);
            var vPop = new IrValue(5, IrType.Int64);
            var vClz = new IrValue(6, IrType.Int64);
            var vCtz = new IrValue(7, IrType.Int64);
            var vSum1 = new IrValue(8, IrType.Int64);
            var vSum2 = new IrValue(9, IrType.Int64);
            var vOut = new IrValue(10, IrType.Int64);

            var block = new IrBlock(
                0,
                [pVal, pShift],
                [
                    new IrNumeric(1, IrNumericOperation.ShiftLeft, [pVal, pShift], vShl),
                    new IrNumeric(2, IrNumericOperation.RotateLeft, [vShl, pShift], vRotl),
                    new IrNumeric(3, IrNumericOperation.RotateRight, [vRotl, pShift], vRotr),
                    new IrNumeric(4, IrNumericOperation.PopulationCount, [pVal], vPop),
                    new IrNumeric(5, IrNumericOperation.CountLeadingZeros, [pVal], vClz),
                    new IrNumeric(6, IrNumericOperation.CountTrailingZeros, [pVal], vCtz),
                    new IrNumeric(7, IrNumericOperation.Add, [vRotr, vPop], vSum1),
                    new IrNumeric(8, IrNumericOperation.Add, [vSum1, vClz], vSum2),
                    new IrNumeric(9, IrNumericOperation.Add, [vSum2, vCtz], vOut),
                ],
                new IrReturn(10, [vOut])
            );
            var ssa = new IrMethodBody(dummyTarget, new([IrType.Int64, IrType.Int64], [IrType.Int64]), [], [block], 11);
            var vts = Enumerable.Repeat(ManagedValueType.Scalar(int64Info), 11).ToArray();
            EmitKernel(
                "BitOps64",
                int64Info,
                module.CorLibTypes.Int64,
                [(int64Info, module.CorLibTypes.Int64), (int64Info, module.CorLibTypes.Int64)],
                ssa,
                vts
            );
        }

        // Kernel 3: IEEE-754 float NaN comparisons, CopySign, Reinterpret NaN payload bits, and SaturatingTruncateSigned.
        {
            var pF = new IrValue(0, IrType.Float32);
            var vOneF = new IrValue(1, IrType.Float32);
            var vLe = new IrValue(2, IrType.Int32);
            var vGe = new IrValue(3, IrType.Int32);
            var vNegZero = new IrValue(4, IrType.Float32);
            var vCopied = new IrValue(5, IrType.Float32);
            var vBits = new IrValue(6, IrType.Int32);
            var vSat = new IrValue(7, IrType.Int32);
            var vTmp1 = new IrValue(8, IrType.Int32);
            var vTmp2 = new IrValue(9, IrType.Int32);
            var vOut = new IrValue(10, IrType.Int32);

            var block = new IrBlock(
                0,
                [pF],
                [
                    new IrConstant(1, vOneF, BitConverter.SingleToUInt32Bits(1.0f)),
                    new IrNumeric(2, IrNumericOperation.LessOrEqualFloat, [pF, vOneF], vLe),
                    new IrNumeric(3, IrNumericOperation.GreaterOrEqualFloat, [pF, vOneF], vGe),
                    new IrConstant(4, vNegZero, 0x80000000u),
                    new IrNumeric(5, IrNumericOperation.CopySign, [pF, vNegZero], vCopied),
                    new IrNumeric(6, IrNumericOperation.Reinterpret, [vCopied], vBits),
                    new IrNumeric(7, IrNumericOperation.SaturatingTruncateSigned, [pF], vSat),
                    new IrNumeric(8, IrNumericOperation.Add, [vLe, vGe], vTmp1),
                    new IrNumeric(9, IrNumericOperation.Add, [vTmp1, vSat], vTmp2),
                    new IrNumeric(10, IrNumericOperation.Xor, [vTmp2, vBits], vOut),
                ],
                new IrReturn(11, [vOut])
            );
            var ssa = new IrMethodBody(dummyTarget, new([IrType.Float32], [IrType.Int32]), [], [block], 11);
            var vts = new ManagedValueType[]
            {
                ManagedValueType.Scalar(singleInfo),
                ManagedValueType.Scalar(singleInfo),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(singleInfo),
                ManagedValueType.Scalar(singleInfo),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(int32Info),
            };
            EmitKernel("FloatSemantics", int32Info, module.CorLibTypes.Int32, [(singleInfo, module.CorLibTypes.Single)], ssa, vts);
        }

        // Kernel 4: Block-parameter join feeding IrThrow directly (sole use of %3 is IrThrow.Exception).
        {
            var pFlag = new IrValue(0, IrType.Int32);
            var pLeft = new IrValue(1, IrType.Int32);
            var pRight = new IrValue(2, IrType.Int32);
            var vJoined = new IrValue(3, IrType.Int32);

            var bEntry = new IrBlock(0, [pFlag, pLeft, pRight], [], new IrConditionalBranch(1, pFlag, new(1, []), new(2, [])));
            var bLeft = new IrBlock(1, [], [], new IrBranch(2, new(3, [pLeft])));
            var bRight = new IrBlock(2, [], [], new IrBranch(3, new(3, [pRight])));
            var bThrow = new IrBlock(3, [vJoined], [], new IrThrow(4, vJoined));

            var throwSsa = new IrMethodBody(dummyTarget, new([IrType.Int32, IrType.Int32, IrType.Int32], []), [], [bEntry, bLeft, bRight, bThrow], 4);
            var loweredThrow = SsaLowerer.Lower(throwSsa);
            IrVerifier.Verify(loweredThrow, IrVerificationMode.Lowered);
            var rebuiltThrow = SsaBuilder.Build(loweredThrow);
            IrVerifier.Verify(rebuiltThrow, IrVerificationMode.Ssa);

            var throwVts = new ManagedValueType[]
            {
                ManagedValueType.Scalar(boolInfo),
                ManagedValueType.ObjectReference(objInfo),
                ManagedValueType.ObjectReference(objInfo),
                ManagedValueType.ObjectReference(objInfo),
            };
            EmitKernel(
                "ThrowJoinedException",
                voidInfo,
                module.CorLibTypes.Void,
                [(boolInfo, module.CorLibTypes.Boolean), (objInfo, module.CorLibTypes.Object), (objInfo, module.CorLibTypes.Object)],
                throwSsa,
                throwVts
            );
        }

        var pointerInfo = model.TypesByFullName["System.IntPtr"];
        EmitKernel(
            "NativePointerLoad",
            int32Info,
            module.CorLibTypes.Int32,
            [(pointerInfo, module.CorLibTypes.IntPtr)],
            new(
                dummyTarget,
                new([IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [new(0, IrType.Int32)],
                        [
                            new IrConstant(1, new(1, IrType.Int32), 4),
                            new IrNumeric(2, IrNumericOperation.Add, [new(0, IrType.Int32), new(1, IrType.Int32)], new(2, IrType.Int32)),
                            new IrIndirectLoad(3, new(2, IrType.Int32), int32Info, new(3, IrType.Int32)),
                        ],
                        new IrReturn(4, [new(3, IrType.Int32)])
                    ),
                ],
                4
            ),
            [
                ManagedValueType.Scalar(pointerInfo),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(pointerInfo),
                ManagedValueType.Scalar(int32Info),
            ]
        );

        var sourceAddress = new IrValue(0, IrType.Int32);
        var wideResult = new IrValue(1, IrType.Int64);
        var wideLoadBody = new IrMethodBody(
            dummyTarget,
            new([IrType.Int32], [IrType.Int64]),
            [],
            [new(0, [sourceAddress], [new IrLoad(1, new(0, 0, 2, 4, false), sourceAddress, wideResult)], new IrReturn(2, [wideResult]))],
            2
        );
        var byRefInt = int32Info.MakeByRefType();
        var wideParameters = ImmutableArray.Create(new ManagedParameter(0, false, byRefInt, sourceAddress));
        var wideTypes = ManagedTypePropagation.Analyze(
            wideLoadBody,
            dummyMethodContext,
            fixture.Frontend,
            fixture.Recovery.Layout,
            managedParameters: wideParameters
        );
        for (var round = 0; round < 2; round++)
        {
            (wideLoadBody, _) = MemoryAndCallRecoverer.Recover(wideLoadBody, fixture.Frontend, fixture.Recovery.Layout, wideTypes);
            wideTypes = ManagedTypePropagation.Analyze(
                wideLoadBody,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: wideParameters
            );
        }
        EmitKernel(
            "UnsignedLoad32To64",
            int64Info,
            module.CorLibTypes.Int64,
            [(byRefInt, new ByRefSig(module.CorLibTypes.Int32))],
            wideLoadBody,
            [.. wideTypes]
        );

        var packedTag = new IrValue(1, IrType.Int32);
        var lowPointer = new IrValue(2, IrType.Int64);
        var highTag = new IrValue(3, IrType.Int64);
        var wordShift = new IrValue(4, IrType.Int64);
        var shiftedTag = new IrValue(5, IrType.Int64);
        var packedPointer = new IrValue(6, IrType.Int64);
        var unpackedPointer = new IrValue(7, IrType.Int32);
        var projectedResult = new IrValue(8, IrType.Int32);
        var packedArguments = ImmutableArray.Create(
            new ManagedParameter(0, false, byRefInt, sourceAddress),
            new ManagedParameter(1, false, int32Info, packedTag)
        );
        IrMethodBody PackedRead(ulong shiftAmount) =>
            new(
                dummyTarget,
                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [sourceAddress, packedTag],
                        [
                            new IrNumeric(1, IrNumericOperation.ExtendUnsigned, [sourceAddress], lowPointer),
                            new IrNumeric(2, IrNumericOperation.ExtendSigned, [packedTag], highTag),
                            new IrConstant(3, wordShift, shiftAmount),
                            new IrNumeric(4, IrNumericOperation.ShiftLeft, [highTag, wordShift], shiftedTag),
                            new IrNumeric(5, IrNumericOperation.Or, [shiftedTag, lowPointer], packedPointer),
                            new IrNumeric(6, IrNumericOperation.Wrap, [packedPointer], unpackedPointer),
                            new IrLoad(7, new(0, 0, 2, 4, true), unpackedPointer, projectedResult),
                        ],
                        new IrReturn(8, [projectedResult])
                    ),
                ],
                9
            );
        var packedRead = PackedRead(96);
        var packedTypes = ManagedTypePropagation.Analyze(
            packedRead,
            dummyMethodContext,
            fixture.Frontend,
            fixture.Recovery.Layout,
            managedParameters: packedArguments
        );
        var wrongShift = PackedRead(31);
        var wrongTypes = ManagedTypePropagation.Analyze(
            wrongShift,
            dummyMethodContext,
            fixture.Frontend,
            fixture.Recovery.Layout,
            managedParameters: packedArguments
        );
        var (notProjected, _) = MemoryAndCallRecoverer.Recover(wrongShift, fixture.Frontend, fixture.Recovery.Layout, wrongTypes);
        Check(
            notProjected.Blocks.SelectMany(b => b.Instructions).OfType<IrNumeric>().Any(n => n.Operation == IrNumericOperation.Wrap),
            "A high word shifted by 31 still contributes low bits and cannot be discarded"
        );
        for (var round = 0; round < 3; round++)
        {
            (packedRead, _) = MemoryAndCallRecoverer.Recover(packedRead, fixture.Frontend, fixture.Recovery.Layout, packedTypes);
            packedRead = RecoveryFinalizer.SimplifyGraph(packedRead);
            packedTypes = ManagedTypePropagation.Analyze(
                packedRead,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: packedArguments
            );
        }
        EmitKernel(
            "PackedPointerRead",
            int32Info,
            module.CorLibTypes.Int32,
            [(byRefInt, new ByRefSig(module.CorLibTypes.Int32)), (int32Info, module.CorLibTypes.Int32)],
            packedRead,
            [.. packedTypes]
        );

        foreach (
            var (name, offset, width, signed, resultType) in new[]
            {
                ("SignedByteProjection", 1U, 1, true, IrType.Int32),
                ("UnsignedShortProjection", 0U, 2, false, IrType.Int64),
            }
        )
        {
            var result = new IrValue(1, resultType);
            var native = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32], [resultType]),
                [],
                [new(0, [sourceAddress], [new IrLoad(1, new(0, offset, 0, width, signed), sourceAddress, result)], new IrReturn(2, [result]))],
                2
            );
            var types = ManagedTypePropagation.Analyze(
                native,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: wideParameters
            );
            var (projected, _) = MemoryAndCallRecoverer.Recover(native, fixture.Frontend, fixture.Recovery.Layout, types);
            types = ManagedTypePropagation.Analyze(
                projected,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: wideParameters
            );
            EmitKernel(
                name,
                resultType == IrType.Int64 ? int64Info : int32Info,
                resultType == IrType.Int64 ? module.CorLibTypes.Int64 : module.CorLibTypes.Int32,
                [(byRefInt, new ByRefSig(module.CorLibTypes.Int32))],
                projected,
                [.. types]
            );
        }

        var boolArrayInfo = boolInfo.MakeArrayType(1);
        var byteArray = new IrValue(0, IrType.Int32);
        var byteIndex = new IrValue(1, IrType.Int32);
        var byteValue = new IrValue(2, IrType.Int32);
        var bytePointer = new IrValue(3, IrType.Int32);
        var byteResult = new IrValue(4, IrType.Int32);
        var byteBody = new IrMethodBody(
            dummyTarget,
            new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [byteArray, byteIndex, byteValue],
                    [
                        new IrNumeric(1, IrNumericOperation.Add, [byteIndex, byteArray], bytePointer),
                        new IrStore(2, new(0, (uint)fixture.Recovery.Layout.ArrayHeaderSize, 0, 1, false), bytePointer, byteValue),
                        new IrLoad(3, new(0, (uint)fixture.Recovery.Layout.ArrayHeaderSize, 0, 1, false), bytePointer, byteResult),
                    ],
                    new IrReturn(4, [byteResult])
                ),
            ],
            5
        );
        var byteParameters = ImmutableArray.Create(
            new ManagedParameter(0, false, boolArrayInfo, byteArray),
            new ManagedParameter(1, false, int32Info, byteIndex),
            new ManagedParameter(2, false, boolInfo, byteValue)
        );
        var byteTypes = ManagedTypePropagation.Analyze(
            byteBody,
            dummyMethodContext,
            fixture.Frontend,
            fixture.Recovery.Layout,
            managedParameters: byteParameters
        );
        var (byteRecovered, _) = MemoryAndCallRecoverer.Recover(byteBody, fixture.Frontend, fixture.Recovery.Layout, byteTypes);
        byteRecovered = RecoveryFinalizer.SimplifyGraph(byteRecovered);
        byteTypes = ManagedTypePropagation.Analyze(
            byteRecovered,
            dummyMethodContext,
            fixture.Frontend,
            fixture.Recovery.Layout,
            managedParameters: byteParameters
        );
        EmitKernel(
            "UnitStrideArray",
            boolInfo,
            module.CorLibTypes.Boolean,
            [
                (boolArrayInfo, new SZArraySig(module.CorLibTypes.Boolean)),
                (int32Info, module.CorLibTypes.Int32),
                (boolInfo, module.CorLibTypes.Boolean),
            ],
            byteRecovered,
            [.. byteTypes]
        );

        var rawBytes = model.TypesByFullName["System.Byte"].MakeArrayType(1);
        foreach (
            var (name, width, signed, nativeType, managedType, signature, elementType, elementSig, scale, displacement) in new[]
            {
                (
                    "WideSigned16",
                    2,
                    true,
                    IrType.Int32,
                    int32Info,
                    (TypeSig)module.CorLibTypes.Int32,
                    rawBytes.ElementType,
                    (TypeSig)module.CorLibTypes.Byte,
                    1,
                    0
                ),
                (
                    "WideUnsigned32",
                    4,
                    false,
                    IrType.Int64,
                    int64Info,
                    (TypeSig)module.CorLibTypes.Int64,
                    rawBytes.ElementType,
                    (TypeSig)module.CorLibTypes.Byte,
                    1,
                    0
                ),
                (
                    "WideBackward32",
                    4,
                    false,
                    IrType.Int64,
                    int64Info,
                    (TypeSig)module.CorLibTypes.Int64,
                    rawBytes.ElementType,
                    (TypeSig)module.CorLibTypes.Byte,
                    1,
                    -3
                ),
                (
                    "WideFloat64",
                    8,
                    false,
                    IrType.Float64,
                    model.TypesByFullName["System.Double"],
                    (TypeSig)module.CorLibTypes.Double,
                    rawBytes.ElementType,
                    (TypeSig)module.CorLibTypes.Byte,
                    1,
                    0
                ),
                (
                    "WideInt32Pair",
                    8,
                    false,
                    IrType.Int64,
                    int64Info,
                    (TypeSig)module.CorLibTypes.Int64,
                    int32Info,
                    (TypeSig)module.CorLibTypes.Int32,
                    4,
                    0
                ),
                (
                    "WideSinglePair",
                    8,
                    false,
                    IrType.Int64,
                    int64Info,
                    (TypeSig)module.CorLibTypes.Int64,
                    singleInfo,
                    (TypeSig)module.CorLibTypes.Single,
                    4,
                    0
                ),
                (
                    "WideSignedShorts",
                    8,
                    false,
                    IrType.Int64,
                    int64Info,
                    (TypeSig)module.CorLibTypes.Int64,
                    model.TypesByFullName["System.Int16"],
                    (TypeSig)module.CorLibTypes.Int16,
                    2,
                    0
                ),
                (
                    "NarrowSignedByte",
                    1,
                    true,
                    IrType.Int32,
                    int32Info,
                    (TypeSig)module.CorLibTypes.Int32,
                    int32Info,
                    (TypeSig)module.CorLibTypes.Int32,
                    4,
                    1
                ),
                (
                    "NarrowUnsignedWord",
                    2,
                    false,
                    IrType.Int64,
                    int64Info,
                    (TypeSig)module.CorLibTypes.Int64,
                    int32Info,
                    (TypeSig)module.CorLibTypes.Int32,
                    4,
                    2
                ),
                (
                    "NarrowFloatBits",
                    2,
                    false,
                    IrType.Int32,
                    int32Info,
                    (TypeSig)module.CorLibTypes.Int32,
                    singleInfo,
                    (TypeSig)module.CorLibTypes.Single,
                    4,
                    2
                ),
            }
        )
        {
            var array = new IrValue(0, IrType.Int32);
            var index = new IrValue(1, IrType.Int32);
            var arrayType = elementType.MakeArrayType(1);
            var factor = new IrValue(4, IrType.Int32);
            var scaled = new IrValue(5, IrType.Int32);
            var pointer = new IrValue(2, IrType.Int32);
            var result = new IrValue(3, nativeType);
            var native = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32, IrType.Int32], [nativeType]),
                [],
                [
                    new(
                        0,
                        [array, index],
                        [
                            new IrConstant(1, factor, (ulong)scale),
                            new IrNumeric(1, IrNumericOperation.Multiply, [index, factor], scaled),
                            new IrNumeric(1, IrNumericOperation.Add, [array, scaled], pointer),
                            new IrLoad(2, new(0, (uint)(fixture.Recovery.Layout.ArrayHeaderSize + displacement), 0, width, signed), pointer, result),
                        ],
                        new IrReturn(3, [result])
                    ),
                ],
                6
            );
            var parameters = ImmutableArray.Create(
                new ManagedParameter(0, false, arrayType, array),
                new ManagedParameter(1, false, int32Info, index)
            );
            var types = ManagedTypePropagation.Analyze(
                native,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            var recovered = native;
            while (true)
            {
                var (nextBody, changed) = MemoryAndCallRecoverer.Recover(recovered, fixture.Frontend, fixture.Recovery.Layout, types);
                recovered = RecoveryFinalizer.SimplifyGraph(nextBody);
                types = ManagedTypePropagation.Analyze(
                    recovered,
                    dummyMethodContext,
                    fixture.Frontend,
                    fixture.Recovery.Layout,
                    managedParameters: parameters
                );
                if (!changed)
                    break;
            }
            if (name == "NarrowUnsignedWord")
            {
                var crossing = native with
                {
                    Blocks = native.Blocks.SetItem(
                        0,
                        native.Blocks[0] with
                        {
                            Instructions = native
                                .Blocks[0]
                                .Instructions.SetItem(
                                    3,
                                    new IrLoad(2, new(0, (uint)(fixture.Recovery.Layout.ArrayHeaderSize + 3), 0, width, signed), pointer, result)
                                ),
                        }
                    ),
                };
                var crossingTypes = ManagedTypePropagation.Analyze(
                    crossing,
                    dummyMethodContext,
                    fixture.Frontend,
                    fixture.Recovery.Layout,
                    managedParameters: parameters
                );
                var (unchanged, _) = MemoryAndCallRecoverer.Recover(crossing, fixture.Frontend, fixture.Recovery.Layout, crossingTypes);
                Check(
                    unchanged.Blocks.SelectMany(b => b.Instructions).OfType<IrLoad>().Any(),
                    "A narrowed load spanning two scalar array elements is not projected from just one element"
                );
            }
            EmitKernel(
                name,
                managedType,
                signature,
                [(arrayType, new SZArraySig(elementSig)), (int32Info, module.CorLibTypes.Int32)],
                recovered,
                [.. types]
            );
        }

        var genericElement = fixture.Methods["GenericUtil.Identity"].GetGenericArguments()[0];
        var genericByRef = genericElement.MakeByRefType();
        foreach (var unmanaged in new[] { false, true })
        foreach (var inBytes in new[] { false, true })
        {
            var nativeInt = model.TypesByFullName["System.IntPtr"];
            var offsetPointerInfo = unmanaged ? nativeInt : genericByRef;
            TypeSig pointerSig = unmanaged ? module.CorLibTypes.IntPtr : new ByRefSig(new GenericMVar(0));
            var pointerValueType = unmanaged ? ManagedValueType.Scalar(nativeInt) : ManagedValueType.ByRef(genericElement);
            var pointer = new IrValue(0, IrType.Int32);
            var offset = new IrValue(1, IrType.Int32);
            var shifted = new IrValue(2, IrType.Int32);
            var distance = new IrValue(3, IrType.Int32);
            var body = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [pointer, offset],
                        [
                            new IrPointerOffset(1, pointer, offset, genericElement, inBytes, false, shifted, unmanaged),
                            new IrNumeric(2, IrNumericOperation.Subtract, [shifted, pointer], distance),
                        ],
                        new IrReturn(3, [distance])
                    ),
                ],
                4
            );
            EmitKernel(
                (unmanaged ? "Unmanaged" : "Generic") + (inBytes ? "ByteDistance" : "ElementDistance"),
                nativeInt,
                module.CorLibTypes.IntPtr,
                [(offsetPointerInfo, pointerSig), (int32Info, module.CorLibTypes.Int32)],
                body,
                [pointerValueType, ManagedValueType.Scalar(int32Info), pointerValueType, ManagedValueType.Scalar(nativeInt)],
                generic: true
            );
        }

        {
            var element = model.TypesByFullName["System.Byte"];
            var pointer = new IrValue(0, IrType.Int32);
            var offset = new IrValue(1, IrType.Int32);
            var shifted = new IrValue(2, IrType.Int32);
            var equal = new IrValue(3, IrType.Int32);
            var body = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [pointer, offset],
                        [
                            new IrPointerOffset(1, pointer, offset, element, true, false, shifted),
                            new IrNumeric(2, IrNumericOperation.Equal, [pointer, shifted], equal),
                        ],
                        new IrReturn(3, [equal])
                    ),
                ],
                4
            );
            EmitKernel(
                "MixedPointerEquality",
                int32Info,
                module.CorLibTypes.Int32,
                [(element.MakePointerType(), new PtrSig(module.CorLibTypes.Byte)), (int32Info, module.CorLibTypes.Int32)],
                body,
                [
                    ManagedValueType.ByRef(element),
                    ManagedValueType.Scalar(int32Info),
                    ManagedValueType.ByRef(element),
                    ManagedValueType.Scalar(int32Info),
                ]
            );
        }

        foreach (
            var (name, valueType, managedType, valueSig, width, backwards) in new[]
            {
                ("StoreFloat32Bytes", IrType.Float32, singleInfo, module.CorLibTypes.Single, 4, false),
                ("StoreBackwardFloat32Bytes", IrType.Float32, singleInfo, module.CorLibTypes.Single, 4, true),
                ("StoreFloat64Bytes", IrType.Float64, model.TypesByFullName["System.Double"], module.CorLibTypes.Double, 8, false),
            }
        )
        {
            var array = new IrValue(0, IrType.Int32);
            var value = new IrValue(1, valueType);
            var index = new IrValue(2, IrType.Int32);
            var pointer = new IrValue(3, IrType.Int32);
            var native = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32, valueType, .. backwards ? new[] { IrType.Int32 } : []], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [array, value, .. backwards ? new[] { index } : []],
                        [
                            .. backwards ? new IrInstruction[] { new IrNumeric(1, IrNumericOperation.Add, [array, index], pointer) } : [],
                            new IrStore(
                                1,
                                new(0, (uint)(fixture.Recovery.Layout.ArrayHeaderSize + (backwards ? -3 : 1)), 0, width, false),
                                backwards ? pointer : array,
                                value
                            ),
                        ],
                        new IrReturn(2, [array])
                    ),
                ],
                backwards ? 4 : 2
            );
            var parameters = ImmutableArray.Create(
                new ManagedParameter(0, false, rawBytes, array),
                new ManagedParameter(1, false, managedType, value)
            );
            if (backwards)
                parameters = parameters.Add(new(2, false, int32Info, index));
            var types = ManagedTypePropagation.Analyze(
                native,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            var (recovered, _) = MemoryAndCallRecoverer.Recover(native, fixture.Frontend, fixture.Recovery.Layout, types);
            recovered = RecoveryFinalizer.SimplifyGraph(recovered);
            types = ManagedTypePropagation.Analyze(
                recovered,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            EmitKernel(
                name,
                rawBytes,
                new SZArraySig(module.CorLibTypes.Byte),
                [
                    (rawBytes, new SZArraySig(module.CorLibTypes.Byte)),
                    (managedType, valueSig),
                    .. backwards ? new (TypeInfo Info, TypeSig Sig)[] { (int32Info, module.CorLibTypes.Int32) } : [],
                ],
                recovered,
                [.. types]
            );
        }

        {
            var array = new IrValue(0, IrType.Int32);
            var bit = new IrValue(1, IrType.Int32);
            var three = new IrValue(2, IrType.Int32);
            var shifted = new IrValue(3, IrType.Int32);
            var mask = new IrValue(4, IrType.Int32);
            var offset = new IrValue(5, IrType.Int32);
            var pointer = new IrValue(6, IrType.Int32);
            var result = new IrValue(7, IrType.Int32);
            var arrayType = int32Info.MakeArrayType(1);
            var parameters = ImmutableArray.Create(new ManagedParameter(0, false, arrayType, array), new ManagedParameter(1, false, int32Info, bit));
            IrMethodBody Build(ulong maskBits) =>
                new(
                    dummyTarget,
                    new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                    [],
                    [
                        new(
                            0,
                            [array, bit],
                            [
                                new IrConstant(1, three, 3),
                                new IrNumeric(2, IrNumericOperation.ShiftRightUnsigned, [bit, three], shifted),
                                new IrConstant(3, mask, maskBits),
                                new IrNumeric(4, IrNumericOperation.And, [shifted, mask], offset),
                                new IrNumeric(5, IrNumericOperation.Add, [array, offset], pointer),
                                new IrLoad(6, new(0, (uint)fixture.Recovery.Layout.ArrayHeaderSize, 2, 4, false), pointer, result),
                            ],
                            new IrReturn(7, [result])
                        ),
                    ],
                    8
                );
            var native = Build(0x1FFFFFFC);
            var types = ManagedTypePropagation.Analyze(
                native,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            var normalized = MemoryAccessNormalizer.NormalizeAlignedArrayAddresses(native, fixture.Recovery.Layout, types);
            IrVerifier.Verify(normalized, IrVerificationMode.Ssa);
            var unaligned = Build(0x1FFFFFFE);
            Check(
                ReferenceEquals(unaligned, MemoryAccessNormalizer.NormalizeAlignedArrayAddresses(unaligned, fixture.Recovery.Layout, types)),
                "An index mask clearing only one bit cannot prove four-byte array alignment"
            );
            types = ManagedTypePropagation.Analyze(
                normalized,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            var (recovered, _) = MemoryAndCallRecoverer.Recover(normalized, fixture.Frontend, fixture.Recovery.Layout, types);
            recovered = RecoveryFinalizer.SimplifyGraph(recovered);
            types = ManagedTypePropagation.Analyze(
                recovered,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            EmitKernel(
                "MaskedWordIndex",
                int32Info,
                module.CorLibTypes.Int32,
                [(arrayType, new SZArraySig(module.CorLibTypes.Int32)), (int32Info, module.CorLibTypes.Int32)],
                recovered,
                [.. types]
            );
        }

        {
            var slots = Enumerable.Range(0, 4).Select(i => new ManagedLocalSlot(i, i * 4, 4, singleInfo, true)).ToImmutableArray();
            var pointer = new IrValue(0, IrType.Int32);
            var zero = new IrValue(1, IrType.Int64);
            var initial = Enumerable.Range(2, 4).Select(i => new IrValue(i, IrType.Float32)).ToArray();
            var loaded = Enumerable.Range(6, 4).Select(i => new IrValue(i, IrType.Float32)).ToArray();
            var sum1 = new IrValue(10, IrType.Float32);
            var sum2 = new IrValue(11, IrType.Float32);
            var sum3 = new IrValue(12, IrType.Float32);
            var instructions = new List<IrInstruction> { new IrSlotAddress(1, 0, singleInfo, pointer), new IrConstant(2, zero, 0) };
            for (var i = 0; i < 4; i++)
            {
                instructions.Add(new IrConstant(3, initial[i], BitConverter.SingleToUInt32Bits(i + 1)));
                instructions.Add(new IrSlotStore(4, i, singleInfo, initial[i]));
            }
            instructions.Add(new IrStore(5, new(0, 8, 2, 8, false), pointer, zero));
            for (var i = 0; i < 4; i++)
                instructions.Add(new IrSlotLoad(6, i, singleInfo, loaded[i]));
            instructions.AddRange([
                new IrNumeric(7, IrNumericOperation.Add, [loaded[0], loaded[1]], sum1),
                new IrNumeric(8, IrNumericOperation.Add, [loaded[2], loaded[3]], sum2),
                new IrNumeric(9, IrNumericOperation.Add, [sum1, sum2], sum3),
            ]);
            var native = new IrMethodBody(dummyTarget, new([], [IrType.Float32]), [], [new(0, [], [.. instructions], new IrReturn(10, [sum3]))], 13);
            var rebased = StackFrameSegregator.RebaseSlotAccesses(native, slots, fixture.Recovery.Layout);
            IrVerifier.Verify(rebased, IrVerificationMode.Ssa);
            Check(
                ReferenceEquals(
                    native,
                    StackFrameSegregator.RebaseSlotAccesses(
                        native,
                        slots.SetItem(2, slots[2] with { FrameId = 1 }).SetItem(3, slots[3] with { FrameId = 1 }),
                        fixture.Recovery.Layout
                    )
                )
                    && ReferenceEquals(
                        native,
                        StackFrameSegregator.RebaseSlotAccesses(native, slots.Add(new(4, 8, 4, singleInfo, true)), fixture.Recovery.Layout)
                    )
                    && ReferenceEquals(
                        native,
                        StackFrameSegregator.RebaseSlotAccesses(native, slots.SetItem(3, slots[3] with { FrameOffset = 16 }), fixture.Recovery.Layout)
                    ),
                "Cross-slot rebasing rejects independent native frames, overlapping lifetimes and gaps in storage coverage"
            );
            rebased = RecoveryFinalizer.SimplifyGraph(rebased);
            var types = ManagedTypePropagation.Analyze(rebased, dummyMethodContext, fixture.Frontend, fixture.Recovery.Layout);
            EmitKernel("RebasedSlotClear", singleInfo, module.CorLibTypes.Single, [], rebased, [.. types], slots: slots);
            var readValue = new IrValue(13, IrType.Float32);
            var readBody = native with
            {
                ValueCount = 14,
                Blocks =
                [
                    new(0, [], [.. instructions.Take(10), new IrLoad(5, new(0, 8, 2, 4, false), pointer, readValue)], new IrReturn(6, [readValue])),
                ],
            };
            readBody = StackFrameSegregator.RebaseSlotAccesses(readBody, slots, fixture.Recovery.Layout);
            types = ManagedTypePropagation.Analyze(readBody, dummyMethodContext, fixture.Frontend, fixture.Recovery.Layout);
            (readBody, _) = MemoryAndCallRecoverer.Recover(readBody, fixture.Frontend, fixture.Recovery.Layout, types);
            readBody = RecoveryFinalizer.SimplifyGraph(readBody);
            types = ManagedTypePropagation.Analyze(readBody, dummyMethodContext, fixture.Frontend, fixture.Recovery.Layout);
            EmitKernel("RebasedSlotRead", singleInfo, module.CorLibTypes.Single, [], readBody, [.. types], slots: slots);
        }

        {
            var pair = fixture.Model.TypesByFullName["Demo.InnerPair"];
            var pairDefinition = new TypeDefUser("Demo", "PartialPair", module.Import(typeof(ValueType)))
            {
                Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
            };
            foreach (var field in pair.DeclaredFields)
                pairDefinition.Fields.Add(new FieldDefUser(field.Name, new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Public));
            module.Types.Add(pairDefinition);
            resolver.Definitions.Add(pair, pairDefinition);
            var slot = new IrValue(0, IrType.Int32);
            var first = new IrValue(1, IrType.Int32);
            var second = new IrValue(2, IrType.Int32);
            var bits = new IrValue(3, IrType.Int32);
            var readFirst = new IrValue(4, IrType.Int32);
            var readSecond = new IrValue(5, IrType.Int32);
            var low = new IrValue(6, IrType.Int64);
            var high = new IrValue(7, IrType.Int64);
            var shift = new IrValue(8, IrType.Int64);
            var shifted = new IrValue(9, IrType.Int64);
            var result = new IrValue(10, IrType.Int64);
            var native = new IrMethodBody(
                dummyTarget,
                new([], [IrType.Int64]),
                [],
                [
                    new(
                        0,
                        [],
                        [
                            new IrSlotAddress(1, 0, pair, slot),
                            new IrConstant(2, first, 0x11223344),
                            new IrConstant(3, second, 0x55667788),
                            new IrFieldStore(4, slot, [pair.DeclaredFields[0]], first),
                            new IrFieldStore(5, slot, [pair.DeclaredFields[1]], second),
                            new IrConstant(6, bits, 0xA1B2C3D4),
                            new IrStore(7, new(0, 3, 0, 4, false), slot, bits),
                            new IrFieldLoad(8, slot, [pair.DeclaredFields[0]], readFirst),
                            new IrFieldLoad(9, slot, [pair.DeclaredFields[1]], readSecond),
                            new IrNumeric(10, IrNumericOperation.ExtendUnsigned, [readFirst], low),
                            new IrNumeric(11, IrNumericOperation.ExtendUnsigned, [readSecond], high),
                            new IrConstant(12, shift, 32),
                            new IrNumeric(13, IrNumericOperation.ShiftLeft, [high, shift], shifted),
                            new IrNumeric(14, IrNumericOperation.Or, [low, shifted], result),
                        ],
                        new IrReturn(15, [result])
                    ),
                ],
                11
            );
            var recovered = native;
            ImmutableArray<ManagedValueType> types;
            while (true)
            {
                types = ManagedTypePropagation.Analyze(recovered, dummyMethodContext, fixture.Frontend, fixture.Recovery.Layout);
                var (rewritten, changed) = MemoryAndCallRecoverer.Recover(recovered, fixture.Frontend, fixture.Recovery.Layout, types);
                if (!changed)
                    break;
                recovered = RecoveryFinalizer.SimplifyGraph(rewritten);
            }
            EmitKernel("PartialScalarBoundary", int64Info, module.CorLibTypes.Int64, [], recovered, [.. types], slots: [new(0, -1, 8, pair, true)]);
        }

        using var boolPaddingFixture = ManagedRecoveryTests.BuildFixture(boolPaddingFixture: true);
        {
            var padded = boolPaddingFixture.Model.TypesByFullName["Demo.PaddedRecord"];
            var definition = new TypeDefUser("Demo", "PaddedBooleanRecord", module.Import(typeof(ValueType)))
            {
                Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
            };
            module.Types.Add(definition);
            definition.Fields.Add(new FieldDefUser("Flag", new FieldSig(module.CorLibTypes.Boolean), dnlib.DotNet.FieldAttributes.Public));
            definition.Fields.Add(new FieldDefUser("Value", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Public));
            resolver.Definitions.Add(padded, definition);
            var integer = boolPaddingFixture.Model.TypesByFullName["System.Int32"];
            foreach (var narrow in new[] { false, true })
            {
                var (body, types) = ManagedRecoveryTests.RecoverPaddedStoreFixture(boolPaddingFixture, narrow);
                EmitKernel(
                    narrow ? "PaddedBooleanFlag" : "PaddedBooleanWord",
                    padded,
                    new ValueTypeSig(definition),
                    [(integer, module.CorLibTypes.Int32), (integer, module.CorLibTypes.Int32)],
                    body,
                    [.. types],
                    slots: [new(0, 0, 8, padded, true)]
                );
            }
        }

        using var pinnableFixture = ManagedRecoveryTests.BuildFixture(pinnableSpanFixture: true);
        {
            var element = pinnableFixture.Model.TypesByFullName["System.Int32"];
            var nativePointer = pinnableFixture.Model.TypesByFullName["System.IntPtr"];
            var span = pinnableFixture.Model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(element);
            var backing = span.DeclaredFields.Single(f => f.Name == "_pinnable");
            var byteOffset = span.DeclaredFields.Single(f => f.Name == "_byteOffset");
            var backingDefinition = new TypeDefUser("Demo", "Pinnable", module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes = TypeAttributes.Public,
            };
            var spanDefinition = new TypeDefUser("Demo", "PinnableSpan", module.Import(typeof(ValueType)))
            {
                Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
            };
            module.Types.Add(backingDefinition);
            module.Types.Add(spanDefinition);
            resolver.Definitions.Add(backing.FieldType, backingDefinition);
            resolver.Definitions.Add(span, spanDefinition);
            spanDefinition.Fields.Add(
                new FieldDefUser("_pinnable", new FieldSig(new ClassSig(backingDefinition)), dnlib.DotNet.FieldAttributes.Public)
            );
            spanDefinition.Fields.Add(new FieldDefUser("_byteOffset", new FieldSig(module.CorLibTypes.IntPtr), dnlib.DotNet.FieldAttributes.Public));
            spanDefinition.Fields.Add(new FieldDefUser("_length", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Public));
            var (clearedGeneric, clearedGenericTypes) = ManagedRecoveryTests.RecoverGenericFieldClear(pinnableFixture);
            EmitKernel(
                "ClearGenericFields",
                span,
                resolver.ResolveTypeSig(span),
                [(span.MakeByRefType(), new ByRefSig(resolver.ResolveTypeSig(span)))],
                clearedGeneric,
                [.. clearedGenericTypes]
            );

            foreach (var returnBacking in new[] { false, true })
            {
                var array = new IrValue(0, IrType.Int32);
                var offset = new IrValue(1, IrType.Int32);
                var slot = new IrValue(2, IrType.Int32);
                var low = new IrValue(3, IrType.Int64);
                var high = new IrValue(4, IrType.Int64);
                var shift = new IrValue(5, IrType.Int64);
                var shifted = new IrValue(6, IrType.Int64);
                var packed = new IrValue(7, IrType.Int64);
                var result = new IrValue(8, IrType.Int32);
                var body = new IrMethodBody(
                    dummyTarget,
                    new([IrType.Int32, IrType.Int32], [IrType.Int32]),
                    [],
                    [
                        new(
                            0,
                            [array, offset],
                            [
                                new IrSlotAddress(1, 0, span, slot),
                                new IrNumeric(2, IrNumericOperation.ExtendUnsigned, [array], low),
                                new IrNumeric(3, IrNumericOperation.ExtendUnsigned, [offset], high),
                                new IrConstant(4, shift, 32),
                                new IrNumeric(5, IrNumericOperation.ShiftLeft, [high, shift], shifted),
                                new IrNumeric(6, IrNumericOperation.Or, [low, shifted], packed),
                                new IrStore(7, new(0, 0, 2, 8, false), slot, packed),
                                new IrFieldLoad(8, slot, [returnBacking ? backing : byteOffset], result),
                            ],
                            new IrReturn(9, [result])
                        ),
                    ],
                    9
                );
                var parameters = ImmutableArray.Create(
                    new ManagedParameter(0, false, element.MakeArrayType(1), array),
                    new ManagedParameter(1, false, nativePointer, offset)
                );
                var context = pinnableFixture.Methods["Widget.StandaloneClassInit"];
                var types = ManagedTypePropagation.Analyze(
                    body,
                    context,
                    pinnableFixture.Frontend,
                    pinnableFixture.Recovery.Layout,
                    managedParameters: parameters
                );
                (body, _) = MemoryAndCallRecoverer.Recover(body, pinnableFixture.Frontend, pinnableFixture.Recovery.Layout, types, context);
                body = RecoveryFinalizer.SimplifyGraph(body);
                types = ManagedTypePropagation.Analyze(
                    body,
                    context,
                    pinnableFixture.Frontend,
                    pinnableFixture.Recovery.Layout,
                    managedParameters: parameters
                );
                EmitKernel(
                    returnBacking ? "PackedSpanBacking" : "PackedSpanOffset",
                    returnBacking ? objInfo : nativePointer,
                    returnBacking ? module.CorLibTypes.Object : module.CorLibTypes.IntPtr,
                    [(element.MakeArrayType(1), new SZArraySig(module.CorLibTypes.Int32)), (nativePointer, module.CorLibTypes.IntPtr)],
                    body,
                    [.. types],
                    slots: [new(0, -1, 12, span, true)]
                );
            }
        }

        {
            var element = fixture.Methods["GenericUtil.Identity"].GetGenericArguments()[0];
            var arrayType = element.MakeArrayType(1);
            var array = new IrValue(0, IrType.Int32);
            var index = new IrValue(1, IrType.Int32);
            var value = new IrValue(2, IrType.Int32);
            var klass = new IrValue(3, IrType.Int32);
            var stride = new IrValue(4, IrType.Int32);
            var scaled = new IrValue(5, IrType.Int32);
            var data = new IrValue(6, IrType.Int32);
            var header = new IrValue(7, IrType.Int32);
            var address = new IrValue(8, IrType.Int32);
            var result = new IrValue(9, IrType.Int32);
            var body = new IrMethodBody(
                dummyTarget,
                new([IrType.Int32, IrType.Int32, IrType.Int32], [IrType.Int32]),
                [],
                [
                    new(
                        0,
                        [array, index, value],
                        [
                            new IrLoad(1, new(0, 0, 2, 4, false), array, klass),
                            new IrLoad(2, new(0, (uint)fixture.Recovery.Layout.HelperHints.ClassElementSizeOffset, 2, 4, false), klass, stride),
                            new IrNumeric(3, IrNumericOperation.Multiply, [index, stride], scaled),
                            new IrNumeric(4, IrNumericOperation.Add, [array, scaled], data),
                            new IrConstant(5, header, (ulong)fixture.Recovery.Layout.ArrayHeaderSize),
                            new IrNumeric(6, IrNumericOperation.Add, [data, header], address),
                            new IrIndirectStore(7, address, element, value),
                            new IrIndirectLoad(8, address, element, result),
                        ],
                        new IrReturn(9, [result])
                    ),
                ],
                10
            );
            var parameters = ImmutableArray.Create(
                new ManagedParameter(0, false, arrayType, array),
                new ManagedParameter(1, false, int32Info, index),
                new ManagedParameter(2, false, element, value)
            );
            var types = ManagedTypePropagation.Analyze(
                body,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            body = MemoryAccessNormalizer.NormalizeAlignedArrayAddresses(body, fixture.Recovery.Layout, types);
            body = RecoveryFinalizer.SweepDeadRuntimePointerLoads(
                body,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                null,
                out _,
                parameters
            );
            types = ManagedTypePropagation.Analyze(
                body,
                dummyMethodContext,
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );
            var generic = new GenericMVar(0);
            EmitKernel(
                "RuntimeStrideGeneric",
                element,
                generic,
                [(arrayType, new SZArraySig(generic)), (int32Info, module.CorLibTypes.Int32), (element, generic)],
                body,
                [.. types],
                generic: true
            );
        }

        using var primitiveFixture = ManagedRecoveryTests.BuildFixture(runtimeTypeFixture: true);
        foreach (
            var (name, method, sourceFixture) in new[]
            {
                ("InvokerInt", fixture.GenericIdentityInt, fixture),
                ("InvokerObject", fixture.GenericIdentityObject, fixture),
                ("InvokerPair", fixture.Methods["Widget.MakePair"], fixture),
                ("InvokerPrimitiveField", primitiveFixture.GenericIdentityInt, primitiveFixture),
            }
        )
        {
            var returnType = ((MethodInfo)method).ReturnType;
            var returnSignature = resolver.ResolveTypeSig(returnType);
            var parameters = method.DeclaredParameters.Select(p => (Info: p.ParameterType, Sig: resolver.ResolveTypeSig(p.ParameterType))).ToArray();
            var helper = new MethodDefUser(
                name + "Target",
                MethodSig.CreateStatic(returnSignature, parameters.Select(p => p.Sig).ToArray()),
                MethodAttributes.Public | MethodAttributes.Static
            )
            {
                Body = new CilBody { InitLocals = true },
            };
            execType.Methods.Add(helper);
            if (method == fixture.Methods["Widget.MakePair"])
            {
                var local = new Local(returnSignature);
                helper.Body.Variables.Add(local);
                for (var field = 0; field < 2; field++)
                {
                    helper.Body.Instructions.Add(OpCodes.Ldloca.ToInstruction(local));
                    helper.Body.Instructions.Add(OpCodes.Ldarg.ToInstruction(helper.Parameters[field]));
                    helper.Body.Instructions.Add(OpCodes.Stfld.ToInstruction(resolver.ResolveField(returnType.DeclaredFields[field])));
                }
                helper.Body.Instructions.Add(OpCodes.Ldloc.ToInstruction(local));
            }
            else
                helper.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
            helper.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            resolver.Methods.Add(method, helper);
            var recovered = ManagedRecoveryTests.RecoverInvokerFixture(sourceFixture, method);
            Check(recovered.Status == RecoveryStatus.Complete, $"Invoker kernel '{name}' recovers through the normal method pipeline");
            EmitKernel(
                name,
                returnType,
                returnSignature,
                parameters,
                recovered.Body.Body,
                [.. recovered.Body.ValueTypes],
                slots: recovered.Body.LocalSlots
            );
            var acrossBranches = ManagedRecoveryTests.RecoverInvokerFixture(sourceFixture, method, splitVector: true);
            Check(acrossBranches.Status == RecoveryStatus.Complete, $"Cross-block invoker kernel '{name}' recovers before emission");
            EmitKernel(
                name + "CrossBlock",
                returnType,
                returnSignature,
                parameters,
                acrossBranches.Body.Body,
                [.. acrossBranches.Body.ValueTypes],
                slots: acrossBranches.Body.LocalSlots
            );
        }

        foreach (var observe in new[] { false, true })
        {
            var recovered = ManagedRecoveryTests.RecoverReturnBufferFixture(fixture, observe);
            Check(recovered.Status == RecoveryStatus.Complete, "Return-buffer reuse recovers before emission");
            EmitKernel(
                observe ? "ObservedReturnBufferReuse" : "ReturnBufferReuse",
                int32Info,
                module.CorLibTypes.Int32,
                [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
                recovered.Body.Body,
                [.. recovered.Body.ValueTypes],
                slots: recovered.Body.LocalSlots
            );
        }

        foreach (var pointer in new[] { false, true })
        {
            var (body, types) = ManagedRecoveryTests.RecoverBooleanSelection(fixture, pointer);
            EmitKernel(
                pointer ? "PointerTruthSelection" : "ObjectTruthSelection",
                int32Info,
                module.CorLibTypes.Int32,
                [
                    (int32Info, module.CorLibTypes.Int32),
                    pointer ? (voidInfo.MakePointerType(), module.CorLibTypes.IntPtr) : (objInfo, module.CorLibTypes.Object),
                    (int32Info, module.CorLibTypes.Int32),
                ],
                body,
                [.. types]
            );
        }
        var (slotJoin, slotJoinTypes) = ManagedRecoveryTests.RecoverSlotAddressJoin(fixture);
        EmitKernel(
            "SlotAddressJoin",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info, module.CorLibTypes.Int32)],
            slotJoin,
            [.. slotJoinTypes],
            slots: [new(0, 0, 4, int32Info, true), new(1, 4, 4, int32Info, true)]
        );

        using var fixedBufferFixture = ManagedRecoveryTests.BuildFixture(fixedBufferFixture: true);
        var fixedInner = fixedBufferFixture.Model.TypesByFullName["Demo.InnerPair"];
        var fixedOuter = fixedBufferFixture.Model.TypesByFullName["Demo.OuterBox"];
        var fixedInnerDefinition = new TypeDefUser("Demo", "FixedInner", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
            ClassLayout = new ClassLayoutUser(0, 8),
        };
        fixedInnerDefinition.Fields.Add(new FieldDefUser("X", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Public));
        module.Types.Add(fixedInnerDefinition);
        resolver.Definitions.Add(fixedInner, fixedInnerDefinition);
        var fixedOuterDefinition = new TypeDefUser("Demo", "FixedOuter", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
        };
        fixedOuterDefinition.Fields.Add(
            new FieldDefUser("Pair", new FieldSig(resolver.ResolveTypeSig(fixedInner)), dnlib.DotNet.FieldAttributes.Public)
        );
        fixedOuterDefinition.Fields.Add(new FieldDefUser("Tag", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Public));
        module.Types.Add(fixedOuterDefinition);
        resolver.Definitions.Add(fixedOuter, fixedOuterDefinition);
        foreach (var clear in new[] { false, true })
        {
            var (body, types) = ManagedRecoveryTests.RecoverFixedBuffer(fixedBufferFixture, clear);
            EmitKernel(
                clear ? "ClearFixedSecond" : "WriteFixedElement",
                fixedOuter,
                resolver.ResolveTypeSig(fixedOuter),
                [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
                body,
                [.. types],
                slots: [new(0, 0, 12, fixedOuter, true)]
            );
        }

        var outerCopyType = fixture.Model.TypesByFullName["Demo.OuterBox"];
        var innerCopyType = fixture.Model.TypesByFullName["Demo.InnerPair"];
        var outerCopyDefinition = new TypeDefUser("Demo", "CopyOuter", module.Import(typeof(ValueType)))
        {
            Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
        };
        outerCopyDefinition.Fields.Add(
            new FieldDefUser("Pair", new FieldSig(resolver.ResolveTypeSig(innerCopyType)), dnlib.DotNet.FieldAttributes.Public)
        );
        outerCopyDefinition.Fields.Add(new FieldDefUser("Tag", new FieldSig(module.CorLibTypes.Int32), dnlib.DotNet.FieldAttributes.Public));
        module.Types.Add(outerCopyDefinition);
        resolver.Definitions.Add(outerCopyType, outerCopyDefinition);
        foreach (var sourceIsOuter in new[] { false, true })
        {
            var (body, types) = ManagedRecoveryTests.RecoverNestedCopy(fixture, sourceIsOuter);
            var destinationType = sourceIsOuter ? innerCopyType : outerCopyType;
            var sourceType = sourceIsOuter ? outerCopyType : innerCopyType;
            EmitKernel(
                sourceIsOuter ? "CopyFromNested" : "CopyIntoNested",
                destinationType,
                resolver.ResolveTypeSig(destinationType),
                [
                    (destinationType.MakeByRefType(), new ByRefSig(resolver.ResolveTypeSig(destinationType))),
                    (sourceType.MakeByRefType(), new ByRefSig(resolver.ResolveTypeSig(sourceType))),
                ],
                body,
                [.. types]
            );
        }
        var (prefixCopy, prefixCopyTypes) = ManagedRecoveryTests.RecoverNestedCopy(fixture, false, prefixOnly: true);
        var outerReference = new ByRefSig(resolver.ResolveTypeSig(outerCopyType));
        EmitKernel(
            "CopyStructPrefix",
            outerCopyType,
            resolver.ResolveTypeSig(outerCopyType),
            [(outerCopyType.MakeByRefType(), outerReference), (outerCopyType.MakeByRefType(), outerReference)],
            prefixCopy,
            [.. prefixCopyTypes]
        );
        foreach (var nested in new[] { false, true })
        {
            var (body, types) = ManagedRecoveryTests.RecoverZeroFields(fixture, nested);
            EmitKernel(
                nested ? "ClearFromNestedField" : "ClearStructPrefix",
                outerCopyType,
                resolver.ResolveTypeSig(outerCopyType),
                [(outerCopyType.MakeByRefType(), outerReference)],
                body,
                [.. types]
            );
        }
        var staticOwner = fixture.Model.TypesByFullName["Demo.Widget"];
        var staticDefinition = new TypeDefUser("Demo", "CopyStatics", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        staticDefinition.Fields.Add(
            new FieldDefUser(
                "SharedTotal",
                new FieldSig(module.CorLibTypes.Int32),
                dnlib.DotNet.FieldAttributes.Public | dnlib.DotNet.FieldAttributes.Static
            )
        );
        module.Types.Add(staticDefinition);
        resolver.Definitions.Add(staticOwner, staticDefinition);
        var (staticCopy, staticCopyTypes) = ManagedRecoveryTests.RecoverStaticCopy(fixture);
        EmitKernel(
            "CopyStaticField",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info.MakeByRefType(), new ByRefSig(module.CorLibTypes.Int32))],
            staticCopy,
            [.. staticCopyTypes]
        );

        foreach (var elementName in new[] { "System.Byte", "System.Int32", "System.Single" })
        foreach (var native in new[] { false, true })
        {
            var element = fixture.Model.TypesByFullName[elementName];
            var array = element.MakeArrayType(1);
            var arraySig = resolver.ResolveTypeSig(array);
            var (body, types) = ManagedRecoveryTests.RecoverArrayFill(fixture, element, nativeCall: native, displacedAddress: true);
            EmitKernel(
                "DisplacedFill" + element.Name + (native ? "Native" : "Bulk"),
                array,
                arraySig,
                [
                    (array, arraySig),
                    (int32Info, module.CorLibTypes.Int32),
                    (int32Info, module.CorLibTypes.Int32),
                    (int32Info, module.CorLibTypes.Int32),
                ],
                body,
                [.. types]
            );
        }
        var (voidLoop, voidLoopTypes) = ManagedRecoveryTests.RecoverVoidPointerLoop(fixture);
        EmitKernel(
            "VoidPointerLoop",
            voidInfo,
            module.CorLibTypes.Void,
            [(voidInfo.MakePointerType(), module.CorLibTypes.IntPtr), (int32Info, module.CorLibTypes.Int32)],
            voidLoop,
            [.. voidLoopTypes]
        );

        using var moveFixture = ManagedRecoveryTests.BuildFixture(memoryMoveFixture: true);
        resolver.Definitions.Add(
            moveFixture.Model.TypesByFullName["Demo.InnerPair"],
            resolver.Definitions[fixture.Model.TypesByFullName["Demo.InnerPair"]]
        );
        resolver.Methods.Add(moveFixture.Methods["Widget.MakePair"], resolver.Methods[fixture.Methods["Widget.MakePair"]]);
        var stackMove = ManagedRecoveryTests.RecoverStackMemmove(moveFixture);
        Check(stackMove.Status == RecoveryStatus.Complete, "A native memmove recovers both typed shadow-stack locals before emission");
        EmitKernel(
            "StackMemmove",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
            stackMove.Body.Body,
            [.. stackMove.Body.ValueTypes],
            slots: stackMove.Body.LocalSlots
        );
        foreach (var elementName in new[] { "System.Byte", "System.Int16", "System.Int32", "System.Int64" })
        {
            var element = fixture.Model.TypesByFullName[elementName];
            var array = element.MakeArrayType(1);
            var (body, types) = ManagedRecoveryTests.RecoverArrayStride(fixture, element);
            EmitKernel("Stride" + element.Name, int32Info, module.CorLibTypes.Int32, [(array, resolver.ResolveTypeSig(array))], body, [.. types]);
        }

        var nestedFrame = ManagedRecoveryTests.RecoverNestedNativeFrame(fixture);
        using var preparedClassFixture = ManagedRecoveryTests.BuildFixture(classInitPattern: 5);
        resolver.Definitions.Add(preparedClassFixture.Model.TypesByFullName["Demo.Widget"], staticDefinition);
        var preparedClass = ManagedRecoveryTests.RecoverPreparedClassPointer(preparedClassFixture);
        Check(preparedClass.Status == RecoveryStatus.Complete, "A prepared native class argument restores its complete managed operation");
        EmitKernel(
            "PreparedClassPointer",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
            preparedClass.Body.Body,
            [.. preparedClass.Body.ValueTypes],
            slots: preparedClass.Body.LocalSlots
        );
        using var flagQueryFixture = ManagedRecoveryTests.BuildFixture(classInitPattern: 1);
        var flagQuery = ManagedRecoveryTests.RecoverFlagCheckingMutation(flagQueryFixture);
        Check(
            flagQuery.Status == RecoveryStatus.Complete,
            "A native method containing another class's initialization check recovers its actual body"
        );
        EmitKernel(
            "FlagCheckingMutation",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
            flagQuery.Body.Body,
            [.. flagQuery.Body.ValueTypes],
            slots: flagQuery.Body.LocalSlots
        );
        var repeatedFrames = ManagedRecoveryTests.RecoverRepeatedNativeFrames(fixture);
        Check(
            repeatedFrames.Status == RecoveryStatus.Complete,
            "Repeated native frames fit the existing budget after their actual inserted operations are recovered"
        );
        EmitKernel(
            "RepeatedNativeFrames",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
            repeatedFrames.Body.Body,
            [.. repeatedFrames.Body.ValueTypes],
            slots: repeatedFrames.Body.LocalSlots
        );
        Check(nestedFrame.Status == RecoveryStatus.Complete, "Nested native frames recover before CLR execution");
        EmitKernel(
            "NestedNativeFrame",
            int32Info,
            module.CorLibTypes.Int32,
            [(int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
            nestedFrame.Body.Body,
            [.. nestedFrame.Body.ValueTypes],
            slots: nestedFrame.Body.LocalSlots
        );

        foreach (var elementName in new[] { "System.Byte", "System.Int32", "System.Single" })
        foreach (var native in new[] { false, true })
        {
            var element = fixture.Model.TypesByFullName[elementName];
            var array = element.MakeArrayType(1);
            var arraySig = resolver.ResolveTypeSig(array);
            var (body, types) = ManagedRecoveryTests.RecoverArrayFill(fixture, element, nativeCall: native);
            EmitKernel(
                "Fill" + element.Name + (native ? "Native" : "Bulk"),
                array,
                arraySig,
                [
                    (array, arraySig),
                    (int32Info, module.CorLibTypes.Int32),
                    (int32Info, module.CorLibTypes.Int32),
                    (int32Info, module.CorLibTypes.Int32),
                ],
                body,
                [.. types]
            );
        }
        foreach (var elementName in new[] { "System.Byte", "System.Int32", "System.Single" })
        foreach (var native in new[] { false, true })
        {
            var element = fixture.Model.TypesByFullName[elementName];
            var array = element.MakeArrayType(1);
            var arraySig = resolver.ResolveTypeSig(array);
            var (body, types) = ManagedRecoveryTests.RecoverArrayCopy(fixture, element, nativeCall: native);
            EmitKernel(
                "Copy" + element.Name + (native ? "Native" : "Bulk"),
                array,
                arraySig,
                [
                    (array, arraySig),
                    (array, arraySig),
                    (int32Info, module.CorLibTypes.Int32),
                    (int32Info, module.CorLibTypes.Int32),
                    (int32Info, module.CorLibTypes.Int32),
                ],
                body,
                [.. types]
            );
        }
        var (wideZero, wideZeroTypes) = ManagedRecoveryTests.RecoverArrayFill(
            primitiveFixture,
            primitiveFixture.Model.TypesByFullName["System.Int32"],
            wideZeroStore: true
        );
        var intArray = int32Info.MakeArrayType(1);
        var intArraySig = resolver.ResolveTypeSig(intArray);
        EmitKernel(
            "WideZeroPrimitive",
            intArray,
            intArraySig,
            [
                (intArray, intArraySig),
                (int32Info, module.CorLibTypes.Int32),
                (int32Info, module.CorLibTypes.Int32),
                (int32Info, module.CorLibTypes.Int32),
            ],
            wideZero,
            [.. wideZeroTypes]
        );

        foreach (
            var (name, invoke, splitCall, fixedFrame, copyArgument, splitAllocation) in new[]
            {
                ("RuntimeSizedLocals", false, false, true, false, false),
                ("RuntimeSizedInvoker", true, false, true, false, false),
                ("RuntimeSizedCrossBlockInvoker", true, true, true, false, false),
                ("RuntimeSizedOnly", false, false, false, false, false),
                ("RuntimeGenericArgumentCopy", false, false, false, true, false),
                ("RuntimeCrossBlockAllocation", false, false, true, false, true),
            }
        )
        {
            var recovered = ManagedRecoveryTests.RecoverRuntimeSizedFixture(
                fixture,
                invoke: invoke,
                splitCall: splitCall,
                fixedFrame: fixedFrame,
                copyArgument: copyArgument,
                splitAllocation: splitAllocation
            );
            Check(recovered.Status == RecoveryStatus.Complete, "Runtime-sized generic storage recovers before emission");
            var element = recovered.Body.ReturnType;
            var generic = new GenericMVar(0);
            if (invoke)
            {
                var helper = new MethodDefUser(
                    name + "Target",
                    MethodSig.CreateStatic(generic, generic),
                    MethodAttributes.Public | MethodAttributes.Static
                )
                {
                    Body = new CilBody(),
                };
                helper.MethodSig.CallingConvention |= dnlib.DotNet.CallingConvention.Generic;
                helper.MethodSig.GenParamCount = 1;
                helper.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
                helper.Body.Instructions.Add(OpCodes.Ldarg_0.ToInstruction());
                helper.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
                execType.Methods.Add(helper);
                var callee = recovered.Body.Body.Blocks.SelectMany(b => b.Instructions).OfType<IrManagedCall>().Single().Method;
                resolver.Methods[callee] = new MethodSpecUser(helper, new GenericInstMethodSig(generic));
            }
            EmitKernel(
                name,
                element,
                generic,
                [(element.MakeByRefType(), new ByRefSig(generic))],
                recovered.Body.Body,
                [.. recovered.Body.ValueTypes],
                generic: true,
                slots: recovered.Body.LocalSlots
            );
        }

        var spanInfo = model.TypesByFullName["System.ReadOnlySpan`1"].MakeGenericType(int32Info);
        var spanSource = new IrValue(0, IrType.Aggregate);
        var spanStart = new IrValue(1, IrType.Int32);
        var spanLength = new IrValue(2, IrType.Int32);
        var spanResult = new IrValue(3, IrType.Aggregate);
        EmitKernel(
            "SpanSlice",
            spanInfo,
            resolver.ResolveTypeSig(spanInfo),
            [(spanInfo, resolver.ResolveTypeSig(spanInfo)), (int32Info, module.CorLibTypes.Int32), (int32Info, module.CorLibTypes.Int32)],
            new(
                dummyTarget,
                new([IrType.Aggregate, IrType.Int32, IrType.Int32], [IrType.Aggregate]),
                [],
                [
                    new(
                        0,
                        [spanSource, spanStart, spanLength],
                        [
                            new IrManagedCall(
                                1,
                                IrManagedCallKind.DirectInstance,
                                spanInfo.DeclaredMethods.Single(m => m.Name == "Slice"),
                                spanSource,
                                [spanStart, spanLength],
                                spanResult,
                                false
                            ),
                        ],
                        new IrReturn(2, [spanResult])
                    ),
                ],
                4
            ),
            [
                ManagedValueType.Value(spanInfo),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Scalar(int32Info),
                ManagedValueType.Value(spanInfo),
            ]
        );

        using var peStream = new MemoryStream();
        module.Write(peStream);
        peStream.Position = 0;

        var alc = new AssemblyLoadContext("ManagedPipelineJitTest", isCollectible: true);
        try
        {
            var loadedAsm = alc.LoadFromStream(peStream);
            var jitType = loadedAsm.GetType("Demo.JitKernels", throwOnError: true);
            Check(
                (int)jitType.GetMethod("FlagCheckingMutation").Invoke(null, [17, -5]) == 77,
                "An incidental class-initialization check does not discard the native method's write to caller storage"
            );
            Check(
                (int)jitType.GetMethod("RepeatedNativeFrames").Invoke(null, [17, -5]) == 160 * 12,
                "Repeated prepared callees retain distinct locals and preserve all 160 calls under CLR execution"
            );
            Check(
                (int)jitType.GetMethod("NestedNativeFrame").Invoke(null, [17, -5]) == 29,
                "A callee's local frame preserves the caller's saved value under CLR execution"
            );
            foreach (var element in new[] { typeof(byte), typeof(int), typeof(float) })
            foreach (var native in new[] { false, true })
            foreach (var count in new[] { 0, 1, 7, 13 })
            foreach (var fill in new[] { 0, -1, 0x1234AB })
            {
                var array = Array.CreateInstance(element, 32);
                var bytes = Enumerable.Repeat((byte)0x5C, Buffer.ByteLength(array)).ToArray();
                Buffer.BlockCopy(bytes, 0, array, 0, bytes.Length);
                var returned = jitType.GetMethod("Fill" + element.Name + (native ? "Native" : "Bulk")).Invoke(null, [array, 1, fill, count]);
                var expected = (byte[])bytes.Clone();
                Array.Fill(expected, unchecked((byte)fill), element == typeof(byte) ? 1 : 4, count);
                Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                Check(
                    ReferenceEquals(returned, array) && bytes.SequenceEqual(expected),
                    "Byte fill execution preserves the low fill byte, exact unaligned length and all surrounding bytes"
                );
            }
            foreach (var element in new[] { typeof(byte), typeof(int), typeof(float) })
            foreach (var native in new[] { false, true })
            {
                var copy = jitType.GetMethod("Copy" + element.Name + (native ? "Native" : "Bulk"));
                var correct = true;
                foreach (var separate in new[] { false, true })
                foreach (var destinationIndex in new[] { 1, 2, 4 })
                foreach (var sourceIndex in new[] { 1, 2, 4 })
                foreach (var count in new[] { 0, 1, 3, 7, 13 })
                {
                    var destination = Array.CreateInstance(element, 32);
                    var source = separate ? Array.CreateInstance(element, 32) : destination;
                    var before = Enumerable.Range(0, Buffer.ByteLength(destination)).Select(i => (byte)(i * 37 + 19)).ToArray();
                    Buffer.BlockCopy(before, 0, destination, 0, before.Length);
                    var sourceBytes = separate ? before.Select(b => (byte)~b).ToArray() : before;
                    if (separate)
                        Buffer.BlockCopy(sourceBytes, 0, source, 0, sourceBytes.Length);
                    var expected = (byte[])before.Clone();
                    var stride = element == typeof(byte) ? 1 : 4;
                    Array.Copy(sourceBytes, sourceIndex * stride, expected, destinationIndex * stride, count);
                    var result = copy.Invoke(null, [destination, source, destinationIndex, sourceIndex, count]);
                    Buffer.BlockCopy(destination, 0, before, 0, before.Length);
                    correct &= ReferenceEquals(destination, result) && before.SequenceEqual(expected);
                    if (separate)
                    {
                        Buffer.BlockCopy(source, 0, before, 0, before.Length);
                        correct &= before.SequenceEqual(sourceBytes);
                    }
                }
                Check(
                    correct,
                    "Raw copy executes 90 overlapping, disjoint, identical and zero-length byte ranges without changing neighboring bytes"
                );
            }
            foreach (var pointer in new[] { false, true })
            {
                var kernel = jitType.GetMethod(pointer ? "PointerTruthSelection" : "ObjectTruthSelection");
                var correct = true;
                foreach (var flag in new[] { 0, 1 })
                foreach (var nonNull in new[] { false, true })
                foreach (var sentinel in new[] { 0, 1, -1, int.MinValue })
                {
                    object address = pointer ? (nonNull ? new IntPtr(0x100000000) : IntPtr.Zero) : (nonNull ? new object() : null);
                    var expected = (flag != 0 ? nonNull : sentinel != 0) ? 17 : 29;
                    correct &= (int)kernel.Invoke(null, [flag, address, sentinel]) == expected;
                }
                Check(correct, "A select used only as a condition preserves null, nonzero sentinel and full-width pointer truth values");
            }
            Check(
                (int)jitType.GetMethod("SlotAddressJoin").Invoke(null, [0]) == 1171
                    && (int)jitType.GetMethod("SlotAddressJoin").Invoke(null, [1]) == 7129,
                "A join of distinct slot addresses writes through to the selected original local"
            );
            foreach (var clear in new[] { false, true })
            {
                var correct = true;
                foreach (var index in new[] { 0, 1 })
                foreach (var value in new[] { int.MinValue, -1, 0, int.MaxValue })
                {
                    var returned = jitType.GetMethod(clear ? "ClearFixedSecond" : "WriteFixedElement").Invoke(null, [index, value]);
                    var pinned = System.Runtime.InteropServices.GCHandle.Alloc(returned, System.Runtime.InteropServices.GCHandleType.Pinned);
                    try
                    {
                        var address = pinned.AddrOfPinnedObject();
                        correct &=
                            System.Runtime.InteropServices.Marshal.ReadInt32(address) == (!clear && index == 0 ? value : 17)
                            && System.Runtime.InteropServices.Marshal.ReadInt32(address, 4)
                                == (
                                    clear ? 0
                                    : index == 1 ? value
                                    : -5
                                )
                            && System.Runtime.InteropServices.Marshal.ReadInt32(address, 8) == 99;
                    }
                    finally
                    {
                        pinned.Free();
                    }
                }
                Check(correct, "Fixed-buffer writes preserve both declared and repeated elements and the neighboring field under CLR execution");
            }
            Check(
                (int)jitType.GetMethod("StackMemmove").Invoke(null, [17, -5]) == 22,
                "Stack memmove snapshots the aggregate and preserves its returned destination address under CLR execution"
            );
            var genericSpanType = loadedAsm.GetType("Demo.PinnableSpan");
            var spanValue = Activator.CreateInstance(genericSpanType);
            var backingObject = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(loadedAsm.GetType("Demo.Pinnable"));
            genericSpanType.GetField("_pinnable").SetValue(spanValue, backingObject);
            genericSpanType.GetField("_byteOffset").SetValue(spanValue, new IntPtr(0x100000000));
            genericSpanType.GetField("_length").SetValue(spanValue, 31);
            var genericCleared = jitType.GetMethod("ClearGenericFields").Invoke(null, [spanValue]);
            Check(
                ReferenceEquals(genericSpanType.GetField("_pinnable").GetValue(genericCleared), backingObject)
                    && (IntPtr)genericSpanType.GetField("_byteOffset").GetValue(genericCleared) == IntPtr.Zero
                    && (int)genericSpanType.GetField("_length").GetValue(genericCleared) == 0,
                "Generic field clearing uses computed native offsets while preserving CLR reference identity and native pointer width"
            );
            foreach (var (element, width) in new[] { (typeof(byte), 1), (typeof(short), 2), (typeof(int), 4), (typeof(long), 8) })
            {
                var kernel = jitType.GetMethod("Stride" + element.Name);
                Check(
                    (int)kernel.Invoke(null, [Array.CreateInstance(element, 3)]) == width,
                    "Array element-size recovery preserves the fixed primitive storage width"
                );
            }
            var nullableStride = jitType.GetMethod("StrideByte").CreateDelegate<Func<byte[], int>>();
            Check(
                Throws<NullReferenceException>(() => nullableStride(null)),
                "Folding the array element size preserves the original null-array fault"
            );
            var nestedType = loadedAsm.GetType("Demo.CopyOuter", throwOnError: true);
            var nestedField = nestedType.GetField("Pair");
            var nestedPairType = nestedField.FieldType;
            var pairValue = Activator.CreateInstance(nestedPairType);
            nestedPairType.GetField("X").SetValue(pairValue, 17);
            nestedPairType.GetField("Y").SetValue(pairValue, -5);
            var destinationBox = Activator.CreateInstance(nestedType);
            var copiedBox = jitType.GetMethod("CopyIntoNested").Invoke(null, [destinationBox, pairValue]);
            var copiedPair = nestedField.GetValue(copiedBox);
            Check(
                (int)nestedType.GetField("Tag").GetValue(copiedBox) == 91
                    && (int)nestedPairType.GetField("X").GetValue(copiedPair) == 17
                    && (int)nestedPairType.GetField("Y").GetValue(copiedPair) == -5,
                "Copying into a first struct field preserves the containing address returned by memcpy"
            );
            var projectedPair = jitType.GetMethod("CopyFromNested").Invoke(null, [Activator.CreateInstance(nestedPairType), copiedBox]);
            Check(
                (int)nestedPairType.GetField("X").GetValue(projectedPair) == 17
                    && (int)nestedPairType.GetField("Y").GetValue(projectedPair) == 91
                    && (int)nestedPairType.GetField("Y").GetValue(nestedField.GetValue(copiedBox)) == -5,
                "Copying from a first struct field snapshots its value before the destination is overwritten"
            );
            var sourceBox = Activator.CreateInstance(nestedType);
            nestedField.SetValue(sourceBox, pairValue);
            nestedType.GetField("Tag").SetValue(sourceBox, 123);
            var destinationPrefix = Activator.CreateInstance(nestedType);
            nestedType.GetField("Tag").SetValue(destinationPrefix, 456);
            var prefixResult = jitType.GetMethod("CopyStructPrefix").Invoke(null, [destinationPrefix, sourceBox]);
            Check(
                (int)nestedType.GetField("Tag").GetValue(prefixResult) == 456
                    && (int)nestedPairType.GetField("X").GetValue(nestedField.GetValue(prefixResult)) == 17
                    && (int)nestedPairType.GetField("Y").GetValue(nestedField.GetValue(prefixResult)) == -5,
                "A partial struct copy transfers the complete nested field without touching trailing fields"
            );
            foreach (var nested in new[] { false, true })
            {
                var clearResult = jitType.GetMethod(nested ? "ClearFromNestedField" : "ClearStructPrefix").Invoke(null, [sourceBox]);
                var clearPair = nestedField.GetValue(clearResult);
                Check(
                    (int)nestedPairType.GetField("X").GetValue(clearPair) == (nested ? 17 : 0)
                        && (int)nestedPairType.GetField("Y").GetValue(clearPair) == 0
                        && (int)nestedType.GetField("Tag").GetValue(clearResult) == (nested ? 0 : 123),
                    "A zero range clears only whole covered fields, including a range starting inside a nested struct"
                );
            }
            loadedAsm.GetType("Demo.CopyStatics").GetField("SharedTotal").SetValue(null, -123456);
            Check(
                (int)jitType.GetMethod("PreparedClassPointer").Invoke(null, [17, -5]) == -123439,
                "Preparing a callee with a class-pointer argument preserves its static read and arithmetic under CLR execution"
            );
            Check(
                (int)jitType.GetMethod("CopyStaticField").Invoke(null, [99]) == -123456,
                "A native static-fields pointer copies from the actual CLR static field"
            );
            foreach (var element in new[] { typeof(byte), typeof(int), typeof(float) })
            foreach (var native in new[] { false, true })
            {
                var correct = true;
                foreach (var count in new[] { 0, 1, 7, 13 })
                {
                    var array = Array.CreateInstance(element, 32);
                    var bytes = Enumerable.Repeat((byte)0x5C, Buffer.ByteLength(array)).ToArray();
                    Buffer.BlockCopy(bytes, 0, array, 0, bytes.Length);
                    var expected = (byte[])bytes.Clone();
                    Array.Fill(expected, (byte)0xAB, element == typeof(byte) ? 2 : 8, count);
                    jitType.GetMethod("DisplacedFill" + element.Name + (native ? "Native" : "Bulk")).Invoke(null, [array, 1, 0xAB, count]);
                    Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                    correct &= bytes.SequenceEqual(expected);
                }
                Check(correct, "A dynamic array address preserves its additional constant element displacement in a bulk fill");
            }
            var nativeBytes = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
            try
            {
                var correct = true;
                foreach (var count in new[] { 0, 1, 7, 31 })
                {
                    var bytes = Enumerable.Repeat((byte)0xA5, 64).ToArray();
                    System.Runtime.InteropServices.Marshal.Copy(bytes, 0, nativeBytes, bytes.Length);
                    jitType.GetMethod("VoidPointerLoop").Invoke(null, [nativeBytes + 3, count]);
                    System.Runtime.InteropServices.Marshal.Copy(nativeBytes, bytes, 0, bytes.Length);
                    correct &= bytes.Select((b, i) => b == (i >= 3 && i < count + 3 ? 0x5A : 0xA5)).All(b => b);
                }
                Check(correct, "A loop-carried void pointer retains native address width and byte offsets under CLR execution");
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(nativeBytes);
            }
            var clearedWords = new[] { 11, -1, -1, 22 };
            jitType.GetMethod("WideZeroPrimitive").Invoke(null, [clearedWords, 1, 0, 0]);
            Check(
                clearedWords.SequenceEqual([11, 0, 0, 22]),
                "A wide zero write through primitive storage clears both adjacent words and preserves its neighbors"
            );
            Check(
                new[] { 0, -1, int.MinValue, int.MaxValue }.All(tag =>
                    (int)jitType.GetMethod("PackedPointerRead").Invoke(null, [0x12345678, tag]) == 0x12345678
                ),
                "A projected packed pointer keeps the original managed byref under the CLR, independent of signed high-word bits"
            );
            Check(
                new[] { -3, 0, 1, 2, 20 }.All(n => (int)jitType.GetMethod("PromotedSlotLoop").Invoke(null, [n]) == (n > 0 ? n * (n - 1) / 2 : 0)),
                "Promoted spill slots preserve zero initialization and loop-carried updates when executed by the CLR"
            );
            Check(
                new uint[] { 0, 0x80000000, 0x3F800000, 0x7FC01234, 0xFF800000 }.All(bits =>
                {
                    var array = Enumerable.Repeat((byte)0xA5, 6).ToArray();
                    var result = (byte[])jitType.GetMethod("StoreFloat32Bytes").Invoke(null, [array, BitConverter.UInt32BitsToSingle(bits)]);
                    return ReferenceEquals(result, array)
                        && array[0] == 0xA5
                        && array[^1] == 0xA5
                        && Enumerable.Range(0, 4).All(i => array[i + 1] == (byte)(bits >> (8 * i)));
                })
                    && new ulong[] { 0, 0x8000000000000000, 0x3FF0000000000000, 0x7FF8000000001234, 0xFFF0000000000000 }.All(bits =>
                    {
                        var array = Enumerable.Repeat((byte)0xA5, 10).ToArray();
                        var result = (byte[])jitType.GetMethod("StoreFloat64Bytes").Invoke(null, [array, BitConverter.UInt64BitsToDouble(bits)]);
                        return ReferenceEquals(result, array)
                            && array[0] == 0xA5
                            && array[^1] == 0xA5
                            && Enumerable.Range(0, 8).All(i => array[i + 1] == (byte)(bits >> (8 * i)));
                    }),
                "Float stores preserve NaN payloads, signed zero, infinities and neighboring bytes in little-endian arrays"
            );

            Check(
                new[] { 0, 7, 8, 31, 32, 63, 64, 95 }.All(bit =>
                    (int)jitType.GetMethod("MaskedWordIndex").Invoke(null, [new[] { 11, 22, 33 }, bit]) == new[] { 11, 22, 33 }[bit / 32]
                ),
                "Masked byte offsets recover the correct array word across bit and word boundaries under the CLR"
            );

            Check(
                (float)jitType.GetMethod("RebasedSlotClear").Invoke(null, []) == 3f
                    && (float)jitType.GetMethod("RebasedSlotRead").Invoke(null, []) == 3f,
                "Late-inlined memory operations reach adjacent CLR slots while leaving earlier slot values intact"
            );

            var sliceKernel = jitType.GetMethod("SpanSlice").CreateDelegate<SpanSliceKernel>();
            var spanArray = new[] { 10, 20, 30, 40 };
            var sliced = sliceKernel(spanArray, 1, 2);
            spanArray[2] = 99;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            Check(
                sliced.Length == 2 && sliced[0] == 20 && sliced[1] == 99 && sliceKernel(spanArray, 4, 0).IsEmpty,
                "Emitted Span slicing retains the backing array across compacting GC, including empty slices at the end"
            );

            Check(
                new[] { -1, 0, 1 }.All(offset =>
                    (int)jitType.GetMethod("MixedPointerEquality").Invoke(null, [new IntPtr(0x10000), offset]) == (offset == 0 ? 1 : 0)
                ),
                "Pointer equality executes with matching native stack types when a native parameter meets a recovered managed offset"
            );

            Check(
                Enumerable
                    .Range(0, 3)
                    .All(index =>
                        new[] { false, true }.All(value =>
                        {
                            var array = new[] { true, false, true };
                            var expected = (bool[])array.Clone();
                            expected[index] = value;
                            var result = (bool)jitType.GetMethod("UnitStrideArray").Invoke(null, [array, index, value]);
                            return result == value && array.SequenceEqual(expected);
                        })
                    ),
                "Recovered unit-stride array loads and stores execute at the selected index without changing neighboring elements"
            );

            Check(
                (int)jitType.GetMethod("WideSigned16").Invoke(null, [new byte[] { 7, 0x80, 0xFF }, 1]) == -128
                    && (long)jitType.GetMethod("WideUnsigned32").Invoke(null, [new byte[] { 7, 0xFF, 0xFF, 0xFF, 0xFF }, 1]) == uint.MaxValue
                    && BitConverter.DoubleToInt64Bits(
                        (double)jitType.GetMethod("WideFloat64").Invoke(null, [new byte[] { 7, 1, 0, 0, 0, 0, 0, 0xF8, 0x7F }, 1])
                    ) == 0x7FF8000000000001L,
                "Wide byte-array reads preserve unaligned little-endian order, signed/unsigned extension and floating-point payload bits"
            );

            Check(
                (long)jitType.GetMethod("PartialScalarBoundary").Invoke(null, []) == 0x55A1B2C3D4223344L,
                "A coalesced constant store preserves untouched bytes on both sides of a scalar field boundary"
            );
            var backwardBytes = new byte[] { 9, 0, 0, 0, 0, 8 };
            Check(
                ReferenceEquals(
                    jitType.GetMethod("StoreBackwardFloat32Bytes").Invoke(null, [backwardBytes, BitConverter.UInt32BitsToSingle(0x7FC01234), 4]),
                    backwardBytes
                ) && backwardBytes.SequenceEqual(new byte[] { 9, 0x34, 0x12, 0xC0, 0x7F, 8 }),
                "A backward wide array store retains NaN payload bits and neighboring bytes"
            );
            var genericStride = jitType.GetMethod("RuntimeStrideGeneric");
            var longArray = new long[2];
            var referenceArray = new object[2];
            var referenceValue = new object();
            var guidArray = new Guid[2];
            var guidValue = new Guid("11223344-5566-7788-99aa-bbccddeeff00");
            Check(
                (long)genericStride.MakeGenericMethod(typeof(long)).Invoke(null, [longArray, 1, 0x1122334455667788L]) == longArray[1]
                    && longArray[1] == 0x1122334455667788L
                    && ReferenceEquals(
                        genericStride.MakeGenericMethod(typeof(object)).Invoke(null, [referenceArray, 1, referenceValue]),
                        referenceValue
                    )
                    && ReferenceEquals(referenceArray[1], referenceValue)
                    && (Guid)genericStride.MakeGenericMethod(typeof(Guid)).Invoke(null, [guidArray, 1, guidValue]) == guidValue
                    && guidArray[1] == guidValue,
                "Recovered generic array addressing executes with 64-bit scalars, references and 16-byte structs"
            );
            foreach (
                var name in new[]
                {
                    "RuntimeSizedLocals",
                    "RuntimeSizedInvoker",
                    "RuntimeSizedCrossBlockInvoker",
                    "RuntimeSizedOnly",
                    "RuntimeCrossBlockAllocation",
                    "RuntimeGenericArgumentCopy",
                }
            )
            {
                var kernel = jitType.GetMethod(name);
                var reference = new object();
                var guid = new Guid("11223344-5566-7788-99aa-bbccddeeff00");
                Check(
                    (long)kernel.MakeGenericMethod(typeof(long)).Invoke(null, [0x1122334455667788L]) == 0x1122334455667788L
                        && ReferenceEquals(kernel.MakeGenericMethod(typeof(object)).Invoke(null, [reference]), reference)
                        && (Guid)kernel.MakeGenericMethod(typeof(Guid)).Invoke(null, [guid]) == guid,
                    $"{name} executes independent generic storage for a scalar, a reference and a 16-byte struct"
                );
            }
            foreach (var suffix in new[] { "", "CrossBlock" })
                Check(
                    (int)jitType.GetMethod("InvokerPrimitiveField" + suffix).Invoke(null, [-1234567]) == -1234567,
                    "A primitive return buffer forwards its value without dereferencing a runtime backing field"
                );
            var invokedObject = new object();
            foreach (var name in new[] { "PaddedBooleanWord", "PaddedBooleanFlag" })
            foreach (var flag in new[] { 0x1234ABCD, 0x1234ABCE })
            {
                var padded = jitType.GetMethod(name).Invoke(null, [flag, int.MinValue + 19]);
                Check(
                    (bool)padded.GetType().GetField("Flag").GetValue(padded) == ((flag & 1) != 0)
                        && (int)padded.GetType().GetField("Value").GetValue(padded) == int.MinValue + 19,
                    "CLR padded Boolean writes retain both the flag and neighboring signed scalar bits"
                );
            }
            Check(
                (int)jitType.GetMethod("ReturnBufferReuse").Invoke(null, [-1234, 11]) == -1234
                    && (int)jitType.GetMethod("ObservedReturnBufferReuse").Invoke(null, [-1234, 11]) == -1203,
                "CLR execution replaces an unobserved frame lifetime while retaining a value read before the return-buffer write"
            );
            foreach (var suffix in new[] { "", "CrossBlock" })
            {
                var invokedPair = jitType.GetMethod("InvokerPair" + suffix).Invoke(null, [int.MinValue, int.MaxValue]);
                Check(
                    (int)jitType.GetMethod("InvokerInt" + suffix).Invoke(null, [-1234567]) == -1234567
                        && ReferenceEquals(jitType.GetMethod("InvokerObject" + suffix).Invoke(null, [invokedObject]), invokedObject)
                        && (int)invokedPair.GetType().GetField("X").GetValue(invokedPair) == int.MinValue
                        && (int)invokedPair.GetType().GetField("Y").GetValue(invokedPair) == int.MaxValue,
                    "Recovered invokers execute scalar, reference and aggregate return-buffer transfers in the CLR"
                );
            }
            var packedBacking = new[] { 1, 2, 3 };
            var packedOffset = IntPtr.Size == 8 ? new IntPtr(0x1234567887654321L) : new IntPtr(0x12345678);
            Check(
                ReferenceEquals(jitType.GetMethod("PackedSpanBacking").Invoke(null, [packedBacking, packedOffset]), packedBacking)
                    && (IntPtr)jitType.GetMethod("PackedSpanOffset").Invoke(null, [packedBacking, packedOffset]) == packedOffset,
                "Packed Span emission preserves the original reference identity and all host-native pointer bits"
            );
            Check(
                (long)jitType.GetMethod("WideBackward32").Invoke(null, [new byte[] { 0x78, 0x56, 0x34, 0x92 }, 3]) == 0x92345678L,
                "A backward wide array read retains its signed index displacement and unsigned byte assembly"
            );
            Check(
                (long)jitType.GetMethod("WideInt32Pair").Invoke(null, [new[] { 7, -1, 0x12345678, 9 }, 1]) == 0x12345678FFFFFFFFL
                    && (long)jitType.GetMethod("WideSignedShorts").Invoke(null, [new short[] { 7, -1, -32768, 0x1234, -2, 9 }, 1])
                        == unchecked((long)0xFFFE12348000FFFFUL)
                    && (long)jitType.GetMethod("WideSinglePair").Invoke(null, [new[] { 0f, BitConverter.UInt32BitsToSingle(0x7FC01234), -0f, 0f }, 1])
                        == unchecked((long)0x800000007FC01234UL),
                "Wide scalar-array reads combine signed element bits and floating NaN/negative-zero payloads in little-endian order"
            );

            Check(
                (int)jitType.GetMethod("NarrowSignedByte").Invoke(null, [new[] { 0, 0x123480FF }, 1]) == -128
                    && (long)jitType.GetMethod("NarrowUnsignedWord").Invoke(null, [new[] { 0, -1 }, 1]) == 65535
                    && (int)
                        jitType
                            .GetMethod("NarrowFloatBits")
                            .Invoke(null, [new[] { 0f, BitConverter.Int32BitsToSingle(unchecked((int)0xFFC01234)) }, 1]) == 0xFFC0,
                "Narrowed scalar-array loads preserve signed bytes, zero extension and floating-point bit projections under the CLR"
            );

            Check(
                new[] { (typeof(byte), 1), (typeof(int), 4), (typeof(Guid), 16), (typeof(string), IntPtr.Size) }.All(test =>
                    new[] { -3, 0, 5 }.All(offset =>
                    {
                        var value = test.Item1.IsValueType ? Activator.CreateInstance(test.Item1) : null;
                        var elements = (IntPtr)
                            jitType.GetMethod("GenericElementDistance").MakeGenericMethod(test.Item1).Invoke(null, [value, offset]);
                        var bytes = (IntPtr)jitType.GetMethod("GenericByteDistance").MakeGenericMethod(test.Item1).Invoke(null, [value, offset]);
                        var nativePointer = new IntPtr(IntPtr.Size == 8 ? 0x100000000L : 0x10000L);
                        var nativeElements = (IntPtr)
                            jitType.GetMethod("UnmanagedElementDistance").MakeGenericMethod(test.Item1).Invoke(null, [nativePointer, offset]);
                        var nativeBytes = (IntPtr)
                            jitType.GetMethod("UnmanagedByteDistance").MakeGenericMethod(test.Item1).Invoke(null, [nativePointer, offset]);
                        return elements.ToInt64() == (long)offset * test.Item2
                            && bytes.ToInt64() == offset
                            && nativeElements.ToInt64() == elements.ToInt64()
                            && nativeBytes.ToInt64() == bytes.ToInt64();
                    })
                ),
                "Generic managed and unmanaged pointer offsets use the runtime element size while byte offsets remain unscaled"
            );

            Check(
                (int)jitType.GetMethod("SignedByteProjection").Invoke(null, [0x123480FF]) == -128
                    && (long)jitType.GetMethod("UnsignedShortProjection").Invoke(null, [-1]) == 65535,
                "Narrowed managed integer reads preserve byte offset, sign extension and zero extension through CLR execution"
            );

            Check(
                (long)jitType.GetMethod("UnsignedLoad32To64").Invoke(null, [-1]) == 0xFFFFFFFFL,
                "Recovered i64.load32_u zero-extends a signed CLR field's bits before returning through the JIT"
            );

            var nativeMemory = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt32(nativeMemory, 4, 0x12345678);
                Check(
                    (int)jitType.GetMethod("NativePointerLoad").Invoke(null, [nativeMemory]) == 0x12345678,
                    "Wasm32 native-pointer arithmetic preserves host pointer width through CIL locals and indirect loads"
                );
            }
            finally
            {
                Marshal.FreeHGlobal(nativeMemory);
            }

            var loopFn = jitType.GetMethod("LoopSumWithSelect");
            Check(
                (int)loopFn.Invoke(null, [4]) == 20 && (int)loopFn.Invoke(null, [6]) == 121,
                "Emitted loop, lowered SSA phi locals and IrSelect execute accurately on the CLR JIT"
            );

            var bitFn = jitType.GetMethod("BitOps64");
            // pVal = 0: shl/rotl/rotr = 0, popcnt = 0, clz = 64, ctz = 64 -> total = 128
            // pVal = 0x10 (16), pShift = 3: shl = 128, rotl(128,3)=1024, rotr(1024,3)=128, popcnt(16)=1, clz(16)=59, ctz(16)=4 -> 128+1+59+4 = 192
            Check(
                (long)bitFn.Invoke(null, [0L, 5L]) == 128L && (long)bitFn.Invoke(null, [16L, 3L]) == 192L,
                "Emitted 64-bit shift, rotate, popcnt, clz and ctz execute accurately on the CLR JIT including zero inputs"
            );

            var floatFn = jitType.GetMethod("FloatSemantics");
            var quietNan = BitConverter.UInt32BitsToSingle(0x7FC01234u);
            // For NaN: Le=0, Ge=0, Sat=0, CopySign(-0.0f) sets sign bit -> 0xFFC01234, 0 ^ 0xFFC01234 = unchecked((int)0xFFC01234u)
            var nanResult = (int)floatFn.Invoke(null, [quietNan]);
            var infResult = (int)floatFn.Invoke(null, [float.PositiveInfinity]);
            // For +Inf: Le=0, Ge=1, Sat=int.MaxValue, CopySign(+Inf, -0.0f) = -Inf (0xFF800000), (1 + int.MaxValue) ^ 0xFF800000 = int.MinValue ^ unchecked((int)0xFF800000u)
            Check(
                nanResult == unchecked((int)0xFFC01234u) && infResult == (unchecked(1 + int.MaxValue) ^ unchecked((int)0xFF800000u)),
                "Emitted IEEE-754 unordered NaN comparisons, CopySign, NaN payload Reinterpret and saturating float-to-int execute accurately"
            );

            var throwFn = jitType.GetMethod("ThrowJoinedException");
            var exLeft = new InvalidOperationException("left");
            var exRight = new FormatException("right");
            Exception caughtTrue = null;
            Exception caughtFalse = null;
            try
            {
                _ = throwFn.Invoke(null, [true, exLeft, exRight]);
            }
            catch (System.Reflection.TargetInvocationException tie)
            {
                caughtTrue = tie.InnerException;
            }
            try
            {
                _ = throwFn.Invoke(null, [false, exLeft, exRight]);
            }
            catch (System.Reflection.TargetInvocationException tie)
            {
                caughtFalse = tie.InnerException;
            }
            Check(
                ReferenceEquals(caughtTrue, exLeft) && ReferenceEquals(caughtFalse, exRight),
                "SsaLowerer and CilMethodEmitter preserve phi-joined IrThrow operands across lowering and CLR execution"
            );
        }
        finally
        {
            alc.Unload();
        }
    }

    private static void VerifyPipelineOutcomesAndAssemblyExport()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(recoveredInternalCall: true);
        var progressUpdates = new List<OperationProgress>();
        var logLines = new List<string>();

        PipelineResult result;
        PipelineResult sequentialResult;
        using (new AnalysisLog(logLines.Add))
        {
            var pipeline = new ManagedRecoveryPipeline(fixture.Model);
            result = pipeline.Run(progress: progressUpdates.Add);
            sequentialResult = new ManagedRecoveryPipeline(fixture.Model, maxDegreeOfParallelism: 1).Run();
        }

        Check(
            result.CompleteCount == 15
                && result.PartialCount == 2
                && result.NoBodyCount == 4
                && result.UnsupportedCount == 1
                && result.FailedCount == 0
                && result.Outcomes.Length == 22
                && result
                    .Outcomes.Select(static o => (o.Method.Index, o.Status))
                    .SequenceEqual(sequentialResult.Outcomes.Select(static o => (o.Method.Index, o.Status))),
            $"ManagedRecoveryPipeline classifies all 22 methods deterministically across 8 threads ({result.CompleteCount} Complete, {result.PartialCount} Partial, {result.NoBodyCount} NoBody, {result.UnsupportedCount} Unsupported, {result.FailedCount} Failed)"
        );

        Check(
            progressUpdates.Count >= 3
                && progressUpdates[^1].Current == progressUpdates[^1].Total
                && logLines.Any(static l => l.Contains("Method recovery: 15 complete, 2 partial, 1 unsupported, 4 without body, 0 failed.")),
            "ManagedRecoveryPipeline reports bounded OperationProgress and writes summary and unsupported diagnostics to AnalysisLog"
        );

        var outcomesByName = result.Outcomes.ToDictionary(static o => $"{o.Method.DeclaringType.Name}.{o.Method.Name}", StringComparer.Ordinal);
        Check(
            outcomesByName["Widget.CallAmbiguousGeneric"].Status == MethodPipelineStatus.Partial
                && outcomesByName["Widget.CallAmbiguousGeneric"].Body is null
                && outcomesByName["Widget.EscapedStackAndTrap"].Status == MethodPipelineStatus.Partial
                && outcomesByName["Widget.EscapedStackAndTrap"].Body is null
                && outcomesByName["GenericUtil.Identity"].Status == MethodPipelineStatus.Complete
                && outcomesByName["GenericUtil.Identity"].Body is not null
                && outcomesByName["GenericUtil.Uninstantiated"].Status == MethodPipelineStatus.Unsupported
                && outcomesByName["GenericUtil.Uninstantiated"].Body is null
                && !outcomesByName["GenericUtil.Uninstantiated"].Diagnostics.IsEmpty,
            "Instantiated open generics recover as Complete while Partial and uninstantiated Unsupported methods never expose incomplete CIL bodies"
        );

        // Verify cancellation propagates directly instead of becoming Failed.
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            var cancelledPipeline = new ManagedRecoveryPipeline(fixture.Model);
            Check(
                Throws<OperationCanceledException>(() => cancelledPipeline.Run(cancellationToken: cts.Token)),
                "ManagedRecoveryPipeline propagates OperationCanceledException without recording Failed outcomes"
            );
        }

        // Verify non-Wasm binary rejection on RecoveryHost.ValidateSupported.
        using (var nonWasm = (IDisposable)FileFormatStream.Load(typeof(ManagedPipelineTests).Assembly.Location))
        {
            Check(
                Throws<NotSupportedException>(() => ManagedRecoveryPipeline.RecoveryHost.ValidateSupported((IFileFormatStream)nonWasm)),
                "ManagedRecoveryPipeline.ValidateSupported rejects non-WebAssembly binary formats with NotSupportedException"
            );
        }

        // Verify RecoverIL target is mutually exclusive with disassembler and debug targets.
        Check(
            Throws<ArgumentException>(static () =>
                new AnalysisRunner(static _ => { }, static _ => { }).Run(
                    new AnalysisRequest
                    {
                        BinaryFile = "unused.wasm",
                        MetadataFile = "unused.dat",
                        Targets = ["IDA", AnalysisRequest.RecoverIlTarget],
                        MethodBodyRecovery = ManagedRecoveryPipeline.RecoveryHost,
                    }
                )
            ),
            "AnalysisRunner rejects combining RecoverIL with disassembler or Debug targets"
        );

        // End-to-end AnalysisRunner export with RecoverIL target into ManagedDll/ and disk round-trip reload via ModuleDefMD.
        var tempRoot = TestEnvironment.RepositoryPath("artifacts", "managed-pipeline-tests");
        if (Directory.Exists(tempRoot))
            Directory.Delete(tempRoot, recursive: true);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var binPath = Path.Combine(tempRoot, "Demo.wasm");
            var metaPath = Path.Combine(tempRoot, "global-metadata.dat");
            var outDir = Path.Combine(tempRoot, "out");
            File.WriteAllBytes(binPath, fixture.WasmBytes);
            File.WriteAllBytes(metaPath, fixture.MetadataBytes);

            new AnalysisRunner(static _ => { }, static _ => { }).Run(
                new AnalysisRequest
                {
                    BinaryFile = binPath,
                    MetadataFile = metaPath,
                    OutputDir = outDir,
                    Targets = [AnalysisRequest.RecoverIlTarget],
                    MethodBodyRecovery = ManagedRecoveryPipeline.RecoveryHost,
                }
            );

            var exportedDllPath = Path.Combine(outDir, "ManagedDll", "Demo.dll");
            var baseDllPath = Path.Combine(outDir, "ManagedDll", "Il2CppInspector.dll");
            Check(
                File.Exists(exportedDllPath) && File.Exists(baseDllPath) && !Directory.Exists(Path.Combine(outDir, "DummyDll")),
                "AnalysisRunner RecoverIL target writes recovered assembly DLLs and Il2CppInspector.dll to ManagedDll/ without creating DummyDll/"
            );

            using var baseModule = ModuleDefMD.Load(baseDllPath);
            Check(
                baseModule.Find("Il2CppInspector.DLL.Il2CppInspectorNotSupportedException", isReflectionName: true) is not null,
                "ManagedDll/Il2CppInspector.dll defines Il2CppInspector.DLL.Il2CppInspectorNotSupportedException"
            );

            using var reloaded = ModuleDefMD.Load(exportedDllPath);
            var widgetDef = reloaded.Find("Demo.Widget", isReflectionName: true);

            var guardMethod = widgetDef.FindMethod("GuardStaticsAndTokens");
            Check(
                guardMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldsfld)
                    && guardMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Stsfld)
                    && guardMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldtoken)
                    && guardMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "HelloRecovery")
                    && CilBodyValidator.Validate(guardMethod, guardMethod.Body, null, out _),
                "Serialized GuardStaticsAndTokens retains ldsfld, stsfld, ldtoken and ldstr instructions and passes validation after reload"
            );

            var standaloneMethod = widgetDef.FindMethod("StandaloneClassInit");
            var implementedRuntimeMethod = widgetDef.FindMethod("SumPairViaStack");
            Check(
                (fixture.Methods["Widget.SumPairViaStack"].MethodImplementationFlags & System.Reflection.MethodImplAttributes.InternalCall) != 0
                    && implementedRuntimeMethod.HasBody
                    && !implementedRuntimeMethod.IsInternalCall
                    && implementedRuntimeMethod.IsIL
                    && CilBodyValidator.Validate(implementedRuntimeMethod, implementedRuntimeMethod.Body, null, out _),
                "A recovered InternalCall implementation serializes as CIL so the CLR executes its emitted body"
            );
            Check(
                standaloneMethod.Body.Instructions.Any(static i =>
                    i.OpCode.Code == Code.Call && i.Operand is IMethod m && m.Name == "RunClassConstructor"
                ) && CilBodyValidator.Validate(standaloneMethod, standaloneMethod.Body, null, out _),
                "Serialized StandaloneClassInit emits RuntimeHelpers.RunClassConstructor"
            );

            var mutateMethod = widgetDef.FindMethod("MutateFieldsAndBarriers");
            Check(
                mutateMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldflda && i.Operand is IField { Name.String: "Coords" })
                    && mutateMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Stfld && i.Operand is IField { Name.String: "Y" })
                    && CilBodyValidator.Validate(mutateMethod, mutateMethod.Body, null, out _),
                "Serialized MutateFieldsAndBarriers emits ldflda+stfld nested struct subfield chain"
            );

            var dispatchMethod = widgetDef.FindMethod("ConstructAndDispatch");
            Check(
                dispatchMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldvirtftn)
                    && dispatchMethod.Body.Instructions.Count(static i => i.OpCode.Code == Code.Newobj) == 2
                    && dispatchMethod.Body.Instructions.Count(static i => i.OpCode.Code == Code.Callvirt) == 3
                    && CilBodyValidator.Validate(dispatchMethod, dispatchMethod.Body, null, out _),
                "Serialized ConstructAndDispatch emits newobj, dup+ldvirtftn delegate construction and virtual/interface/delegate callvirt dispatches"
            );

            var arraysMethod = widgetDef.FindMethod("ArraysBoxingCastsAndThrows");
            Check(
                arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Newarr)
                    && arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldlen)
                    && arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldelema)
                    && arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Box)
                    && arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Isinst)
                    && arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Castclass)
                    && arraysMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Unbox)
                    && arraysMethod.Body.Instructions.Count(static i => i.OpCode.Code == Code.Throw) == 2
                    && CilBodyValidator.Validate(arraysMethod, arraysMethod.Body, null, out _),
                "Serialized ArraysBoxingCastsAndThrows emits array, box, isinst, castclass, unbox and throw instructions"
            );

            var resolvedGenMethod = widgetDef.FindMethod("CallResolvedGeneric");
            Check(
                resolvedGenMethod.Body.Instructions.Any(static i =>
                    i.OpCode.Code == Code.Call && i.Operand is MethodSpec { Method.Name.String: "Identity" }
                ) && CilBodyValidator.Validate(resolvedGenMethod, resolvedGenMethod.Body, null, out _),
                "Serialized CallResolvedGeneric emits MethodSpec call to GenericUtil.Identity<int>"
            );

            // Unrecovered concrete methods must throw Il2CppInspectorNotSupportedException with the exact diagnostic reason.
            var ambiguousGenMethod = widgetDef.FindMethod("CallAmbiguousGeneric");
            Check(
                ambiguousGenMethod.Body.Instructions
                    is [
                        { OpCode.Code: Code.Ldstr, Operand: string ambReason },
                        {
                            OpCode.Code: Code.Newobj,
                            Operand: IMethod { DeclaringType.FullName: "Il2CppInspector.DLL.Il2CppInspectorNotSupportedException" }
                        },
                        { OpCode.Code: Code.Throw },
                    ]
                    && ambReason.StartsWith("[Partial]", StringComparison.Ordinal)
                    && ambReason.Contains("Shared generic call", StringComparison.Ordinal)
                    && CilBodyValidator.Validate(ambiguousGenMethod, ambiguousGenMethod.Body, null, out _),
                "Partial method CallAmbiguousGeneric throws Il2CppInspectorNotSupportedException with specific reason in exported DLL"
            );

            var genericUtilDef = reloaded.Find("Demo.GenericUtil", isReflectionName: true);
            var openGenMethod = genericUtilDef.FindMethod("Identity");
            Check(
                openGenMethod.Body.Instructions.Any(static i =>
                    i.OpCode.Code == Code.Ldtoken && i.Operand is TypeSpec { TypeSig: GenericMVar { Number: 0 } }
                )
                    && openGenMethod.Body.Instructions.Any(static i => i.OpCode.Code == Code.Ldarg_0)
                    && CilBodyValidator.Validate(openGenMethod, openGenMethod.Body, null, out _),
                "Open generic method Identity<T> emits ldtoken !!0 + ldarg.0 + ret and passes CIL validation in exported DLL"
            );

            var uninstantiatedGenMethod = genericUtilDef.FindMethod("Uninstantiated");
            Check(
                uninstantiatedGenMethod.Body.Instructions
                    is [
                        { OpCode.Code: Code.Ldstr, Operand: string genReason },
                        {
                            OpCode.Code: Code.Newobj,
                            Operand: IMethod { DeclaringType.FullName: "Il2CppInspector.DLL.Il2CppInspectorNotSupportedException" }
                        },
                        { OpCode.Code: Code.Throw },
                    ]
                    && genReason.StartsWith("[Unsupported]", StringComparison.Ordinal)
                    && genReason.Contains("has no compiled instantiation", StringComparison.Ordinal)
                    && CilBodyValidator.Validate(uninstantiatedGenMethod, uninstantiatedGenMethod.Body, null, out _),
                "Uninstantiated open generic method throws Il2CppInspectorNotSupportedException with specific reason in exported DLL"
            );
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void VerifySample(string binaryPath, string metadataPath)
    {
        var package = Inspector.LoadFromFile(binaryPath, metadataPath, silent: true).Single();
        using ((IDisposable)package.BinaryImage)
        using (package.Metadata)
        {
            var model = new TypeModel(package);
            var selected = model
                .MethodsByDefinitionIndex.Where(static m => m is { VirtualAddress.Start: > 0 } && !m.IsAbstract && !m.ContainsGenericParameters)
                .Take(1500)
                .ToHashSet();

            var pipeline = new ManagedRecoveryPipeline(model);
            var summary = pipeline.Run(methodFilter: selected.Contains);

            Check(
                summary.FailedCount == 0
                    && summary.CompleteCount > 500
                    && summary.Outcomes.Length == selected.Count
                    && summary.Outcomes.Where(static o => o.Status == MethodPipelineStatus.Complete).All(static o => o.Body is not null),
                $"Sample Wasm CIL pipeline validated {selected.Count} methods ({summary.CompleteCount} Complete, {summary.PartialCount} Partial, {summary.UnsupportedCount} Unsupported, 0 Failed)"
            );
        }
    }

    private delegate ReadOnlySpan<int> SpanSliceKernel(ReadOnlySpan<int> source, int start, int length);

    private sealed class RuntimeCorLibResolver(ModuleDef module) : IAssemblyModuleResolver
    {
        public ModuleDef Module => module;
        public Dictionary<TypeInfo, TypeDef> Definitions { get; } = [];
        public Dictionary<MethodBase, IMethod> Methods { get; } = [];

        public TypeSig ResolveTypeSig(TypeInfo type) =>
            Definitions.TryGetValue(type, out var defined)
                ? type.IsValueType
                    ? new ValueTypeSig(defined)
                    : new ClassSig(defined)
                : type is { IsGenericMethodParameter: true }
                    ? new GenericMVar((uint)type.GenericParameterPosition)
                    : type is { IsByRef: true }
                        ? new ByRefSig(ResolveTypeSig(type.ElementType))
                        : type is { IsPointer: true }
                            ? new PtrSig(ResolveTypeSig(type.ElementType))
                            : type is { IsArray: true }
                                ? new SZArraySig(ResolveTypeSig(type.ElementType))
                                : type is { IsGenericType: true } && type.GetGenericTypeDefinition().FullName == "System.ReadOnlySpan`1"
                                    ? new GenericInstSig(
                                        new ValueTypeSig(module.Import(typeof(ReadOnlySpan<>))),
                                        type.GetGenericArguments().Select(ResolveTypeSig).ToArray()
                                    )
                                    : type?.FullName switch
                                    {
                                        "System.Void" => module.CorLibTypes.Void,
                                        "System.Boolean" => module.CorLibTypes.Boolean,
                                        "System.Byte" => module.CorLibTypes.Byte,
                                        "System.Int16" => module.CorLibTypes.Int16,
                                        "System.Int32" => module.CorLibTypes.Int32,
                                        "System.Int64" => module.CorLibTypes.Int64,
                                        "System.Single" => module.CorLibTypes.Single,
                                        "System.Double" => module.CorLibTypes.Double,
                                        "System.String" => module.CorLibTypes.String,
                                        "System.IntPtr" => module.CorLibTypes.IntPtr,
                                        _ => module.CorLibTypes.Object,
                                    };

        public TypeSig ResolveTypeSig(ITypeDefOrRef typeToken) => typeToken?.ToTypeSig();

        public ITypeDefOrRef ResolveType(TypeInfo type) => ResolveTypeSig(type).ToTypeDefOrRef();

        public IField ResolveField(FieldInfo field) => Definitions[field.DeclaringType].Fields.Single(f => f.Name == field.Name);

        public IMethod ResolveMethod(MethodBase method)
        {
            if (Methods.TryGetValue(method, out var defined))
                return defined;
            if (method.Name != "Slice" || method.DeclaringType.GetGenericTypeDefinition().FullName != "System.ReadOnlySpan`1")
                throw new NotSupportedException();
            var returnType = new GenericInstSig(new ValueTypeSig(module.Import(typeof(ReadOnlySpan<>))), new GenericVar(0));
            return new MemberRefUser(
                module,
                method.Name,
                MethodSig.CreateInstance(returnType, module.CorLibTypes.Int32, module.CorLibTypes.Int32),
                ResolveType(method.DeclaringType)
            );
        }

        public TypeSig TryGetEnumUnderlyingTypeSig(ITypeDefOrRef type) => null;

        public CilBody CreateUnsupportedBody(string reason)
        {
            var exType = new TypeRefUser(module, "System", "NotSupportedException", module.CorLibTypes.AssemblyRef);
            var ctor = new MemberRefUser(module, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), exType);
            return new CilBody
            {
                MaxStack = 1,
                Instructions =
                {
                    OpCodes.Ldstr.ToInstruction(reason ?? string.Empty),
                    OpCodes.Newobj.ToInstruction(ctor),
                    OpCodes.Throw.ToInstruction(),
                },
            };
        }
    }

    private static string FormatEmissionMessage(string message, EmissionResult emitted) =>
        emitted.Status == EmissionStatus.Emitted && emitted.Diagnostics.IsEmpty
            ? message
            : $"{message} ({emitted.Status}: {string.Join("; ", emitted.Diagnostics)})";
}
