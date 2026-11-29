using Avalonia;
using Avalonia.Media;
using Il2CppInspector.GUI.Models;

namespace Il2CppInspector.GUI.Theme;

internal static class Palette
{
    internal static readonly IBrush Text = Brush.Parse("#F0F5F5F7");
    internal static readonly IBrush Secondary = Brush.Parse("#A3EBEBEB");
    internal static readonly IBrush Tertiary = Brush.Parse("#6BDCDCDC");
    internal static readonly IBrush Separator = Brush.Parse("#1AFFFFFF");
    internal static readonly IBrush Accent = Brush.Parse("#0A84FF");
    internal static readonly IBrush AccentText = Brush.Parse("#8DBDFF");
    internal static readonly IBrush OnAccentSecondary = Brush.Parse("#C7FFFFFF");
    internal static readonly IBrush SelectedRow = Brush.Parse("#183451");
    internal static readonly IBrush RowSelectedInactive = Brush.Parse("#37373B");
    internal static readonly IBrush ProgressText = Brush.Parse("#D7E3F0");
    internal static readonly IBrush ProgressFill = Gradient("#2864A3", "#204F83", horizontal: true);
    internal static readonly IBrush ProgressSuccess = Gradient("#29633D", "#205032", horizontal: true);
    internal static readonly IBrush ProgressWarning = Gradient("#78601D", "#5E4C17", horizontal: true);
    internal static readonly IBrush ProgressDanger = Gradient("#813C38", "#632E2D", horizontal: true);
    internal static readonly IBrush CancelledBackground = Brush.Parse("#302B1D");
    internal static readonly IBrush CancelledBorder = Brush.Parse("#76622D");
    internal static readonly IBrush Danger = Brush.Parse("#FF453A");
    internal static readonly IBrush DangerText = Brush.Parse("#FF8A82");
    internal static readonly IBrush Success = Brush.Parse("#30D158");
    internal static readonly IBrush Warning = Brush.Parse("#FF9F0A");
    internal static readonly IBrush Table = Brush.Parse("#29000000");
    internal static readonly IBrush TableHeader = Brush.Parse("#1B1B1B");
    internal static readonly IBrush RowHover = Brush.Parse("#0DFFFFFF");
    internal static readonly IBrush Background = Gradient("#1D1D1D", "#181818");
    internal static readonly IBrush StageBorder = Brush.Parse("#314D6D");
    internal static readonly IBrush StageBackground = Brush.Parse("#1D2630");

    internal static IBrush Progress(JobStatus status) =>
        status switch
        {
            JobStatus.Running => ProgressFill,
            JobStatus.Succeeded => ProgressSuccess,
            JobStatus.Cancelled => ProgressWarning,
            _ => ProgressDanger,
        };

    private static LinearGradientBrush Gradient(string start, string end, bool horizontal = false) =>
        new()
        {
            StartPoint = new(0, 0, RelativeUnit.Relative),
            EndPoint = new(horizontal ? 1 : 0, horizontal ? 0 : 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(Color.Parse(start), 0), new GradientStop(Color.Parse(end), 1)],
        };
}
