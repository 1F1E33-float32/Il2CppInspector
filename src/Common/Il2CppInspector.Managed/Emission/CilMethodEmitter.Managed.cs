using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Emission;

public sealed partial class CilMethodEmitter
{
    private sealed partial class EmissionSession
    {
        private void EmitVoidInstruction(IrInstruction instruction)
        {
            switch (instruction)
            {
                case IrLocalWrite lw:
                {
                    var dst = _loweredLocals[lw.Index];
                    PushValueAs(lw.Value, dst.Type, lw.Address);
                    Emit(OpCodes.Stloc, dst);
                    break;
                }

                case IrSlotStore ss:
                {
                    var slot = _segregatedSlotLocals[ss.SlotIndex];
                    PushValueAs(ss.Value, slot.Type, ss.Address);
                    Emit(OpCodes.Stloc, slot);
                    break;
                }

                case IrInitValue iv:
                    EmitAddressOperand(iv.TargetAddress, iv.ValueType, iv.Address);
                    Emit(OpCodes.Initobj, _resolver.ResolveType(iv.ValueType));
                    break;

                case IrMemoryFill fill:
                    EmitAddressOperand(fill.TargetAddress, null, fill.Address);
                    PushValueAs(fill.ByteValue, _module.CorLibTypes.Int32, fill.Address);
                    PushValueAs(fill.ByteCount, _module.CorLibTypes.UInt32, fill.Address);
                    Emit(OpCodes.Unaligned, (byte)1);
                    Emit(OpCodes.Initblk);
                    break;

                case IrMemoryCopy copy:
                    EmitMemoryCopy(copy);
                    break;

                case IrFieldStore fs:
                    EmitInstanceReceiverForFieldChain(fs.Instance, fs.FieldChain[0].DeclaringType, requireAddressForStruct: true, fs.Address);
                    for (var k = 0; k < fs.FieldChain.Length - 1; k++)
                        Emit(OpCodes.Ldflda, _resolver.ResolveField(fs.FieldChain[k]));
                    var lastField = fs.FieldChain[^1];
                    PushValueAs(fs.Value, _resolver.ResolveTypeSig(lastField.FieldType), fs.Address);
                    Emit(OpCodes.Stfld, _resolver.ResolveField(lastField));
                    break;

                case IrStaticFieldStore sfs:
                    if (sfs.FieldChain.Length == 1)
                    {
                        PushValueAs(sfs.Value, _resolver.ResolveTypeSig(sfs.FieldChain[0].FieldType), sfs.Address);
                        Emit(OpCodes.Stsfld, _resolver.ResolveField(sfs.FieldChain[0]));
                    }
                    else
                    {
                        Emit(OpCodes.Ldsflda, _resolver.ResolveField(sfs.FieldChain[0]));
                        for (var k = 1; k < sfs.FieldChain.Length - 1; k++)
                            Emit(OpCodes.Ldflda, _resolver.ResolveField(sfs.FieldChain[k]));
                        var leaf = sfs.FieldChain[^1];
                        PushValueAs(sfs.Value, _resolver.ResolveTypeSig(leaf.FieldType), sfs.Address);
                        Emit(OpCodes.Stfld, _resolver.ResolveField(leaf));
                    }
                    break;

                case IrIndirectStore ist:
                {
                    EmitAddressOperand(ist.AddressOperand, ist.ValueType, ist.Address);
                    var valSig = _resolver.ResolveTypeSig(ist.ValueType);
                    PushValueAs(ist.Value, valSig, ist.Address);
                    if (TrySelectStindOpcode(ist.ValueType, out var stind))
                        Emit(stind);
                    else
                        Emit(OpCodes.Stobj, _resolver.ResolveType(ist.ValueType));
                    break;
                }

                case IrArrayStore ast:
                {
                    PushValueAs(ast.Array, _module.CorLibTypes.Object, ast.Address);
                    PushValueAs(ast.Index, _module.CorLibTypes.Int32, ast.Address);
                    var elemSig = _resolver.ResolveTypeSig(ast.ElementType);
                    PushValueAs(ast.Value, elemSig, ast.Address);
                    if (TrySelectStelemOpcode(ast.ElementType, out var stelem))
                        Emit(stelem);
                    else
                        Emit(OpCodes.Stelem, _resolver.ResolveType(ast.ElementType));
                    break;
                }

                case IrRuntimeClassInit ci:
                {
                    Emit(OpCodes.Ldtoken, _resolver.ResolveType(ci.TargetType));
                    var handleSig = ResolveBclValueTypeSig("System", "RuntimeTypeHandle");
                    Emit(
                        OpCodes.Call,
                        ResolveBclStaticMethod(
                            "System.Runtime.CompilerServices",
                            "RuntimeHelpers",
                            "RunClassConstructor",
                            _module.CorLibTypes.Void,
                            [handleSig]
                        )
                    );
                    break;
                }

                case IrManagedCall call:
                    _ = EmitManagedCallCore(call, emitTailPrefix: false, discardNonVoidResult: true);
                    break;

                default:
                    throw Abort(EmissionStatus.Unsupported, instruction.Address, $"Unsupported void IR instruction '{instruction.GetType().Name}'.");
            }
        }

