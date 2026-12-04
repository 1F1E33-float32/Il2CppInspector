using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.ControlFlow;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    private static void VerifyNativeClones()
    {
        var pointer = new IrValue(0, IrType.Int32);
        var condition = new IrValue(1, IrType.Int32);
        var constant = new IrValue(2, IrType.Int32);
        var loaded = new IrValue(3, IrType.Int32);
        var result = new IrValue(4, IrType.Int32);
        var joined = new IrValue(5, IrType.Int32);
        var callee = new IrFunctionTarget(7, 0x2000, null, null, []);
        var signature = new IrSignature([IrType.Int32], [IrType.Int32]);
        var native = new IrMethodBody(
            new(1, 0x1000, null, null, []),
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(0, [pointer, condition], [new IrConstant(1, constant, 17)], new IrConditionalBranch(2, condition, new(1, []), new(2, []))),
                new(
                    1,
                    [],
                    [
                        new IrLoad(3, new(0, 4, 2, 4, false), pointer, loaded),
                        new IrDirectCall(4, callee, signature, [loaded], [result], false),
                        new IrStore(5, new(0, 8, 2, 4, false), pointer, constant),
                    ],
                    new IrBranch(6, new(3, [result]))
                ),
                new(2, [], [], new IrTrap(7)),
                new(3, [joined], [], new IrReturn(8, [joined])),
            ],
            6
        );
        IrValue Map(IrValue value) => value with { Id = value.Id + 10 };
        IrEdge Edge(IrEdge edge) => edge with { Target = edge.Target + 20 };
        var managed = native with
        {
            Signature = native.Signature with { Parameters = native.Signature.Parameters.Add(IrType.Int32) },
            ValueCount = 17,
            Blocks =
            [
                .. native.Blocks.Select(block =>
                    block with
                    {
                        Id = block.Id + 20,
                        Parameters = [.. block.Parameters.Select(Map), .. block.Id == 0 ? new[] { new IrValue(16, IrType.Int32) } : []],
                        Instructions =
                        [
                            .. block.Instructions.Select(i =>
                                IrSemantics.RewriteResults(IrSemantics.RewriteOperands(i, Map), Map) with
                                {
                                    Address = i.Address + 1000,
                                }
                            ),
                        ],
                        Terminator = IrSemantics.RewriteTerminator(block.Terminator, Map) switch
                        {
                            IrBranch b => b with { Edge = Edge(b.Edge) },
                            IrConditionalBranch b => b with { WhenTrue = Edge(b.WhenTrue), WhenFalse = Edge(b.WhenFalse) },
                            var other => other,
                        },
                    }
                ),
            ],
        };
        IrVerifier.Verify(managed, IrVerificationMode.Ssa);
        Check(
            NativeMethodCloneRecoverer.Equivalent(native, managed),
            "Native clone comparison preserves full control flow and effects while ignoring code addresses and SSA numbering"
        );
        var entry = managed.Blocks[0];
        var active = managed.Blocks[1];
        var variants = new[]
        {
            managed with
            {
                Blocks = managed.Blocks.SetItem(0, entry with { Instructions = [new IrConstant(1, Map(constant), 18)] }),
            },
            managed with
            {
                Blocks = managed.Blocks.SetItem(
                    1,
                    active with
                    {
                        Instructions = active.Instructions.SetItem(0, ((IrLoad)active.Instructions[0]) with { Access = new(0, 8, 2, 4, false) }),
                    }
                ),
            },
            managed with
            {
                Blocks = managed.Blocks.SetItem(
                    1,
                    active with
                    {
                        Instructions = active.Instructions.SetItem(
                            1,
                            ((IrDirectCall)active.Instructions[1]) with
                            {
                                Target = callee with { Identity = 8 },
                            }
                        ),
                    }
                ),
            },
            managed with
            {
                Blocks = managed.Blocks.SetItem(
                    1,
                    active with
                    {
                        Instructions = active.Instructions.SetItem(
                            1,
                            ((IrDirectCall)active.Instructions[1]) with
                            {
                                Arguments = [new(16, IrType.Int32)],
                            }
                        ),
                    }
                ),
            },
            managed with
            {
                Blocks = managed.Blocks.SetItem(0, entry with { Terminator = new IrConditionalBranch(2, Map(condition), new(22, []), new(21, [])) }),
            },
            managed with
            {
                Blocks = managed.Blocks.SetItem(1, active with { Terminator = new IrBranch(6, new(23, [Map(loaded)])) }),
            },
            managed with
            {
                Blocks = managed.Blocks.SetItem(
                    1,
                    active with
                    {
                        Instructions = [active.Instructions[0], active.Instructions[2], active.Instructions[1]],
                    }
                ),
            },
        };
        foreach (var variant in variants)
            Check(
                !NativeMethodCloneRecoverer.Equivalent(native, variant),
                "Native clone comparison rejects changed constants, memory ranges, calls, live MethodInfo, branch polarity, join values and effect order"
            );

        using var cloneFixture = BuildFixture(nativeCloneFixture: true);
        var method = cloneFixture.Methods["Widget.Eval"];
        var original = MethodAnalysis.Simplify(cloneFixture.Frontend.Translate(method).Body).Body;
        var stripped = MethodAnalysis.Simplify(cloneFixture.Frontend.Translate(44).Body).Body;
        Check(
            NativeMethodCloneRecoverer.Equivalent(stripped, original),
            "A real managed Wasm body matches after its unused trailing metadata parameter is removed"
        );
        var caller = cloneFixture.Methods["Widget.Compute"];
        var resultValue = new IrValue(original.ValueCount, IrType.Int32);
        var callSite = original with
        {
            Function = cloneFixture.Frontend.Translate(caller).Body.Function,
            ValueCount = original.ValueCount + 1,
            Blocks =
            [
                new(
                    0,
                    original.Blocks[0].Parameters,
                    [new IrDirectCall(1, stripped.Function, stripped.Signature, original.Blocks[0].Parameters[..^1], [resultValue], false)],
                    new IrReturn(2, [resultValue])
                ),
            ],
        };
        var types = ManagedTypePropagation.Analyze(
            callSite,
            caller,
            cloneFixture.Frontend,
            cloneFixture.Recovery.Layout,
            cloneFixture.Frontend.BindMethodSignature(caller)
        );
        var matcher = new NativeMethodCloneRecoverer(cloneFixture.Frontend, cloneFixture.Recovery.Layout);
        var rewritten = matcher.Rewrite(callSite, types, caller);
        var restored = rewritten.Blocks.SelectMany(static b => b.Instructions).OfType<IrDirectCall>().Single();
        Check(
            restored.Target.ManagedMethods.Contains(method)
                && restored.Arguments.Length == 3
                && rewritten.Blocks[0].Instructions[0] is IrConstant { Bits: 0 },
            "An exact native clone restores its managed target and unused trailing metadata argument"
        );
        Check(
            ReferenceEquals(callSite, matcher.Rewrite(callSite, types, method)),
            "Clone matching cannot replace a method's own implementation with a recursive call to itself"
        );
    }
}
