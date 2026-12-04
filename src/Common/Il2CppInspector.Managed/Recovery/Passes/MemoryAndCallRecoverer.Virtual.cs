using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    private static bool TryRecoverGenericVirtualDispatch(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        Dictionary<int, IrInstruction> defs,
        DefUseIndex uses,
        Dictionary<int, ulong> constants,
        ref int nextId,
        out IrMethodBody rewritten
    )
    {
        rewritten = body;
        var table = layout.InterfaceDispatchLayout;
        if (table.VTable < 0 || layout.MethodSlotOffset < 0 || layout.MethodVirtualCodeOffset < 0)
            return false;
        foreach (var block in body.Blocks)
        {
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                if (
                    block.Instructions[index] is not IrIndirectCall { TableIndex: 0 } call
                    || call.Arguments.IsEmpty
                    || defs.GetValueOrDefault(call.Slot.Id) is not IrLoad code
                    || code.Access.Offset != layout.MethodVirtualCodeOffset
                    || code.Pointer != call.Arguments[^1]
                    || defs.GetValueOrDefault(code.Pointer.Id)
                        is not IrDirectCall { Arguments: [var implementation, var spec], Results: [var resolved] } resolver
                    || resolved != code.Pointer
                    || GetType(types, spec)
                        is not {
                            Kind: ManagedValueKind.MethodPointer,
                            Method: { IsVirtual: true, IsStatic: false, IsConstructedGenericMethod: true, DeclaringType.IsInterface: false } method
                        }
                    || defs.GetValueOrDefault(implementation.Id) is not IrLoad entry
                    || code.Access.MemoryIndex != 0
                    || entry.Access.MemoryIndex != 0
                    || code.Access.Width != layout.PointerSize
                    || entry.Access.Width != layout.PointerSize
                )
                    continue;
                var address = AddressAnalysis.DecomposeMemoryAccess(entry.Access, entry.Pointer, uses);
                if (
                    address.Offset != table.VTable + layout.PointerSize
                    || address.Scale != table.VTableEntry
                    || address.Base is not { } klass
                    || defs.GetValueOrDefault(klass.Id) is not IrLoad { Access: { MemoryIndex: 0, Offset: 0 } } header
                    || header.Access.Width != layout.PointerSize
                    || address.Index is not { } slot
                    || defs.GetValueOrDefault(slot.Id) is not IrLoad { Access: { MemoryIndex: 0, Width: 2, SignExtend: false } } slotLoad
                    || slotLoad.Access.Offset != layout.MethodSlotOffset
                    || slotLoad.Pointer != spec
                    || !frontend.TryDescribeCallSignature(method, out var signature)
                    || call.Arguments.Length != signature.Parameters.Length
                    || call.Arguments[signature.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0] != header.Pointer
                    || GetType(types, header.Pointer) is not { Kind: ManagedValueKind.ObjectReference, Type: var receiverType }
                    || !ManagedValueType.IsAssignableToClassOrInterface(receiverType, method.DeclaringType)
                    || method.Definition.Slot == ushort.MaxValue
                    || !frontend.TryIdentifyHelper(resolver.Target, layout.HelperHints, out var helper)
                    || helper.Kind != RuntimeHelperKind.ResolveGenericVirtualMethod
                )
                    continue;
                // Remove only a private lookup for this invocation. Delay its null
                // check to callvirt only across the address math and the metadata read.
                var removed = new HashSet<IrInstruction>(ReferenceEqualityComparer.Instance) { header, slotLoad, entry, resolver, code };
                CollectAddress(entry.Pointer);
                if (
                    call.Arguments[..^1].Any(arg => defs.TryGetValue(arg.Id, out var producer) && removed.Contains(producer))
                    || removed.Any(i =>
                        IrSemantics
                            .GetResults(i)
                            .Any(v =>
                                uses.GetDefinition(v).BlockId != block.Id
                                || uses.GetUses(v)
                                    .Any(u =>
                                        u.BlockId != block.Id
                                        || u.Kind != ValueUseKind.InstructionOperand
                                        || u.InstructionIndex != index && !removed.Contains(block.Instructions[u.InstructionIndex])
                                    )
                            )
                    )
                )
                    continue;
                var start = uses.GetDefinition(klass).InstructionIndex;
                if (
                    block
                        .Instructions[start..index]
                        .Any(i =>
                            !removed.Contains(i)
                            && i is not IrConstant
                            && !(
                                i is IrLoad metadata
                                && metadata.Result == spec
                                && constants.TryGetValue(metadata.Pointer.Id, out var pointer)
                                && layout.TryGetMetadataUsage(pointer + metadata.Access.Offset, out var usage)
                                && usage.Method == method
                            )
                            && (IrSemantics.MayTrap(i) || IrSemantics.HasSideEffects(i))
                        )
                )
                    continue;
                var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
                instructions.AddRange(block.Instructions[..index].Where(i => !removed.Contains(i)));
                if (
                    !TryEmitManagedCall(
                        call.Address,
                        IrManagedCallKind.Virtual,
                        method,
                        null,
                        call.Arguments,
                        call.Results,
                        call.IsTailCall,
                        defs,
                        constants,
                        uses,
                        frontend,
                        layout,
                        types,
                        ref nextId,
                        instructions
                    )
                )
                    continue;
                instructions.AddRange(block.Instructions[(index + 1)..]);
                rewritten = body with
                {
                    Blocks = body.Blocks.Replace(block, block with { Instructions = instructions.ToImmutable() }),
                    ValueCount = nextId,
                };
                return true;

                void CollectAddress(IrValue v)
                {
                    if (v == klass || v == slot || defs.GetValueOrDefault(v.Id) is not IrNumeric numeric || !removed.Add(numeric))
                        return;
                    foreach (var operand in numeric.Inputs)
                        CollectAddress(operand);
                }
            }
        }
        return false;
    }
}
