using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class StackFrameSegregator
{
    private static void CollectCopyHints(
        IrMethodBody body,
        DefUseIndex defUse,
        Dictionary<IrInstruction, ImmutableArray<StackMemoryAccess>> memoryUses,
        ImmutableArray<ManagedValueType> types,
        int frameSize,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        List<TypedAccessHint> hints
    )
    {
        var blocks = body.Blocks.ToDictionary(static b => b.Id);
        var copies = new Dictionary<(int Offset, int Size, TypeInfo Type), List<(int Start, int End)>>();
        var previousCount = -1;
        while (previousCount != hints.Count)
        {
            previousCount = hints.Count;
            foreach (var block in body.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction is not IrLoad load || !memoryUses.TryGetValue(load, out var reads))
                        continue;
                    foreach (var use in defUse.GetUses(load.Result))
                    {
                        if (use.Kind != ValueUseKind.InstructionOperand)
                            continue;
                        var consumer = blocks[use.BlockId].Instructions[use.InstructionIndex];
                        TypeInfo expected = consumer switch
                        {
                            IrFieldStore field when field.Value == load.Result => field.FieldChain[^1].FieldType,
                            IrStaticFieldStore field when field.Value == load.Result => field.FieldChain[^1].FieldType,
                            IrIndirectStore indirect when indirect.Value == load.Result => indirect.ValueType,
                            _ => null,
                        };
                        if (
                            consumer is IrDirectCall call
                            && ManagedTypePropagation.TryResolveDirectCallee(call, frontend, types.AsSpan()) is { } callee
                            && frontend.TryDescribeCallSignature(callee, out var signature)
                            && use.OperandIndex < signature.Parameters.Length
                            && signature.Parameters[use.OperandIndex] is { Role: AbiParameterRole.Parameter, PassedByAddress: false } binding
                        )
                            expected = binding.ManagedType;
                        if (consumer is IrManagedCall managedCall)
                        {
                            var argumentIndex = use.OperandIndex - (managedCall.Receiver.HasValue ? 1 : 0);
                            if ((uint)argumentIndex < (uint)managedCall.Method.DeclaredParameters.Count)
                                expected = managedCall.Method.DeclaredParameters[argumentIndex].ParameterType;
                        }
                        if (consumer is IrStore store && store.Value == load.Result && store.Access.Width == load.Access.Width)
                        {
                            if (memoryUses.TryGetValue(store, out var writes))
                            {
                                foreach (var hint in hints)
                                    AddCopy(hint.Type, writes[0].Offset - hint.Offset, reads[0]);
                            }
                            var destination = AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defUse);
                            if (destination.Base is not { } receiver || destination.Index is not null)
                                continue;
                            var receiverType = GetType(types, receiver);
                            var isValueAddress = receiverType.Kind is ManagedValueKind.ByRef or ManagedValueKind.StackSlotAddress;
                            if (isValueAddress)
                                AddCopy(receiverType.Type, destination.Offset, reads[0]);
                            ImmutableArray<FieldInfo> fields = [];
                            var found =
                                receiverType.Kind == ManagedValueKind.StaticFieldsPointer
                                    ? layout.TryResolveStaticFieldChain(receiverType.Type, destination.Offset, store.Access.Width, null, out fields)
                                    : receiverType.Kind
                                        is ManagedValueKind.ObjectReference
                                            or ManagedValueKind.ByRef
                                            or ManagedValueKind.StackSlotAddress
                                        && layout.TryResolveInstanceFieldChain(
                                            receiverType.Type,
                                            isValueAddress,
                                            destination.Offset,
                                            store.Access.Width,
                                            null,
                                            out fields
                                        );
                            if (found)
                                expected = fields[^1].FieldType;
                        }
                        if (Il2CppRuntimeLayout.IsStructAggregate(expected) && layout.GetValueStorageSize(expected) == reads[0].Width)
                            AddCopy(expected, 0, reads[0]);
                    }
                }
            }
            foreach (var (copy, ranges) in copies)
            {
                var end = 0;
                foreach (var range in ranges.OrderBy(static r => r.Start))
                {
                    if (range.Start > end)
                        break;
                    end = Math.Max(end, range.End);
                }
                if (end == copy.Size && !hints.Any(h => h.Offset == copy.Offset && Il2CppRuntimeLayout.TypesMatch(h.Type, copy.Type)))
                    hints.Add(new(copy.Offset, copy.Size, copy.Type, false));
            }
        }

        // Only a complete, contiguous aggregate copy supplies a source type.
        // One scalar field copied from an unrelated temporary is insufficient.
        void AddCopy(TypeInfo type, long destinationOffset, StackMemoryAccess read)
        {
            if (!Il2CppRuntimeLayout.IsStructAggregate(type))
                return;
            var size = layout.GetValueStorageSize(type);
            var offset = read.Offset - destinationOffset;
            if (destinationOffset < 0 || destinationOffset + read.Width > size || offset < 0 || offset + size > frameSize)
                return;
            var key = ((int)offset, size, type);
            if (!copies.TryGetValue(key, out var ranges))
                copies.Add(key, ranges = []);
            var range = ((int)destinationOffset, (int)destinationOffset + read.Width);
            if (!ranges.Contains(range))
                ranges.Add(range);
        }
    }
}
