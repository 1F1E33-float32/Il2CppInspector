using System.Buffers;
using System.Collections.Immutable;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Outputs;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Emission;

/// <summary>Lowers recovered SSA method bodies into validated dnlib CIL bodies using Common's module member mappings.</summary>
public sealed partial class CilMethodEmitter(Il2CppRuntimeLayout layout = null)
{
    private readonly Il2CppRuntimeLayout _layout = layout;

    private sealed class EmissionAbortException(EmissionStatus status, ulong address, string message) : Exception(message)
    {
        public EmissionStatus Status { get; } = status;
        public ulong Address { get; } = address;
    }

    [ThreadStatic]
    private static EmitterWorkspace s_threadWorkspace;

    private sealed class EmitterWorkspace
    {
        public readonly List<Instruction> Code = new(64);
        public readonly Dictionary<int, int> UseCounts = new(64);
        public readonly Dictionary<int, (int BlockIndex, int InstIndex, IrInstruction Inst)> Defs = new(64);
        public readonly HashSet<int> InlineValues = new(64);
        public readonly Dictionary<int, Local> ValueLocals = new(32);
        public readonly Dictionary<int, Instruction> BlockLabels = new(16);
        public readonly List<(TypeSig Type, Local Local, bool InUse)> ScratchPool = new(8);
        public readonly Dictionary<Instruction, Instruction> ResolvedLabels = new(16);
        public readonly Dictionary<int, int> SingleUseSite = new(32);
        public readonly HashSet<uint> WrittenLocals = new(16);
        public readonly HashSet<int> UsedIds = new(64);
        public bool InUse;

        public void Reset()
        {
            Code.Clear();
            UseCounts.Clear();
            Defs.Clear();
            InlineValues.Clear();
            ValueLocals.Clear();
            BlockLabels.Clear();
            ScratchPool.Clear();
            ResolvedLabels.Clear();
            SingleUseSite.Clear();
            WrittenLocals.Clear();
            UsedIds.Clear();
        }
    }

    private static EmitterWorkspace RentWorkspace()
    {
        var ws = s_threadWorkspace ??= new();
        if (ws.InUse)
            return new();
        ws.InUse = true;
        return ws;
    }

    private static void ReturnWorkspace(EmitterWorkspace ws)
    {
        ws.Reset();
        if (ReferenceEquals(ws, s_threadWorkspace))
            ws.InUse = false;
    }

    /// <summary>Translates <paramref name="recovered"/> into a validated <see cref="CilBody"/> for <paramref name="destinationMethod"/>.</summary>
    public EmissionResult Emit(
        RecoveredMethodBody recovered,
        MethodDef destinationMethod,
        IAssemblyModuleResolver resolver,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(recovered);
        ArgumentNullException.ThrowIfNull(destinationMethod);
        ArgumentNullException.ThrowIfNull(resolver);
        cancellationToken.ThrowIfCancellationRequested();

        var workspace = RentWorkspace();
        try
        {
            if (!CheckNoUnresolvedConstructs(recovered, destinationMethod, workspace.UsedIds, out var gateFailure))
                return gateFailure;

            var lowered = SsaLowerer.Lower(recovered.Body, cancellationToken);
            using var session = new EmissionSession(recovered, lowered, destinationMethod, resolver, _layout, workspace, cancellationToken);
            var cilBody = session.BuildBody();

            if (!CilBodyValidator.Validate(destinationMethod, cilBody, resolver, out var validationErrors))
                return new(EmissionStatus.ValidationFailed, null, validationErrors);

            return new(EmissionStatus.Emitted, cilBody, []);
        }
        catch (EmissionAbortException abort)
        {
            return new(abort.Status, null, [new(abort.Address, abort.Message)]);
        }
        finally
        {
            ReturnWorkspace(workspace);
        }
    }

    private static bool CheckNoUnresolvedConstructs(
        RecoveredMethodBody recovered,
        MethodDef destinationMethod,
        HashSet<int> usedIds,
        out EmissionResult failure
    )
    {
        var diagnostics = ImmutableArray.CreateBuilder<EmissionDiagnostic>();
        foreach (var block in recovered.Body.Blocks)
        {
            foreach (var inst in block.Instructions)
            {
                switch (inst)
                {
                    case IrUnresolvedInstruction unresolved:
                        diagnostics.Add(new(unresolved.Address, unresolved.Diagnostic));
                        break;

                    case IrLoad
                    or IrStore
                    or IrGlobalRead
                    or IrGlobalWrite
                    or IrDirectCall
                    or IrIndirectCall
                    or IrFunctionAddress
                    or IrStorage:
                        diagnostics.Add(new(inst.Address, $"Unlowered native instruction '{inst.GetType().Name}' blocks complete CIL emission."));
                        break;
                }
            }

            switch (block.Terminator)
            {
                case IrUnresolvedTerminator unresolvedTerm:
                    diagnostics.Add(new(unresolvedTerm.Address, unresolvedTerm.Diagnostic));
                    break;

                case IrTrap trap:
                    diagnostics.Add(new(trap.Address, "Unrecovered native trap blocks complete CIL emission."));
                    break;
            }
        }

        if (diagnostics.Count > 0)
        {
            failure = new(EmissionStatus.BlockedByUnresolved, null, diagnostics.ToImmutable());
            return false;
        }

        if (
            recovered.Parameters.Length != destinationMethod.Parameters.Count
            || recovered.Body.Blocks[0].Parameters.Length != destinationMethod.Parameters.Count
        )
        {
            var startAddr = recovered.Method.VirtualAddress?.Start ?? 0;
            failure = new(
                EmissionStatus.BlockedByUnresolved,
                null,
                [
                    new(
                        startAddr,
                        $"Recovered parameter count ({recovered.Body.Blocks[0].Parameters.Length}) does not match destination CIL signature ({destinationMethod.Parameters.Count})."
                    ),
                ]
            );
            return false;
        }

        // Verify that no live SSA value carries a lattice type conflict or raw unlowered runtime metadata pointer.
        CollectUsedIds(recovered.Body, usedIds);
        foreach (var id in usedIds)
        {
            if ((uint)id >= (uint)recovered.ValueTypes.Length)
                continue;
            var vt = recovered.ValueTypes[id];
            if (
                vt.Kind
                is ManagedValueKind.Conflict
                    or ManagedValueKind.ClassPointer
                    or ManagedValueKind.TypeHandlePointer
                    or ManagedValueKind.MethodPointer
                    or ManagedValueKind.MethodCodePointer
                    or ManagedValueKind.MethodInvokerPointer
                    or ManagedValueKind.FieldPointer
                    or ManagedValueKind.StaticFieldsPointer
                    or ManagedValueKind.RgctxPointer
                    or ManagedValueKind.VTableMethodPointer
                    or ManagedValueKind.InterfaceInvokeDataPointer
            )
            {
                var startAddr = recovered.Method.VirtualAddress?.Start ?? 0;
                failure = new(
                    EmissionStatus.BlockedByUnresolved,
                    null,
                    [new(startAddr, $"SSA value %{id} retains non-managed lattice kind '{vt.Kind}'.")]
                );
                return false;
            }
        }

        failure = null;
        return true;
    }

    private static void CollectUsedIds(IrMethodBody body, HashSet<int> used)
    {
        used.Clear();
        IrSemantics.CollectUsedValueIds(body, used);
    }

    private sealed partial class EmissionSession : IDisposable
    {
        private readonly RecoveredMethodBody _recovered;
        private readonly IrMethodBody _body;
        private readonly MethodDef _methodDef;
        private readonly IAssemblyModuleResolver _resolver;
        private readonly ModuleDef _module;
        private readonly TypeModel _typeModel;
        private Il2CppRuntimeLayout _layout;
        private readonly EmitterWorkspace _workspace;
        private readonly CancellationToken _cancellationToken;
        private readonly CilBody _cilBody = new();
        private readonly List<Instruction> _code;

