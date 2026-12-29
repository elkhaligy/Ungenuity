using System.Diagnostics.CodeAnalysis;
using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Hardware.Hid.Drivers;
using Ungenuity.Hardware.Hid.Protocols;
using Ungenuity.Hardware.Hid.Transport;

namespace Ungenuity.Tests;

public sealed class Cloud3WiredDriverTests
{
    [Fact]
    public void DriverMetadata_MatchesWiredHeadsetCapabilities()
    {
        var transport = new FakeHidFeatureTransport();
        var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);

        Assert.Equal(Cloud3WiredDriver.DefaultDisplayName, driver.DisplayName);
        Assert.Equal(
            HeadsetCapabilities.SidetoneToggle | HeadsetCapabilities.SidetoneLevel,
            driver.Capabilities);
        Assert.False(driver.Capabilities.HasFlag(HeadsetCapabilities.BatteryStatus));
        Assert.False(driver.Capabilities.HasFlag(HeadsetCapabilities.AutoPowerOff));
        Assert.False(driver.Capabilities.HasFlag(HeadsetCapabilities.VoicePrompts));
        Assert.False(driver.IsConnected);
        Assert.IsAssignableFrom<IHeadsetDriver>(driver);
        Assert.IsAssignableFrom<ISidetoneControl>(driver);
    }

    [Fact]
    public async Task ConnectAndDisconnect_TransitionsConnectionStateSafelyAndIdempotently()
    {
        var stream = new FakeHidFeatureStream();
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);

        var events = new List<bool>();
        driver.ConnectionChanged += (_, connected) => events.Add(connected);

        await driver.ConnectAsync();
        Assert.True(driver.IsConnected);
        Assert.Equal([true], events);

        // Calling ConnectAsync again while present should not reopen or emit duplicate events.
        await driver.ConnectAsync();
        Assert.Equal(1, transport.OpenCount);
        Assert.Equal([true], events);

        await driver.DisconnectAsync();
        Assert.False(driver.IsConnected);
        Assert.True(stream.IsDisposed);
        Assert.Equal([true, false], events);

        // Repeated DisconnectAsync must be a safe no-op.
        await driver.DisconnectAsync();
        Assert.Equal([true, false], events);
    }

    [Fact]
    public async Task QueryMethods_PrepopulateReportIdAndParseBufferIndex2()
    {
        var stream = new FakeHidFeatureStream
        {
            SidetoneEnabledResponse = 0x01,
            SidetoneGainResponse = 0xDF, // 50%
        };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        bool enabled = await driver.GetSidetoneEnabledAsync();
        byte rawGain = await driver.GetSidetoneLevelRawAsync();
        int percent = await driver.GetSidetoneLevelAsync();

        Assert.True(enabled);
        Assert.Equal(0xDF, rawGain);
        Assert.Equal(50, percent);

        Assert.Equal(3, stream.GetFeaturePrepopulatedReportIds.Count);
        Assert.All(stream.GetFeaturePrepopulatedReportIds, id => Assert.Equal(0x20, id));
    }

    [Fact]
    public async Task SetSidetoneEnabled_TrueWithInRangeGain_SkipsDefaultGainInitialization()
    {
        var stream = new FakeHidFeatureStream { SidetoneGainResponse = 0xDF };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        await driver.SetSidetoneEnabledAsync(true);

        Assert.Collection(
            stream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x05, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x86, 0x01));
    }

    [Fact]
    public async Task SetSidetoneEnabled_TrueWithOutOfRangeGain_InitializesAndSavesDefaultGain()
    {
        var stream = new FakeHidFeatureStream { SidetoneGainResponse = 0x00 };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        await driver.SetSidetoneEnabledAsync(true);

        Assert.Collection(
            stream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x05, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x85, 0xF0),
            frame => AssertFramePrefix(frame, 0x20, 0x87, 0x01),
            frame => AssertFramePrefix(frame, 0x20, 0x86, 0x01));
    }

    [Fact]
    public async Task SetSidetoneEnabled_FalseAndSetLevel_SendExactClampedFrames()
    {
        var stream = new FakeHidFeatureStream();
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        await driver.SetSidetoneEnabledAsync(false);
        await driver.SetSidetoneLevelAsync(-25);
        await driver.SetSidetoneLevelAsync(150);

        Assert.Collection(
            stream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x86, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x85, 0xC4),
            frame => AssertFramePrefix(frame, 0x20, 0x85, 0xFA));
    }

    [Fact]
    public async Task IoFailureDuringWrite_SafelyDisconnectsAndAllowsReconnect()
    {
        var failingStream = new FakeHidFeatureStream { ThrowIoOnSetFeature = true };
        var transport = new FakeHidFeatureTransport { CurrentStream = failingStream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);

        var events = new List<bool>();
        driver.ConnectionChanged += (_, connected) => events.Add(connected);

        await driver.ConnectAsync();
        await Assert.ThrowsAsync<IOException>(() => driver.SetSidetoneLevelAsync(50));

        Assert.False(driver.IsConnected);
        Assert.True(failingStream.IsDisposed);
        Assert.Equal([true, false], events);

        // Reconnecting with a healthy stream works cleanly.
        var healthyStream = new FakeHidFeatureStream();
        transport.CurrentStream = healthyStream;
        await driver.ConnectAsync();

        Assert.True(driver.IsConnected);
        await driver.SetSidetoneLevelAsync(100);
        AssertFramePrefix(Assert.Single(healthyStream.SentFrames), 0x20, 0x85, 0xFA);
    }

    [Fact]
    public async Task DeviceListChanged_HandlesUnplugAndAutoReconnectWithoutCrashing()
    {
        var initialStream = new FakeHidFeatureStream();
        var transport = new FakeHidFeatureTransport { CurrentStream = initialStream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);

        var disconnectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<bool>();

        driver.ConnectionChanged += (_, connected) =>
        {
            events.Add(connected);
            if (!connected && events.Count == 2)
            {
                disconnectTcs.TrySetResult(true);
            }
            else if (connected && events.Count == 3)
            {
                reconnectTcs.TrySetResult(true);
            }
        };

        await driver.ConnectAsync();

        // Simulate physical USB unplug.
        transport.IsPresent = false;
        transport.CurrentStream = null;
        transport.RaiseDevicesChanged();

        await disconnectTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(driver.IsConnected);
        Assert.True(initialStream.IsDisposed);

        // Simulate physical USB replug.
        var repluggedStream = new FakeHidFeatureStream();
        transport.IsPresent = true;
        transport.CurrentStream = repluggedStream;
        transport.RaiseDevicesChanged();

        await reconnectTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(driver.IsConnected);
        Assert.Equal([true, false, true], events);
    }

    [Fact]
    public async Task ConcurrentCalls_AreSerializedBySemaphoreSlimWithoutInterleaving()
    {
        var stream = new FakeHidFeatureStream { SidetoneEnabledResponse = 0x01 };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.FromMilliseconds(40));
        await driver.ConnectAsync();

        var queryTask = driver.GetSidetoneEnabledAsync();
        var writeTask = driver.SetSidetoneLevelAsync(50);

        bool enabled = await queryTask;
        await writeTask;

        Assert.True(enabled);
        Assert.Equal(["Set:06", "Get:20", "Set:85"], stream.OperationTrace);
    }

    [Fact]
    public async Task TraceLogger_LogsConnectDisconnectSetFeatureTxAndGetFeatureRx()
    {
        var stream = new FakeHidFeatureStream { SidetoneEnabledResponse = 0x01 };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        var traceLogger = new RecordingTraceLogger();
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero, traceLogger);

        await driver.ConnectAsync();
        bool enabled = await driver.GetSidetoneEnabledAsync();
        await driver.SetSidetoneLevelAsync(50);
        await driver.DisconnectAsync();

        Assert.True(enabled);

        const string expectedLabel = "HyperX Cloud III Wired (0x089D)";
        Assert.Contains(traceLogger.InfoEntries, e => e.Label == expectedLabel && e.Message.Contains("Connected", StringComparison.Ordinal));
        Assert.Contains(traceLogger.InfoEntries, e => e.Label == expectedLabel && e.Message.Contains("Disconnected", StringComparison.Ordinal));

        Assert.Contains(traceLogger.TxEntries, e =>
            e.Label == expectedLabel &&
            e.Report.Length == Cloud3WiredPacketBuilder.ReportLength &&
            e.Report[0] == 0x20 &&
            e.Report[1] == 0x06);
        Assert.Contains(traceLogger.TxEntries, e =>
            e.Label == expectedLabel &&
            e.Report.Length == Cloud3WiredPacketBuilder.ReportLength &&
            e.Report[0] == 0x20 &&
            e.Report[1] == 0x85 &&
            e.Report[2] == 0xDF);

        Assert.Contains(traceLogger.RxEntries, e =>
            e.Label == expectedLabel &&
            e.Report.Length == Cloud3WiredPacketBuilder.ReportLength &&
            e.Report[0] == 0x20 &&
            e.Report[1] == 0x06 &&
            e.Report[2] == 0x01);
    }

    [Fact]
    public async Task WindowsStandard0x05And0x06Responses_Parse0xEDAsInRangeAndSkipRecoveryWrites()
    {
        var stream = new FakeHidFeatureStream
        {
            SimulateLinuxDoubledReportId = false,
            ResponseStatusByte = 0x01,
            SidetoneEnabledResponse = 0x01,
            SidetoneGainResponse = 0xED,
        };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        Assert.True(await driver.GetSidetoneEnabledAsync());
        Assert.Equal(0xED, await driver.GetSidetoneLevelRawAsync());

        stream.SidetoneEnabledResponse = 0x00;
        Assert.False(await driver.GetSidetoneEnabledAsync());

        stream.SentFrames.Clear();
        await driver.SetSidetoneEnabledAsync(true);

        Assert.Collection(
            stream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x05, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x86, 0x01));
    }

    [Fact]
    public async Task LinuxDoubled0x20Response_Parses0xEDAsInRangeAndDoesNotEmit85F0Or8701()
    {
        var stream = new FakeHidFeatureStream
        {
            SimulateLinuxDoubledReportId = true,
            ResponseStatusByte = 0x01,
            SidetoneEnabledResponse = 0x01,
            SidetoneGainResponse = 0xED,
        };
        var transport = new FakeHidFeatureTransport { CurrentStream = stream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        Assert.True(await driver.GetSidetoneEnabledAsync());
        Assert.Equal(0xED, await driver.GetSidetoneLevelRawAsync());

        stream.SidetoneEnabledResponse = 0x00;
        Assert.False(await driver.GetSidetoneEnabledAsync());

        stream.SentFrames.Clear();
        await driver.SetSidetoneEnabledAsync(true);

        Assert.Collection(
            stream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x05, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x86, 0x01));
    }

    [Fact]
    public async Task SaveDefaultGain_OutOfRangeRecoveryRunsAtMostOncePerDriverInstanceAcrossReconnect()
    {
        var firstStream = new FakeHidFeatureStream
        {
            SidetoneGainResponse = 0x00,
            ThrowIoOnSaveDefaultGain = true,
        };
        var transport = new FakeHidFeatureTransport { CurrentStream = firstStream, IsPresent = true };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);
        await driver.ConnectAsync();

        await Assert.ThrowsAsync<IOException>(() => driver.SetSidetoneEnabledAsync(true));
        Assert.False(driver.IsConnected);
        Assert.Collection(
            firstStream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x05, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x85, 0xF0),
            frame => AssertFramePrefix(frame, 0x20, 0x87, 0x01));

        // Reconnect with a new stream that still reports out-of-range gain 0x00.
        // The driver must still apply safe volatile gain (20 85 F0) and enable sidetone (20 86 01),
        // but MUST NOT send 20 87 01 a second time.
        var secondStream = new FakeHidFeatureStream { SidetoneGainResponse = 0x00 };
        transport.CurrentStream = secondStream;
        await driver.ConnectAsync();

        await driver.SetSidetoneEnabledAsync(true);

        Assert.Collection(
            secondStream.SentFrames,
            frame => AssertFramePrefix(frame, 0x20, 0x05, 0x00),
            frame => AssertFramePrefix(frame, 0x20, 0x85, 0xF0),
            frame => AssertFramePrefix(frame, 0x20, 0x86, 0x01));
    }

    [Theory]
    [InlineData(0x03CC, @"\\?\hid#vid_03f0&pid_03cc&mi_04&col01#fake")]
    [InlineData(0x0ACE, @"\\?\hid#vid_03f0&pid_0ace&mi_05&col04#fake")]
    public async Task NewWiredRevisions_ConnectWithoutCol02OrMi03PathAndUseSameProtocol(
        ushort expectedPid,
        string nonStandardPath)
    {
        var stream = new FakeHidFeatureStream
        {
            CustomDevicePath = nonStandardPath,
            SidetoneEnabledResponse = 0x01,
            SidetoneGainResponse = 0xDF,
        };
        var transport = new FakeHidFeatureTransport
        {
            CurrentStream = stream,
            IsPresent = true,
            MatchProductId = expectedPid,
        };
        var traceLogger = new RecordingTraceLogger();
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero, traceLogger, expectedPid);

        await driver.ConnectAsync();
        Assert.True(driver.IsConnected);
        Assert.Equal(expectedPid, driver.ProductId);

        Assert.True(await driver.GetSidetoneEnabledAsync());
        Assert.Equal(50, await driver.GetSidetoneLevelAsync());
        await driver.SetSidetoneEnabledAsync(false);

        Assert.Contains(stream.SentFrames, frame => frame[0] == 0x20 && frame[1] == 0x86 && frame[2] == 0x00);

        string expectedLabel = $"HyperX Cloud III Wired (0x{expectedPid:X4})";
        Assert.Contains(traceLogger.InfoEntries, e => e.Label == expectedLabel && e.Message.Contains("Connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConnectAsync_WhenNotFound_ErrorMessageListsAllSupportedWiredPids()
    {
        var transport = new FakeHidFeatureTransport { IsPresent = false };
        await using var driver = new Cloud3WiredDriver(transport, TimeSpan.Zero);

        IOException ex = await Assert.ThrowsAsync<IOException>(() => driver.ConnectAsync());
        Assert.Contains("0x089D", ex.Message, StringComparison.Ordinal);
        Assert.Contains("0x03CC", ex.Message, StringComparison.Ordinal);
        Assert.Contains("0x0ACE", ex.Message, StringComparison.Ordinal);
    }

    private static void AssertFramePrefix(byte[] frame, byte b0, byte b1, byte b2)
    {
        Assert.Equal(Cloud3WiredPacketBuilder.ReportLength, frame.Length);
        Assert.Equal(b0, frame[0]);
        Assert.Equal(b1, frame[1]);
        Assert.Equal(b2, frame[2]);
    }

    private sealed class FakeHidFeatureTransport : IHidFeatureTransport
    {
        public event EventHandler? DevicesChanged;

        public FakeHidFeatureStream? CurrentStream { get; set; }
        public bool IsPresent { get; set; }
        public ushort? MatchProductId { get; set; }
        public int OpenCount { get; private set; }

        public bool TryOpenFeatureStream(
            ushort vendorId,
            ushort productId,
            ushort usagePage,
            ushort usage,
            int expectedFeatureReportLength,
            [NotNullWhen(true)] out IHidFeatureStream? stream)
        {
            if (IsPresent && CurrentStream is not null &&
                (!MatchProductId.HasValue || MatchProductId.Value == productId))
            {
                OpenCount++;
                stream = CurrentStream;
                return true;
            }

            stream = null;
            return false;
        }

        public bool IsDevicePresent(
            ushort vendorId,
            ushort productId,
            ushort usagePage,
            ushort usage,
            int expectedFeatureReportLength,
            string? devicePath = null) =>
            IsPresent &&
            CurrentStream is not null &&
            (!MatchProductId.HasValue || MatchProductId.Value == productId) &&
            (string.IsNullOrEmpty(devicePath) ||
             string.Equals(CurrentStream.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));

        public void RaiseDevicesChanged() => DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class FakeHidFeatureStream : IHidFeatureStream
    {
        private byte _lastQueryCommand;

        public string? CustomDevicePath { get; set; }
        public string DevicePath => CustomDevicePath ?? @"\\?\hid#vid_03f0&pid_089d&mi_03&col02#fake";
        public bool IsDisposed { get; private set; }
        public bool ThrowIoOnSetFeature { get; set; }
        public bool ThrowIoOnSaveDefaultGain { get; set; }
        public bool SimulateLinuxDoubledReportId { get; set; }
        public byte? ResponseStatusByte { get; set; }
        public byte SidetoneEnabledResponse { get; set; } = 0x00;
        public byte SidetoneGainResponse { get; set; } = 0xDF;

        public List<byte[]> SentFrames { get; } = [];
        public List<byte> GetFeaturePrepopulatedReportIds { get; } = [];
        public List<string> OperationTrace { get; } = [];

        public void SetFeature(byte[] buffer)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (ThrowIoOnSetFeature)
            {
                throw new IOException("Simulated HID write failure.");
            }

            SentFrames.Add((byte[])buffer.Clone());
            _lastQueryCommand = buffer[1];
            OperationTrace.Add($"Set:{buffer[1]:X2}");

            if (ThrowIoOnSaveDefaultGain && buffer[1] == Cloud3WiredPacketBuilder.CommandSaveDefaultGain)
            {
                throw new IOException("Simulated USB reset on 0x87 save default gain.");
            }
        }

        public void GetFeature(byte[] buffer)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            GetFeaturePrepopulatedReportIds.Add(buffer[0]);
            OperationTrace.Add($"Get:{buffer[0]:X2}");

            byte statusByte = ResponseStatusByte ?? _lastQueryCommand;
            byte valueByte = _lastQueryCommand switch
            {
                Cloud3WiredPacketBuilder.CommandGetSidetoneToggle => SidetoneEnabledResponse,
                Cloud3WiredPacketBuilder.CommandGetSidetoneLevel => SidetoneGainResponse,
                _ => 0x00,
            };

            if (SimulateLinuxDoubledReportId)
            {
                buffer[0] = Cloud3WiredPacketBuilder.ReportId;
                buffer[1] = Cloud3WiredPacketBuilder.ReportId;
                buffer[2] = statusByte;
                buffer[3] = valueByte;
            }
            else
            {
                buffer[0] = Cloud3WiredPacketBuilder.ReportId;
                buffer[1] = statusByte;
                buffer[2] = valueByte;
            }
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class RecordingTraceLogger : IHidTraceLogger
    {
        public bool IsEnabled { get; set; } = true;
        public string LogFilePath => "memory";

        public List<(string Label, byte[] Report)> TxEntries { get; } = [];
        public List<(string Label, byte[] Report)> RxEntries { get; } = [];
        public List<(string Label, string Message)> InfoEntries { get; } = [];

        public void LogTx(string deviceLabel, ReadOnlySpan<byte> report) =>
            TxEntries.Add((deviceLabel, report.ToArray()));

        public void LogRx(string deviceLabel, ReadOnlySpan<byte> report) =>
            RxEntries.Add((deviceLabel, report.ToArray()));

        public void LogTimeout(string deviceLabel, string operation, TimeSpan timeout) { }

        public void LogInfo(string deviceLabel, string message) =>
            InfoEntries.Add((deviceLabel, message));
    }
}
