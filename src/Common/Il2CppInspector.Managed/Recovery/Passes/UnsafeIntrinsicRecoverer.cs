using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Managed.Recovery.Passes;

internal static class UnsafeIntrinsicRecoverer
{
    public static IrMethodBody Rewrite(IrMethodBody body, MethodBase method, AbiMethodSignature signature, Il2CppRuntimeLayout layout)
    {
        // Unsafe's element and byte offset contracts can compile to identical code for
        // T=byte. Metadata supplies the unit; the native expression must still match
        // that contract for the selected instantiation before lifting it to sizeof(T).
        if (
            method.DeclaringType.FullName != "System.Runtime.CompilerServices.Unsafe"
            || !method.IsStatic
            || method.GetGenericArguments() is not [var elementType]
            || !elementType.IsGenericParameter
            || method.Name is not ("Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset")
            || method is not MethodInfo info
            || method.DeclaredParameters is not [var source, var offset]
            || !Il2CppRuntimeLayout.TypesMatch(source.ParameterType, info.ReturnType)
            || !(
                source.ParameterType.IsByRef && Il2CppRuntimeLayout.TypesMatch(source.ParameterType.ElementType, elementType)
                || source.ParameterType is { IsPointer: true, ElementType.FullName: "System.Void" }
            )
            || offset.ParameterType.FullName is not ("System.Int32" or "System.IntPtr" or "System.UIntPtr" or "System.UInt64")
            || body.Blocks is not [{ Terminator: IrReturn { Values: [var returned] } } block]
            || block.Instructions.Any(static i => i is not (IrConstant or IrNumeric) || !IrSemantics.IsPureExpression(i))
        )
            return body;

        var parameters = signature
            .Parameters.Select(static (binding, index) => (binding, index))
            .Where(static p => p.binding.Role == AbiParameterRole.Parameter)
            .ToArray();
        if (parameters.Length != 2 || parameters[0].binding.ParameterIndex != 0 || parameters[1].binding.ParameterIndex != 1)
            return body;
        var pointer = block.Parameters[parameters[0].index];
        var index = block.Parameters[parameters[1].index];
        var inBytes = method.Name.EndsWith("ByteOffset", StringComparison.Ordinal);
        var subtract = method.Name.StartsWith("Subtract", StringComparison.Ordinal);
        var stride = inBytes ? 1 : layout.GetArrayElementStride(elementType);
        var defs = new DefUseIndex(body);
        if (
            stride <= 0
            || defs.GetDefinition(returned).Instruction is not IrNumeric { Inputs: [var left, var right] } sum
            || sum.Operation != (subtract ? IrNumericOperation.Subtract : IrNumericOperation.Add)
        )
            return body;
        if (!subtract && right == pointer)
            (left, right) = (right, left);
        if (left != pointer || !MatchesOffset(right, stride, 0))
            return body;

        return body with
        {
            Blocks =
            [
                block with
                {
                    Instructions =
                    [
                        new IrPointerOffset(sum.Address, pointer, index, elementType, inBytes, subtract, returned, source.ParameterType.IsPointer),
                    ],
                },
            ],
        };

        bool MatchesOffset(IrValue value, long scale, int depth)
        {
            if (value == index)
                return scale == 1;
            if (depth > 4 || defs.GetDefinition(value).Instruction is not IrNumeric numeric)
                return false;
            if (
                numeric.Operation == IrNumericOperation.Wrap
                && numeric.Inputs is [var wide]
                && value.Type == IrType.Int32
                && wide.Type == IrType.Int64
            )
                return MatchesOffset(wide, scale, depth + 1);
            if (numeric.Inputs is not [var a, var b])
                return false;
            if (numeric.Operation == IrNumericOperation.Multiply && defs.GetDefinition(a).Instruction is IrConstant)
                (a, b) = (b, a);
            if (defs.GetDefinition(b).Instruction is not IrConstant constant)
                return false;
            var factor = numeric.Operation switch
            {
                IrNumericOperation.Multiply => IrSemantics.SignExtendToInt64(constant.Bits, b.Type),
                IrNumericOperation.ShiftLeft when constant.Bits < 31 => 1L << (int)constant.Bits,
                _ => 0,
            };
            return factor > 0 && scale % factor == 0 && MatchesOffset(a, scale / factor, depth + 1);
        }
    }
}
