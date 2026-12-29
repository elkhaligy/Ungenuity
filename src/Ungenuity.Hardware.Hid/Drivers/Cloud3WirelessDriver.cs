using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Protocols;
using Ungenuity.Hardware.Hid.Transport;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// USB HID wireless driver for HyperX Cloud III Wireless (VID 0x03F0, PID 0x05B7 / 0x0C9D / 0x0FCC, Usage 0xFF13:0x0001).
/// Protocol attribution (MIT): HyperHeadset (cloud_iii_wireless.rs) and HyperXWM (TrayApp.cs).
/// </summary>
public sealed class Cloud3WirelessDriver
    : WirelessHeadsetDriverBase,
      ISidetoneControl,
      IBatteryMonitor,
      IAutoPowerOffControl,
      IHardwareMicMuteMonitor
{
    public const string DefaultDisplayName = "HyperX Cloud III Wireless";
    public const HeadsetCapabilities SupportedCapabilities =
        HeadsetCapabilities.SidetoneToggle |
        HeadsetCapabilities.SidetoneLevel |
        HeadsetCapabilities.BatteryStatus |
        HeadsetCapabilities.AutoPowerOff |
        HeadsetCapabilities.HardwareMicMuteEvents;

    private static readonly TimeSpan DefaultSidetoneReadbackDelay = TimeSpan.FromMilliseconds(250);

    private readonly IHidInterruptTransport _transport;
    private readonly IReadOnlyList<ushort> _candidateProductIds;
    private readonly TimeSpan _sidetoneReadbackDelay;

    private HidInterruptSession? _session;
    private ushort? _activeProductId;
    private int _lastSidetoneLevelPercent = -1;
    private int _hardwareMicMuted = -1; // -1 = unknown, 0 = unmuted, 1 = muted

    public Cloud3WirelessDriver(ushort? preferredProductId = null, IHidTraceLogger? traceLogger = null)
        : this(
            new HidSharpInterruptTransport(),
            preferredProductId,
            traceLogger,
            DefaultWirelessQueryTimeout,
            DefaultWirelessFallbackPollInterval,
            DefaultSidetoneReadbackDelay,
            DefaultWirelessWakeRefreshDelay)
    {
    }

    internal Cloud3WirelessDriver(
        IHidInterruptTransport transport,
        ushort? preferredProductId = null,
        IHidTraceLogger? traceLogger = null,
        TimeSpan? queryTimeout = null,
        TimeSpan? fallbackPollInterval = null,
        TimeSpan? sidetoneReadbackDelay = null,
        TimeSpan? wakeRefreshDelay = null)
        : base(
            traceLogger,
            queryTimeout,
            fallbackPollInterval,
            wakeRefreshDelay ?? DefaultWirelessWakeRefreshDelay)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _sidetoneReadbackDelay = sidetoneReadbackDelay ?? DefaultSidetoneReadbackDelay;
        if (_sidetoneReadbackDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sidetoneReadbackDelay));
        }

        _candidateProductIds = BuildCandidateProductIds(preferredProductId);
    }

    public override string DisplayName => DefaultDisplayName;

    public override HeadsetCapabilities Capabilities => SupportedCapabilities;

    public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3Wireless;

    public override ushort? VendorId => Cloud3WirelessPacketBuilder.VendorId;

    public override ushort? ProductId => _activeProductId ?? _candidateProductIds[0];

    public SidetoneGainRange SidetoneGainRange => SidetoneGainRange.DiscreteSteps0To5;

    public bool? IsHardwareMicMuted => ReadTriState(ref _hardwareMicMuted);

    internal int? CachedSidetoneLevelPercent
    {
        get
        {
            lock (TelemetryGate)
            {
                return _lastSidetoneLevelPercent >= 0 ? _lastSidetoneLevelPercent : null;
            }
        }
    }

    public event EventHandler<int>? BatteryLevelChanged;

    public event EventHandler<BatteryStatus>? BatteryStatusChanged;

    public event EventHandler<bool>? HardwareMicMuteChanged;

    public async Task<int> GetBatteryPercentAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3WirelessPacketBuilder.BuildGetBattery(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetBattery),
            "Cloud3Wireless.GetBattery",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3WirelessPacketBuilder.TryParseBatteryPercent(reply, out int percent))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (invalid or unavailable battery reading).");
        }

        (int? levelChange, BatteryStatus? statusChange) = RecordBatteryLevel(percent);
        RaiseTelemetryNotifications(levelChange, statusChange, null);
        return percent;
    }

    public async Task<bool> IsChargingAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3WirelessPacketBuilder.BuildGetCharging(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetCharging),
            "Cloud3Wireless.GetCharging",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3WirelessPacketBuilder.TryParseChargingStatus(reply, out bool isCharging, out _))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (charging status unavailable).");
        }

        BatteryStatus? statusChange = RecordChargingFlag(isCharging);
        RaiseTelemetryNotifications(null, statusChange, null);
        return isCharging;
    }

    public async Task<bool> GetSidetoneEnabledAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3WirelessPacketBuilder.BuildGetSidetoneEnabled(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetSidetoneToggle),
            "Cloud3Wireless.GetSidetoneEnabled",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3WirelessPacketBuilder.TryParseSidetoneEnabled(reply, out bool enabled))
        {
            throw new InvalidOperationException("Unexpected sidetone response from Cloud III Wireless receiver.");
        }

        return enabled;
    }

    public async Task SetSidetoneEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = Cloud3WirelessPacketBuilder.BuildSetSidetoneEnabled(enabled, session.MaxOutputReportLength);
        await ExecuteSendAsync(session, frame, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetSidetoneLevelAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3WirelessPacketBuilder.BuildGetSidetoneVolume(session.MaxOutputReportLength);

        // The 0x05B7/0x0C9D/0x0FCC dongle serves a 1-query lazy cache on GET 0x88: query #1 triggers
        // the RF refresh and query #2 returns the settled hardware value.
        _ = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetSidetoneVolume),
            "Cloud3Wireless.GetSidetoneLevel.Prime",
            cancellationToken).ConfigureAwait(false);

        if (_sidetoneReadbackDelay > TimeSpan.Zero)
        {
            await Task.Delay(_sidetoneReadbackDelay, cancellationToken).ConfigureAwait(false);
        }

        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetSidetoneVolume),
            "Cloud3Wireless.GetSidetoneLevel",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3WirelessPacketBuilder.TryParseSidetoneVolumePercent(reply, out int percent))
        {
            throw new InvalidOperationException("Unexpected sidetone level response from Cloud III Wireless receiver.");
        }

        RecordSidetoneLevelPercent(percent);
        return percent;
    }

    public async Task SetSidetoneLevelAsync(int level, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte step = Cloud3WirelessPacketBuilder.PercentToSidetoneVolume(level);
        byte[] frame = Cloud3WirelessPacketBuilder.BuildSetSidetoneVolumeClamped(step, session.MaxOutputReportLength);
        await ExecuteSendAsync(session, frame, cancellationToken).ConfigureAwait(false);
        RecordSidetoneLevelPercent(Cloud3WirelessPacketBuilder.SidetoneVolumeToPercent(step));
    }

    public async Task<int> GetAutoPowerOffMinutesAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3WirelessPacketBuilder.BuildGetAutoPowerOff(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetAutoPowerOff),
            "Cloud3Wireless.GetAutoPowerOff",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3WirelessPacketBuilder.TryParseAutoPowerOffMinutes(reply, out int minutes))
        {
            throw new InvalidOperationException("Unexpected auto power-off response from Cloud III Wireless receiver.");
        }

        return minutes;
    }

    public async Task SetAutoPowerOffMinutesAsync(int minutes, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = Cloud3WirelessPacketBuilder.BuildSetAutoPowerOff(minutes, session.MaxOutputReportLength);
        await ExecuteSendAsync(session, frame, cancellationToken).ConfigureAwait(false);
    }

    protected override bool HasOpenTransportLocked => _session is not null;

    protected override bool IsTransportOpenAndPresentLocked() =>
        _session is not null &&
        _activeProductId.HasValue &&
        _transport.IsInterruptDevicePresent(
            Cloud3WirelessPacketBuilder.VendorId,
            _activeProductId.Value,
            Cloud3WirelessPacketBuilder.TargetUsagePage,
            Cloud3WirelessPacketBuilder.TargetUsage,
            Cloud3WirelessPacketBuilder.MinFrameLength,
            Cloud3WirelessPacketBuilder.MinFrameLength,
            Cloud3WirelessPacketBuilder.ReportId,
            _session.DevicePath);

    protected override bool TryOpenTransportLocked()
    {
        foreach (ushort pid in _candidateProductIds)
        {
            if (_transport.TryOpenInterruptStream(
                    Cloud3WirelessPacketBuilder.VendorId,
                    pid,
                    Cloud3WirelessPacketBuilder.TargetUsagePage,
                    Cloud3WirelessPacketBuilder.TargetUsage,
                    Cloud3WirelessPacketBuilder.MinFrameLength,
                    Cloud3WirelessPacketBuilder.MinFrameLength,
                    Cloud3WirelessPacketBuilder.ReportId,
                    out IHidInterruptStream? stream))
            {
                var created = new HidInterruptSession(stream, TraceLogger, $"{DisplayName} (0x{pid:X4})");
                created.InputReportReceived += OnSessionInputReportReceived;
                created.StreamFaulted += OnSessionStreamFaulted;
                _session = created;
                _activeProductId = pid;
                return true;
            }
        }

        return false;
    }

    protected override IOException CreateTransportOpenFailedException() =>
        new(
            $"HyperX Cloud III Wireless HID receiver (VID 0x{Cloud3WirelessPacketBuilder.VendorId:X4}, " +
            $"PIDs {string.Join(" / ", _candidateProductIds.Select(static p => $"0x{p:X4}"))}, " +
            $"Usage 0x{Cloud3WirelessPacketBuilder.TargetUsagePage:X4}:0x{Cloud3WirelessPacketBuilder.TargetUsage:X4}) " +
            "was not found or could not be opened.");

    protected override async Task CloseTransportCoreAsync()
    {
        HidInterruptSession? session = _session;
        _session = null;
        _activeProductId = null;

        if (session is null)
        {
            return;
        }

        session.InputReportReceived -= OnSessionInputReportReceived;
        session.StreamFaulted -= OnSessionStreamFaulted;
        await session.DisposeAsync().ConfigureAwait(false);
    }

    protected override void SubscribeDeviceWatcher(EventHandler handler) =>
        _transport.DevicesChanged += handler;

    protected override void UnsubscribeDeviceWatcher(EventHandler handler) =>
        _transport.DevicesChanged -= handler;

    protected override async Task<WirelessLinkProbeResult> ProbeWirelessLinkLockedAsync(CancellationToken cancellationToken)
    {
        HidInterruptSession activeSession = _session!;
        try
        {
            byte[] linkRequest = Cloud3WirelessPacketBuilder.BuildGetWirelessStatus(activeSession.MaxOutputReportLength);
            byte[] linkReply = await activeSession.QueryAsync(
                linkRequest,
                packet => Cloud3WirelessPacketBuilder.IsReportMatch(packet.Span, Cloud3WirelessPacketBuilder.CommandGetWirelessStatus),
                QueryTimeout,
                cancellationToken,
                operationName: "Cloud3Wireless.GetLinkStatus").ConfigureAwait(false);

            bool linked = Cloud3WirelessPacketBuilder.TryParseWirelessStatus(linkReply, out bool isConnected) && isConnected;
            return new WirelessLinkProbeResult(linked);
        }
        catch (TimeoutException)
        {
            // Dongle stream is open, but headset is powered off or out of range.
            return new WirelessLinkProbeResult(false);
        }
    }

    protected override async Task<Action?> QueryInitialTelemetryAfterConnectLockedAsync(
        Action? probeNotification,
        CancellationToken cancellationToken)
    {
        (int? batteryLevel, BatteryStatus? batteryStatus, bool? micMute) =
            await QueryInitialTelemetryBestEffortAsync(_session!, cancellationToken).ConfigureAwait(false);

        return () => RaiseTelemetryNotifications(batteryLevel, batteryStatus, micMute);
    }

    protected override async Task RefreshTelemetryAfterWakeCoreAsync(CancellationToken cancellationToken)
    {
        HidInterruptSession? session = Volatile.Read(ref _session);
        if (session is null)
        {
            return;
        }

        (int? level, BatteryStatus? status, bool? micMute) =
            await QueryInitialTelemetryBestEffortAsync(session, cancellationToken).ConfigureAwait(false);

        if (!cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            RaiseTelemetryNotifications(level, status, micMute);
        }
    }

    protected override async Task PollTelemetryCoreAsync(CancellationToken cancellationToken)
    {
        HidInterruptSession? session = Volatile.Read(ref _session);
        if (session is null)
        {
            return;
        }

        byte[] reply = await session.QueryAsync(
            Cloud3WirelessPacketBuilder.BuildGetBattery(session.MaxOutputReportLength),
            p => Cloud3WirelessPacketBuilder.IsReportMatch(p.Span, Cloud3WirelessPacketBuilder.CommandGetBattery),
            QueryTimeout,
            cancellationToken,
            "Cloud3Wireless.PollBattery").ConfigureAwait(false);

        if (Cloud3WirelessPacketBuilder.TryParseBatteryPercent(reply, out int percent))
        {
            (int? level, BatteryStatus? status) = RecordBatteryLevel(percent);
            RaiseTelemetryNotifications(level, status, null);
        }
        else
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
        }
    }

    protected override void ResetWirelessTelemetryLocked()
    {
        _lastSidetoneLevelPercent = -1;
        Interlocked.Exchange(ref _hardwareMicMuted, -1);
    }

    private HidInterruptSession EnsureConnectedSession()
    {
        ThrowIfDisposed();

        HidInterruptSession? session = Volatile.Read(ref _session);
        if (session is null || ConnectionState != HeadsetConnectionState.Connected)
        {
            throw new InvalidOperationException("HyperX Cloud III Wireless headset is not connected.");
        }

        return session;
    }

    private async Task<byte[]> ExecuteQueryAsync(
        HidInterruptSession session,
        byte[] request,
        Func<ReadOnlyMemory<byte>, bool> matcher,
        string operationName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await session.QueryAsync(
                request,
                matcher,
                QueryTimeout,
                cancellationToken,
                operationName).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (powered off or out of range).", ex);
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ExecuteSendAsync(
        HidInterruptSession session,
        byte[] frame,
        CancellationToken cancellationToken)
    {
        try
        {
            await session.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void OnSessionInputReportReceived(object? sender, ReadOnlyMemory<byte> report)
    {
        if (IsDisposed)
        {
            return;
        }

        if (!Cloud3WirelessPacketBuilder.TryParseUnsolicitedEvent(report.Span, out var parsed))
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        int? batteryLevelToRaise = null;
        BatteryStatus? batteryStatusToRaise = null;
        bool? micMuteToRaise = null;
        bool wokeFromStandby = false;

        switch (parsed.Kind)
        {
            case Cloud3WirelessPacketBuilder.WirelessEventKind.WirelessStatus:
                if (parsed.BoolValue)
                {
                    stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                }
                else
                {
                    stateChangeToRaise = TransitionToStandbyFromUnsolicitedEvent();
                }
                break;

            case Cloud3WirelessPacketBuilder.WirelessEventKind.Battery:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                (batteryLevelToRaise, batteryStatusToRaise) = RecordBatteryLevel(parsed.IntValue);
                break;

            case Cloud3WirelessPacketBuilder.WirelessEventKind.Charging:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                batteryStatusToRaise = RecordChargingFlag(parsed.BoolValue);
                break;

            case Cloud3WirelessPacketBuilder.WirelessEventKind.MicMute:
                micMuteToRaise = RecordTriState(ref _hardwareMicMuted, parsed.BoolValue);
                break;
        }

        RaiseConnectionNotifications(stateChangeToRaise);
        RaiseTelemetryNotifications(batteryLevelToRaise, batteryStatusToRaise, micMuteToRaise);

        if (wokeFromStandby && !IsDisposed)
        {
            ScheduleWakeTelemetryRefresh();
        }
    }

    private async Task<(int? BatteryLevel, BatteryStatus? BatteryStatus, bool? MicMute)> QueryInitialTelemetryBestEffortAsync(
        HidInterruptSession session,
        CancellationToken cancellationToken)
    {
        int? batteryLevel = null;
        BatteryStatus? batteryStatus = null;
        bool? micMute = null;

        try
        {
            byte[] batReply = await session.QueryAsync(
                Cloud3WirelessPacketBuilder.BuildGetBattery(session.MaxOutputReportLength),
                p => Cloud3WirelessPacketBuilder.IsReportMatch(p.Span, Cloud3WirelessPacketBuilder.CommandGetBattery),
                QueryTimeout,
                cancellationToken,
                "Cloud3Wireless.GetBattery").ConfigureAwait(false);

            if (Cloud3WirelessPacketBuilder.TryParseBatteryPercent(batReply, out int percent))
            {
                (batteryLevel, batteryStatus) = RecordBatteryLevel(percent);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial battery read; fallback poll and async events will populate if needed.
        }

        try
        {
            byte[] chgReply = await session.QueryAsync(
                Cloud3WirelessPacketBuilder.BuildGetCharging(session.MaxOutputReportLength),
                p => Cloud3WirelessPacketBuilder.IsReportMatch(p.Span, Cloud3WirelessPacketBuilder.CommandGetCharging),
                QueryTimeout,
                cancellationToken,
                "Cloud3Wireless.GetCharging").ConfigureAwait(false);

            if (Cloud3WirelessPacketBuilder.TryParseChargingStatus(chgReply, out bool isCharging, out _))
            {
                BatteryStatus? chgStatus = RecordChargingFlag(isCharging);
                if (chgStatus is not null)
                {
                    batteryStatus = chgStatus;
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial charging read.
        }

        try
        {
            byte[] muteReply = await session.QueryAsync(
                Cloud3WirelessPacketBuilder.BuildGetMicMute(session.MaxOutputReportLength),
                p => Cloud3WirelessPacketBuilder.IsReportMatch(p.Span, Cloud3WirelessPacketBuilder.CommandGetMicMute),
                QueryTimeout,
                cancellationToken,
                "Cloud3Wireless.GetMicMute").ConfigureAwait(false);

            if (Cloud3WirelessPacketBuilder.TryParseMicMute(muteReply, out bool muted))
            {
                micMute = RecordTriState(ref _hardwareMicMuted, muted);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial mic mute read.
        }

        try
        {
            byte[] stVolReply = await session.QueryAsync(
                Cloud3WirelessPacketBuilder.BuildGetSidetoneVolume(session.MaxOutputReportLength),
                p => Cloud3WirelessPacketBuilder.IsReportMatch(p.Span, Cloud3WirelessPacketBuilder.CommandGetSidetoneVolume),
                QueryTimeout,
                cancellationToken,
                "Cloud3Wireless.GetSidetoneLevel").ConfigureAwait(false);

            if (Cloud3WirelessPacketBuilder.TryParseSidetoneVolumePercent(stVolReply, out int stPercent))
            {
                RecordSidetoneLevelPercent(stPercent);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial sidetone volume read.
        }

        return (batteryLevel, batteryStatus, micMute);
    }

    private void RecordSidetoneLevelPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        lock (TelemetryGate)
        {
            _lastSidetoneLevelPercent = clamped;
        }
    }

    private void RaiseTelemetryNotifications(int? batteryLevel, BatteryStatus? batteryStatus, bool? micMute)
    {
        if (batteryLevel.HasValue)
        {
            BatteryLevelChanged?.Invoke(this, batteryLevel.Value);
        }

        if (batteryStatus is not null)
        {
            BatteryStatusChanged?.Invoke(this, batteryStatus);
        }

        if (micMute.HasValue)
        {
            HardwareMicMuteChanged?.Invoke(this, micMute.Value);
        }
    }

    private static IReadOnlyList<ushort> BuildCandidateProductIds(ushort? preferredProductId)
    {
        if (!preferredProductId.HasValue)
        {
            return Cloud3WirelessPacketBuilder.ProductIds;
        }

        var list = new List<ushort> { preferredProductId.Value };
        foreach (ushort pid in Cloud3WirelessPacketBuilder.ProductIds)
        {
            if (pid != preferredProductId.Value)
            {
                list.Add(pid);
            }
        }

        return list;
    }
}
