using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Managed.Frontends.Wasm;

public sealed partial class WasmFrontend
{
    private bool IsProfileExceptionPath(
        IrMethodBody body,
        DefUseIndex definitions,
        IrDirectCall factory,
        IrDirectCall raise,
        RuntimeHelperLayoutHints hints
    )
    {
        // il2cpp_codegen_raise_profile_exception formats Method::GetFullName(method)
        // into a libc++ string and passes its c_str() to GetNotSupportedException.
        var entry = body.Blocks[0];
        if (
            entry.Parameters is not [var method]
            || factory.Arguments is not [var text]
            || !factory.Target.CodeAddress.HasValue
            || raise.Arguments is not [_, var context]
            || definitions.GetDefinition(context).Instruction is not IrConstant { Bits: 0 }
            || entry.Instructions.OfType<IrDirectCall>().ToArray() is not [var format, var rawFactory]
            || rawFactory.Address != factory.Address
            || !format.Target.CodeAddress.HasValue
            || !format.Target.ManagedMethods.IsEmpty
            || format.Arguments is not [var buffer, var input]
            || input != method
            || !format.Results.IsEmpty
            || definitions.GetDefinition(text).Instruction is not IrSelect { Condition: var sign, WhenTrue: var heap, WhenFalse: var inline }
            || inline != buffer
            || definitions.GetDefinition(heap).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 4 } } data
            || definitions.GetDefinition(sign).Instruction is not IrNumeric { Operation: IrNumericOperation.LessSigned, Inputs: [var tag, var zero] }
            || definitions.GetDefinition(zero).Instruction is not IrConstant { Bits: 0 }
            || definitions.GetDefinition(tag).Instruction is not IrLoad { Access: { MemoryIndex: 0, Width: 1, SignExtend: true } } discriminator
        )
            return false;
        var storage = AddressAnalysis.DecomposePointer(buffer, definitions);
        if (
            storage.Base is not { } frame
            || storage.Index is not null
            || definitions.GetDefinition(frame).Instruction is not IrGlobalRead stack
            || stack.Index != StackPointerGlobalIndex
            || AddressAnalysis.DecomposeMemoryAccess(data.Access, data.Pointer, definitions) != storage
            || AddressAnalysis.DecomposeMemoryAccess(discriminator.Access, discriminator.Pointer, definitions)
                != (storage with { Offset = storage.Offset + 11 })
        )
            return false;

        var wrapper = TryGetCachedHelperBody((uint)factory.Target.Identity);
        if (
            wrapper?.Blocks
                is not [
                    {
                        Parameters: [var message],
                        Instructions: [IrConstant, IrLoad image, IrConstant ns, IrConstant name, IrDirectCall construct],
                        Terminator: IrReturn returned
                    },
                ]
            || construct.Arguments is not [var imgArg, var nsArg, var nameArg, var msgArg]
            || imgArg != image.Result
            || nsArg != ns.Result
            || nameArg != name.Result
            || msgArg != message
            || !returned.Values.SequenceEqual(construct.Results)
            || image.Access is not { MemoryIndex: 0, Width: 4 }
            || AddressAnalysis.DecomposeMemoryAccess(image.Access, image.Pointer, new(wrapper)) is not { IsConstant: true, Offset: > 0 } imageAddress
            || !IsCorlibImageGlobal((ulong)imageAddress.Offset)
            || !TryReadRuntimeTypeName(ns.Bits, out var namespaceName)
            || namespaceName != "System"
            || !TryReadRuntimeTypeName(name.Bits, out var typeName)
            || typeName != "NotSupportedException"
            || !IsExceptionFromNameMsgTarget(construct.Target, hints)
        )
            return false;
        return IsMethodFullNameFormatter(format.Target, hints);
    }

    private bool IsMethodFullNameFormatter(IrFunctionTarget target, RuntimeHelperLayoutHints hints)
    {
        var body = TryGetCachedHelperBody((uint)target.Identity);
        if (body?.Blocks[0].Parameters is not [var output, var method] || !body.Signature.Results.IsEmpty)
            return false;
        var definitions = new DefUseIndex(body);
        var parts = body
            .Blocks.SelectMany(static b => b.Instructions)
            .OfType<IrDirectCall>()
            .Where(static c => c.Target.ImportModule == "env" && c.Target.ImportName.StartsWith("invoke_", StringComparison.Ordinal))
            .OrderBy(static c => c.Address)
            .Select(c => UnwrapHelperInvoke(c, definitions))
            .ToArray();
        // Method::GetFullName appends the full declaring type, "::", and
        // GetNameWithGenericTypes(method) in that order to the same output string.
        if (
            parts is not [var typeName, var appendType, var separator, var methodName, var appendMethod]
            || typeName.Arguments is not [var scratch, var byval, var format]
            || definitions.GetDefinition(format).Instruction is not IrConstant { Bits: 2 }
            || AddressAnalysis.DecomposePointer(byval, definitions) is not { Base: { } klass, Index: null } typeAddress
            || typeAddress.Offset != hints.ClassByvalArgOffset
            || definitions.GetDefinition(klass).Instruction is not IrLoad { Pointer: var input, Access: { MemoryIndex: 0, Width: 4 } } load
            || input != method
            || load.Access.Offset != hints.MethodKlassOffset
            || separator.Arguments is not [var owner, var literal]
            || owner != output
            || definitions.GetDefinition(literal).Instruction is not IrConstant delimiter
            || !TryReadUtf8CString(delimiter.Bits, out var token)
            || token != "::"
            || methodName.Arguments is not [var destination, var named]
            || destination != scratch
            || named != method
            || appendType.Arguments is not [var first, _, _]
            || first != output
            || appendMethod.Arguments is not [var last, _, _]
            || last != output
            || appendMethod.Target.Identity != appendType.Target.Identity
        )
            return false;
        return parts.All(static c => c.Target.CodeAddress.HasValue && c.Target.ManagedMethods.IsEmpty);
    }
}
