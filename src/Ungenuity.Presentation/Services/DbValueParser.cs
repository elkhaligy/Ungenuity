using System.Globalization;

namespace Ungenuity.Presentation.Services;

/// <summary>
/// Culture-safe parser and formatter for 0.1 dB EQ band and preamp values.
/// </summary>
public static class DbValueParser
{
    private const double ZeroEpsilon = 1e-9;

    public static double NormalizeDb(double value, double minDb, double maxDb)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 0.0;
        }

        double clamped = Math.Clamp(value, minDb, maxDb);
        double rounded = Math.Round(clamped, 1, MidpointRounding.AwayFromZero);
        rounded = Math.Clamp(rounded, minDb, maxDb);
        return Math.Abs(rounded) < ZeroEpsilon ? 0.0 : rounded;
    }

    public static string FormatSignedDb(double value)
    {
        double normalized = Math.Abs(value) < ZeroEpsilon ? 0.0 : Math.Round(value, 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(normalized) < ZeroEpsilon)
        {
            normalized = 0.0;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(normalized >= 0.0 ? "+" : string.Empty)}{normalized:F1} dB");
    }

    public static bool TryParse(string? rawText, double minDb, double maxDb, out double parsedDb)
    {
        parsedDb = 0.0;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        string text = rawText.Trim();
        if (text.EndsWith("dB", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^2].TrimEnd();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // Accept European comma decimals smoothly when no period is present.
        if (text.Contains(',', StringComparison.Ordinal) && !text.Contains('.', StringComparison.Ordinal))
        {
            text = text.Replace(',', '.');
        }

        const NumberStyles Styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!double.TryParse(text, Styles, CultureInfo.InvariantCulture, out double raw))
        {
            return false;
        }

        if (double.IsNaN(raw) || double.IsInfinity(raw))
        {
            return false;
        }

        parsedDb = NormalizeDb(raw, minDb, maxDb);
        return true;
    }
}
