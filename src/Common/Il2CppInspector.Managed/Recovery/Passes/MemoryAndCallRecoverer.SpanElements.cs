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
    internal static IrMethodBody RecoverSpanElementAccesses(
        IrMethodBody body,
        ImmutableArray<ManagedValueType> types,
        Il2CppRuntimeLayout layout,
        MethodBase method
    )
    {
        var uses = new DefUseIndex(body);
        foreach (var block in body.Blocks)
        foreach (var load in block.Instructions.OfType<IrFieldLoad>())
        {
            if (
                load.FieldChain is not [var pointerField, var valueField]
                || pointerField.Name != "_pointer"
                || valueField.Name != "_value"
                || valueField.FieldType.FullName != "System.IntPtr"
                || pointerField.DeclaringType is not { IsGenericType: true } span
                || span.Assembly != layout.SystemObjectType.Assembly
                || span.GetGenericTypeDefinition().FullName is not ("System.Span`1" or "System.ReadOnlySpan`1")
                || pointerField.FieldType is not { IsGenericType: true } reference
                || reference.Assembly != span.Assembly
                || reference.GetGenericTypeDefinition().FullName != "System.ByReference`1"
                || valueField.DeclaringType != reference
                || GetType(types, load.Instance)
                    is not { Kind: ManagedValueKind.Value or ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress, Type: var receiver }
                || receiver != span
            )
                continue;
            var element = span.GetGenericArguments()[0];
            var stride = layout.GetArrayElementStride(element);
            if (
                stride <= 0
                || reference.GetGenericArguments()[0] != element
                || !layout.TryResolveInstanceFieldChain(span, true, 0, layout.PointerSize, null, out var pointerChain)
                || !pointerChain.SequenceEqual(load.FieldChain)
                || span.Assembly.GetType("System.Runtime.InteropServices.MemoryMarshal") is not { } marshal
            )
                continue;
            var accessor = FindMemoryMarshalGetReference(marshal, span, element, method);
            if (accessor is null)
                continue;
            var matched = new Dictionary<IrInstruction, AddressExpression>(ReferenceEqualityComparer.Instance);
            foreach (var instruction in body.Blocks.SelectMany(static b => b.Instructions))
            {
                var access = instruction switch
                {
                    IrLoad read => (read.Pointer, read.Access),
                    IrStore write => (write.Pointer, write.Access),
                    IrIndirectLoad read => (read.AddressOperand, new IrMemoryAccess(0, 0, 0, layout.GetValueStorageSize(read.ValueType), false)),
                    IrIndirectStore write => (write.AddressOperand, new IrMemoryAccess(0, 0, 0, layout.GetValueStorageSize(write.ValueType), false)),
                    _ => default,
                };
                if (access.Item2 is not { MemoryIndex: 0 } memory || memory.Width != stride)
                    continue;
                if (stride < 4 && instruction is IrLoad or IrIndirectLoad)
                {
                    var loadedType = instruction is IrIndirectLoad indirectLoad ? indirectLoad.ValueType : null;
                    var signed = loadedType is null ? memory.SignExtend : loadedType.FullName is "System.SByte" or "System.Int16";
                    var scalar = element.IsEnum ? element.GetEnumUnderlyingType() : element;
                    if (element.IsGenericParameter || signed != (scalar.FullName is "System.SByte" or "System.Int16"))
                        continue;
                }
                var address = AddressAnalysis.DecomposeMemoryAccess(
                    memory,
                    access.Item1,
                    uses,
                    isUnscaledIndex: (root, index) =>
                        root == load.Result && GetType(types, index).Kind is ManagedValueKind.Scalar or ManagedValueKind.ZeroConstant
                );
                if (address.Base != load.Result || address.Offset % stride != 0 || address.Index is not null && address.Scale % stride != 0)
                    continue;
                if (
                    instruction is IrStore stored && GetType(types, stored.Value).Type != element
                    || instruction is IrIndirectStore indirect && GetType(types, indirect.Value).Type != element
                )
                    continue;
                matched.Add(instruction, address);
            }
            if (matched.Count == 0)
                continue;
            var examined = new HashSet<int>();
            var removeNativePointer = !RemainsObserved(load.Result);
            var next = body.ValueCount;
            var first = new IrValue(next++, load.Result.Type);
            var blocks = ImmutableArray.CreateBuilder<IrBlock>();
            foreach (var sourceBlock in body.Blocks)
            {
                var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                foreach (var instruction in sourceBlock.Instructions)
                {
                    if (ReferenceEquals(instruction, load))
                    {
                        var snapshot = load.Instance;
                        if (GetType(types, snapshot).Kind != ManagedValueKind.Value)
                        {
                            snapshot = new(next++, IrType.Aggregate);
                            instructions.Add(new IrIndirectLoad(load.Address, load.Instance, span, snapshot));
                        }
                        instructions.Add(new IrManagedCall(load.Address, IrManagedCallKind.Static, accessor, null, [snapshot], first, false));
                        if (removeNativePointer)
                            continue;
                    }
                    if (!matched.TryGetValue(instruction, out var address))
                    {
                        instructions.Add(instruction);
                        continue;
                    }
                    IrValue index;
                    if (address.Index is { } variable)
                        index = AdjustArrayIndex(
                            instruction.Address,
                            variable,
                            address.Scale / stride,
                            address.Offset / stride,
                            ref next,
                            instructions
                        );
                    else
                    {
                        index = new(next++, load.Result.Type);
                        instructions.Add(new IrConstant(instruction.Address, index, unchecked((ulong)(address.Offset / stride))));
                    }
                    var target = new IrValue(next++, load.Result.Type);
                    // Scale by sizeof(T) in the CLR, not by the width of the native
                    // instantiation. The accessor keeps the source span's byref alive.
                    instructions.Add(new IrPointerOffset(instruction.Address, first, index, element, false, false, target));
                    instructions.Add(
                        instruction switch
                        {
                            IrLoad read => new IrIndirectLoad(read.Address, target, element, read.Result),
                            IrStore write => new IrIndirectStore(write.Address, target, element, write.Value),
                            IrIndirectLoad read => read with { AddressOperand = target, ValueType = element },
                            _ => ((IrIndirectStore)instruction) with { AddressOperand = target, ValueType = element },
                        }
                    );
                }
                blocks.Add(sourceBlock with { Instructions = instructions.ToImmutable() });
            }
            return RecoveryFinalizer.SimplifyGraph(body with { Blocks = blocks.ToImmutable(), ValueCount = next });

            bool RemainsObserved(IrValue value)
            {
                if (!examined.Add(value.Id))
                    return false;
                foreach (var use in uses.GetUses(value))
                {
                    if (use.Kind != ValueUseKind.InstructionOperand)
                        return true;
                    var consumer = FindInstruction(body, use.BlockId, use.InstructionIndex);
                    if (use.OperandIndex == 0 && matched.ContainsKey(consumer))
                        continue;
                    if (consumer is IrNumeric numeric && IrSemantics.IsRemovableWhenUnused(numeric) && !RemainsObserved(numeric.Result))
                        continue;
                    return true;
                }
                return false;
            }
        }
        return body;
    }

    private static MethodInfo FindMemoryMarshalGetReference(TypeInfo marshal, TypeInfo span, TypeInfo element, MethodBase currentMethod) =>
        marshal
            .DeclaredMethods.Where(m =>
                m.Name == "GetReference"
                && m.IsStatic
                && m.IsPublic
                && m.IsGenericMethodDefinition
                && m.GetGenericArguments().Length == 1
                && m.RootDefinition != currentMethod.RootDefinition
            )
            .Select(m => (MethodInfo)m.MakeGenericMethod(element))
            .FirstOrDefault(m =>
                m.ReturnType.IsByRef
                && m.ReturnType.ElementType == element
                && m.DeclaredParameters is [var parameter]
                && parameter.ParameterType == span
            );
}
