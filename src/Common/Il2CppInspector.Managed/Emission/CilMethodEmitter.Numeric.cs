using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Emission;

public sealed partial class CilMethodEmitter
{
    private sealed partial class EmissionSession
    {
        private TypeSig EmitConstant(IrConstant constant)
        {
            switch (constant.Result.Type)
            {
                case IrType.Int32:
                    EmitLdcI4(unchecked((int)constant.Bits));
                    return _module.CorLibTypes.Int32;

                case IrType.Int64:
                    EmitLdcI8(unchecked((long)constant.Bits));
                    return _module.CorLibTypes.Int64;

                case IrType.Float32:
                    Emit(OpCodes.Ldc_R4, BitConverter.UInt32BitsToSingle((uint)constant.Bits));
                    return _module.CorLibTypes.Single;

                case IrType.Float64:
                    Emit(OpCodes.Ldc_R8, BitConverter.UInt64BitsToDouble(constant.Bits));
                    return _module.CorLibTypes.Double;

                case IrType.ExternalReference:
                case IrType.FunctionReference:
                    Emit(OpCodes.Ldnull);
                    return _module.CorLibTypes.Object;

                default:
                    throw Abort(EmissionStatus.Unsupported, constant.Address, $"Unsupported constant IR type '{constant.Result.Type}'.");
            }
        }

