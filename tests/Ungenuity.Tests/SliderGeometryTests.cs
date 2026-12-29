using Avalonia;
using Ungenuity.App.Avalonia.Controls;

namespace Ungenuity.Tests;

public sealed class SliderGeometryTests
{
    [Theory]
    [InlineData(180.0, 30.0)]
    [InlineData(320.0, 30.0)]
    [InlineData(480.0, 28.0)]
    public void PrecisionSlider_Discrete0To5_RoundTripsWithinHalfPixel(double width, double height)
    {
        var slider = new PrecisionSlider
        {
            Minimum = 0.0,
            Maximum = 5.0,
            TickFrequency = 1.0,
            IsSnapToTickEnabled = true,
            IsBipolar = false,
            ShowDetentTicks = true,
            DetentStepCount = 5,
        };

        var bounds = new Size(width, height);
        (_, _, double trackY) = slider.GetTrackGeometry(bounds);

        foreach (double value in new[] { 0.0, 1.0, 2.0, 3.0, 4.0, 5.0 })
        {
            Point pt = slider.ValueToPoint(value, bounds);
            double roundTrippedValue = slider.PositionToValue(pt, bounds);
            double roundTrippedPos = slider.ValueToPosition(roundTrippedValue, bounds);

            Assert.Equal(value, roundTrippedValue, precision: 6);
            Assert.True(Math.Abs(roundTrippedPos - pt.X) <= 0.5, $"Pixel drift {Math.Abs(roundTrippedPos - pt.X)}px at value {value}");
            Assert.Equal(trackY, pt.Y);
        }

        // Exact midpoint (2.5) unsnapped maps within 0.5px
        double midX = slider.ValueToPosition(2.5, bounds);
        double unsnappedMid = slider.PositionToValue(new Point(midX, trackY), bounds, applySnap: false);
        Assert.Equal(2.5, unsnappedMid, precision: 6);
        Assert.True(Math.Abs(slider.ValueToPosition(unsnappedMid, bounds) - midX) <= 0.5);

        // Out-of-bounds clamping
        Assert.Equal(0.0, slider.PositionToValue(new Point(-25.0, trackY), bounds));
        Assert.Equal(5.0, slider.PositionToValue(new Point(width + 25.0, trackY), bounds));
    }

    [Theory]
    [InlineData(200.0, 30.0)]
    [InlineData(340.0, 30.0)]
    [InlineData(520.0, 28.0)]
    public void PrecisionSlider_Bipolar6Db_RoundTripsMinCenterAndMaxWithinHalfPixel(double width, double height)
    {
        var slider = new PrecisionSlider
        {
            Minimum = -6.0,
            Maximum = 6.0,
            ZeroValue = 0.0,
            TickFrequency = 1.0,
            IsSnapToTickEnabled = true,
            IsBipolar = true,
            ShowDetentTicks = true,
            DetentStepCount = 12,
        };

        var bounds = new Size(width, height);
        (double trackStart, double trackEnd, double trackY) = slider.GetTrackGeometry(bounds);

        // Min (-6), Center (0), Intermediate (+2), Max (+6)
        foreach (double value in new[] { -6.0, -3.0, 0.0, 2.0, 6.0 })
        {
            Point pt = slider.ValueToPoint(value, bounds);
            double roundTrippedValue = slider.PositionToValue(pt, bounds);
            double roundTrippedPos = slider.ValueToPosition(roundTrippedValue, bounds);

            Assert.Equal(value, roundTrippedValue, precision: 6);
            Assert.True(Math.Abs(roundTrippedPos - pt.X) <= 0.5);
        }

        Assert.Equal(trackStart, slider.ValueToPosition(-6.0, bounds), precision: 6);
        Assert.Equal((trackStart + trackEnd) / 2.0, slider.ValueToPosition(0.0, bounds), precision: 6);
        Assert.Equal(trackEnd, slider.ValueToPosition(6.0, bounds), precision: 6);

        // Snapping near +2.3 dB -> +2.0 dB
        double nearTwoX = slider.ValueToPosition(2.3, bounds);
        Assert.Equal(2.0, slider.PositionToValue(new Point(nearTwoX, trackY), bounds));
    }

