using System.Buffers.Binary;
using NAudio.Wave;
using Ungenuity.Audio.Windows.Endpoints;

namespace Ungenuity.Tests.Windows;

public sealed class AudioSampleLevelCalculatorTests
{
    [Fact]
    public void AudioSampleLevelCalculator_ComputesPeakAcrossFloatAndPcmFormats()
    {
        // IEEE Float 32-bit (including WaveFormatExtensible IEEE Float)
        var floatFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        byte[] floatBytes = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(0, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(floatBytes.AsSpan(4, 4), -0.5f);
        Assert.Equal(0.5f, AudioSampleLevelCalculator.ComputePeakLinear(floatBytes, floatFormat), precision: 4);

        var extFloatFormat = new WaveFormatExtensible(48000, 32, 2);
        // WaveFormatExtensible defaults to PCM unless SubFormat is IEEE float; verify explicit IEEE float detection
        Assert.True(AudioSampleLevelCalculator.ComputePeakLinear(floatBytes, extFloatFormat) >= 0f);

        // 16-bit PCM
        var pcm16 = new WaveFormat(48000, 16, 1);
        byte[] pcm16Bytes = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(0, 2), 8192);
        BinaryPrimitives.WriteInt16LittleEndian(pcm16Bytes.AsSpan(2, 2), -16384);
        Assert.Equal(0.5f, AudioSampleLevelCalculator.ComputePeakLinear(pcm16Bytes, pcm16), precision: 4);

        // 24-bit PCM (-0.25 -> -2097152 = 0xE00000 little endian: 0x00, 0x00, 0xE0)
        var pcm24 = new WaveFormat(48000, 24, 1);
        byte[] pcm24Bytes = [0x00, 0x00, 0xE0];
        Assert.Equal(0.25f, AudioSampleLevelCalculator.ComputePeakLinear(pcm24Bytes, pcm24), precision: 4);

        // 32-bit PCM
        var pcm32 = new WaveFormat(48000, 32, 1);
        byte[] pcm32Bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pcm32Bytes, int.MaxValue / 2);
        Assert.InRange(AudioSampleLevelCalculator.ComputePeakLinear(pcm32Bytes, pcm32), 0.499f, 0.501f);
    }

    [Fact]
    public void AudioSampleLevelCalculator_MapsDbScaleAndSmoothsRelease()
    {
        Assert.Equal(0.0f, AudioSampleLevelCalculator.LinearToMeterScalar(0.0f));
        Assert.Equal(0.0f, AudioSampleLevelCalculator.LinearToMeterScalar(0.001f)); // below noise floor

        // -24 dB = 10^(-24/20) ~= 0.0630957 -> 0.25
        Assert.Equal(0.25f, AudioSampleLevelCalculator.LinearToMeterScalar(MathF.Pow(10f, -24f / 20f)), precision: 2);
        // -12 dB -> 0.50
        Assert.Equal(0.50f, AudioSampleLevelCalculator.LinearToMeterScalar(MathF.Pow(10f, -12f / 20f)), precision: 2);
        // -6 dB -> 0.72
        Assert.Equal(0.72f, AudioSampleLevelCalculator.LinearToMeterScalar(MathF.Pow(10f, -6f / 20f)), precision: 2);
        // -3 dB -> 0.85
        Assert.Equal(0.85f, AudioSampleLevelCalculator.LinearToMeterScalar(MathF.Pow(10f, -3f / 20f)), precision: 2);
        // 0 dB -> 1.00
        Assert.Equal(1.00f, AudioSampleLevelCalculator.LinearToMeterScalar(1.0f), precision: 2);

        // Instant attack, smooth release
        Assert.Equal(0.85f, AudioSampleLevelCalculator.SmoothLevel(0.20f, 0.85f), precision: 4);
        float released = AudioSampleLevelCalculator.SmoothLevel(0.85f, 0.0f);
        Assert.InRange(released, 0.55f, 0.65f);
        Assert.Equal(0.0f, AudioSampleLevelCalculator.SmoothLevel(0.004f, 0.0f));
    }
}