        private TypeSig EmitNumeric(IrNumeric numeric)
        {
            var op = numeric.Operation;
            var addr = numeric.Address;

            switch (op)
            {
                case IrNumericOperation.EqualZero:
                    return EmitEqualZero(numeric.Inputs[0], addr);

                case IrNumericOperation.Equal:
                case IrNumericOperation.NotEqual:
                    return EmitEqualityComparison(numeric.Inputs[0], numeric.Inputs[1], op == IrNumericOperation.Equal, addr);

                case IrNumericOperation.LessSigned:
                case IrNumericOperation.LessUnsigned:
                case IrNumericOperation.GreaterSigned:
                case IrNumericOperation.GreaterUnsigned:
                case IrNumericOperation.LessOrEqualSigned:
                case IrNumericOperation.LessOrEqualUnsigned:
                case IrNumericOperation.GreaterOrEqualSigned:
                case IrNumericOperation.GreaterOrEqualUnsigned:
                    return EmitIntegerComparison(op, numeric.Inputs[0], numeric.Inputs[1], addr);

                case IrNumericOperation.LessFloat:
                case IrNumericOperation.GreaterFloat:
                case IrNumericOperation.LessOrEqualFloat:
                case IrNumericOperation.GreaterOrEqualFloat:
                    return EmitFloatComparison(op, numeric.Inputs[0], numeric.Inputs[1], addr);

                case IrNumericOperation.Add:
                case IrNumericOperation.Subtract:
                    return EmitAddOrSubtract(op, numeric.Inputs[0], numeric.Inputs[1], numeric.Result.Type, addr);

                case IrNumericOperation.Multiply:
                case IrNumericOperation.DivideSigned:
                case IrNumericOperation.DivideUnsigned:
                case IrNumericOperation.DivideFloat:
                case IrNumericOperation.RemainderSigned:
                case IrNumericOperation.RemainderUnsigned:
                case IrNumericOperation.And:
                case IrNumericOperation.Or:
                case IrNumericOperation.Xor:
                {
                    var operandSig = DefaultIrTypeSig(numeric.Result.Type);
                    PushValueAs(numeric.Inputs[0], operandSig, addr);
                    PushValueAs(numeric.Inputs[1], operandSig, addr);
                    Emit(
                        op switch
                        {
                            IrNumericOperation.Multiply => OpCodes.Mul,
                            IrNumericOperation.DivideSigned or IrNumericOperation.DivideFloat => OpCodes.Div,
                            IrNumericOperation.DivideUnsigned => OpCodes.Div_Un,
                            IrNumericOperation.RemainderSigned => OpCodes.Rem,
                            IrNumericOperation.RemainderUnsigned => OpCodes.Rem_Un,
                            IrNumericOperation.And => OpCodes.And,
                            IrNumericOperation.Or => OpCodes.Or,
                            _ => OpCodes.Xor,
                        }
                    );
                    return operandSig;
                }

                case IrNumericOperation.ShiftLeft:
                case IrNumericOperation.ShiftRightSigned:
                case IrNumericOperation.ShiftRightUnsigned:
                {
                    var is64 = numeric.Result.Type == IrType.Int64;
                    var valSig = is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
                    PushValueAs(numeric.Inputs[0], valSig, addr);
                    PushValueAs(numeric.Inputs[1], _module.CorLibTypes.Int32, addr);
                    EmitLdcI4(is64 ? 63 : 31);
                    Emit(OpCodes.And);
                    Emit(
                        op switch
                        {
                            IrNumericOperation.ShiftLeft => OpCodes.Shl,
                            IrNumericOperation.ShiftRightSigned => OpCodes.Shr,
                            _ => OpCodes.Shr_Un,
                        }
                    );
                    return valSig;
                }

                case IrNumericOperation.RotateLeft:
                case IrNumericOperation.RotateRight:
                    return EmitRotate(
                        numeric.Inputs[0],
                        numeric.Inputs[1],
                        numeric.Result.Type == IrType.Int64,
                        op == IrNumericOperation.RotateLeft,
                        addr
                    );

                case IrNumericOperation.PopulationCount:
                    return EmitPopulationCount(numeric.Inputs[0], numeric.Result.Type == IrType.Int64, addr);

                case IrNumericOperation.CountLeadingZeros:
                    return EmitCountLeadingZeros(numeric.Inputs[0], numeric.Result.Type == IrType.Int64, addr);

                case IrNumericOperation.CountTrailingZeros:
                    return EmitCountTrailingZeros(numeric.Inputs[0], numeric.Result.Type == IrType.Int64, addr);

                case IrNumericOperation.Negate:
                {
                    var sig = DefaultIrTypeSig(numeric.Result.Type);
                    PushValueAs(numeric.Inputs[0], sig, addr);
                    Emit(OpCodes.Neg);
                    return sig;
                }

                case IrNumericOperation.Abs:
                case IrNumericOperation.Ceiling:
                case IrNumericOperation.Floor:
                case IrNumericOperation.TruncateFloat:
                case IrNumericOperation.NearestEven:
                case IrNumericOperation.SquareRoot:
                    return EmitUnaryMathCall(op, numeric.Inputs[0], numeric.Result.Type, addr);

                case IrNumericOperation.Minimum:
                case IrNumericOperation.Maximum:
                    return EmitBinaryMathCall(op, numeric.Inputs[0], numeric.Inputs[1], numeric.Result.Type, addr);

                case IrNumericOperation.CopySign:
                    return EmitCopySign(numeric.Inputs[0], numeric.Inputs[1], numeric.Result.Type == IrType.Float64, addr);

                case IrNumericOperation.Wrap:
                    PushValueAs(numeric.Inputs[0], _module.CorLibTypes.Int64, addr);
                    Emit(OpCodes.Conv_I4);
                    return _module.CorLibTypes.Int32;

                case IrNumericOperation.ExtendSigned:
                    PushValueAs(numeric.Inputs[0], _module.CorLibTypes.Int32, addr);
                    Emit(OpCodes.Conv_I8);
                    return _module.CorLibTypes.Int64;

                case IrNumericOperation.ExtendUnsigned:
                    PushValueAs(numeric.Inputs[0], _module.CorLibTypes.Int32, addr);
                    Emit(OpCodes.Conv_U8);
                    return _module.CorLibTypes.Int64;

                case IrNumericOperation.SignExtend8:
                {
                    var is64 = numeric.Result.Type == IrType.Int64;
                    PushValueAs(numeric.Inputs[0], is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32, addr);
                    Emit(OpCodes.Conv_I1);
                    if (is64)
                        Emit(OpCodes.Conv_I8);
                    return is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
                }

                case IrNumericOperation.SignExtend16:
                {
                    var is64 = numeric.Result.Type == IrType.Int64;
                    PushValueAs(numeric.Inputs[0], is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32, addr);
                    Emit(OpCodes.Conv_I2);
                    if (is64)
                        Emit(OpCodes.Conv_I8);
                    return is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
                }

                case IrNumericOperation.SignExtend32:
                    PushValueAs(numeric.Inputs[0], _module.CorLibTypes.Int64, addr);
                    Emit(OpCodes.Conv_I4);
                    Emit(OpCodes.Conv_I8);
                    return _module.CorLibTypes.Int64;

                case IrNumericOperation.Demote:
                    PushValueAs(numeric.Inputs[0], _module.CorLibTypes.Double, addr);
                    Emit(OpCodes.Conv_R4);
                    return _module.CorLibTypes.Single;

                case IrNumericOperation.Promote:
                    PushValueAs(numeric.Inputs[0], _module.CorLibTypes.Single, addr);
                    Emit(OpCodes.Conv_R8);
                    return _module.CorLibTypes.Double;

                case IrNumericOperation.ConvertSigned:
                {
                    var inSig = DefaultIrTypeSig(numeric.Inputs[0].Type);
                    PushValueAs(numeric.Inputs[0], inSig, addr);
                    var isF64 = numeric.Result.Type == IrType.Float64;
                    Emit(isF64 ? OpCodes.Conv_R8 : OpCodes.Conv_R4);
                    return isF64 ? _module.CorLibTypes.Double : _module.CorLibTypes.Single;
                }

                case IrNumericOperation.ConvertUnsigned:
                {
                    var in64 = numeric.Inputs[0].Type == IrType.Int64;
                    var out64 = numeric.Result.Type == IrType.Float64;
                    PushValueAs(numeric.Inputs[0], in64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32, addr);
                    if (!in64)
                        Emit(OpCodes.Conv_U8);
                    else
                        Emit(OpCodes.Conv_R_Un);
                    Emit(out64 ? OpCodes.Conv_R8 : OpCodes.Conv_R4);
                    return out64 ? _module.CorLibTypes.Double : _module.CorLibTypes.Single;
                }

                case IrNumericOperation.TruncateSigned:
                {
                    var inSig = DefaultIrTypeSig(numeric.Inputs[0].Type);
                    var out64 = numeric.Result.Type == IrType.Int64;
                    PushValueAs(numeric.Inputs[0], inSig, addr);
                    Emit(out64 ? OpCodes.Conv_Ovf_I8 : OpCodes.Conv_Ovf_I4);
                    return out64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
                }

                case IrNumericOperation.TruncateUnsigned:
                {
                    var inSig = DefaultIrTypeSig(numeric.Inputs[0].Type);
                    var out64 = numeric.Result.Type == IrType.Int64;
                    PushValueAs(numeric.Inputs[0], inSig, addr);
                    Emit(out64 ? OpCodes.Conv_Ovf_U8 : OpCodes.Conv_Ovf_U4);
                    return out64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
                }

                case IrNumericOperation.SaturatingTruncateSigned:
                case IrNumericOperation.SaturatingTruncateUnsigned:
                    return EmitSaturatingFloatToInt(
                        numeric.Inputs[0],
                        numeric.Result.Type == IrType.Int64,
                        op == IrNumericOperation.SaturatingTruncateSigned,
                        addr
                    );

                case IrNumericOperation.Reinterpret:
                    return EmitReinterpret(numeric.Inputs[0], numeric.Result.Type, addr);

                default:
                    throw Abort(EmissionStatus.Unsupported, addr, $"Unsupported numeric operation '{op}'.");
            }
        }