        private TypeSig EmitValueProducingInstruction(IrInstruction instruction)
        {
            switch (instruction)
            {
                case IrConstant c:
                    return EmitConstant(c);

                case IrNumeric n:
                    return EmitNumeric(n);

                case IrLocalRead lr:
                    if (lr.Index < (uint)_loweredLocals.Length && _loweredLocals[lr.Index] is { } loc)
                    {
                        Emit(OpCodes.Ldloc, loc);
                        return loc.Type;
                    }
                    if (lr.Index < (uint)_methodDef.Parameters.Count)
                    {
                        var param = _methodDef.Parameters[(int)lr.Index];
                        Emit(OpCodes.Ldarg, param);
                        return param.Type;
                    }
                    throw Abort(EmissionStatus.ValidationFailed, lr.Address, $"Local index {lr.Index} is out of range.");

                case IrSelect sel:
                {
                    var resSig = ResolveLocalTypeSig(GetManagedType(sel.Result), sel.Result.Type);
                    var rLoc = RentScratchLocal(resSig);
                    var falseLabel = OpCodes.Nop.ToInstruction();
                    var endLabel = OpCodes.Nop.ToInstruction();

                    EmitBranchCondition(sel.Condition, sel.Address, falseLabel, branchWhenTrue: false);
                    PushValueAs(sel.WhenTrue, resSig, sel.Address);
                    Emit(OpCodes.Stloc, rLoc);
                    Emit(OpCodes.Br, endLabel);

                    var falseStart = _code.Count;
                    PushValueAs(sel.WhenFalse, resSig, sel.Address);
                    Emit(OpCodes.Stloc, rLoc);
                    BindBlockLabel(falseLabel, falseStart);

                    var endStart = _code.Count;
                    Emit(OpCodes.Ldloc, rLoc);
                    BindBlockLabel(endLabel, endStart);

                    ReleaseScratchLocal(rLoc);
                    return resSig;
                }

                case IrIsNull isNull:
                    PushValueAs(isNull.Reference, _module.CorLibTypes.Object, isNull.Address);
                    Emit(OpCodes.Ldnull);
                    Emit(OpCodes.Ceq);
                    return _module.CorLibTypes.Int32;

                case IrNullConstant nc:
                    if (nc.ReferenceType is { IsGenericParameter: true })
                    {
                        var gpSig = _resolver.ResolveTypeSig(nc.ReferenceType);
                        EmitDefaultValue(gpSig);
                        return gpSig;
                    }
                    Emit(OpCodes.Ldnull);
                    return nc.ReferenceType is not null ? _resolver.ResolveTypeSig(nc.ReferenceType) : _module.CorLibTypes.Object;

                case IrPointerOffset offset:
                {
                    TypeSig pointerType =
                        offset.Unmanaged ? _module.CorLibTypes.IntPtr
                        : offset.ElementType.FullName == "System.Void" ? new PtrSig(_module.CorLibTypes.Void)
                        : new ByRefSig(_resolver.ResolveTypeSig(offset.ElementType));
                    PushValueAs(offset.Pointer, pointerType, offset.Address);
                    PushValue(offset.Offset);
                    Emit(GetManagedType(offset.Offset).Type?.FullName is "System.UIntPtr" or "System.UInt64" ? OpCodes.Conv_U : OpCodes.Conv_I);
                    if (!offset.InBytes)
                    {
                        Emit(OpCodes.Sizeof, _resolver.ResolveType(offset.ElementType));
                        Emit(OpCodes.Conv_I);
                        Emit(OpCodes.Mul);
                    }
                    Emit(offset.Subtract ? OpCodes.Sub : OpCodes.Add);
                    return pointerType;
                }

                case IrStringLiteral sl:
                    Emit(OpCodes.Ldstr, sl.Value ?? string.Empty);
                    return _module.CorLibTypes.String;

                case IrTypeToken tt:
                {
                    Emit(OpCodes.Ldtoken, _resolver.ResolveType(tt.TargetType));
                    var handleSig = ResolveBclValueTypeSig("System", "RuntimeTypeHandle");
                    if (!tt.AsSystemType)
                        return handleSig;
                    var sysTypeSig = ResolveBclClassTypeSig("System", "Type");
                    Emit(OpCodes.Call, ResolveBclStaticMethod("System", "Type", "GetTypeFromHandle", sysTypeSig, [handleSig]));
                    return sysTypeSig;
                }

                case IrMethodToken mt:
                    Emit(OpCodes.Ldtoken, _resolver.ResolveMethod(mt.Method));
                    return ResolveBclValueTypeSig("System", "RuntimeMethodHandle");

                case IrFieldToken ft:
                    Emit(OpCodes.Ldtoken, _resolver.ResolveField(ft.Field));
                    return ResolveBclValueTypeSig("System", "RuntimeFieldHandle");

                case IrSlotAddress sa:
                {
                    var slot = _segregatedSlotLocals[sa.SlotIndex];
                    Emit(OpCodes.Ldloca, slot);
                    return new ByRefSig(slot.Type);
                }

                case IrSlotLoad sl:
                {
                    var slot = _segregatedSlotLocals[sl.SlotIndex];
                    Emit(OpCodes.Ldloc, slot);
                    return slot.Type;
                }

                case IrFieldLoad fl:
                {
                    var needAddr = fl.FieldChain.Length > 1;
                    EmitInstanceReceiverForFieldChain(fl.Instance, fl.FieldChain[0].DeclaringType, needAddr, fl.Address);
                    for (var k = 0; k < fl.FieldChain.Length - 1; k++)
                        Emit(OpCodes.Ldflda, _resolver.ResolveField(fl.FieldChain[k]));
                    var last = fl.FieldChain[^1];
                    Emit(OpCodes.Ldfld, _resolver.ResolveField(last));
                    return _resolver.ResolveTypeSig(last.FieldType);
                }

                case IrFieldAddress fa:
                {
                    EmitInstanceReceiverForFieldChain(fa.Instance, fa.FieldChain[0].DeclaringType, requireAddressForStruct: true, fa.Address);
                    foreach (var field in fa.FieldChain)
                        Emit(OpCodes.Ldflda, _resolver.ResolveField(field));
                    return new ByRefSig(_resolver.ResolveTypeSig(fa.FieldChain[^1].FieldType));
                }

                case IrStaticFieldLoad sfl:
                {
                    if (sfl.FieldChain.Length == 1)
                    {
                        Emit(OpCodes.Ldsfld, _resolver.ResolveField(sfl.FieldChain[0]));
                        return _resolver.ResolveTypeSig(sfl.FieldChain[0].FieldType);
                    }
                    Emit(OpCodes.Ldsflda, _resolver.ResolveField(sfl.FieldChain[0]));
                    for (var k = 1; k < sfl.FieldChain.Length - 1; k++)
                        Emit(OpCodes.Ldflda, _resolver.ResolveField(sfl.FieldChain[k]));
                    var leaf = sfl.FieldChain[^1];
                    Emit(OpCodes.Ldfld, _resolver.ResolveField(leaf));
                    return _resolver.ResolveTypeSig(leaf.FieldType);
                }

                case IrStaticFieldAddress sfa:
                {
                    Emit(OpCodes.Ldsflda, _resolver.ResolveField(sfa.FieldChain[0]));
                    for (var k = 1; k < sfa.FieldChain.Length; k++)
                        Emit(OpCodes.Ldflda, _resolver.ResolveField(sfa.FieldChain[k]));
                    return new ByRefSig(_resolver.ResolveTypeSig(sfa.FieldChain[^1].FieldType));
                }

                case IrIndirectLoad ild:
                {
                    EmitAddressOperand(ild.AddressOperand, ild.ValueType, ild.Address);
                    if (TrySelectLdindOpcode(ild.ValueType, out var ldind))
                        Emit(ldind);
                    else
                        Emit(OpCodes.Ldobj, _resolver.ResolveType(ild.ValueType));
                    return _resolver.ResolveTypeSig(ild.ValueType);
                }

                case IrNewArray na:
                {
                    if (na.Lengths.Length == 1 && na.ArrayType.GetArrayRank() == 1)
                    {
                        PushValueAs(na.Lengths[0], _module.CorLibTypes.Int32, na.Address);
                        Emit(OpCodes.Newarr, _resolver.ResolveType(na.ArrayType.ElementType));
                        return _resolver.ResolveTypeSig(na.ArrayType);
                    }
                    var dimParams = new TypeSig[na.Lengths.Length];
                    for (var i = 0; i < na.Lengths.Length; i++)
                    {
                        PushValueAs(na.Lengths[i], _module.CorLibTypes.Int32, na.Address);
                        dimParams[i] = _module.CorLibTypes.Int32;
                    }
                    var arrTypeRef = _resolver.ResolveType(na.ArrayType);
                    var arrCtor = new MemberRefUser(_module, ".ctor", MethodSig.CreateInstance(_module.CorLibTypes.Void, dimParams), arrTypeRef);
                    Emit(OpCodes.Newobj, arrCtor);
                    return _resolver.ResolveTypeSig(na.ArrayType);
                }

                case IrArrayLength al:
                    PushValueAs(al.Array, _module.CorLibTypes.Object, al.Address);
                    Emit(OpCodes.Ldlen);
                    Emit(OpCodes.Conv_I4);
                    return _module.CorLibTypes.Int32;

                case IrArrayLoad ald:
                {
                    PushValueAs(ald.Array, _module.CorLibTypes.Object, ald.Address);
                    PushValueAs(ald.Index, _module.CorLibTypes.Int32, ald.Address);
                    if (TrySelectLdelemOpcode(ald.ElementType, out var ldelem))
                        Emit(ldelem);
                    else
                        Emit(OpCodes.Ldelem, _resolver.ResolveType(ald.ElementType));
                    return _resolver.ResolveTypeSig(ald.ElementType);
                }

                case IrArrayElementAddress aea:
                    PushValueAs(aea.Array, _module.CorLibTypes.Object, aea.Address);
                    PushValueAs(aea.Index, _module.CorLibTypes.Int32, aea.Address);
                    Emit(OpCodes.Ldelema, _resolver.ResolveType(aea.ElementType));
                    return new ByRefSig(_resolver.ResolveTypeSig(aea.ElementType));

                case IrNewObject no:
                {
                    if (no.Constructor is not null)
                    {
                        var ctorParams = no.Constructor.DeclaredParameters;
                        if (ctorParams.Count != no.Arguments.Length)
                        {
                            throw Abort(
                                EmissionStatus.Unsupported,
                                no.Address,
                                $"Constructor argument count mismatch on '{no.ObjectType.FullName}'."
                            );
                        }
                        for (var i = 0; i < no.Arguments.Length; i++)
                            PushValueAs(no.Arguments[i], _resolver.ResolveTypeSig(ctorParams[i].ParameterType), no.Address);
                        Emit(OpCodes.Newobj, _resolver.ResolveMethod(no.Constructor));
                        return _resolver.ResolveTypeSig(no.ObjectType);
                    }

                    Emit(OpCodes.Ldtoken, _resolver.ResolveType(no.ObjectType));
                    var handleSig = ResolveBclValueTypeSig("System", "RuntimeTypeHandle");
                    var sysTypeSig = ResolveBclClassTypeSig("System", "Type");
                    Emit(OpCodes.Call, ResolveBclStaticMethod("System", "Type", "GetTypeFromHandle", sysTypeSig, [handleSig]));
                    Emit(
                        OpCodes.Call,
                        ResolveBclStaticMethod(
                            "System.Runtime.CompilerServices",
                            "RuntimeHelpers",
                            "GetUninitializedObject",
                            _module.CorLibTypes.Object,
                            [sysTypeSig]
                        )
                    );
                    Emit(OpCodes.Castclass, _resolver.ResolveType(no.ObjectType));
                    return _resolver.ResolveTypeSig(no.ObjectType);
                }

                case IrNewDelegate nd:
                {
                    var delCtorInfo = nd.DelegateType.DeclaredConstructors.FirstOrDefault(static c => !c.IsStatic && c.DeclaredParameters.Count == 2);
                    var delCtor = delCtorInfo is not null
                        ? _resolver.ResolveMethod(delCtorInfo)
                        : new MemberRefUser(
                            _module,
                            ".ctor",
                            MethodSig.CreateInstance(_module.CorLibTypes.Void, _module.CorLibTypes.Object, _module.CorLibTypes.IntPtr),
                            _resolver.ResolveType(nd.DelegateType)
                        );

                    PushValueAs(nd.TargetObject, _module.CorLibTypes.Object, nd.Address);
                    if (nd.IsVirtualTarget)
                    {
                        Emit(OpCodes.Dup);
                        Emit(OpCodes.Ldvirtftn, _resolver.ResolveMethod(nd.TargetMethod));
                    }
                    else
                    {
                        Emit(OpCodes.Ldftn, _resolver.ResolveMethod(nd.TargetMethod));
                    }
                    Emit(OpCodes.Newobj, delCtor);
                    return _resolver.ResolveTypeSig(nd.DelegateType);
                }

                case IrBox box:
                    PushValueAs(box.Value, _resolver.ResolveTypeSig(box.ValueType), box.Address);
                    Emit(OpCodes.Box, _resolver.ResolveType(box.ValueType));
                    return _module.CorLibTypes.Object;

                case IrUnbox unbox:
                    PushValueAs(unbox.Object, _module.CorLibTypes.Object, unbox.Address);
                    if (unbox.UnboxAny)
                    {
                        Emit(OpCodes.Unbox_Any, _resolver.ResolveType(unbox.ValueType));
                        return _resolver.ResolveTypeSig(unbox.ValueType);
                    }
                    Emit(OpCodes.Unbox, _resolver.ResolveType(unbox.ValueType));
                    return new ByRefSig(_resolver.ResolveTypeSig(unbox.ValueType));

                case IrTypeCheck tc:
                    PushValueAs(tc.Object, _module.CorLibTypes.Object, tc.Address);
                    if (tc.Kind == IrTypeCheckKind.CastClass && tc.TargetType is { IsGenericParameter: true })
                    {
                        Emit(OpCodes.Unbox_Any, _resolver.ResolveType(tc.TargetType));
                        return _resolver.ResolveTypeSig(tc.TargetType);
                    }
                    Emit(tc.Kind == IrTypeCheckKind.IsInst ? OpCodes.Isinst : OpCodes.Castclass, _resolver.ResolveType(tc.TargetType));
                    return tc.TargetType is { IsValueType: false, IsByRef: false, IsPointer: false, IsGenericParameter: false }
                        ? _resolver.ResolveTypeSig(tc.TargetType)
                        : _module.CorLibTypes.Object;

                case IrManagedCall call:
                    return EmitManagedCallCore(call, emitTailPrefix: false, discardNonVoidResult: false);

                default:
                    throw Abort(
                        EmissionStatus.Unsupported,
                        instruction.Address,
                        $"Unsupported value-producing IR instruction '{instruction.GetType().Name}'."
                    );
            }
        }

