using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static class InternalCallRecoverer
{
    public static IrMethodBody Rewrite(IrMethodBody body, MethodBase currentMethod, IManagedFrontend frontend)
    {
        var cfg = new ControlFlowGraph(body);
        var defs = new DefUseIndex(body);
        var blocks = body.Blocks.ToArray();
        var nextId = body.ValueCount;
        var changed = false;
        foreach (var block in body.Blocks)
        {
            if (
                block.Terminator is not IrConditionalBranch { Condition: var tested, WhenTrue: var fast, WhenFalse: var slow }
                || defs.GetDefinition(tested).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } load
                || fast.Target == block.Id
                || slow.Target == block.Id
                || fast.Target == slow.Target
            )
                continue;
            var address = AddressAnalysis.DecomposeMemoryAccess(load.Access, load.Pointer, defs);
            if (
                !block.Instructions.Contains(load)
                || defs.GetUses(tested).Length != 2
                || !address.IsConstant
                || address.Offset <= 0
                || !frontend.TryResolveInternalCallCache((ulong)address.Offset, out var target, out var resolver, out var name)
                || target.ManagedMethods[0].RootDefinition == currentMethod.RootDefinition
                || !frontend.TryDescribeCallSignature(target.ManagedMethods[0], out var abi)
                || abi.Parameters.IsEmpty
                || abi.Parameters[^1].Role != AbiParameterRole.MethodInfo
                || cfg.GetPredecessorIds(slow.Target) is not [var predecessor]
                || predecessor != block.Id
            )
                continue;
            var initialization = cfg.GetBlock(slow.Target);
            var continuation = blocks[cfg.GetBlockIndex(fast.Target)];
            if (
                initialization.Terminator is not IrBranch { Edge: var initialized }
                || initialized.Target != fast.Target
                || fast.Arguments.Length != initialized.Arguments.Length
            )
                continue;
            var calls = initialization.Instructions.OfType<IrDirectCall>().ToArray();
            var stores = initialization.Instructions.OfType<IrStore>().ToArray();
            if (
                calls is not [{ Arguments: [var literal], Results: [var resolved] } call]
                || call.Target.Identity != resolver
                || defs.GetDefinition(literal).Instruction is not IrConstant { Bits: var bits }
                || bits != name
                || stores is not [var store]
                || store.Value != resolved
                || store.Access is not { MemoryIndex: 0, Width: 4 }
                || AddressAnalysis.DecomposeMemoryAccess(store.Access, store.Pointer, defs) != address
                || initialization.Instructions.Any(static i => i is not IrConstant and not IrDirectCall and not IrStore)
            )
                continue;
            var parameterIndex = fast.Arguments.IndexOf(tested);
            if (
                parameterIndex < 0
                || initialized.Arguments[parameterIndex] != resolved
                || fast.Arguments.Where((value, i) => i != parameterIndex && value != initialized.Arguments[i]).Any()
                || cfg.GetIncomingEdges(fast.Target).Length != 2
            )
                continue;
            var pointer = continuation.Parameters[parameterIndex];
            var uses = defs.GetUses(pointer);
            if (
                uses.Length != 1
                || uses[0].Kind != ValueUseKind.InstructionOperand
                || uses[0].BlockId != continuation.Id
                || continuation.Instructions[uses[0].InstructionIndex] is not IrIndirectCall { TableIndex: 0 } invoke
                || invoke.Slot != pointer
                || !invoke.Signature.Parameters.SequenceEqual(abi.Parameters[..^1].Select(static p => p.NativeType))
                || !invoke.Signature.Results.SequenceEqual(abi.NativeReturnType is { } returnType ? [returnType] : [])
            )
                continue;
            // The resolver/cache is an implementation detail of this exact metadata
            // method. Retain the original managed call boundary and ABI marshalling.
            var methodInfo = new IrValue(nextId++, abi.Parameters[^1].NativeType);
            var callIndex = uses[0].InstructionIndex;
            var replacement = new IrDirectCall(
                invoke.Address,
                target,
                invoke.Signature with
                {
                    Parameters = invoke.Signature.Parameters.Add(methodInfo.Type),
                },
                invoke.Arguments.Add(methodInfo),
                invoke.Results,
                invoke.IsTailCall
            );
            continuation = continuation with
            {
                Instructions = continuation
                    .Instructions.SetItem(callIndex, replacement)
                    .Insert(callIndex, new IrConstant(invoke.Address, methodInfo, 0)),
            };
            blocks[cfg.GetBlockIndex(block.Id)] = block with
            {
                Instructions = [.. block.Instructions.Where(i => !ReferenceEquals(i, load))],
                Terminator = new IrBranch(block.Terminator.Address, fast with { Arguments = fast.Arguments.RemoveAt(parameterIndex) }),
            };
            // Remove the now-unused cache block parameter and corresponding edge
            // argument together so no fabricated pointer enters SSA.
            blocks[cfg.GetBlockIndex(continuation.Id)] = continuation with
            {
                Parameters = continuation.Parameters.RemoveAt(parameterIndex),
            };
            changed = true;
            break;
        }
        if (!changed)
            return body;
        var rewritten = body with { Blocks = [.. blocks], ValueCount = nextId };
        // Unreachable initialization edges still have the old argument list; prune
        // them before constructing a verifier or simplifying block parameters.
        var reachable = new ControlFlowGraph(rewritten);
        return rewritten with { Blocks = [.. rewritten.Blocks.Where(b => reachable.IsReachable(b.Id))] };
    }
}
