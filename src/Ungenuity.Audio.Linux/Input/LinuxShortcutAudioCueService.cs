using System.Buffers.Binary;
using System.ComponentModel;
using Ungenuity.Audio.Linux.Process;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.Audio.Linux.Input;

/// <summary>
/// Synthesizes gentle in-memory WAV confirmation tones matching the Windows shortcut cues and
/// plays them non-blockingly via <c>pw-play</c> (falling back to <c>pw-cat --playback</c> or a
/// silent no-op when neither utility is available).
/// </summary>
public sealed class LinuxShortcutAudioCueService : IShortcutAudioCueService, IDisposable
{
    public const string PwPlayExecutable = "pw-play";
    public const string PwCatExecutable = "pw-cat";
    internal const int SampleRate = 48000;
    private const int ToneDurationMs = 36;
    private const int GapDurationMs = 8;
    private const int FadeDurationMs = 10;
    private const double PeakAmplitude = 0.12;
    private static readonly TimeSpan DefaultPlaybackTimeout = TimeSpan.FromMilliseconds(1000);

    private static readonly byte[] ActivatedWav = SynthesizeCueWav(ShortcutCueKind.Activated);
    private static readonly byte[] DeactivatedWav = SynthesizeCueWav(ShortcutCueKind.Deactivated);

    private readonly ILinuxProcessRunner _processRunner;
    private readonly TimeSpan _playbackTimeout;
    private readonly SemaphoreSlim _playbackGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<Task> _inFlightTasks = [];
    private readonly Lock _stateGate = new();

    private CancellationTokenSource? _activeCts;
    private IManagedLinuxProcess? _activeProcess;
    private long _generation;
    private bool _disposed;

    public LinuxShortcutAudioCueService(
        ILinuxProcessRunner? processRunner = null,
        TimeSpan? playbackTimeout = null)
    {
        _processRunner = processRunner ?? new LinuxProcessRunner();
        _playbackTimeout = playbackTimeout.HasValue && playbackTimeout.Value > TimeSpan.Zero
            ? playbackTimeout.Value
            : DefaultPlaybackTimeout;
    }

    public void PlayCue(ShortcutCueKind cue)
    {
        byte[] wav = cue == ShortcutCueKind.Activated ? ActivatedWav : DeactivatedWav;

        long requestGeneration;
        CancellationTokenSource requestCts;
        CancellationTokenSource? priorCts;
        IManagedLinuxProcess? priorProcess;

        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            requestGeneration = ++_generation;
            priorCts = _activeCts;
            priorProcess = _activeProcess;
            requestCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _activeCts = requestCts;
            _activeProcess = null;
            _inFlightTasks.RemoveAll(static t => t.IsCompleted);
            _inFlightTasks.Add(Task.Run(() => PlayWavSafeAsync(wav, requestGeneration, requestCts)));
        }