        private TypeSig EmitEqualZero(IrValue input, ulong address)
        {
            var sig = PushValue(input);
            var slot = CilBodyValidator.ClassifyTypeSig(sig, _resolver);
            switch (slot.Kind)
            {
                case CilBodyValidator.StackSlotKind.Object:
                case CilBodyValidator.StackSlotKind.Null:
                    Emit(OpCodes.Ldnull);
                    Emit(OpCodes.Ceq);
                    break;

                case CilBodyValidator.StackSlotKind.GenericParam:
                    Emit(OpCodes.Box, sig.ToTypeDefOrRef());
                    Emit(OpCodes.Ldnull);
                    Emit(OpCodes.Ceq);
                    break;

                case CilBodyValidator.StackSlotKind.I8:
                    EmitLdcI8(0);
                    Emit(OpCodes.Ceq);
                    break;

                case CilBodyValidator.StackSlotKind.NativeInt:
                case CilBodyValidator.StackSlotKind.ByRef:
                    EmitLdcI4(0);
                    Emit(OpCodes.Conv_U);
                    Emit(OpCodes.Ceq);
                    break;

                case CilBodyValidator.StackSlotKind.ValueType:
                    if (
                        TryUnwrapSingleScalarField(sig, CilBodyValidator.StackSlot.Object, out var objFieldSig)
                        && CilBodyValidator.ClassifyTypeSig(objFieldSig, _resolver).Kind
                            is CilBodyValidator.StackSlotKind.Object
                                or CilBodyValidator.StackSlotKind.GenericParam
                    )
                    {
                        if (objFieldSig.ElementType is ElementType.Var or ElementType.MVar)
                            Emit(OpCodes.Box, objFieldSig.ToTypeDefOrRef());
                        Emit(OpCodes.Ldnull);
                        Emit(OpCodes.Ceq);
                    }
                    else if (TryGetUnmanagedValueTypeSize(sig, out var vtBytes) && vtBytes == 8)
                    {
                        CoerceStackTop(sig, _module.CorLibTypes.Int64, address);
                        EmitLdcI8(0);
                        Emit(OpCodes.Ceq);
                    }
                    else
                    {
                        CoerceStackTop(sig, _module.CorLibTypes.Int32, address);
                        EmitLdcI4(0);
                        Emit(OpCodes.Ceq);
                    }
                    break;

                default:
                    CoerceStackTop(sig, _module.CorLibTypes.Int32, address);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
            }
            return _module.CorLibTypes.Int32;
        }

        private bool IsReferenceLikeValue(ManagedValueType vt)
        {
            if (vt.Kind is ManagedValueKind.ObjectReference or ManagedValueKind.Null)
                return true;
            if (vt.Kind != ManagedValueKind.Value || vt.Type is null)
                return false;
            var structSig = _resolver.ResolveTypeSig(vt.Type);
            return CanWrapIntoSingleScalarField(CilBodyValidator.StackSlot.Object, structSig);
        }

