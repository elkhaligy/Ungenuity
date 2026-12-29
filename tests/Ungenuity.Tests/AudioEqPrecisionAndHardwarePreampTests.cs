using System.Globalization;
using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Presentation.Services;
using Ungenuity.Presentation.ViewModels;

namespace Ungenuity.Tests;

public sealed class AudioEqPrecisionAndHardwarePreampTests
{
    [Fact]
    public void DbValueParser_ParsesRoundsClampsAndFormatsInvariantly()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

            Assert.True(DbValueParser.TryParse("+1.3 dB", -12.0, 12.0, out double p1));
            Assert.Equal(1.3, p1);
            Assert.Equal("+1.3 dB", DbValueParser.FormatSignedDb(p1));

            Assert.True(DbValueParser.TryParse("-2,7", -12.0, 12.0, out double p2));
            Assert.Equal(-2.7, p2);
            Assert.Equal("-2.7 dB", DbValueParser.FormatSignedDb(p2));

            Assert.True(DbValueParser.TryParse("9.5", -8.0, 8.0, out double clampedHigh));
            Assert.Equal(8.0, clampedHigh);

            Assert.True(DbValueParser.TryParse("-11.2 dB", -8.0, 8.0, out double clampedLow));
            Assert.Equal(-8.0, clampedLow);

            Assert.True(DbValueParser.TryParse("-0.04", -12.0, 12.0, out double zero));
            Assert.Equal(0.0, zero);
            Assert.Equal("+0.0 dB", DbValueParser.FormatSignedDb(zero));

            Assert.False(DbValueParser.TryParse("", -12.0, 12.0, out _));
            Assert.False(DbValueParser.TryParse("abc", -12.0, 12.0, out _));
            Assert.False(DbValueParser.TryParse("NaN", -12.0, 12.0, out _));
            Assert.False(DbValueParser.TryParse("Infinity", -12.0, 12.0, out _));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void SoftwareEq_Uses01DbNudgeAndEffectivePreampPrecision()
    {
        using var vm = CreateAudioEqVm(out _);
        vm.ManualPreampDb = -0.6;
        vm.Bands[0].GainDb = 1.3;
        vm.Bands[1].GainDb = -2.7;
        vm.Bands[2].GainDb = 0.1;

        Assert.Equal("-0.6 dB", vm.ManualPreampDisplay);
        Assert.Equal(-1.9, vm.EffectivePreampDb, precision: 6);
        Assert.Equal("-1.9 dB", vm.EffectivePreampDisplay);
        Assert.Equal("+1.3 dB", vm.Bands[0].GainLabel);
        Assert.Equal("-2.7 dB", vm.Bands[1].GainLabel);
        Assert.Equal("+0.1 dB", vm.Bands[2].GainLabel);

        vm.NudgePreampUpCommand.Execute(null);
        Assert.Equal(-0.5, vm.ManualPreampDb, precision: 6);

        vm.NudgePreampDownCommand.Execute(null);
        vm.NudgePreampDownCommand.Execute(null);
        Assert.Equal(-0.7, vm.ManualPreampDb, precision: 6);

        Assert.True(vm.TrySetManualPreampFromText("-1.4 dB"));
        Assert.Equal(-1.4, vm.ManualPreampDb, precision: 6);

        EqProfile snapshot = vm.ToEqProfile("Precision");
        Assert.Equal(-1.4, snapshot.PreampDb, precision: 6);
        Assert.Equal(1.3, snapshot.Bands[0].GainDb, precision: 6);
        Assert.Equal(-2.7, snapshot.Bands[1].GainDb, precision: 6);
        Assert.Equal(0.1, snapshot.Bands[2].GainDb, precision: 6);
    }

    [Fact]
    public async Task HardwareEqMode_LocksPreampWithoutLosingSavedSoftwarePreampValue()
    {
        using var vm = CreateAudioEqVm(out _);
        vm.ManualPreampDb = -2.3;
        Assert.True(vm.IsPreampEditable);
        Assert.False(vm.ShowShiftPeakToZeroButton);

        vm.IsHardwareEqModeActive = true;

        Assert.False(vm.IsPreampEditable);
        Assert.True(vm.ShowShiftPeakToZeroButton);
        Assert.Equal(
            "Preamp isn't supported in Hardware EQ mode. Keep bands at or below 0 dB to prevent distortion.",
            vm.HardwareEqPreampHint);
        Assert.Equal(-8.0, vm.ActiveBandMinGainDb);
        Assert.Equal(8.0, vm.ActiveBandMaxGainDb);
        Assert.Equal(0.0, vm.EffectivePreampDb);
        Assert.Equal("Locked · HW EQ", vm.PreampStatusBadgeText);
        Assert.False(vm.NudgePreampUpCommand.CanExecute(null));
        Assert.False(vm.NudgePreampDownCommand.CanExecute(null));
        Assert.False(vm.TrySetManualPreampFromText("1.5"));
        Assert.Equal(-2.3, vm.ManualPreampDb, precision: 6);

        // Reset Flat while in Hardware EQ mode must NOT wipe saved software preamp.
        vm.Bands[0].GainDb = 3.2;
        await vm.ResetFlatCommand.ExecuteAsync(null);
        Assert.Equal(0.0, vm.Bands[0].GainDb);
        Assert.Equal(-2.3, vm.ManualPreampDb, precision: 6);

        // Switching back to Software EQ restores full preamp interactivity and preserved value.
        vm.IsHardwareEqModeActive = false;
        Assert.True(vm.IsPreampEditable);
        Assert.False(vm.ShowShiftPeakToZeroButton);
        Assert.Equal(-12.0, vm.ActiveBandMinGainDb);
        Assert.Equal(12.0, vm.ActiveBandMaxGainDb);
        Assert.Equal(-2.3, vm.ManualPreampDb, precision: 6);
        Assert.Equal(-2.3, vm.EffectivePreampDb, precision: 6);
        Assert.True(vm.NudgePreampUpCommand.CanExecute(null));
    }

