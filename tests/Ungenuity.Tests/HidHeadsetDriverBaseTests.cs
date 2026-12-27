using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Drivers;

namespace Ungenuity.Tests;

public sealed class HidHeadsetDriverBaseTests
{
    [Fact]
    public async Task ConnectAndDisconnect_TransitionsStateWithoutDuplicateOpensOrEvents()
    {
        var traceLogger = new RecordingTraceLogger();
        await using var driver = new TestHidDriver(traceLogger);
        var stateEvents = new List<HeadsetConnectionState>();
        var boolEvents = new List<bool>();
        driver.ConnectionStateChanged += (_, state) => stateEvents.Add(state);
        driver.ConnectionChanged += (_, connected) => boolEvents.Add(connected);

        await driver.ConnectAsync();
        Assert.True(driver.IsConnected);
        Assert.Equal(HeadsetConnectionState.Connected, driver.ConnectionState);
        Assert.Equal(1, driver.OpenCount);
        Assert.Equal(1, driver.WatcherSubscribeCount);
        Assert.Equal([HeadsetConnectionState.Connected], stateEvents);
        Assert.Equal([true], boolEvents);

        // Repeated ConnectAsync while already open and present must reuse existing transport.
        await driver.ConnectAsync();
        Assert.Equal(1, driver.OpenCount);
        Assert.Equal(1, driver.WatcherSubscribeCount);
        Assert.Equal([HeadsetConnectionState.Connected], stateEvents);

        await driver.DisconnectAsync();
        Assert.False(driver.IsConnected);
        Assert.Equal(HeadsetConnectionState.Disconnected, driver.ConnectionState);
        Assert.Equal(1, driver.CloseCount);
        Assert.Equal(1, driver.WatcherUnsubscribeCount);
        Assert.Equal(1, driver.ResetCount);
        Assert.Equal([HeadsetConnectionState.Connected, HeadsetConnectionState.Disconnected], stateEvents);
        Assert.Equal([true, false], boolEvents);

        // Repeated DisconnectAsync must be a safe no-op.
        await driver.DisconnectAsync();
        Assert.Equal(1, driver.CloseCount);
        Assert.Equal(1, driver.WatcherUnsubscribeCount);
        Assert.Equal([HeadsetConnectionState.Connected, HeadsetConnectionState.Disconnected], stateEvents);
        Assert.Contains(traceLogger.InfoMessages, m => m.Contains("Disconnected.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotentUnderConcurrentAndSequentialCalls()
    {
        var driver = new TestHidDriver();
        var stateEvents = new List<HeadsetConnectionState>();
        driver.ConnectionStateChanged += (_, state) =>
        {
            lock (stateEvents)
            {
                stateEvents.Add(state);
            }
        };

        await driver.ConnectAsync();
        stateEvents.Clear();

        Task[] disposeTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await driver.DisposeAsync()))
            .ToArray();
        await Task.WhenAll(disposeTasks);

        // Sequential re-dispose must also be a no-op.
        await driver.DisposeAsync();

        Assert.Equal(1, driver.CloseCount);
        Assert.Equal(1, driver.WatcherUnsubscribeCount);
        Assert.Equal(1, driver.ResetCount);
        Assert.Equal([HeadsetConnectionState.Disconnected], stateEvents);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => driver.ConnectAsync());
        await driver.DisconnectAsync(); // Safe no-op after disposal
    }

    [Fact]
    public async Task HotPlugWatcher_HandlesRemoveReplugAndKeepsWatcherArmedAfterIoException()
    {
        await using var driver = new TestHidDriver();
        var stateEvents = new List<HeadsetConnectionState>();
        var eventsLock = new Lock();

        driver.ConnectionStateChanged += (_, state) =>
        {
            lock (eventsLock)
            {
                stateEvents.Add(state);
            }
        };

        await driver.ConnectAsync();
        Assert.Equal(HeadsetConnectionState.Connected, driver.ConnectionState);

        // Simulate physical unplug.
        driver.DevicePresent = false;
        driver.RaiseDevicesChanged();
        await WaitUntilAsync(() => driver.ConnectionState == HeadsetConnectionState.Disconnected);
        Assert.Equal(1, driver.CloseCount);

        // Simulate flaky replug where reopen throws IOException — watcher must stay armed.
        driver.DevicePresent = true;
        driver.ThrowOnHotPlugReopen = new IOException("Transient open failure.");
        driver.RaiseDevicesChanged();
        await WaitUntilAsync(() => driver.OpenCount >= 2 && driver.CloseCount >= 2);
        Assert.Equal(HeadsetConnectionState.Disconnected, driver.ConnectionState);
        Assert.Equal(0, driver.WatcherUnsubscribeCount);

        // Subsequent replug event recovers cleanly.
        driver.ThrowOnHotPlugReopen = null;
        driver.RaiseDevicesChanged();
        await WaitUntilAsync(() => driver.ConnectionState == HeadsetConnectionState.Connected);

        lock (eventsLock)
        {
            Assert.Equal(HeadsetConnectionState.Connected, stateEvents[^1]);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "Timed out waiting for expected condition.");
    }

