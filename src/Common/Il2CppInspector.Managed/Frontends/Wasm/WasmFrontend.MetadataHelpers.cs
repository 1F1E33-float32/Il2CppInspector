using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Frontends.Wasm;

public sealed partial class WasmFrontend
{
    private bool IsGenericVirtualResolver(IrMethodBody body, RuntimeHelperLayoutHints hints)
    {
        if (
            body.Signature is not { Parameters: [IrType.Int32, IrType.Int32], Results: [IrType.Int32] }
            || hints.InflatedFlagMask == 0
            || hints.InflatedFlagOffset < 0
            || hints.MethodGenericMethodOffset < 0
            || hints.GenericMethodDefinitionOffset < 0
            || hints.GenericMethodContextOffset < 0
            || hints.ClassInstantiationOffset < 0
            || hints.MethodInstantiationOffset < 0
            || body.Blocks[0].Terminator is not IrConditionalBranch guard
        )
            return false;
        var defs = new DefUseIndex(body);
        var implementation = body.Blocks[0].Parameters[0];
        var requested = body.Blocks[0].Parameters[1];
        if (
            defs.GetDefinition(guard.Condition).Instruction is not IrNumeric { Operation: IrNumericOperation.And, Inputs: [var flags, var mask] }
            || defs.GetDefinition(mask).Instruction is not IrConstant bits
            || bits.Bits != hints.InflatedFlagMask
            || !Load(flags, 1, hints.InflatedFlagOffset, out var tested)
            || tested != implementation
        )
            return false;
        var cfg = new ControlFlowGraph(body);
        if (
            cfg.GetBlock(guard.WhenTrue.Target).Terminator is not IrBranch { Edge: var inflated }
            || cfg.GetBlock(guard.WhenFalse.Target).Terminator is not IrBranch { Edge: var plain }
            || plain.Target != inflated.Target
            || plain.Arguments.Length != 2
            || inflated.Arguments.Length != 2
        )
            return false;
        var definitionIndex = plain.Arguments.IndexOf(implementation);
        if (
            definitionIndex < 0
            || defs.GetDefinition(plain.Arguments[1 - definitionIndex]).Instruction is not IrConstant { Bits: 0 }
            || !Load(inflated.Arguments[definitionIndex], 4, hints.GenericMethodDefinitionOffset, out var generic)
            || !Load(generic, 4, hints.MethodGenericMethodOffset, out var owner)
            || owner != implementation
            || !Load(
                inflated.Arguments[1 - definitionIndex],
                4,
                hints.GenericMethodContextOffset + hints.ClassInstantiationOffset,
                out var classOwner
            )
            || classOwner != generic
        )
            return false;
        var join = cfg.GetBlock(plain.Target);
        // Generic dispatch combines the override's definition and class_inst with
        // method_inst from the requested MethodInfo in one Il2CppGenericMethod.
        var stores = join.Instructions.OfType<IrStore>().Where(static s => s.Access is { MemoryIndex: 0, Width: 4 }).ToArray();
        foreach (var definition in stores.Where(s => s.Value == join.Parameters[definitionIndex]))
        {
            if (
                defs.GetDefinition(definition.Pointer).Instruction
                    is not IrNumeric { Operation: IrNumericOperation.Subtract, Inputs: [var originalStack, var frameSize] }
                || defs.GetDefinition(originalStack).Instruction is not IrGlobalRead stack
                || stack.Index != StackPointerGlobalIndex
                || defs.GetDefinition(frameSize).Instruction is not IrConstant frame
            )
                continue;
            var start = (long)definition.Access.Offset - hints.GenericMethodDefinitionOffset;
            if (
                start >= 0
                && (ulong)(start + hints.GenericMethodContextOffset + hints.MethodInstantiationOffset + 4) <= frame.Bits
                && stores.Any(s =>
                    s.Pointer == definition.Pointer
                    && s.Access.Offset == start + hints.GenericMethodContextOffset + hints.ClassInstantiationOffset
                    && s.Value == join.Parameters[1 - definitionIndex]
                )
                && stores.Any(s =>
                    s.Pointer == definition.Pointer
                    && s.Access.Offset == start + hints.GenericMethodContextOffset + hints.MethodInstantiationOffset
                    && Load(s.Value, 4, hints.GenericMethodContextOffset + hints.MethodInstantiationOffset, out var spec)
                    && Load(spec, 4, hints.MethodGenericMethodOffset, out var arg)
                    && arg == requested
                )
            )
                return true;
        }
        return false;

        bool Load(IrValue value, int width, int offset, out IrValue pointer)
        {
            pointer = default;
            if (
                defs.GetDefinition(value).Instruction is not IrLoad { Access.MemoryIndex: 0 } load
                || load.Access.Width != width
                || load.Access.Offset != offset
            )
                return false;
            pointer = load.Pointer;
            return true;
        }
    }

