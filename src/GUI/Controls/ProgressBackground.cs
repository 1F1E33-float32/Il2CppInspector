using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Il2CppInspector.GUI.Theme;

namespace Il2CppInspector.GUI.Controls;

internal sealed class ProgressBackground : Control
{
    private static readonly SplineEasing EaseOut = new(0, 0, 0.58, 1);
    private static readonly SplineEasing EaseInOut = new(0.42, 0, 0.58, 1);
    private readonly FrameLoop _animation;
    private readonly long _sweep = Stopwatch.GetTimestamp();
    private long _started;
    private double? _target;
    private double _from;
    private IBrush _fill = Palette.ProgressFill;
    private bool _active = true;

    internal ProgressBackground()
    {
        IsHitTestVisible = false;
        _animation = new(
            this,
            () =>
            {
                InvalidateVisual();
                return IsVisible && (_target is null ? _active : Stopwatch.GetElapsedTime(_started).TotalMilliseconds < 300);
            }
        );
        AttachedToVisualTree += (_, _) => _animation.Start();
    }

    internal void Update(double? ratio, IBrush fill, bool active)
    {
        _active = active;
        if (ratio != _target)
        {
            _from = _target is null ? ratio ?? 0 : Sample();
            _target = ratio;
            _started = Stopwatch.GetTimestamp();
            _animation.Start();
        }
        _fill = fill;
        if (ratio is null && active)
        {
            _animation.Start();
        }
        InvalidateVisual();
    }

    private double Sample()
    {
        double t = Math.Clamp(Stopwatch.GetElapsedTime(_started).TotalMilliseconds / 300, 0, 1);
        return _from + ((_target ?? 0) - _from) * EaseOut.Ease(t);
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(Bounds.Size);
        using (context.PushClip(new RoundedRect(bounds, 7)))
        {
            if (_target is null && _active)
            {
                double t = Stopwatch.GetElapsedTime(_sweep).TotalMilliseconds % 1200 / 1200;
                context.DrawRectangle(
                    _fill,
                    null,
                    new Rect(bounds.Width * (-0.35 + 1.35 * EaseInOut.Ease(t)), 0, bounds.Width * 0.35, bounds.Height),
                    0,
                    0
                );
            }
            else if (_target is not null)
            {
                context.DrawRectangle(_fill, null, new Rect(0, 0, bounds.Width * Math.Clamp(Sample(), 0, 1), bounds.Height), 0, 0);
            }
        }
    }
}