        private TypeSig EmitEqualityComparison(IrValue left, IrValue right, bool equal, ulong address)
        {
            var leftType = GetManagedType(left);
            var rightType = GetManagedType(right);
            if (IsReferenceLikeValue(leftType) || IsReferenceLikeValue(rightType))
            {
                PushValueAs(left, _module.CorLibTypes.Object, address);
                PushValueAs(right, _module.CorLibTypes.Object, address);
            }
            else if (
                leftType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                && rightType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
            )
            {
                _ = PushValue(left);
                _ = PushValue(right);
            }
            else if (
                leftType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                || rightType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
            )
            {
                PushValueAs(left, _module.CorLibTypes.UIntPtr, address);
                PushValueAs(right, _module.CorLibTypes.UIntPtr, address);
            }
            else
            {
                var commonSig = DefaultIrTypeSig(left.Type);
                PushValueAs(left, commonSig, address);
                PushValueAs(right, commonSig, address);
            }

            Emit(OpCodes.Ceq);
            if (!equal)
            {
                EmitLdcI4(0);
                Emit(OpCodes.Ceq);
            }
            return _module.CorLibTypes.Int32;
        }

        private TypeSig EmitIntegerComparison(IrNumericOperation op, IrValue left, IrValue right, ulong address)
        {
            var leftType = GetManagedType(left);
            var rightType = GetManagedType(right);

            // LLVM frequently lowers `obj != null` / `obj == null` into unsigned zero comparisons (`obj >u 0`, `0 <u obj`, `obj <=u 0`).
            var leftIsObj = IsReferenceLikeValue(leftType);
            var rightIsObj = IsReferenceLikeValue(rightType);
            if (leftIsObj && IsZeroConstant(right))
            {
                return EmitObjectUnsignedZeroComparison(left, op, objOnLeft: true, address);
            }
            if (rightIsObj && IsZeroConstant(left))
            {
                return EmitObjectUnsignedZeroComparison(right, op, objOnLeft: false, address);
            }

            var isByRefCmp =
                leftType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress
                || rightType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
            var scalarSig =
                isByRefCmp ? _module.CorLibTypes.UIntPtr
                : left.Type == IrType.Int64 ? _module.CorLibTypes.Int64
                : _module.CorLibTypes.Int32;
            PushValueAs(left, scalarSig, address);
            PushValueAs(right, scalarSig, address);

            switch (op)
            {
                case IrNumericOperation.LessSigned:
                    Emit(OpCodes.Clt);
                    break;
                case IrNumericOperation.LessUnsigned:
                    Emit(OpCodes.Clt_Un);
                    break;
                case IrNumericOperation.GreaterSigned:
                    Emit(OpCodes.Cgt);
                    break;
                case IrNumericOperation.GreaterUnsigned:
                    Emit(OpCodes.Cgt_Un);
                    break;
                case IrNumericOperation.LessOrEqualSigned:
                    Emit(OpCodes.Cgt);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
                case IrNumericOperation.LessOrEqualUnsigned:
                    Emit(OpCodes.Cgt_Un);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
                case IrNumericOperation.GreaterOrEqualSigned:
                    Emit(OpCodes.Clt);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
                case IrNumericOperation.GreaterOrEqualUnsigned:
                    Emit(OpCodes.Clt_Un);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
            }
            return _module.CorLibTypes.Int32;
        }

        private TypeSig EmitObjectUnsignedZeroComparison(IrValue objVal, IrNumericOperation op, bool objOnLeft, ulong address)
        {
            // Normalize `0 <op> obj` into `obj <flippedOp> 0`.
            var normalized = objOnLeft
                ? op
                : op switch
                {
                    IrNumericOperation.LessUnsigned => IrNumericOperation.GreaterUnsigned,
                    IrNumericOperation.GreaterUnsigned => IrNumericOperation.LessUnsigned,
                    IrNumericOperation.LessOrEqualUnsigned => IrNumericOperation.GreaterOrEqualUnsigned,
                    IrNumericOperation.GreaterOrEqualUnsigned => IrNumericOperation.LessOrEqualUnsigned,
                    _ => op,
                };

            switch (normalized)
            {
                case IrNumericOperation.GreaterUnsigned:
                    PushValueAs(objVal, _module.CorLibTypes.Object, address);
                    Emit(OpCodes.Ldnull);
                    Emit(OpCodes.Cgt_Un);
                    return _module.CorLibTypes.Int32;

                case IrNumericOperation.LessOrEqualUnsigned:
                    PushValueAs(objVal, _module.CorLibTypes.Object, address);
                    Emit(OpCodes.Ldnull);
                    Emit(OpCodes.Ceq);
                    return _module.CorLibTypes.Int32;

                case IrNumericOperation.LessUnsigned:
                    PushValueAs(objVal, _module.CorLibTypes.Object, address);
                    Emit(OpCodes.Pop);
                    EmitLdcI4(0);
                    return _module.CorLibTypes.Int32;

                case IrNumericOperation.GreaterOrEqualUnsigned:
                    PushValueAs(objVal, _module.CorLibTypes.Object, address);
                    Emit(OpCodes.Pop);
                    EmitLdcI4(1);
                    return _module.CorLibTypes.Int32;

                default:
                    throw Abort(EmissionStatus.Unsupported, address, $"Cannot apply '{op}' to an object reference.");
            }
        }

