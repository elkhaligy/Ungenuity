using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Drivers;

namespace Ungenuity.Tests;

public sealed class WirelessHeadsetDriverBaseTests
{
    [Fact]
    public async Task FallbackPollTimer_OverlapGuardPreventsConcurrentPolls()
    {
        var firstPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int activePolls = 0;
        int maxConcurrentPolls = 0;
        int pollCount = 0;

        await using var driver = new TestWirelessDriver(
            fallbackPollInterval: TimeSpan.FromMilliseconds(20),
            wakeRefreshDelay: TimeSpan.FromMilliseconds(50))
        {
            OnPollAsync = async ct =>
            {
                int current = Interlocked.Increment(ref activePolls);
                int observedMax;
                do
                {
                    observedMax = Volatile.Read(ref maxConcurrentPolls);
                }
                while (current > observedMax &&
                       Interlocked.CompareExchange(ref maxConcurrentPolls, current, observedMax) != observedMax);

                try
                {
                    if (Interlocked.Increment(ref pollCount) == 1)
                    {
                        firstPollStarted.TrySetResult();
                        await releaseFirstPoll.Task.WaitAsync(ct);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activePolls);
                }
            },
        };

        await driver.ConnectAsync();
        await firstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Let multiple timer ticks fire while the first poll is blocked.
        await Task.Delay(120);
        Assert.Equal(1, Volatile.Read(ref pollCount));
        Assert.Equal(1, Volatile.Read(ref maxConcurrentPolls));

        releaseFirstPoll.TrySetResult();
        await WaitUntilAsync(() => Volatile.Read(ref pollCount) >= 2);
        Assert.Equal(1, Volatile.Read(ref maxConcurrentPolls));
    }

    [Fact]
    public async Task WakeRefresh_CoalescesRapidSignals_AndCancelsOnStandby()
    {
        await using var driver = new TestWirelessDriver(
            fallbackPollInterval: Timeout.InfiniteTimeSpan,
            wakeRefreshDelay: TimeSpan.FromMilliseconds(100));

        await driver.ConnectAsync();
        await driver.SimulateStandbyAsync();
        Assert.Equal(HeadsetConnectionState.Standby, driver.ConnectionState);

        // Emit 3 rapid wake signals inside the debounce window.
        driver.SimulateWakeEvent();
        await Task.Delay(25);
        driver.SimulateWakeEvent();
        await Task.Delay(25);
        driver.SimulateWakeEvent();

        Assert.Equal(HeadsetConnectionState.Connected, driver.ConnectionState);
        Assert.Equal(0, driver.WakeRefreshCount);

        await WaitUntilAsync(() => driver.WakeRefreshCount == 1);
        await Task.Delay(150);
        Assert.Equal(1, driver.WakeRefreshCount);

        // Now verify cancelling a pending wake refresh by dropping back to Standby aborts it.
        await driver.SimulateStandbyAsync();
        driver.SimulateWakeEvent();
        await Task.Delay(25);
        await driver.SimulateStandbyAsync();
        await Task.Delay(180);

        Assert.Equal(HeadsetConnectionState.Standby, driver.ConnectionState);
        Assert.Equal(1, driver.WakeRefreshCount);
    }

    [Fact]
    public async Task StandbyTransitionWakeRecoveryAndStreamFault_BehaveAsDesigned()
    {
        int pollCount = 0;
        await using var driver = new TestWirelessDriver(
            fallbackPollInterval: TimeSpan.FromMilliseconds(30),
            wakeRefreshDelay: TimeSpan.FromMilliseconds(40))
        {
            OnPollAsync = _ =>
            {
                Interlocked.Increment(ref pollCount);
                return Task.CompletedTask;
            },
        };

        await driver.ConnectAsync();
        driver.SetCachedTelemetry(77, isCharging: true);
        Assert.Equal(77, driver.ReadCachedBattery());
        Assert.Equal(true, driver.ReadCachedCharging());

        // Transition to standby resets telemetry, stops polling, and keeps transport open.
        await driver.SimulateStandbyAsync();
        Assert.Equal(HeadsetConnectionState.Standby, driver.ConnectionState);
        Assert.True(driver.IsOpen);
        Assert.Equal(0, driver.CloseCount);
        Assert.Equal(-1, driver.ReadCachedBattery());
        Assert.Null(driver.ReadCachedCharging());
        Assert.True(driver.WirelessResetCount >= 1);

        int pollsWhileStandby = Volatile.Read(ref pollCount);
        await Task.Delay(100);
        Assert.Equal(pollsWhileStandby, Volatile.Read(ref pollCount));

        // Wake recovery restores Connected, runs debounced wake refresh, and restarts polling.
        driver.SimulateWakeEvent();
        Assert.Equal(HeadsetConnectionState.Connected, driver.ConnectionState);
        await WaitUntilAsync(() => driver.WakeRefreshCount == 1);
        await WaitUntilAsync(() => Volatile.Read(ref pollCount) > pollsWhileStandby);

        // Stream fault closes transport and transitions to Disconnected.
        driver.SimulateStreamFault();
        await WaitUntilAsync(() => driver.ConnectionState == HeadsetConnectionState.Disconnected);
        Assert.False(driver.IsOpen);
        Assert.Equal(1, driver.CloseCount);
    }

