using System.Collections.Concurrent;
using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Frontends.Wasm;

public sealed partial class WasmFrontend : IManagedFrontend
{
    private readonly Dictionary<uint, string> _exportNamesByFunction = [];
    private readonly ConcurrentDictionary<(uint Index, RuntimeHelperLayoutHints Hints), RuntimeHelperInfo> _helperCache = new();
    private readonly ConcurrentDictionary<uint, IrMethodBody> _helperBodyCache = new();
    private readonly ConcurrentDictionary<uint, ulong> _readParametersMaskCache = new();
    private uint? _memoryMoveTarget;

    /// <inheritdoc />
    public TypeModel TypeModel => _model;

    /// <inheritdoc />
    public uint? StackPointerGlobalIndex => _image.Globals.Count > 0 && _image.Globals[0] is { Type: 0x7F, Mutable: true } ? 0u : null;

    /// <inheritdoc />
    public int StackPointerAlignment =>
        // The Emscripten wasm32 C ABI maintains a 16-byte aligned shadow stack
        // at function boundaries. Require the image's initial stack to agree.
        StackPointerGlobalIndex is { } index
        && _image.Globals[(int)index].Value is { } value
        && (value & 15) == 0
            ? 16
            : 1;

    /// <inheritdoc />
    public bool TryGetNativeBody(IrFunctionTarget target, out IrMethodBody body)
    {
        body = null;
        if (target.Identity >= (ulong)_image.Functions.Count || target.CodeAddress is null)
            return false;
        var function = _image.Functions[(int)target.Identity];
        if (function.End == 0 || target.CodeAddress != WasmReader.CodeAddressBase + function.Start)
            return false;
        body = TryGetCachedHelperBody((uint)target.Identity);
        return body is not null;
    }

    private IrMethodBody TryGetCachedHelperBody(uint fnIndex)
    {
        var function = _image.Functions[(int)fnIndex];
        if (function.End == 0 || function.End - function.Start > 4096)
            return null;
        return _helperBodyCache.GetOrAdd(
            fnIndex,
            index =>
            {
                var translated = Translate(index);
                return translated.Status == TranslationStatus.Translated ? MethodAnalysis.Simplify(translated.Body).Body : null;
            }
        );
    }

    private void InitializeHelperMetadata()
    {
        foreach (var export in _image.GetExports())
        {
            if (_functionsByAddress.TryGetValue(export.VirtualAddress, out var fnIndex))
                _exportNamesByFunction.TryAdd(fnIndex, export.Name);
        }
        if (_model is not null)
        {
            foreach (var (apiName, va) in _model.Package.Binary.APIExports)
            {
                if (_functionsByAddress.TryGetValue(va, out var fnIndex))
                    _exportNamesByFunction.TryAdd(fnIndex, apiName);
            }
            // The core library declares the byte-copy contract even in stripped
            // images. Only bind a wrapper forwarding its three arguments verbatim.
            if (
                _model.TypesByFullName.TryGetValue("System.Runtime.RuntimeImports", out var imports)
                && imports.Assembly == _model.TypesByFullName["System.Object"].Assembly
            )
            {
                foreach (var method in imports.DeclaredMethods)
                {
                    if (
                        method.Name != "Memmove"
                        || !method.IsStatic
                        || method.ReturnType.FullName != "System.Void"
                        || (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.InternalCall) == 0
                        || method.DeclaredParameters
                            is not [
                                { ParameterType.FullName: "System.Byte*" },
                                { ParameterType.FullName: "System.Byte*" },
                                { ParameterType.FullName: "System.UInt32" },
                            ]
                        || method.VirtualAddress is not { Start: > 0 } va
                        || !_functionsByAddress.TryGetValue(va.Start, out var index)
                    )
                        continue;
                    if (
                        TryGetCachedHelperBody(index)?.Blocks
                            is [
                                {
                                    Parameters: [var dst, var src, var size, _],
                                    Instructions: [IrDirectCall { Arguments: [var d, var s, var n], Target.ManagedMethods.IsEmpty: true } copy],
                                    Terminator: IrReturn { Values.IsEmpty: true }
                                },
                            ]
                        && d == dst
                        && s == src
                        && n == size
                    )
                        _memoryMoveTarget = (uint)copy.Target.Identity;
                }
            }
        }
    }

    /// <inheritdoc />
    public AbiMethodSignature BindMethodSignature(MethodBase method)
    {
        var wasmBindings = BindParameters(method);
        var signature = GetSignature(FunctionIndex(method));
        var returnType = method is MethodInfo info ? info.ReturnType : null;
        var usesReturnBuffer = wasmBindings.Any(static b => b.Role == WasmParameterRole.ReturnBuffer);
        var mapped = ImmutableArray.CreateBuilder<AbiParameterBinding>(wasmBindings.Length);
        for (var i = 0; i < wasmBindings.Length; i++)
        {
            var b = wasmBindings[i];
            var role = b.Role switch
            {
                WasmParameterRole.ReturnBuffer => AbiParameterRole.ReturnBuffer,
                WasmParameterRole.This => AbiParameterRole.This,
                WasmParameterRole.Parameter => AbiParameterRole.Parameter,
                _ => AbiParameterRole.MethodInfo,
            };
            mapped.Add(new(role, b.ParameterIndex, b.ManagedType, b.PassedByAddress, signature.Parameters[i]));
        }
        IrType? nativeRet = signature.Results.Length == 1 ? signature.Results[0] : null;
        return new(mapped.MoveToImmutable(), returnType, nativeRet, usesReturnBuffer);
    }

    /// <inheritdoc />
    public bool TryDescribeCallSignature(MethodBase method, out AbiMethodSignature signature)
    {
        ArgumentNullException.ThrowIfNull(method);
        try
        {
            var subst = GenericSubstitutionScope.Current;
            TypeInfo Concrete(TypeInfo t) => subst is not null && t is { ContainsGenericParameters: true } ? subst.ToConcrete(t) : t;

            var returnType = method is MethodInfo info ? info.ReturnType : null;
            var concreteReturn = Concrete(returnType);
            if (concreteReturn is { ContainsGenericParameters: true })
            {
                signature = null;
                return false;
            }
            var returnsVoid = concreteReturn is null || concreteReturn.FullName == "System.Void";
            var trailingReturnBuffer = !returnsVoid && HasVariableSizedStorage(concreteReturn);
            var leadingReturnBuffer = !returnsVoid && !trailingReturnBuffer && UsesReturnBuffer(concreteReturn);
            var returnBuffer = leadingReturnBuffer || trailingReturnBuffer;
            IrType? nativeReturn = !returnsVoid && !returnBuffer ? NativeType(concreteReturn) : null;

            var expected = method.DeclaredParameters.Count + (method.IsStatic ? 0 : 1) + 1 + (returnBuffer ? 1 : 0);
            var builder = ImmutableArray.CreateBuilder<AbiParameterBinding>(expected);
            if (leadingReturnBuffer)
                builder.Add(new(AbiParameterRole.ReturnBuffer, -1, returnType, true, IrType.Int32));
            if (!method.IsStatic)
            {
                var concreteDeclaring = Concrete(method.DeclaringType);
                if (concreteDeclaring.ContainsGenericParameters)
                {
                    signature = null;
                    return false;
                }
                builder.Add(
                    new(
                        AbiParameterRole.This,
                        -1,
                        method.DeclaringType,
                        concreteDeclaring.IsValueType || GenericSubstitutionScope.IsFullySharedGenericPlaceholder(concreteDeclaring),
                        IrType.Int32
                    )
                );
            }
            foreach (var p in method.DeclaredParameters)
            {
                var concreteParam = Concrete(p.ParameterType);
                if (concreteParam.ContainsGenericParameters)
                {
                    signature = null;
                    return false;
                }
                builder.Add(new(AbiParameterRole.Parameter, p.Position, p.ParameterType, PassedByAddress(concreteParam), NativeType(concreteParam)));
            }
            if (trailingReturnBuffer)
                builder.Add(new(AbiParameterRole.ReturnBuffer, -1, returnType, true, IrType.Int32));
            builder.Add(new(AbiParameterRole.MethodInfo, -1, null, true, IrType.Int32));
            signature = new(builder.MoveToImmutable(), returnType, nativeReturn, returnBuffer);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            signature = null;
            return false;
        }
    }

