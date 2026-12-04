using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    internal static IrMethodBody RecoverExtendedReferenceJoins(IrMethodBody body, ImmutableArray<ManagedValueType> types)
    {
        var cfg = new ControlFlowGraph(body);
        var definitions = GuardAndHelperRewriter.BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        foreach (var join in body.Blocks.Skip(1))
        {
            var incoming = cfg.GetIncomingEdges(join.Id);
            if (
                incoming.Length < 2
                || incoming.Any(e =>
                    e.SourceBlockId == join.Id || cfg.GetBlock(e.SourceBlockId).Terminator is not (IrBranch or IrConditionalBranch or IrSwitch)
                )
            )
                continue;
            for (var parameterIndex = 0; parameterIndex < join.Parameters.Length; parameterIndex++)
            {
                var parameter = join.Parameters[parameterIndex];
                if (parameter.Type != IrType.Int64)
                    continue;
                TypeInfo element = null;
                var valid = true;
                var arguments = new Dictionary<IrEdge, IrValue?>(ReferenceEqualityComparer.Instance);
                foreach (var edge in incoming)
                {
                    var argument = edge.Edge.Arguments[parameterIndex];
                    if (constants.TryGetValue(argument.Id, out var bits) && bits == 0)
                    {
                        arguments[edge.Edge] = null;
                        continue;
                    }
                    if (
                        definitions.GetValueOrDefault(argument.Id)
                            is not IrNumeric { Operation: IrNumericOperation.ExtendUnsigned, Inputs: [{ Type: IrType.Int32 } reference] }
                        || GetType(types, reference) is not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: { } referent }
                        || element is not null && element != referent
                    )
                    {
                        valid = false;
                        break;
                    }
                    element = referent;
                    arguments[edge.Edge] = reference;
                }
                if (element is null || !valid)
                    continue;
                // zext(phi(ref, null)) retains the original GC-tracked values,
                // whereas phi(zext(ref), 0) hides them behind an integer join.
                // The extension remains explicit until its consumers recover.
                var next = body.ValueCount;
                var joined = new IrValue(next++, IrType.Int32);
                var blocks = body.Blocks.ToBuilder();
                foreach (var sourceId in incoming.Select(static e => e.SourceBlockId).Distinct())
                {
                    var index = cfg.GetBlockIndex(sourceId);
                    var source = blocks[index];
                    var instructions = source.Instructions.ToBuilder();
                    IrEdge Rewrite(IrEdge edge)
                    {
                        if (!arguments.TryGetValue(edge, out var original))
                            return edge;
                        var value = original ?? new IrValue(next++, IrType.Int32);
                        if (original is null)
                            instructions.Add(new IrConstant(source.Terminator.Address, value, 0));
                        return edge with { Arguments = edge.Arguments.SetItem(parameterIndex, value) };
                    }
                    var terminator = source.Terminator switch
                    {
                        IrBranch branch => branch with { Edge = Rewrite(branch.Edge) },
                        IrConditionalBranch branch => branch with { WhenTrue = Rewrite(branch.WhenTrue), WhenFalse = Rewrite(branch.WhenFalse) },
                        IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Rewrite)], Default = Rewrite(branch.Default) },
                        _ => source.Terminator,
                    };
                    blocks[index] = source with { Instructions = instructions.ToImmutable(), Terminator = terminator };
                }
                blocks[cfg.GetBlockIndex(join.Id)] = join with
                {
                    Parameters = join.Parameters.SetItem(parameterIndex, joined),
                    Instructions = join.Instructions.Insert(
                        0,
                        new IrNumeric(join.Terminator.Address, IrNumericOperation.ExtendUnsigned, [joined], parameter)
                    ),
                };
                return body with { Blocks = blocks.ToImmutable(), ValueCount = next };
            }
        }
        return body;
    }

    private static bool TryRecoverPackedWordStore(
        IrStore store,
        Dictionary<int, IrInstruction> definitions,
        Dictionary<int, ulong> constants,
        DefUseIndex uses,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (layout.PointerSize != 4 || store.Access is not { MemoryIndex: 0, Width: 8 } || store.Value.Type != IrType.Int64)
            return false;
        var address = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, uses);
        if (address.Base is not { } receiver)
            return false;
        var receiverType = GetType(types, receiver);
        if (
            receiverType
            is not { Kind: ManagedValueKind.ObjectReference, Type.IsValueType: false }
                and not { Kind: ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type.IsValueType: true }
        )
            return false;
        var type = receiverType.Type;
        var offset = address.Offset;
        var array = type.IsArray;
        var elementOffset = 0L;
        var stride = 0;
        if (array)
        {
            if (type.GetArrayRank() != 1 || !Il2CppRuntimeLayout.IsStructAggregate(type.ElementType))
                return false;
            type = type.ElementType;
            stride = layout.GetArrayElementStride(type);
            if (stride < 8 || offset < layout.ArrayHeaderSize || address.Index is not null && address.Scale % stride != 0)
                return false;
            elementOffset = Math.DivRem(offset - layout.ArrayHeaderSize, stride, out offset);
            if (offset > stride - 8 || elementOffset > int.MaxValue)
                return false;
        }
        else if (address.Index is not null)
            return false;
        ImmutableArray<FieldInfo>[] fields =
        [
            [],
            [],
        ];
        ImmutableArray<(ImmutableArray<FieldInfo> Chain, TypeInfo FieldType)>[] zeroFields =
        [
            [],
            [],
        ];
        var paddedBooleans = new bool[2];
        var words = new (IrValue Source, uint? Bits)[2];
        for (var word = 0; word < 2; word++)
        {
            if (!TryGetPackedWord(store.Value, word, definitions, constants, out words[word], 0))
                return false;
            if (!layout.TryResolveInstanceFieldChain(type, type.IsValueType, offset + word * 4, 4, null, out fields[word]))
            {
                if (words[word].Bits == 0 && layout.IsPureStructPaddingRange(type, offset + word * 4, 4))
                    continue;
                if (
                    words[word].Bits == 0
                    && layout.TryResolveCoveredFields(type, false, type.IsValueType, offset + word * 4, 4, out zeroFields[word])
                    && !zeroFields[word].Any(static f => f.Chain.Any(static member => Il2CppRuntimeLayout.IsExplicitLayout(member.DeclaringType)))
                )
                    continue;
                if (
                    layout.TryResolveInstanceFieldChain(type, type.IsValueType, offset + word * 4, 1, null, out fields[word])
                    && fields[word][^1].FieldType.FullName == "System.Boolean"
                    && layout.IsPureStructPaddingRange(type, offset + word * 4 + 1, 3)
                    && (
                        words[word].Bits is 0 or 1
                        || words[word].Bits is null
                            && GetType(types, words[word].Source) is { Kind: ManagedValueKind.Scalar, Type.FullName: "System.Boolean" }
                    )
                )
                    paddedBooleans[word] = true;
                else
                    return false;
            }
            if (fields[word].Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType)))
                return false;
            var fieldType = fields[word][^1].FieldType;
            var (source, bits) = words[word];
            if (fieldType.FullName is "System.IntPtr" or "System.UIntPtr")
            {
                if (
                    bits is null && GetType(types, source) is not { Kind: ManagedValueKind.Scalar, Type: not null }
                    || bits is null && GetType(types, source).Type != fieldType
                )
                    return false;
            }
            else if (fieldType.IsValueType)
            {
                if (
                    !paddedBooleans[word]
                    && (
                        !IsBitProjectableScalar(fieldType)
                        || layout.GetValueStorageSize(fieldType) != 4
                        || bits is null && GetType(types, source) is not { Kind: ManagedValueKind.Scalar, Type: not null }
                        || bits is null && !IsBitProjectableScalar(GetType(types, source).Type)
                    )
                )
                    return false;
            }
            else if (
                fieldType.IsPointer
                || fieldType.IsByRef
                || fieldType.IsGenericParameter
                || bits is { } constant && constant != 0
                || bits is null
                    && (
                        GetType(types, source) is not { Kind: ManagedValueKind.ObjectReference or ManagedValueKind.Null, Type: { } sourceType }
                        || !(
                            ManagedValueType.IsAssignableToClassOrInterface(sourceType, fieldType)
                            || IsPinnableSpanBacking(fields[word][^1], sourceType, layout)
                        )
                    )
            )
                return false;
        }
        if (fields.All(static f => f.IsEmpty) && zeroFields.All(static f => f.IsEmpty))
            return false;
        if (array)
        {
            IrValue index;
            if (address.Index is { } variable)
                index = AdjustArrayIndex(store.Address, variable, address.Scale / stride, elementOffset, ref nextId, instructions);
            else
            {
                index = new(nextId++, IrType.Int32);
                instructions.Add(new IrConstant(store.Address, index, (ulong)elementOffset));
            }
            var element = new IrValue(nextId++, IrType.Int32);
            instructions.Add(new IrArrayElementAddress(store.Address, receiver, index, type, element));
            receiver = element;
        }
        // Keep original SSA references in the CLR. Reconstructing them from an i64
        // would truncate pointers or lose GC tracking on a different managed host.
        for (var word = 0; word < 2; word++)
        {
            if (!zeroFields[word].IsEmpty)
            {
                // A packed word may clear a Boolean and its alignment padding
                // beside a live reference. Clear only its complete managed fields.
                EmitZeroFieldStores(store.Address, receiver, null, false, zeroFields[word], layout, ref nextId, instructions);
                continue;
            }
            if (fields[word].IsEmpty)
                continue;
            var fieldType = fields[word][^1].FieldType;
            var (value, bits) = words[word];
            var irType = GuardAndHelperRewriter.ValueLoadIrType(fieldType, layout.PointerSize);
            if (bits is { } constant)
            {
                value = new(nextId++, irType);
                instructions.Add(
                    fieldType.IsValueType ? new IrConstant(store.Address, value, constant) : new IrNullConstant(store.Address, fieldType, value)
                );
            }
            else if (irType == IrType.Float32)
            {
                var converted = new IrValue(nextId++, irType);
                instructions.Add(new IrNumeric(store.Address, IrNumericOperation.Reinterpret, [value], converted));
                value = converted;
            }
            instructions.Add(new IrFieldStore(store.Address, receiver, fields[word], value));
        }
        return true;
    }

    private static bool IsPinnableSpanBacking(FieldInfo field, TypeInfo source, Il2CppRuntimeLayout layout)
    {
        var span = field.DeclaringType;
        var pinnable = field.FieldType;
        if (
            field.Name != "_pinnable"
            || !span.IsGenericType
            || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
            || !pinnable.IsGenericType
            || pinnable.IsValueType
            || pinnable.GetGenericTypeDefinition().FullName != "System.Pinnable`1"
            || pinnable.Assembly != span.Assembly
            || span.GetGenericArguments() is not [var element]
            || !pinnable.GetGenericArguments().SequenceEqual([element])
            || layout.GetValueStorageSize(span) != layout.PointerSize * 2 + 4
            || !layout.TryResolveInstanceFieldChain(span, true, 0, layout.PointerSize, pinnable, out var backing)
            || !backing.SequenceEqual([field])
            || !layout.TryResolveInstanceFieldChain(span, true, layout.PointerSize, layout.PointerSize, null, out var offset)
            || offset is not [{ Name: "_byteOffset", FieldType.FullName: "System.IntPtr" }]
            || !layout.TryResolveInstanceFieldChain(span, true, layout.PointerSize * 2, 4, null, out var length)
            || length is not [{ Name: "_length", FieldType.FullName: "System.Int32" }]
        )
            return false;
        // System.Memory uses Unsafe.As<Pinnable<T>> for the original array or
        // string object. Keep that reference and the native-width byte offset;
        // introducing castclass here would reject its intentional representation.
        return source.IsArray && source.GetArrayRank() == 1 && source.ElementType == element
            || source == layout.SystemStringType && element.FullName == "System.Char";
    }

    private static bool TryGetPackedWord(
        IrValue value,
        int word,
        Dictionary<int, IrInstruction> definitions,
        Dictionary<int, ulong> constants,
        out (IrValue Source, uint? Bits) result,
        int depth
    )
    {
        result = default;
        if (depth > 8 || value.Type != IrType.Int64)
            return false;
        if (constants.TryGetValue(value.Id, out var bits))
        {
            result = (default, (uint)(bits >> (word * 32)));
            return true;
        }
        if (definitions.GetValueOrDefault(value.Id) is not IrNumeric numeric)
            return false;
        if (numeric is { Operation: IrNumericOperation.ExtendUnsigned or IrNumericOperation.ExtendSigned, Inputs: [{ Type: IrType.Int32 } source] })
        {
            if (constants.TryGetValue(source.Id, out var inputBits))
            {
                result = (
                    default,
                    word == 0 ? (uint)inputBits
                    : numeric.Operation == IrNumericOperation.ExtendSigned && (inputBits & 0x80000000) != 0 ? uint.MaxValue
                    : 0
                );
                return true;
            }
            if (word == 0)
                result = (source, null);
            else if (numeric.Operation == IrNumericOperation.ExtendUnsigned)
                result = (default, 0);
            else
                return false;
            return true;
        }
        if (
            numeric is { Operation: IrNumericOperation.ShiftLeft, Inputs: [var shifted, var amount] }
            && constants.TryGetValue(amount.Id, out var shift)
            && (shift & 63) == 32
        )
        {
            if (word == 0)
            {
                result = (default, 0);
                return true;
            }
            return TryGetPackedWord(shifted, 0, definitions, constants, out result, depth + 1);
        }
        if (numeric is not { Operation: IrNumericOperation.Or or IrNumericOperation.And, Inputs: [var left, var right] })
            return false;
        var knownLeft = TryGetPackedWord(left, word, definitions, constants, out var a, depth + 1);
        var knownRight = TryGetPackedWord(right, word, definitions, constants, out var b, depth + 1);
        var absorbing = numeric.Operation == IrNumericOperation.And ? 0U : uint.MaxValue;
        // A mask can discard an entire word even when that word arrived through
        // an untyped join. Its unknown bits do not affect the surviving reference.
        if (knownLeft && a.Bits == absorbing || knownRight && b.Bits == absorbing)
            result = (default, absorbing);
        else if (!knownLeft || !knownRight)
            return false;
        else if (a.Bits is { } ac && b.Bits is { } bc)
            result = (default, numeric.Operation == IrNumericOperation.Or ? ac | bc : ac & bc);
        else if (a.Bits == (numeric.Operation == IrNumericOperation.Or ? 0U : uint.MaxValue))
            result = b;
        else if (b.Bits == (numeric.Operation == IrNumericOperation.Or ? 0U : uint.MaxValue))
            result = a;
        else
            return false;
        return true;
    }
}
