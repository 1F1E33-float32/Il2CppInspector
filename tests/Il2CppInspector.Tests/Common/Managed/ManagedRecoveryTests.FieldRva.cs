using Il2CppInspector.Managed.Intermediate;

namespace Il2CppInspector.Tests.Common.Managed;

internal static partial class ManagedRecoveryTests
{
    internal static IrMethodBody CreateFieldRvaBody(RecoveryFixture fixture, int mode = 0)
    {
        var input = new IrValue(0, IrType.Int32);
        var context = new IrValue(1, IrType.Int32);
        var usage = new IrValue(2, IrType.Int32);
        var offset = new IrValue(3, IrType.Int32);
        var address = new IrValue(4, IrType.Int32);
        var pointer = new IrValue(5, IrType.Int32);
        var before = new IrValue(6, IrType.Int32);
        var after = new IrValue(7, IrType.Int32);
        var field = fixture.LayoutType("Demo.Widget").DeclaredFields.Single(static f => f.Name == "SharedTotal");
        return new(
            fixture.Frontend.Translate(fixture.Methods["Widget.CallResolvedGeneric"]).Body.Function,
            new([IrType.Int32, IrType.Int32], [IrType.Int32]),
            [],
            [
                new(
                    0,
                    [input, context],
                    [
                        new IrConstant(1, usage, mode == 1 ? UsageFieldWidgetSharedTotal : UsageFieldRvaSharedTotal),
                        new IrConstant(2, offset, 4),
                        new IrNumeric(3, IrNumericOperation.Subtract, [usage, offset], address),
                        new IrLoad(4, new(mode == 2 ? 1u : 0, 4, 2, mode == 3 ? 2 : 4, false), address, pointer),
                        new IrLoad(5, new(0, 0, 2, 4, false), pointer, before),
                        new IrStore(6, new(0, 0, 2, 4, false), pointer, input),
                        new IrStaticFieldLoad(7, [field], after),
                    ],
                    new IrReturn(8, [before])
                ),
            ],
            8
        );
    }
}
