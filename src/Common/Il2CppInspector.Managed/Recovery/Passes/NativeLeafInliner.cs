using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static class NativeLeafInliner
{
    public static IrMethodBody Rewrite(
        IrMethodBody body,
        IManagedFrontend frontend,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types
    )
    {
        var count = body.Blocks.Sum(static b => b.Instructions.Length);
        if (count > 4096)
            return body;
        var nextValue = body.ValueCount;
        var replacements = new Dictionary<int, IrValue>();
        var blocks = ImmutableArray.CreateBuilder<IrBlock>();
        var changed = false;
        foreach (var block in body.Blocks)
        {
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                if (
                    instruction is not IrDirectCall call
                    || count > 4096
                    || ManagedTypePropagation.TryResolveDirectCallee(call, frontend, types.AsSpan()) is not null
                    || frontend.TryIdentifyHelper(call.Target, layout.HelperHints, out _)
                    || !frontend.TryGetNativeBody(call.Target, out var native)
                    || native.Blocks is not [{ Terminator: IrReturn returned } leaf]
                    || leaf.Instructions.Length > 16
                    || !native.Signature.Parameters.SequenceEqual(call.Signature.Parameters)
                    || !native.Signature.Results.SequenceEqual(call.Signature.Results)
                    || leaf.Instructions.Any(static i => i is not (IrConstant or IrNumeric or IrSelect or IrLoad or IrStore))
                )
                {
                    instructions.Add(instruction);
                    continue;
                }

                // ICF can fold unrelated methods into the same machine body. Inline
                // the verified native operations instead of inventing a method token.
                var values = new Dictionary<int, IrValue>();
                for (var i = 0; i < leaf.Parameters.Length; i++)
                    values.Add(leaf.Parameters[i].Id, Map(call.Arguments[i]));
                foreach (var nativeInstruction in leaf.Instructions)
                {
                    foreach (var result in IrSemantics.GetResults(nativeInstruction))
                        values.Add(result.Id, new(nextValue++, result.Type));
                    instructions.Add(IrSemantics.RewriteResults(IrSemantics.RewriteOperands(nativeInstruction, MapNative), MapNative));
                }
                for (var i = 0; i < returned.Values.Length; i++)
                    replacements.Add(call.Results[i].Id, MapNative(returned.Values[i]));
                count += leaf.Instructions.Length - 1;
                changed = true;

                IrValue MapNative(IrValue value) => values[value.Id];
            }
            blocks.Add(block with { Instructions = instructions.ToImmutable() });
        }
        if (!changed)
            return body;
        return body with
        {
            ValueCount = nextValue,
            Blocks =
            [
                .. blocks.Select(b =>
                    b with
                    {
                        Instructions = [.. b.Instructions.Select(i => IrSemantics.RewriteOperands(i, Map))],
                        Terminator = IrSemantics.RewriteTerminator(b.Terminator, Map),
                    }
                ),
            ],
        };

        IrValue Map(IrValue value)
        {
            while (replacements.TryGetValue(value.Id, out var replacement))
                value = replacement;
            return value;
        }
    }
}
