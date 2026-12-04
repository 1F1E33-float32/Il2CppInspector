using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class GuardAndHelperRewriter
{
    internal static IrMethodBody RecoverNullAccesses(IrMethodBody body, ImmutableArray<ManagedValueType> types, Il2CppRuntimeLayout layout)
    {
        var definitions = new DefUseIndex(body);
        var instructions = BuildInstructionMap(body);
        var constants = ManagedTypePropagation.BuildConstantMap(body);
        ControlFlowGraph cfg = null;
        DominatorTree dominators = null;
        foreach (var block in body.Blocks)
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                var instruction = block.Instructions[index];
                var memory = instruction switch
                {
                    IrLoad load => (load.Pointer, load.Access),
                    IrStore store => (store.Pointer, store.Access),
                    _ => default,
                };
                if (memory.Item2 is not { MemoryIndex: 0 } access)
                    continue;
                var address = AddressAnalysis.DecomposeMemoryAccess(access, memory.Item1, definitions);
                if (!address.IsConstant || address.Offset < 0 || layout.IsMappedDataAddress((ulong)address.Offset, access.Width))
                    continue;
                cfg ??= new(body);
                dominators ??= DominatorTree.Compute(cfg);
                for (var ancestor = dominators.GetImmediateDominator(block.Id); ancestor is { } id; ancestor = dominators.GetImmediateDominator(id))
                {
                    if (cfg.GetBlock(id).Terminator is not IrConditionalBranch branch)
                        continue;
                    var (receiver, nullOnTrue) = MatchZeroComparison(branch.Condition, instructions, constants);
                    var edge = nullOnTrue ? branch.WhenTrue : branch.WhenFalse;
                    if (
                        GetType(types, receiver) is not { Kind: ManagedValueKind.ObjectReference, Type: { } type }
                        || cfg.GetIncomingEdges(edge.Target) is not [{ SourceBlockId: var predecessor }]
                        || predecessor != id
                        || !dominators.Dominates(edge.Target, block.Id)
                    )
                        continue;
                    var knownAccess =
                        instruction is IrLoad
                            && (
                                address.Offset == 0 && access.Width == layout.PointerSize
                                || type.IsArray && address.Offset == layout.ArrayMaxLengthOffset && access.Width is 4 or 8
                            )
                        || layout.TryResolveInstanceFieldChain(type, false, address.Offset, access.Width, null, out _);
                    if (!knownAccess)
                        continue;
                    // A null branch lets native optimization fold receiver + field
                    // offset into an unmapped constant. Restore the managed fault at
                    // that access, after earlier effects and before later operations.
                    return RecoveryFinalizer.SimplifyGraph(
                        body with
                        {
                            Blocks = body.Blocks.Replace(
                                block,
                                block with
                                {
                                    Instructions = block.Instructions[..index],
                                    Terminator = new IrThrowRuntimeException(instruction.Address, RuntimeExceptionKind.NullReference),
                                }
                            ),
                        }
                    );
                }
            }
        return body;
    }
}
