using System.Buffers.Binary;
using Ungenuity.Audio.Linux.Dsp;
using Ungenuity.Audio.Linux.Endpoints;
using Ungenuity.Audio.Linux.Process;
using Ungenuity.Core.Models;

namespace Ungenuity.Tests.LinuxAudio;

public sealed class PipeWireDspConfigWriterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "UngenuityTests",
        $"PipeWireDsp_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PlaybackPipeline_WritesStandaloneConfigWithAutoHeadroomPreampAndSkipsRestartWhenUnchanged()
    {
        string pwDumpJson = """
            [
              {
                "id": 51,
                "type": "PipeWire:Interface:Node",
                "info": { "props": { "media.class": "Audio/Sink", "node.name": "hw.cloud3.sink" } }
              },
              {
                "id": 91,
                "type": "PipeWire:Interface:Node",
                "info": { "props": { "media.class": "Audio/Sink", "node.name": "ungenuity.playback.eq" } }
              }
            ]
            """;

        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (_, _) => new LinuxProcessResult(0, pwDumpJson, string.Empty),
        };

        using var endpointService = new PipeWireEndpointService(runner, HeadsetAudioTarget.Cloud3Wired, enableMonitoring: false);
        using var writer = new PipeWireDspConfigWriter(runner, endpointService, _tempDir);
        writer.SetAudioTarget(HeadsetAudioTarget.Cloud3Wired);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        var eqProfile = new EqProfile(
            Name: "Test EQ",
            PreampDb: -1.0,
            Bands:
            [
                new EqBand(32, -2.0),
                new EqBand(64, 0.0),
                new EqBand(125, 0.0),
                new EqBand(250, 0.0),
                new EqBand(500, 0.0),
                new EqBand(1000, 4.5),
                new EqBand(2000, 0.0),
                new EqBand(4000, 3.0),
                new EqBand(8000, 0.0),
                new EqBand(16000, 1.5),
            ]);

        await writer.ApplyPlaybackAsync(eqProfile);

        Assert.True(File.Exists(writer.PlaybackConfigPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        string config = await File.ReadAllTextAsync(writer.PlaybackConfigPath);
        Assert.Contains("context.properties", config);
        Assert.Contains("context.spa-libs", config);
        Assert.Contains("libpipewire-module-rt", config);
        Assert.Contains("libpipewire-module-protocol-native", config);
        Assert.Contains("libpipewire-module-client-node", config);
        Assert.Contains("libpipewire-module-adapter", config);
        Assert.Contains("libpipewire-module-filter-chain", config);
        Assert.Contains("\"Gain\" = -5.5", config); // -1.0 - max(0, 4.5) = -5.5
        Assert.Contains("label   = bq_peaking", config);
        Assert.Contains("\"Freq\" = 32", config);
        Assert.Contains("\"Freq\" = 1000", config);
        Assert.Contains("\"Freq\" = 4000", config);
        Assert.Contains("\"Freq\" = 16000", config);
        Assert.Contains("\"Q\"    = 1.41", config);
        Assert.Contains("media.class    = Audio/Sink", config);
        Assert.Contains("node.name      = \"ungenuity.playback.eq\"", config);
        Assert.Contains("target.object  = \"hw.cloud3.sink\"", config);
        Assert.Contains("node.passive   = true", config);

        Assert.Single(runner.StartedProcesses);
        Assert.Equal(["-c", writer.PlaybackConfigPath], runner.StartedProcesses[0].Arguments);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "91"]));

        // Applying identical EQ while process is still running must NOT restart the process.
        await writer.ApplyPlaybackAsync(eqProfile);
        Assert.Single(runner.StartedProcesses);

        // If the process exited externally, applying again MUST restart it.
        runner.StartedProcesses[0].HasExited = true;
        await writer.ApplyPlaybackAsync(eqProfile);
        Assert.Equal(2, runner.StartedProcesses.Count);

        // Bypass (flat EQ + SpatialMode.Off) stops child process and restores hardware default sink.
        await writer.ApplyPlaybackAsync(EqProfile.CreateFlat(), SpatialMode.Off);
        Assert.True(runner.StartedProcesses[1].HasExited);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "51"]));
    }

    [Fact]
    public void BuildPlaybackConfigContent_Supports14ChannelHeSuViAnd2ChannelStereoIrAndSkipsInvalidWav()
    {
        string wav14Path = Path.Combine(_tempDir, "hesuvi-14ch.wav");
        string wav2Path = Path.Combine(_tempDir, "stereo-ir-2ch.wav");
        string wav6Path = Path.Combine(_tempDir, "unsupported-6ch.wav");
        WriteMinimalWav(wav14Path, channels: 14);
        WriteMinimalWav(wav2Path, channels: 2);
        WriteMinimalWav(wav6Path, channels: 6);

        var runner = new FakeLinuxProcessRunner();
        using var writer = new PipeWireDspConfigWriter(runner, configDirectoryOverride: _tempDir);

        var nonFlatEq = new EqProfile("Boost", 0.0, [new EqBand(1000, 2.0)]);

        string? hesuviConfig = writer.BuildPlaybackConfigContent(nonFlatEq, SpatialMode.HeSuVi, wav14Path);
        Assert.NotNull(hesuviConfig);
        Assert.Contains("audio.channels = 8", hesuviConfig);
        Assert.Contains("audio.position = [ FL FR FC LFE RL RR SL SR ]", hesuviConfig);
        Assert.Contains("convFL_L", hesuviConfig);
        Assert.Contains("convFC_R", hesuviConfig);
        Assert.Contains("channel  = 0", hesuviConfig);
        Assert.Contains("channel  = 13", hesuviConfig);
        Assert.Contains("mixL", hesuviConfig);
        Assert.Contains("mixR", hesuviConfig);
        Assert.Contains("copyLFE:Out", hesuviConfig);
        Assert.Contains("eq_L_preamp", hesuviConfig);
        Assert.Contains("eq_R_band_0", hesuviConfig);

        string? stereoIrConfig = writer.BuildPlaybackConfigContent(EqProfile.CreateFlat(), SpatialMode.HeSuVi, wav2Path);
        Assert.NotNull(stereoIrConfig);
        Assert.Contains("audio.channels = 2", stereoIrConfig);
        Assert.Contains("conv_L", stereoIrConfig);
        Assert.Contains("conv_R", stereoIrConfig);
        Assert.Contains("channel  = 0", stereoIrConfig);
        Assert.Contains("channel  = 1", stereoIrConfig);
        Assert.DoesNotContain("eq_L_preamp", stereoIrConfig);

        // Unsupported channel count or missing file with flat EQ returns null (stops DSP).
        Assert.Null(writer.BuildPlaybackConfigContent(EqProfile.CreateFlat(), SpatialMode.HeSuVi, wav6Path));
        Assert.Null(writer.BuildPlaybackConfigContent(EqProfile.CreateFlat(), SpatialMode.HeSuVi, Path.Combine(_tempDir, "missing.wav")));
    }

    [Fact]
    public async Task MicPipeline_EnforcesStrictStageOrder_SkipsMissingRnNoise_AndStopsOnBypassAndDispose()
    {
        Directory.CreateDirectory(_tempDir);
        string fakeSo = Path.Combine(_tempDir, "librnnoise_ladspa.so");
        await File.WriteAllTextAsync(fakeSo, string.Empty);

        var runner = new FakeLinuxProcessRunner();
        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            configuredRnNoisePath: fakeSo);
        writer.SetResolvedEndpoints(
            playbackEndpoint: null,
            captureEndpoint: new AudioEndpointInfo("hw.cloud3.mic", "HyperX Cloud III Mic", IsDefault: true));

        var fullMicSettings = new MicDspSettings(
            RnNoiseEnabled: true,
            HighPassEnabled: true,
            HighPassHz: 95.0,
            LowGainDb: -1.5,
            MidGainDb: 2.0,
            HighGainDb: 1.0,
            GainDb: 3.0);

        await writer.ApplyMicDspAsync(fullMicSettings);
        string config = await File.ReadAllTextAsync(writer.MicConfigPath);

        int idxRnnoise = config.IndexOf("name    = rnnoise", StringComparison.Ordinal);
        int idxHpf = config.IndexOf("name    = mic_hpf", StringComparison.Ordinal);
        int idxLow = config.IndexOf("name    = mic_eq_low", StringComparison.Ordinal);
        int idxMid = config.IndexOf("name    = mic_eq_mid", StringComparison.Ordinal);
        int idxHigh = config.IndexOf("name    = mic_eq_high", StringComparison.Ordinal);
        int idxPreamp = config.IndexOf("name    = mic_preamp", StringComparison.Ordinal);

        Assert.True(idxRnnoise > 0);
        Assert.True(idxRnnoise < idxHpf);
        Assert.True(idxHpf < idxLow);
        Assert.True(idxLow < idxMid);
        Assert.True(idxMid < idxHigh);
        Assert.True(idxHigh < idxPreamp);

        Assert.Contains("\"VAD Threshold (%)\" = 50", config);
        Assert.Contains("label   = noise_suppressor_mono", config);
        Assert.Contains("rnnoise:Output\" input = \"mic_hpf:In", config);
        Assert.Contains("inputs  = [ \"rnnoise:Input\" ]", config);
        Assert.Contains("outputs = [ \"mic_preamp:Out\" ]", config);
        Assert.Contains("audio.rate     = 48000", config);
        Assert.Contains("media.class      = Audio/Source", config);
        Assert.Contains("target.object  = \"hw.cloud3.mic\"", config);

        // When RNNoise .so is missing, omit RNNoise stage cleanly without throwing.
        string? noRnNoiseConfig = writer.BuildMicConfigContent(fullMicSettings, rnNoisePluginPath: null);
        Assert.NotNull(noRnNoiseConfig);
        Assert.DoesNotContain("noise_suppressor_mono", noRnNoiseConfig);
        Assert.Contains("inputs  = [ \"mic_hpf:In\" ]", noRnNoiseConfig);

        // Disabling mic DSP terminates the child process.
        await writer.ApplyMicDspAsync(MicDspSettings.Default);
        Assert.Single(runner.StartedProcesses);
        Assert.True(runner.StartedProcesses[0].HasExited);

        // Start both playback & mic and verify Dispose() terminates both cleanly.
        await writer.ApplyPlaybackAsync(new EqProfile("EQ", 0.0, [new EqBand(1000, 3.0)]));
        await writer.ApplyMicDspAsync(fullMicSettings);
        Assert.Equal(3, runner.StartedProcesses.Count);
        Assert.False(runner.StartedProcesses[1].HasExited);
        Assert.False(runner.StartedProcesses[2].HasExited);

        writer.Dispose();
        Assert.True(runner.StartedProcesses[1].HasExited);
        Assert.True(runner.StartedProcesses[2].HasExited);
    }

    private static void WriteMinimalWav(string path, ushort channels)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] wav = new byte[44];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), 36);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), 48000);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), (uint)(48000 * channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), 0);
        File.WriteAllBytes(path, wav);
    }
}
