using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Il2CppInspector.GUI.Controls;
using Il2CppInspector.GUI.Models;
using Il2CppInspector.GUI.Theme;

namespace Il2CppInspector.GUI.Views;

internal sealed class TaskRow : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    private readonly AnalysisJob _job;
    private readonly TextBlock _title;
    private readonly TextBlock _meta = Ui.Text("", 11);
    private readonly Border _dot = new()
    {
        Width = 8,
        Height = 8,
        CornerRadius = new CornerRadius(4),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly ProgressBackground _progress = new();
    private bool _selected;

    internal TaskRow(AnalysisJob job, Action select)
    {
        _job = job;
        Height = double.NaN;
        BorderThickness = new Thickness(1);
        BorderBrush = Brushes.Transparent;
        FontWeight = FontWeight.Normal;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Padding = new Thickness(0);
        CornerRadius = new CornerRadius(7);
        Background = Brushes.Transparent;
        Grid heading = new() { ColumnDefinitions = new ColumnDefinitions("8,*") };
        heading.Children.Add(_dot);
        _title = Ui.Text(job.Title);
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_title, 1);
        heading.Children.Add(_title);
        _meta.TextTrimming = TextTrimming.CharacterEllipsis;
        _meta.Margin = new Thickness(16, 0, 0, 0);
        Content = new Grid
        {
            Children =
            {
                _progress,
                new StackPanel
                {
                    Margin = new Thickness(10, 5),
                    Spacing = 1,
                    Children = { heading, _meta },
                },
            },
        };
        PointerEntered += (_, _) => UpdateBackground();
        PointerExited += (_, _) => UpdateBackground();
        Click += (_, _) => select();
    }

    internal void Update(bool selected)
    {
        _selected = selected;
        UpdateBackground();
        _title.Foreground = selected ? Brushes.White : Palette.Text;
        _meta.Foreground = Palette.ProgressText;
        _dot.Background = StatusBrush(_job.Cancelling ? JobStatus.Cancelled : _job.Status);
        JobStage stage = _job.ActiveStage ?? _job.Stages.LastOrDefault();
        string state =
            _job.Cancelling && _job.Status == JobStatus.Running ? "Cancelling…"
            : _job.Status == JobStatus.Running ? stage?.Progress.Label ?? "Starting"
            : _job.Status.ToString();
        _meta.Text = $"{state} · {_job.Targets}";
        _progress.Update(
            _job.OverallProgress,
            Palette.Progress(_job.Cancelling ? JobStatus.Cancelled : _job.Status),
            _job.Status == JobStatus.Running && !_job.Cancelling
        );
    }

    private void UpdateBackground()
    {
        bool cancelled = _job.Cancelling || _job.Status == JobStatus.Cancelled;
        Background =
            cancelled ? Palette.CancelledBackground
            : _selected ? Palette.SelectedRow
            : IsPointerOver ? Palette.RowHover
            : Brushes.Transparent;
        BorderBrush = _selected
            ? cancelled
                ? Palette.CancelledBorder
                : Palette.Accent
            : Brushes.Transparent;
    }

    internal static IBrush StatusBrush(JobStatus status) =>
        status switch
        {
            JobStatus.Running => Palette.AccentText,
            JobStatus.Succeeded => Palette.Success,
            JobStatus.Cancelled => Palette.Warning,
            _ => Palette.Danger,
        };
}

internal sealed class StageBlock : Border
{
    private readonly TextBlock _title = Ui.Text("", 12.5);
    private readonly TextBlock _summary = Ui.Text("", 12.5, Palette.ProgressText);
    private readonly ProgressBackground _progress = new();

    internal StageBlock()
    {
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        BorderBrush = Palette.StageBorder;
        Background = Palette.StageBackground;
        Grid heading = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(9, 6) };
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _summary.Margin = new Thickness(12, 0, 0, 0);
        heading.Children.Add(_title);
        Grid.SetColumn(_summary, 1);
        heading.Children.Add(_summary);
        Child = new Grid { Children = { _progress, heading } };
    }

    internal void Update(AnalysisJob job, JobStage stage)
    {
        _title.Inlines.Clear();
        _title.Inlines.Add(new Run(stage.Progress.Label));
        if (!string.IsNullOrEmpty(stage.Detail))
            _title.Inlines.Add(new Run("  " + stage.Detail) { Foreground = Palette.ProgressText });
        _summary.Text = stage.Summary;
        bool cancelled = job.Cancelling || job.Status == JobStatus.Cancelled;
        Background = cancelled ? Palette.CancelledBackground : Palette.StageBackground;
        BorderBrush = cancelled ? Palette.CancelledBorder : Palette.StageBorder;
        var fill =
            cancelled ? Palette.ProgressWarning
            : stage.Failed || (!stage.Ended && job.Status != JobStatus.Running) ? Palette.ProgressDanger
            : Palette.ProgressFill;
        _progress.Update(stage.Ratio, fill, job.Status == JobStatus.Running && !stage.Ended && !cancelled);
    }
}