        private void EmitTailManagedCall(IrManagedCall call)
        {
            var retSig = EmitManagedCallCore(call, emitTailPrefix: true, discardNonVoidResult: false);
            CoerceStackTop(retSig, _methodDef.ReturnType, call.Address);
            // If CoerceStackTop appended conversion instructions after the call, strip `tail.` so ECMA-335 `tail. + call + ret` holds.
            if (_code.Count >= 2 && _code[^1].OpCode.Code is not (Code.Call or Code.Callvirt))
            {
                for (var i = _code.Count - 1; i >= 0; i--)
                {
                    if (_code[i].OpCode.Code == Code.Tailcall)
                    {
                        _code.RemoveAt(i);
                        break;
                    }
                }
            }
            Emit(OpCodes.Ret);
        }

        private TypeSig EmitManagedCallCore(IrManagedCall call, bool emitTailPrefix, bool discardNonVoidResult)
        {
            var callee = call.Method;
            var addr = call.Address;
            ITypeDefOrRef constrainedValueType = null;

            if (!callee.IsStatic)
            {
                if (call.Receiver is not { } recv)
                    throw Abort(EmissionStatus.ValidationFailed, addr, $"Instance call to '{callee.Name}' is missing receiver.");

                if (callee.DeclaringType.IsValueType)
                {
                    EmitAddressOperand(recv, callee.DeclaringType, addr);
                }
                else
                {
                    var recvVt = GetManagedType(recv);
                    if (
                        call.DispatchKind is IrManagedCallKind.Virtual or IrManagedCallKind.Interface
                        && (
                            (
                                recvVt.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Value
                                && recvVt.Type is { IsValueType: true }
                            ) || recvVt.Type is { IsGenericParameter: true }
                        )
                    )
                    {
                        var constrainedType = recvVt.Type;
                        EmitAddressOperand(recv, constrainedType, addr);
                        constrainedValueType = _resolver.ResolveType(constrainedType);
                    }
                    else
                    {
                        PushValueAs(recv, _resolver.ResolveTypeSig(callee.DeclaringType), addr);
                    }
                }
            }

            var declaredParams = callee.DeclaredParameters;
            if (declaredParams.Count != call.Arguments.Length)
            {
                throw Abort(
                    EmissionStatus.Unsupported,
                    addr,
                    $"Managed call argument count ({call.Arguments.Length}) does not match '{callee.Name}' ({declaredParams.Count})."
                );
            }

            for (var i = 0; i < call.Arguments.Length; i++)
            {
                var pType = declaredParams[i].ParameterType;
                var arg = call.Arguments[i];
                // Handle MethodToken passed directly as an IntPtr argument (e.g. non-fused delegate ctor).
                if (
                    pType.FullName == "System.IntPtr"
                    && _inlineValues.Contains(arg.Id)
                    && _defs.TryGetValue(arg.Id, out var argDef)
                    && argDef.Inst is IrMethodToken mTok
                )
                {
                    Emit(OpCodes.Ldftn, _resolver.ResolveMethod(mTok.Method));
                    continue;
                }

                if (pType.IsByRef)
                    EmitAddressOperand(arg, pType.ElementType, addr);
                else
                    PushValueAs(arg, _resolver.ResolveTypeSig(pType), addr);
            }

            if (constrainedValueType is not null)
                Emit(OpCodes.Constrained, constrainedValueType);
            else if (emitTailPrefix)
                Emit(OpCodes.Tailcall);

            var useCallvirt =
                constrainedValueType is not null
                || (
                    call.DispatchKind is IrManagedCallKind.Virtual or IrManagedCallKind.Interface or IrManagedCallKind.DelegateInvoke
                    && !callee.DeclaringType.IsValueType
                    && callee is not ConstructorInfo
                );
            Emit(useCallvirt ? OpCodes.Callvirt : OpCodes.Call, _resolver.ResolveMethod(callee));

            var retType = callee is MethodInfo mi ? mi.ReturnType : null;
            var returnsVoid = retType is null || retType.FullName == "System.Void";
            if (returnsVoid)
                return _module.CorLibTypes.Void;

            var retSig = _resolver.ResolveTypeSig(retType);
            if (discardNonVoidResult)
            {
                Emit(OpCodes.Pop);
                return _module.CorLibTypes.Void;
            }
            return retSig;
        }

