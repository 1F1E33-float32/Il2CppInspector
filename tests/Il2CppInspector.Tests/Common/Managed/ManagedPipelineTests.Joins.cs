using System.Collections.Immutable;
using System.Runtime.Loader;
using dnlib.DotNet.Emit;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;
using MethodAttributes = dnlib.DotNet.MethodAttributes;
using TypeAttributes = dnlib.DotNet.TypeAttributes;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private static void VerifyJoinJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(joinFixture: true);
        var module = new ModuleDefUser(
            "JoinKernels.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("JoinKernels", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "Joins", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var resolver = new RuntimeCorLibResolver(module);
        var model = fixture.Model;
        var int32 = model.TypesByFullName["System.Int32"];
        var int64 = model.TypesByFullName["System.Int64"];
        var pair = model.TypesByFullName["Demo.InnerPair"];
        var pointerWrapper = model.TypesByFullName["System.RuntimeTypeHandle"];
        var referenceWrapper = model.TypesByFullName["System.RuntimeFieldHandle"];
        foreach (var type in new[] { pair, pointerWrapper, referenceWrapper })
        {
            var definition = new TypeDefUser(type.Namespace, type.Name, module.Import(typeof(ValueType)))
            {
                Attributes = TypeAttributes.Public | TypeAttributes.SequentialLayout | TypeAttributes.Sealed,
            };
            foreach (var field in type.DeclaredFields)
                definition.Fields.Add(
                    new FieldDefUser(field.Name, new FieldSig(resolver.ResolveTypeSig(field.FieldType)), dnlib.DotNet.FieldAttributes.Public)
                );
            module.Types.Add(definition);
            resolver.Definitions.Add(type, definition);
        }
        foreach (var select in new[] { false, true })
        {
            Emit("Packed" + select, pair, int64, IrType.Int64, select, null);
            Emit("Constant" + select, pair, int64, IrType.Int64, select, 0x800000007FC01234);
            Emit("Pointer" + select, pointerWrapper, model.TypesByFullName["System.IntPtr"], IrType.Int32, select, null);
            Emit("Reference" + select, referenceWrapper, model.TypesByFullName["System.Object"], IrType.Int32, select, null);
        }
        foreach (var pointer in new[] { false, true })
        {
            var (body, types) = ManagedRecoveryTests.RecoverBooleanSelection(fixture, pointer, edgeJoin: true);
            var method = new MethodDefUser(
                "TruthJoin" + pointer,
                MethodSig.CreateStatic(
                    module.CorLibTypes.Int32,
                    module.CorLibTypes.Int32,
                    pointer ? module.CorLibTypes.IntPtr : module.CorLibTypes.Object,
                    module.CorLibTypes.Int32
                ),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var parameters = ImmutableArray.Create(
                new ManagedParameter(0, false, int32, body.Blocks[0].Parameters[0]),
                new ManagedParameter(
                    1,
                    false,
                    pointer ? model.TypesByFullName["System.Void"].MakePointerType() : model.TypesByFullName["System.Object"],
                    body.Blocks[0].Parameters[1]
                ),
                new ManagedParameter(2, false, int32, body.Blocks[0].Parameters[2])
            );
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
                new(fixture.Methods["Widget.StandaloneClassInit"], body, int32, parameters, [], types),
                method,
                resolver
            );
            Check(emitted.Status == EmissionStatus.Emitted, "A mixed pointer/integer CFG join used as a zero test emits validated CIL");
            method.Body = emitted.Body;
        }
        {
            var (body, types) = ManagedRecoveryTests.RecoverReferenceWrite(fixture);
            var obj = model.TypesByFullName["System.Object"];
            var method = new MethodDefUser(
                "ReferenceStore",
                MethodSig.CreateStatic(module.CorLibTypes.Object, new ByRefSig(module.CorLibTypes.Object), module.CorLibTypes.Object),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
                new(
                    fixture.Methods["Widget.StandaloneClassInit"],
                    body,
                    obj,
                    [new(0, false, obj.MakeByRefType(), body.Blocks[0].Parameters[0]), new(1, false, obj, body.Blocks[0].Parameters[1])],
                    [],
                    types
                ),
                method,
                resolver
            );
            Check(
                emitted.Status == EmissionStatus.Emitted
                    && emitted.Body.Instructions.Any(i => i.OpCode.Code == Code.Stind_Ref)
                    && !emitted.Body.Instructions.Any(i => i.OpCode.Code == Code.Stind_I4),
                FormatEmissionMessage("A complete native reference store emits a CLR reference write with its write barrier", emitted)
            );
            method.Body = emitted.Body;
        }
        foreach (
            var (type, bits) in new[]
            {
                (referenceWrapper, 0x1234UL),
                (pointerWrapper, 0x1234UL),
                (model.TypesByFullName["Demo.PaddedRecord"], 0x1122334455667788UL),
                (model.TypesByFullName["Demo.ExplicitRecord"], 0x1122334455667788UL),
            }
        )
        {
            var wide = fixture.Recovery.Layout.GetValueStorageSize(type) == 8;
            var (body, parameters) = MakeBody(type, wide ? int64 : int32, wide ? IrType.Int64 : IrType.Int32, true, bits);
            var types = Analyze(body, parameters);
            ImmutableArray<ManagedLocalSlot> slots = [];
            Check(
                ReferenceEquals(body, RecoveryFinalizer.NormalizePackedValueJoins(body, types, fixture.Recovery.Layout, ref slots)),
                "Packed value joins reject integer reference reconstruction, pointer constants, nonzero padding and explicit overlap"
            );
        }
        using var bytes = new MemoryStream();
        module.Write(bytes);
        var context = new AssemblyLoadContext("JoinKernels", isCollectible: true);
        try
        {
            bytes.Position = 0;
            var assembly = context.LoadFromStream(bytes);
            var kernels = assembly.GetType("Demo.Joins");
            object[] references = [new object(), new object()];
            var storedReference = kernels.GetMethod("ReferenceStore").Invoke(null, references);
            Check(
                ReferenceEquals(storedReference, references[1]) && ReferenceEquals(references[0], references[1]),
                "Native reference writes preserve object identity in both destination storage and later reads"
            );
            var pairType = assembly.GetType(pair.FullName);
            var pointerType = assembly.GetType(pointerWrapper.FullName);
            var referenceType = assembly.GetType(referenceWrapper.FullName);
            var suppliedPair = Activator.CreateInstance(pairType);
            pairType.GetField("X").SetValue(suppliedPair, -0f);
            pairType.GetField("Y").SetValue(suppliedPair, 123);
            var suppliedPointer = Activator.CreateInstance(pointerType);
            pointerType.GetField("value").SetValue(suppliedPointer, new IntPtr(0x100000001));
            var suppliedReference = Activator.CreateInstance(referenceType);
            var originalObject = new object();
            referenceType.GetField("value").SetValue(suppliedReference, originalObject);
            foreach (var pointer in new[] { false, true })
            {
                var correct = true;
                foreach (var flag in new[] { 0, 1 })
                foreach (var nonNull in new[] { false, true })
                foreach (var sentinel in new[] { 0, 1, -1, int.MinValue })
                {
                    object address = pointer
                        ? nonNull
                            ? new IntPtr(0x100000000)
                            : IntPtr.Zero
                        : nonNull
                            ? new object()
                            : null;
                    correct &=
                        (int)kernels.GetMethod("TruthJoin" + pointer).Invoke(null, [flag, address, sentinel])
                        == ((flag != 0 ? nonNull : sentinel != 0) ? 0 : 1);
                }
                Check(correct, "CFG truth joins preserve null tests, full-width pointer truth and negative integer sentinels");
            }
            foreach (var select in new[] { false, true })
            {
                var correct = true;
                foreach (var chooseValue in new[] { 0, 1 })
                foreach (var bits in new[] { 0UL, 0x800000007FC01234UL, 0xFFFFFFFF80000000UL, 0x123456787F800000UL })
                foreach (var constant in new[] { false, true })
                {
                    var returned = kernels
                        .GetMethod((constant ? "Constant" : "Packed") + select)
                        .Invoke(null, [chooseValue, suppliedPair, unchecked((long)bits)]);
                    var expected =
                        chooseValue != 0 ? 0x0000007B80000000UL
                        : constant ? 0x800000007FC01234UL
                        : bits;
                    correct &=
                        BitConverter.SingleToUInt32Bits((float)pairType.GetField("X").GetValue(returned)) == (uint)expected
                        && unchecked((uint)(int)pairType.GetField("Y").GetValue(returned)) == (uint)(expected >> 32);
                }
                Check(correct, "Packed joins preserve floating NaN payloads, signed zero and both integer words through select and CFG edges");
                foreach (var chooseValue in new[] { 0, 1 })
                {
                    var returned = kernels.GetMethod("Pointer" + select).Invoke(null, [chooseValue, suppliedPointer, new IntPtr(0x200000002)]);
                    Check(
                        (IntPtr)pointerType.GetField("value").GetValue(returned) == new IntPtr(chooseValue != 0 ? 0x100000001 : 0x200000002),
                        "A native scalar wrapper join retains the full host pointer width"
                    );
                    var alternative = new object();
                    var reference = kernels.GetMethod("Reference" + select).Invoke(null, [chooseValue, suppliedReference, alternative]);
                    Check(
                        ReferenceEquals(referenceType.GetField("value").GetValue(reference), chooseValue != 0 ? originalObject : alternative),
                        "A single-reference wrapper join preserves managed object identity"
                    );
                }
            }
        }
        finally
        {
            context.Unload();
        }

        void Emit(string name, TypeInfo valueType, TypeInfo rawType, IrType nativeType, bool select, ulong? constant)
        {
            var (body, parameters) = MakeBody(valueType, rawType, nativeType, select, constant);
            var types = Analyze(body, parameters);
            ImmutableArray<ManagedLocalSlot> slots = [];
            body = RecoveryFinalizer.NormalizePackedValueJoins(body, types, fixture.Recovery.Layout, ref slots);
            types = Analyze(body, parameters);
            IrVerifier.Verify(body, IrVerificationMode.Ssa);
            var method = new MethodDefUser(
                name,
                MethodSig.CreateStatic(
                    resolver.ResolveTypeSig(valueType),
                    module.CorLibTypes.Int32,
                    resolver.ResolveTypeSig(valueType),
                    resolver.ResolveTypeSig(rawType)
                ),
                MethodAttributes.Public | MethodAttributes.Static
            );
            owner.Methods.Add(method);
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(
                new(fixture.Methods["Widget.StandaloneClassInit"], body, valueType, parameters, slots, types),
                method,
                resolver
            );
            Check(emitted.Status == EmissionStatus.Emitted, $"Mixed native join '{name}' emits validated CIL");
            method.Body = emitted.Body;
        }

        ImmutableArray<ManagedValueType> Analyze(IrMethodBody body, ImmutableArray<ManagedParameter> parameters) =>
            ManagedTypePropagation.Analyze(
                body,
                fixture.Methods["Widget.StandaloneClassInit"],
                fixture.Frontend,
                fixture.Recovery.Layout,
                managedParameters: parameters
            );

        (IrMethodBody Body, ImmutableArray<ManagedParameter> Parameters) MakeBody(
            TypeInfo valueType,
            TypeInfo rawType,
            IrType nativeType,
            bool select,
            ulong? constant
        )
        {
            var flag = new IrValue(0, IrType.Int32);
            var value = new IrValue(1, nativeType);
            var raw = new IrValue(2, nativeType);
            var literal = new IrValue(3, nativeType);
            var joined = new IrValue(4, nativeType);
            ImmutableArray<IrInstruction> prefix = constant is { } bits ? [new IrConstant(1, literal, bits)] : [];
            var input = constant.HasValue ? literal : raw;
            var body = new IrMethodBody(
                new(0, 0x1000, null, null, []),
                new([IrType.Int32, nativeType, nativeType], [nativeType]),
                [],
                select
                    ? [new(0, [flag, value, raw], [.. prefix, new IrSelect(2, flag, value, input, joined)], new IrReturn(3, [joined]))]
                    :
                    [
                        new(0, [flag, value, raw], prefix, new IrConditionalBranch(2, flag, new(1, [value]), new(1, [input]))),
                        new(1, [joined], [], new IrReturn(3, [joined])),
                    ],
                5
            );
            return (body, [new(0, false, int32, flag), new(1, false, valueType, value), new(2, false, rawType, raw)]);
        }
    }
}
