using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static partial class MemoryAndCallRecoverer
{
    private static bool TryRecoverStringLoad(
        IrLoad load,
        DefUseIndex definitions,
        Il2CppRuntimeLayout layout,
        ImmutableArray<ManagedValueType> types,
        ref int nextId,
        ImmutableArray<IrInstruction>.Builder instructions
    )
    {
        if (load.Access.MemoryIndex != 0)
            return false;
        var expression = AddressAnalysis.DecomposeMemoryAccess(
            load.Access,
            load.Pointer,
            definitions,
            isUnscaledIndex: (root, index) =>
                GetType(types, root) is { Kind: ManagedValueKind.ObjectReference, Type.FullName: "System.String" }
                && GetType(types, index).Kind == ManagedValueKind.Scalar
                && index.Type == root.Type
        );
        if (
            expression.Base is not { } text
            || GetType(types, text) is not { Kind: ManagedValueKind.ObjectReference, Type: { } stringType }
            || stringType != layout.SystemStringType
        )
            return false;
        var firstChar = stringType.DeclaredFields.FirstOrDefault(static f =>
            !f.IsStatic && f.Name is "_firstChar" or "m_firstChar" && f.FieldType.FullName == "System.Char"
        );
        if (
            firstChar is null
            || firstChar.Offset < 0
            || expression.Offset < firstChar.Offset
            || expression.Offset - firstChar.Offset > int.MaxValue
            || !layout.TryResolveInstanceFieldChain(stringType, false, firstChar.Offset, 2, firstChar.FieldType, out var chain)
            || !chain.SequenceEqual([firstChar])
        )
            return false;
        var name = (load.Access.Width, load.Result.Type, load.Access.SignExtend) switch
        {
            (1, IrType.Int32 or IrType.Int64, false) => "System.Byte",
            (1, IrType.Int32 or IrType.Int64, true) => "System.SByte",
            (2, IrType.Int32 or IrType.Int64, false) => "System.Char",
            (2, IrType.Int32 or IrType.Int64, true) => "System.Int16",
            (4, IrType.Int32 or IrType.Int64, false) => "System.UInt32",
            (4, IrType.Int32 or IrType.Int64, true) => "System.Int32",
            (4, IrType.Float32, _) => "System.Single",
            (8, IrType.Int64, _) => "System.Int64",
            (8, IrType.Float64, _) => "System.Double",
            _ => null,
        };
        if (name is null || !layout.TypeModel.TypesByFullName.TryGetValue(name, out var scalar))
            return false;
        // String stores its UTF-16 data inline after the first character field.
        // Keep a managed interior reference and the original read location; no
        // platform object-header offset or recursive get_Chars call enters CIL.
        var pointer = new IrValue(nextId++, text.Type);
        instructions.Add(new IrFieldAddress(load.Address, text, chain, pointer));
        var displacement = expression.Offset - firstChar.Offset;
        if (expression.Index is not null || displacement != 0)
        {
            IrValue offset;
            if (expression.Index is { } index)
                offset = AdjustArrayIndex(load.Address, index, expression.Scale, displacement, ref nextId, instructions);
            else
            {
                offset = new(nextId++, text.Type);
                instructions.Add(new IrConstant(load.Address, offset, (ulong)displacement));
            }
            var adjusted = new IrValue(nextId++, text.Type);
            instructions.Add(new IrPointerOffset(load.Address, pointer, offset, firstChar.FieldType, true, false, adjusted));
            pointer = adjusted;
        }
        var widened = load.Result.Type == IrType.Int64 && load.Access.Width < 8;
        var result = widened ? new IrValue(nextId++, IrType.Int32) : load.Result;
        instructions.Add(new IrIndirectLoad(load.Address, pointer, scalar, result));
        if (widened)
            instructions.Add(
                new IrNumeric(
                    load.Address,
                    load.Access.SignExtend ? IrNumericOperation.ExtendSigned : IrNumericOperation.ExtendUnsigned,
                    [result],
                    load.Result
                )
            );
        return true;
    }
}
