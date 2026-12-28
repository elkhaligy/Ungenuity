using System.Buffers.Binary;
using System.Text;
using Ungenuity.Audio.Linux.Dsp;
using Ungenuity.Audio.Linux.Input;
using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.Tests.LinuxAudio;

public sealed class LinuxShortcutAudioCueServiceTests
{
    [Fact]
    public void SynthesizeCueWav_ProducesValid48kHzMono16Bit80msWavWithFadedGentleTones()
    {
        byte[] activated = LinuxShortcutAudioCueService.SynthesizeCueWav(ShortcutCueKind.Activated);
        byte[] deactivated = LinuxShortcutAudioCueService.SynthesizeCueWav(ShortcutCueKind.Deactivated);

        int expectedPcmBytes = (LinuxShortcutAudioCueService.SampleRate * 80 / 1000) * sizeof(short);
        Assert.Equal(44 + expectedPcmBytes, activated.Length);
        Assert.Equal(44 + expectedPcmBytes, deactivated.Length);
        Assert.False(activated.SequenceEqual(deactivated));

        Assert.Equal("RIFF", Encoding.ASCII.GetString(activated, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(activated, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(activated, 12, 4));
        Assert.Equal((uint)(36 + expectedPcmBytes), BinaryPrimitives.ReadUInt32LittleEndian(activated.AsSpan(4, 4)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(activated.AsSpan(20, 2)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(activated.AsSpan(22, 2)));
        Assert.Equal((uint)48000, BinaryPrimitives.ReadUInt32LittleEndian(activated.AsSpan(24, 4)));
        Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(activated.AsSpan(34, 2)));
        Assert.Equal("data", Encoding.ASCII.GetString(activated, 36, 4));
        Assert.Equal((uint)expectedPcmBytes, BinaryPrimitives.ReadUInt32LittleEndian(activated.AsSpan(40, 4)));

        // Verify header parses cleanly with existing WavHeaderInspector.
        using (var ms = new MemoryStream(activated))
        {
            Assert.Equal(1, WavHeaderInspector.TryReadChannelCount(ms));
        }

        // Verify click-free fade edges (first and last sample == 0).
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(activated.AsSpan(44, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(activated.AsSpan(activated.Length - 2, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(deactivated.AsSpan(44, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(deactivated.AsSpan(deactivated.Length - 2, 2)));

        // Peak amplitude stays gentle (~0.12 full scale).
        short maxSample = 0;
        for (int i = 44; i < activated.Length; i += sizeof(short))
        {
            short sample = Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(activated.AsSpan(i, sizeof(short))));
            if (sample > maxSample)
            {
                maxSample = sample;
            }
        }

        Assert.InRange(maxSample, 2000, 5000);
    }

    [Fact]
    public async Task PlayCue_UsesPwPlayStdinWithExactWavBytes()
    {
        var runner = new FakeLinuxProcessRunner
        {
            ManagedProcessFactory = (exe, args) =>
            {
                var proc = new FakeManagedLinuxProcess(exe, args, redirectStandardInput: true);
                proc.HasExited = true;
                return proc;
            },
        };

        using var service = new LinuxShortcutAudioCueService(runner, playbackTimeout: TimeSpan.FromMilliseconds(500));
        service.PlayCue(ShortcutCueKind.Activated);
        await service.WaitForIdleAsync();

        FakeManagedLinuxProcess started = Assert.Single(runner.StartedProcesses);
        Assert.Equal("/usr/bin/pw-play", started.FileName);
        Assert.Equal(["-"], started.Arguments);
        Assert.Equal(
            LinuxShortcutAudioCueService.SynthesizeCueWav(ShortcutCueKind.Activated),
            started.WrittenStandardInputBytes);
        Assert.Equal(1, started.DisposeCallCount);
    }

    [Fact]
    public async Task PlayCue_FallsBackToPwCat_WhenPwPlayMissing()
    {
        var runner = new FakeLinuxProcessRunner
        {
            ExecutableResolver = exe => exe == LinuxShortcutAudioCueService.PwCatExecutable
                ? "/usr/bin/pw-cat"
                : null,
            ManagedProcessFactory = (exe, args) =>
            {
                var proc = new FakeManagedLinuxProcess(exe, args, redirectStandardInput: true);
                proc.HasExited = true;
                return proc;
            },
        };

        using var service = new LinuxShortcutAudioCueService(runner, playbackTimeout: TimeSpan.FromMilliseconds(500));
        service.PlayCue(ShortcutCueKind.Deactivated);
        await service.WaitForIdleAsync();

        FakeManagedLinuxProcess started = Assert.Single(runner.StartedProcesses);
        Assert.Equal("/usr/bin/pw-cat", started.FileName);
        Assert.Equal(["--playback", "-"], started.Arguments);
        Assert.Equal(
            LinuxShortcutAudioCueService.SynthesizeCueWav(ShortcutCueKind.Deactivated),
            started.WrittenStandardInputBytes);
    }

    [Fact]
    public async Task PlayCue_WhenBothBinariesMissing_IsSilentNoOp()
    {
        var runner = new FakeLinuxProcessRunner
        {
            ExecutableResolver = _ => null,
        };

        using var service = new LinuxShortcutAudioCueService(runner);
        service.PlayCue(ShortcutCueKind.Activated);
        service.PlayCue(ShortcutCueKind.Deactivated);
        await service.WaitForIdleAsync();

        Assert.Empty(runner.StartedProcesses);
        Assert.Empty(runner.ExecutedCommands);
    }

    [Fact]
    public async Task PlayCue_RapidPressAndDispose_TerminatesPriorProcessCleanly()
    {
        var firstStarted = new TaskCompletionSource<FakeManagedLinuxProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        int callIndex = 0;

        var runner = new FakeLinuxProcessRunner
        {
            ManagedProcessFactory = (exe, args) =>
            {
                var proc = new FakeManagedLinuxProcess(exe, args, redirectStandardInput: true);
                if (Interlocked.Increment(ref callIndex) == 1)
                {
                    firstStarted.TrySetResult(proc);
                }

                return proc;
            },
        };

        var service = new LinuxShortcutAudioCueService(runner, playbackTimeout: TimeSpan.FromSeconds(5));
        service.PlayCue(ShortcutCueKind.Activated);

        FakeManagedLinuxProcess firstProcess = await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Second rapid cue supersedes and terminates the first active process.
        service.PlayCue(ShortcutCueKind.Deactivated);
        await firstProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(firstProcess.TerminateCallCount >= 1);
        Assert.True(firstProcess.HasExited);

        // Disposing cancels and terminates any still-running cue process cleanly.
        service.Dispose();
        service.Dispose();

        await service.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.All(runner.StartedProcesses, p =>
        {
            Assert.True(p.HasExited);
            Assert.True(p.DisposeCallCount >= 1);
        });
    }
}
