using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ungenuity.App.Avalonia.Controls;

/// <summary>
/// Compact bipolar vertical EQ band fader (-12..+12 dB, 0.1 dB precision) with double-click reset to 0.0 dB,
/// smooth continuous pointer dragging (zero thumb fight-back), and a single shared geometry model.
/// </summary>
[PseudoClasses(":dragging")]
public sealed class VerticalEqSlider : Slider
{
    public const double ThumbRadius = 5.5;
    public const double TrackInset = ThumbRadius + 4.0;
    public const double TrackWidth = 4.0;

    public static readonly StyledProperty<ICommand?> DragStartedCommandProperty =
        AvaloniaProperty.Register<VerticalEqSlider, ICommand?>(nameof(DragStartedCommand));

    public static readonly StyledProperty<ICommand?> DragCompletedCommandProperty =
        AvaloniaProperty.Register<VerticalEqSlider, ICommand?>(nameof(DragCompletedCommand));

    private bool _isDragging;
    private double _dragOffsetY;
    private double? _dragVisualValue;

    static VerticalEqSlider()
    {
        AffectsRender<VerticalEqSlider>(
            ValueProperty,
            MinimumProperty,
            MaximumProperty,
            IsPointerOverProperty,
            IsEnabledProperty);
    }

    public VerticalEqSlider()
    {
        Orientation = Orientation.Vertical;
        Minimum = -12.0;
        Maximum = 12.0;
        TickFrequency = 0.1;
        TickPlacement = TickPlacement.None;
        SmallChange = 0.1;
        LargeChange = 1.0;
        IsSnapToTickEnabled = false;
        ClipToBounds = true;
    }

    public ICommand? DragStartedCommand
    {
        get => GetValue(DragStartedCommandProperty);
        set => SetValue(DragStartedCommandProperty, value);
    }

    public ICommand? DragCompletedCommand
    {
        get => GetValue(DragCompletedCommandProperty);
        set => SetValue(DragCompletedCommandProperty, value);
    }

    public (double TrackTop, double TrackBottom, double CenterX) GetTrackGeometry(Size bounds)
    {
        double centerX = Math.Round(bounds.Width / 2.0);
        if (bounds.Height <= 1.0)
        {
            return (0.0, Math.Max(0.0, bounds.Height), centerX);
        }

        double inset = Math.Min(TrackInset, Math.Max(0.0, (bounds.Height - 1.0) / 2.0));
        double trackTop = inset;
        double trackBottom = Math.Max(trackTop + 1.0, bounds.Height - inset);
        return (trackTop, trackBottom, centerX);
    }

    public double ValueToPosition(double value) => ValueToPosition(value, Bounds.Size);

    public double ValueToPosition(double value, Size bounds)
    {
        (double trackTop, double trackBottom, _) = GetTrackGeometry(bounds);
        double min = Minimum;
        double max = Maximum <= min ? min + 1.0 : Maximum;
        double clamped = Math.Clamp(value, min, max);
        double t = (clamped - min) / (max - min);
        return trackBottom - t * (trackBottom - trackTop);
    }

    public Point ValueToPoint(double value, Size bounds)
    {
        (_, _, double centerX) = GetTrackGeometry(bounds);
        return new Point(centerX, ValueToPosition(value, bounds));
    }

    public double PositionToValue(Point point, bool applySnap = true) =>
        PositionToValue(point.Y, Bounds.Size, applySnap);

    public double PositionToValue(Point point, Size bounds, bool applySnap = true) =>
        PositionToValue(point.Y, bounds, applySnap);

    public double PositionToValue(double y, Size bounds, bool applySnap = true)
    {
        (double trackTop, double trackBottom, _) = GetTrackGeometry(bounds);
        double span = Math.Max(1.0, trackBottom - trackTop);
        double t = 1.0 - Math.Clamp((y - trackTop) / span, 0.0, 1.0);
        double min = Minimum;
        double max = Maximum <= min ? min + 1.0 : Maximum;
        double raw = min + t * (max - min);
        return applySnap ? SnapValue(raw) : raw;
    }

    internal double SnapValue(double raw)
    {
        double min = Minimum;
        double max = Maximum <= min ? min + 1.0 : Maximum;
        double clamped = Math.Clamp(raw, min, max);

        double step = IsSnapToTickEnabled && TickFrequency > 0.0
            ? TickFrequency
            : SmallChange;

        if (step > 0.0)
        {
            double stepIndex = Math.Round((clamped - min) / step, MidpointRounding.AwayFromZero);
            double snapped = Math.Round(min + stepIndex * step, 6);
            snapped = Math.Clamp(snapped, min, max);
            return Math.Abs(snapped) < 1e-9 ? 0.0 : snapped;
        }

        return Math.Abs(clamped) < 1e-9 ? 0.0 : clamped;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            base.OnPointerPressed(e);
            return;
        }

        Focus();

