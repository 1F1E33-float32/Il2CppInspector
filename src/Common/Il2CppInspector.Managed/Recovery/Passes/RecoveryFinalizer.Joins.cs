using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class RecoveryFinalizer
{
    internal static IrMethodBody NormalizePackedValueJoins(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        ref ImmutableArray<ManagedLocalSlot> slots
    )
    {
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        var cfg = new ControlFlowGraph(body);
        var targets = new Dictionary<int, TypeInfo>();
        foreach (var block in body.Blocks)
        {
            if (block.Id != cfg.EntryBlock.Id)
                for (var i = 0; i < block.Parameters.Length; i++)
                    FindTarget(block.Parameters[i], [.. cfg.GetIncomingEdges(block.Id).Select(e => e.Edge.Arguments[i])]);
            foreach (var select in block.Instructions.OfType<IrSelect>())
                FindTarget(select.Result, [select.WhenTrue, select.WhenFalse]);
        }
        if (targets.Count == 0)
            return body;
        var next = body.ValueCount;
        var locals = slots.ToBuilder();
        var blocks = ImmutableArray.CreateBuilder<IrBlock>();
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                if (instruction is IrSelect select && targets.TryGetValue(select.Result.Id, out var type))
                    instructions.Add(select with { WhenTrue = Convert(select.WhenTrue, type), WhenFalse = Convert(select.WhenFalse, type) });
                else
                    instructions.Add(instruction);
            }
            var terminator = block.Terminator switch
            {
                IrBranch branch => branch with { Edge = Edge(branch.Edge) },
                IrConditionalBranch branch => branch with { WhenTrue = Edge(branch.WhenTrue), WhenFalse = Edge(branch.WhenFalse) },
                IrSwitch branch => branch with { Cases = [.. branch.Cases.Select(Edge)], Default = Edge(branch.Default) },
                _ => block.Terminator,
            };
            blocks.Add(block with { Instructions = instructions.ToImmutable(), Terminator = terminator });

            IrEdge Edge(IrEdge edge) =>
                edge with
                {
                    Arguments =
                    [
                        .. edge.Arguments.Select(
                            (argument, i) =>
                                targets.TryGetValue(cfg.GetBlock(edge.Target).Parameters[i].Id, out var type) ? Convert(argument, type) : argument
                        ),
                    ],
                };

            IrValue Convert(IrValue value, TypeInfo type)
            {
                if (types[value.Id].Kind == ManagedValueKind.Value)
                    return value;
                var constant = constants.TryGetValue(value.Id, out var bits);
                var fields = new List<(ImmutableArray<FieldInfo> Chain, ulong Bits, int Offset)>();
                Collect(type, 0, [], constant ? bits : null, fields);
                var slot = locals.Count;
                locals.Add(new(slot, -1, layout.GetValueStorageSize(type), type, true));
                var address = new IrValue(next++, layout.PointerSize == 4 ? IrType.Int32 : IrType.Int64);
                instructions.Add(new IrSlotAddress(block.Terminator.Address, slot, type, address));
                instructions.Add(new IrInitValue(block.Terminator.Address, address, type));
                foreach (var (chain, fieldBits, fieldOffset) in fields)
                {
                    var fieldType = chain[^1].FieldType;
                    var fieldValue = new IrValue(next++, GuardAndHelperRewriter.ValueLoadIrType(fieldType, layout.PointerSize));
                    if (constant)
                        instructions.Add(
                            !fieldType.IsValueType && !fieldType.IsPointer && !fieldType.IsByRef
                                ? new IrNullConstant(block.Terminator.Address, fieldType, fieldValue)
                                : new IrConstant(block.Terminator.Address, fieldValue, fieldBits)
                        );
                    else
                    {
                        var projected = value;
                        if (fieldOffset != 0)
                        {
                            var shift = new IrValue(next++, value.Type);
                            projected = new IrValue(next++, value.Type);
                            instructions.Add(new IrConstant(block.Terminator.Address, shift, (ulong)fieldOffset * 8));
                            instructions.Add(
                                new IrNumeric(block.Terminator.Address, IrNumericOperation.ShiftRightUnsigned, [value, shift], projected)
                            );
                        }
                        var integerType = layout.GetValueStorageSize(fieldType) == 8 ? IrType.Int64 : IrType.Int32;
                        if (projected.Type == IrType.Int64 && integerType == IrType.Int32)
                        {
                            var narrowed = new IrValue(next++, IrType.Int32);
                            instructions.Add(new IrNumeric(block.Terminator.Address, IrNumericOperation.Wrap, [projected], narrowed));
                            projected = narrowed;
                        }
                        if (fieldValue.Type is IrType.Float32 or IrType.Float64)
                            instructions.Add(new IrNumeric(block.Terminator.Address, IrNumericOperation.Reinterpret, [projected], fieldValue));
                        else
                            fieldValue = projected;
                    }
                    instructions.Add(new IrFieldStore(block.Terminator.Address, address, chain, fieldValue));
                }
                var result = new IrValue(next++, value.Type);
                instructions.Add(new IrSlotLoad(block.Terminator.Address, slot, type, result));
                return result;
            }
        }
        slots = locals.ToImmutable();
        return body with { Blocks = blocks.ToImmutable(), ValueCount = next };

        void FindTarget(IrValue result, ImmutableArray<IrValue> incoming)
        {
            if (types[result.Id].Kind != ManagedValueKind.Conflict || result.Type is not (IrType.Int32 or IrType.Int64))
                return;
            var values = incoming.Where(v => types[v.Id].Kind == ManagedValueKind.Value).Select(v => types[v.Id].Type).Distinct().ToArray();
            if (
                values is not [{ ContainsGenericParameters: false } type]
                || layout.GetValueStorageSize(type) != (result.Type == IrType.Int64 ? 8 : 4)
            )
                return;
            foreach (var input in incoming)
            {
                if (types[input.Id] is { Kind: ManagedValueKind.Value, Type: var valueType } && valueType == type)
                    continue;
                var constant = constants.TryGetValue(input.Id, out var bits);
                if (
                    !constant
                        && types[input.Id]
                            is not {
                                Kind: ManagedValueKind.Scalar,
                                Type.FullName: "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64"
                            }
                    || !Collect(type, 0, [], constant ? bits : null, [])
                )
                    return;
            }
            targets[result.Id] = type;
        }

        bool Collect(
            TypeInfo type,
            int offset,
            ImmutableArray<FieldInfo> prefix,
            ulong? bits,
            List<(ImmutableArray<FieldInfo> Chain, ulong Bits, int Offset)> fields
        )
        {
            if (
                prefix.Length > 8
                || type.ContainsGenericParameters
                || Il2CppRuntimeLayout.IsExplicitLayout(type)
                || type.HasInlineArray
                || type.GetCustomAttributes("System.Runtime.CompilerServices.UnsafeValueTypeAttribute").Length != 0
            )
                return false;
            var size = layout.GetValueStorageSize(type);
            if (size <= 0 || offset > 8 - size)
                return false;
            var covered = new bool[size];
            foreach (var field in type.DeclaredFields.Where(static f => !f.IsStatic))
            {
                if (!layout.TryGetInstanceFieldChainOffset(type, [field], out var relative) || relative < 0 || relative > size)
                    return false;
                var width = layout.GetValueStorageSize(field.FieldType);
                if (width <= 0 || relative > size - width)
                    return false;
                for (var b = (int)relative; b < relative + width; b++)
                {
                    if (covered[b])
                        return false;
                    covered[b] = true;
                }
                var chain = prefix.Add(field);
                var start = offset + (int)relative;
                if (Il2CppRuntimeLayout.IsStructAggregate(field.FieldType))
                {
                    if (!Collect(field.FieldType, start, chain, bits, fields))
                        return false;
                    continue;
                }
                var fieldBits = bits.GetValueOrDefault() >> (start * 8);
                if (width < 8)
                    fieldBits &= (1UL << (width * 8)) - 1;
                if (
                    (!field.FieldType.IsValueType || field.FieldType.FullName is "System.IntPtr" or "System.UIntPtr")
                        && (bits is null || fieldBits != 0)
                    || field.FieldType.FullName == "System.Boolean" && (bits is null || fieldBits > 1)
                )
                    return false;
                fields.Add((chain, fieldBits, start));
            }
            for (var b = 0; b < size; b++)
                if (!covered[b] && (bits is null || ((bits.Value >> ((offset + b) * 8)) & 0xFF) != 0 || !layout.IsPureStructPaddingRange(type, b, 1)))
                    return false;
            return fields.Count != 0;
        }
    }
}