        private void EmitTerminator(IrTerminator terminator, int fallthroughBlockId)
        {
            switch (terminator)
            {
                case IrReturn ret:
                    if (_methodDef.ReturnType.RemovePinnedAndModifiers().ElementType == ElementType.Void)
                    {
                        if (!ret.Values.IsEmpty)
                        {
                            foreach (var v in ret.Values)
                            {
                                _ = PushValue(v);
                                Emit(OpCodes.Pop);
                            }
                        }
                        Emit(OpCodes.Ret);
                        return;
                    }

                    if (ret.Values.Length != 1)
                        throw Abort(EmissionStatus.Unsupported, ret.Address, $"Expected 1 return value, found {ret.Values.Length}.");
                    PushValueAs(ret.Values[0], _methodDef.ReturnType, ret.Address);
                    Emit(OpCodes.Ret);
                    break;

                case IrBranch br:
                    if (br.Edge.Target != fallthroughBlockId)
                        Emit(OpCodes.Br, _blockLabels[br.Edge.Target]);
                    break;

                case IrConditionalBranch cb:
                    if (cb.WhenTrue.Target == cb.WhenFalse.Target)
                    {
                        var sig = PushValue(cb.Condition);
                        if (sig.RemovePinnedAndModifiers().ElementType != ElementType.Void)
                            Emit(OpCodes.Pop);
                        if (cb.WhenTrue.Target != fallthroughBlockId)
                            Emit(OpCodes.Br, _blockLabels[cb.WhenTrue.Target]);
                        break;
                    }

                    if (cb.WhenFalse.Target == fallthroughBlockId)
                    {
                        EmitBranchCondition(cb.Condition, cb.Address, _blockLabels[cb.WhenTrue.Target], branchWhenTrue: true);
                    }
                    else if (cb.WhenTrue.Target == fallthroughBlockId)
                    {
                        EmitBranchCondition(cb.Condition, cb.Address, _blockLabels[cb.WhenFalse.Target], branchWhenTrue: false);
                    }
                    else
                    {
                        EmitBranchCondition(cb.Condition, cb.Address, _blockLabels[cb.WhenTrue.Target], branchWhenTrue: true);
                        Emit(OpCodes.Br, _blockLabels[cb.WhenFalse.Target]);
                    }
                    break;

                case IrSwitch sw:
                {
                    PushValueAs(sw.Selector, _module.CorLibTypes.Int32, sw.Address);
                    var targets = new Instruction[sw.Cases.Length];
                    for (var i = 0; i < sw.Cases.Length; i++)
                        targets[i] = _blockLabels[sw.Cases[i].Target];
                    Emit(OpCodes.Switch, targets);
                    if (sw.Default.Target != fallthroughBlockId)
                        Emit(OpCodes.Br, _blockLabels[sw.Default.Target]);
                    break;
                }

                case IrThrow thr:
                    PushValueAs(thr.Exception, _module.CorLibTypes.Object, thr.Address);
                    Emit(OpCodes.Throw);
                    break;

                case IrThrowRuntimeException rtex:
                {
                    var exClassName = rtex.Kind switch
                    {
                        RuntimeExceptionKind.NullReference => "NullReferenceException",
                        RuntimeExceptionKind.IndexOutOfRange => "IndexOutOfRangeException",
                        RuntimeExceptionKind.InvalidCast => "InvalidCastException",
                        RuntimeExceptionKind.DivideByZero => "DivideByZeroException",
                        RuntimeExceptionKind.ArrayTypeMismatch => "ArrayTypeMismatchException",
                        _ => "OverflowException",
                    };
                    Emit(OpCodes.Newobj, ResolveBclParameterlessCtor("System", exClassName));
                    Emit(OpCodes.Throw);
                    break;
                }

                default:
                    throw Abort(EmissionStatus.Unsupported, terminator.Address, $"Unsupported terminator '{terminator.GetType().Name}'.");
            }
        }

