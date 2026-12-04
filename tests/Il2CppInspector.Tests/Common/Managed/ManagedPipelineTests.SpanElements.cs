using System.Runtime.Loader;
using Il2CppInspector.Managed.Emission;
using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedPipelineTests
{
    private delegate T SpanElementKernel<T>(ReadOnlySpan<T> source, int index, T value);
    private delegate void SpanFillKernel<T>(ReadOnlySpan<T> source, int count, T value);

    private readonly record struct SpanReferencePair(object Reference, long Number);

    private static void VerifySpanElementJitExecution()
    {
        using var fixture = ManagedRecoveryTests.BuildFixture(spanElementsFixture: true);
        var module = new ModuleDefUser(
            "SpanElementKernels.dll",
            Guid.NewGuid(),
            new AssemblyRefUser(typeof(object).Assembly.GetName().Name, typeof(object).Assembly.GetName().Version)
        )
        {
            Kind = ModuleKind.Dll,
        };
        new AssemblyDefUser("SpanElementKernels", new Version(1, 0)).Modules.Add(module);
        var owner = new TypeDefUser("Demo", "SpanElements", module.CorLibTypes.Object.TypeDefOrRef) { Attributes = TypeAttributes.Public };
        module.Types.Add(owner);
        var resolver = new RuntimeCorLibResolver(module);
        foreach (var fill in new[] { false, true })
        {
            var recovered = ManagedRecoveryTests.RecoverSpanElements(fixture, fill);
            var element = new GenericMVar(0);
            var span = new GenericInstSig(new ValueTypeSig(module.Import(typeof(ReadOnlySpan<>))), element);
            var signature = MethodSig.CreateStatic(fill ? module.CorLibTypes.Void : element, span, module.CorLibTypes.Int32, element);
            signature.CallingConvention |= CallingConvention.Generic;
            signature.GenParamCount = 1;
            var method = new MethodDefUser(fill ? "Fill" : "Element", signature, MethodAttributes.Public | MethodAttributes.Static);
            method.GenericParameters.Add(new GenericParamUser(0, GenericParamAttributes.NonVariant, "T"));
            owner.Methods.Add(method);
            foreach (var call in recovered.Body.Blocks.SelectMany(b => b.Instructions).OfType<IrManagedCall>())
            {
                var getReference = MethodSig.CreateStatic(new ByRefSig(element), span);
                getReference.CallingConvention |= CallingConvention.Generic;
                getReference.GenParamCount = 1;
                resolver.Methods[call.Method] = new MethodSpecUser(
                    new MemberRefUser(module, "GetReference", getReference, module.Import(typeof(System.Runtime.InteropServices.MemoryMarshal))),
                    new GenericInstMethodSig(element)
                );
            }
            var emitted = new CilMethodEmitter(fixture.Recovery.Layout).Emit(recovered, method, resolver);
            Check(emitted.Status == EmissionStatus.Emitted, $"Generic span {(fill ? "fill loop" : "element access")} emits valid CIL");
            method.Body = emitted.Body;
        }
        using var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;
        var context = new AssemblyLoadContext("SpanElementKernels", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(bytes);
            var kernels = assembly.GetType("Demo.SpanElements");
            Verify<byte>(0xA5, 0x17);
            Verify<long>(long.MinValue + 17, long.MaxValue - 31);
            Verify<double>(BitConverter.Int64BitsToDouble(unchecked((long)0x7FF8000000001234)), -0d);
            Verify<object>(new object(), new object());
            Verify<SpanReferencePair>(new(new object(), long.MinValue), new(new object(), long.MaxValue));

            void Verify<T>(T sentinel, T value)
            {
                var fill = kernels.GetMethod("Fill").MakeGenericMethod(typeof(T)).CreateDelegate<SpanFillKernel<T>>();
                var element = kernels.GetMethod("Element").MakeGenericMethod(typeof(T)).CreateDelegate<SpanElementKernel<T>>();
                var correct = true;
                foreach (var count in new[] { 0, 1, 2, 7, 8, 9, 17 })
                {
                    var array = Enumerable.Repeat(sentinel, count + 4).ToArray();
                    fill(array.AsSpan(2, count), count, value);
                    correct &= array
                        .Select((actual, index) => EqualityComparer<T>.Default.Equals(actual, index >= 2 && index < count + 2 ? value : sentinel))
                        .All(x => x);
                }
                var indexed = Enumerable.Repeat(sentinel, 8).ToArray();
                var returned = element(indexed.AsSpan(1, 6), 2, value);
                correct &=
                    EqualityComparer<T>.Default.Equals(returned, value)
                    && indexed.Select((actual, index) => EqualityComparer<T>.Default.Equals(actual, index == 4 ? value : sentinel)).All(x => x);
                Check(correct, $"Generic span accesses preserve element size, source offsets and neighboring values for {typeof(T).Name}");
            }
        }
        finally
        {
            context.Unload();
        }
    }
}