    [Fact]
    public async Task FallbackPollTimeout_TransitionsToStandbyWithoutClosingTransport()
    {
        await using var driver = new TestWirelessDriver(
            fallbackPollInterval: TimeSpan.FromMilliseconds(25),
            wakeRefreshDelay: TimeSpan.FromMilliseconds(50))
        {
            OnPollAsync = _ => throw new TimeoutException("Headset asleep."),
        };

        await driver.ConnectAsync();
        Assert.Equal(HeadsetConnectionState.Connected, driver.ConnectionState);

        await WaitUntilAsync(() => driver.ConnectionState == HeadsetConnectionState.Standby);
        Assert.True(driver.IsOpen);
        Assert.Equal(0, driver.CloseCount);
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

    private sealed class TestWirelessDriver(
        TimeSpan fallbackPollInterval,
        TimeSpan wakeRefreshDelay)
        : WirelessHeadsetDriverBase(
            traceLogger: null,
            queryTimeout: TimeSpan.FromMilliseconds(200),
            fallbackPollInterval: fallbackPollInterval,
            wakeRefreshDelay: wakeRefreshDelay)
    {
        private bool _isOpen;
        private int _closeCount;
        private int _wakeRefreshCount;
        private int _wirelessResetCount;

        public bool IsOpen => Volatile.Read(ref _isOpen);
        public int CloseCount => Volatile.Read(ref _closeCount);
        public int WakeRefreshCount => Volatile.Read(ref _wakeRefreshCount);
        public int WirelessResetCount => Volatile.Read(ref _wirelessResetCount);
        public bool IsLinked { get; set; } = true;
        public Func<CancellationToken, Task>? OnPollAsync { get; set; }

        public override string DisplayName => "Test Wireless Headset";
        public override HeadsetCapabilities Capabilities => HeadsetCapabilities.BatteryStatus;
        public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3Wireless;
        public override ushort? VendorId => 0x03F0;
        public override ushort? ProductId => 0x05B7;

        public int ReadCachedBattery() => CachedBatteryPercent;
        public bool? ReadCachedCharging() => CachedIsChargingFlag;

        public void SetCachedTelemetry(int batteryPercent, bool isCharging)
        {
            RecordBatteryLevel(batteryPercent);
            RecordChargingFlag(isCharging);
        }

        public Task SimulateStandbyAsync() => TransitionToStandbyAsync();

        public void SimulateWakeEvent()
        {
            HeadsetConnectionState? stateChange = EnsureConnectedFromUnsolicitedEvent(out _);
            ScheduleWakeTelemetryRefresh();
            RaiseConnectionNotifications(stateChange);
        }

        public void SimulateStreamFault() => OnSessionStreamFaulted(this, new IOException("Simulated stream fault."));

        protected override bool HasOpenTransportLocked => _isOpen;

        protected override bool IsTransportOpenAndPresentLocked() => _isOpen;

        protected override bool TryOpenTransportLocked()
        {
            _isOpen = true;
            return true;
        }

        protected override IOException CreateTransportOpenFailedException() => new("Test wireless open failed.");

        protected override Task CloseTransportCoreAsync()
        {
            if (_isOpen)
            {
                _isOpen = false;
                Interlocked.Increment(ref _closeCount);
            }

            return Task.CompletedTask;
        }

        protected override void SubscribeDeviceWatcher(EventHandler handler) { }

        protected override void UnsubscribeDeviceWatcher(EventHandler handler) { }

        protected override Task<WirelessLinkProbeResult> ProbeWirelessLinkLockedAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new WirelessLinkProbeResult(IsLinked));

        protected override Task<Action?> QueryInitialTelemetryAfterConnectLockedAsync(
            Action? probeNotification,
            CancellationToken cancellationToken) =>
            Task.FromResult<Action?>(null);

        protected override Task RefreshTelemetryAfterWakeCoreAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _wakeRefreshCount);
            return Task.CompletedTask;
        }

        protected override Task PollTelemetryCoreAsync(CancellationToken cancellationToken) =>
            OnPollAsync is not null ? OnPollAsync(cancellationToken) : Task.CompletedTask;

        protected override void ResetWirelessTelemetryLocked() => Interlocked.Increment(ref _wirelessResetCount);
    }
}