        private TypeSig EmitFloatComparison(IrNumericOperation op, IrValue left, IrValue right, ulong address)
        {
            var floatSig = left.Type == IrType.Float64 ? _module.CorLibTypes.Double : _module.CorLibTypes.Single;
            PushValueAs(left, floatSig, address);
            PushValueAs(right, floatSig, address);
            switch (op)
            {
                case IrNumericOperation.LessFloat:
                    Emit(OpCodes.Clt);
                    break;
                case IrNumericOperation.GreaterFloat:
                    Emit(OpCodes.Cgt);
                    break;
                case IrNumericOperation.LessOrEqualFloat:
                    // Unordered NaN produces 1 from cgt.un, so negating yields 0 on NaN as required by IEEE-754.
                    Emit(OpCodes.Cgt_Un);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
                case IrNumericOperation.GreaterOrEqualFloat:
                    Emit(OpCodes.Clt_Un);
                    EmitLdcI4(0);
                    Emit(OpCodes.Ceq);
                    break;
            }
            return _module.CorLibTypes.Int32;
        }

        private TypeSig EmitAddOrSubtract(IrNumericOperation op, IrValue left, IrValue right, IrType resultType, ulong address)
        {
            var leftVt = GetManagedType(left);
            var rightVt = GetManagedType(right);
            if (
                leftVt is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
                || rightVt is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
            )
            {
                PushValueAs(left, _module.CorLibTypes.IntPtr, address);
                PushValueAs(right, _module.CorLibTypes.IntPtr, address);
                Emit(op == IrNumericOperation.Add ? OpCodes.Add : OpCodes.Sub);
                return _module.CorLibTypes.IntPtr;
            }
            var leftByRef = leftVt.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
            var rightByRef = rightVt.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;

            if ((leftByRef || rightByRef) && op == IrNumericOperation.Subtract)
            {
                if (leftByRef && !rightByRef)
                {
                    var ptrSig = PushValue(left);
                    PushValueAs(right, _module.CorLibTypes.Int32, address);
                    Emit(OpCodes.Sub);
                    return ptrSig;
                }
                PushValueAs(left, _module.CorLibTypes.IntPtr, address);
                PushValueAs(right, _module.CorLibTypes.IntPtr, address);
                Emit(OpCodes.Sub);
                return _module.CorLibTypes.IntPtr;
            }
            if (leftByRef && !rightByRef)
            {
                var ptrSig = PushValue(left);
                PushValueAs(right, _module.CorLibTypes.Int32, address);
                Emit(OpCodes.Add);
                return ptrSig;
            }
            if (!leftByRef && rightByRef && op == IrNumericOperation.Add)
            {
                PushValueAs(left, _module.CorLibTypes.Int32, address);
                var ptrSig = PushValue(right);
                Emit(OpCodes.Add);
                return ptrSig;
            }

            var sig = DefaultIrTypeSig(resultType);
            PushValueAs(left, sig, address);
            PushValueAs(right, sig, address);
            Emit(op == IrNumericOperation.Add ? OpCodes.Add : OpCodes.Sub);
            return sig;
        }

        private TypeSig EmitRotate(IrValue value, IrValue shift, bool is64, bool left, ulong address)
        {
            var valSig = is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
            var mask = is64 ? 63 : 31;
            var width = is64 ? 64 : 32;

            var vLoc = RentScratchLocal(valSig);
            var kLoc = RentScratchLocal(_module.CorLibTypes.Int32);

            PushValueAs(value, valSig, address);
            Emit(OpCodes.Stloc, vLoc);

            PushValueAs(shift, _module.CorLibTypes.Int32, address);
            EmitLdcI4(mask);
            Emit(OpCodes.And);
            Emit(OpCodes.Stloc, kLoc);

            Emit(OpCodes.Ldloc, vLoc);
            Emit(OpCodes.Ldloc, kLoc);
            Emit(left ? OpCodes.Shl : OpCodes.Shr_Un);

            Emit(OpCodes.Ldloc, vLoc);
            EmitLdcI4(width);
            Emit(OpCodes.Ldloc, kLoc);
            Emit(OpCodes.Sub);
            EmitLdcI4(mask);
            Emit(OpCodes.And);
            Emit(left ? OpCodes.Shr_Un : OpCodes.Shl);

            Emit(OpCodes.Or);

            ReleaseScratchLocal(kLoc);
            ReleaseScratchLocal(vLoc);
            return valSig;
        }

