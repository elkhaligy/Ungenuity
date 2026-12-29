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
        using var writer = new PipeWireDspConfigWriter(
            runner,
            endpointService,
            _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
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
        for (int i = 0; i < EqProfile.ExpectedBandCount; i++)
        {
            Assert.Contains($"name    = eq_band_{i}", config);
        }
        Assert.Contains("\"Gain\" = 0.0", config);
        Assert.Contains("media.class    = Audio/Sink", config);
        Assert.Contains("node.name      = \"ungenuity.playback.eq\"", config);
        Assert.Contains("target.object  = \"hw.cloud3.sink\"", config);
        Assert.Contains("node.passive   = true", config);

        Assert.Single(runner.StartedProcesses);
        Assert.Equal(["-c", writer.PlaybackConfigPath], runner.StartedProcesses[0].Arguments);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "91"]));

        // Applying identical EQ while process is still running must NOT restart the process or call pw-cli.
        await writer.ApplyPlaybackAsync(eqProfile);
        Assert.Single(runner.StartedProcesses);
        Assert.DoesNotContain(runner.ExecutedCommands, c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));

        // If the process exited externally, applying again MUST restart it.
        runner.StartedProcesses[0].HasExited = true;
        await writer.ApplyPlaybackAsync(eqProfile);
        Assert.Equal(2, runner.StartedProcesses.Count);

        // Bypass (flat EQ + SpatialMode.Off) while running pushes 0.0 live via pw-cli WITHOUT restarting pipewire -c,
        // and still persists the updated flat config on disk.
        await writer.ApplyPlaybackAsync(EqProfile.CreateFlat(), SpatialMode.Off);
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.False(runner.StartedProcesses[1].HasExited);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("pw-cli", StringComparison.Ordinal) &&
            c.Arguments.Count == 4 &&
            c.Arguments[0] == "s" &&
            c.Arguments[1] == "91" &&
            c.Arguments[2] == "Props" &&
            c.Arguments[3].Contains("\"eq_preamp:Gain\" 0.0", StringComparison.Ordinal) &&
            c.Arguments[3].Contains("\"eq_band_0:Gain\" 0.0", StringComparison.Ordinal) &&
            c.Arguments[3].Contains("\"eq_band_9:Gain\" 0.0", StringComparison.Ordinal));

        string bypassedConfig = await File.ReadAllTextAsync(writer.PlaybackConfigPath);
        Assert.DoesNotContain("\"Gain\" = -5.5", bypassedConfig);
        Assert.Contains("\"Gain\" = 0.0", bypassedConfig);

        // Dispose stops the child process and restores hardware default sink.
        writer.Dispose();
        Assert.True(runner.StartedProcesses[1].HasExited);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "51"]));
    }

    [Fact]
    public async Task PlaybackPipeline_ZeroIdleStartup_DoesNotSpawnProcessWhenFlatOrBypassed()
    {
        var runner = new FakeLinuxProcessRunner();
        using var writer = new PipeWireDspConfigWriter(runner, configDirectoryOverride: _tempDir);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        await writer.ApplyPlaybackAsync(EqProfile.CreateFlat(), SpatialMode.Off);

        var bypassedProfile = new UserProfile(
            Id: "bypassed-test",
            Name: "Bypassed",
            EqProfile: new EqProfile("Boost", 0.0, [new EqBand(1000, 5.0)]),
            MicDspSettings: MicDspSettings.Default,
            SpatialMode: SpatialMode.Off,
            EqBypassed: true);
        await writer.ApplyProfileAsync(bypassedProfile);

        Assert.Empty(runner.StartedProcesses);
        Assert.Empty(runner.ExecutedCommands);
        Assert.False(File.Exists(writer.PlaybackConfigPath));
    }

    [Fact]
    public async Task PlaybackPipeline_LivePwCliUpdates_CachesNodeIdHandlesBypassAndHeSuViWithoutRestart()
    {
        string pwDumpJson = CreatePwDumpJson(hardwareSinkId: 51, virtualSinkId: 91);
        int pwDumpCount = 0;

        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) =>
            {
                if (exe.EndsWith("pw-dump", StringComparison.Ordinal))
                {
                    pwDumpCount++;
                    return new LinuxProcessResult(0, pwDumpJson, string.Empty);
                }

                return new LinuxProcessResult(0, string.Empty, string.Empty);
            },
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        EqProfile eq1 = CreateEqWithBands((32, 3.0), (1000, 0.0));
        await writer.ApplyPlaybackAsync(eq1);
        Assert.Single(runner.StartedProcesses);
        // 1 pre-spawn default check + 1 post-spawn virtual node poll.
        Assert.Equal(2, pwDumpCount);

        // Slider crosses 0 dB -> live pw-cli update using cached node ID 91 (no extra pw-dump, no restart).
        EqProfile eq2 = CreateEqWithBands((32, -2.5), (1000, 4.0));
        await writer.ApplyPlaybackAsync(eq2);
        Assert.Single(runner.StartedProcesses);
        Assert.Equal(2, pwDumpCount);

        RecordedCommand editCmd = Assert.Single(runner.ExecutedCommands, c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Equal("s", editCmd.Arguments[0]);
        Assert.Equal("91", editCmd.Arguments[1]);
        Assert.Equal("Props", editCmd.Arguments[2]);
        Assert.Contains("\"eq_preamp:Gain\" -4.0", editCmd.Arguments[3]);
        Assert.Contains("\"eq_band_0:Gain\" -2.5", editCmd.Arguments[3]);
        Assert.Contains("\"eq_band_5:Gain\" 4.0", editCmd.Arguments[3]);

        string persistedEq2 = await File.ReadAllTextAsync(writer.PlaybackConfigPath);
        Assert.Contains("\"Gain\" = -4.0", persistedEq2);
        Assert.Contains("\"Gain\" = -2.5", persistedEq2);

        // Bypass toggle ON pushes 0.0 to eq_preamp and all 10 bands; toggle OFF restores live gains without restart.
        await writer.ApplyPlaybackAsync(EqProfile.CreateFlat(), SpatialMode.Off);
        await writer.ApplyPlaybackAsync(eq2, SpatialMode.Off);
        Assert.Single(runner.StartedProcesses);
        Assert.Equal(2, pwDumpCount);

        List<RecordedCommand> pwCliCommands = runner.ExecutedCommands
            .Where(c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(3, pwCliCommands.Count);
        for (int i = 0; i < EqProfile.ExpectedBandCount; i++)
        {
            Assert.Contains($"\"eq_band_{i}:Gain\" 0.0", pwCliCommands[1].Arguments[3]);
        }
        Assert.Contains("\"eq_band_5:Gain\" 4.0", pwCliCommands[2].Arguments[3]);

        // With HeSuVi active, slider edits push both eq_L_* and eq_R_* chains live without restarting pipewire -c.
        string wav2Path = Path.Combine(_tempDir, "hesuvi-stereo.wav");
        WriteMinimalWav(wav2Path, channels: 2);
        pwDumpJson = CreatePwDumpJson(hardwareSinkId: 51, virtualSinkId: 105);

        await writer.ApplyPlaybackAsync(eq2, SpatialMode.HeSuVi, wav2Path);
        Assert.Equal(2, runner.StartedProcesses.Count);
        // +1 pre-spawn default check + 1 post-spawn virtual node poll.
        Assert.Equal(4, pwDumpCount);

        await writer.ApplyPlaybackAsync(EqProfile.CreateFlat(), SpatialMode.HeSuVi, wav2Path);
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.Equal(4, pwDumpCount);

        RecordedCommand hesuviUpdate = runner.ExecutedCommands.Last(c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Equal("105", hesuviUpdate.Arguments[1]);
        Assert.Contains("\"eq_L_preamp:Gain\" 0.0", hesuviUpdate.Arguments[3]);
        Assert.Contains("\"eq_L_band_9:Gain\" 0.0", hesuviUpdate.Arguments[3]);
        Assert.Contains("\"eq_R_preamp:Gain\" 0.0", hesuviUpdate.Arguments[3]);
        Assert.Contains("\"eq_R_band_9:Gain\" 0.0", hesuviUpdate.Arguments[3]);
    }

    [Fact]
    public async Task PlaybackPipeline_TopologyChanges_RestartPipeWireAndInvalidateCachedNodeId()
    {
        string wavA = Path.Combine(_tempDir, "hrir-a.wav");
        string wavB = Path.Combine(_tempDir, "hrir-b.wav");
        WriteMinimalWav(wavA, channels: 2);
        WriteMinimalWav(wavB, channels: 2);

        int currentVirtualNodeId = 91;
        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) => exe.EndsWith("pw-dump", StringComparison.Ordinal)
                ? new LinuxProcessResult(0, CreatePwDumpJson(hardwareSinkId: 51, virtualSinkId: currentVirtualNodeId), string.Empty)
                : new LinuxProcessResult(0, string.Empty, string.Empty),
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        EqProfile eq = CreateEqWithBands((1000, 2.0));

        // Initial start (EQ only) -> virtual node 91
        await writer.ApplyPlaybackAsync(eq, SpatialMode.Off);
        Assert.Single(runner.StartedProcesses);

        // Topology change 1: enable HeSuVi -> restarts pipewire -c and updates cached node ID to 105
        currentVirtualNodeId = 105;
        await writer.ApplyPlaybackAsync(eq, SpatialMode.HeSuVi, wavA);
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[0].HasExited);

        // Topology change 2: switch HRIR path -> restarts pipewire -c and updates cached node ID to 112
        currentVirtualNodeId = 112;
        await writer.ApplyPlaybackAsync(eq, SpatialMode.HeSuVi, wavB);
        Assert.Equal(3, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[1].HasExited);

        // Live edit uses invalidated/refreshed node ID 112
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 5.0)), SpatialMode.HeSuVi, wavB);
        Assert.Equal(3, runner.StartedProcesses.Count);
        RecordedCommand liveCmd = Assert.Single(runner.ExecutedCommands, c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Equal("112", liveCmd.Arguments[1]);

        // Topology change 3: change target hardware sink -> restarts pipewire -c
        currentVirtualNodeId = 120;
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.other.sink", "Other Headset", IsDefault: true),
            captureEndpoint: null);
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 5.0)), SpatialMode.HeSuVi, wavB);
        Assert.Equal(4, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[2].HasExited);

        // Topology change 4: turn HeSuVi OFF while EQ is flat -> stops pipewire -c and restores hardware default sink
        await writer.ApplyPlaybackAsync(EqProfile.CreateFlat(), SpatialMode.Off);
        Assert.Equal(4, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[3].HasExited);
    }

    [Fact]
    public async Task PlaybackPipeline_PwCliFailureOrMissingNodeId_FallsBackCleanlyToRestart()
    {
        bool failPwCli = false;
        bool omitVirtualSink = false;
        string? missingExecutable = null;

        var runner = new FakeLinuxProcessRunner
        {
            ExecutableResolver = exe => string.Equals(exe, missingExecutable, StringComparison.Ordinal)
                ? null
                : $"/usr/bin/{exe}",
            CommandHandler = (exe, _) =>
            {
                if (exe.EndsWith("pw-dump", StringComparison.Ordinal))
                {
                    string json = omitVirtualSink
                        ? "[{\"id\":51,\"type\":\"PipeWire:Interface:Node\",\"info\":{\"props\":{\"media.class\":\"Audio/Sink\",\"node.name\":\"hw.cloud3.sink\"}}}]"
                        : CreatePwDumpJson(hardwareSinkId: 51, virtualSinkId: 91);
                    return new LinuxProcessResult(0, json, string.Empty);
                }

                if (exe.EndsWith("pw-cli", StringComparison.Ordinal) && failPwCli)
                {
                    return new LinuxProcessResult(1, string.Empty, "connection refused");
                }

                return new LinuxProcessResult(0, string.Empty, string.Empty);
            },
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 2);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 2.0)));
        Assert.Single(runner.StartedProcesses);

        // Case 1: pw-cli returns non-zero -> falls back to restarting pipewire -c.
        failPwCli = true;
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 3.0)));
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[0].HasExited);

        // Case 2: pw-cli binary missing -> falls back to restarting pipewire -c.
        failPwCli = false;
        missingExecutable = PipeWireDspConfigWriter.PwCliExecutable;
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 4.0)));
        Assert.Equal(3, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[1].HasExited);

        // Case 3: node ID unresolved via pw-dump (fresh process started before virtual sink appeared) -> falls back to restarting pipewire -c.
        missingExecutable = null;
        omitVirtualSink = true;
        runner.StartedProcesses[2].HasExited = true;
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 5.0)));
        Assert.Equal(4, runner.StartedProcesses.Count);
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 6.0)));
        Assert.Equal(5, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[3].HasExited);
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
        Assert.Contains("eq_L_band_0", hesuviConfig);
        Assert.Contains("eq_L_band_9", hesuviConfig);
        Assert.Contains("eq_R_preamp", hesuviConfig);
        Assert.Contains("eq_R_band_0", hesuviConfig);
        Assert.Contains("eq_R_band_9", hesuviConfig);

        // Fixed-topology stereo convolver keeps eq_L/eq_R chains at 0.0 even when EQ is flat.
        string? stereoIrConfig = writer.BuildPlaybackConfigContent(EqProfile.CreateFlat(), SpatialMode.HeSuVi, wav2Path);
        Assert.NotNull(stereoIrConfig);
        Assert.Contains("audio.channels = 2", stereoIrConfig);
        Assert.Contains("conv_L", stereoIrConfig);
        Assert.Contains("conv_R", stereoIrConfig);
        Assert.Contains("channel  = 0", stereoIrConfig);
        Assert.Contains("channel  = 1", stereoIrConfig);
        Assert.Contains("eq_L_preamp", stereoIrConfig);
        Assert.Contains("eq_L_band_0", stereoIrConfig);
        Assert.Contains("eq_L_band_9", stereoIrConfig);
        Assert.Contains("eq_R_preamp", stereoIrConfig);
        Assert.Contains("eq_R_band_0", stereoIrConfig);
        Assert.Contains("eq_R_band_9", stereoIrConfig);
        Assert.Contains("\"Gain\" = 0.0", stereoIrConfig);

        // Unsupported channel count or missing file with flat EQ returns null (stops DSP).
        Assert.Null(writer.BuildPlaybackConfigContent(EqProfile.CreateFlat(), SpatialMode.HeSuVi, wav6Path));
        Assert.Null(writer.BuildPlaybackConfigContent(EqProfile.CreateFlat(), SpatialMode.HeSuVi, Path.Combine(_tempDir, "missing.wav")));
    }

    [Fact]
    public async Task MicPipeline_LivePwCliUpdates_TopologyChanges_AndFallback()
    {
        Directory.CreateDirectory(_tempDir);
        string fakeSo = Path.Combine(_tempDir, "librnnoise_ladspa.so");
        await File.WriteAllTextAsync(fakeSo, string.Empty);

        int micNodeId = 201;
        int pwDumpCount = 0;
        bool failPwCli = false;

        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) =>
            {
                if (exe.EndsWith("pw-dump", StringComparison.Ordinal))
                {
                    pwDumpCount++;
                    string json = $$"""
                        [
                          {
                            "id": {{micNodeId}},
                            "type": "PipeWire:Interface:Node",
                            "info": { "props": { "media.class": "Audio/Source", "node.name": "ungenuity.mic.dsp" } }
                          }
                        ]
                        """;
                    return new LinuxProcessResult(0, json, string.Empty);
                }

                if (exe.EndsWith("pw-cli", StringComparison.Ordinal) && failPwCli)
                {
                    return new LinuxProcessResult(1, string.Empty, "pw-cli failed");
                }

                return new LinuxProcessResult(0, string.Empty, string.Empty);
            },
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            configuredRnNoisePath: fakeSo,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        writer.SetResolvedEndpoints(
            playbackEndpoint: null,
            captureEndpoint: new AudioEndpointInfo("hw.cloud3.mic", "HyperX Cloud III Mic", IsDefault: true));

        var initial = new MicDspSettings(
            RnNoiseEnabled: true,
            HighPassEnabled: true,
            HighPassHz: 95.0,
            LowGainDb: -1.5,
            MidGainDb: 2.0,
            HighGainDb: 1.0,
            GainDb: 3.0);

        await writer.ApplyMicDspAsync(initial);
        Assert.Single(runner.StartedProcesses);

        // Gain/HPF edit -> live pw-cli update without restarting pipewire -c (caches mic node ID 201).
        var edited = initial with { HighPassHz = 120.0, LowGainDb = 0.0, MidGainDb = 3.5, HighGainDb = -2.0, GainDb = 1.5 };
        await writer.ApplyMicDspAsync(edited);
        Assert.Single(runner.StartedProcesses);
        // 1 pre-spawn default check + 1 post-spawn virtual node poll.
        Assert.Equal(2, pwDumpCount);

        RecordedCommand editCmd = Assert.Single(runner.ExecutedCommands, c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Equal("201", editCmd.Arguments[1]);
        Assert.Contains("\"rnnoise:VAD Threshold (%)\" 50.0", editCmd.Arguments[3]);
        Assert.Contains("\"mic_hpf:Freq\" 120.0", editCmd.Arguments[3]);
        Assert.Contains("\"mic_eq_low:Gain\" 0.0", editCmd.Arguments[3]);
        Assert.Contains("\"mic_eq_mid:Gain\" 3.5", editCmd.Arguments[3]);
        Assert.Contains("\"mic_eq_high:Gain\" -2.0", editCmd.Arguments[3]);
        Assert.Contains("\"mic_preamp:Gain\" 1.5", editCmd.Arguments[3]);

        // Toggling HPF OFF while RNNoise/gains remain active keeps the mic graph alive and pushes Freq = 0.0.
        var hpfOff = edited with { HighPassEnabled = false };
        await writer.ApplyMicDspAsync(hpfOff);
        Assert.Single(runner.StartedProcesses);
        Assert.Equal(2, pwDumpCount);
        RecordedCommand hpfOffCmd = runner.ExecutedCommands.Last(c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Contains("\"mic_hpf:Freq\" 0.0", hpfOffCmd.Arguments[3]);

        // Topology change: toggle RNNoise OFF -> restarts pipewire -c and invalidates cached node ID.
        micNodeId = 222;
        var noRnNoise = hpfOff with { RnNoiseEnabled = false };
        await writer.ApplyMicDspAsync(noRnNoise);
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[0].HasExited);

        // Next live edit uses new mic node ID 222 and omits rnnoise param.
        await writer.ApplyMicDspAsync(noRnNoise with { GainDb = 4.0 });
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.Equal(4, pwDumpCount);
        RecordedCommand postRestartCmd = runner.ExecutedCommands.Last(c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Equal("222", postRestartCmd.Arguments[1]);
        Assert.DoesNotContain("rnnoise:", postRestartCmd.Arguments[3]);
        Assert.Contains("\"mic_preamp:Gain\" 4.0", postRestartCmd.Arguments[3]);

        // Topology change: capture target change -> restarts pipewire -c.
        micNodeId = 233;
        writer.SetResolvedEndpoints(
            playbackEndpoint: null,
            captureEndpoint: new AudioEndpointInfo("hw.other.mic", "Other Mic", IsDefault: true));
        await writer.ApplyMicDspAsync(noRnNoise with { GainDb = 4.0 });
        Assert.Equal(3, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[1].HasExited);

        // pw-cli failure falls back cleanly to restarting pipewire -c.
        failPwCli = true;
        await writer.ApplyMicDspAsync(noRnNoise with { GainDb = 2.0 });
        Assert.Equal(4, runner.StartedProcesses.Count);
        Assert.True(runner.StartedProcesses[2].HasExited);

        // Disabling all mic DSP stops child process.
        await writer.ApplyMicDspAsync(MicDspSettings.Default);
        Assert.True(runner.StartedProcesses[3].HasExited);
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
            configuredRnNoisePath: fakeSo,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 2);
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

        Assert.Contains("plugin = \"librnnoise_ladspa\"", config);
        Assert.DoesNotContain(fakeSo, config);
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

    [Fact]
    public async Task MicPipeline_PropagatesLadspaPathToChildProcessAndUsesPluginName()
    {
        var runner = new FakeLinuxProcessRunner();
        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            fileExists: p => p == LinuxRnNoisePluginResolver.BundledSystemPluginPath,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 2,
            appBaseDirectory: "/opt/app",
            userHomeDirectory: "/home/tester",
            environmentVariableReader: name => name == LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable
                ? "/usr/lib/ladspa:/custom/ladspa"
                : null);

        var rnNoiseSettings = MicDspSettings.Default with { RnNoiseEnabled = true };
        await writer.ApplyMicDspAsync(rnNoiseSettings);

        string micConfig = await File.ReadAllTextAsync(writer.MicConfigPath);
        Assert.Contains("plugin = \"librnnoise_ladspa\"", micConfig);
        Assert.DoesNotContain("/usr/lib/ungenuity/ladspa/librnnoise_ladspa.so", micConfig);

        Assert.Single(runner.StartedProcesses);
        Assert.NotNull(runner.StartedProcesses[0].EnvironmentVariables);
        Assert.Equal(
            "/usr/lib/ungenuity/ladspa:/usr/lib/ladspa:/custom/ladspa",
            runner.StartedProcesses[0].EnvironmentVariables![LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable]);

        // Playback filter-chain process must NOT receive LADSPA_PATH override.
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 3.0)));
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.Null(runner.StartedProcesses[1].EnvironmentVariables);

        // Disabling RNNoise while keeping gain active must NOT inject LADSPA_PATH override.
        await writer.ApplyMicDspAsync(MicDspSettings.Default with { RnNoiseEnabled = false, GainDb = 2.0 });
        Assert.Equal(3, runner.StartedProcesses.Count);
        Assert.Null(runner.StartedProcesses[2].EnvironmentVariables);

        // When LADSPA_PATH is unset, child process receives only the resolved plugin parent directory.
        using var cleanEnvWriter = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: Path.Combine(_tempDir, "clean-env"),
            fileExists: p => p == LinuxRnNoisePluginResolver.BundledSystemPluginPath,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 2,
            appBaseDirectory: "/opt/app",
            userHomeDirectory: "/home/tester",
            environmentVariableReader: _ => null);

        await cleanEnvWriter.ApplyMicDspAsync(rnNoiseSettings);
        Assert.Equal(4, runner.StartedProcesses.Count);
        Assert.NotNull(runner.StartedProcesses[3].EnvironmentVariables);
        Assert.Equal(
            "/usr/lib/ungenuity/ladspa",
            runner.StartedProcesses[3].EnvironmentVariables![LinuxRnNoisePluginResolver.LadspaPathEnvironmentVariable]);
    }

    [Fact]
    public async Task PlaybackStartup_PollsPwDumpUntilVirtualSinkAppears_ThenSetsDefaultAndCachesNodeId()
    {
        int pwDumpCount = 0;
        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) =>
            {
                if (exe.EndsWith("pw-dump", StringComparison.Ordinal))
                {
                    pwDumpCount++;
                    // Call 1: pre-spawn check (HyperX is default, virtual sink absent).
                    // Call 2-3: post-spawn polls before virtual sink registers.
                    // Call 4: virtual sink 97 appears.
                    string json = pwDumpCount < 4
                        ? CreatePwDumpWithMetadataJson(defaultSink: "hw.cloud3.sink", includeVirtualSink: false)
                        : CreatePwDumpWithMetadataJson(defaultSink: "hw.cloud3.sink", includeVirtualSink: true, virtualSinkId: 97);
                    return new LinuxProcessResult(0, json, string.Empty);
                }

                return new LinuxProcessResult(0, string.Empty, string.Empty);
            },
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 6);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 3.0)));

        Assert.Equal(4, pwDumpCount);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "97"]));

        // Live edit uses cached node ID 97 without calling pw-dump again.
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 5.0)));
        Assert.Equal(4, pwDumpCount);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("pw-cli", StringComparison.Ordinal) &&
            c.Arguments[1] == "97");
    }

    [Fact]
    public async Task PlaybackStartup_DoesNotHijackUnrelatedDefaultSink()
    {
        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) => exe.EndsWith("pw-dump", StringComparison.Ordinal)
                ? new LinuxProcessResult(
                    0,
                    CreatePwDumpWithMetadataJson(defaultSink: "alsa_output.speakers", includeVirtualSink: true, virtualSinkId: 97),
                    string.Empty)
                : new LinuxProcessResult(0, string.Empty, string.Empty),
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        // Even if the cached endpoint snapshot claimed IsDefault = true, live pw-dump metadata wins.
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 3.0)));
        Assert.Single(runner.StartedProcesses);
        Assert.DoesNotContain(runner.ExecutedCommands, c => c.FileName.EndsWith("wpctl", StringComparison.Ordinal));

        writer.Dispose();
        Assert.True(runner.StartedProcesses[0].HasExited);
        Assert.DoesNotContain(runner.ExecutedCommands, c => c.FileName.EndsWith("wpctl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlaybackStartup_SwitchesDefaultWhenVirtualSinkWasAlreadyDefault()
    {
        int virtualSinkId = 91;
        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) => exe.EndsWith("pw-dump", StringComparison.Ordinal)
                ? new LinuxProcessResult(
                    0,
                    CreatePwDumpWithMetadataJson(
                        defaultSink: PipeWireDspConfigWriter.PlaybackVirtualSinkNodeName,
                        includeVirtualSink: true,
                        virtualSinkId: virtualSinkId),
                    string.Empty)
                : new LinuxProcessResult(0, string.Empty, string.Empty),
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: false),
            captureEndpoint: null);

        string wavPath = Path.Combine(_tempDir, "hesuvi-restart.wav");
        WriteMinimalWav(wavPath, channels: 2);

        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 2.0)));
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "91"]));

        virtualSinkId = 109;
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 2.0)), SpatialMode.HeSuVi, wavPath);
        Assert.Equal(2, runner.StartedProcesses.Count);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "109"]));
    }

    [Fact]
    public async Task MicStartup_PollsPwDumpAndSetsDefaultOnlyWhenHyperXOrVirtualIsDefault()
    {
        int pwDumpCount = 0;
        string defaultSource = "hw.cloud3.mic";

        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) =>
            {
                if (exe.EndsWith("pw-dump", StringComparison.Ordinal))
                {
                    pwDumpCount++;
                    bool includeVirtual = !string.Equals(defaultSource, "hw.cloud3.mic", StringComparison.Ordinal) || pwDumpCount >= 3;
                    return new LinuxProcessResult(
                        0,
                        CreatePwDumpWithMetadataJson(
                            defaultSource: defaultSource,
                            includeVirtualSource: includeVirtual,
                            virtualSourceId: 205),
                        string.Empty);
                }

                return new LinuxProcessResult(0, string.Empty, string.Empty);
            },
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 5);
        writer.SetResolvedEndpoints(
            playbackEndpoint: null,
            captureEndpoint: new AudioEndpointInfo("hw.cloud3.mic", "HyperX Cloud III Mic", IsDefault: true));

        var micBoost = MicDspSettings.Default with { GainDb = 2.5 };
        await writer.ApplyMicDspAsync(micBoost);

        Assert.Equal(3, pwDumpCount);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("wpctl", StringComparison.Ordinal) &&
            c.Arguments.SequenceEqual(["set-default", "205"]));

        // Live edit uses cached mic node ID 205 without extra pw-dump.
        await writer.ApplyMicDspAsync(micBoost with { GainDb = 4.0 });
        Assert.Equal(3, pwDumpCount);
        Assert.Contains(runner.ExecutedCommands, c =>
            c.FileName.EndsWith("pw-cli", StringComparison.Ordinal) &&
            c.Arguments[1] == "205");

        // Unrelated webcam mic default must NOT be hijacked.
        var unrelatedRunner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) => exe.EndsWith("pw-dump", StringComparison.Ordinal)
                ? new LinuxProcessResult(
                    0,
                    CreatePwDumpWithMetadataJson(defaultSource: "alsa_input.webcam", includeVirtualSource: true, virtualSourceId: 210),
                    string.Empty)
                : new LinuxProcessResult(0, string.Empty, string.Empty),
        };

        using var unrelatedWriter = new PipeWireDspConfigWriter(
            unrelatedRunner,
            configDirectoryOverride: Path.Combine(_tempDir, "unrelated"),
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        unrelatedWriter.SetResolvedEndpoints(
            playbackEndpoint: null,
            captureEndpoint: new AudioEndpointInfo("hw.cloud3.mic", "HyperX Cloud III Mic", IsDefault: true));

        await unrelatedWriter.ApplyMicDspAsync(micBoost);
        Assert.Single(unrelatedRunner.StartedProcesses);
        Assert.DoesNotContain(unrelatedRunner.ExecutedCommands, c => c.FileName.EndsWith("wpctl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Teardown_RestoresHardwareDefaultStrictlyBeforeTerminatingPipeWire_OnDisableAndDispose()
    {
        var timeline = new List<string>();
        string defaultSink = "hw.cloud3.sink";
        string defaultSource = "hw.cloud3.mic";

        var runner = new FakeLinuxProcessRunner
        {
            ManagedProcessFactory = (exe, args) =>
            {
                string label = args.Any(a => a.Contains("playback", StringComparison.Ordinal)) ? "playback" : "mic";
                var proc = new FakeManagedLinuxProcess(exe, args)
                {
                    OnTerminate = _ =>
                    {
                        lock (timeline)
                        {
                            timeline.Add($"terminate:{label}");
                        }
                    },
                };
                return proc;
            },
            CommandHandler = (exe, args) =>
            {
                if (exe.EndsWith("pw-dump", StringComparison.Ordinal))
                {
                    return new LinuxProcessResult(
                        0,
                        CreatePwDumpWithMetadataJson(
                            defaultSink: defaultSink,
                            defaultSource: defaultSource,
                            includeVirtualSink: true,
                            virtualSinkId: 91,
                            includeVirtualSource: true,
                            virtualSourceId: 201),
                        string.Empty);
                }

                if (exe.EndsWith("wpctl", StringComparison.Ordinal) && args.Count == 2 && args[0] == "set-default")
                {
                    lock (timeline)
                    {
                        timeline.Add($"set-default:{args[1]}");
                    }

                    if (args[1] == "91") defaultSink = PipeWireDspConfigWriter.PlaybackVirtualSinkNodeName;
                    if (args[1] == "51") defaultSink = "hw.cloud3.sink";
                    if (args[1] == "201") defaultSource = PipeWireDspConfigWriter.MicVirtualSourceNodeName;
                    if (args[1] == "61") defaultSource = "hw.cloud3.mic";
                }

                return new LinuxProcessResult(0, string.Empty, string.Empty);
            },
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            new AudioEndpointInfo("hw.cloud3.mic", "HyperX Cloud III Mic", IsDefault: true));

        // Activate both playback & mic, then disable mic DSP -> hardware mic (61) restored BEFORE mic process terminates.
        await writer.ApplyPlaybackAsync(CreateEqWithBands((1000, 3.0)));
        await writer.ApplyMicDspAsync(MicDspSettings.Default with { GainDb = 2.0 });
        timeline.Clear();

        await writer.ApplyMicDspAsync(MicDspSettings.Default);
        Assert.Equal(["set-default:61", "terminate:mic"], timeline);

        // Re-enable mic DSP and Dispose() -> BOTH hardware sink (51) and mic (61) restored BEFORE their processes terminate.
        await writer.ApplyMicDspAsync(MicDspSettings.Default with { GainDb = 2.0 });
        timeline.Clear();

        writer.Dispose();
        int idxRestoreSink = timeline.IndexOf("set-default:51");
        int idxRestoreMic = timeline.IndexOf("set-default:61");
        int idxTerminatePlayback = timeline.IndexOf("terminate:playback");
        int idxTerminateMic = timeline.IndexOf("terminate:mic");

        Assert.True(idxRestoreSink >= 0 && idxTerminatePlayback > idxRestoreSink);
        Assert.True(idxRestoreMic >= 0 && idxTerminateMic > idxRestoreMic);
    }

    private static string CreatePwDumpWithMetadataJson(
        string? defaultSink = null,
        string? defaultSource = null,
        bool includeVirtualSink = false,
        int virtualSinkId = 91,
        bool includeVirtualSource = false,
        int virtualSourceId = 201)
    {
        var metadataEntries = new List<string>();
        if (!string.IsNullOrWhiteSpace(defaultSink))
        {
            metadataEntries.Add(
                $"{{ \"key\": \"default.audio.sink\", \"value\": {{ \"name\": \"{defaultSink}\" }} }}");
        }

        if (!string.IsNullOrWhiteSpace(defaultSource))
        {
            metadataEntries.Add(
                $"{{ \"key\": \"default.audio.source\", \"value\": {{ \"name\": \"{defaultSource}\" }} }}");
        }

        var items = new List<string>
        {
            $$"""
            {
              "id": 31,
              "type": "PipeWire:Interface:Metadata",
              "props": { "metadata.name": "default" },
              "metadata": [ {{string.Join(", ", metadataEntries)}} ]
            }
            """,
            """
            {
              "id": 51,
              "type": "PipeWire:Interface:Node",
              "info": { "props": { "media.class": "Audio/Sink", "node.name": "hw.cloud3.sink" } }
            }
            """,
            """
            {
              "id": 61,
              "type": "PipeWire:Interface:Node",
              "info": { "props": { "media.class": "Audio/Source", "node.name": "hw.cloud3.mic" } }
            }
            """,
        };

        if (includeVirtualSink)
        {
            items.Add($$"""
            {
              "id": {{virtualSinkId}},
              "type": "PipeWire:Interface:Node",
              "info": { "props": { "media.class": "Audio/Sink", "node.name": "ungenuity.playback.eq" } }
            }
            """);
        }

        if (includeVirtualSource)
        {
            items.Add($$"""
            {
              "id": {{virtualSourceId}},
              "type": "PipeWire:Interface:Node",
              "info": { "props": { "media.class": "Audio/Source", "node.name": "ungenuity.mic.dsp" } }
            }
            """);
        }

        return "[" + string.Join(",\n", items) + "]";
    }

    private static string CreatePwDumpJson(int hardwareSinkId, int virtualSinkId) => $$"""
        [
          {
            "id": {{hardwareSinkId}},
            "type": "PipeWire:Interface:Node",
            "info": { "props": { "media.class": "Audio/Sink", "node.name": "hw.cloud3.sink" } }
          },
          {
            "id": {{virtualSinkId}},
            "type": "PipeWire:Interface:Node",
            "info": { "props": { "media.class": "Audio/Sink", "node.name": "ungenuity.playback.eq" } }
          }
        ]
        """;

    private static EqProfile CreateEqWithBands(params (double FreqHz, double GainDb)[] overrides)
    {
        var bands = EqProfile.DefaultBandFrequenciesHz
            .Select(freq =>
            {
                (double FreqHz, double GainDb) match = overrides.FirstOrDefault(o => Math.Abs(o.FreqHz - freq) < 0.5);
                return new EqBand(freq, match.FreqHz > 0 ? match.GainDb : 0.0);
            })
            .ToArray();

        return new EqProfile("Test EQ", 0.0, bands);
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

    [Fact]
    public async Task PlaybackPipeline_Formats01DbValuesInvariantlyInConfigAndLiveProps()
    {
        string pwDumpJson = CreatePwDumpJson(hardwareSinkId: 51, virtualSinkId: 91);
        var runner = new FakeLinuxProcessRunner
        {
            CommandHandler = (exe, _) => exe.EndsWith("pw-dump", StringComparison.Ordinal)
                ? new LinuxProcessResult(0, pwDumpJson, string.Empty)
                : new LinuxProcessResult(0, string.Empty, string.Empty),
        };

        using var writer = new PipeWireDspConfigWriter(
            runner,
            configDirectoryOverride: _tempDir,
            virtualNodePollInterval: TimeSpan.Zero,
            teardownHandoffDelay: TimeSpan.Zero,
            virtualNodePollMaxAttempts: 3);
        writer.SetResolvedEndpoints(
            new AudioEndpointInfo("hw.cloud3.sink", "HyperX Cloud III", IsDefault: true),
            captureEndpoint: null);

        var eq1 = new EqProfile(
            "Fine1",
            PreampDb: -0.6,
            Bands:
            [
                new EqBand(32, 1.3),
                new EqBand(64, -2.7),
                new EqBand(125, 0.1),
                new EqBand(250, -0.1),
                new EqBand(500, 0.0),
                new EqBand(1000, 0.4),
                new EqBand(2000, -1.8),
                new EqBand(4000, 0.9),
                new EqBand(8000, -0.3),
                new EqBand(16000, 0.2),
            ]);

        System.Globalization.CultureInfo original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            await writer.ApplyPlaybackAsync(eq1);

            string config = await File.ReadAllTextAsync(writer.PlaybackConfigPath);
            Assert.Contains("\"Gain\" = -1.9", config, StringComparison.Ordinal);
            Assert.Contains("\"Gain\" = 1.3", config, StringComparison.Ordinal);
            Assert.Contains("\"Gain\" = -2.7", config, StringComparison.Ordinal);
            Assert.Contains("\"Gain\" = 0.1", config, StringComparison.Ordinal);

            var eq2 = eq1 with
            {
                Bands = [new EqBand(32, 1.4), .. eq1.Bands.Skip(1)],
            };
            await writer.ApplyPlaybackAsync(eq2);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }

        RecordedCommand liveCmd = Assert.Single(runner.ExecutedCommands, c => c.FileName.EndsWith("pw-cli", StringComparison.Ordinal));
        Assert.Contains("\"eq_preamp:Gain\" -2.0", liveCmd.Arguments[3], StringComparison.Ordinal);
        Assert.Contains("\"eq_band_0:Gain\" 1.4", liveCmd.Arguments[3], StringComparison.Ordinal);
        Assert.Contains("\"eq_band_1:Gain\" -2.7", liveCmd.Arguments[3], StringComparison.Ordinal);
        Assert.Contains("\"eq_band_2:Gain\" 0.1", liveCmd.Arguments[3], StringComparison.Ordinal);
    }
}