    private bool IsArrayStoreCheck(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        if (
            hints.ClassElementClassOffset < 0
            || body.Signature is not { Parameters: [IrType.Int32, IrType.Int32], Results.IsEmpty: true }
            || body.Blocks.Length != 4
            || body.Blocks[0]
                is not {
                    Parameters: [var array, var value],
                    Instructions.IsEmpty: true,
                    Terminator: IrConditionalBranch { Condition: var tested, WhenTrue: var nonnull, WhenFalse: var done }
                }
            || tested != value
        )
            return false;
        var check = body.Blocks.First(b => b.Id == nonnull.Target);
        if (
            check.Instructions
                is not [
                    IrLoad { Access: { MemoryIndex: 0, Offset: 0, Width: 4 }, Pointer: var loadedArray, Result: var klass },
                    IrLoad { Access: { MemoryIndex: 0, Width: 4, Offset: var elementOffset }, Pointer: var loadedClass, Result: var element },
                    IrDirectCall { Arguments: [var checkedValue, var checkedClass], Results: [var compatible] } isInst,
                ]
            || loadedArray != array
            || loadedClass != klass
            || elementOffset != hints.ClassElementClassOffset
            || checkedValue != value
            || checkedClass != element
            || ClassifyHelper((uint)isInst.Target.Identity, hints, depth + 1).Kind != RuntimeHelperKind.IsInst
            || check.Terminator is not IrConditionalBranch { Condition: var compatibility, WhenTrue: var success, WhenFalse: var failure }
            || compatibility != compatible
            || success.Target != done.Target
            || body.Blocks.First(b => b.Id == done.Target) is not { Instructions.IsEmpty: true, Terminator: IrReturn { Values.IsEmpty: true } }
        )
            return false;
        var failed = body.Blocks.First(b => b.Id == failure.Target);
        if (
            failed
                is not {
                    Terminator: IrTrap,
                    Instructions: [
                        IrDirectCall { Arguments.IsEmpty: true, Results: [var exception] } factory,
                        IrConstant { Bits: 0, Result: var methodInfo },
                        IrDirectCall { Arguments: [var thrown, var info], Results.IsEmpty: true } raise,
                    ]
                }
            || thrown != exception
            || info != methodInfo
        )
            return false;
        return ClassifyExceptionFactory(factory.Target, hints, depth + 1, []) == RuntimeHelperKind.RaiseArrayTypeMismatchException
            && ClassifyHelper((uint)raise.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.RaiseException;
    }

    private static bool IsCompareExchange(IrMethodBody body)
    {
        if (
            body.Signature is not { Parameters: [IrType.Int32, IrType.Int32, IrType.Int32], Results: [IrType.Int32] }
            || body.Blocks
                is not [
                    {
                        Parameters: [var location, var value, var comparand],
                        Instructions: [
                            IrLoad { Access: { MemoryIndex: 0, Offset: 0, Width: 4 }, Pointer: var loadedLocation, Result: var old },
                            IrNumeric { Operation: IrNumericOperation.Equal, Inputs: [var equalLeft, var equalRight], Result: var equal },
                            IrSelect
                            {
                                Condition: var selectCondition,
                                WhenTrue: var selectedValue,
                                WhenFalse: var selectedOld,
                                Result: var selected
                            },
                            IrStore { Access: { MemoryIndex: 0, Offset: 0, Width: 4 }, Pointer: var storedLocation, Value: var stored },
                            IrSelect { Condition: var resultCondition, WhenTrue: var resultComparand, WhenFalse: var resultOld, Result: var result },
                        ],
                        Terminator: IrReturn { Values: [var returned] }
                    },
                ]
        )
            return false;
        return loadedLocation == location
            && storedLocation == location
            && ((equalLeft == old && equalRight == comparand) || (equalLeft == comparand && equalRight == old))
            && selectCondition == equal
            && selectedValue == value
            && selectedOld == old
            && stored == selected
            && resultCondition == equal
            && resultComparand == comparand
            && resultOld == old
            && result == returned;
    }

    private static bool IsMethodMetadataInitialization(IrMethodBody body, RuntimeHelperLayoutHints hints)
    {
        if (
            body.Signature is not { Parameters: [IrType.Int32], Results: [IrType.Int32] }
            || hints.MethodRgctxDataOffset < 0
            || hints.MethodGenericMethodOffset < 0
            || hints.MethodTokenOffset < 0
            || hints.MethodKlassOffset < 0
            || hints.GenericMethodDefinitionOffset < 0
            || hints.GenericMethodContextOffset < 0
            || hints.ClassImageOffset < 0
        )
            return false;
        var method = body.Blocks[0].Parameters[0];
        var returns = body.Blocks.Select(static b => b.Terminator).OfType<IrReturn>().ToArray();
        if (returns.Length != 1 || returns[0].Values is not [var returned] || returned != method)
            return false;
        var defs = new DefUseIndex(body);
        var instructions = body.Blocks.SelectMany(static b => b.Instructions).ToArray();
        var writes = instructions.OfType<IrStore>().Where(s => s.Pointer == method).ToArray();
        if (
            writes is not [var write]
            || write.Access is not { MemoryIndex: 0, Width: 4 }
            || write.Access.Offset != hints.MethodRgctxDataOffset
            || defs.GetDefinition(write.Value).Instruction is not IrDirectCall initializer
        )
            return false;
        var args = initializer.Arguments;
        if (initializer.Target.ImportName?.StartsWith("invoke_", StringComparison.Ordinal) == true)
            args = args[1..];
        if (
            args.Length != 4
            || !Load(args[0], hints.ClassImageOffset, out var klass)
            || !Load(klass, hints.MethodKlassOffset, out var definition)
            || !Load(args[1], hints.MethodTokenOffset, out var tokenMethod)
            || tokenMethod != definition
            || !Load(definition, hints.GenericMethodDefinitionOffset, out var genericMethod)
            || !Load(genericMethod, hints.MethodGenericMethodOffset, out var owner)
            || owner != method
        )
            return false;
        var context = AddressAnalysis.DecomposePointer(args[2], defs);
        if (context.Base != genericMethod || context.Index is not null || context.Offset != hints.GenericMethodContextOffset)
            return false;

        // The initialized fast path must return the original MethodInfo without
        // passing through the RGCTX allocation/store path.
        if (
            body.Blocks[0].Terminator is not IrConditionalBranch branch
            || !Load(branch.Condition, hints.MethodRgctxDataOffset, out var checkedMethod)
            || checkedMethod != method
        )
            return false;
        var cfg = new ControlFlowGraph(body);
        return cfg.GetBlock(branch.WhenTrue.Target).Terminator == returns[0];

        bool Load(IrValue value, int offset, out IrValue pointer)
        {
            pointer = default;
            if (defs.GetDefinition(value).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } load || load.Access.Offset != offset)
                return false;
            pointer = load.Pointer;
            return true;
        }
    }

