using System.Collections.Immutable;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Reflection;
using TypeAttributes = System.Reflection.TypeAttributes;

namespace Il2CppInspector.Managed.Frontends.Wasm;

/// <summary>The source of a native local parameter in an IL2CPP method signature.</summary>
public enum WasmParameterRole
{
    ReturnBuffer,
    This,
    Parameter,
    MethodInfo,
}

/// <summary>A native parameter bound to a managed argument; ParameterIndex is -1 for hidden arguments.</summary>
public sealed record WasmParameterBinding(uint LocalIndex, WasmParameterRole Role, int ParameterIndex, TypeInfo ManagedType, bool PassedByAddress);

public sealed partial class WasmFrontend
{
    /// <summary>Maps IL2CPP wasm32 C ABI parameters, rejecting mismatched or ambiguous signatures instead of guessing.</summary>
    public ImmutableArray<WasmParameterBinding> BindParameters(MethodBase method)
    {
        CheckMethod(method);
        var subst = GenericSubstitutionScope.Current;
        TypeInfo Concrete(TypeInfo t) => subst is not null && t is { ContainsGenericParameters: true } ? subst.ToConcrete(t) : t;

        var signature = GetSignature(FunctionIndex(method));
        var returnType = method is MethodInfo info ? info.ReturnType : null;
        var concreteReturn = Concrete(returnType);
        var returnsVoid = concreteReturn is null || concreteReturn.FullName == "System.Void";
        var hasFsharedReturn = !returnsVoid && HasVariableSizedStorage(concreteReturn);
        var trailingReturnBuffer = hasFsharedReturn && signature.Results.IsEmpty;
        var leadingReturnBuffer = !returnsVoid && !hasFsharedReturn && UsesReturnBuffer(concreteReturn);
        var returnBuffer = leadingReturnBuffer || trailingReturnBuffer;
        if (
            (returnsVoid && !signature.Results.IsEmpty)
            || (returnBuffer && !signature.Results.IsEmpty)
            || (!returnsVoid && !returnBuffer && (signature.Results.Length != 1 || signature.Results[0] != NativeType(concreteReturn)))
        )
            throw Unsupported();
        var expected = method.DeclaredParameters.Count + (method.IsStatic ? 0 : 1) + 1 + (returnBuffer ? 1 : 0);
        if (signature.Parameters.Length != expected)
            throw Unsupported();
        var bindings = ImmutableArray.CreateBuilder<WasmParameterBinding>(expected);
        if (leadingReturnBuffer)
            Add(WasmParameterRole.ReturnBuffer, -1, returnType, true, IrType.Int32);
        if (!method.IsStatic)
        {
            var concreteDeclaring = Concrete(method.DeclaringType);
            Add(
                WasmParameterRole.This,
                -1,
                method.DeclaringType,
                concreteDeclaring.IsValueType || GenericSubstitutionScope.IsFullySharedGenericPlaceholder(concreteDeclaring),
                IrType.Int32
            );
        }
        foreach (var parameter in method.DeclaredParameters)
        {
            var concreteParam = Concrete(parameter.ParameterType);
            Add(WasmParameterRole.Parameter, parameter.Position, parameter.ParameterType, PassedByAddress(concreteParam), NativeType(concreteParam));
        }
        if (trailingReturnBuffer)
            Add(WasmParameterRole.ReturnBuffer, -1, returnType, true, IrType.Int32);
        Add(WasmParameterRole.MethodInfo, -1, null, true, IrType.Int32);
        return bindings.MoveToImmutable();

        void Add(WasmParameterRole role, int index, TypeInfo type, bool address, IrType native)
        {
            if (signature.Parameters[bindings.Count] != native)
                throw Unsupported();
            bindings.Add(new((uint)bindings.Count, role, index, type, address));
        }
        NotSupportedException Unsupported() => new($"WebAssembly method '{method.Name}' has an unsupported IL2CPP wasm32 ABI signature.");
    }

