using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Protocols;
using Ungenuity.Hardware.Hid.Transport;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// USB HID wireless driver for HyperX Cloud III S Wireless (VID 0x03F0, PID 0x06BE / 0x02CC, Usage 0x01C0:0x0001).
/// Protocol attribution (MIT / Public Domain): cloud3s-web-control (PROTOCOL.md / hyperx_cloud3s.py),
/// HaloBattery, HyperHeadset (cloud_iii_s_wireless.rs), and HeadsetControl #486.
/// </summary>
public sealed class Cloud3SWirelessDriver
    : WirelessHeadsetDriverBase,
      ISidetoneControl,
      IBatteryMonitor,
      IAutoPowerOffControl,
      IVoicePromptControl,
      IHardwareMicMuteMonitor,
      IHardwareEqControl
{
    public const string DefaultDisplayName = "HyperX Cloud III S Wireless";
    public const HeadsetCapabilities SupportedCapabilities =
        HeadsetCapabilities.SidetoneToggle |
        HeadsetCapabilities.SidetoneLevel |
        HeadsetCapabilities.BatteryStatus |
        HeadsetCapabilities.AutoPowerOff |
        HeadsetCapabilities.VoicePrompts |
        HeadsetCapabilities.HardwareEq |
        HeadsetCapabilities.HardwareMicMuteEvents;

    private static readonly TimeSpan DefaultInterWriteDelay =
        TimeSpan.FromMilliseconds(Cloud3SWirelessPacketBuilder.DefaultInterWriteDelayMs);

    private readonly IHidInterruptTransport _transport;
    private readonly IReadOnlyList<ushort> _candidateProductIds;
    private readonly TimeSpan _interWriteDelay;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private HidInterruptSession? _session;
    private ushort? _activeProductId;
    private int _lastSidetoneLevelPercent = -1;
    private int _hardwareMicMuted = -1;
    private bool? _hardwareEqEnabled;

    public Cloud3SWirelessDriver(ushort? preferredProductId = null, IHidTraceLogger? traceLogger = null)
        : this(
            new HidSharpInterruptTransport(),
            preferredProductId,
            traceLogger,
            DefaultWirelessQueryTimeout,
            DefaultInterWriteDelay,
            DefaultWirelessFallbackPollInterval,
            DefaultWirelessWakeRefreshDelay)
    {
    }

    internal Cloud3SWirelessDriver(
        IHidInterruptTransport transport,
        ushort? preferredProductId = null,
        IHidTraceLogger? traceLogger = null,
        TimeSpan? queryTimeout = null,
        TimeSpan? interWriteDelay = null,
        TimeSpan? fallbackPollInterval = null,
        TimeSpan? wakeRefreshDelay = null)
        : base(
            traceLogger,
            queryTimeout,
            fallbackPollInterval,
            wakeRefreshDelay ?? DefaultWirelessWakeRefreshDelay)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _interWriteDelay = interWriteDelay ?? DefaultInterWriteDelay;
        if (_interWriteDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interWriteDelay));
        }

        _candidateProductIds = BuildCandidateProductIds(preferredProductId);
    }

    public override string DisplayName => DefaultDisplayName;

    public override HeadsetCapabilities Capabilities => SupportedCapabilities;

    public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3SWireless;

    public override ushort? VendorId => Cloud3SWirelessPacketBuilder.VendorId;

    public override ushort? ProductId => _activeProductId ?? _candidateProductIds[0];

    public SidetoneGainRange SidetoneGainRange => SidetoneGainRange.Symmetric6Db;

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
        byte[] request = Cloud3SWirelessPacketBuilder.BuildGetBattery(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                packet.Span,
                Cloud3SWirelessPacketBuilder.CommandGetBattery),
            "Cloud3SWireless.GetBattery",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3SWirelessPacketBuilder.TryParseBatteryPercent(reply, out int percent))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (invalid or 0xFF battery reading).");
        }

        (int? levelChange, BatteryStatus? statusChange) = RecordBatteryLevel(percent);
        RaiseTelemetryNotifications(levelChange, statusChange, null);
        return percent;
    }

    public async Task<bool> IsChargingAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3SWirelessPacketBuilder.BuildGetCharging(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                packet.Span,
                Cloud3SWirelessPacketBuilder.CommandGetCharging),
            "Cloud3SWireless.GetCharging",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3SWirelessPacketBuilder.TryParseChargingStatus(reply, out bool isCharging, out _))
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
        byte[] request = Cloud3SWirelessPacketBuilder.BuildGetSidetoneEnabled(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                packet.Span,
                Cloud3SWirelessPacketBuilder.CommandGetSidetone),
            "Cloud3SWireless.GetSidetoneEnabled",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3SWirelessPacketBuilder.TryParseSidetoneEnabled(reply, out bool enabled))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (sidetone state unavailable).");
        }

        return enabled;
    }

    public async Task SetSidetoneEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = Cloud3SWirelessPacketBuilder.BuildSetSidetoneEnabled(enabled, session.MaxOutputReportLength);
        await SendWithPacingAsync(session, [frame], cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetSidetoneLevelAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3SWirelessPacketBuilder.BuildGetSidetoneLevel(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                packet.Span,
                Cloud3SWirelessPacketBuilder.CommandGetSidetoneLevel),
            "Cloud3SWireless.GetSidetoneLevel",
            cancellationToken).ConfigureAwait(false);

        // NOTE: While connected (GET 0x02 == 0x02), 0xFF represents -1 dB (42%), NOT a standby sentinel.
        if (!Cloud3SWirelessPacketBuilder.TryParseSidetoneLevelSignedByte(reply, out sbyte levelDb, out _))
        {
            throw new InvalidOperationException("Unexpected sidetone level response from Cloud III S Wireless receiver.");
        }

        int percent = Cloud3SWirelessPacketBuilder.SidetoneLevelDbToPercent(levelDb);
        RecordSidetoneLevelPercent(percent);
        return percent;
    }

    public async Task SetSidetoneLevelAsync(int level, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        int clampedPercent = Math.Clamp(level, 0, 100);
        sbyte levelDb = Cloud3SWirelessPacketBuilder.PercentToSidetoneLevelDb(clampedPercent);
        byte[] frame = Cloud3SWirelessPacketBuilder.BuildSetSidetoneLevelDb(levelDb, session.MaxOutputReportLength);
        await SendWithPacingAsync(session, [frame], cancellationToken).ConfigureAwait(false);
        RecordSidetoneLevelPercent(Cloud3SWirelessPacketBuilder.SidetoneLevelDbToPercent(levelDb));
    }

    public async Task<int> GetAutoPowerOffMinutesAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3SWirelessPacketBuilder.BuildGetAutoPowerOff(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                packet.Span,
                Cloud3SWirelessPacketBuilder.CommandGetAutoPowerOff),
            "Cloud3SWireless.GetAutoPowerOff",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3SWirelessPacketBuilder.TryParseAutoPowerOffMinutes(reply, out int minutes))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (auto power-off reading unavailable).");
        }

        return minutes;
    }

    public async Task SetAutoPowerOffMinutesAsync(int minutes, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = Cloud3SWirelessPacketBuilder.BuildSetAutoPowerOff(minutes, session.MaxOutputReportLength);
        await SendWithPacingAsync(session, [frame], cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> GetVoicePromptsEnabledAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = Cloud3SWirelessPacketBuilder.BuildGetVoicePrompts(session.MaxOutputReportLength);
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                packet.Span,
                Cloud3SWirelessPacketBuilder.CommandGetVoicePrompts),
            "Cloud3SWireless.GetVoicePrompts",
            cancellationToken).ConfigureAwait(false);

        if (!Cloud3SWirelessPacketBuilder.TryParseVoicePromptsEnabled(reply, out bool enabled))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset is in standby (voice prompts state unavailable).");
        }

        return enabled;
    }

    public async Task SetVoicePromptsEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = Cloud3SWirelessPacketBuilder.BuildSetVoicePrompts(enabled, session.MaxOutputReportLength);
        await SendWithPacingAsync(session, [frame], cancellationToken).ConfigureAwait(false);
    }

    public Task<bool?> GetHardwareEqEnabledAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        lock (TelemetryGate)
        {
            return Task.FromResult(_hardwareEqEnabled);
        }
    }

    public async Task SetHardwareEqEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();

        if (!enabled)
        {
            IReadOnlyList<byte[]> flatPackets = Cloud3SWirelessPacketBuilder.BuildFlatEqPackets(session.MaxOutputReportLength);
            await SendWithPacingAsync(session, flatPackets, cancellationToken).ConfigureAwait(false);
        }

        lock (TelemetryGate)
        {
            _hardwareEqEnabled = enabled;
        }
    }

    public async Task ApplyHardwareEqAsync(EqProfile eqProfile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eqProfile);
        HidInterruptSession session = EnsureConnectedSession();

        IReadOnlyList<byte[]> packets = Cloud3SWirelessPacketBuilder.BuildSetEqProfile(
            eqProfile,
            session.MaxOutputReportLength);
        await SendWithPacingAsync(session, packets, cancellationToken).ConfigureAwait(false);

        lock (TelemetryGate)
        {
            _hardwareEqEnabled = true;
        }
    }

    protected override bool HasOpenTransportLocked => _session is not null;

    protected override bool IsTransportOpenAndPresentLocked() =>
        _session is not null &&
        _activeProductId.HasValue &&
        _transport.IsInterruptDevicePresent(
            Cloud3SWirelessPacketBuilder.VendorId,
            _activeProductId.Value,
            Cloud3SWirelessPacketBuilder.TargetUsagePage,
            Cloud3SWirelessPacketBuilder.TargetUsage,
            Cloud3SWirelessPacketBuilder.MinFrameLength,
            Cloud3SWirelessPacketBuilder.MinFrameLength,
            Cloud3SWirelessPacketBuilder.CommandReportId,
            _session.DevicePath);

    protected override bool TryOpenTransportLocked()
    {
        foreach (ushort pid in _candidateProductIds)
        {
            if (_transport.TryOpenInterruptStream(
                    Cloud3SWirelessPacketBuilder.VendorId,
                    pid,
                    Cloud3SWirelessPacketBuilder.TargetUsagePage,
                    Cloud3SWirelessPacketBuilder.TargetUsage,
                    Cloud3SWirelessPacketBuilder.MinFrameLength,
                    Cloud3SWirelessPacketBuilder.MinFrameLength,
                    Cloud3SWirelessPacketBuilder.CommandReportId,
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
            $"HyperX Cloud III S Wireless HID receiver (VID 0x{Cloud3SWirelessPacketBuilder.VendorId:X4}, " +
            $"Usage 0x{Cloud3SWirelessPacketBuilder.TargetUsagePage:X4}:0x{Cloud3SWirelessPacketBuilder.TargetUsage:X4}) " +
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

    protected override void DisposeAdditionalResources() => _writeLock.Dispose();

    protected override async Task<WirelessLinkProbeResult> ProbeWirelessLinkLockedAsync(CancellationToken cancellationToken)
    {
        HidInterruptSession activeSession = _session!;
        try
        {
            byte[] linkRequest = Cloud3SWirelessPacketBuilder.BuildGetLinkStatus(activeSession.MaxOutputReportLength);
            byte[] linkReply = await activeSession.QueryAsync(
                linkRequest,
                packet => Cloud3SWirelessPacketBuilder.IsCommandReply(
                    packet.Span,
                    Cloud3SWirelessPacketBuilder.CommandGetLink),
                QueryTimeout,
                cancellationToken,
                operationName: "Cloud3SWireless.GetLinkStatus").ConfigureAwait(false);

            bool linked = Cloud3SWirelessPacketBuilder.TryParseLinkStatus(
                linkReply,
                out bool isConnected,
                out _) && isConnected;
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
            Cloud3SWirelessPacketBuilder.BuildGetBattery(session.MaxOutputReportLength),
            p => Cloud3SWirelessPacketBuilder.IsCommandReply(p.Span, Cloud3SWirelessPacketBuilder.CommandGetBattery),
            QueryTimeout,
            cancellationToken,
            "Cloud3SWireless.PollBattery").ConfigureAwait(false);

        if (Cloud3SWirelessPacketBuilder.TryParseBatteryPercent(reply, out int percent))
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
            throw new InvalidOperationException("HyperX Cloud III S Wireless headset is not connected.");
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

    private async Task SendWithPacingAsync(
        HidInterruptSession session,
        IReadOnlyList<byte[]> frames,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < frames.Count; i++)
            {
                await session.SendAsync(frames[i], cancellationToken).ConfigureAwait(false);
                if (_interWriteDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_interWriteDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void OnSessionInputReportReceived(object? sender, ReadOnlyMemory<byte> report)
    {
        if (IsDisposed)
        {
            return;
        }

        if (!Cloud3SWirelessPacketBuilder.TryParseNotification(report.Span, out var notification))
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        int? batteryLevelToRaise = null;
        BatteryStatus? batteryStatusToRaise = null;
        bool? micMuteToRaise = null;
        bool wokeFromStandby = false;

        switch (notification.Kind)
        {
            case Cloud3SWirelessPacketBuilder.Cloud3SEventKind.HeadsetLink:
                if (notification.BoolValue)
                {
                    stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                }
                else
                {
                    stateChangeToRaise = TransitionToStandbyFromUnsolicitedEvent();
                }
                break;

            case Cloud3SWirelessPacketBuilder.Cloud3SEventKind.Battery:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                (batteryLevelToRaise, batteryStatusToRaise) = RecordBatteryLevel(notification.IntValue);
                break;

            case Cloud3SWirelessPacketBuilder.Cloud3SEventKind.Charging:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                batteryStatusToRaise = RecordChargingFlag(notification.BoolValue);
                break;

            case Cloud3SWirelessPacketBuilder.Cloud3SEventKind.MicMute:
                micMuteToRaise = RecordTriState(ref _hardwareMicMuted, notification.BoolValue);
                break;

            case Cloud3SWirelessPacketBuilder.Cloud3SEventKind.Sidetone:
                // Sidetone toggle notifications are recognized safely without disrupting queries.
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
                Cloud3SWirelessPacketBuilder.BuildGetBattery(session.MaxOutputReportLength),
                p => Cloud3SWirelessPacketBuilder.IsCommandReply(p.Span, Cloud3SWirelessPacketBuilder.CommandGetBattery),
                QueryTimeout,
                cancellationToken,
                "Cloud3SWireless.GetBattery").ConfigureAwait(false);

            if (Cloud3SWirelessPacketBuilder.TryParseBatteryPercent(batReply, out int percent))
            {
                (batteryLevel, batteryStatus) = RecordBatteryLevel(percent);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial battery read.
        }

        try
        {
            byte[] chgReply = await session.QueryAsync(
                Cloud3SWirelessPacketBuilder.BuildGetCharging(session.MaxOutputReportLength),
                p => Cloud3SWirelessPacketBuilder.IsCommandReply(p.Span, Cloud3SWirelessPacketBuilder.CommandGetCharging),
                QueryTimeout,
                cancellationToken,
                "Cloud3SWireless.GetCharging").ConfigureAwait(false);

            if (Cloud3SWirelessPacketBuilder.TryParseChargingStatus(chgReply, out bool isCharging, out _))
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
                Cloud3SWirelessPacketBuilder.BuildGetMicMute(session.MaxOutputReportLength),
                p => Cloud3SWirelessPacketBuilder.IsCommandReply(p.Span, Cloud3SWirelessPacketBuilder.CommandGetMicMute),
                QueryTimeout,
                cancellationToken,
                "Cloud3SWireless.GetMicMute").ConfigureAwait(false);

            if (Cloud3SWirelessPacketBuilder.TryParseMicMute(muteReply, out bool muted))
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
            byte[] sidetoneLevelReply = await session.QueryAsync(
                Cloud3SWirelessPacketBuilder.BuildGetSidetoneLevel(session.MaxOutputReportLength),
                p => Cloud3SWirelessPacketBuilder.IsCommandReply(p.Span, Cloud3SWirelessPacketBuilder.CommandGetSidetoneLevel),
                QueryTimeout,
                cancellationToken,
                "Cloud3SWireless.GetSidetoneLevel").ConfigureAwait(false);

            if (Cloud3SWirelessPacketBuilder.TryParseSidetoneLevelSignedByte(sidetoneLevelReply, out sbyte levelDb, out _))
            {
                RecordSidetoneLevelPercent(Cloud3SWirelessPacketBuilder.SidetoneLevelDbToPercent(levelDb));
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial sidetone level read; older firmware may not reply.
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
            return Cloud3SWirelessPacketBuilder.ProductIds;
        }

        var list = new List<ushort> { preferredProductId.Value };
        foreach (ushort pid in Cloud3SWirelessPacketBuilder.ProductIds)
        {
            if (pid != preferredProductId.Value)
            {
                list.Add(pid);
            }
        }

        return list;
    }
}