        private TypeSig EmitPopulationCount(IrValue input, bool is64, ulong address)
        {
            if (!is64)
            {
                PushValueAs(input, _module.CorLibTypes.Int32, address);
                EmitPopCount32OnStack();
                return _module.CorLibTypes.Int32;
            }

            var v64 = RentScratchLocal(_module.CorLibTypes.Int64);
            PushValueAs(input, _module.CorLibTypes.Int64, address);
            Emit(OpCodes.Stloc, v64);

            Emit(OpCodes.Ldloc, v64);
            Emit(OpCodes.Conv_I4);
            EmitPopCount32OnStack();

            Emit(OpCodes.Ldloc, v64);
            EmitLdcI4(32);
            Emit(OpCodes.Shr_Un);
            Emit(OpCodes.Conv_I4);
            EmitPopCount32OnStack();

            Emit(OpCodes.Add);
            Emit(OpCodes.Conv_I8);
            ReleaseScratchLocal(v64);
            return _module.CorLibTypes.Int64;
        }

        private void EmitPopCount32OnStack()
        {
            var v = RentScratchLocal(_module.CorLibTypes.Int32);
            Emit(OpCodes.Stloc, v);

            // v = v - ((v >>> 1) & 0x55555555)
            Emit(OpCodes.Ldloc, v);
            Emit(OpCodes.Ldloc, v);
            EmitLdcI4(1);
            Emit(OpCodes.Shr_Un);
            EmitLdcI4(0x55555555);
            Emit(OpCodes.And);
            Emit(OpCodes.Sub);
            Emit(OpCodes.Stloc, v);

            // v = (v & 0x33333333) + ((v >>> 2) & 0x33333333)
            Emit(OpCodes.Ldloc, v);
            EmitLdcI4(0x33333333);
            Emit(OpCodes.And);
            Emit(OpCodes.Ldloc, v);
            EmitLdcI4(2);
            Emit(OpCodes.Shr_Un);
            EmitLdcI4(0x33333333);
            Emit(OpCodes.And);
            Emit(OpCodes.Add);
            Emit(OpCodes.Stloc, v);

            // (((v + (v >>> 4)) & 0x0F0F0F0F) * 0x01010101) >>> 24
            Emit(OpCodes.Ldloc, v);
            Emit(OpCodes.Ldloc, v);
            EmitLdcI4(4);
            Emit(OpCodes.Shr_Un);
            Emit(OpCodes.Add);
            EmitLdcI4(0x0F0F0F0F);
            Emit(OpCodes.And);
            EmitLdcI4(0x01010101);
            Emit(OpCodes.Mul);
            EmitLdcI4(24);
            Emit(OpCodes.Shr_Un);

            ReleaseScratchLocal(v);
        }

        private TypeSig EmitCountLeadingZeros(IrValue input, bool is64, ulong address)
        {
            var sig = is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
            var v = RentScratchLocal(sig);
            PushValueAs(input, sig, address);
            Emit(OpCodes.Stloc, v);

            int[] shifts = is64 ? [1, 2, 4, 8, 16, 32] : [1, 2, 4, 8, 16];
            foreach (var s in shifts)
            {
                Emit(OpCodes.Ldloc, v);
                Emit(OpCodes.Ldloc, v);
                EmitLdcI4(s);
                Emit(OpCodes.Shr_Un);
                Emit(OpCodes.Or);
                Emit(OpCodes.Stloc, v);
            }

            if (is64)
            {
                EmitLdcI8(64);
                Emit(OpCodes.Ldloc, v);
                Emit(OpCodes.Conv_I4);
                EmitPopCount32OnStack();
                Emit(OpCodes.Ldloc, v);
                EmitLdcI4(32);
                Emit(OpCodes.Shr_Un);
                Emit(OpCodes.Conv_I4);
                EmitPopCount32OnStack();
                Emit(OpCodes.Add);
                Emit(OpCodes.Conv_I8);
                Emit(OpCodes.Sub);
            }
            else
            {
                EmitLdcI4(32);
                Emit(OpCodes.Ldloc, v);
                EmitPopCount32OnStack();
                Emit(OpCodes.Sub);
            }

            ReleaseScratchLocal(v);
            return sig;
        }