    // Decimal is a managed primitive in the reflection model but remains a C ABI aggregate.
    private static bool IsAggregate(TypeInfo type) =>
        type.IsValueType
        && !type.IsEnum
        && type.FullName
            is not (
                "System.Boolean"
                or "System.Char"
                or "System.SByte"
                or "System.Byte"
                or "System.Int16"
                or "System.UInt16"
                or "System.Int32"
                or "System.UInt32"
                or "System.Int64"
                or "System.UInt64"
                or "System.Single"
                or "System.Double"
                or "System.IntPtr"
                or "System.UIntPtr"
            );

    private static IrType NativeType(TypeInfo type)
    {
        if (type.IsGenericParameter)
            throw new NotSupportedException($"WebAssembly ABI parameter '{type.Name}' requires a concrete generic instantiation.");
        if (type.IsEnum)
            return NativeType(type.GetEnumUnderlyingType());
        if (type.IsByRef || type.IsPointer || !type.IsValueType)
            return IrType.Int32;
        if (IsAggregate(type))
            return ScalarElement(type) is { } element ? NativeType(element) : IrType.Int32;
        return type.FullName switch
        {
            "System.Int64" or "System.UInt64" => IrType.Int64,
            "System.Single" => IrType.Float32,
            "System.Double" => IrType.Float64,
            _ => IrType.Int32,
        };
    }

    private static bool UsesReturnBuffer(TypeInfo type) =>
        GenericSubstitutionScope.IsFullySharedGenericPlaceholder(type) || (IsAggregate(type) && ScalarElement(type) is null);

    private static bool HasVariableSizedStorage(TypeInfo type)
    {
        var visiting = new HashSet<TypeInfo>();
        return Visit(type);

        bool Visit(TypeInfo current)
        {
            if (GenericSubstitutionScope.IsFullySharedGenericPlaceholder(current) || current.IsGenericParameter)
                return true;
            if (current.HasElementType || !current.IsValueType || !current.IsGenericType)
                return false;
            if (!visiting.Add(current))
                throw new NotSupportedException($"WebAssembly ABI type '{current.FullName}' has recursive value storage.");
            // TypeRuntimeStorage.RuntimeFieldLayoutInner examines instance fields,
            // not generic arguments: references and pointers to a shared T still
            // have fixed storage, including inside another value-type field.
            var variable = current.DeclaredFields.Any(field => !field.IsStatic && Visit(field.FieldType));
            visiting.Remove(current);
            return variable;
        }
    }

    private static bool PassedByAddress(TypeInfo type) => type.IsByRef || UsesReturnBuffer(type);

    private static TypeInfo ScalarElement(TypeInfo type)
    {
        // wasm32 C ABI single-element aggregates use the scalar field's native value type,
        // except C++ unions (ExplicitLayout or size-padded structs) and multi-element inline arrays.
        var seen = new HashSet<TypeInfo>();
        var sized = new List<TypeInfo>();
        while (IsAggregate(type))
        {
            if (!seen.Add(type))
                return null;
            var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
            if (
                (definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.ExplicitLayout
                || (definition.HasInlineArray && definition.InlineArrayLength != 1)
            )
                return null;
            var fields = type.DeclaredFields.Where(static f => !f.IsStatic).Take(2).ToArray();
            if (fields.Length != 1)
                return null;
            var hasKnownLayout = !type.IsGenericType || type.GameLayoutGroup.HasValue;
            if (hasKnownLayout)
            {
                if (fields[0].Offset != 0)
                    return null;
                if (type.Sizes.InstanceSize > 8)
                    sized.Add(type);
            }
            type = fields[0].FieldType;
        }
        var expectedBytes = ScalarByteSize(type);
        return expectedBytes != 0 && sized.All(s => s.Sizes.InstanceSize - 8 == expectedBytes) ? type : null;
    }

    private static uint ScalarByteSize(TypeInfo type)
    {
        if (type.IsGenericParameter || GenericSubstitutionScope.IsFullySharedGenericPlaceholder(type))
            return 0;
        if (type.IsEnum)
            return ScalarByteSize(type.GetEnumUnderlyingType());
        if (type.IsByRef || type.IsPointer || !type.IsValueType)
            return 4;
        return type.FullName switch
        {
            "System.Boolean" or "System.SByte" or "System.Byte" => 1,
            "System.Char" or "System.Int16" or "System.UInt16" => 2,
            "System.Int64" or "System.UInt64" or "System.Double" => 8,
            _ => 4,
        };
    }
}