    private bool IsRuntimeTypeObjectFactory(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        if (
            body.Signature is not { Parameters: [IrType.Int32], Results: [IrType.Int32] }
            || body.Blocks.Length != 4
            || hints.ReflectionTypeHandleOffset < 0
            || _runtimeTypeGlobals is null
        )
            return false;
        var instructions = body.Blocks.SelectMany(static b => b.Instructions).ToArray();
        var calls = instructions.OfType<IrDirectCall>().ToArray();
        if (calls.Length != 3)
            return false;
        var defs = new DefUseIndex(body);
        foreach (var allocation in calls)
        {
            if (
                allocation is not { Arguments: [var klass], Results: [var instance] }
                || defs.GetDefinition(klass).Instruction is not IrLoad classLoad
            )
                continue;
            var address = AddressAnalysis.DecomposeMemoryAccess(classLoad.Access, classLoad.Pointer, defs);
            if (
                !address.IsConstant
                || !_runtimeTypeGlobals.TryGetValue((ulong)address.Offset, out var type)
                || type.FullName != "System.RuntimeType"
                || ClassifyHelper((uint)allocation.Target.Identity, hints, depth + 1).Kind != RuntimeHelperKind.ObjectNew
            )
                continue;
            var stores = instructions.OfType<IrStore>().Where(s => s.Pointer == instance).ToArray();
            if (
                stores is not [var store]
                || store.Access is not { MemoryIndex: 0, Width: 4 }
                || store.Access.Offset != hints.ReflectionTypeHandleOffset
                || defs.GetDefinition(store.Value).Instruction is not IrLoad snapshot
            )
                continue;
            var snapshotAddress = AddressAnalysis.DecomposeMemoryAccess(snapshot.Access, snapshot.Pointer, defs);
            if (
                instructions.OfType<IrStore>().Count(s => AddressAnalysis.DecomposeMemoryAccess(s.Access, s.Pointer, defs) == snapshotAddress) != 1
                || !instructions
                    .OfType<IrStore>()
                    .Any(s =>
                        s.Value == body.Blocks[0].Parameters[0]
                        && s.Access.Width == 4
                        && AddressAnalysis.DecomposeMemoryAccess(s.Access, s.Pointer, defs) == snapshotAddress
                    )
            )
                continue;
            var lookup = calls.FirstOrDefault(c => c != allocation && c.Arguments.Length == 3 && c.Results.Length == 1 && c.Arguments[2] != instance);
            var insert = calls.FirstOrDefault(c => c != allocation && c.Arguments.Length == 3 && c.Results.Length == 1 && c.Arguments[2] == instance);
            if (
                lookup is null
                || insert is null
                || lookup.Arguments[1] != insert.Arguments[1]
                || AddressAnalysis.DecomposePointer(lookup.Arguments[1], defs) != snapshotAddress
                || body.Blocks[0].Terminator is not IrConditionalBranch branch
                || branch.Condition != lookup.Results[0]
            )
                continue;
            var cfg = new ControlFlowGraph(body);
            var hit = cfg.GetBlock(branch.WhenTrue.Target);
            var miss = cfg.GetBlock(branch.WhenFalse.Target);
            if (
                hit.Terminator is not IrBranch { Edge: { Arguments: [var cached] } } hitBranch
                || miss.Terminator is not IrBranch { Edge: { Arguments: [var created] } } missBranch
                || !miss.Instructions.Contains(allocation)
                || !miss.Instructions.Contains(store)
                || !miss.Instructions.Contains(insert)
                || hitBranch.Edge.Target != missBranch.Edge.Target
                || created != insert.Results[0]
                || defs.GetDefinition(cached).Instruction is not IrLoad cachedLoad
                || AddressAnalysis.DecomposeMemoryAccess(cachedLoad.Access, cachedLoad.Pointer, defs)
                    != AddressAnalysis.DecomposePointer(lookup.Arguments[2], defs)
                || cfg.GetBlock(hitBranch.Edge.Target) is not { Parameters: [var result], Terminator: IrReturn { Values: [var returned] } }
                || result != returned
            )
                continue;
            return true;
        }
        return false;
    }

    private bool IsObjectGetType(IrMethodBody body, RuntimeHelperLayoutHints hints, int depth)
    {
        if (
            body.Signature is not { Parameters: [IrType.Int32], Results: [IrType.Int32] }
            || body.Blocks
                is not [
                    {
                        Instructions: [
                            IrLoad { Access: { MemoryIndex: 0, Offset: 0, Width: 4 }, Pointer: var obj, Result: var klass },
                            IrConstant { Bits: var offset, Result: var constant },
                            IrNumeric { Operation: IrNumericOperation.Add, Inputs: [var left, var right], Result: var handle },
                            IrDirectCall { Arguments: [var argument], Results: [var result] } call,
                        ],
                        Terminator: IrReturn { Values: [var returned] }
                    },
                ]
        )
            return false;
        return obj == body.Blocks[0].Parameters[0]
            && offset == (ulong)hints.ClassByvalArgOffset
            && ((left == klass && right == constant) || (right == klass && left == constant))
            && argument == handle
            && returned == result
            && ClassifyHelper((uint)call.Target.Identity, hints, depth + 1).Kind == RuntimeHelperKind.GetTypeObject;
    }
}
