using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static RecoveryResult RecoverInvokerFixture(
        RecoveryFixture fixture,
        MethodBase method,
        bool overwriteCell = false,
        bool partialVectorWrite = false,
        bool wrongContext = false,
        bool wrongInvoker = false,
        bool interveningCall = false,
        bool observeVector = false,
        bool virtualContext = false,
        bool wrongReceiver = false,
        bool splitVector = false,
        bool missingPath = false,
        bool changedPath = false,
        bool loopPath = false
    )
    {
        var native = MethodAnalysis.Simplify(fixture.Frontend.Translate(method).Body).Body;
        var layout = fixture.Recovery.Layout;
        var abi = fixture.Frontend.BindMethodSignature(method);
        var entry = native.Blocks[0].Parameters;
        var next = native.ValueCount;
        IrValue Value() => new(next++, IrType.Int32);
        var sp = Value();
        var size = Value();
        var frame = Value();
        var zero = Value();
        var vectorOffset = Value();
        var vector = Value();
        var returnOffset = Value();
        var returnPointer = Value();
        var code = Value();
        var invoker = Value();
        var result = Value();
        var instructions = new List<IrInstruction>();
        instructions.AddRange([
            new IrGlobalRead(1, fixture.Frontend.StackPointerGlobalIndex.Value, sp),
            new IrConstant(2, size, 32),
            new IrNumeric(3, IrNumericOperation.Subtract, [sp, size], frame),
            new IrGlobalWrite(4, fixture.Frontend.StackPointerGlobalIndex.Value, frame),
            new IrConstant(5, zero, 0),
            new IrConstant(6, vectorOffset, 16),
            new IrNumeric(7, IrNumericOperation.Add, [frame, vectorOffset], vector),
            new IrConstant(8, returnOffset, 24),
            new IrNumeric(9, IrNumericOperation.Add, [frame, returnOffset], returnPointer),
        ]);
        for (var index = 0; index < method.DeclaredParameters.Count; index++)
        {
            var binding = abi
                .Parameters.Select((parameter, position) => (parameter, position))
                .Single(p => p.parameter.Role == AbiParameterRole.Parameter && p.parameter.ParameterIndex == index);
            var value = entry[binding.position];
            if (method.DeclaredParameters[index].ParameterType.IsValueType)
            {
                var cellOffset = Value();
                var cell = Value();
                instructions.Add(new IrConstant(10, cellOffset, (uint)index * 8));
                instructions.Add(new IrNumeric(11, IrNumericOperation.Add, [frame, cellOffset], cell));
                instructions.Add(new IrStore(12, new(0, 0, 2, 4, false), cell, value));
                value = cell;
            }
            instructions.Add(new IrStore(13, new(0, (uint)index * 4, 2, 4, false), vector, value));
        }
        if (overwriteCell)
        {
            var changed = Value();
            instructions.Add(new IrConstant(14, changed, 31));
            instructions.Add(new IrStore(15, new(0, 0, 2, 4, false), frame, changed));
        }
        if (partialVectorWrite)
            instructions.Add(new IrStore(16, new(0, 1, 0, 1, false), vector, zero));
        if (interveningCall)
            instructions.Add(new IrManagedCall(17, IrManagedCallKind.Static, fixture.Methods["Widget.StandaloneClassInit"], null, [], null, false));
        var destination = abi.UsesReturnBuffer
            ? entry[
                abi.Parameters.Select((parameter, position) => (parameter, position))
                    .Single(p => p.parameter.Role == AbiParameterRole.ReturnBuffer)
                    .position
            ]
            : returnPointer;
        var receiver = method.IsStatic ? zero : entry[abi.Parameters[0].Role == AbiParameterRole.ReturnBuffer ? 1 : 0];
        var context = entry[^1];
        if (virtualContext)
        {
            var klass = Value();
            context = Value();
            instructions.Add(new IrLoad(18, new(0, 0, 2, 4, false), receiver, klass));
            instructions.Add(new IrLoad(18, new(0, (uint)layout.InterfaceDispatchLayout.VTable + 4, 2, 4, false), klass, context));
        }
        if (wrongReceiver)
        {
            receiver = Value();
            instructions.Add(new IrNullConstant(18, method.DeclaringType, receiver));
        }
        instructions.AddRange([
            new IrLoad(18, new(0, (uint)layout.MethodCodeOffset, 2, 4, false), context, code),
            new IrLoad(19, new(0, (uint)(wrongInvoker ? layout.MethodKlassOffset : layout.MethodInvokerOffset), 2, 4, false), context, invoker),
            new IrIndirectCall(
                20,
                0,
                invoker,
                new([IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32, IrType.Int32], []),
                [code, wrongContext ? zero : context, receiver, vector, destination],
                [],
                false
            ),
        ]);
        if (!abi.UsesReturnBuffer)
        {
            if (observeVector)
            {
                var pointer = Value();
                instructions.Add(new IrLoad(21, new(0, 0, 2, 4, false), vector, pointer));
                destination = pointer;
            }
            instructions.Add(new IrLoad(21, new(0, 0, 2, 4, false), destination, result));
        }
        instructions.Add(new IrGlobalWrite(22, fixture.Frontend.StackPointerGlobalIndex.Value, sp));
        var body = native with
        {
            ValueCount = next,
            Blocks = [new(0, entry, instructions.ToImmutableArray(), new IrReturn(23, abi.UsesReturnBuffer ? [] : [result]))],
        };
        if (splitVector)
        {
            body = body with
            {
                Blocks =
                [
                    new(
                        0,
                        entry,
                        [.. instructions.Where(i => i.Address < 14 && !(missingPath && i.Address == 13))],
                        new IrConditionalBranch(14, entry[0], new(1, []), new(2, []))
                    ),
                    new(
                        1,
                        [],
                        [
                            .. missingPath ? instructions.Where(i => i.Address == 13) : [],
                            .. changedPath ? new IrInstruction[] { new IrStore(15, new(0, 0, 2, 4, false), vector, zero) } : [],
                        ],
                        loopPath ? new IrConditionalBranch(16, entry[0], new(1, []), new(3, [])) : new IrBranch(16, new(3, []))
                    ),
                    new(2, [], [], new IrBranch(16, new(3, []))),
                    new(3, [], [.. instructions.Where(i => i.Address >= 14)], body.Blocks[0].Terminator),
                ],
            };
        }
        return fixture.Recovery.RecoverTranslatedBody(method, body);
    }

    private static void VerifyInvokerCalls(RecoveryFixture fixture)
    {
        var scalar = RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, overwriteCell: true);
        var reference = RecoverInvokerFixture(fixture, fixture.GenericIdentityObject);
        var pair = RecoverInvokerFixture(fixture, fixture.Methods["Widget.MakePair"]);
        var acrossBranches = RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, splitVector: true, overwriteCell: true);
        Check(
            acrossBranches.Status == RecoveryStatus.Complete
                && AllInstructions(acrossBranches).OfType<IrManagedCall>().Single() is { Arguments: [var argument] }
                && AllInstructions(acrossBranches).OfType<IrConstant>().Any(c => c.Result == argument && c.Bits == 31),
            "An invoker finds its argument vector across both branches and reads the scalar cell at invocation time"
        );
        foreach (
            var rejected in new[]
            {
                RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, splitVector: true, missingPath: true),
                RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, splitVector: true, changedPath: true),
                RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, splitVector: true, partialVectorWrite: true),
                RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, splitVector: true, loopPath: true),
            }
        )
            Check(
                rejected.Status == RecoveryStatus.Partial,
                "Cross-block invoker vectors require the same complete cell write on every incoming path without an unresolved cycle"
            );
        using var primitiveFixture = BuildFixture(runtimeTypeFixture: true);
        var primitive = RecoverInvokerFixture(primitiveFixture, primitiveFixture.GenericIdentityInt);
        Check(
            primitive.Status == RecoveryStatus.Complete
                && !AllInstructions(primitive).OfType<IrFieldLoad>().Any(l => l.FieldChain[0].DeclaringType.FullName == "System.Int32"),
            "A whole primitive return-buffer load reuses the scalar instead of projecting Int32.m_value"
        );
        var scalarCall = AllInstructions(scalar).OfType<IrManagedCall>().Single();
        var virtualCall = RecoverInvokerFixture(fixture, fixture.Methods["Widget.Eval"], virtualContext: true);
        Check(
            virtualCall.Status == RecoveryStatus.Complete
                && AllInstructions(virtualCall).OfType<IrManagedCall>().Single().DispatchKind == IrManagedCallKind.Virtual
                && RecoverInvokerFixture(fixture, fixture.Methods["Widget.Eval"], virtualContext: true, wrongReceiver: true).Status
                    == RecoveryStatus.Partial,
            "A vtable invoker preserves virtual dispatch only for the receiver that supplied its method metadata"
        );
        Check(
            RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, observeVector: true).Status == RecoveryStatus.Partial,
            "An observed pointer spill retains its aliasing behavior instead of being removed with a private argument vector"
        );
        Check(
            scalar.Status == RecoveryStatus.Complete
                && AllInstructions(scalar).OfType<IrConstant>().Any(c => c.Result == scalarCall.Arguments[0] && c.Bits == 31),
            "An invoker reads scalar argument cells at the call after intervening writes to their contents"
        );
        Check(
            reference.Status == RecoveryStatus.Complete
                && AllInstructions(reference).OfType<IrManagedCall>().Single().Arguments[0] == reference.Body.Parameters[0].Value,
            "An invoker passes reference arguments directly instead of dereferencing the object's header"
        );
        Check(
            pair.Status == RecoveryStatus.Complete
                && AllInstructions(pair).OfType<IrManagedCall>().Single().Result is { Type: IrType.Aggregate }
                && pair.Body.ReturnType == fixture.LayoutType("Demo.InnerPair"),
            "An invoker returns a complete struct through the original return buffer"
        );
        Check(
            RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, partialVectorWrite: true).Status == RecoveryStatus.Partial
                && RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, wrongContext: true).Status == RecoveryStatus.Partial
                && RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, wrongInvoker: true).Status == RecoveryStatus.Partial
                && RecoverInvokerFixture(fixture, fixture.GenericIdentityInt, interveningCall: true).Status == RecoveryStatus.Partial,
            "Invoker recovery rejects partial argument-vector writes, mismatched metadata, a non-invoker slot and an intervening call"
        );
    }
}
