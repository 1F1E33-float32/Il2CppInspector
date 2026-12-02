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

internal static class ManagedPipelineTests
{
    internal static void Run(string binaryPath, string metadataPath)
    {
        VerifyCilValidatorRejections();
        VerifyNumericAndControlFlowJitExecution();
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
        using var fixture = ManagedRecoveryTests.BuildFixture();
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
            bool generic = false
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

            var recovered = new RecoveredMethodBody(dummyMethodContext, ssaBody, retTypeInfo, managedParams.MoveToImmutable(), [], [.. valueTypes]);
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
            var (name, width, signed, nativeType, managedType, signature) in new[]
            {
                ("WideSigned16", 2, true, IrType.Int32, int32Info, (TypeSig)module.CorLibTypes.Int32),
                ("WideUnsigned32", 4, false, IrType.Int64, int64Info, (TypeSig)module.CorLibTypes.Int64),
                ("WideFloat64", 8, false, IrType.Float64, model.TypesByFullName["System.Double"], (TypeSig)module.CorLibTypes.Double),
            }
        )
        {
            var array = new IrValue(0, IrType.Int32);
            var index = new IrValue(1, IrType.Int32);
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
                            new IrNumeric(1, IrNumericOperation.Add, [array, index], pointer),
                            new IrLoad(2, new(0, (uint)fixture.Recovery.Layout.ArrayHeaderSize, 0, width, signed), pointer, result),
                        ],
                        new IrReturn(3, [result])
                    ),
                ],
                4
            );
            var parameters = ImmutableArray.Create(new ManagedParameter(0, false, rawBytes, array), new ManagedParameter(1, false, int32Info, index));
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
            EmitKernel(
                name,
                managedType,
                signature,
                [(rawBytes, new SZArraySig(module.CorLibTypes.Byte)), (int32Info, module.CorLibTypes.Int32)],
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

        using var peStream = new MemoryStream();
        module.Write(peStream);
        peStream.Position = 0;

        var alc = new AssemblyLoadContext("ManagedPipelineJitTest", isCollectible: true);
        try
        {
            var loadedAsm = alc.LoadFromStream(peStream);
            var jitType = loadedAsm.GetType("Demo.JitKernels", throwOnError: true);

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
        using var fixture = ManagedRecoveryTests.BuildFixture();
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

    private sealed class RuntimeCorLibResolver(ModuleDef module) : IAssemblyModuleResolver
    {
        public ModuleDef Module => module;

        public TypeSig ResolveTypeSig(TypeInfo type) =>
            type is { IsGenericMethodParameter: true } ? new GenericMVar((uint)type.GenericParameterPosition)
            : type is { IsByRef: true } ? new ByRefSig(ResolveTypeSig(type.ElementType))
            : type is { IsArray: true } ? new SZArraySig(ResolveTypeSig(type.ElementType))
            : type?.FullName switch
            {
                "System.Void" => module.CorLibTypes.Void,
                "System.Boolean" => module.CorLibTypes.Boolean,
                "System.Byte" => module.CorLibTypes.Byte,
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

        public IField ResolveField(FieldInfo field) => throw new NotSupportedException();

        public IMethod ResolveMethod(MethodBase method) => throw new NotSupportedException();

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
}
