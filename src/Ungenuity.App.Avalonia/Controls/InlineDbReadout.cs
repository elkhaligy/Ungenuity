using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Ungenuity.Presentation.Services;

namespace Ungenuity.App.Avalonia.Controls;

/// <summary>
/// Click-to-edit inline dB readout control used for EQ bands and preamp.
/// Commits on Enter or focus loss, cancels cleanly on Escape, and clamps to [Minimum, Maximum].
/// </summary>
[PseudoClasses(":editing", ":accent")]
[TemplatePart("PART_DisplayBorder", typeof(Border))]
[TemplatePart("PART_EditBox", typeof(TextBox))]
public sealed class InlineDbReadout : TemplatedControl
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<InlineDbReadout, double>(
            nameof(Value),
            defaultValue: 0.0,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> DisplayTextProperty =
        AvaloniaProperty.Register<InlineDbReadout, string>(nameof(DisplayText), "+0.0 dB");

    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<InlineDbReadout, double>(nameof(Minimum), -12.0);

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<InlineDbReadout, double>(nameof(Maximum), 12.0);

    public static readonly StyledProperty<bool> IsAccentProperty =
        AvaloniaProperty.Register<InlineDbReadout, bool>(nameof(IsAccent));

    private Border? _displayBorder;
    private TextBox? _editBox;
    private bool _isEditing;
    private bool _cancelRequested;

    static InlineDbReadout()
    {
        IsAccentProperty.Changed.AddClassHandler<InlineDbReadout>(
            (control, e) => control.PseudoClasses.Set(":accent", e.GetNewValue<bool>()));
        IsEnabledProperty.Changed.AddClassHandler<InlineDbReadout>(
            (control, e) =>
            {
                if (!e.GetNewValue<bool>() && control._isEditing)
                {
                    control.ExitEditMode(commit: false);
                }
            });
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string DisplayText
    {
        get => GetValue(DisplayTextProperty);
        set => SetValue(DisplayTextProperty, value);
    }

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool IsAccent
    {
        get => GetValue(IsAccentProperty);
        set => SetValue(IsAccentProperty, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        if (_displayBorder is not null)
        {
            _displayBorder.PointerPressed -= OnDisplayPointerPressed;
        }

        if (_editBox is not null)
        {
            _editBox.KeyDown -= OnEditBoxKeyDown;
            _editBox.LostFocus -= OnEditBoxLostFocus;
        }

        _displayBorder = e.NameScope.Find<Border>("PART_DisplayBorder");
        _editBox = e.NameScope.Find<TextBox>("PART_EditBox");

        if (_displayBorder is not null)
        {
            _displayBorder.PointerPressed += OnDisplayPointerPressed;
        }

        if (_editBox is not null)
        {
            _editBox.KeyDown += OnEditBoxKeyDown;
            _editBox.LostFocus += OnEditBoxLostFocus;
        }

        PseudoClasses.Set(":accent", IsAccent);
        PseudoClasses.Set(":editing", false);
    }

    private void OnDisplayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        EnterEditMode();
        e.Handled = true;
    }

    private void EnterEditMode()
    {
        if (_isEditing || _editBox is null || !IsEnabled)
        {
            return;
        }

        _isEditing = true;
        _cancelRequested = false;
        _editBox.Text = Value.ToString("0.0", CultureInfo.InvariantCulture);
        PseudoClasses.Set(":editing", true);

        Dispatcher.UIThread.Post(() =>
        {
            if (_isEditing && _editBox is not null)
            {
                _editBox.Focus();
                _editBox.SelectAll();
            }
        }, DispatcherPriority.Input);
    }

    private void OnEditBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ExitEditMode(commit: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _cancelRequested = true;
            ExitEditMode(commit: false);
            e.Handled = true;
        }
    }

    private void OnEditBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (!_isEditing)
        {
            return;
        }

        ExitEditMode(commit: !_cancelRequested);
    }

    private void ExitEditMode(bool commit)
    {
        if (!_isEditing)
        {
            return;
        }

        _isEditing = false;
        bool shouldCommit = commit && !_cancelRequested;
        _cancelRequested = false;

        if (shouldCommit && _editBox is not null &&
            DbValueParser.TryParse(_editBox.Text, Minimum, Maximum, out double parsed))
        {
            SetCurrentValue(ValueProperty, parsed);
        }

        PseudoClasses.Set(":editing", false);
    }
}