    [Fact]
    public async Task ShiftPeakToZero_NormalizesBandsAndReportsFloorClampingAtMinus8Db()
    {
        var hwSyncs = new List<EqProfile>();
        using var vm = CreateAudioEqVm(out _);
        vm.IsHardwareEqActiveProvider = () => true;
        vm.HardwareEqProfileSync = (profile, _) =>
        {
            hwSyncs.Add(profile);
            return Task.CompletedTask;
        };

        vm.IsHardwareEqModeActive = true;
        Assert.False(vm.CanShiftPeakToZero);

        // All bands <= 0 -> button stays disabled.
        vm.Bands[0].GainDb = -1.5;
        Assert.False(vm.CanShiftPeakToZero);

        // Peak at +3.2, no floor clamping.
        double[] noClamp = [3.2, 1.0, 0.0, -2.1, -3.5, 0.5, 1.7, -4.0, 2.3, 0.0];
        for (int i = 0; i < noClamp.Length; i++)
        {
            vm.Bands[i].SetGainSilently(noClamp[i]);
        }
        vm.Bands[0].GainDb = 3.2; // triggers notification
        Assert.True(vm.CanShiftPeakToZero);

        hwSyncs.Clear();
        await vm.ShiftPeakToZeroCommand.ExecuteAsync(null);

        Assert.Equal(0.0, vm.Bands[0].GainDb, precision: 6);
        Assert.Equal(-2.2, vm.Bands[1].GainDb, precision: 6);
        Assert.Equal(-7.2, vm.Bands[7].GainDb, precision: 6);
        Assert.False(vm.HasHardwareEqShiftStatusNote);
        Assert.False(vm.CanShiftPeakToZero);
        Assert.Single(hwSyncs);

        // Peak at +4.5 with two low bands that will hit -8.0 dB floor (-5.0 - 4.5 = -9.5, -4.0 - 4.5 = -8.5).
        foreach (EqBandViewModel band in vm.Bands)
        {
            band.SetGainSilently(0.0);
        }

        vm.Bands[0].SetGainSilently(4.5);
        vm.Bands[1].SetGainSilently(-5.0);
        vm.Bands[2].SetGainSilently(-4.0);
        vm.Bands[3].SetGainSilently(1.2);
        // SetGainSilently doesn't raise GainChanged, so nudge another band by a distinct value.
        vm.Bands[4].GainDb = -1.1;

        await vm.ShiftPeakToZeroCommand.ExecuteAsync(null);

        Assert.Equal(0.0, vm.Bands[0].GainDb, precision: 6);
        Assert.Equal(-8.0, vm.Bands[1].GainDb, precision: 6);
        Assert.Equal(-8.0, vm.Bands[2].GainDb, precision: 6);
        Assert.Equal(-3.3, vm.Bands[3].GainDb, precision: 6);
        Assert.Equal(-5.6, vm.Bands[4].GainDb, precision: 6);
        Assert.True(vm.HasHardwareEqShiftStatusNote);
        Assert.Equal("Normalized to 0.0 dB (2 bands reached the -8.0 dB limit).", vm.HardwareEqShiftStatusNote);

        // Singular floor-limit message when exactly 1 band reaches -8.0 dB.
        foreach (EqBandViewModel band in vm.Bands)
        {
            band.SetGainSilently(0.0);
        }

        vm.Bands[0].SetGainSilently(3.0);
        vm.Bands[1].SetGainSilently(-6.0);
        vm.Bands[2].GainDb = 0.5;

        await vm.ShiftPeakToZeroCommand.ExecuteAsync(null);

        Assert.Equal(0.0, vm.Bands[0].GainDb, precision: 6);
        Assert.Equal(-8.0, vm.Bands[1].GainDb, precision: 6);
        Assert.Equal(-2.5, vm.Bands[2].GainDb, precision: 6);
        Assert.True(vm.HasHardwareEqShiftStatusNote);
        Assert.Equal("Normalized to 0.0 dB (1 band reached the -8.0 dB limit).", vm.HardwareEqShiftStatusNote);
    }

