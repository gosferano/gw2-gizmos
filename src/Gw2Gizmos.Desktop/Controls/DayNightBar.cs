using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Gw2Gizmos.Data.Static.Events;
using Gw2Gizmos.Desktop.Core;

namespace Gw2Gizmos.Desktop.Controls;

/// <summary>
/// A day-night cycle over the next couple of hours: each stage a stretch of its colour (day pale gold, night slate,
/// dawn and dusk blending between), with a mark at now. Hovering a stretch tells its stage and times.
/// </summary>
public sealed class DayNightBar : Control
{
    public static readonly StyledProperty<IReadOnlyList<DayNightSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<DayNightBar, IReadOnlyList<DayNightSegment>?>(nameof(Segments));

    public static readonly StyledProperty<double> NowProperty =
        AvaloniaProperty.Register<DayNightBar, double>(nameof(Now));

    public static readonly StyledProperty<IBrush?> NowBrushProperty =
        AvaloniaProperty.Register<DayNightBar, IBrush?>(nameof(NowBrush));

    public static readonly StyledProperty<IBrush?> BorderBrushProperty =
        AvaloniaProperty.Register<DayNightBar, IBrush?>(nameof(BorderBrush));

    // The wiki's event-timer colours: white day, slate night; day is warmed a little to show on a light card.
    private static readonly Color DayColor = Color.FromRgb(250, 236, 196);
    private static readonly Color NightColor = Color.FromRgb(122, 134, 171);

    static DayNightBar()
    {
        AffectsRender<DayNightBar>(SegmentsProperty, NowProperty, NowBrushProperty, BorderBrushProperty);
    }

    /// <summary>The stages along the bar, as fractions of it.</summary>
    public IReadOnlyList<DayNightSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    /// <summary>Where now is along the bar, 0 to 1.</summary>
    public double Now
    {
        get => GetValue(NowProperty);
        set => SetValue(NowProperty, value);
    }

    public IBrush? NowBrush
    {
        get => GetValue(NowBrushProperty);
        set => SetValue(NowBrushProperty, value);
    }

    public IBrush? BorderBrush
    {
        get => GetValue(BorderBrushProperty);
        set => SetValue(BorderBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(Bounds.Size);
        const double Radius = 4;
        using (context.PushClip(new RoundedRect(bounds, Radius)))
        {
            foreach (DayNightSegment segment in Segments ?? [])
            {
                var rect = new Rect(bounds.Width * segment.Start, 0, bounds.Width * segment.Width, bounds.Height);
                context.FillRectangle(BrushFor(segment.Phase), rect.Inflate(new Thickness(0, 0, 0.5, 0)));
            }

            if (NowBrush is { } now)
            {
                double x = Math.Round(bounds.Width * Math.Clamp(Now, 0, 1));
                context.FillRectangle(now, new Rect(x - 1, 0, 2, bounds.Height));
            }
        }

        if (BorderBrush is { } border)
        {
            context.DrawRectangle(null, new Pen(border, 1), bounds.Deflate(0.5), Radius, Radius);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double at = e.GetPosition(this).X / Math.Max(1, Bounds.Width);
        string? tip = Segments?
            .FirstOrDefault(segment => at >= segment.Start && at < segment.Start + segment.Width)?
            .Tip;
        if (!Equals(ToolTip.GetTip(this), tip))
        {
            ToolTip.SetTip(this, tip);
            ToolTip.SetIsOpen(this, tip is not null);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ToolTip.SetIsOpen(this, false);
    }

    private static IBrush BrushFor(DayPhase phase) => phase switch
    {
        DayPhase.Day => new SolidColorBrush(DayColor),
        DayPhase.Night => new SolidColorBrush(NightColor),
        DayPhase.Dusk => Blend(DayColor, NightColor),
        _ => Blend(NightColor, DayColor),
    };

    private static IBrush Blend(Color from, Color to) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = { new GradientStop(from, 0), new GradientStop(to, 1) },
    };
}