        private TypeSig EmitCountTrailingZeros(IrValue input, bool is64, ulong address)
        {
            // Branchless identity exact for all inputs including 0: ctz(v) = popcnt((v & -v) - 1).
            var sig = is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;
            var v = RentScratchLocal(sig);
            PushValueAs(input, sig, address);
            Emit(OpCodes.Stloc, v);

            Emit(OpCodes.Ldloc, v);
            Emit(OpCodes.Ldloc, v);
            Emit(OpCodes.Neg);
            Emit(OpCodes.And);
            if (is64)
                EmitLdcI8(1);
            else
                EmitLdcI4(1);
            Emit(OpCodes.Sub);

            if (is64)
            {
                Emit(OpCodes.Stloc, v);
                Emit(OpCodes.Ldloc, v);
                Emit(OpCodes.Conv_I4);
                EmitPopCount32OnStack();
                Emit(OpCodes.Ldloc, v);
                EmitLdcI4(32);
                Emit(OpCodes.Shr_Un);
                Emit(OpCodes.Conv_I4);
                EmitPopCount32OnStack();
                Emit(OpCodes.Add);
                Emit(OpCodes.Conv_I8);
            }
            else
            {
                EmitPopCount32OnStack();
            }

            ReleaseScratchLocal(v);
            return sig;
        }

        private TypeSig EmitUnaryMathCall(IrNumericOperation op, IrValue input, IrType resultType, ulong address)
        {
            var isF32 = resultType == IrType.Float32;
            var methodName = op switch
            {
                IrNumericOperation.Abs => "Abs",
                IrNumericOperation.Ceiling => "Ceiling",
                IrNumericOperation.Floor => "Floor",
                IrNumericOperation.TruncateFloat => "Truncate",
                IrNumericOperation.NearestEven => "Round",
                _ => "Sqrt",
            };

            if (op == IrNumericOperation.Abs && isF32)
            {
                PushValueAs(input, _module.CorLibTypes.Single, address);
                Emit(OpCodes.Call, ResolveBclStaticMethod("System", "Math", "Abs", _module.CorLibTypes.Single, [_module.CorLibTypes.Single]));
                return _module.CorLibTypes.Single;
            }

            PushValueAs(input, _module.CorLibTypes.Double, address);
            Emit(OpCodes.Call, ResolveBclStaticMethod("System", "Math", methodName, _module.CorLibTypes.Double, [_module.CorLibTypes.Double]));
            if (isF32)
                Emit(OpCodes.Conv_R4);
            return isF32 ? _module.CorLibTypes.Single : _module.CorLibTypes.Double;
        }

        private TypeSig EmitBinaryMathCall(IrNumericOperation op, IrValue left, IrValue right, IrType resultType, ulong address)
        {
            var sig = resultType == IrType.Float32 ? _module.CorLibTypes.Single : _module.CorLibTypes.Double;
            var name = op == IrNumericOperation.Minimum ? "Min" : "Max";
            PushValueAs(left, sig, address);
            PushValueAs(right, sig, address);
            Emit(OpCodes.Call, ResolveBclStaticMethod("System", "Math", name, sig, [sig, sig]));
            return sig;
        }

        private TypeSig EmitCopySign(IrValue magnitude, IrValue sign, bool is64, ulong address)
        {
            var floatSig = is64 ? _module.CorLibTypes.Double : _module.CorLibTypes.Single;
            var intSig = is64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;

            var magF = RentScratchLocal(floatSig);
            var sgnF = RentScratchLocal(floatSig);
            var outI = RentScratchLocal(intSig);

            PushValueAs(magnitude, floatSig, address);
            Emit(OpCodes.Stloc, magF);
            PushValueAs(sign, floatSig, address);
            Emit(OpCodes.Stloc, sgnF);

            Emit(OpCodes.Ldloca, magF);
            Emit(is64 ? OpCodes.Ldind_I8 : OpCodes.Ldind_I4);
            if (is64)
                EmitLdcI8(0x7FFFFFFFFFFFFFFFL);
            else
                EmitLdcI4(0x7FFFFFFF);
            Emit(OpCodes.And);

            Emit(OpCodes.Ldloca, sgnF);
            Emit(is64 ? OpCodes.Ldind_I8 : OpCodes.Ldind_I4);
            if (is64)
                EmitLdcI8(unchecked((long)0x8000000000000000UL));
            else
                EmitLdcI4(unchecked((int)0x80000000u));
            Emit(OpCodes.And);

            Emit(OpCodes.Or);
            Emit(OpCodes.Stloc, outI);
            Emit(OpCodes.Ldloca, outI);
            Emit(is64 ? OpCodes.Ldind_R8 : OpCodes.Ldind_R4);

            ReleaseScratchLocal(outI);
            ReleaseScratchLocal(sgnF);
            ReleaseScratchLocal(magF);
            return floatSig;
        }

