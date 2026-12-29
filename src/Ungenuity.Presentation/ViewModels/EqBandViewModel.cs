using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Globalization;
using Ungenuity.Presentation.Services;

namespace Ungenuity.Presentation.ViewModels;

public sealed partial class EqBandViewModel : ObservableObject
{
    public const double DefaultMinGainDb = -12.0;
    public const double DefaultMaxGainDb = 12.0;

    private bool _suppressChangeNotifications;

    public EqBandViewModel(
        double frequencyHz,
        double initialGainDb = 0.0,
        IRelayCommand? beginDragCommand = null,
        IRelayCommand? endDragCommand = null)
    {
        FrequencyHz = frequencyHz;
        BeginDragCommand = beginDragCommand;
        EndDragCommand = endDragCommand;
        FrequencyLabel = frequencyHz >= 1000.0
            ? string.Create(CultureInfo.InvariantCulture, $"{frequencyHz / 1000.0:0.#} kHz")
            : string.Create(CultureInfo.InvariantCulture, $"{frequencyHz:0} Hz");
        ShortFrequencyLabel = frequencyHz >= 1000.0
            ? string.Create(CultureInfo.InvariantCulture, $"{frequencyHz / 1000.0:0.#}k")
            : string.Create(CultureInfo.InvariantCulture, $"{frequencyHz:0}");
        GainDb = DbValueParser.NormalizeDb(initialGainDb, DefaultMinGainDb, DefaultMaxGainDb);
    }

    public double FrequencyHz { get; }

    public string FrequencyLabel { get; }

    public string ShortFrequencyLabel { get; }

    public IRelayCommand? BeginDragCommand { get; }

    public IRelayCommand? EndDragCommand { get; }

    [ObservableProperty]
    public partial double MinGainDb { get; set; } = DefaultMinGainDb;

    [ObservableProperty]
    public partial double MaxGainDb { get; set; } = DefaultMaxGainDb;

    [ObservableProperty]
    public partial double GainDb { get; set; }

    public string GainLabel => DbValueParser.FormatSignedDb(GainDb);

    public event EventHandler? GainChanged;

    internal void SetGainRange(double minDb, double maxDb)
    {
        MinGainDb = minDb;
        MaxGainDb = maxDb;
    }

    public void SetGainSilently(double gainDb)
    {
        _suppressChangeNotifications = true;
        try
        {
            double normalized = DbValueParser.NormalizeDb(gainDb, DefaultMinGainDb, DefaultMaxGainDb);
            if (Math.Abs(GainDb - normalized) <= 1e-9)
            {
                OnPropertyChanged(nameof(GainLabel));
                return;
            }

            GainDb = normalized;
        }
        finally
        {
            _suppressChangeNotifications = false;
        }
    }

    public bool TrySetGainFromText(string? text)
    {
        if (!DbValueParser.TryParse(text, MinGainDb, MaxGainDb, out double parsed))
        {
            return false;
        }

        GainDb = parsed;
        return true;
    }

    partial void OnGainDbChanged(double value)
    {
        double normalized = _suppressChangeNotifications
            ? DbValueParser.NormalizeDb(value, DefaultMinGainDb, DefaultMaxGainDb)
            : DbValueParser.NormalizeDb(value, MinGainDb, MaxGainDb);
        if (Math.Abs(normalized - value) > 1e-6)
        {
            GainDb = normalized;
            return;
        }

        OnPropertyChanged(nameof(GainLabel));

        if (!_suppressChangeNotifications)
        {
            GainChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