        private readonly Dictionary<int, int> _useCounts;
        private readonly Dictionary<int, (int BlockIndex, int InstIndex, IrInstruction Inst)> _defs;
        private readonly HashSet<int> _inlineValues;
        private readonly Dictionary<int, Local> _valueLocals;
        private readonly ManagedValueType[] _loweredValueTypes;
        private readonly int _loweredValueTypesLength;
        private readonly Local[] _segregatedSlotLocals;
        private readonly Local[] _loweredLocals;
        private readonly Dictionary<int, Instruction> _blockLabels;
        private readonly List<(TypeSig Type, Local Local, bool InUse)> _scratchPool;
        private readonly Dictionary<Instruction, Instruction> _resolvedLabels;

        public EmissionSession(
            RecoveredMethodBody recovered,
            IrMethodBody loweredBody,
            MethodDef methodDef,
            IAssemblyModuleResolver resolver,
            Il2CppRuntimeLayout layout,
            EmitterWorkspace workspace,
            CancellationToken cancellationToken
        )
        {
            _recovered = recovered;
            _body = loweredBody;
            _methodDef = methodDef;
            _resolver = resolver;
            _module = resolver.Module;
            _typeModel = recovered.Method.Assembly.Model;
            _layout = layout;
            _workspace = workspace;
            _cancellationToken = cancellationToken;

            _code = workspace.Code;
            _useCounts = workspace.UseCounts;
            _defs = workspace.Defs;
            _inlineValues = workspace.InlineValues;
            _valueLocals = workspace.ValueLocals;
            _blockLabels = workspace.BlockLabels;
            _scratchPool = workspace.ScratchPool;
            _resolvedLabels = workspace.ResolvedLabels;

            _segregatedSlotLocals = recovered.LocalSlots.IsEmpty ? [] : new Local[recovered.LocalSlots.Length];
            for (var i = 0; i < recovered.LocalSlots.Length; i++)
            {
                var slotTypeSig = resolver.ResolveTypeSig(recovered.LocalSlots[i].SlotType) ?? _module.CorLibTypes.Int32;
                var loc = new Local(slotTypeSig);
                _cilBody.Variables.Add(loc);
                _segregatedSlotLocals[i] = loc;
            }

            AnalyzeDefsAndUses();
            (_loweredValueTypes, _loweredValueTypesLength, _loweredLocals) = PropagateAndAllocateLoweredLocals();
            ComputeInlineableValues();
        }

        public void Dispose()
        {
            if (_loweredValueTypes.Length > 0)
            {
                Array.Clear(_loweredValueTypes, 0, _loweredValueTypesLength);
                ArrayPool<ManagedValueType>.Shared.Return(_loweredValueTypes);
            }
        }

        public CilBody BuildBody()
        {
            var paramCount = _methodDef.Parameters.Count;
            // Initialize shadow locals for any entry parameters mutated by phi coalescing.
            for (var p = 0; p < paramCount && p < _loweredLocals.Length; p++)
            {
                if (_loweredLocals[p] is { } shadowLocal)
                {
                    var param = _methodDef.Parameters[p];
                    Emit(OpCodes.Ldarg, param);
                    CoerceStackTop(param.Type, shadowLocal.Type, 0);
                    Emit(OpCodes.Stloc, shadowLocal);
                }
            }

            for (var b = 0; b < _body.Blocks.Length; b++)
                _blockLabels[_body.Blocks[b].Id] = OpCodes.Nop.ToInstruction();

            for (var b = 0; b < _body.Blocks.Length; b++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var block = _body.Blocks[b];
                var labelPlaceholder = _blockLabels[block.Id];
                var blockStartIdx = _code.Count;

                var insts = block.Instructions;
                for (var i = 0; i < insts.Length; i++)
                {
                    var inst = insts[i];
                    var results = IrSemantics.GetResults(inst);
                    if (results.Length == 1 && _inlineValues.Contains(results[0].Id))
                        continue;

                    if (results.Length == 0)
                    {
                        EmitVoidInstruction(inst);
                    }
                    else if (results.Length == 1)
                    {
                        var res = results[0];
                        var uses = _useCounts.GetValueOrDefault(res.Id);
                        var isTailCallReturn =
                            uses == 1
                            && inst is IrManagedCall { IsTailCall: true }
                            && i + 1 == insts.Length
                            && block.Terminator is IrReturn { Values: [var retVal] }
                            && retVal == res;

                        if (isTailCallReturn)
                        {
                            EmitTailManagedCall((IrManagedCall)inst);
                            BindBlockLabel(labelPlaceholder, blockStartIdx);
                            goto NextBlock;
                        }

                        var pushedSig = EmitValueProducingInstruction(inst);
                        if (uses == 0)
                        {
                            Emit(OpCodes.Pop);
                        }
                        else
                        {
                            var dstLocal = GetOrCreateValueLocal(res, pushedSig);
                            CoerceStackTop(pushedSig, dstLocal.Type, inst.Address);
                            Emit(OpCodes.Stloc, dstLocal);
                        }
                    }
                    else
                    {
                        throw Abort(
                            EmissionStatus.Unsupported,
                            inst.Address,
                            $"Multi-result instruction '{inst.GetType().Name}' is not supported in CIL."
                        );
                    }
                }

                var nextBlockId = b + 1 < _body.Blocks.Length ? _body.Blocks[b + 1].Id : -1;
                EmitTerminator(block.Terminator, nextBlockId);
                BindBlockLabel(labelPlaceholder, blockStartIdx);

                NextBlock:
                ;
            }

            // Rewrite placeholder label targets to actual first instructions of each block.
            FinalizeBranchTargets();

            foreach (var inst in _code)
                _cilBody.Instructions.Add(inst);

            _cilBody.InitLocals = _cilBody.Variables.Count > 0;
            _cilBody.OptimizeMacros();
            _cilBody.OptimizeBranches();
            return _cilBody;
        }

        private void BindBlockLabel(Instruction placeholder, int blockStartIdx)
        {
            if (_code.Count == blockStartIdx)
                _code.Add(OpCodes.Nop.ToInstruction());
            _resolvedLabels[placeholder] = _code[blockStartIdx];
        }

        private void FinalizeBranchTargets()
        {
            foreach (var inst in _code)
            {
                if (inst.Operand is Instruction target && _resolvedLabels.TryGetValue(target, out var actual))
                {
                    inst.Operand = actual;
                }
                else if (inst.Operand is Instruction[] targets)
                {
                    for (var i = 0; i < targets.Length; i++)
                    {
                        if (_resolvedLabels.TryGetValue(targets[i], out var mapped))
                            targets[i] = mapped;
                    }
                }
            }

            // Remove redundant fallthrough branches (`br nextInstruction`) introduced after empty/merged label binding.
            for (var i = _code.Count - 2; i >= 0; i--)
            {
                if (_code[i].OpCode.Code == Code.Br && ReferenceEquals(_code[i].Operand, _code[i + 1]))
                {
                    var removed = _code[i];
                    var replacement = _code[i + 1];
                    _code.RemoveAt(i);
                    RedirectReferences(removed, replacement);
                }
            }
        }

        private void RedirectReferences(Instruction oldTarget, Instruction newTarget)
        {
            foreach (var inst in _code)
            {
                if (ReferenceEquals(inst.Operand, oldTarget))
                {
                    inst.Operand = newTarget;
                }
                else if (inst.Operand is Instruction[] arr)
                {
                    for (var j = 0; j < arr.Length; j++)
                    {
                        if (ReferenceEquals(arr[j], oldTarget))
                            arr[j] = newTarget;
                    }
                }
            }
        }

        private void AnalyzeDefsAndUses()
        {
            for (var b = 0; b < _body.Blocks.Length; b++)
            {
                var insts = _body.Blocks[b].Instructions;
                for (var i = 0; i < insts.Length; i++)
                {
                    var inst = insts[i];
                    foreach (var res in IrSemantics.GetResults(inst))
                        _defs[res.Id] = (b, i, inst);
                    foreach (var op in IrSemantics.GetOperands(inst))
                        _useCounts[op.Id] = _useCounts.GetValueOrDefault(op.Id) + 1;
                }
                foreach (var op in IrSemantics.GetDirectTerminatorOperands(_body.Blocks[b].Terminator))
                    _useCounts[op.Id] = _useCounts.GetValueOrDefault(op.Id) + 1;
            }
        }