        private TypeSig EmitReinterpret(IrValue input, IrType resultType, ulong address)
        {
            var inSig = DefaultIrTypeSig(input.Type);
            var srcLoc = RentScratchLocal(inSig);
            PushValueAs(input, inSig, address);
            Emit(OpCodes.Stloc, srcLoc);
            Emit(OpCodes.Ldloca, srcLoc);
            switch (resultType)
            {
                case IrType.Int32:
                    Emit(OpCodes.Ldind_I4);
                    ReleaseScratchLocal(srcLoc);
                    return _module.CorLibTypes.Int32;

                case IrType.Int64:
                    Emit(OpCodes.Ldind_I8);
                    ReleaseScratchLocal(srcLoc);
                    return _module.CorLibTypes.Int64;

                case IrType.Float32:
                    Emit(OpCodes.Ldind_R4);
                    ReleaseScratchLocal(srcLoc);
                    return _module.CorLibTypes.Single;

                case IrType.Float64:
                    Emit(OpCodes.Ldind_R8);
                    ReleaseScratchLocal(srcLoc);
                    return _module.CorLibTypes.Double;

                default:
                    throw Abort(EmissionStatus.Unsupported, address, $"Unsupported reinterpret target '{resultType}'.");
            }
        }

        private TypeSig EmitSaturatingFloatToInt(IrValue input, bool out64, bool signed, ulong address)
        {
            var in64 = input.Type == IrType.Float64;
            var fSig = in64 ? _module.CorLibTypes.Double : _module.CorLibTypes.Single;
            var outSig = out64 ? _module.CorLibTypes.Int64 : _module.CorLibTypes.Int32;

            var fLoc = RentScratchLocal(fSig);
            var rLoc = RentScratchLocal(outSig);

            PushValueAs(input, fSig, address);
            Emit(OpCodes.Stloc, fLoc);

            var notNanLabel = OpCodes.Nop.ToInstruction();
            var checkLowLabel = OpCodes.Nop.ToInstruction();
            var convertLabel = OpCodes.Nop.ToInstruction();
            var endLabel = OpCodes.Nop.ToInstruction();

            // NaN -> 0
            Emit(OpCodes.Ldloc, fLoc);
            Emit(OpCodes.Ldloc, fLoc);
            Emit(OpCodes.Ceq);
            Emit(OpCodes.Brtrue, notNanLabel);
            if (out64)
                EmitLdcI8(0);
            else
                EmitLdcI4(0);
            Emit(OpCodes.Stloc, rLoc);
            Emit(OpCodes.Br, endLabel);

            var notNanStart = _code.Count;
            // Check upper saturation bound
            Emit(OpCodes.Ldloc, fLoc);
            if (in64)
            {
                var maxBound = (out64, signed) switch
                {
                    (false, true) => 2147483648.0,
                    (false, false) => 4294967296.0,
                    (true, true) => 9223372036854775808.0,
                    (true, false) => 18446744073709551616.0,
                };
                Emit(OpCodes.Ldc_R8, maxBound);
            }
            else
            {
                var maxBound = (out64, signed) switch
                {
                    (false, true) => 2147483648f,
                    (false, false) => 4294967296f,
                    (true, true) => 9223372036854775808f,
                    (true, false) => 18446744073709551616f,
                };
                Emit(OpCodes.Ldc_R4, maxBound);
            }
            Emit(OpCodes.Clt);
            Emit(OpCodes.Brtrue, checkLowLabel);
            if (out64)
                EmitLdcI8(signed ? long.MaxValue : -1L);
            else
                EmitLdcI4(signed ? int.MaxValue : -1);
            Emit(OpCodes.Stloc, rLoc);
            Emit(OpCodes.Br, endLabel);
            BindBlockLabel(notNanLabel, notNanStart);

            var lowStart = _code.Count;
            // Check lower saturation bound
            Emit(OpCodes.Ldloc, fLoc);
            if (in64)
            {
                var minBound = !signed ? 0.0 : (out64 ? -9223372036854775808.0 : -2147483648.0);
                Emit(OpCodes.Ldc_R8, minBound);
            }
            else
            {
                var minBound = !signed ? 0f : (out64 ? -9223372036854775808f : -2147483648f);
                Emit(OpCodes.Ldc_R4, minBound);
            }
            Emit(OpCodes.Cgt);
            Emit(OpCodes.Brtrue, convertLabel);
            if (out64)
                EmitLdcI8(signed ? long.MinValue : 0L);
            else
                EmitLdcI4(signed ? int.MinValue : 0);
            Emit(OpCodes.Stloc, rLoc);
            Emit(OpCodes.Br, endLabel);
            BindBlockLabel(checkLowLabel, lowStart);

            var convStart = _code.Count;
            Emit(OpCodes.Ldloc, fLoc);
            Emit(
                (out64, signed) switch
                {
                    (false, true) => OpCodes.Conv_I4,
                    (false, false) => OpCodes.Conv_U4,
                    (true, true) => OpCodes.Conv_I8,
                    (true, false) => OpCodes.Conv_U8,
                }
            );
            Emit(OpCodes.Stloc, rLoc);
            BindBlockLabel(convertLabel, convStart);

            var endStart = _code.Count;
            Emit(OpCodes.Ldloc, rLoc);
            BindBlockLabel(endLabel, endStart);

            ReleaseScratchLocal(rLoc);
            ReleaseScratchLocal(fLoc);
            return outSig;
        }
    }
}
