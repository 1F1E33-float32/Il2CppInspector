using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Il2CppInspector.Reflection;

namespace Il2CppInspector.Outputs;

/// <summary>Resolves Common reflection types and members into dnlib metadata references imported into a destination module.</summary>
public interface IAssemblyModuleResolver
{
    /// <summary>The destination dnlib module receiving emitted method bodies.</summary>
    ModuleDef Module { get; }

    /// <summary>Imports <paramref name="type"/> as a <see cref="TypeSig"/> in <see cref="Module"/>.</summary>
    TypeSig ResolveTypeSig(TypeInfo type);

    /// <summary>Resolves an <see cref="ITypeDefOrRef"/> metadata token back to its <see cref="TypeSig"/> in <see cref="Module"/>.</summary>
    TypeSig ResolveTypeSig(ITypeDefOrRef typeToken);

    /// <summary>Imports <paramref name="type"/> as an <see cref="ITypeDefOrRef"/> in <see cref="Module"/>.</summary>
    ITypeDefOrRef ResolveType(TypeInfo type);

    /// <summary>Imports <paramref name="field"/> as a same-module <see cref="FieldDef"/> or cross-module/generic <see cref="MemberRef"/>.</summary>
    IField ResolveField(FieldInfo field);

    /// <summary>Imports <paramref name="method"/> as a <see cref="MethodDef"/>, <see cref="MemberRef"/> or <see cref="MethodSpec"/>.</summary>
    IMethod ResolveMethod(MethodBase method);

    /// <summary>Returns the underlying primitive <see cref="TypeSig"/> when <paramref name="type"/> resolves to an enum; otherwise <see langword="null"/>.</summary>
    TypeSig TryGetEnumUnderlyingTypeSig(ITypeDefOrRef type);

    /// <summary>Returns a cached CIL body that throws an unsupported-method exception with <paramref name="reason"/>.</summary>
    CilBody CreateUnsupportedBody(string reason);
}

/// <summary>Supplies recovered CIL method bodies during assembly export without introducing a reference from Common to Managed.</summary>
public interface IMethodBodyProvider : IDisposable
{
    /// <summary>Maximum number of concurrent worker threads used to recover method bodies within a module.</summary>
    int MaxDegreeOfParallelism { get; }

    /// <summary>Returns a validated CIL body for <paramref name="method"/>, or <see langword="null"/> to retain the default stub body.</summary>
    CilBody TryCreateBody(MethodBase method, MethodDef destinationMethod, IAssemblyModuleResolver resolver);
}

/// <summary>Factory contract supplied by CLI/GUI hosts when managed method-body recovery is requested.</summary>
public interface IMethodBodyRecoveryHost
{
    /// <summary>Verifies that <paramref name="image"/> is supported by an available recovery frontend before modeling begins.</summary>
    void ValidateSupported(IFileFormatStream image);

    /// <summary>Creates a run-scoped method-body provider bound to <paramref name="model"/>.</summary>
    IMethodBodyProvider CreateProvider(TypeModel model, CancellationToken cancellationToken);
}