    [Fact]
    public async Task HardwareEqDrag_DefersHidWritesUntilPointerReleaseAndDebouncesNonDragEdits()
    {
        var hwSyncs = new List<EqProfile>();
        using var vm = CreateAudioEqVm(
            out _,
            eqDebounceDelay: TimeSpan.FromMilliseconds(30),
            hardwareEqIdleDelay: TimeSpan.FromMilliseconds(120));

        vm.IsHardwareEqActiveProvider = () => true;
        vm.IsHardwareEqModeActive = true;
        vm.HardwareEqProfileSync = (profile, _) =>
        {
            hwSyncs.Add(profile);
            return Task.CompletedTask;
        };

        // Active drag: ZERO writes mid-drag even past idle delay.
        vm.BeginInteractiveDrag();
        vm.Bands[0].GainDb = 1.1;
        vm.Bands[0].GainDb = 2.2;
        vm.Bands[0].GainDb = 3.3;
        await Task.Delay(180);
        Assert.Empty(hwSyncs);

        // Release commits exactly ONCE with final value.
        vm.EndInteractiveDrag();
        await Task.Delay(60);
        Assert.Single(hwSyncs);
        Assert.Equal(3.3, hwSyncs[0].Bands[0].GainDb, precision: 6);

        // Non-drag keyboard/typed edits coalesce on idle delay (~120 ms).
        hwSyncs.Clear();
        Assert.True(vm.Bands[1].TrySetGainFromText("-1.7"));
        Assert.True(vm.Bands[1].TrySetGainFromText("-2.7"));
        await Task.Delay(40);
        Assert.Empty(hwSyncs);
        await Task.Delay(160);
        Assert.Single(hwSyncs);
        Assert.Equal(-2.7, hwSyncs[0].Bands[1].GainDb, precision: 6);
    }

    private static AudioEqViewModel CreateAudioEqVm(
        out StubDspWriter dspWriter,
        TimeSpan? eqDebounceDelay = null,
        TimeSpan? hardwareEqIdleDelay = null)
    {
        dspWriter = new StubDspWriter();
        var applier = new ProfileApplierService(dspWriter, new StubSpatialService());
        return new AudioEqViewModel(
            new StubEndpoints(),
            applier,
            new SyncDispatcher(),
            eqDebounceDelay ?? TimeSpan.Zero,
            hardwareEqIdleDelay);
    }

    private sealed class SyncDispatcher : IUiDispatcher
    {
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class StubEndpoints : IAudioEndpointService
    {
#pragma warning disable CS0067
        public event EventHandler<AudioVolumeChangedEventArgs>? EndpointVolumeChanged;
        public event EventHandler? EndpointsChanged;
#pragma warning restore CS0067
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public Task<IReadOnlyList<AudioEndpointInfo>> GetPlaybackEndpointsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([]);
        public Task<IReadOnlyList<AudioEndpointInfo>> GetCaptureEndpointsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AudioEndpointInfo>>([]);
        public Task<AudioEndpointInfo?> FindHeadsetPlaybackEndpointAsync(CancellationToken ct = default) => Task.FromResult<AudioEndpointInfo?>(null);
        public Task<AudioEndpointInfo?> FindHeadsetCaptureEndpointAsync(CancellationToken ct = default) => Task.FromResult<AudioEndpointInfo?>(null);
        public Task<float> GetMasterVolumeAsync(string id, CancellationToken ct = default) => Task.FromResult(1.0f);
        public Task SetMasterVolumeAsync(string id, float scalar, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> GetMuteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
        public Task SetMuteAsync(string id, bool muted, CancellationToken ct = default) => Task.CompletedTask;
        public float GetPeakLevel(string id) => 0f;
        public float GetHeadsetMicPeakLevel() => 0f;
        public void Dispose() { }
    }

    private sealed class StubDspWriter : IDspConfigWriter
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedEndpoints(AudioEndpointInfo? playbackEndpoint, AudioEndpointInfo? captureEndpoint) { }
        public void EnsureMasterConfigIncludes() { }
        public Task ApplyEqAsync(EqProfile eq, CancellationToken ct = default) => Task.CompletedTask;
        public Task ApplyPlaybackAsync(EqProfile eq, SpatialMode spatial = SpatialMode.Off, string? wav = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ApplyMicDspAsync(MicDspSettings mic, CancellationToken ct = default) => Task.CompletedTask;
        public Task ApplyProfileAsync(UserProfile profile, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubSpatialService : ISpatialAudioService
    {
        public void SetAudioTarget(HeadsetAudioTarget audioTarget) { }
        public void SetResolvedPlaybackEndpoint(AudioEndpointInfo? playbackEndpoint) { }
        public Task<SpatialMode> GetActiveModeAsync(CancellationToken ct = default) => Task.FromResult(SpatialMode.Off);
        public Task<SpatialSwitchResult> SetModeAsync(SpatialMode mode, CancellationToken ct = default) => Task.FromResult(new SpatialSwitchResult(true, mode, ExitCode: 0));
        public Task<IReadOnlyList<SpatialMode>> GetAvailableModesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SpatialMode>>([SpatialMode.Off]);
    }
}
