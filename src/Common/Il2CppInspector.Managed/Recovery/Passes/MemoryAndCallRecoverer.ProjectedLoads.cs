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
    internal static IrMethodBody RecoverProjectedFieldLoads(IrMethodBody body, ImmutableArray<ManagedValueType> types, Il2CppRuntimeLayout layout)
    {
        var definitions = new DefUseIndex(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        foreach (var block in body.Blocks)
        foreach (var load in block.Instructions.OfType<IrLoad>())
        {
            if (load.Access is not { MemoryIndex: 0, Width: 4 or 8 } || load.Result.Type is not (IrType.Int32 or IrType.Int64))
                continue;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, definitions);
            if (address is not { Base: { } receiver, Index: null })
                continue;
            var receiverType = GetType(types, receiver);
            var isStatic = receiverType.Kind == ManagedValueKind.StaticFieldsPointer;
            var isValue = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress or ManagedValueKind.Value;
            if ((!isStatic && !isValue && receiverType.Kind != ManagedValueKind.ObjectReference) || receiverType.Type is null)
                continue;
            var fields = new Dictionary<int, (IrValue Result, ImmutableArray<FieldInfo> Chain, int Width)>();
            var removed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) { load };
            var observed = new HashSet<int>();
            if (!Visit(load.Result, 0, load.Access.Width, 0) || fields.Count == 0)
                continue;
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            var next = body.ValueCount;
            var instance = receiver;
            if (!isStatic && !isValue && receiverType.Type.IsValueType)
            {
                instance = new(next++, receiver.Type);
                instructions.Add(new IrUnbox(load.Address, receiverType.Type, receiver, false, instance));
            }
            // All consumers observe complete fields, not the intervening padding
            // or a packed integer representation of references. Read each field
            // at the original load so later mutations cannot change its snapshot.
            foreach (var (result, chain, width) in fields.Values)
            {
                var type = chain[^1].FieldType;
                var native = GuardAndHelperRewriter.ValueLoadIrType(type, layout.PointerSize);
                var projected = type.IsValueType && (width < 4 || native != result.Type);
                var value = projected ? new IrValue(next++, native) : result;
                instructions.Add(
                    isStatic ? new IrStaticFieldLoad(load.Address, chain, value) : new IrFieldLoad(load.Address, instance, chain, value)
                );
                if (native is IrType.Float32 or IrType.Float64)
                {
                    var bits = new IrValue(next++, width == 8 ? IrType.Int64 : IrType.Int32);
                    instructions.Add(new IrNumeric(load.Address, IrNumericOperation.Reinterpret, [value], bits));
                    value = bits;
                }
                if (projected && width * 8 == IrSemantics.GetBitWidth(result.Type))
                    instructions[^1] = IrSemantics.RewriteResults(instructions[^1], v => v == value ? result : v);
                else if (projected)
                    MemoryAccessNormalizer.ProjectInteger(
                        new(load.Address, new(0, 0, 0, width, false), receiver, result),
                        value,
                        0,
                        ref next,
                        instructions
                    );
            }
            return RecoveryFinalizer.SimplifyGraph(
                body with
                {
                    ValueCount = next,
                    Blocks =
                    [
                        .. body.Blocks.Select(b =>
                            b with
                            {
                                Instructions =
                                [
                                    .. b.Instructions.SelectMany(i =>
                                        ReferenceEquals(i, load) ? instructions.ToImmutable()
                                        : removed.Contains(i) ? ImmutableArray<IrInstruction>.Empty
                                        : [i]
                                    ),
                                ],
                            }
                        ),
                    ],
                }
            );

            bool Visit(IrValue value, int offset, int width, int depth)
            {
                if (depth > 8 || !observed.Add(value.Id))
                    return false;
                var uses = definitions.GetUses(value);
                if (uses.IsEmpty)
                    return false;
                foreach (var use in uses)
                {
                    if (
                        use.Kind != ValueUseKind.InstructionOperand
                        || body.Blocks.Single(b => b.Id == use.BlockId).Instructions[use.InstructionIndex] is not IrNumeric numeric
                    )
                        return false;
                    var targetOffset = offset;
                    var targetWidth = width;
                    switch (numeric)
                    {
                        case { Operation: IrNumericOperation.Wrap, Inputs: [var input], Result.Type: IrType.Int32 } when input == value:
                            targetWidth = Math.Min(width, 4);
                            break;
                        case { Operation: IrNumericOperation.ShiftRightUnsigned, Inputs: [var input, var amount] }
                            when input == value
                                && constants.TryGetValue(amount.Id, out var shift)
                                && shift > 0
                                && shift < (ulong)width * 8
                                && shift % 8 == 0:
                            targetOffset += (int)shift / 8;
                            targetWidth -= (int)shift / 8;
                            break;
                        case { Operation: IrNumericOperation.And, Inputs: [var left, var right] }
                            when (left == value || right == value)
                                && constants.TryGetValue((left == value ? right : left).Id, out var mask)
                                && mask is 0xFF or 0xFFFF or uint.MaxValue:
                            targetWidth = Math.Min(
                                width,
                                mask == 0xFF ? 1
                                    : mask == 0xFFFF ? 2
                                    : 4
                            );
                            break;
                        default:
                            return false;
                    }
                    removed.Add(numeric);
                    var found = isStatic
                        ? layout.TryResolveStaticFieldChain(
                            receiverType.Type,
                            address.Offset + targetOffset,
                            targetWidth,
                            null,
                            out var chain,
                            receiverType.Flag
                        )
                        : layout.TryResolveInstanceFieldChain(
                            receiverType.Type,
                            isValue,
                            address.Offset + targetOffset,
                            targetWidth,
                            null,
                            out chain
                        );
                    if (
                        found
                        && !chain.Any(static f => Il2CppRuntimeLayout.IsExplicitLayout(f.DeclaringType))
                        && (
                            !chain[^1].FieldType.IsValueType
                            && !chain[^1].FieldType.IsPointer
                            && !chain[^1].FieldType.IsByRef
                            && !chain[^1].FieldType.IsGenericParameter
                                ? targetWidth == layout.PointerSize
                                    && IrSemantics.GetBitWidth(numeric.Result.Type) == layout.PointerSize * 8
                                    && ReferenceConsumers(numeric.Result, chain[^1].FieldType)
                                : IsBitProjectableScalar(chain[^1].FieldType)
                                    || chain[^1].FieldType.FullName is "System.Boolean" or "System.Byte" or "System.SByte"
                        )
                    )
                        fields[numeric.Result.Id] = (numeric.Result, chain, targetWidth);
                    else if (!Visit(numeric.Result, targetOffset, targetWidth, depth + 1))
                        return false;
                }
                return true;
            }

            bool ReferenceConsumers(IrValue value, TypeInfo type)
            {
                foreach (var use in definitions.GetUses(value))
                {
                    var consumer = body.Blocks.Single(b => b.Id == use.BlockId);
                    if (use.Kind != ValueUseKind.InstructionOperand)
                    {
                        if (
                            use.Kind == ValueUseKind.TerminatorCondition
                            && consumer.Terminator is IrConditionalBranch { Condition: var condition }
                            && condition == value
                        )
                            continue;
                        return false;
                    }
                    var instruction = consumer.Instructions[use.InstructionIndex];
                    var expected = instruction switch
                    {
                        IrFieldStore write when write.Value == value => write.FieldChain[^1].FieldType,
                        IrStaticFieldStore write when write.Value == value => write.FieldChain[^1].FieldType,
                        IrIndirectStore write when write.Value == value => write.ValueType,
                        IrArrayStore write when write.Value == value => write.ElementType,
                        _ => null,
                    };
                    if (
                        expected is { IsValueType: false, IsPointer: false, IsByRef: false }
                        && ManagedValueType.IsAssignableToClassOrInterface(type, expected)
                    )
                        continue;
                    if (
                        instruction is IrNumeric
                        {
                            Operation: IrNumericOperation.Equal or IrNumericOperation.NotEqual or IrNumericOperation.EqualZero
                        }
                    )
                        continue;
                    // A reused native stack region can retain an earlier aggregate
                    // type until lifetime segregation. Numeric consumers do not
                    // establish a reference snapshot of that earlier aggregate.
                    return false;
                }
                return true;
            }
        }
        return body;
    }
}