    /// <inheritdoc />
    public bool TryResolveIndirectTarget(uint tableIndex, ulong slotIndex, out IrFunctionTarget target)
    {
        if (tableIndex == 0 && slotIndex is > 0 and <= uint.MaxValue && _image.TryGetTableFunction((uint)slotIndex, out var fnIndex))
        {
            target = Target(fnIndex);
            return true;
        }
        target = null;
        return false;
    }

    /// <inheritdoc />
    public bool IsNativeParameterUnused(IrFunctionTarget target, int nativeParameterIndex)
    {
        if (target is null || !target.CodeAddress.HasValue || target.Identity >= (ulong)_image.Functions.Count || (uint)nativeParameterIndex >= 64)
        {
            return false;
        }

        var fnIndex = (uint)target.Identity;
        var mask = _readParametersMaskCache.GetOrAdd(
            fnIndex,
            idx =>
            {
                var tr = Translate(idx);
                if (tr.Status != TranslationStatus.Translated || tr.Body is null || tr.Body.Blocks.IsEmpty)
                    return ulong.MaxValue;
                return ComputeUpwardExposedParameterMask(tr.Body);
            }
        );

        return (mask & (1UL << nativeParameterIndex)) == 0;
    }

    private static ulong ComputeUpwardExposedParameterMask(IrMethodBody body)
    {
        var blocks = body.Blocks;
        var blockCount = blocks.Length;
        var gen = new ulong[blockCount];
        var kill = new ulong[blockCount];
        var liveIn = new ulong[blockCount];
        var indexById = new Dictionary<int, int>(blockCount);

        for (var b = 0; b < blockCount; b++)
        {
            indexById[blocks[b].Id] = b;
            ulong bGen = 0;
            ulong bKill = 0;
            foreach (var inst in blocks[b].Instructions)
            {
                if (inst is IrLocalRead lr && lr.Index < 64)
                {
                    var bit = 1UL << (int)lr.Index;
                    if ((bKill & bit) == 0)
                        bGen |= bit;
                }
                else if (inst is IrLocalWrite lw && lw.Index < 64)
                {
                    bKill |= 1UL << (int)lw.Index;
                }
            }
            gen[b] = bGen;
            kill[b] = bKill;
            liveIn[b] = bGen;
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var b = blockCount - 1; b >= 0; b--)
            {
                ulong liveOut = 0;
                foreach (var edge in IrSemantics.GetEdges(blocks[b].Terminator))
                {
                    if (indexById.TryGetValue(edge.Target, out var succIdx))
                        liveOut |= liveIn[succIdx];
                }
                var nextIn = gen[b] | (liveOut & ~kill[b]);
                if (nextIn != liveIn[b])
                {
                    liveIn[b] = nextIn;
                    changed = true;
                }
            }
        }