        private void EmitBranchCondition(IrValue condition, ulong address, Instruction targetLabel, bool branchWhenTrue)
        {
            if (
                _inlineValues.Contains(condition.Id)
                && _defs.TryGetValue(condition.Id, out var def)
                && def.Inst is IrNumeric { Operation: IrNumericOperation.EqualZero } eqz
            )
            {
                EmitBranchCondition(eqz.Inputs[0], address, targetLabel, !branchWhenTrue);
                return;
            }

            var condSig = PushValue(condition);
            var condSlot = CilBodyValidator.ClassifyTypeSig(condSig, _resolver);
            if (condSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
            {
                Emit(OpCodes.Box, condSig.ToTypeDefOrRef());
            }
            else if (condSlot.Kind == CilBodyValidator.StackSlotKind.ValueType)
            {
                if (
                    TryUnwrapSingleScalarField(condSig, CilBodyValidator.StackSlot.Object, out var objFieldSig)
                    && CilBodyValidator.ClassifyTypeSig(objFieldSig, _resolver).Kind
                        is CilBodyValidator.StackSlotKind.Object
                            or CilBodyValidator.StackSlotKind.GenericParam
                )
                {
                    if (objFieldSig.ElementType is ElementType.Var or ElementType.MVar)
                        Emit(OpCodes.Box, objFieldSig.ToTypeDefOrRef());
                }
                else if (TryGetUnmanagedValueTypeSize(condSig, out var vtBytes) && vtBytes == 8)
                {
                    CoerceStackTop(condSig, _module.CorLibTypes.Int64, address);
                }
                else
                {
                    CoerceStackTop(condSig, _module.CorLibTypes.Int32, address);
                }
            }

            Emit(branchWhenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, targetLabel);
        }

        private void EmitInstanceReceiverForFieldChain(IrValue receiver, TypeInfo declaringType, bool requireAddressForStruct, ulong address)
        {
            if (!declaringType.IsValueType)
            {
                PushValueAs(receiver, _resolver.ResolveTypeSig(declaringType), address);
                return;
            }

            if (requireAddressForStruct)
            {
                EmitAddressOperand(receiver, declaringType, address);
                return;
            }

            var actualSig = PushValue(receiver);
            var slot = CilBodyValidator.ClassifyTypeSig(actualSig, _resolver);
            if (
                slot.Kind
                is CilBodyValidator.StackSlotKind.ByRef
                    or CilBodyValidator.StackSlotKind.NativeInt
                    or CilBodyValidator.StackSlotKind.ValueType
            )
                return;

            CoerceStackTop(actualSig, _resolver.ResolveTypeSig(declaringType), address);
        }

        private void EmitMemoryCopy(IrMemoryCopy copy)
        {
            // Keep managed interior pointers in byref locals across loop safepoints.
            // Address comparisons are transient; cpblk cannot implement overlapping ranges.
            var destination = RentScratchLocal(PushValue(copy.TargetAddress));
            Emit(OpCodes.Stloc, destination);
            var source = RentScratchLocal(PushValue(copy.SourceAddress));
            Emit(OpCodes.Stloc, source);
            var count = RentScratchLocal(_module.CorLibTypes.UInt32);
            PushValueAs(copy.ByteCount, count.Type, copy.Address);
            Emit(OpCodes.Stloc, count);
            var index = RentScratchLocal(_module.CorLibTypes.UInt32);
            var forward = OpCodes.Nop.ToInstruction();
            var backwardLoop = OpCodes.Nop.ToInstruction();
            var forwardLoop = OpCodes.Nop.ToInstruction();
            var done = OpCodes.Nop.ToInstruction();
            Emit(OpCodes.Ldloc, count);
            Emit(OpCodes.Brfalse, done);
            Emit(OpCodes.Ldloc, destination);
            Emit(OpCodes.Conv_U);
            Emit(OpCodes.Ldloc, source);
            Emit(OpCodes.Conv_U);
            Emit(OpCodes.Ble_Un, forward);
            Emit(OpCodes.Ldloc, count);
            Emit(OpCodes.Stloc, index);
            _code.Add(backwardLoop);
            Emit(OpCodes.Ldloc, index);
            EmitLdcI4(1);
            Emit(OpCodes.Sub);
            Emit(OpCodes.Stloc, index);
            CopyByte();
            Emit(OpCodes.Ldloc, index);
            Emit(OpCodes.Brtrue, backwardLoop);
            Emit(OpCodes.Br, done);
            _code.Add(forward);
            EmitLdcI4(0);
            Emit(OpCodes.Stloc, index);
            _code.Add(forwardLoop);
            CopyByte();
            Emit(OpCodes.Ldloc, index);
            EmitLdcI4(1);
            Emit(OpCodes.Add);
            Emit(OpCodes.Stloc, index);
            Emit(OpCodes.Ldloc, index);
            Emit(OpCodes.Ldloc, count);
            Emit(OpCodes.Blt_Un, forwardLoop);
            _code.Add(done);
            ReleaseScratchLocal(index);
            ReleaseScratchLocal(count);
            ReleaseScratchLocal(source);
            ReleaseScratchLocal(destination);

            void CopyByte()
            {
                Emit(OpCodes.Ldloc, destination);
                Emit(OpCodes.Ldloc, index);
                Emit(OpCodes.Conv_U);
                Emit(OpCodes.Add);
                Emit(OpCodes.Ldloc, source);
                Emit(OpCodes.Ldloc, index);
                Emit(OpCodes.Conv_U);
                Emit(OpCodes.Add);
                Emit(OpCodes.Ldind_U1);
                Emit(OpCodes.Stind_I1);
            }
        }

        private void EmitAddressOperand(IrValue operand, TypeInfo elementType, ulong address)
        {
            if (IsZeroConstant(operand))
            {
                EmitLdcI4(0);
                Emit(OpCodes.Conv_U);
                return;
            }

            var actualSig = PushValue(operand);
            var slot = CilBodyValidator.ClassifyTypeSig(actualSig, _resolver);
            if (slot.Kind is CilBodyValidator.StackSlotKind.ByRef or CilBodyValidator.StackSlotKind.NativeInt)
                return;

            var elemSig = elementType is not null ? _resolver.ResolveTypeSig(elementType) : actualSig;
            CoerceStackTop(actualSig, new ByRefSig(elemSig), address);
        }

        private static bool TrySelectLdindOpcode(TypeInfo type, out OpCode opcode)
        {
            opcode = null;
            if (type is null || type.IsGenericParameter)
                return false;
            if (type.IsEnum)
                return TrySelectLdindOpcode(type.GetEnumUnderlyingType(), out opcode);
            if (!type.IsValueType && !type.IsPointer && !type.IsByRef)
            {
                opcode = OpCodes.Ldind_Ref;
                return true;
            }
            if (type.IsPointer || type.IsByRef)
            {
                opcode = OpCodes.Ldind_I;
                return true;
            }
            opcode = type.FullName switch
            {
                "System.Boolean" or "System.Byte" => OpCodes.Ldind_U1,
                "System.SByte" => OpCodes.Ldind_I1,
                "System.Char" or "System.UInt16" => OpCodes.Ldind_U2,
                "System.Int16" => OpCodes.Ldind_I2,
                "System.Int32" => OpCodes.Ldind_I4,
                "System.UInt32" => OpCodes.Ldind_U4,
                "System.Int64" or "System.UInt64" => OpCodes.Ldind_I8,
                "System.Single" => OpCodes.Ldind_R4,
                "System.Double" => OpCodes.Ldind_R8,
                "System.IntPtr" or "System.UIntPtr" => OpCodes.Ldind_I,
                _ => null,
            };
            return opcode is not null;
        }

        private static bool TrySelectStindOpcode(TypeInfo type, out OpCode opcode)
        {
            opcode = null;
            if (type is null || type.IsGenericParameter)
                return false;
            if (type.IsEnum)
                return TrySelectStindOpcode(type.GetEnumUnderlyingType(), out opcode);
            if (!type.IsValueType && !type.IsPointer && !type.IsByRef)
            {
                opcode = OpCodes.Stind_Ref;
                return true;
            }
            if (type.IsPointer || type.IsByRef)
            {
                opcode = OpCodes.Stind_I;
                return true;
            }
            opcode = type.FullName switch
            {
                "System.Boolean" or "System.Byte" or "System.SByte" => OpCodes.Stind_I1,
                "System.Char" or "System.Int16" or "System.UInt16" => OpCodes.Stind_I2,
                "System.Int32" or "System.UInt32" => OpCodes.Stind_I4,
                "System.Int64" or "System.UInt64" => OpCodes.Stind_I8,
                "System.Single" => OpCodes.Stind_R4,
                "System.Double" => OpCodes.Stind_R8,
                "System.IntPtr" or "System.UIntPtr" => OpCodes.Stind_I,
                _ => null,
            };
            return opcode is not null;
        }

        private static bool TrySelectLdelemOpcode(TypeInfo type, out OpCode opcode)
        {
            opcode = null;
            if (type is null || type.IsGenericParameter)
                return false;
            if (type.IsEnum)
                return TrySelectLdelemOpcode(type.GetEnumUnderlyingType(), out opcode);
            if (!type.IsValueType && !type.IsPointer && !type.IsByRef)
            {
                opcode = OpCodes.Ldelem_Ref;
                return true;
            }
            if (type.IsPointer)
            {
                opcode = OpCodes.Ldelem_I;
                return true;
            }
            opcode = type.FullName switch
            {
                "System.Boolean" or "System.Byte" => OpCodes.Ldelem_U1,
                "System.SByte" => OpCodes.Ldelem_I1,
                "System.Char" or "System.UInt16" => OpCodes.Ldelem_U2,
                "System.Int16" => OpCodes.Ldelem_I2,
                "System.Int32" => OpCodes.Ldelem_I4,
                "System.UInt32" => OpCodes.Ldelem_U4,
                "System.Int64" or "System.UInt64" => OpCodes.Ldelem_I8,
                "System.Single" => OpCodes.Ldelem_R4,
                "System.Double" => OpCodes.Ldelem_R8,
                "System.IntPtr" or "System.UIntPtr" => OpCodes.Ldelem_I,
                _ => null,
            };
            return opcode is not null;
        }

        private static bool TrySelectStelemOpcode(TypeInfo type, out OpCode opcode)
        {
            opcode = null;
            if (type is null || type.IsGenericParameter)
                return false;
            if (type.IsEnum)
                return TrySelectStelemOpcode(type.GetEnumUnderlyingType(), out opcode);
            if (!type.IsValueType && !type.IsPointer && !type.IsByRef)
            {
                opcode = OpCodes.Stelem_Ref;
                return true;
            }
            if (type.IsPointer)
            {
                opcode = OpCodes.Stelem_I;
                return true;
            }
            opcode = type.FullName switch
            {
                "System.Boolean" or "System.Byte" or "System.SByte" => OpCodes.Stelem_I1,
                "System.Char" or "System.Int16" or "System.UInt16" => OpCodes.Stelem_I2,
                "System.Int32" or "System.UInt32" => OpCodes.Stelem_I4,
                "System.Int64" or "System.UInt64" => OpCodes.Stelem_I8,
                "System.Single" => OpCodes.Stelem_R4,
                "System.Double" => OpCodes.Stelem_R8,
                "System.IntPtr" or "System.UIntPtr" => OpCodes.Stelem_I,
                _ => null,
            };
            return opcode is not null;
        }

        private TypeSig ResolveBclValueTypeSig(string ns, string name)
        {
            var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            if (_typeModel.TypesByFullName.TryGetValue(fullName, out var found))
                return _resolver.ResolveTypeSig(found);
            return new ValueTypeSig(new TypeRefUser(_module, ns, name, _module.CorLibTypes.AssemblyRef));
        }

        private TypeSig ResolveBclClassTypeSig(string ns, string name)
        {
            var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            if (_typeModel.TypesByFullName.TryGetValue(fullName, out var found))
                return _resolver.ResolveTypeSig(found);
            return new ClassSig(new TypeRefUser(_module, ns, name, _module.CorLibTypes.AssemblyRef));
        }

        private ITypeDefOrRef ResolveBclTypeDefOrRef(string ns, string name)
        {
            var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            if (_typeModel.TypesByFullName.TryGetValue(fullName, out var found))
                return _resolver.ResolveType(found);
            return new TypeRefUser(_module, ns, name, _module.CorLibTypes.AssemblyRef);
        }

        private IMethod ResolveBclStaticMethod(string ns, string typeName, string methodName, TypeSig returnType, TypeSig[] paramTypes)
        {
            var fullName = string.IsNullOrEmpty(ns) ? typeName : $"{ns}.{typeName}";
            if (_typeModel.TypesByFullName.TryGetValue(fullName, out var foundType))
            {
                var match = foundType.DeclaredMethods.FirstOrDefault(m =>
                    m.IsStatic && m.Name == methodName && m.DeclaredParameters.Count == paramTypes.Length && ParamTypesMatch(m, paramTypes)
                );
                if (match is not null)
                    return _resolver.ResolveMethod(match);
            }
            var ownerRef = ResolveBclTypeDefOrRef(ns, typeName);
            return new MemberRefUser(_module, methodName, MethodSig.CreateStatic(returnType, paramTypes), ownerRef);
        }

        private IMethod ResolveBclParameterlessCtor(string ns, string typeName)
        {
            var fullName = string.IsNullOrEmpty(ns) ? typeName : $"{ns}.{typeName}";
            if (_typeModel.TypesByFullName.TryGetValue(fullName, out var foundType))
            {
                var ctor = foundType.DeclaredConstructors.FirstOrDefault(static c => !c.IsStatic && c.DeclaredParameters.Count == 0);
                if (ctor is not null)
                    return _resolver.ResolveMethod(ctor);
            }
            var ownerRef = ResolveBclTypeDefOrRef(ns, typeName);
            return new MemberRefUser(_module, ".ctor", MethodSig.CreateInstance(_module.CorLibTypes.Void), ownerRef);
        }

        private bool ParamTypesMatch(MethodInfo candidate, TypeSig[] expectedSigs)
        {
            for (var i = 0; i < expectedSigs.Length; i++)
            {
                var candSig = _resolver.ResolveTypeSig(candidate.DeclaredParameters[i].ParameterType);
                if (!new SigComparer().Equals(candSig, expectedSigs[i]) && candSig?.FullName != expectedSigs[i]?.FullName)
                    return false;
            }
            return true;
        }
    }
}