        if (e.ClickCount >= 2)
        {
            EndDrag(e.Pointer);
            double resetValue = SnapValue(0.0);
            ExecuteCommand(DragStartedCommand);
            try
            {
                if (Math.Abs(Value - resetValue) > 1e-9)
                {
                    Value = resetValue;
                }
            }
            finally
            {
                ExecuteCommand(DragCompletedCommand);
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        Point pos = e.GetPosition(this);
        double thumbY = ValueToPosition(Value, Bounds.Size);

        _isDragging = true;
        PseudoClasses.Set(":dragging", true);
        ExecuteCommand(DragStartedCommand);

        if (Math.Abs(pos.Y - thumbY) <= ThumbRadius + 5.0)
        {
            _dragOffsetY = pos.Y - thumbY;
            _dragVisualValue = Value;
        }
        else
        {
            _dragOffsetY = 0.0;
            double continuous = PositionToValue(pos.Y, Bounds.Size, applySnap: false);
            _dragVisualValue = continuous;
            double next = SnapValue(continuous);
            if (Math.Abs(Value - next) > 1e-9)
            {
                Value = next;
            }
        }

        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!_isDragging || !IsEnabled)
        {
            base.OnPointerMoved(e);
            return;
        }

        Point pos = e.GetPosition(this);
        double continuous = PositionToValue(pos.Y - _dragOffsetY, Bounds.Size, applySnap: false);
        _dragVisualValue = continuous;

        double next = SnapValue(continuous);
        if (Math.Abs(Value - next) > 1e-9)
        {
            Value = next;
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_isDragging)
        {
            EndDrag(e.Pointer);
            e.Handled = true;
            return;
        }

        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_isDragging)
        {
            EndDrag(pointer: null);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (!IsEnabled || Math.Abs(e.Delta.Y) < 1e-6)
        {
            base.OnPointerWheelChanged(e);
            return;
        }

        double min = Minimum;
        double max = Maximum <= min ? min + 1.0 : Maximum;
        double step = IsSnapToTickEnabled && TickFrequency > 0.0
            ? TickFrequency
            : SmallChange > 0.0
                ? SmallChange
                : (max - min) / 24.0;

        double direction = e.Delta.Y > 0 ? 1.0 : -1.0;
        double next = SnapValue(Value + direction * step);
        if (Math.Abs(Value - next) > 1e-9)
        {
            Value = next;
        }

        e.Handled = true;
    }

    private void EndDrag(IPointer? pointer)
    {
        bool wasDragging = _isDragging;
        _isDragging = false;
        _dragOffsetY = 0.0;
        _dragVisualValue = null;
        PseudoClasses.Set(":dragging", false);
        if (pointer is not null && ReferenceEquals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }

        if (wasDragging)
        {
            ExecuteCommand(DragCompletedCommand);
        }

        InvalidateVisual();
    }

    private static void ExecuteCommand(ICommand? command)
    {
        if (command is not null && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 8.0 || height <= TrackInset * 2.0)
        {
            return;
        }

        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        (double top, double bottom, double centerX) = GetTrackGeometry(Bounds.Size);
        double trackLeft = centerX - TrackWidth / 2.0;
        double span = Math.Max(1.0, bottom - top);

        double renderValue = _isDragging && _dragVisualValue.HasValue ? _dragVisualValue.Value : Value;
        double thumbY = ValueToPosition(renderValue, Bounds.Size);
        double zeroY = ValueToPosition(0.0, Bounds.Size);

        IBrush wellBrush = ResolveBrush("BgGraphWell", Color.Parse("#0C101A"));
        IBrush borderBrush = ResolveBrush("BorderSubtle", Color.Parse("#1E293B"));
        IBrush tickBrush = ResolveBrush("BorderSubtleHover", Color.Parse("#334155"));
        IBrush textMuted = ResolveBrush("TextMuted", Color.Parse("#64748B"));
        IBrush accentCyan = ResolveBrush("AccentPrimary", Color.Parse("#00E5FF"));
        IBrush accentSecondary = ResolveBrush("AccentSecondary", Color.Parse("#0891B2"));
        IBrush thumbFill = IsEnabled
            ? ResolveBrush("TextPrimary", Color.Parse("#F8FAFC"))
            : textMuted;

        // 0 dB center notch
        context.DrawLine(new Pen(tickBrush, 1.0), new Point(centerX - 8.0, zeroY), new Point(centerX + 8.0, zeroY));

        // Recessed 4px vertical track
        var trackRect = new RoundedRect(new Rect(trackLeft, top, TrackWidth, span), TrackWidth / 2.0);
        context.DrawRectangle(wellBrush, new Pen(borderBrush, 1.0), trackRect);

        // Bipolar fill from 0 dB to thumb
        double fillTop = Math.Min(zeroY, thumbY);
        double fillBottom = Math.Max(zeroY, thumbY);
        double fillHeight = fillBottom - fillTop;
        if (fillHeight > 1.0)
        {
            IBrush activeBrush = IsEnabled
                ? new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0.5, 1.0, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.Parse("#00E5FF"), 0.0),
                        new GradientStop(Color.Parse("#0284C7"), 1.0),
                    },
                }
                : new SolidColorBrush(Color.Parse("#334155"));

            var fillRect = new RoundedRect(new Rect(trackLeft, fillTop, TrackWidth, fillHeight), TrackWidth / 2.0);
            context.DrawRectangle(activeBrush, null, fillRect);
        }

        // Thumb
        bool isHoveredOrActive = IsPointerOver || _isDragging;
        var thumbCenter = new Point(centerX, thumbY);
        if (isHoveredOrActive && IsEnabled)
        {
            context.DrawEllipse(
                new SolidColorBrush(Color.Parse("#1400E5FF")),
                new Pen(accentCyan, 1.5),
                thumbCenter,
                ThumbRadius + 2.0,
                ThumbRadius + 2.0);
        }

        IBrush thumbStroke = IsEnabled
            ? (isHoveredOrActive ? accentCyan : accentSecondary)
            : borderBrush;

        context.DrawEllipse(
            thumbFill,
            new Pen(thumbStroke, 1.8),
            thumbCenter,
            ThumbRadius,
            ThumbRadius);
    }

    private IBrush ResolveBrush(string key, Color fallback)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out object? obj) && obj is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