    private sealed class TestHidDriver(IHidTraceLogger? traceLogger = null) : HidHeadsetDriverBase(traceLogger)
    {
        private EventHandler? _watcherHandler;
        private bool _isOpen;
        private int _openCount;
        private int _closeCount;
        private int _resetCount;
        private int _watcherSubscribeCount;
        private int _watcherUnsubscribeCount;

        public bool DevicePresent { get; set; } = true;
        public Exception? ThrowOnHotPlugReopen { get; set; }

        public int OpenCount => Volatile.Read(ref _openCount);
        public int CloseCount => Volatile.Read(ref _closeCount);
        public int ResetCount => Volatile.Read(ref _resetCount);
        public int WatcherSubscribeCount => Volatile.Read(ref _watcherSubscribeCount);
        public int WatcherUnsubscribeCount => Volatile.Read(ref _watcherUnsubscribeCount);

        public override string DisplayName => "Test HID Headset";
        public override HeadsetCapabilities Capabilities => HeadsetCapabilities.SidetoneToggle;
        public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3Wired;
        public override ushort? VendorId => 0x03F0;
        public override ushort? ProductId => 0x089D;

        public void RaiseDevicesChanged() => _watcherHandler?.Invoke(this, EventArgs.Empty);

        protected override bool HasOpenTransportLocked => _isOpen;

        protected override bool IsTransportOpenAndPresentLocked() => _isOpen && DevicePresent;

        protected override bool TryOpenTransportLocked()
        {
            if (!DevicePresent)
            {
                return false;
            }

            Interlocked.Increment(ref _openCount);
            _isOpen = true;
            return true;
        }

        protected override IOException CreateTransportOpenFailedException() => new("Test HID open failed.");

        protected override Task CloseTransportCoreAsync()
        {
            if (_isOpen)
            {
                _isOpen = false;
                Interlocked.Increment(ref _closeCount);
            }

            return Task.CompletedTask;
        }

        protected override void SubscribeDeviceWatcher(EventHandler handler)
        {
            Interlocked.Increment(ref _watcherSubscribeCount);
            _watcherHandler += handler;
        }

        protected override void UnsubscribeDeviceWatcher(EventHandler handler)
        {
            Interlocked.Increment(ref _watcherUnsubscribeCount);
            _watcherHandler -= handler;
        }

        protected override void OnDisconnectedResetState() => Interlocked.Increment(ref _resetCount);

        protected override Task<HotPlugReconnectResult> OnHotPlugTransportReopenedLockedAsync(CancellationToken cancellationToken)
        {
            if (ThrowOnHotPlugReopen is not null)
            {
                throw ThrowOnHotPlugReopen;
            }

            return base.OnHotPlugTransportReopenedLockedAsync(cancellationToken);
        }
    }

    private sealed class RecordingTraceLogger : IHidTraceLogger
    {
        public bool IsEnabled { get; set; } = true;
        public string LogFilePath => "memory";
        public List<string> InfoMessages { get; } = [];
        public void LogTx(string deviceLabel, ReadOnlySpan<byte> report) { }
        public void LogRx(string deviceLabel, ReadOnlySpan<byte> report) { }
        public void LogTimeout(string deviceLabel, string operation, TimeSpan timeout) { }
        public void LogInfo(string deviceLabel, string message)
        {
            lock (InfoMessages)
            {
                InfoMessages.Add(message);
            }
        }
    }
}