    [Theory]
    [InlineData(36.0, 120.0)]
    [InlineData(36.0, 150.0)]
    [InlineData(40.0, 200.0)]
    public void VerticalEqSlider_RoundTripsMinCenterAndMaxWithinHalfPixel(double width, double height)
    {
        var slider = new VerticalEqSlider();
        var bounds = new Size(width, height);
        (double trackTop, double trackBottom, double centerX) = slider.GetTrackGeometry(bounds);

        foreach (double value in new[] { -12.0, -3.0, 0.0, 2.5, 5.0, 12.0 })
        {
            Point pt = slider.ValueToPoint(value, bounds);
            double roundTrippedValue = slider.PositionToValue(pt, bounds);
            double roundTrippedPos = slider.ValueToPosition(roundTrippedValue, bounds);

            Assert.Equal(value, roundTrippedValue, precision: 6);
            Assert.True(Math.Abs(roundTrippedPos - pt.Y) <= 0.5, $"Pixel drift {Math.Abs(roundTrippedPos - pt.Y)}px at value {value}");
            Assert.Equal(centerX, pt.X);
        }

        // Top is +12 dB, center is 0 dB, bottom is -12 dB
        Assert.Equal(trackTop, slider.ValueToPosition(12.0, bounds), precision: 6);
        Assert.Equal((trackTop + trackBottom) / 2.0, slider.ValueToPosition(0.0, bounds), precision: 6);
        Assert.Equal(trackBottom, slider.ValueToPosition(-12.0, bounds), precision: 6);

        // Smooth 0.1 dB precision defaults (no tick snapping, no visual tick marks)
        Assert.False(slider.IsSnapToTickEnabled);
        Assert.Equal(Avalonia.Controls.TickPlacement.None, slider.TickPlacement);
        Assert.Equal(0.1, slider.SmallChange, precision: 6);
        Assert.Equal(1.0, slider.LargeChange, precision: 6);

        // Quantizing to 0.1 dB steps (3.6 stays 3.6, not snapped to 3.5)
        double pos36 = slider.ValueToPosition(3.6, bounds);
        Assert.Equal(3.6, slider.PositionToValue(new Point(centerX, pos36), bounds), precision: 6);

        double posNeg27 = slider.ValueToPosition(-2.7, bounds);
        Assert.Equal(-2.7, slider.PositionToValue(new Point(centerX, posNeg27), bounds), precision: 6);

        // Out-of-bounds clamping
        Assert.Equal(12.0, slider.PositionToValue(new Point(centerX, -20.0), bounds));
        Assert.Equal(-12.0, slider.PositionToValue(new Point(centerX, height + 20.0), bounds));
    }

    [Fact]
    public void PrecisionSlider_PreampMode_QuantizesTo01DbWithoutSnappingToTicks()
    {
        var slider = new PrecisionSlider
        {
            Minimum = -12.0,
            Maximum = 12.0,
            ZeroValue = 0.0,
            IsBipolar = true,
            ShowDetentTicks = false,
            IsSnapToTickEnabled = false,
            SmallChange = 0.1,
            LargeChange = 1.0,
            QuantizeToSmallChange = true,
            DoubleClickResetsToZero = true,
        };

        Assert.Equal(1.3, slider.SnapValue(1.26), precision: 6);
        Assert.Equal(-2.7, slider.SnapValue(-2.74), precision: 6);
        Assert.Equal(0.0, slider.SnapValue(-0.01), precision: 6);
        Assert.Equal(-12.0, slider.SnapValue(-15.0), precision: 6);
        Assert.Equal(12.0, slider.SnapValue(15.0), precision: 6);
    }

    [Theory]
    [InlineData(-12.0, 12.0, 48.0)]
    [InlineData(-12.0, 12.0, 72.0)]
    [InlineData(-12.0, 12.0, 96.0)]
    [InlineData(-12.0, 12.0, 140.0)]
    [InlineData(-12.0, 12.0, 200.0)]
    [InlineData(-8.0, 8.0, 48.0)]
    [InlineData(-8.0, 8.0, 72.0)]
    [InlineData(-8.0, 8.0, 96.0)]
    [InlineData(-8.0, 8.0, 140.0)]
    [InlineData(-8.0, 8.0, 200.0)]
    public void VerticalEqSlider_ThumbAndTrackStayStrictlyInsideBoundsAtExtremes(double minDb, double maxDb, double height)
    {
        var slider = new VerticalEqSlider
        {
            Minimum = minDb,
            Maximum = maxDb,
        };

        var bounds = new Size(36.0, height);
        (double trackTop, double trackBottom, _) = slider.GetTrackGeometry(bounds);

        Assert.True(slider.ClipToBounds);
        Assert.True(trackTop >= VerticalEqSlider.ThumbRadius + 2.0, $"trackTop={trackTop} too small for thumb clearance");
        Assert.True(height - trackBottom >= VerticalEqSlider.ThumbRadius + 2.0, $"bottom clearance={height - trackBottom} too small");

        double topY = slider.ValueToPosition(maxDb, bounds);
        double bottomY = slider.ValueToPosition(minDb, bounds);
        double outerThumbRadius = VerticalEqSlider.ThumbRadius + 2.0;

        Assert.True(topY - outerThumbRadius >= 0.0, $"Top thumb edge {topY - outerThumbRadius} overflows top bound");
        Assert.True(bottomY + outerThumbRadius <= height, $"Bottom thumb edge {bottomY + outerThumbRadius} overflows height {height}");
    }
}
