using System.Diagnostics;
using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Protocols;
using Ungenuity.Hardware.Hid.Transport;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// USB HID wireless driver for HyperX Cloud Alpha Wireless
/// (VID 0x03F0, PID 0x098D, Usage 0xFF43:0x0202, Report ID 0x21, 31-byte interrupt reports).
/// </summary>
public sealed class CloudAlphaWirelessDriver
    : WirelessHeadsetDriverBase,
      ISidetoneControl,
      IBatteryMonitor,
      IAutoPowerOffControl,
      IVoicePromptControl,
      IHardwareMicMuteMonitor,
      IBoomMicMonitor
{
    public const string DefaultDisplayName = "HyperX Cloud Alpha Wireless";
    public const HeadsetCapabilities SupportedCapabilities =
        HeadsetCapabilities.SidetoneToggle |
        HeadsetCapabilities.BatteryStatus |
        HeadsetCapabilities.AutoPowerOff |
        HeadsetCapabilities.VoicePrompts |
        HeadsetCapabilities.HardwareMicMuteEvents |
        HeadsetCapabilities.BoomMicDetection;

    private static readonly TimeSpan DefaultWakeRefreshDelay = TimeSpan.FromMilliseconds(2000);

    private readonly IHidInterruptTransport _transport;

    private HidInterruptSession? _session;
    private int _hardwareMicMuted = -1; // -1 = unknown, 0 = unmuted, 1 = muted
    private int _boomMicAttached = -1;  // -1 = unknown/default connected, 0 = detached, 1 = attached
    private bool _sidetoneEnabled;
    private bool? _savedSidetoneEnabled;
    private int? _lastSleepTimerMinutes;
    private bool? _lastVoicePromptsEnabled;

    public CloudAlphaWirelessDriver(IHidTraceLogger? traceLogger = null)
        : this(
            new HidSharpInterruptTransport(),
            traceLogger,
            DefaultWirelessQueryTimeout,
            DefaultWirelessFallbackPollInterval,
            DefaultWakeRefreshDelay)
    {
    }

    internal CloudAlphaWirelessDriver(
        IHidInterruptTransport transport,
        IHidTraceLogger? traceLogger = null,
        TimeSpan? queryTimeout = null,
        TimeSpan? fallbackPollInterval = null,
        TimeSpan? wakeRefreshDelay = null)
        : base(
            traceLogger,
            queryTimeout,
            fallbackPollInterval,
            wakeRefreshDelay ?? DefaultWakeRefreshDelay)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public override string DisplayName => DefaultDisplayName;

    public override HeadsetCapabilities Capabilities => SupportedCapabilities;

    public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.CloudAlphaWireless;

    public override ushort? VendorId => CloudAlphaWirelessProtocol.VendorId;

    public override ushort? ProductId => CloudAlphaWirelessProtocol.ProductId;

    public IReadOnlyList<int> SupportedAutoPowerOffMinutes => CloudAlphaWirelessProtocol.SupportedSleepTimerMinutes;

    public bool? IsHardwareMicMuted => ReadTriState(ref _hardwareMicMuted);

    public bool? IsBoomMicAttached => ReadTriState(ref _boomMicAttached);

    internal bool? CachedIsCharging => CachedIsChargingFlag;

    internal int? CachedSleepTimerMinutes
    {
        get
        {
            lock (TelemetryGate)
            {
                return _lastSleepTimerMinutes;
            }
        }
    }

    internal bool? CachedVoicePromptsEnabled
    {
        get
        {
            lock (TelemetryGate)
            {
                return _lastVoicePromptsEnabled;
            }
        }
    }

    internal bool? SavedSidetoneEnabled
    {
        get
        {
            lock (TelemetryGate)
            {
                return _savedSidetoneEnabled;
            }
        }
    }

    public event EventHandler<int>? BatteryLevelChanged;

    public event EventHandler<BatteryStatus>? BatteryStatusChanged;

    public event EventHandler<bool>? HardwareMicMuteChanged;

    public event EventHandler<bool>? BoomMicAttachedChanged;

    public event EventHandler<bool>? SidetoneEnabledChanged;

    public async Task<int> GetBatteryPercentAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = CloudAlphaWirelessProtocol.BuildGetBattery();
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => CloudAlphaWirelessProtocol.IsReportMatch(
                packet.Span,
                CloudAlphaWirelessProtocol.CommandGetBattery),
            "CloudAlphaWireless.GetBattery",
            cancellationToken).ConfigureAwait(false);

        LogRawBatteryFrame(reply);

        if (!CloudAlphaWirelessProtocol.TryParseBatteryPercent(reply, out int percent))
        {
            throw new InvalidOperationException("Unexpected battery response from Cloud Alpha Wireless receiver.");
        }

        (int? levelChange, BatteryStatus? statusChange) = RecordBatteryLevel(percent);
        RaiseTelemetryNotifications(levelChange, statusChange, null, null, null);
        return percent;
    }

    public async Task<bool> IsChargingAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = CloudAlphaWirelessProtocol.BuildGetCharging();
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => CloudAlphaWirelessProtocol.IsReportMatch(
                packet.Span,
                CloudAlphaWirelessProtocol.CommandGetCharging),
            "CloudAlphaWireless.GetCharging",
            cancellationToken).ConfigureAwait(false);

        if (!CloudAlphaWirelessProtocol.TryParseChargingState(reply, out bool isCharging))
        {
            throw new InvalidOperationException("Unexpected charging status response from Cloud Alpha Wireless receiver.");
        }

        BatteryStatus? statusChange = RecordChargingFlag(isCharging);
        RaiseTelemetryNotifications(null, statusChange, null, null, null);
        return isCharging;
    }

    public Task<bool> GetSidetoneEnabledAsync(CancellationToken cancellationToken = default)
    {
        _ = EnsureConnectedSession();
        cancellationToken.ThrowIfCancellationRequested();

        lock (TelemetryGate)
        {
            return Task.FromResult(_sidetoneEnabled);
        }
    }

    public async Task SetSidetoneEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = CloudAlphaWirelessProtocol.BuildSetSidetoneEnabled(enabled);
        await ExecuteSendAsync(session, frame, cancellationToken).ConfigureAwait(false);

        bool changed;
        lock (TelemetryGate)
        {
            changed = _sidetoneEnabled != enabled;
            _sidetoneEnabled = enabled;
            _savedSidetoneEnabled = enabled;
        }

        if (changed)
        {
            SidetoneEnabledChanged?.Invoke(this, enabled);
        }
    }

    public Task<int> GetSidetoneLevelAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("HyperX Cloud Alpha Wireless sidetone is toggle-only over HID (no hardware gain level).");

    public Task SetSidetoneLevelAsync(int level, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("HyperX Cloud Alpha Wireless sidetone is toggle-only over HID (no hardware gain level).");

    public async Task<int> GetAutoPowerOffMinutesAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = CloudAlphaWirelessProtocol.BuildGetSleepTimer();
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => CloudAlphaWirelessProtocol.IsReportMatch(
                packet.Span,
                CloudAlphaWirelessProtocol.CommandGetSleepTimer),
            "CloudAlphaWireless.GetSleepTimer",
            cancellationToken).ConfigureAwait(false);

        if (!CloudAlphaWirelessProtocol.TryParseSleepTimerMinutes(reply, out int minutes))
        {
            throw new InvalidOperationException("Unexpected sleep timer response from Cloud Alpha Wireless receiver.");
        }

        lock (TelemetryGate)
        {
            _lastSleepTimerMinutes = minutes;
        }

        return minutes;
    }

    public async Task SetAutoPowerOffMinutesAsync(int minutes, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        int normalized = CloudAlphaWirelessProtocol.NormalizeSleepTimerMinutes(minutes);
        byte[] frame = CloudAlphaWirelessProtocol.BuildSetSleepTimer(normalized);
        await ExecuteSendAsync(session, frame, cancellationToken).ConfigureAwait(false);

        lock (TelemetryGate)
        {
            _lastSleepTimerMinutes = normalized;
        }
    }

    public async Task<bool> GetVoicePromptsEnabledAsync(CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] request = CloudAlphaWirelessProtocol.BuildGetVoicePrompts();
        byte[] reply = await ExecuteQueryAsync(
            session,
            request,
            packet => CloudAlphaWirelessProtocol.IsReportMatch(
                packet.Span,
                CloudAlphaWirelessProtocol.CommandGetVoicePrompts),
            "CloudAlphaWireless.GetVoicePrompts",
            cancellationToken).ConfigureAwait(false);

        if (!CloudAlphaWirelessProtocol.TryParseVoicePromptsEnabled(reply, out bool enabled))
        {
            throw new InvalidOperationException("Unexpected voice prompts response from Cloud Alpha Wireless receiver.");
        }

        lock (TelemetryGate)
        {
            _lastVoicePromptsEnabled = enabled;
        }

        return enabled;
    }

    public async Task SetVoicePromptsEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        HidInterruptSession session = EnsureConnectedSession();
        byte[] frame = CloudAlphaWirelessProtocol.BuildSetVoicePrompts(enabled);
        await ExecuteSendAsync(session, frame, cancellationToken).ConfigureAwait(false);

        lock (TelemetryGate)
        {
            _lastVoicePromptsEnabled = enabled;
        }
    }

    protected override bool HasOpenTransportLocked => _session is not null;

    protected override bool IsTransportOpenAndPresentLocked() =>
        _session is not null &&
        _transport.IsExactInterruptDevicePresent(
            CloudAlphaWirelessProtocol.VendorId,
            CloudAlphaWirelessProtocol.ProductId,
            CloudAlphaWirelessProtocol.TargetUsagePage,
            CloudAlphaWirelessProtocol.TargetUsage,
            CloudAlphaWirelessProtocol.ReportLength,
            CloudAlphaWirelessProtocol.ReportLength,
            CloudAlphaWirelessProtocol.ReportId,
            _session.DevicePath);

    protected override bool TryOpenTransportLocked()
    {
        if (!_transport.TryOpenExactInterruptStream(
                CloudAlphaWirelessProtocol.VendorId,
                CloudAlphaWirelessProtocol.ProductId,
                CloudAlphaWirelessProtocol.TargetUsagePage,
                CloudAlphaWirelessProtocol.TargetUsage,
                CloudAlphaWirelessProtocol.ReportLength,
                CloudAlphaWirelessProtocol.ReportLength,
                CloudAlphaWirelessProtocol.ReportId,
                out IHidInterruptStream? stream))
        {
            return false;
        }

        var created = new HidInterruptSession(
            stream,
            TraceLogger,
            $"{DisplayName} (0x{CloudAlphaWirelessProtocol.ProductId:X4})");
        created.InputReportReceived += OnSessionInputReportReceived;
        created.StreamFaulted += OnSessionStreamFaulted;
        _session = created;
        return true;
    }

    protected override IOException CreateTransportOpenFailedException() =>
        new(
            $"HyperX Cloud Alpha Wireless HID receiver (VID 0x{CloudAlphaWirelessProtocol.VendorId:X4}, " +
            $"PID 0x{CloudAlphaWirelessProtocol.ProductId:X4}, " +
            $"Usage 0x{CloudAlphaWirelessProtocol.TargetUsagePage:X4}:0x{CloudAlphaWirelessProtocol.TargetUsage:X4}, " +
            $"ReportLength {CloudAlphaWirelessProtocol.ReportLength}) was not found or could not be opened.");

    protected override async Task CloseTransportCoreAsync()
    {
        HidInterruptSession? session = _session;
        _session = null;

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
            byte[] linkRequest = CloudAlphaWirelessProtocol.BuildGetConnection();
            byte[] linkReply = await activeSession.QueryAsync(
                linkRequest,
                packet => CloudAlphaWirelessProtocol.IsReportMatch(
                    packet.Span,
                    CloudAlphaWirelessProtocol.CommandGetConnection),
                QueryTimeout,
                cancellationToken,
                operationName: "CloudAlphaWireless.GetConnection").ConfigureAwait(false);

            bool linked = CloudAlphaWirelessProtocol.TryParseConnectionState(linkReply, out bool isConnected) && isConnected;
            return new WirelessLinkProbeResult(linked);
        }
        catch (TimeoutException)
        {
            return new WirelessLinkProbeResult(false);
        }
    }

    protected override async Task<Action?> QueryInitialTelemetryAfterConnectLockedAsync(
        Action? probeNotification,
        CancellationToken cancellationToken)
    {
        (int? batteryLevel, BatteryStatus? batteryStatus, bool? micMute) =
            await QueryInitialTelemetryBestEffortAsync(_session!, cancellationToken).ConfigureAwait(false);

        return () => RaiseTelemetryNotifications(batteryLevel, batteryStatus, micMute, null, null);
    }

    protected override async Task RefreshTelemetryAfterHotPlugReconnectAsync(CancellationToken cancellationToken)
    {
        HidInterruptSession? session = Volatile.Read(ref _session);
        if (session is null)
        {
            return;
        }

        (int? level, BatteryStatus? status, bool? mute) =
            await QueryInitialTelemetryBestEffortAsync(session, cancellationToken).ConfigureAwait(false);

        if (!cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            RaiseTelemetryNotifications(level, status, mute, null, null);
        }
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

        bool? sidetoneToRaise = null;
        bool? savedSidetone;
        lock (TelemetryGate)
        {
            savedSidetone = _savedSidetoneEnabled;
        }

        if (savedSidetone.HasValue && !cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            try
            {
                byte[] frame = CloudAlphaWirelessProtocol.BuildSetSidetoneEnabled(savedSidetone.Value);
                await session.SendAsync(frame, cancellationToken).ConfigureAwait(false);

                lock (TelemetryGate)
                {
                    if (_sidetoneEnabled != savedSidetone.Value)
                    {
                        _sidetoneEnabled = savedSidetone.Value;
                        sidetoneToRaise = savedSidetone.Value;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Best-effort sidetone re-apply on wake.
            }
        }

        if (!cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            RaiseTelemetryNotifications(level, status, micMute, null, sidetoneToRaise);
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
            CloudAlphaWirelessProtocol.BuildGetBattery(),
            p => CloudAlphaWirelessProtocol.IsReportMatch(p.Span, CloudAlphaWirelessProtocol.CommandGetBattery),
            QueryTimeout,
            cancellationToken,
            "CloudAlphaWireless.PollBattery").ConfigureAwait(false);

        LogRawBatteryFrame(reply);

        if (CloudAlphaWirelessProtocol.TryParseBatteryPercent(reply, out int percent))
        {
            (int? level, BatteryStatus? status) = RecordBatteryLevel(percent);
            RaiseTelemetryNotifications(level, status, null, null, null);
        }
    }

    protected override void ResetWirelessTelemetryLocked()
    {
        _lastSleepTimerMinutes = null;
        _lastVoicePromptsEnabled = null;
        _sidetoneEnabled = false;
        Interlocked.Exchange(ref _hardwareMicMuted, -1);
        Interlocked.Exchange(ref _boomMicAttached, -1);
    }

    private HidInterruptSession EnsureConnectedSession()
    {
        ThrowIfDisposed();

        HidInterruptSession? session = Volatile.Read(ref _session);
        if (session is null || ConnectionState != HeadsetConnectionState.Connected)
        {
            throw new InvalidOperationException("HyperX Cloud Alpha Wireless headset is not connected.");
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
            if (IsWakeRefreshPending)
            {
                throw new InvalidOperationException("Headset is still waking from standby.", ex);
            }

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

        if (!CloudAlphaWirelessProtocol.TryParseUnsolicitedEvent(report.Span, out var parsed))
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        int? batteryLevelToRaise = null;
        BatteryStatus? batteryStatusToRaise = null;
        bool? micMuteToRaise = null;
        bool? boomMicToRaise = null;
        bool? sidetoneToRaise = null;
        bool wokeFromStandby = false;

        switch (parsed.Kind)
        {
            case CloudAlphaWirelessProtocol.AlphaEventKind.PowerState:
                if (parsed.BoolValue)
                {
                    stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out _);
                    wokeFromStandby = true;
                }
                else
                {
                    stateChangeToRaise = TransitionToStandbyFromUnsolicitedEvent();
                }
                break;

            case CloudAlphaWirelessProtocol.AlphaEventKind.Charging:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out wokeFromStandby);
                batteryStatusToRaise = RecordChargingFlag(parsed.BoolValue);
                break;

            case CloudAlphaWirelessProtocol.AlphaEventKind.MicMute:
                micMuteToRaise = RecordTriState(ref _hardwareMicMuted, parsed.BoolValue);
                break;

            case CloudAlphaWirelessProtocol.AlphaEventKind.BoomMic:
                boomMicToRaise = RecordTriState(ref _boomMicAttached, parsed.BoolValue);
                break;

            case CloudAlphaWirelessProtocol.AlphaEventKind.Sidetone:
                lock (TelemetryGate)
                {
                    bool changed = _sidetoneEnabled != parsed.BoolValue;
                    _sidetoneEnabled = parsed.BoolValue;
                    _savedSidetoneEnabled = parsed.BoolValue;
                    if (changed)
                    {
                        sidetoneToRaise = parsed.BoolValue;
                    }
                }
                break;
        }

        if (wokeFromStandby && !IsDisposed)
        {
            ScheduleWakeTelemetryRefresh();
        }

        RaiseConnectionNotifications(stateChangeToRaise);
        RaiseTelemetryNotifications(batteryLevelToRaise, batteryStatusToRaise, micMuteToRaise, boomMicToRaise, sidetoneToRaise);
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
                CloudAlphaWirelessProtocol.BuildGetBattery(),
                p => CloudAlphaWirelessProtocol.IsReportMatch(p.Span, CloudAlphaWirelessProtocol.CommandGetBattery),
                QueryTimeout,
                cancellationToken,
                "CloudAlphaWireless.GetBattery").ConfigureAwait(false);

            LogRawBatteryFrame(batReply);

            if (CloudAlphaWirelessProtocol.TryParseBatteryPercent(batReply, out int percent))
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
                CloudAlphaWirelessProtocol.BuildGetCharging(),
                p => CloudAlphaWirelessProtocol.IsReportMatch(p.Span, CloudAlphaWirelessProtocol.CommandGetCharging),
                QueryTimeout,
                cancellationToken,
                "CloudAlphaWireless.GetCharging").ConfigureAwait(false);

            if (CloudAlphaWirelessProtocol.TryParseChargingState(chgReply, out bool isCharging))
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
                CloudAlphaWirelessProtocol.BuildGetMicMute(),
                p => CloudAlphaWirelessProtocol.IsReportMatch(p.Span, CloudAlphaWirelessProtocol.CommandGetMicMute),
                QueryTimeout,
                cancellationToken,
                "CloudAlphaWireless.GetMicMute").ConfigureAwait(false);

            if (CloudAlphaWirelessProtocol.TryParseMicMute(muteReply, out bool muted))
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
            byte[] sleepReply = await session.QueryAsync(
                CloudAlphaWirelessProtocol.BuildGetSleepTimer(),
                p => CloudAlphaWirelessProtocol.IsReportMatch(p.Span, CloudAlphaWirelessProtocol.CommandGetSleepTimer),
                QueryTimeout,
                cancellationToken,
                "CloudAlphaWireless.GetSleepTimer").ConfigureAwait(false);

            if (CloudAlphaWirelessProtocol.TryParseSleepTimerMinutes(sleepReply, out int minutes))
            {
                lock (TelemetryGate)
                {
                    _lastSleepTimerMinutes = minutes;
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial sleep timer read.
        }

        try
        {
            byte[] promptsReply = await session.QueryAsync(
                CloudAlphaWirelessProtocol.BuildGetVoicePrompts(),
                p => CloudAlphaWirelessProtocol.IsReportMatch(p.Span, CloudAlphaWirelessProtocol.CommandGetVoicePrompts),
                QueryTimeout,
                cancellationToken,
                "CloudAlphaWireless.GetVoicePrompts").ConfigureAwait(false);

            if (CloudAlphaWirelessProtocol.TryParseVoicePromptsEnabled(promptsReply, out bool enabled))
            {
                lock (TelemetryGate)
                {
                    _lastVoicePromptsEnabled = enabled;
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Best-effort initial voice prompts read.
        }

        return (batteryLevel, batteryStatus, micMute);
    }

    private void LogRawBatteryFrame(byte[] reply)
    {
        string hex = CloudAlphaWirelessProtocol.FormatHexFrame(reply);
        string message = $"DEBUG Battery 0x0B raw frame ({reply.Length}B): {hex}";
        Debug.WriteLine($"[CloudAlphaWireless] {message}");
        LogTraceInfo(message);
    }

    private void RaiseTelemetryNotifications(
        int? batteryLevel,
        BatteryStatus? batteryStatus,
        bool? micMute,
        bool? boomMicAttached,
        bool? sidetoneEnabled)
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

        if (boomMicAttached.HasValue)
        {
            BoomMicAttachedChanged?.Invoke(this, boomMicAttached.Value);
        }

        if (sidetoneEnabled.HasValue)
        {
            SidetoneEnabledChanged?.Invoke(this, sidetoneEnabled.Value);
        }
    }
}
