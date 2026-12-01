using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    private static bool TryRecoverWideByteArrayLoad(
        IrLoad load,
        DefUseIndex defs,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (load.Access.MemoryIndex != 0 || load.Access.Width is not (2 or 4 or 8))
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(
            load.Access,
            load.Pointer,
            defs,
            isUnscaledIndex: (array, index) => ManagedTypePropagation.IsArrayIndex(array, index, types.AsSpan())
        );
        if (
            address.Base is not { } array
            || GetType(types, array)
                is not { Kind: ManagedValueKind.ObjectReference, Type: { IsArray: true, ElementType.FullName: "System.Byte" } arrayType }
            || arrayType.GetArrayRank() != 1
            || address.Index is not null && address.Scale != 1
            || address.Offset < layout.ArrayHeaderSize
        )
            return false;
        var offset = address.Offset - layout.ArrayHeaderSize;
        if (offset > int.MaxValue - load.Access.Width)
            return false;
        IrValue index;
        if (address.Index is { } dynamicIndex)
            index = OffsetArrayIndex(load.Address, dynamicIndex, offset, ref nextId, instructions);
        else
        {
            index = new(nextId++, IrType.Int32);
            instructions.Add(new IrConstant(load.Address, index, (ulong)offset));
        }
        var bitsType = load.Access.Width == 8 ? IrType.Int64 : IrType.Int32;
        IrValue combined = default;
        // Expand the exact little-endian byte interval. Each access remains an
        // array access, so no unaligned native pointer or host-endian load leaks
        // into the CIL and no bytes beyond the requested width are read.
        for (var part = 0; part < load.Access.Width; part++)
        {
            var elementIndex = OffsetArrayIndex(load.Address, index, part, ref nextId, instructions);
            var value = new IrValue(nextId++, IrType.Int32);
            instructions.Add(new IrArrayLoad(load.Address, array, elementIndex, arrayType.ElementType, value));
            if (bitsType == IrType.Int64)
            {
                var extended = new IrValue(nextId++, bitsType);
                instructions.Add(new IrNumeric(load.Address, IrNumericOperation.ExtendUnsigned, [value], extended));
                value = extended;
            }
            if (part != 0)
            {
                var shift = new IrValue(nextId++, bitsType);
                var shifted = new IrValue(nextId++, bitsType);
                var merged = new IrValue(nextId++, bitsType);
                instructions.Add(new IrConstant(load.Address, shift, (ulong)part * 8));
                instructions.Add(new IrNumeric(load.Address, IrNumericOperation.ShiftLeft, [value, shift], shifted));
                instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Or, [combined, shifted], merged));
                value = merged;
            }
            combined = value;
        }
        if (load.Result.Type is IrType.Float32 or IrType.Float64)
            instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Reinterpret, [combined], load.Result));
        else if (load.Result.Type == bitsType && load.Access.Width * 8 == IrSemantics.GetBitWidth(bitsType))
            instructions[^1] = IrSemantics.RewriteResults(instructions[^1], value => value == combined ? load.Result : value);
        else
            MemoryAccessNormalizer.ProjectInteger(load, combined, 0, ref nextId, instructions);
        return true;
    }

    private static bool TryRecoverNarrowLoad(
        IrLoad load,
        DefUseIndex defUse,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (load.Access.MemoryIndex != 0 || load.Access.Width is not (1 or 2 or 4) || load.Result.Type is not (IrType.Int32 or IrType.Int64))
            return false;
        var expression = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defUse);
        if (expression.Base is not { } receiver || expression.Index is not null || expression.Offset < 0)
            return false;
        var receiverType = GetType(types, receiver);
        var isValueAddress = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
        var isStatic = receiverType.Kind == ManagedValueKind.StaticFieldsPointer;
        if (!isValueAddress && !isStatic && receiverType.Kind != ManagedValueKind.ObjectReference)
            return false;

        ImmutableArray<FieldInfo> fields = [];
        TypeInfo scalarType = null;
        var byteOffset = 0L;
        if (isValueAddress && IsInteger(receiverType.Type))
        {
            scalarType = receiverType.Type;
            byteOffset = expression.Offset;
        }
        else
        {
            for (var width = load.Access.Width * 2; width <= 8; width *= 2)
            {
                var found = isStatic
                    ? layout.TryResolveStaticFieldChain(receiverType.Type, expression.Offset, width, null, out fields)
                    : layout.TryResolveInstanceFieldChain(receiverType.Type, isValueAddress, expression.Offset, width, null, out fields);
                if (found && IsInteger(fields[^1].FieldType))
                {
                    scalarType = fields[^1].FieldType;
                    break;
                }
            }
        }
        if (scalarType is null)
            return false;
        var scalarWidth = layout.GetValueStorageSize(scalarType);
        if (load.Access.Width >= scalarWidth || byteOffset > scalarWidth - load.Access.Width)
            return false;

        // Wasm memory is little-endian. A narrowed read is a bit projection of the
        // managed integer, including its explicit sign extension, not a byref cast.
        if (receiverType is { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: true })
        {
            var unboxed = new IrValue(nextId++, receiver.Type);
            instructions.Add(new IrUnbox(load.Address, receiverType.Type, receiver, false, unboxed));
            receiver = unboxed;
        }
        var value = new IrValue(nextId++, scalarWidth == 8 ? IrType.Int64 : IrType.Int32);
        instructions.Add(
            fields.IsEmpty ? new IrIndirectLoad(load.Address, receiver, scalarType, value)
            : isStatic ? new IrStaticFieldLoad(load.Address, fields, value)
            : new IrFieldLoad(load.Address, receiver, fields, value)
        );
        MemoryAccessNormalizer.ProjectInteger(load, value, (int)byteOffset, ref nextId, instructions);
        return true;

        static bool IsInteger(TypeInfo type)
        {
            if (type is { IsEnum: true })
                type = type.GetEnumUnderlyingType();
            return type?.FullName
                is "System.Int16"
                    or "System.UInt16"
                    or "System.Char"
                    or "System.Int32"
                    or "System.UInt32"
                    or "System.Int64"
                    or "System.UInt64";
        }
    }
}
