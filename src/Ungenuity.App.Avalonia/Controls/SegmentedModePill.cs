using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Ungenuity.App.Avalonia.Controls;

/// <summary>
/// 3-state (or N-state) segmented pill selector with >= 46px hit targets and recessed #0C101A track.
/// </summary>
public sealed class SegmentedModePill : ListBox
{
    public static readonly StyledProperty<bool> UseSolidAccentProperty =
        AvaloniaProperty.Register<SegmentedModePill, bool>(nameof(UseSolidAccent));

    public static readonly StyledProperty<IValueConverter?> ItemIconConverterProperty =
        AvaloniaProperty.Register<SegmentedModePill, IValueConverter?>(nameof(ItemIconConverter));

    public bool UseSolidAccent
    {
        get => GetValue(UseSolidAccentProperty);
        set => SetValue(UseSolidAccentProperty, value);
    }

    public IValueConverter? ItemIconConverter
    {
        get => GetValue(ItemIconConverterProperty);
        set => SetValue(ItemIconConverterProperty, value);
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        new SegmentedModeItem();

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey) =>
        NeedsContainer<SegmentedModeItem>(item, out recycleKey);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);

        if (container is SegmentedModeItem segment && ItemIconConverter is { } converter)
        {
            segment.IconData = converter.Convert(item, typeof(Geometry), parameter: null, CultureInfo.InvariantCulture) as Geometry;
        }
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        base.ClearContainerForItemOverride(container);

        if (container is SegmentedModeItem segment && ItemIconConverter is not null)
        {
            segment.ClearValue(SegmentedModeItem.IconDataProperty);
        }
    }
}

/// <summary>
/// Individual segment inside a <see cref="SegmentedModePill"/>.
/// </summary>
[PseudoClasses(":preview-hover", ":solid")]
public sealed class SegmentedModeItem : ListBoxItem
{
    public static readonly StyledProperty<Geometry?> IconDataProperty =
        AvaloniaProperty.Register<SegmentedModeItem, Geometry?>(nameof(IconData));

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<SegmentedModeItem, string?>(nameof(Label));

    public static readonly StyledProperty<bool> ForceHoverPreviewProperty =
        AvaloniaProperty.Register<SegmentedModeItem, bool>(nameof(ForceHoverPreview));

    public static readonly StyledProperty<bool> UseSolidAccentProperty =
        AvaloniaProperty.Register<SegmentedModeItem, bool>(nameof(UseSolidAccent));

    static SegmentedModeItem()
    {
        ForceHoverPreviewProperty.Changed.AddClassHandler<SegmentedModeItem>((x, e) =>
            x.PseudoClasses.Set(":preview-hover", e.GetNewValue<bool>()));
        UseSolidAccentProperty.Changed.AddClassHandler<SegmentedModeItem>((x, e) =>
            x.PseudoClasses.Set(":solid", e.GetNewValue<bool>()));
    }

    public Geometry? IconData
    {
        get => GetValue(IconDataProperty);
        set => SetValue(IconDataProperty, value);
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public bool ForceHoverPreview
    {
        get => GetValue(ForceHoverPreviewProperty);
        set => SetValue(ForceHoverPreviewProperty, value);
    }

    public bool UseSolidAccent
    {
        get => GetValue(UseSolidAccentProperty);
        set => SetValue(UseSolidAccentProperty, value);
    }
}