        private (ManagedValueType[] ValueTypes, int ValueTypesLength, Local[] LoweredLocals) PropagateAndAllocateLoweredLocals()
        {
            var valueLen = Math.Max(_body.ValueCount, 0);
            var valueTypes = valueLen > 0 ? ArrayPool<ManagedValueType>.Shared.Rent(valueLen) : [];
            if (valueLen > 0)
                Array.Clear(valueTypes, 0, valueLen);

            var localCount = _body.Locals.IsEmpty ? 0 : (int)_body.Locals.Sum(static g => g.Count);
            var localTypes = localCount > 0 ? ArrayPool<ManagedValueType>.Shared.Rent(localCount) : [];
            var fallbackIrTypes = localCount > 0 ? ArrayPool<IrType>.Shared.Rent(localCount) : [];
            if (localCount > 0)
                Array.Clear(localTypes, 0, localCount);

            var written = _workspace.WrittenLocals;
            written.Clear();

            try
            {
                var pos = 0;
                foreach (var group in _body.Locals)
                {
                    for (var c = 0u; c < group.Count; c++)
                        fallbackIrTypes[pos++] = group.Type;
                }

                var paramCount = _recovered.Parameters.Length;
                var sysObj = _typeModel.TypesByFullName.GetValueOrDefault("System.Object");
                var sysBool = _typeModel.TypesByFullName.GetValueOrDefault("System.Boolean");
                var sysInt32 = _typeModel.TypesByFullName.GetValueOrDefault("System.Int32");
                var sysInt64 = _typeModel.TypesByFullName.GetValueOrDefault("System.Int64");
                var sysSingle = _typeModel.TypesByFullName.GetValueOrDefault("System.Single");
                var sysDouble = _typeModel.TypesByFullName.GetValueOrDefault("System.Double");
                var sysString = _typeModel.TypesByFullName.GetValueOrDefault("System.String");
                var sysType = _typeModel.TypesByFullName.GetValueOrDefault("System.Type");
                var rtTypeHandle = _typeModel.TypesByFullName.GetValueOrDefault("System.RuntimeTypeHandle");
                var rtMethodHandle = _typeModel.TypesByFullName.GetValueOrDefault("System.RuntimeMethodHandle");
                var rtFieldHandle = _typeModel.TypesByFullName.GetValueOrDefault("System.RuntimeFieldHandle");

                static ManagedValueType ClassifyType(TypeInfo t, bool byAddress = false)
                {
                    if (t is null || t.FullName == "System.Void")
                        return ManagedValueType.Unresolved;
                    if (t.IsByRef || t.IsPointer)
                        return ManagedValueType.ByRef(t.ElementType);
                    if (byAddress)
                        return ManagedValueType.ByRef(t);
                    if (!t.IsValueType)
                        return ManagedValueType.ObjectReference(t);
                    return Il2CppRuntimeLayout.IsStructAggregate(t) ? ManagedValueType.Value(t) : ManagedValueType.Scalar(t);
                }

                ManagedValueType PrimitiveForIr(IrType irType) =>
                    irType switch
                    {
                        IrType.Int32 => ManagedValueType.Scalar(sysInt32),
                        IrType.Int64 => ManagedValueType.Scalar(sysInt64),
                        IrType.Float32 => ManagedValueType.Scalar(sysSingle),
                        IrType.Float64 => ManagedValueType.Scalar(sysDouble),
                        _ => ManagedValueType.Unresolved,
                    };

                ManagedValueType GetVal(IrValue v) => (uint)v.Id < (uint)valueLen ? valueTypes[v.Id] : ManagedValueType.Unresolved;

                bool SetVal(IrValue v, ManagedValueType next)
                {
                    if ((uint)v.Id >= (uint)valueLen || next.Kind == ManagedValueKind.Unresolved)
                        return false;
                    var joined = ManagedTypePropagation.JoinNativeValues(valueTypes[v.Id], next, v.Type, GetLayout());
                    if (joined == valueTypes[v.Id])
                        return false;
                    valueTypes[v.Id] = joined;
                    return true;
                }

                for (var p = 0; p < paramCount && p < localCount; p++)
                {
                    var mp = _recovered.Parameters[p];
                    localTypes[p] = ClassifyType(mp.ParameterType, byAddress: mp.IsThis && mp.ParameterType is { IsValueType: true });
                }

                for (var iter = 0; iter < 16; iter++)
                {
                    var changed = false;
                    foreach (var block in _body.Blocks)
                    {
                        foreach (var inst in block.Instructions)
                        {
                            switch (inst)
                            {
                                case IrLocalWrite lw when lw.Index < (uint)localCount:
                                {
                                    written.Add(lw.Index);
                                    var joined = ManagedTypePropagation.JoinNativeValues(
                                        localTypes[lw.Index],
                                        GetVal(lw.Value),
                                        fallbackIrTypes[lw.Index],
                                        GetLayout()
                                    );
                                    if (joined != localTypes[lw.Index])
                                    {
                                        localTypes[lw.Index] = joined;
                                        changed = true;
                                    }
                                    break;
                                }
                                case IrLocalRead lr when lr.Index < (uint)localCount:
                                    changed |= SetVal(lr.Result, localTypes[lr.Index]);
                                    break;
                                case IrConstant c:
                                    changed |= SetVal(
                                        c.Result,
                                        c.Bits == 0 && c.Result.Type is IrType.Int32 or IrType.Int64
                                            ? ManagedValueType.Zero
                                            : PrimitiveForIr(c.Result.Type)
                                    );
                                    break;
                                case IrNullConstant nc:
                                    changed |= SetVal(nc.Result, ManagedValueType.Null(nc.ReferenceType ?? sysObj));
                                    break;
                                case IrStringLiteral sl:
                                    changed |= SetVal(sl.Result, ManagedValueType.ObjectReference(sysString));
                                    break;
                                case IrTypeToken tt:
                                    changed |= SetVal(
                                        tt.Result,
                                        tt.AsSystemType ? ManagedValueType.ObjectReference(sysType) : ManagedValueType.Value(rtTypeHandle)
                                    );
                                    break;
                                case IrMethodToken mt:
                                    changed |= SetVal(mt.Result, new(ManagedValueKind.Value, rtMethodHandle, Method: mt.Method));
                                    break;
                                case IrFieldToken ft:
                                    changed |= SetVal(ft.Result, new(ManagedValueKind.Value, rtFieldHandle, Field: ft.Field));
                                    break;
                                case IrSlotAddress sa:
                                    changed |= SetVal(sa.Result, ManagedValueType.StackSlot(sa.SlotIndex, sa.SlotType));
                                    break;
                                case IrSlotLoad sld:
                                    changed |= SetVal(sld.Result, ClassifyType(sld.SlotType));
                                    break;
                                case IrFieldLoad fl:
                                    changed |= SetVal(fl.Result, ClassifyType(fl.FieldChain[^1].FieldType));
                                    break;
                                case IrFieldAddress fa:
                                    changed |= SetVal(fa.Result, ManagedValueType.ByRef(fa.FieldChain[^1].FieldType));
                                    break;
                                case IrStaticFieldLoad sfl:
                                    changed |= SetVal(sfl.Result, ClassifyType(sfl.FieldChain[^1].FieldType));
                                    break;
                                case IrStaticFieldAddress sfa:
                                    changed |= SetVal(sfa.Result, ManagedValueType.ByRef(sfa.FieldChain[^1].FieldType));
                                    break;
                                case IrIndirectLoad ild:
                                    changed |= SetVal(ild.Result, ClassifyType(ild.ValueType));
                                    break;
                                case IrNewArray na:
                                    changed |= SetVal(na.Result, ManagedValueType.ObjectReference(na.ArrayType));
                                    break;
                                case IrArrayLength al:
                                    changed |= SetVal(al.Result, ManagedValueType.Scalar(sysInt32));
                                    break;
                                case IrArrayLoad ald:
                                    changed |= SetVal(ald.Result, ClassifyType(ald.ElementType));
                                    break;
                                case IrArrayElementAddress aea:
                                    changed |= SetVal(aea.Result, ManagedValueType.ByRef(aea.ElementType));
                                    break;
                                case IrPointerOffset offset:
                                    changed |= SetVal(
                                        offset.Result,
                                        offset.Unmanaged
                                            ? ManagedValueType.Scalar(_typeModel.TypesByFullName["System.IntPtr"])
                                            : ManagedValueType.ByRef(offset.ElementType)
                                    );
                                    break;
                                case IrNewObject no:
                                    changed |= SetVal(no.Result, ManagedValueType.ObjectReference(no.ObjectType));
                                    break;
                                case IrNewDelegate nd:
                                    changed |= SetVal(nd.Result, ManagedValueType.ObjectReference(nd.DelegateType));
                                    break;
                                case IrBox b:
                                    changed |= SetVal(b.Result, ManagedValueType.ObjectReference(b.ValueType));
                                    break;
                                case IrUnbox u:
                                    changed |= SetVal(u.Result, u.UnboxAny ? ClassifyType(u.ValueType) : ManagedValueType.ByRef(u.ValueType));
                                    break;
                                case IrTypeCheck tc:
                                    changed |= SetVal(tc.Result, ManagedValueType.ObjectReference(tc.TargetType ?? sysObj));
                                    break;
                                case IrManagedCall { Result: { } callRes } mc:
                                    if (mc.Method is MethodInfo mi)
                                        changed |= SetVal(callRes, ClassifyType(mi.ReturnType));
                                    break;
                                case IrIsNull isNull:
                                    changed |= SetVal(isNull.Result, ManagedValueType.Scalar(sysBool));
                                    break;
                                case IrSelect sel:
                                    changed |= SetVal(
                                        sel.Result,
                                        ManagedTypePropagation.JoinNativeValues(
                                            GetVal(sel.WhenTrue),
                                            GetVal(sel.WhenFalse),
                                            sel.Result.Type,
                                            GetLayout()
                                        )
                                    );
                                    break;
                                case IrNumeric num:
                                    if (num.Operation is IrNumericOperation.Add or IrNumericOperation.Subtract)
                                    {
                                        var leftType = GetVal(num.Inputs[0]);
                                        var rightType = GetVal(num.Inputs[1]);
                                        var pointerType = leftType
                                            is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" }
                                            ? leftType
                                            : rightType;
                                        if (pointerType is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.IntPtr" or "System.UIntPtr" })
                                        {
                                            changed |= SetVal(num.Result, pointerType);
                                            break;
                                        }
                                    }
                                    var isCmp =
                                        num.Operation
                                        is IrNumericOperation.Equal
                                            or IrNumericOperation.NotEqual
                                            or IrNumericOperation.EqualZero
                                            or IrNumericOperation.LessSigned
                                            or IrNumericOperation.LessUnsigned
                                            or IrNumericOperation.GreaterSigned
                                            or IrNumericOperation.GreaterUnsigned
                                            or IrNumericOperation.LessOrEqualSigned
                                            or IrNumericOperation.LessOrEqualUnsigned
                                            or IrNumericOperation.GreaterOrEqualSigned
                                            or IrNumericOperation.GreaterOrEqualUnsigned;
                                    changed |= SetVal(
                                        num.Result,
                                        isCmp && sysBool is not null ? ManagedValueType.Scalar(sysBool) : PrimitiveForIr(num.Result.Type)
                                    );
                                    break;
                            }
                        }
                    }
                    if (!changed)
                        break;
                }

                if (localCount == 0)
                    return (valueTypes, valueLen, []);

                var locals = new Local[localCount];
                for (var i = 0; i < localCount; i++)
                {
                    if (i < paramCount && !written.Contains((uint)i))
                        continue;

                    var sig =
                        i < paramCount && localTypes[i].Kind is ManagedValueKind.Unresolved or ManagedValueKind.Conflict
                            ? _methodDef.Parameters[i].Type
                            : ResolveLocalTypeSig(localTypes[i], fallbackIrTypes[i]);

                    var loc = new Local(sig);
                    _cilBody.Variables.Add(loc);
                    locals[i] = loc;
                }
                return (valueTypes, valueLen, locals);
            }
            finally
            {
                if (localCount > 0)
                {
                    Array.Clear(localTypes, 0, localCount);
                    ArrayPool<ManagedValueType>.Shared.Return(localTypes);
                    ArrayPool<IrType>.Shared.Return(fallbackIrTypes);
                }
            }
        }

        private void ComputeInlineableValues()
        {
            var singleUseSite = _workspace.SingleUseSite;
            for (var b = 0; b < _body.Blocks.Length; b++)
            {
                var block = _body.Blocks[b];
                var insts = block.Instructions;

                // Map each value with 1 use in this block to the instruction index (or insts.Length for terminator) that consumes it.
                singleUseSite.Clear();
                for (var i = 0; i < insts.Length; i++)
                {
                    foreach (var op in IrSemantics.GetOperands(insts[i]))
                    {
                        if (_useCounts.GetValueOrDefault(op.Id) == 1 && _defs.TryGetValue(op.Id, out var def) && def.BlockIndex == b)
                            singleUseSite[op.Id] = i;
                    }
                }
                foreach (var op in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                {
                    if (_useCounts.GetValueOrDefault(op.Id) == 1 && _defs.TryGetValue(op.Id, out var def) && def.BlockIndex == b)
                        singleUseSite[op.Id] = insts.Length;
                }

                // Traverse bottom-up from consumers so multi-node pure expression trees mark inlineable recursively.
                bool CanInline(int valId, int rootConsumerIdx)
                {
                    if (!singleUseSite.ContainsKey(valId) || !_defs.TryGetValue(valId, out var def) || def.BlockIndex != b)
                        return false;
                    if (def.InstIndex >= rootConsumerIdx)
                        return false;

                    switch (def.Inst)
                    {
                        case IrConstant:
                        case IrNullConstant:
                        case IrStringLiteral:
                        case IrSlotAddress:
                        case IrFieldToken:
                        case IrMethodToken:
                        case IrTypeToken { AsSystemType: false }:
                            return true;

                        case IrLocalRead lr:
                            for (var k = def.InstIndex + 1; k < rootConsumerIdx; k++)
                            {
                                if (insts[k] is IrLocalWrite lw && lw.Index == lr.Index)
                                    return false;
                            }
                            return true;

                        case IrNumeric num when IrSemantics.IsPureExpression(num):
                            foreach (var input in num.Inputs)
                            {
                                if (!CanInline(input.Id, rootConsumerIdx))
                                    return false;
                            }
                            return true;

                        default:
                            return false;
                    }
                }

                void TryMarkTree(int valId, int rootConsumerIdx)
                {
                    if (!CanInline(valId, rootConsumerIdx))
                        return;
                    if (!_inlineValues.Add(valId))
                        return;
                    var defInst = _defs[valId].Inst;
                    foreach (var child in IrSemantics.GetOperands(defInst))
                        TryMarkTree(child.Id, rootConsumerIdx);
                }

                foreach (var op in IrSemantics.GetDirectTerminatorOperands(block.Terminator))
                    TryMarkTree(op.Id, insts.Length);

                for (var i = insts.Length - 1; i >= 0; i--)
                {
                    if (IrSemantics.GetResults(insts[i]) is [var selfRes] && _inlineValues.Contains(selfRes.Id))
                        continue;
                    foreach (var op in IrSemantics.GetOperands(insts[i]))
                        TryMarkTree(op.Id, i);
                }
            }
        }

        private Local GetOrCreateValueLocal(IrValue value, TypeSig fallbackSig)
        {
            if (_valueLocals.TryGetValue(value.Id, out var existing))
                return existing;
            var sig = fallbackSig;
            if (sig is null)
            {
                var vt = GetManagedType(value);
                sig = vt.Kind is not (ManagedValueKind.Unresolved or ManagedValueKind.Conflict or ManagedValueKind.ZeroConstant)
                    ? ResolveLocalTypeSig(vt, value.Type)
                    : DefaultIrTypeSig(value.Type);
            }
            var loc = new Local(sig);
            _cilBody.Variables.Add(loc);
            _valueLocals[value.Id] = loc;
            return loc;
        }

        private Local RentScratchLocal(TypeSig sig)
        {
            sig = sig.RemovePinnedAndModifiers();
            for (var i = 0; i < _scratchPool.Count; i++)
            {
                var entry = _scratchPool[i];
                if (!entry.InUse && new SigComparer().Equals(entry.Type, sig))
                {
                    _scratchPool[i] = (entry.Type, entry.Local, true);
                    return entry.Local;
                }
            }
            var loc = new Local(sig);
            _cilBody.Variables.Add(loc);
            _scratchPool.Add((sig, loc, true));
            return loc;
        }

        private void ReleaseScratchLocal(Local local)
        {
            for (var i = 0; i < _scratchPool.Count; i++)
            {
                if (ReferenceEquals(_scratchPool[i].Local, local))
                {
                    _scratchPool[i] = (_scratchPool[i].Type, local, false);
                    return;
                }
            }
        }

        private ManagedValueType GetManagedType(IrValue value) =>
            (uint)value.Id < (uint)_loweredValueTypesLength ? _loweredValueTypes[value.Id] : ManagedValueType.Unresolved;

        private bool IsZeroConstant(IrValue value) =>
            _defs.TryGetValue(value.Id, out var def)
            && def.Inst is IrConstant { Bits: 0 }
            && value.Type is IrType.Int32 or IrType.Int64 or IrType.ExternalReference or IrType.FunctionReference;

        private TypeSig ResolveLocalTypeSig(ManagedValueType vt, IrType fallbackIrType)
        {
            switch (vt.Kind)
            {
                case ManagedValueKind.ObjectReference:
                case ManagedValueKind.Null:
                    return vt.Type is { IsValueType: false, IsByRef: false, IsPointer: false }
                        ? _resolver.ResolveTypeSig(vt.Type)
                        : _module.CorLibTypes.Object;

                case ManagedValueKind.Value:
                case ManagedValueKind.Scalar:
                    return vt.Type is not null ? _resolver.ResolveTypeSig(vt.Type) : DefaultIrTypeSig(fallbackIrType);

                case ManagedValueKind.ByRef:
                case ManagedValueKind.StackSlotAddress:
                    var elemSig = vt.Type is not null ? _resolver.ResolveTypeSig(vt.Type) : _module.CorLibTypes.Byte;
                    return elemSig.ElementType == ElementType.Void ? new PtrSig(elemSig) : new ByRefSig(elemSig);

                default:
                    return DefaultIrTypeSig(fallbackIrType);
            }
        }

        private TypeSig DefaultIrTypeSig(IrType irType) =>
            irType switch
            {
                IrType.Int32 => _module.CorLibTypes.Int32,
                IrType.Int64 => _module.CorLibTypes.Int64,
                IrType.Float32 => _module.CorLibTypes.Single,
                IrType.Float64 => _module.CorLibTypes.Double,
                _ => _module.CorLibTypes.Object,
            };

        private TypeSig PushValue(IrValue value)
        {
            if (_inlineValues.Contains(value.Id) && _defs.TryGetValue(value.Id, out var def))
                return EmitValueProducingInstruction(def.Inst);

            if (_valueLocals.TryGetValue(value.Id, out var loc))
            {
                Emit(OpCodes.Ldloc, loc);
                return loc.Type;
            }

            throw Abort(EmissionStatus.ValidationFailed, 0, $"SSA value %{value.Id} was used before emission.");
        }

        private void PushValueAs(IrValue value, TypeSig expectedSig, ulong address)
        {
            expectedSig = expectedSig.RemovePinnedAndModifiers();
            var expectedSlot = CilBodyValidator.ClassifyTypeSig(expectedSig, _resolver);

            if (IsZeroConstant(value))
            {
                switch (expectedSlot.Kind)
                {
                    case CilBodyValidator.StackSlotKind.Object:
                        Emit(OpCodes.Ldnull);
                        return;

                    case CilBodyValidator.StackSlotKind.I4:
                        EmitLdcI4(0);
                        return;

                    case CilBodyValidator.StackSlotKind.I8:
                        EmitLdcI8(0);
                        return;

                    case CilBodyValidator.StackSlotKind.Float:
                        if (expectedSig.ElementType == ElementType.R4)
                            Emit(OpCodes.Ldc_R4, 0f);
                        else
                            Emit(OpCodes.Ldc_R8, 0.0);
                        return;

                    case CilBodyValidator.StackSlotKind.NativeInt:
                        EmitLdcI4(0);
                        Emit(expectedSig.ElementType == ElementType.U ? OpCodes.Conv_U : OpCodes.Conv_I);
                        return;

                    case CilBodyValidator.StackSlotKind.ByRef:
                        EmitLdcI4(0);
                        Emit(OpCodes.Conv_U);
                        return;

                    case CilBodyValidator.StackSlotKind.ValueType:
                    case CilBodyValidator.StackSlotKind.GenericParam:
                        EmitDefaultValue(expectedSig);
                        return;
                }
            }

            if (
                expectedSlot.Kind == CilBodyValidator.StackSlotKind.Float
                && _defs.TryGetValue(value.Id, out var constDef)
                && constDef.Inst is IrConstant bitConst
            )
            {
                if (expectedSig.ElementType == ElementType.R4 && value.Type == IrType.Int32)
                {
                    Emit(OpCodes.Ldc_R4, BitConverter.UInt32BitsToSingle((uint)bitConst.Bits));
                    return;
                }
                if (expectedSig.ElementType == ElementType.R8 && value.Type == IrType.Int64)
                {
                    Emit(OpCodes.Ldc_R8, BitConverter.UInt64BitsToDouble(bitConst.Bits));
                    return;
                }
            }

            var actualSig = PushValue(value);
            CoerceStackTop(actualSig, expectedSig, address);
        }

        private void CoerceStackTop(TypeSig actualSig, TypeSig expectedSig, ulong address)
        {
            actualSig = actualSig?.RemovePinnedAndModifiers();
            expectedSig = expectedSig?.RemovePinnedAndModifiers();
            if (actualSig is null || expectedSig is null)
                return;

            var actualSlot = CilBodyValidator.ClassifyTypeSig(actualSig, _resolver);
            var expectedSlot = CilBodyValidator.ClassifyTypeSig(expectedSig, _resolver);

            if (CilBodyValidator.IsCompatibleWithTarget(actualSlot, expectedSig, _resolver))
            {
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.Float && actualSig.ElementType != expectedSig.ElementType)
                {
                    if (expectedSig.ElementType == ElementType.R4)
                        Emit(OpCodes.Conv_R4);
                    else if (expectedSig.ElementType == ElementType.R8)
                        Emit(OpCodes.Conv_R8);
                }
                return;
            }

            if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam && expectedSlot.Kind == CilBodyValidator.StackSlotKind.Object)
            {
                Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                return;
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
            {
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.Null)
                {
                    Emit(OpCodes.Pop);
                    EmitDefaultValue(expectedSig);
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.Object)
                {
                    Emit(OpCodes.Unbox_Any, expectedSig.ToTypeDefOrRef());
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
                {
                    Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                    Emit(OpCodes.Unbox_Any, expectedSig.ToTypeDefOrRef());
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.I4)
                {
                    Emit(OpCodes.Box, _module.CorLibTypes.Int32.ToTypeDefOrRef());
                    Emit(OpCodes.Unbox_Any, expectedSig.ToTypeDefOrRef());
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.I8)
                {
                    Emit(OpCodes.Box, _module.CorLibTypes.Int64.ToTypeDefOrRef());
                    Emit(OpCodes.Unbox_Any, expectedSig.ToTypeDefOrRef());
                    return;
                }
            }

            // Unwrap wasm32 single-element scalar/reference struct values on the stack when a scalar/pointer/reference is expected.
            if (
                actualSlot.Kind == CilBodyValidator.StackSlotKind.ValueType
                && expectedSlot.Kind
                    is CilBodyValidator.StackSlotKind.I4
                        or CilBodyValidator.StackSlotKind.I8
                        or CilBodyValidator.StackSlotKind.Float
                        or CilBodyValidator.StackSlotKind.NativeInt
                        or CilBodyValidator.StackSlotKind.Object
                        or CilBodyValidator.StackSlotKind.GenericParam
                && TryUnwrapSingleScalarField(actualSig, expectedSlot, out var unwrappedSig)
            )
            {
                CoerceStackTop(unwrappedSig, expectedSig, address);
                return;
            }

            // Wrap a scalar/pointer/reference into a wasm32 single-element struct when a ValueType is expected.
            if (
                expectedSlot.Kind == CilBodyValidator.StackSlotKind.ValueType
                && actualSlot.Kind
                    is CilBodyValidator.StackSlotKind.I4
                        or CilBodyValidator.StackSlotKind.I8
                        or CilBodyValidator.StackSlotKind.Float
                        or CilBodyValidator.StackSlotKind.NativeInt
                        or CilBodyValidator.StackSlotKind.Object
                        or CilBodyValidator.StackSlotKind.Null
                        or CilBodyValidator.StackSlotKind.GenericParam
                && TryWrapSingleScalarField(actualSig, actualSlot, expectedSig, address)
            )
            {
                return;
            }

            // Spill a ValueType or GenericParam on the stack to a local when a ByRef (&T) is expected, or convert raw address integers via conv.u.
            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.ByRef)
            {
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.ValueType or CilBodyValidator.StackSlotKind.GenericParam)
                {
                    var spill = new Local(actualSig);
                    _cilBody.Variables.Add(spill);
                    Emit(OpCodes.Stloc, spill);
                    Emit(OpCodes.Ldloca, spill);
                    return;
                }
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.I4 or CilBodyValidator.StackSlotKind.I8)
                {
                    Emit(OpCodes.Conv_U);
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.Object)
                {
                    EmitBitcastViaScratch(_module.CorLibTypes.Object, OpCodes.Ldind_I);
                    return;
                }
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.NativeInt)
            {
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.I4 or CilBodyValidator.StackSlotKind.I8 or CilBodyValidator.StackSlotKind.ByRef)
                {
                    Emit(expectedSig.ElementType == ElementType.U ? OpCodes.Conv_U : OpCodes.Conv_I);
                    return;
                }
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.GenericParam)
                {
                    if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
                        Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                    EmitBitcastViaScratch(_module.CorLibTypes.Object, OpCodes.Ldind_I);
                    return;
                }
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.Float)
            {
                if (expectedSig.ElementType == ElementType.R4 && actualSlot.Kind == CilBodyValidator.StackSlotKind.I4)
                {
                    EmitBitcastViaScratch(_module.CorLibTypes.Int32, OpCodes.Ldind_R4);
                    return;
                }
                if (expectedSig.ElementType == ElementType.R4 && actualSlot.Kind == CilBodyValidator.StackSlotKind.I8)
                {
                    Emit(OpCodes.Conv_I4);
                    EmitBitcastViaScratch(_module.CorLibTypes.Int32, OpCodes.Ldind_R4);
                    return;
                }
                if (expectedSig.ElementType == ElementType.R8 && actualSlot.Kind == CilBodyValidator.StackSlotKind.I8)
                {
                    EmitBitcastViaScratch(_module.CorLibTypes.Int64, OpCodes.Ldind_R8);
                    return;
                }
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.I4)
            {
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.NativeInt or CilBodyValidator.StackSlotKind.I8)
                {
                    Emit(OpCodes.Conv_I4);
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.ByRef)
                {
                    Emit(OpCodes.Conv_U);
                    Emit(OpCodes.Conv_I4);
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.Float && actualSig.ElementType == ElementType.R4)
                {
                    EmitBitcastViaScratch(_module.CorLibTypes.Single, OpCodes.Ldind_I4);
                    return;
                }
                if (
                    expectedSig.ElementType == ElementType.Boolean
                    && actualSlot.Kind is CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.GenericParam
                )
                {
                    if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
                        Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                    Emit(OpCodes.Ldnull);
                    Emit(OpCodes.Cgt_Un);
                    return;
                }
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.GenericParam)
                {
                    if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
                        Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                    EmitBitcastViaScratch(_module.CorLibTypes.Object, OpCodes.Ldind_I);
                    Emit(OpCodes.Conv_I4);
                    return;
                }
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.I8)
            {
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.I4 or CilBodyValidator.StackSlotKind.NativeInt)
                {
                    Emit(expectedSig.ElementType == ElementType.U8 ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.ByRef)
                {
                    Emit(OpCodes.Conv_U);
                    Emit(expectedSig.ElementType == ElementType.U8 ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
                    return;
                }
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.Float && actualSig.ElementType == ElementType.R8)
                {
                    EmitBitcastViaScratch(_module.CorLibTypes.Double, OpCodes.Ldind_I8);
                    return;
                }
                if (actualSlot.Kind is CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.GenericParam)
                {
                    if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
                        Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                    EmitBitcastViaScratch(_module.CorLibTypes.Object, OpCodes.Ldind_I);
                    Emit(expectedSig.ElementType == ElementType.U8 ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
                    return;
                }
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.Object && actualSlot.Kind == CilBodyValidator.StackSlotKind.ValueType)
            {
                Emit(OpCodes.Box, actualSig.ToTypeDefOrRef());
                return;
            }

            if (
                expectedSlot.Kind == CilBodyValidator.StackSlotKind.Object
                && actualSlot.Kind is CilBodyValidator.StackSlotKind.I4 or CilBodyValidator.StackSlotKind.NativeInt
            )
            {
                if (actualSlot.Kind == CilBodyValidator.StackSlotKind.I4)
                    Emit(OpCodes.Conv_U);
                EmitBitcastViaScratch(_module.CorLibTypes.UIntPtr, OpCodes.Ldind_Ref);
                return;
            }

            if (TryCoerceUnmanagedValueType(actualSig, actualSlot, expectedSig, expectedSlot))
                return;

            throw Abort(
                EmissionStatus.Unsupported,
                address,
                $"Cannot coerce stack value '{actualSig}' ({actualSlot.Kind}) to '{expectedSig}' ({expectedSlot.Kind})."
            );
        }

        private Il2CppRuntimeLayout GetLayout() => _layout ??= new Il2CppRuntimeLayout(_typeModel);

        private void EmitDefaultValue(TypeSig sig)
        {
            var zeroLoc = RentScratchLocal(sig);
            Emit(OpCodes.Ldloca, zeroLoc);
            Emit(OpCodes.Initobj, sig.ToTypeDefOrRef());
            Emit(OpCodes.Ldloc, zeroLoc);
            ReleaseScratchLocal(zeroLoc);
        }

        private void EmitBitcastViaScratch(TypeSig sourceSig, OpCode loadOpCode)
        {
            var srcLoc = RentScratchLocal(sourceSig);
            Emit(OpCodes.Stloc, srcLoc);
            Emit(OpCodes.Ldloca, srcLoc);
            Emit(loadOpCode);
            ReleaseScratchLocal(srcLoc);
        }

        private void EmitScalarToValueTypeBitcast(TypeSig scalarSig, OpCode stindOp, TypeSig targetStructSig)
        {
            var valLoc = RentScratchLocal(scalarSig);
            var vtLoc = RentScratchLocal(targetStructSig);
            Emit(OpCodes.Stloc, valLoc);
            Emit(OpCodes.Ldloca, vtLoc);
            Emit(OpCodes.Initobj, targetStructSig.ToTypeDefOrRef());
            Emit(OpCodes.Ldloca, vtLoc);
            Emit(OpCodes.Ldloc, valLoc);
            Emit(stindOp);
            Emit(OpCodes.Ldloc, vtLoc);
            ReleaseScratchLocal(vtLoc);
            ReleaseScratchLocal(valLoc);
        }

        private bool TryCoerceUnmanagedValueType(
            TypeSig actualSig,
            CilBodyValidator.StackSlot actualSlot,
            TypeSig expectedSig,
            CilBodyValidator.StackSlot expectedSlot
        )
        {
            if (actualSlot.Kind == CilBodyValidator.StackSlotKind.ValueType && TryGetUnmanagedValueTypeSize(actualSig, out var srcSize))
            {
                switch (expectedSlot.Kind)
                {
                    case CilBodyValidator.StackSlotKind.I8:
                        if (srcSize == 8)
                        {
                            EmitBitcastViaScratch(actualSig, OpCodes.Ldind_I8);
                            return true;
                        }
                        if (srcSize is 1 or 2 or 4)
                        {
                            var ldNarrow = srcSize switch
                            {
                                1 => OpCodes.Ldind_U1,
                                2 => OpCodes.Ldind_U2,
                                _ => OpCodes.Ldind_U4,
                            };
                            EmitBitcastViaScratch(actualSig, ldNarrow);
                            Emit(OpCodes.Conv_U8);
                            return true;
                        }
                        break;

                    case CilBodyValidator.StackSlotKind.I4:
                        if (srcSize is 1 or 2 or 4 or 8)
                        {
                            var ld4 = srcSize switch
                            {
                                1 => OpCodes.Ldind_U1,
                                2 => OpCodes.Ldind_U2,
                                _ => OpCodes.Ldind_I4,
                            };
                            EmitBitcastViaScratch(actualSig, ld4);
                            return true;
                        }
                        break;

                    case CilBodyValidator.StackSlotKind.NativeInt when srcSize == GetLayout().PointerSize:
                        EmitBitcastViaScratch(actualSig, OpCodes.Ldind_I);
                        return true;

                    case CilBodyValidator.StackSlotKind.Float:
                        if (expectedSig.ElementType == ElementType.R4 && srcSize is 4 or 8)
                        {
                            EmitBitcastViaScratch(actualSig, OpCodes.Ldind_R4);
                            return true;
                        }
                        if (expectedSig.ElementType == ElementType.R8 && srcSize == 8)
                        {
                            EmitBitcastViaScratch(actualSig, OpCodes.Ldind_R8);
                            return true;
                        }
                        break;

                    case CilBodyValidator.StackSlotKind.ValueType
                        when TryGetUnmanagedValueTypeSize(expectedSig, out var dstVtSize) && srcSize == dstVtSize:
                    {
                        var srcLoc = RentScratchLocal(actualSig);
                        Emit(OpCodes.Stloc, srcLoc);
                        Emit(OpCodes.Ldloca, srcLoc);
                        Emit(OpCodes.Ldobj, expectedSig.ToTypeDefOrRef());
                        ReleaseScratchLocal(srcLoc);
                        return true;
                    }
                }
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.ValueType && TryGetUnmanagedValueTypeSize(expectedSig, out var dstSize))
            {
                switch (actualSlot.Kind)
                {
                    case CilBodyValidator.StackSlotKind.I8 when dstSize == 8:
                        EmitScalarToValueTypeBitcast(_module.CorLibTypes.Int64, OpCodes.Stind_I8, expectedSig);
                        return true;

                    case CilBodyValidator.StackSlotKind.I4 when dstSize is 1 or 2 or 4:
                    {
                        var stOp = dstSize switch
                        {
                            1 => OpCodes.Stind_I1,
                            2 => OpCodes.Stind_I2,
                            _ => OpCodes.Stind_I4,
                        };
                        EmitScalarToValueTypeBitcast(_module.CorLibTypes.Int32, stOp, expectedSig);
                        return true;
                    }

                    case CilBodyValidator.StackSlotKind.NativeInt when dstSize == GetLayout().PointerSize:
                        EmitScalarToValueTypeBitcast(_module.CorLibTypes.IntPtr, OpCodes.Stind_I, expectedSig);
                        return true;

                    case CilBodyValidator.StackSlotKind.Float:
                        if (actualSig.ElementType == ElementType.R4 && dstSize == 4)
                        {
                            EmitScalarToValueTypeBitcast(_module.CorLibTypes.Single, OpCodes.Stind_R4, expectedSig);
                            return true;
                        }
                        if (actualSig.ElementType == ElementType.R8 && dstSize == 8)
                        {
                            EmitScalarToValueTypeBitcast(_module.CorLibTypes.Double, OpCodes.Stind_R8, expectedSig);
                            return true;
                        }
                        break;
                }
            }

            if (actualSlot.Kind == CilBodyValidator.StackSlotKind.ValueType && !TryGetUnmanagedValueTypeSize(actualSig, out _))
            {
                if (TryFindFirstInstanceField(actualSig, out var firstField))
                {
                    var firstFieldSig = ResolveFieldActualSig(firstField);
                    if (CilBodyValidator.IsCompatibleWithTarget(CilBodyValidator.ClassifyTypeSig(firstFieldSig, _resolver), expectedSig, _resolver))
                    {
                        Emit(OpCodes.Ldfld, firstField);
                        return true;
                    }
                }
                if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.I8)
                {
                    EmitBitcastViaScratch(actualSig, OpCodes.Ldind_I8);
                    return true;
                }
            }

            return false;
        }

        private bool TryUnwrapSingleScalarField(TypeSig structSig, CilBodyValidator.StackSlot expectedSlot, out TypeSig fieldSig)
        {
            fieldSig = null;
            if (!TryFindSingleInstanceField(structSig, out var field))
                return false;
            var resolvedFieldSig = ResolveFieldActualSig(field);
            var fieldSlot = CilBodyValidator.ClassifyTypeSig(resolvedFieldSig, _resolver);

            // Follow nested single-field wrapper structs (e.g. DocumentNameBlobHandle -> BlobHandle -> int) when compatible.
            if (fieldSlot.Kind == CilBodyValidator.StackSlotKind.ValueType)
            {
                Emit(OpCodes.Ldfld, field);
                if (TryUnwrapSingleScalarField(resolvedFieldSig, expectedSlot, out fieldSig))
                    return true;
                _code.RemoveAt(_code.Count - 1);
                return false;
            }

            if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.Object)
            {
                if (fieldSlot.Kind is not (CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.GenericParam))
                    return false;
            }
            else if (expectedSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
            {
                if (fieldSlot.Kind is not (CilBodyValidator.StackSlotKind.GenericParam or CilBodyValidator.StackSlotKind.Object))
                    return false;
            }
            else if (
                fieldSlot.Kind
                is not (
                    CilBodyValidator.StackSlotKind.I4
                    or CilBodyValidator.StackSlotKind.I8
                    or CilBodyValidator.StackSlotKind.Float
                    or CilBodyValidator.StackSlotKind.NativeInt
                )
            )
            {
                return false;
            }

            Emit(OpCodes.Ldfld, field);
            fieldSig = resolvedFieldSig;
            return true;
        }

        private bool TryWrapSingleScalarField(TypeSig actualSig, CilBodyValidator.StackSlot actualSlot, TypeSig structSig, ulong address)
        {
            if (!CanWrapIntoSingleScalarField(actualSlot, structSig))
                return false;
            if (!TryFindSingleInstanceField(structSig, out var field))
                return false;
            var fieldTypeSig = ResolveFieldActualSig(field);
            CoerceStackTop(actualSig, fieldTypeSig, address);

            var valScratch = RentScratchLocal(fieldTypeSig);
            var structScratch = RentScratchLocal(structSig);
            Emit(OpCodes.Stloc, valScratch);
            Emit(OpCodes.Ldloca, structScratch);
            Emit(OpCodes.Initobj, structSig.ToTypeDefOrRef());
            Emit(OpCodes.Ldloca, structScratch);
            Emit(OpCodes.Ldloc, valScratch);
            Emit(OpCodes.Stfld, field);
            Emit(OpCodes.Ldloc, structScratch);
            ReleaseScratchLocal(structScratch);
            ReleaseScratchLocal(valScratch);
            return true;
        }

        private bool CanWrapIntoSingleScalarField(CilBodyValidator.StackSlot actualSlot, TypeSig structSig)
        {
            if (!TryFindSingleInstanceField(structSig, out var field))
                return false;
            var fieldTypeSig = ResolveFieldActualSig(field);
            var fieldSlot = CilBodyValidator.ClassifyTypeSig(fieldTypeSig, _resolver);
            if (fieldSlot.Kind == CilBodyValidator.StackSlotKind.ValueType)
                return CanWrapIntoSingleScalarField(actualSlot, fieldTypeSig);
            if (actualSlot.Kind is CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.Null)
                return fieldSlot.Kind is CilBodyValidator.StackSlotKind.Object or CilBodyValidator.StackSlotKind.GenericParam;
            if (actualSlot.Kind == CilBodyValidator.StackSlotKind.GenericParam)
                return fieldSlot.Kind is CilBodyValidator.StackSlotKind.GenericParam or CilBodyValidator.StackSlotKind.Object;
            return fieldSlot.Kind
                is CilBodyValidator.StackSlotKind.I4
                    or CilBodyValidator.StackSlotKind.I8
                    or CilBodyValidator.StackSlotKind.Float
                    or CilBodyValidator.StackSlotKind.NativeInt;
        }

        private bool TryFindSingleInstanceField(TypeSig structSig, out IField singleField)
        {
            singleField = null;
            structSig = structSig?.RemovePinnedAndModifiers();
            if (structSig is GenericInstSig { GenericType: ValueTypeSig genericVt })
            {
                var defInfo = LookupTypeDefInfo(genericVt.TypeDefOrRef);
                if (defInfo is null || !Il2CppRuntimeLayout.IsStructAggregate(defInfo))
                    return false;
                var defFields = defInfo.DeclaredFields.Where(static f => !f.IsStatic).Take(2).ToArray();
                if (defFields.Length != 1)
                    return false;
                var openField = defFields[0].RootDefinition;
                singleField = new MemberRefUser(
                    _module,
                    openField.Name,
                    new FieldSig(_resolver.ResolveTypeSig(openField.FieldType)),
                    structSig.ToTypeDefOrRef()
                );
                return true;
            }

            if (structSig is not ValueTypeSig vtSig)
                return false;
            var typeInfo = LookupTypeDefInfo(vtSig.TypeDefOrRef);
            if (typeInfo is null || !Il2CppRuntimeLayout.IsStructAggregate(typeInfo))
                return false;
            var instanceFields = typeInfo.DeclaredFields.Where(static f => !f.IsStatic).Take(2).ToArray();
            if (instanceFields.Length != 1)
                return false;
            singleField = _resolver.ResolveField(instanceFields[0]);
            return true;
        }

        private bool TryFindFirstInstanceField(TypeSig structSig, out IField firstField)
        {
            firstField = null;
            structSig = structSig?.RemovePinnedAndModifiers();
            if (structSig is GenericInstSig { GenericType: ValueTypeSig genericVt })
            {
                var defInfo = LookupTypeDefInfo(genericVt.TypeDefOrRef);
                if (defInfo is null || !Il2CppRuntimeLayout.IsStructAggregate(defInfo))
                    return false;
                var firstDef = defInfo.DeclaredFields.FirstOrDefault(static f => !f.IsStatic);
                if (firstDef is null)
                    return false;
                var openField = firstDef.RootDefinition;
                firstField = new MemberRefUser(
                    _module,
                    openField.Name,
                    new FieldSig(_resolver.ResolveTypeSig(openField.FieldType)),
                    structSig.ToTypeDefOrRef()
                );
                return true;
            }
            if (
                structSig is ValueTypeSig vtSig
                && LookupTypeDefInfo(vtSig.TypeDefOrRef) is { } typeInfo
                && Il2CppRuntimeLayout.IsStructAggregate(typeInfo)
            )
            {
                var first = typeInfo.DeclaredFields.FirstOrDefault(static f => !f.IsStatic);
                if (first is not null)
                {
                    firstField = _resolver.ResolveField(first);
                    return true;
                }
            }
            return false;
        }

        private bool TryGetUnmanagedValueTypeSize(TypeSig sig, out int byteSize)
        {
            byteSize = 0;
            if (TryResolveTypeInfo(sig) is not { IsValueType: true } typeInfo)
                return false;
            byteSize = GetLayout().GetValueStorageSize(typeInfo);
            return byteSize > 0;
        }

        private TypeInfo TryResolveTypeInfo(TypeSig sig)
        {
            sig = sig?.RemovePinnedAndModifiers();
            if (sig is null)
                return null;

            switch (sig)
            {
                case ValueTypeSig vtSig:
                    return LookupTypeDefInfo(vtSig.TypeDefOrRef);

                case ClassSig clsSig:
                    return LookupTypeDefInfo(clsSig.TypeDefOrRef);

                case GenericInstSig giSig:
                {
                    var genericDef = LookupTypeDefInfo(giSig.GenericType?.TypeDefOrRef);
                    if (genericDef is null || !genericDef.IsGenericTypeDefinition)
                        return null;
                    var defArgs = genericDef.GetGenericArguments();
                    if (defArgs.Length != giSig.GenericArguments.Count)
                        return null;
                    var resolvedArgs = new TypeInfo[defArgs.Length];
                    for (var i = 0; i < defArgs.Length; i++)
                    {
                        resolvedArgs[i] = TryResolveTypeInfo(giSig.GenericArguments[i]);
                        if (resolvedArgs[i] is null)
                            return null;
                    }
                    return genericDef.MakeGenericType(resolvedArgs);
                }

                case SZArraySig szSig:
                    return TryResolveTypeInfo(szSig.Next)?.MakeArrayType(1);

                case PtrSig ptrSig:
                    return TryResolveTypeInfo(ptrSig.Next)?.MakePointerType();

                default:
                    var corLibFullName = sig.ElementType switch
                    {
                        ElementType.Boolean => "System.Boolean",
                        ElementType.Char => "System.Char",
                        ElementType.I1 => "System.SByte",
                        ElementType.U1 => "System.Byte",
                        ElementType.I2 => "System.Int16",
                        ElementType.U2 => "System.UInt16",
                        ElementType.I4 => "System.Int32",
                        ElementType.U4 => "System.UInt32",
                        ElementType.I8 => "System.Int64",
                        ElementType.U8 => "System.UInt64",
                        ElementType.R4 => "System.Single",
                        ElementType.R8 => "System.Double",
                        ElementType.I => "System.IntPtr",
                        ElementType.U => "System.UIntPtr",
                        ElementType.String => "System.String",
                        ElementType.Object => "System.Object",
                        _ => null,
                    };
                    return corLibFullName is not null ? _typeModel.TypesByFullName.GetValueOrDefault(corLibFullName) : null;
            }
        }

        private TypeInfo LookupTypeDefInfo(ITypeDefOrRef tdr)
        {
            var fullName = tdr?.FullName?.Replace('/', '+');
            return string.IsNullOrEmpty(fullName) ? null : _typeModel.TypesByFullName.GetValueOrDefault(fullName);
        }

        private static TypeSig ResolveFieldActualSig(IField field) =>
            field.DeclaringType is TypeSpec { TypeSig: GenericInstSig gi }
                ? CilBodyValidator.SubstituteGenericSig(field.FieldSig.Type, gi.GenericArguments, null)
                : field.FieldSig.Type;

        private void Emit(OpCode opCode) => _code.Add(opCode.ToInstruction());

        private void Emit(OpCode opCode, object operand) => _code.Add(new Instruction(opCode, operand));

        private void EmitLdcI4(int value) => _code.Add(Instruction.CreateLdcI4(value));

        private void EmitLdcI8(long value) => _code.Add(OpCodes.Ldc_I8.ToInstruction(value));

        private static EmissionAbortException Abort(EmissionStatus status, ulong address, string message) => new(status, address, message);
    }
}