        return liveIn[0];
    }

    /// <inheritdoc />
    public bool TryIdentifyHelper(IrFunctionTarget target, in RuntimeHelperLayoutHints hints, out RuntimeHelperInfo helper)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.ManagedMethods.IsEmpty || target.Identity >= (ulong)_image.Functions.Count)
        {
            helper = null;
            return false;
        }

        var fnIndex = (uint)target.Identity;
        var info = _helperCache.GetOrAdd((fnIndex, hints), key => ClassifyHelper(key.Index, key.Hints, depth: 0));
        if (info.Kind == RuntimeHelperKind.None)
        {
            helper = null;
            return false;
        }
        helper = info;
        return true;
    }

    private RuntimeHelperInfo ClassifyHelper(uint fnIndex, RuntimeHelperLayoutHints hints, int depth)
    {
        var target = Target(fnIndex);
        if (!target.ManagedMethods.IsEmpty)
            return new(RuntimeHelperKind.None, fnIndex, string.Empty);
        if (fnIndex == _memoryMoveTarget)
            return new(RuntimeHelperKind.MemoryMove, fnIndex, "memmove");

        // 1. Check imported function names (Emscripten trampolines, C++ EH, libc intrinsics).
        if (!string.IsNullOrEmpty(target.ImportName))
        {
            var importKind = ClassifyByName(target.ImportName);
            if (importKind != RuntimeHelperKind.None)
                return BuildHelperInfo(importKind, fnIndex, target.ImportName, GetSignature(fnIndex));
            return new(RuntimeHelperKind.None, fnIndex, string.Empty);
        }

        // 2. Check exported or API-registered symbol names when unstripped.
        if (_exportNamesByFunction.TryGetValue(fnIndex, out var exportName))
        {
            var exportKind = ClassifyByName(exportName);
            if (exportKind != RuntimeHelperKind.None)
                return BuildHelperInfo(exportKind, fnIndex, exportName, GetSignature(fnIndex));
        }

        if (depth > 4 || !target.CodeAddress.HasValue)
            return new(RuntimeHelperKind.None, fnIndex, string.Empty);

        var body = TryGetCachedHelperBody(fnIndex);
        if (body is null)
            return new(RuntimeHelperKind.None, fnIndex, string.Empty);

        return ClassifyHelperBody(fnIndex, body, hints, depth);
    }

    private RuntimeHelperInfo ClassifyHelperBody(uint fnIndex, IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        var sig = body.Signature;
        var entry = body.Blocks[0];

        if (IsMethodMetadataInitialization(body, hints))
            return new(RuntimeHelperKind.InitializeMethodMetadata, fnIndex, "il2cpp_codegen_initialize_method_rgctx");
        if (IsGenericVirtualResolver(body, hints))
            return new(RuntimeHelperKind.ResolveGenericVirtualMethod, fnIndex, "GenericMetadata::GetGenericVirtualMethod");
        if (IsRuntimeTypeObjectFactory(body, hints, depth))
            return new(RuntimeHelperKind.GetTypeObject, fnIndex, "il2cpp_type_get_object");
        if (IsObjectGetType(body, hints, depth))
            return new(RuntimeHelperKind.GetObjectType, fnIndex, "il2cpp_object_get_type");
        if (IsCompareExchange(body))
            return new(RuntimeHelperKind.CompareExchange, fnIndex, "il2cpp_codegen_compare_exchange");
        if (IsArrayStoreCheck(body, hints, depth))
            return new(RuntimeHelperKind.ArrayStoreCheck, fnIndex, "il2cpp_codegen_array_store_check");

        // il2cpp_codegen_class_init returns its input Il2CppClass after Class::Init and
        // raises initializationExceptionGCHandle on failure; it does not invoke .cctor.
        if (
            sig.Parameters is [IrType.Int32]
            && sig.Results is [IrType.Int32]
            && hints.ClassInitializationExceptionOffset >= 0
            && body.Blocks.Length == 3
            && entry.Instructions
                is [
                    IrDirectCall { Arguments: [var initializedClass], Results.IsEmpty: true },
                    IrLoad { Pointer: var exceptionClass, Access: { Width: 4, Offset: var exceptionOffset }, Result: var exceptionHandle },
                ]
            && initializedClass == entry.Parameters[0]
            && exceptionClass == initializedClass
            && exceptionOffset == hints.ClassInitializationExceptionOffset
            && entry.Terminator is IrConditionalBranch { Condition: var condition, WhenTrue: var failed, WhenFalse: var succeeded }
            && condition == exceptionHandle
            && body.Blocks.FirstOrDefault(b => b.Id == succeeded.Target)
                is { Instructions.IsEmpty: true, Terminator: IrReturn { Values: [var returnedClass] } }
            && returnedClass == initializedClass
            && body.Blocks.FirstOrDefault(b => b.Id == failed.Target)
                is {
                    Terminator: IrTrap,
                    Instructions: [
                        IrDirectCall { Arguments: [var handle], Results: [var exception] },
                        IrConstant { Bits: 0, Result: var methodInfo },
                        IrDirectCall { Arguments: [var thrown, var throwInfo], Results.IsEmpty: true },
                    ]
                }
            && handle == exceptionHandle
            && thrown == exception
            && throwInfo == methodInfo
        )
            return new(RuntimeHelperKind.InitializeClassMetadata, fnIndex, "il2cpp_codegen_class_init");

        // 1. Write barrier: 1-block function storing Value into [Dst + 0] and returning void.
        if (
            body.Blocks.Length == 1
            && sig.Results.IsEmpty
            && entry.Terminator is IrReturn
            && entry.Instructions is [IrStore { Access: { Width: 4, Offset: 0 }, Pointer: var wbPtr, Value: var wbVal }]
        )
        {
            if (sig.Parameters is [IrType.Int32, IrType.Int32] && wbPtr == entry.Parameters[0] && wbVal == entry.Parameters[1])
                return new(RuntimeHelperKind.GcWriteBarrier, fnIndex, "il2cpp_codegen_write_barrier", true, 0, 1);
            if (sig.Parameters is [IrType.Int32, IrType.Int32, IrType.Int32] && wbPtr == entry.Parameters[1] && wbVal == entry.Parameters[2])
                return new(RuntimeHelperKind.GcWriteBarrier, fnIndex, "il2cpp_gc_wbarrier_set_field", true, 1, 2);
        }

        // 2. GetStaticFieldData / GetInstanceFieldData / ObjectUnbox (1-block field/object pointer arithmetic helpers).
        if (body.Blocks.Length == 1 && entry.Terminator is IrReturn { Values: [var singleRet] })
        {
            // ObjectUnbox: (obj) -> obj + ObjectHeaderSize
            if (
                sig.Parameters is [IrType.Int32]
                && entry.Instructions
                    is [
                        IrConstant { Bits: var hdrBits, Result: var hdrConst },
                        IrNumeric { Operation: IrNumericOperation.Add, Inputs: [var addL, var addR], Result: var addRes },
                    ]
                && addRes == singleRet
                && ((addL == entry.Parameters[0] && addR == hdrConst) || (addR == entry.Parameters[0] && addL == hdrConst))
                && (int)hdrBits == hints.ObjectHeaderSize
            )
            {
                return new(RuntimeHelperKind.ObjectUnbox, fnIndex, "il2cpp_object_unbox");
            }

            // GetStaticFieldData: (fieldInfo) -> *( *(fieldInfo + FieldParentOffset) + ClassStaticFieldsOffset ) + *(fieldInfo + FieldOffsetOffset)
            if (sig.Parameters is [IrType.Int32] && IsGetStaticFieldDataPattern(entry, hints))
                return new(RuntimeHelperKind.GetStaticFieldData, fnIndex, "il2cpp_codegen_get_static_field_data");

            // GetInstanceFieldData: (obj, fieldInfo) -> obj + *(fieldInfo + FieldOffsetOffset) [+ valuetype adjustment]
            if (sig.Parameters is [IrType.Int32, IrType.Int32] && IsGetInstanceFieldDataPattern(entry, hints))
                return new(RuntimeHelperKind.GetInstanceFieldData, fnIndex, "il2cpp_codegen_get_instance_field_data");

            // GetTypeObject: (klass) -> call GetTypeObject(*(klass + byval_arg_offset))
            // GetThreadStaticData: (klass) -> call ThreadStaticData::GetData(*(klass + thread_static_fields_offset))
            if (
                sig.Parameters is [IrType.Int32]
                && sig.Results is [IrType.Int32]
                && entry.Instructions
                    is [
                        IrLoad { Access: { Width: 4, Offset: var loadOff }, Pointer: var lp, Result: var handleVal },
                        IrDirectCall { Arguments: [var callArg], Results: [var callRes] } innerCall,
                    ]
                && lp == entry.Parameters[0]
                && callArg == handleVal
                && callRes == singleRet
                && innerCall.Target.CodeAddress.HasValue
            )
            {
                if (
                    hints.ClassByvalArgOffset > 0
                    && loadOff == (uint)hints.ClassByvalArgOffset
                    && ClassifyHelper((uint)innerCall.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.GetTypeObject
                )
                    return new(RuntimeHelperKind.GetTypeObject, fnIndex, "il2cpp_type_get_object");
                if (hints.ClassThreadStaticFieldsOffset > 0 && loadOff == (uint)hints.ClassThreadStaticFieldsOffset)
                    return new(RuntimeHelperKind.GetThreadStaticData, fnIndex, "il2cpp_codegen_get_thread_static_data");
            }
        }

        // 3. Thin wrapper forwarding: 1 block with optional zero constants and a single direct call forwarding entry parameters.
        if (body.Blocks.Length == 1 && entry.Terminator is IrReturn retTerm)
        {
            var calls = entry.Instructions.OfType<IrDirectCall>().ToArray();
            if (
                calls.Length == 1
                && entry.Instructions.All(static i => i is IrConstant { Bits: 0 } or IrDirectCall)
                && ForwardedPrefixMatches(entry.Parameters, calls[0].Arguments)
                && (retTerm.Values.IsEmpty || (calls[0].Results.Length == 1 && retTerm.Values is [var rv] && rv == calls[0].Results[0]))
            )
            {
                var inner = ClassifyHelper((uint)calls[0].Target.Identity, hints, depth + 1);
                if (
                    inner.Kind == RuntimeHelperKind.ArrayNewFull
                    && sig.Parameters is [IrType.Int32, IrType.Int32]
                    && (
                        calls[0].Arguments is not [_, _, var lowerBounds]
                        || !entry.Instructions.OfType<IrConstant>().Any(c => c.Result == lowerBounds && c.Bits == 0)
                    )
                )
                    return new(RuntimeHelperKind.None, fnIndex, string.Empty);
                if (inner.Kind != RuntimeHelperKind.None)
                    return inner with { FunctionIdentity = fnIndex };
            }
        }

        // 4. Noreturn exception-throwing helpers (every reachable exit block ends in IrTrap).
        if (body.Blocks.All(static b => b.Terminator is not IrReturn) && body.Blocks.Any(static b => b.Terminator is IrTrap))
        {
            var exceptionKind = TryClassifyNoreturnThrowHelper(body, hints, depth);
            if (exceptionKind != RuntimeHelperKind.None)
                return new(exceptionKind, fnIndex, exceptionKind.ToString());
        }

        // 5. InitializeRuntimeMetadata: (uintptr_t*) -> void|Int32 checking (*p & 1) and (*p >>u 29).
        if (sig.Parameters is [IrType.Int32] && sig.Results.Length <= 1 && IsInitializeRuntimeMetadataPattern(body))
            return new(RuntimeHelperKind.InitializeRuntimeMetadata, fnIndex, "il2cpp_codegen_initialize_runtime_metadata");

        // 6. MemoryCopy / MemoryZero (libc / Emscripten intrinsics).
        if (sig.Parameters is [IrType.Int32, IrType.Int32, IrType.Int32] && sig.Results.Length <= 1)
        {
            if (IsMemoryCopyPattern(body))
                return new(RuntimeHelperKind.MemoryCopy, fnIndex, "memcpy");
            if (IsMemoryZeroPattern(body))
                return new(RuntimeHelperKind.MemoryZero, fnIndex, "memset");
            if (sig.Results.IsEmpty && IsNullableUnboxPattern(body, hints, depth))
                return new(RuntimeHelperKind.NullableUnbox, fnIndex, "UnBoxNullable");
            if (sig.Results is [IrType.Int32] && IsInterfaceLookupPattern(body))
                return new(RuntimeHelperKind.InterfaceLookup, fnIndex, "InterfaceFuncInvoker");
        }

        // 7. SZArrayNew: (Il2CppClass* arrayType, length) -> Il2CppArray*
        if (sig.Parameters is [IrType.Int32, IrType.Int32] && sig.Results is [IrType.Int32] && IsSZArrayNewPattern(body, hints))
            return new(RuntimeHelperKind.SZArrayNew, fnIndex, "SZArrayNew");

        // 8. ArrayNewFull: (Il2CppClass* arrayType, lengths*, lowerBounds*) -> Il2CppArray*
        if (sig.Parameters is [IrType.Int32, IrType.Int32, IrType.Int32] && sig.Results is [IrType.Int32] && IsArrayNewFullPattern(body, hints))
            return new(RuntimeHelperKind.ArrayNewFull, fnIndex, "il2cpp_array_new_full");

        // 9. ValueBox: (Il2CppClass* type, void* data) -> Il2CppObject*
        if (sig.Parameters is [IrType.Int32, IrType.Int32] && sig.Results is [IrType.Int32] && IsValueBoxPattern(body, hints, depth))
            return new(RuntimeHelperKind.ValueBox, fnIndex, "il2cpp_value_box");

        // 10. IsInst / CastClass: (Il2CppObject* obj, Il2CppClass* klass) -> Il2CppObject*
        if (sig.Parameters is [IrType.Int32, IrType.Int32] && sig.Results is [IrType.Int32])
        {
            var castKind = TryClassifyTypeCheckPattern(body, hints, depth);
            if (castKind != RuntimeHelperKind.None)
                return new(castKind, fnIndex, castKind == RuntimeHelperKind.IsInst ? "IsInst" : "Castclass");
        }

        // 11. ObjectNew: (Il2CppClass* klass) -> Il2CppObject*
        if (sig.Parameters is [IrType.Int32] && sig.Results is [IrType.Int32] && IsObjectNewPattern(body, hints))
            return new(RuntimeHelperKind.ObjectNew, fnIndex, "il2cpp_object_new");

        // 12. RuntimeClassInit: (Il2CppClass* klass) -> void
        if (sig.Parameters is [IrType.Int32] && sig.Results.IsEmpty && IsRuntimeClassInitPattern(body, hints, depth))
            return new(RuntimeHelperKind.RuntimeClassInit, fnIndex, "il2cpp_runtime_class_init");

        return new(RuntimeHelperKind.None, fnIndex, string.Empty);
    }

    private RuntimeHelperKind TryClassifyNoreturnThrowHelper(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        var definitions = new DefUseIndex(body);
        var calls = body
            .Blocks.SelectMany(static b => b.Instructions)
            .OfType<IrDirectCall>()
            .Select(c => UnwrapHelperInvoke(c, definitions))
            .ToArray();
        var callsThrow = false;
        foreach (var call in calls)
        {
            if (call.Target.ImportName == "__cxa_throw")
            {
                callsThrow = true;
                break;
            }
            if (call.Target.CodeAddress.HasValue)
            {
                // Even if the inner throw dispatcher is larger than 4 KiB, check if it has no returns or matches a known thrower.
                var inner = ClassifyHelper((uint)call.Target.Identity, hints, depth + 1);
                if (
                    inner.Kind
                    is RuntimeHelperKind.RaiseException
                        or RuntimeHelperKind.RaiseNullReferenceException
                        or RuntimeHelperKind.RaiseIndexOutOfRangeException
                        or RuntimeHelperKind.RaiseInvalidCastException
                        or RuntimeHelperKind.RaiseDivideByZeroException
                        or RuntimeHelperKind.RaiseOverflowException
                        or RuntimeHelperKind.RaiseArrayTypeMismatchException
                )
                {
                    callsThrow = true;
                    break;
                }
                if (IsGuaranteedNoreturnThrower((uint)call.Target.Identity))
                {
                    callsThrow = true;
                    break;
                }
            }
        }
        if (!callsThrow)
            return RuntimeHelperKind.None;

        // Inspect constant linear-memory ASCII strings referenced in the helper to distinguish CLR exception classes.
        foreach (var c in body.Blocks.SelectMany(static b => b.Instructions).OfType<IrConstant>())
        {
            if (c.Bits is > 0 and <= uint.MaxValue && TryReadAsciiIdentifier(c.Bits, out var text))
            {
                var kind = ExceptionKind(text);
                if (kind != RuntimeHelperKind.None)
                    return kind;
            }
        }

        // Track the thrown object through exception factories, including constant
        // Emscripten invoke slots and wrappers forwarding namespace/name arguments.
        foreach (var throwCall in calls)
        {
            if (
                throwCall.Arguments.IsEmpty
                || ClassifyHelper((uint)throwCall.Target.Identity, hints, depth + 1).Kind != RuntimeHelperKind.RaiseException
                || definitions.GetDefinition(throwCall.Arguments[0]).Instruction is not IrDirectCall rawFactory
            )
                continue;
            var factory = UnwrapHelperInvoke(rawFactory, definitions);
            if (IsProfileExceptionPath(body, definitions, factory, throwCall, hints))
                return RuntimeHelperKind.RaiseProfileException;
            var kind = ClassifyExceptionFactory(factory.Target, hints, depth + 1, []);
            if (kind != RuntimeHelperKind.None)
                return kind;
        }
        if (body.Signature.Parameters is [IrType.Int32] or [IrType.Int32, IrType.Int32])
            return RuntimeHelperKind.RaiseException;
        return RuntimeHelperKind.None;
    }

    private IrDirectCall UnwrapHelperInvoke(IrDirectCall call, DefUseIndex definitions)
    {
        if (
            call.Target.ImportName?.StartsWith("invoke_", StringComparison.Ordinal) == true
            && call.Arguments.Length > 0
            && definitions.GetDefinition(call.Arguments[0]).Instruction is IrConstant slot
            && TryResolveIndirectTarget(0, slot.Bits, out var target)
        )
            return call with
            {
                Target = target,
                Arguments = call.Arguments[1..],
                Signature = call.Signature with { Parameters = call.Signature.Parameters[1..] },
            };
        return call;
    }

    private RuntimeHelperKind ClassifyExceptionFactory(
        IrFunctionTarget target,
        RuntimeHelperLayoutHints hints,
        int depth,
        Dictionary<int, ulong> arguments
    )
    {
        if (depth > 4 || !target.CodeAddress.HasValue || !target.ManagedMethods.IsEmpty)
            return RuntimeHelperKind.None;
        var body = TryGetCachedHelperBody((uint)target.Identity);
        if (body is null)
            return RuntimeHelperKind.None;
        var returns = body.Blocks.Select(static b => b.Terminator).OfType<IrReturn>().ToArray();
        if (returns.Length == 0 || returns[0].Values is not [var result] || returns.Any(r => r.Values is not [var v] || v != result))
            return RuntimeHelperKind.None;
        var definitions = new DefUseIndex(body);
        if (definitions.GetDefinition(result).Instruction is not IrDirectCall rawResultCall)
            return RuntimeHelperKind.None;
        var resultCall = UnwrapHelperInvoke(rawResultCall, definitions);
        if (
            resultCall.Arguments is [var klass]
            && ClassifyHelper((uint)resultCall.Target.Identity, hints, depth).Kind == RuntimeHelperKind.ObjectNew
            && definitions.GetDefinition(klass).Instruction is IrDirectCall rawLookup
        )
        {
            var lookup = UnwrapHelperInvoke(rawLookup, definitions);
            if (
                IsClassLookupTarget(lookup.Target, 0)
                && lookup.Arguments is [_, var ns, var name]
                && Constant(ns) is { } namespaceAddress
                && Constant(name) is { } nameAddress
                && TryReadRuntimeTypeName(namespaceAddress, out var namespaceName)
                && namespaceName == "System"
                && TryReadRuntimeTypeName(nameAddress, out var className)
            )
                return ExceptionKind(className);
            return RuntimeHelperKind.None;
        }
        var forwarded = new Dictionary<int, ulong>();
        for (var i = 0; i < resultCall.Arguments.Length; i++)
            if (Constant(resultCall.Arguments[i]) is { } bits)
                forwarded.Add(i, bits);
        return ClassifyExceptionFactory(resultCall.Target, hints, depth + 1, forwarded);

        ulong? Constant(IrValue value)
        {
            if (definitions.GetDefinition(value).Instruction is IrConstant literal)
                return literal.Bits;
            var parameterIndex = body.Blocks[0].Parameters.IndexOf(value);
            return arguments.TryGetValue(parameterIndex, out var argument) ? argument : null;
        }
    }

    /// <inheritdoc />
    public bool TryResolveExceptionFactory(
        IrDirectCall call,
        in RuntimeHelperLayoutHints hints,
        Func<IrValue, ulong?> tryGetConstant,
        Func<IrValue, ulong?> tryGetConstantLoadAddress,
        out TypeInfo exceptionType,
        out string message,
        out bool hasMessage
    )
    {
        exceptionType = null;
        message = null;
        hasMessage = false;
        if (_model is null || !call.Target.CodeAddress.HasValue || !call.Target.ManagedMethods.IsEmpty || call.Results.Length != 1)
            return false;

        if (
            call.Arguments is [var imageArg, var nsArg, var nameArg, var msgArg]
            && tryGetConstantLoadAddress(imageArg) is { } directImageGlobal
            && IsCorlibImageGlobal(directImageGlobal)
            && tryGetConstant(nsArg) is { } directNs
            && tryGetConstant(nameArg) is { } directName
            && tryGetConstant(msgArg) is { } directMsg
            && IsExceptionFromNameMsgTarget(call.Target, hints)
        )
        {
            return TryBindExceptionConstruction(directNs, directName, directMsg, out exceptionType, out message, out hasMessage);
        }

        if (call.Arguments.Length > 2)
            return false;

        var wrapper = TryGetCachedHelperBody((uint)call.Target.Identity);
        if (wrapper is null || !wrapper.Signature.Parameters.SequenceEqual(call.Signature.Parameters))
            return false;
        if (wrapper.Blocks.Length > 1)
            wrapper = MethodAnalysis.SpecializeParameters(wrapper, [.. call.Arguments.Select(tryGetConstant)]);
        if (wrapper.Blocks is not [{ Terminator: IrReturn { Values: [var returned] } } entry])
            return false;

        var definitions = new DefUseIndex(wrapper);
        ulong? WrapperConstant(IrValue value)
        {
            if (definitions.GetDefinition(value).Instruction is IrConstant literal)
                return literal.Bits;
            var index = entry.Parameters.IndexOf(value);
            return index >= 0 && index < call.Arguments.Length ? tryGetConstant(call.Arguments[index]) : null;
        }

        bool IsWrapperCorlibLoad(IrValue value, out IrLoad load)
        {
            load = definitions.GetDefinition(value).Instruction as IrLoad;
            if (load is not { Access: { MemoryIndex: 0, Width: 4 } })
                return false;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, definitions);
            return address.IsConstant && address.Offset > 0 && IsCorlibImageGlobal((ulong)address.Offset);
        }

        if (definitions.GetDefinition(returned).Instruction is not IrDirectCall rawResultCall)
            return false;
        var resultCall = UnwrapHelperInvoke(rawResultCall, definitions);

        if (
            resultCall.Arguments is [var wImg, var wNs, var wName, var wMsg]
            && IsWrapperCorlibLoad(wImg, out var corlibLoad)
            && WrapperConstant(wNs) is { } wrappedNs
            && WrapperConstant(wName) is { } wrappedName
            && WrapperConstant(wMsg) is { } wrappedMsg
            && entry.Instructions.All(i => i is IrConstant || ReferenceEquals(i, corlibLoad) || ReferenceEquals(i, rawResultCall))
            && IsExceptionFromNameMsgTarget(resultCall.Target, hints)
        )
        {
            return TryBindExceptionConstruction(wrappedNs, wrappedName, wrappedMsg, out exceptionType, out message, out hasMessage);
        }

        if (
            resultCall.Arguments is [var klassVal]
            && ClassifyHelper((uint)resultCall.Target.Identity, hints, 0).Kind == RuntimeHelperKind.ObjectNew
            && definitions.GetDefinition(klassVal).Instruction is IrDirectCall rawLookup
        )
        {
            var lookup = UnwrapHelperInvoke(rawLookup, definitions);
            if (
                IsClassLookupTarget(lookup.Target, 0)
                && lookup.Arguments is [var lImg, var lNs, var lName]
                && IsWrapperCorlibLoad(lImg, out var lCorlibLoad)
                && WrapperConstant(lNs) is { } lookupNs
                && WrapperConstant(lName) is { } lookupName
                && entry.Instructions.All(i =>
                    i is IrConstant
                    || ReferenceEquals(i, lCorlibLoad)
                    || ReferenceEquals(i, rawLookup)
                    || ReferenceEquals(i, rawResultCall)
                    || i is IrDirectCall { Arguments: [var initObj], Results.IsEmpty: true } && initObj == returned
                )
            )
            {
                return TryBindExceptionConstruction(lookupNs, lookupName, 0, out exceptionType, out message, out hasMessage);
            }
        }

        return false;
    }

    private bool IsExceptionFromNameMsgTarget(IrFunctionTarget target, in RuntimeHelperLayoutHints hints)
    {
        if (!target.CodeAddress.HasValue || !target.ManagedMethods.IsEmpty)
            return false;
        var body = TryGetCachedHelperBody((uint)target.Identity);
        if (
            body is null
            || body.Signature.Parameters is not [IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32]
            || body.Signature.Results is not [IrType.Int32]
        )
            return false;
        var returns = body.Blocks.Select(static b => b.Terminator).OfType<IrReturn>().ToArray();
        if (returns.Length == 0 || returns[0].Values is not [var result] || returns.Any(r => r.Values is not [var v] || v != result))
            return false;
        if (body.Blocks.Any(static b => b.Terminator is not (IrBranch or IrConditionalBranch or IrSwitch or IrReturn or IrTrap)))
            return false;
        var definitions = new DefUseIndex(body);
        if (definitions.GetDefinition(result).Instruction is not IrDirectCall rawAlloc)
            return false;
        var alloc = UnwrapHelperInvoke(rawAlloc, definitions);
        if (
            alloc.Arguments is not [var klass]
            || ClassifyHelper((uint)alloc.Target.Identity, hints, 0).Kind != RuntimeHelperKind.ObjectNew
            || definitions.GetDefinition(klass).Instruction is not IrDirectCall rawLookup
        )
            return false;
        var lookup = UnwrapHelperInvoke(rawLookup, definitions);
        return IsClassLookupTarget(lookup.Target, 0) && lookup.Arguments.SequenceEqual(body.Blocks[0].Parameters[..3]);
    }

    private bool TryBindExceptionConstruction(
        ulong namespaceAddress,
        ulong nameAddress,
        ulong messageAddress,
        out TypeInfo exceptionType,
        out string message,
        out bool hasMessage
    )
    {
        exceptionType = null;
        message = null;
        hasMessage = false;
        if (
            !TryReadRuntimeTypeName(namespaceAddress, out var ns)
            || !TryReadRuntimeTypeName(nameAddress, out var name)
            || !_model.TypesByFullName.TryGetValue(ns + "." + name, out var candidate)
            || candidate.IsValueType
            || candidate.IsInterface
            || candidate.IsAbstract
            || candidate.ContainsGenericParameters
        )
            return false;

        var current = candidate;
        while (current is not null && current.FullName != "System.Exception")
            current = current.BaseType;
        if (current is null)
            return false;

        if (messageAddress != 0)
        {
            if (!TryReadUtf8CString(messageAddress, out message))
                return false;
            hasMessage = true;
        }
        exceptionType = candidate;
        return true;
    }

    private bool IsClassLookupTarget(IrFunctionTarget target, int depth)
    {
        if (_classLookupFunctions.Contains(target.Identity))
            return true;
        if (depth >= 4 || !TryGetNativeBody(target, out var body))
            return false;
        // Exported API wrappers may forward to the class lookup discovered in
        // il2cpp_defaults initialization. Match every operand and the return.
        return body.Blocks is [{ Instructions: [IrDirectCall call], Terminator: IrReturn returned } entry]
            && call.Arguments.SequenceEqual(entry.Parameters)
            && returned.Values.SequenceEqual(call.Results)
            && IsClassLookupTarget(call.Target, depth + 1);
    }

    private static RuntimeHelperKind ExceptionKind(string name) =>
        name switch
        {
            "NullReferenceException" => RuntimeHelperKind.RaiseNullReferenceException,
            "IndexOutOfRangeException" => RuntimeHelperKind.RaiseIndexOutOfRangeException,
            "InvalidCastException" => RuntimeHelperKind.RaiseInvalidCastException,
            "DivideByZeroException" => RuntimeHelperKind.RaiseDivideByZeroException,
            "OverflowException" => RuntimeHelperKind.RaiseOverflowException,
            "ArrayTypeMismatchException" => RuntimeHelperKind.RaiseArrayTypeMismatchException,
            _ => RuntimeHelperKind.None,
        };

    private bool IsGuaranteedNoreturnThrower(uint fnIndex)
    {
        var body = TryGetCachedHelperBody(fnIndex);
        return body is not null
            && body.Blocks.All(static b => b.Terminator is not IrReturn)
            && body.Blocks.Any(static b => b.Terminator is IrTrap)
            && body.Blocks.SelectMany(static b => b.Instructions)
                .OfType<IrDirectCall>()
                .Any(static c => c.Target.ImportName == "__cxa_throw" || c.Target.CodeAddress.HasValue);
    }

    private bool TryReadAsciiIdentifier(ulong va, out string value)
    {
        value = null;
        if (!_image.TryMapVATR(va, out var offset) || offset + 6 >= _imageBuffer.Count)
            return false;
        var max = (int)Math.Min(48, _imageBuffer.Count - offset);
        var slice = _imageBuffer.AsSpan((int)offset, max);
        var len = slice.IndexOf((byte)0);
        if (len is < 6 or > 40)
            return false;
        for (var i = 0; i < len; i++)
        {
            var ch = slice[i];
            if (ch is not ((>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'_'))
                return false;
        }
        value = System.Text.Encoding.ASCII.GetString(slice[..len]);
        return true;
    }

    private static bool ForwardedPrefixMatches(ImmutableArray<IrValue> parameters, ImmutableArray<IrValue> callArgs)
    {
        if (parameters.IsEmpty || callArgs.Length < parameters.Length)
            return false;
        for (var i = 0; i < parameters.Length; i++)
        {
            if (callArgs[i] != parameters[i])
                return false;
        }
        return true;
    }

    private static bool IsGetStaticFieldDataPattern(IrBlock block, RuntimeHelperLayoutHints hints)
    {
        var p0 = block.Parameters[0];
        var loads = block.Instructions.OfType<IrLoad>().ToArray();
        return loads.Length == 3
            && loads.Any(l => l.Pointer == p0 && l.Access.Offset == (uint)hints.FieldParentOffset)
            && loads.Any(l => l.Pointer == p0 && l.Access.Offset == (uint)hints.FieldOffsetOffset)
            && loads.Any(l => l.Pointer != p0 && l.Access.Offset == (uint)hints.ClassStaticFieldsOffset)
            && block.Instructions.OfType<IrNumeric>().Any(static n => n.Operation == IrNumericOperation.Add);
    }

    private static bool IsGetInstanceFieldDataPattern(IrBlock block, RuntimeHelperLayoutHints hints)
    {
        var p1 = block.Parameters[1];
        var loads = block.Instructions.OfType<IrLoad>().ToArray();
        return loads.Length >= 2
            && loads.Any(l => l.Pointer == p1 && l.Access.Offset == (uint)hints.FieldOffsetOffset)
            && loads.Any(l => l.Pointer == p1 && l.Access.Offset == (uint)hints.FieldParentOffset);
    }

    private static bool IsInitializeRuntimeMetadataPattern(IrMethodBody body)
    {
        var entry = body.Blocks[0];
        var p0 = entry.Parameters[0];
        var hasPtrLoad = entry.Instructions.Any(i => i is IrLoad { Access: { Width: 4, Offset: 0 }, Pointer: var ptr } && ptr == p0);
        if (!hasPtrLoad)
            return false;
        var allNumeric = body.Blocks.SelectMany(static b => b.Instructions).OfType<IrNumeric>().ToArray();
        var allConstants = body.Blocks.SelectMany(static b => b.Instructions).OfType<IrConstant>().Select(static c => c.Bits).ToHashSet();
        return allConstants.Contains(29) && allNumeric.Any(static n => n.Operation == IrNumericOperation.ShiftRightUnsigned);
    }

    private static bool IsMemoryCopyPattern(IrMethodBody body) =>
        body
            .Blocks.SelectMany(static b => b.Instructions)
            .Any(static i =>
                i is IrStorage { Operation: IrStorageOperation.MemoryCopy }
                || i is IrDirectCall { Target.ImportName: "emscripten_memcpy_big" or "emscripten_memcpy_js" or "memcpy" }
            );

    private static bool IsMemoryZeroPattern(IrMethodBody body) =>
        body
            .Blocks.SelectMany(static b => b.Instructions)
            .Any(static i =>
                i is IrStorage { Operation: IrStorageOperation.MemoryFill }
                || i is IrConstant { Result.Type: IrType.Int64, Bits: 4294967297UL or 0x0101010101010101UL }
            );

    private bool IsNullableUnboxPattern(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth) =>
        body.Blocks.SelectMany(static b => b.Instructions)
            .OfType<IrDirectCall>()
            .Any(c => c.Target.CodeAddress.HasValue && ClassifyHelper((uint)c.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.MemoryCopy)
        && body.Blocks.SelectMany(static b => b.Instructions)
            .OfType<IrDirectCall>()
            .Any(c =>
                c.Target.CodeAddress.HasValue && ClassifyHelper((uint)c.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.MemoryZero
            );

    private static bool IsInterfaceLookupPattern(IrMethodBody body)
    {
        var p0 = body.Blocks[0].Parameters[0];
        var p2 = body.Blocks[0].Parameters[2];
        return body.Blocks[0].Instructions.Any(i => i is IrLoad { Access: { Width: 4, Offset: 0 }, Pointer: var ptr } && ptr == p0)
            && body.Blocks.SelectMany(static b => b.Instructions)
                .Any(i =>
                    i is IrNumeric { Operation: IrNumericOperation.LessOrEqualUnsigned or IrNumericOperation.GreaterUnsigned, Inputs: var ins }
                    && ins.Contains(p2)
                );
    }

    private static bool IsSZArrayNewPattern(IrMethodBody body, RuntimeHelperLayoutHints hints)
    {
        var p0 = body.Blocks[0].Parameters[0];
        var p1 = body.Blocks[0].Parameters[1];
        var insts = body.Blocks.SelectMany(static b => b.Instructions).ToArray();
        return insts.Any(i =>
                i is IrLoad { Access: { Width: 4, Offset: var off }, Pointer: var ptr } && ptr == p0 && off == (uint)hints.ClassElementSizeOffset
            )
            && insts.Any(i => i is IrNumeric { Operation: IrNumericOperation.Multiply, Inputs: var ins } && ins.Contains(p1))
            && insts.OfType<IrConstant>().Any(c => (int)c.Bits == hints.ArrayHeaderSize);
    }

    private static bool IsArrayNewFullPattern(IrMethodBody body, RuntimeHelperLayoutHints hints)
    {
        var p0 = body.Blocks[0].Parameters[0];
        var p1 = body.Blocks[0].Parameters[1];
        var insts = body.Blocks.SelectMany(static b => b.Instructions).ToArray();
        return insts.Any(i =>
                i is IrLoad { Access: { Width: 4, Offset: var off }, Pointer: var ptr } && ptr == p0 && off == (uint)hints.ClassElementSizeOffset
            ) && insts.Any(i => i is IrLoad { Access.Width: 4, Pointer: var ptr } && ptr == p1);
    }

    private bool IsValueBoxPattern(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        var calls = body.Blocks.SelectMany(static b => b.Instructions).OfType<IrDirectCall>().ToArray();
        var hasAlloc = calls.Any(c =>
            c.Target.CodeAddress.HasValue && ClassifyHelper((uint)c.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.ObjectNew
        );
        var hasCopy = calls.Any(c =>
            c.Target.CodeAddress.HasValue && ClassifyHelper((uint)c.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.MemoryCopy
        );
        return hasAlloc && hasCopy;
    }

    private RuntimeHelperKind TryClassifyTypeCheckPattern(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        var entry = body.Blocks[0];
        var p0 = entry.Parameters[0];
        // Both IsInst and Castclass branch on p0 != 0 at entry and load obj->klass (*p0).
        if (entry.Terminator is not IrConditionalBranch { Condition: var cond } || cond != p0)
            return RuntimeHelperKind.None;
        var loadsObjKlass = body
            .Blocks.SelectMany(static b => b.Instructions)
            .Any(i => i is IrLoad { Access: { Width: 4, Offset: 0 }, Pointer: var ptr } && ptr == p0);
        if (!loadsObjKlass)
            return RuntimeHelperKind.None;

        var hasThrow =
            body.Blocks.Any(static b => b.Terminator is IrTrap)
            || body.Blocks.SelectMany(static b => b.Instructions)
                .OfType<IrDirectCall>()
                .Any(c =>
                    c.Target.CodeAddress.HasValue
                    && ClassifyHelper((uint)c.Target.Identity, hints, depth + 1).Kind
                        is RuntimeHelperKind.RaiseInvalidCastException
                            or RuntimeHelperKind.RaiseException
                );
        return hasThrow ? RuntimeHelperKind.CastClass : RuntimeHelperKind.IsInst;
    }

    private static bool IsObjectNewPattern(IrMethodBody body, RuntimeHelperLayoutHints hints)
    {
        var insts = body.Blocks.SelectMany(static b => b.Instructions).ToArray();
        // Object::New loads klass->instance_size (or actualSize = instance_size + 8) and allocates an object without array element multiplication.
        var loadsInstanceSize = insts.Any(i =>
            i is IrLoad { Access: { Width: 4, Offset: var off } }
            && (off == (uint)hints.ClassInstanceSizeOffset || off == (uint)(hints.ClassInstanceSizeOffset + 8))
        );
        var hasMultiply = insts.Any(static i => i is IrNumeric { Operation: IrNumericOperation.Multiply });
        return loadsInstanceSize && !hasMultiply;
    }

    private bool IsRuntimeClassInitPattern(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        if (hints.ClassCctorFinishedOffset <= 0)
            return false;
        var argument = body.Blocks[0].Parameters[0];
        var instructions = body.Blocks.SelectMany(static b => b.Instructions).ToArray();
        var reads = instructions
            .OfType<IrLoad>()
            .Where(i => i.Access is { MemoryIndex: 0, Width: 4 } && i.Access.Offset == (uint)hints.ClassCctorFinishedOffset && i.Pointer == argument)
            .ToArray();
        if (reads.Length == 0)
            return false;
        if (
            instructions
                .OfType<IrStore>()
                .Any(i =>
                    i.Access is { MemoryIndex: 0, Width: 4 } && i.Access.Offset == (uint)hints.ClassCctorFinishedOffset && i.Pointer == argument
                )
        )
            return true;
        // An inline fast-path wrapper may delegate the write to the actual
        // initializer, but must forward the same class and contain no other work.
        return body.Blocks.Length == 3
            && reads is [var flag]
            && body.Blocks[0].Instructions is [IrLoad]
            && body.Blocks[0].Terminator is IrConditionalBranch { Condition: var condition, WhenTrue: var fast, WhenFalse: var slow }
            && condition == flag.Result
            && fast.Arguments.IsEmpty
            && slow.Arguments.IsEmpty
            && body.Blocks.Single(b => b.Id == fast.Target) is { Instructions.IsEmpty: true, Terminator: IrReturn { Values.IsEmpty: true } }
            && body.Blocks.Single(b => b.Id == slow.Target)
                is {
                    Instructions: [IrDirectCall { Arguments: [var forwarded], Results.IsEmpty: true } call],
                    Terminator: IrBranch { Edge: var exit }
                }
            && forwarded == argument
            && exit.Target == fast.Target
            && exit.Arguments.IsEmpty
            && ClassifyHelper((uint)call.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.RuntimeClassInit;
    }

    private static RuntimeHelperKind ClassifyByName(string name) =>
        name switch
        {
            "il2cpp_codegen_initialize_runtime_metadata"
            or "il2cpp_codegen_initialize_runtime_metadata_inline"
            or "il2cpp_codegen_initialize_method" => RuntimeHelperKind.InitializeRuntimeMetadata,
            "il2cpp_runtime_class_init" or "il2cpp_codegen_runtime_class_init" or "il2cpp_codegen_runtime_class_init_export" =>
                RuntimeHelperKind.RuntimeClassInit,
            "il2cpp_object_new" or "il2cpp_codegen_object_new" => RuntimeHelperKind.ObjectNew,
            "SZArrayNew" or "il2cpp_array_new" or "il2cpp_array_new_specific" => RuntimeHelperKind.SZArrayNew,
            "il2cpp_array_new_full" => RuntimeHelperKind.ArrayNewFull,
            "il2cpp_value_box" or "il2cpp_codegen_value_box" => RuntimeHelperKind.ValueBox,
            "il2cpp_object_unbox" => RuntimeHelperKind.ObjectUnbox,
            "UnBoxNullable" => RuntimeHelperKind.NullableUnbox,
            "IsInst" or "IsInstClass" or "IsInstSealed" => RuntimeHelperKind.IsInst,
            "Castclass" or "CastclassClass" or "CastclassSealed" => RuntimeHelperKind.CastClass,
            "il2cpp_type_get_object" => RuntimeHelperKind.GetTypeObject,
            "il2cpp_codegen_get_thread_static_data" => RuntimeHelperKind.GetThreadStaticData,
            "il2cpp_gc_wbarrier_set_field" or "il2cpp_codegen_write_barrier" => RuntimeHelperKind.GcWriteBarrier,
            "memcpy" or "emscripten_memcpy_big" or "emscripten_memcpy_js" => RuntimeHelperKind.MemoryCopy,
            "memset" or "il2cpp_codegen_memset" => RuntimeHelperKind.MemoryZero,
            "memmove" => RuntimeHelperKind.MemoryMove,
            "il2cpp_raise_exception" or "il2cpp_codegen_raise_exception" or "__cxa_throw" => RuntimeHelperKind.RaiseException,
            "il2cpp_codegen_raise_profile_exception" => RuntimeHelperKind.RaiseProfileException,
            "il2cpp_codegen_raise_null_reference_exception" => RuntimeHelperKind.RaiseNullReferenceException,
            "il2cpp_codegen_raise_index_out_of_range_exception" => RuntimeHelperKind.RaiseIndexOutOfRangeException,
            "il2cpp_codegen_raise_invalid_cast_exception" => RuntimeHelperKind.RaiseInvalidCastException,
            _ when name.StartsWith("invoke_", StringComparison.Ordinal) => RuntimeHelperKind.EmscriptenInvoke,
            _ => RuntimeHelperKind.None,
        };

    private static RuntimeHelperInfo BuildHelperInfo(RuntimeHelperKind kind, uint fnIndex, string name, IrSignature sig)
    {
        if (kind == RuntimeHelperKind.GcWriteBarrier)
        {
            var hasObjPrefix = sig.Parameters.Length == 3;
            return new(kind, fnIndex, name, StoresValueInBarrier: sig.Parameters.Length >= 2, hasObjPrefix ? 1 : 0, hasObjPrefix ? 2 : 1);
        }
        return new(kind, fnIndex, name);
    }
}