        TryCancelAndTerminate(priorCts, priorProcess);
    }

    internal async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] pending;
            lock (_stateGate)
            {
                _inFlightTasks.RemoveAll(static t => t.IsCompleted);
                pending = [.. _inFlightTasks];
            }

            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static byte[] SynthesizeCueWav(ShortcutCueKind cue)
    {
        byte[] pcm = SynthesizeCuePcm(cue);
        byte[] wav = new byte[44 + pcm.Length];

        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + pcm.Length));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16); // PCM chunk size
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1);  // PCM format
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), 1);  // Mono
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), SampleRate * sizeof(short));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), sizeof(short)); // Block align
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);            // Bits per sample
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)pcm.Length);
        Buffer.BlockCopy(pcm, 0, wav, 44, pcm.Length);

        return wav;
    }

    internal static byte[] SynthesizeCuePcm(ShortcutCueKind cue)
    {
        (double firstHz, double secondHz) = cue == ShortcutCueKind.Activated
            ? (587.33, 880.0)   // D5 -> A5 (soft rising pair)
            : (659.25, 440.0);  // E5 -> A4 (soft falling pair)

        int toneSamples = (SampleRate * ToneDurationMs) / 1000;
        int gapSamples = (SampleRate * GapDurationMs) / 1000;
        int fadeSamples = (SampleRate * FadeDurationMs) / 1000;
        int totalSamples = toneSamples + gapSamples + toneSamples;

        byte[] buffer = new byte[totalSamples * sizeof(short)];
        WriteTone(buffer, sampleOffset: 0, toneSamples, fadeSamples, firstHz);
        WriteTone(buffer, sampleOffset: toneSamples + gapSamples, toneSamples, fadeSamples, secondHz);
        return buffer;
    }

    private static void WriteTone(
        byte[] buffer,
        int sampleOffset,
        int toneSamples,
        int fadeSamples,
        double frequencyHz)
    {
        int effectiveFade = Math.Min(fadeSamples, toneSamples / 2);
        double phaseIncrement = (2.0 * Math.PI * frequencyHz) / SampleRate;

        for (int i = 0; i < toneSamples; i++)
        {
            double envelope = 1.0;
            if (i < effectiveFade)
            {
                double t = i / (double)Math.Max(1, effectiveFade - 1);
                envelope = 0.5 * (1.0 - Math.Cos(Math.PI * t));
            }
            else if (i >= toneSamples - effectiveFade)
            {
                int distFromEnd = toneSamples - 1 - i;
                double t = distFromEnd / (double)Math.Max(1, effectiveFade - 1);
                envelope = 0.5 * (1.0 - Math.Cos(Math.PI * t));
            }

            double sample = Math.Sin(i * phaseIncrement) * PeakAmplitude * envelope;
            short pcm16 = (short)Math.Clamp(Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan((sampleOffset + i) * sizeof(short), sizeof(short)), pcm16);
        }
    }

    private async Task PlayWavSafeAsync(byte[] wav, long generation, CancellationTokenSource requestCts)
    {
        bool gateAcquired = false;
        IManagedLinuxProcess? process = null;

        try
        {
            await _playbackGate.WaitAsync(requestCts.Token).ConfigureAwait(false);
            gateAcquired = true;

            lock (_stateGate)
            {
                if (_disposed || _generation != generation || requestCts.IsCancellationRequested)
                {
                    return;
                }
            }

            (string? executable, string[] args) = ResolvePlaybackCommand();
            if (executable is null)
            {
                return;
            }

            process = _processRunner.StartManaged(
                executable,
                args,
                redirectStandardOutput: false,
                redirectStandardError: false,
                redirectStandardInput: true);

            bool superseded;
            lock (_stateGate)
            {
                superseded = _disposed || _generation != generation || requestCts.IsCancellationRequested;
                if (!superseded)
                {
                    _activeProcess = process;
                }
            }

            if (superseded)
            {
                TryTerminateAndDispose(process);
                process = null;
                return;
            }

            using var timeoutCts = new CancellationTokenSource(_playbackTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(requestCts.Token, timeoutCts.Token);
            using CancellationTokenRegistration cancelReg = linkedCts.Token.Register(() =>
            {
                try
                {
                    process.Terminate(TimeSpan.Zero);
                }
                catch
                {
                    // Process may already have exited.
                }
            });

            Stream? stdin = process.StandardInputStream;
            if (stdin is not null)
            {
                await stdin.WriteAsync(wav, linkedCts.Token).ConfigureAwait(false);
                await stdin.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                stdin.Close();
            }

            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer cue, timed out, or disposed.
        }
        catch (ObjectDisposedException)
        {
            // Service is already disposed.
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            // Silent failure so shortcut dispatch is never disrupted.
        }
        finally
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_activeProcess, process))
                {
                    _activeProcess = null;
                }

                if (ReferenceEquals(_activeCts, requestCts))
                {
                    _activeCts = null;
                }
            }

            TryTerminateAndDispose(process);
            requestCts.Dispose();

            if (gateAcquired)
            {
                try
                {
                    _playbackGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Service is already disposed.
                }
            }
        }
    }

    private (string? Executable, string[] Arguments) ResolvePlaybackCommand()
    {
        string? pwPlay = _processRunner.FindExecutable(PwPlayExecutable);
        if (!string.IsNullOrWhiteSpace(pwPlay))
        {
            return (pwPlay, ["-"]);
        }

        string? pwCat = _processRunner.FindExecutable(PwCatExecutable);
        if (!string.IsNullOrWhiteSpace(pwCat))
        {
            return (pwCat, ["--playback", "-"]);
        }

        return (null, []);
    }

    private static void TryCancelAndTerminate(CancellationTokenSource? cts, IManagedLinuxProcess? process)
    {
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed and disposed.
            }
        }

        if (process is not null)
        {
            try
            {
                process.Terminate(TimeSpan.Zero);
            }
            catch
            {
                // Ignore errors while interrupting an active cue process.
            }
        }
    }

    private static void TryTerminateAndDispose(IManagedLinuxProcess? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Terminate(TimeSpan.Zero);
            }

            process.Dispose();
        }
        catch
        {
            // Ignore teardown races.
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? ctsToCancel;
        IManagedLinuxProcess? processToStop;

        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ctsToCancel = _activeCts;
            processToStop = _activeProcess;
            _activeCts = null;
            _activeProcess = null;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        TryCancelAndTerminate(ctsToCancel, processToStop);
        // Intentionally leave _playbackGate (no unmanaged WaitHandle) and _disposeCts undisposed
        // so in-flight cue workers can cancel and release cleanly without orphan waiter races.
    }
}
