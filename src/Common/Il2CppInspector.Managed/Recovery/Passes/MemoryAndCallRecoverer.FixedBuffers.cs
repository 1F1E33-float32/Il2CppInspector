using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    private static bool TryRecoverFixedBufferAccess(
        IrInstruction instruction,
        IrMemoryAccess access,
        IrValue pointer,
        DefUseIndex definitions,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (access.MemoryIndex != 0 || access.Width is not (1 or 2 or 4 or 8))
            return false;
        var expression = AddressAnalysis.DecomposeMemoryAccess(
            access,
            pointer,
            definitions,
            isUnscaledIndex: (root, index) =>
                GetType(types, root)
                    is { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.ObjectReference, Type: { } container }
                && (!container.IsValueType || Il2CppRuntimeLayout.IsStructAggregate(container))
                && GetType(types, index).Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
                && root.Type == index.Type
        );
        if (expression.Base is not { } receiver)
            return false;
        var type = GetType(types, receiver);
        var isStatic = type.Kind == ManagedValueKind.StaticFieldsPointer;
        var valueAddress = type.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
        if (
            (!isStatic && !valueAddress && type.Kind != ManagedValueKind.ObjectReference)
            || !layout.TryResolveFixedBufferElement(
                type.Type,
                isStatic,
                valueAddress,
                expression.Offset,
                access.Width,
                out var fields,
                out var byteOffset,
                type.Flag
            )
        )
            return false;
        // The compiler-generated element field addresses the entire repeated
        // storage. Subsequent elements are data, not trailing struct padding.
        if (!isStatic && !valueAddress && type.Type.IsValueType)
        {
            var unboxed = new IrValue(nextId++, pointer.Type);
            instructions.Add(new IrUnbox(instruction.Address, type.Type, receiver, false, unboxed));
            receiver = unboxed;
        }
        var first = new IrValue(nextId++, pointer.Type);
        instructions.Add(
            isStatic ? new IrStaticFieldAddress(instruction.Address, fields, first) : new IrFieldAddress(instruction.Address, receiver, fields, first)
        );
        var target = first;
        if (expression.Index is { } index)
        {
            var scaled = AdjustArrayIndex(instruction.Address, index, expression.Scale, byteOffset, ref nextId, instructions);
            target = new(nextId++, pointer.Type);
            instructions.Add(new IrPointerOffset(instruction.Address, first, scaled, fields[^1].FieldType, true, false, target));
        }
        else if (byteOffset != 0)
        {
            var offset = new IrValue(nextId++, pointer.Type);
            target = new(nextId++, pointer.Type);
            instructions.Add(new IrConstant(instruction.Address, offset, (ulong)byteOffset));
            instructions.Add(new IrPointerOffset(instruction.Address, first, offset, fields[^1].FieldType, true, false, target));
        }
        instructions.Add(
            instruction is IrLoad load
                ? load with
                {
                    Pointer = target,
                    Access = access with { Offset = 0 },
                }
                : ((IrStore)instruction) with
                {
                    Pointer = target,
                    Access = access with { Offset = 0 },
                }
        );
        return true;
    }
}
