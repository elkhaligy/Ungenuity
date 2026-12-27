using System.Buffers.Binary;
using Ungenuity.Audio.Windows.Input;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.Tests.Windows;

public sealed class WindowsShortcutAudioCueServiceTests
{
    [Fact]
    public void AudioCueSynthesis_ProducesGentle80msFadedDistinctPcm_AndNoOpIsSafe()
    {
        NoOpShortcutAudioCueService.Instance.PlayCue(ShortcutCueKind.Activated);
        NoOpShortcutAudioCueService.Instance.PlayCue(ShortcutCueKind.Deactivated);

        byte[] activated = WindowsShortcutAudioCueService.SynthesizeCuePcm(ShortcutCueKind.Activated);
        byte[] deactivated = WindowsShortcutAudioCueService.SynthesizeCuePcm(ShortcutCueKind.Deactivated);

        // 80 ms at 48 kHz mono 16-bit PCM = 3840 samples = 7680 bytes.
        int expectedBytes = (WindowsShortcutAudioCueService.SampleRate * 80 / 1000) * sizeof(short);
        Assert.Equal(expectedBytes, activated.Length);
        Assert.Equal(expectedBytes, deactivated.Length);
        Assert.False(activated.SequenceEqual(deactivated));

        // Edges must start and end at 0 amplitude (click-free fade envelope).
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(activated.AsSpan(0, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(activated.AsSpan(activated.Length - 2, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(deactivated.AsSpan(0, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(deactivated.AsSpan(deactivated.Length - 2, 2)));

        // Peak amplitude must stay gentle (~0.12 full scale, well below jarring levels).
        short maxSample = 0;
        for (int i = 0; i < activated.Length; i += sizeof(short))
        {
            short sample = Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(activated.AsSpan(i, sizeof(short))));
            if (sample > maxSample)
            {
                maxSample = sample;
            }
        }

        Assert.InRange(maxSample, 2000, 5000);
    }
}
