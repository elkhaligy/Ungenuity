using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Protocols;
using Ungenuity.Hardware.Hid.Transport;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// USB HID wireless driver for the Kingston HyperX Cloud II Wireless
/// (VID 0x0951, PID 0x1718, Usage 0xFF13:0x0001, 62-byte reports).
/// Supports verified Sidetone ON/OFF (0x19), Auto Shut-Off (0x1A/0x18), Firmware Version (0x11),
/// non-mutating DSP status (0x0A), battery/charging telemetry, and hardware mic mute / 7.1 surround events.
/// </summary>
public sealed class Cloud2WirelessKingstonDriver
    : WirelessHeadsetDriverBase,
      ISidetoneControl,
      IBatteryMonitor,
      IAutoPowerOffControl,
      IHardwareMicMuteMonitor,
      IHardwareSurroundMonitor
{
    public const string DefaultDisplayName = "HyperX Cloud II Wireless";
    public const HeadsetCapabilities SupportedCapabilities =
        HeadsetCapabilities.SidetoneToggle |
        HeadsetCapabilities.BatteryStatus |
        HeadsetCapabilities.AutoPowerOff |
        HeadsetCapabilities.HardwareMicMuteEvents |
        HeadsetCapabilities.HardwareSurroundStatus;

    private const int TransientZeroDebounceCount = 3;
    private static readonly TimeSpan DefaultWakeRefreshDelay = TimeSpan.FromMilliseconds(500);

    private readonly IKingstonHidTransport _transport;
    private readonly TimeSpan _writePacingDelay;
    private readonly TimeSpan _readSliceTimeout;

    private KingstonHidSession? _session;
    private int? _lastBatteryVoltageMv;
    private int _consecutiveTransientZeroCount;
    private Cloud2WirelessKingstonProtocol.KingstonChargingState? _lastChargingState;
    private int? _lastAutoPowerOffMinutes;
    private string? _firmwareVersion;
    private bool _lastProbeQueriedConnection;
    private TelemetryDelta _pendingConnectProbeDelta;
    private int _sidetoneEnabled = -1;         // -1 = unknown, 0 = off, 1 = on
    private int _hardwareMicMuted = -1;        // -1 = unknown, 0 = unmuted, 1 = muted
    private int _hardwareSurroundEnabled = -1; // -1 = unknown, 0 = stereo, 1 = 7.1 on

    public Cloud2WirelessKingstonDriver(IHidTraceLogger? traceLogger = null)
        : this(
            new PlatformKingstonHidTransport(),
            traceLogger,
            DefaultWirelessQueryTimeout,
            DefaultWirelessFallbackPollInterval,
            DefaultWakeRefreshDelay,
            KingstonHidSession.DefaultWritePacingDelay,
            KingstonHidSession.DefaultReadSliceTimeout)
    {
    }

    internal Cloud2WirelessKingstonDriver(
        IKingstonHidTransport transport,
        IHidTraceLogger? traceLogger = null,
        TimeSpan? queryTimeout = null,
        TimeSpan? fallbackPollInterval = null,
        TimeSpan? wakeRefreshDelay = null,
        TimeSpan? writePacingDelay = null,
        TimeSpan? readSliceTimeout = null)
        : base(
            traceLogger,
            queryTimeout,
            fallbackPollInterval,
            wakeRefreshDelay ?? DefaultWakeRefreshDelay)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _writePacingDelay = writePacingDelay ?? KingstonHidSession.DefaultWritePacingDelay;
        if (_writePacingDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(writePacingDelay));
        }

        _readSliceTimeout = readSliceTimeout ?? KingstonHidSession.DefaultReadSliceTimeout;
        if (_readSliceTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(readSliceTimeout));
        }
    }

    public override string DisplayName => DefaultDisplayName;

    public override HeadsetCapabilities Capabilities => SupportedCapabilities;

    public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud2WirelessKingston;

    public override ushort? VendorId => Cloud2WirelessKingstonProtocol.VendorId;

    public override ushort? ProductId => Cloud2WirelessKingstonProtocol.ProductId;

    public override string? FirmwareVersion
    {
        get
        {
            lock (TelemetryGate)
            {
                return _firmwareVersion;
            }
        }
    }

    public IReadOnlyList<int> SupportedAutoPowerOffMinutes => IAutoPowerOffControl.DefaultSupportedMinutes;

    public bool? IsHardwareMicMuted => ReadTriState(ref _hardwareMicMuted);

    public bool? IsHardwareSurroundEnabled => ReadTriState(ref _hardwareSurroundEnabled);

    internal int? CachedBatteryVoltageMv
    {
        get
        {
            lock (TelemetryGate)
            {
                return _lastBatteryVoltageMv;
            }
        }
    }

    internal Cloud2WirelessKingstonProtocol.KingstonChargingState? CachedChargingState
    {
        get
        {
            lock (TelemetryGate)
            {
                return _lastChargingState;
            }
        }
    }

    internal bool? CachedIsCharging => CachedIsChargingFlag;

    internal int? CachedAutoPowerOffMinutes
    {
        get
        {
            lock (TelemetryGate)
            {
                return _lastAutoPowerOffMinutes;
            }
        }
    }

    public event EventHandler<int>? BatteryLevelChanged;

    public event EventHandler<BatteryStatus>? BatteryStatusChanged;

    public event EventHandler<bool>? HardwareMicMuteChanged;

    public event EventHandler<bool>? HardwareSurroundChanged;

    public event EventHandler<bool>? SidetoneEnabledChanged;

    public async Task<bool> GetSidetoneEnabledAsync(CancellationToken cancellationToken = default)
    {
        KingstonHidSession session = EnsureConnectedSession();

        bool? known = ReadTriState(ref _sidetoneEnabled);
        if (known.HasValue)
        {
            return known.Value;
        }

        try
        {
            byte[] dspReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetDspStatus(),
                static packet => Cloud2WirelessKingstonProtocol.IsBitmaskStatusReport(packet.Span),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetDspStatusForSidetone").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseBitmaskStatusReport(dspReply, out var bitmask))
            {
                RaiseTelemetryNotifications(ApplyBitmaskStatus(bitmask));
                return bitmask.SidetoneEnabled;
            }
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException)
        {
            // Non-fatal; return false if unknown.
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }

        return ReadTriState(ref _sidetoneEnabled) ?? false;
    }

    public async Task SetSidetoneEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        KingstonHidSession session = EnsureConnectedSession();
        byte[] frame = Cloud2WirelessKingstonProtocol.BuildSetSidetoneEnabled(enabled);

        try
        {
            await session.SendAsync(frame, cancellationToken, "Cloud2WirelessKingston.SetSidetone").ConfigureAwait(false);
        }
        catch (KingstonWriteRejectedException ex)
        {
            throw new InvalidOperationException("Sidetone command was rejected by the receiver (Error 31).", ex);
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }

        bool? changed = RecordTriState(ref _sidetoneEnabled, enabled);
        if (changed.HasValue)
        {
            SidetoneEnabledChanged?.Invoke(this, changed.Value);
        }
    }

    public Task<int> GetSidetoneLevelAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("HyperX Cloud II Wireless (Kingston) sidetone is binary ON/OFF only (no hardware gain level).");

    public Task SetSidetoneLevelAsync(int level, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("HyperX Cloud II Wireless (Kingston) sidetone is binary ON/OFF only (no hardware gain level).");

    public async Task<int> GetAutoPowerOffMinutesAsync(CancellationToken cancellationToken = default)
    {
        KingstonHidSession session = EnsureConnectedSession();
        byte[] reply;
        try
        {
            reply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetAutoPowerOff(),
                static packet => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    packet.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdGetAutoPowerOff),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetAutoPowerOff").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException)
        {
            int? cached = CachedAutoPowerOffMinutes;
            if (cached.HasValue)
            {
                return cached.Value;
            }

            throw new InvalidOperationException("Auto shut-off query was not answered by the receiver.", ex);
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }

        if (!Cloud2WirelessKingstonProtocol.TryParseAutoPowerOffReport(reply, out int minutes))
        {
            throw new InvalidOperationException("Unexpected auto shut-off response from Kingston Cloud II Wireless receiver.");
        }

        lock (TelemetryGate)
        {
            _lastAutoPowerOffMinutes = minutes;
        }

        return minutes;
    }

    public async Task SetAutoPowerOffMinutesAsync(int minutes, CancellationToken cancellationToken = default)
    {
        KingstonHidSession session = EnsureConnectedSession();
        int clamped = Math.Clamp(minutes, 0, byte.MaxValue);
        byte[] frame = Cloud2WirelessKingstonProtocol.BuildSetAutoPowerOff(clamped);

        try
        {
            await session.SendAsync(frame, cancellationToken, "Cloud2WirelessKingston.SetAutoPowerOff").ConfigureAwait(false);
        }
        catch (KingstonWriteRejectedException ex)
        {
            throw new InvalidOperationException("Auto shut-off command was rejected by the receiver (Error 31).", ex);
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }

        lock (TelemetryGate)
        {
            _lastAutoPowerOffMinutes = clamped;
        }

        // Follow up with BB 1A GET to verify actual hardware state (non-fatal if Error 31 / timeout).
        try
        {
            byte[] verifyReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetAutoPowerOff(),
                static packet => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    packet.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdGetAutoPowerOff),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.VerifyAutoPowerOff").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseAutoPowerOffReport(verifyReply, out int verifiedMinutes))
            {
                lock (TelemetryGate)
                {
                    _lastAutoPowerOffMinutes = verifiedMinutes;
                }
            }
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException)
        {
            // Keep optimistic clamped value; verification read failure is non-fatal.
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<int> GetBatteryPercentAsync(CancellationToken cancellationToken = default)
    {
        KingstonHidSession session = EnsureConnectedSession();
        byte[] reply;
        try
        {
            reply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetBattery(),
                static packet => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    packet.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdBattery),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetBattery").ConfigureAwait(false);
        }
        catch (KingstonWriteRejectedException ex)
        {
            int cached = CachedBatteryPercent;
            if (cached >= 0)
            {
                return cached;
            }

            throw new InvalidOperationException("Battery query rejected by receiver.", ex);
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

        if (Cloud2WirelessKingstonProtocol.IsInvalidOrAsleepBatteryReport(reply))
        {
            await TransitionToStandbyAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Headset reported 0 mV battery (standby/asleep).");
        }

        if (!Cloud2WirelessKingstonProtocol.TryParseBatteryReport(reply, out var reading))
        {
            throw new InvalidOperationException("Unexpected battery response from Kingston Cloud II Wireless receiver.");
        }

        (int? levelChange, BatteryStatus? statusChange, bool accepted) = RecordBatteryReading(reading);
        RaiseTelemetryNotifications(new TelemetryDelta(BatteryLevel: levelChange, BatteryStatus: statusChange));

        if (!accepted)
        {
            int cached = CachedBatteryPercent;
            if (cached >= 0)
            {
                return cached;
            }

            throw new InvalidOperationException("Suppressed transient 0% battery reading while voltage is healthy.");
        }

        return reading.Percent;
    }

    public async Task<bool> IsChargingAsync(CancellationToken cancellationToken = default)
    {
        KingstonHidSession session = EnsureConnectedSession();
        byte[] reply;
        try
        {
            reply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetCharging(),
                static packet => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    packet.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdCharging),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetCharging").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException)
        {
            bool? cached = CachedIsCharging;
            if (cached.HasValue)
            {
                return cached.Value;
            }

            throw new InvalidOperationException("Charging status query was not answered by receiver.", ex);
        }
        catch (IOException)
        {
            await HandleTransportIoFailureAsync().ConfigureAwait(false);
            throw;
        }

        if (!Cloud2WirelessKingstonProtocol.TryParseChargingReport(reply, out var chargingState))
        {
            throw new InvalidOperationException("Unexpected charging status response from Kingston Cloud II Wireless receiver.");
        }

        BatteryStatus? statusChange = RecordChargingState(chargingState);
        RaiseTelemetryNotifications(new TelemetryDelta(BatteryStatus: statusChange));
        return Cloud2WirelessKingstonProtocol.IsActivelyCharging(chargingState);
    }

    protected override bool HasOpenTransportLocked => _session is not null;

    protected override bool IsTransportOpenAndPresentLocked() =>
        _session is not null &&
        _transport.IsDevicePresent(
            Cloud2WirelessKingstonProtocol.VendorId,
            Cloud2WirelessKingstonProtocol.ProductId,
            Cloud2WirelessKingstonProtocol.TargetUsagePage,
            Cloud2WirelessKingstonProtocol.TargetUsage,
            Cloud2WirelessKingstonProtocol.ReportLength,
            Cloud2WirelessKingstonProtocol.ReportLength,
            Cloud2WirelessKingstonProtocol.ExpectedFeatureReportLength,
            Cloud2WirelessKingstonProtocol.OutputReportId,
            _session.DevicePath);

    protected override bool TryOpenTransportLocked()
    {
        if (!_transport.TryOpenDevice(
                Cloud2WirelessKingstonProtocol.VendorId,
                Cloud2WirelessKingstonProtocol.ProductId,
                Cloud2WirelessKingstonProtocol.TargetUsagePage,
                Cloud2WirelessKingstonProtocol.TargetUsage,
                Cloud2WirelessKingstonProtocol.ReportLength,
                Cloud2WirelessKingstonProtocol.ReportLength,
                Cloud2WirelessKingstonProtocol.ExpectedFeatureReportLength,
                Cloud2WirelessKingstonProtocol.OutputReportId,
                out IKingstonHidDevice? device))
        {
            LogTraceInfo("Control interface not found or could not be opened.");
            return false;
        }

        var created = new KingstonHidSession(
            device,
            TraceLogger,
            TraceDeviceLabel,
            _readSliceTimeout,
            _writePacingDelay);
        created.InputReportReceived += OnSessionInputReportReceived;
        created.StreamFaulted += OnSessionStreamFaulted;
        _session = created;
        LogTraceInfo($"Opened control interface: {created.DevicePath}");
        return true;
    }

    protected override IOException CreateTransportOpenFailedException() =>
        new(
            $"Kingston HyperX Cloud II Wireless HID receiver (VID 0x{Cloud2WirelessKingstonProtocol.VendorId:X4}, " +
            $"PID 0x{Cloud2WirelessKingstonProtocol.ProductId:X4}, " +
            $"Usage 0x{Cloud2WirelessKingstonProtocol.TargetUsagePage:X4}:0x{Cloud2WirelessKingstonProtocol.TargetUsage:X4}, " +
            $"ReportLength {Cloud2WirelessKingstonProtocol.ReportLength}) was not found or could not be opened.");

    protected override async Task CloseTransportCoreAsync()
    {
        KingstonHidSession? session = _session;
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
        _pendingConnectProbeDelta = default;
        _lastProbeQueriedConnection = false;

        KingstonHidSession session = _session!;
        try
        {
            byte[] batteryReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetBattery(),
                static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    p.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdBattery),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.ProbeBattery").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.IsInvalidOrAsleepBatteryReport(batteryReply))
            {
                return new WirelessLinkProbeResult(false);
            }

            if (Cloud2WirelessKingstonProtocol.TryParseBatteryReport(batteryReply, out var reading))
            {
                (int? level, BatteryStatus? status, _) = RecordBatteryReading(reading);
                var probeDelta = new TelemetryDelta(BatteryLevel: level, BatteryStatus: status);
                _pendingConnectProbeDelta = probeDelta;
                return new WirelessLinkProbeResult(true, () => RaiseTelemetryNotifications(probeDelta));
            }
        }
        catch (Exception ex) when (ex is TimeoutException or KingstonWriteRejectedException)
        {
            // Fall through to BB 01 connection probe.
        }

        _lastProbeQueriedConnection = true;
        try
        {
            byte[] connReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetConnection(),
                static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    p.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdConnection),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.ProbeConnection").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseConnectionStatus(connReply, out var status))
            {
                if (status == Cloud2WirelessKingstonProtocol.KingstonConnectionStatus.Pairing)
                {
                    LogTraceInfo("Receiver reported Pairing mode (BB 01 02).");
                    return new WirelessLinkProbeResult(false);
                }

                return new WirelessLinkProbeResult(status == Cloud2WirelessKingstonProtocol.KingstonConnectionStatus.Connected);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or KingstonWriteRejectedException)
        {
            // Non-fatal; treat headset as standby.
        }

        return new WirelessLinkProbeResult(false);
    }

    protected override async Task<Action?> QueryInitialTelemetryAfterConnectLockedAsync(
        Action? probeNotification,
        CancellationToken cancellationToken)
    {
        TelemetryDelta probeDelta = _pendingConnectProbeDelta;
        _pendingConnectProbeDelta = default;

        TelemetryDelta telemetryDelta = await QueryInitialTelemetryBestEffortAsync(
            _session!,
            includeBattery: false,
            includeConnection: !_lastProbeQueriedConnection,
            cancellationToken).ConfigureAwait(false);

        TelemetryDelta merged = probeDelta.Merge(telemetryDelta);
        return () => RaiseTelemetryNotifications(merged);
    }

    protected override async Task RefreshTelemetryAfterHotPlugReconnectAsync(CancellationToken cancellationToken)
    {
        KingstonHidSession? session = Volatile.Read(ref _session);
        if (session is null)
        {
            return;
        }

        TelemetryDelta delta = await QueryInitialTelemetryBestEffortAsync(
            session,
            includeBattery: false,
            includeConnection: true,
            cancellationToken).ConfigureAwait(false);

        if (!cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            RaiseTelemetryNotifications(delta);
        }
    }

    protected override async Task RefreshTelemetryAfterWakeCoreAsync(CancellationToken cancellationToken)
    {
        KingstonHidSession? session = Volatile.Read(ref _session);
        if (session is null)
        {
            return;
        }

        TelemetryDelta delta = await QueryInitialTelemetryBestEffortAsync(
            session,
            includeBattery: true,
            includeConnection: true,
            cancellationToken).ConfigureAwait(false);

        if (!cancellationToken.IsCancellationRequested && !IsDisposed)
        {
            RaiseTelemetryNotifications(delta);
        }
    }

    protected override async Task PollTelemetryCoreAsync(CancellationToken cancellationToken)
    {
        KingstonHidSession? session = Volatile.Read(ref _session);
        if (session is null)
        {
            return;
        }

        try
        {
            byte[] reply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetBattery(),
                static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    p.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdBattery),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.PollBattery").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.IsInvalidOrAsleepBatteryReport(reply))
            {
                await TransitionToStandbyAsync().ConfigureAwait(false);
                return;
            }

            if (Cloud2WirelessKingstonProtocol.TryParseBatteryReport(reply, out var reading))
            {
                (int? level, BatteryStatus? status, _) = RecordBatteryReading(reading);
                RaiseTelemetryNotifications(new TelemetryDelta(BatteryLevel: level, BatteryStatus: status));
            }

            try
            {
                byte[] chgReply = await session.QueryAsync(
                    Cloud2WirelessKingstonProtocol.BuildGetCharging(),
                    static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                        p.Span,
                        Cloud2WirelessKingstonProtocol.SubcmdCharging),
                    QueryTimeout,
                    cancellationToken,
                    "Cloud2WirelessKingston.PollCharging").ConfigureAwait(false);

                if (Cloud2WirelessKingstonProtocol.TryParseChargingReport(chgReply, out var chargingState))
                {
                    BatteryStatus? chgStatus = RecordChargingState(chargingState);
                    RaiseTelemetryNotifications(new TelemetryDelta(BatteryStatus: chgStatus));
                }
            }
            catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException)
            {
                // Non-fatal charging poll miss.
            }
        }
        catch (KingstonWriteRejectedException)
        {
            // Non-fatal Error 31; keep connection alive.
        }
    }

    protected override void ResetWirelessTelemetryLocked()
    {
        _lastBatteryVoltageMv = null;
        _consecutiveTransientZeroCount = 0;
        _lastChargingState = null;
        _lastAutoPowerOffMinutes = null;
        _firmwareVersion = null;
        _pendingConnectProbeDelta = default;

        Interlocked.Exchange(ref _sidetoneEnabled, -1);
        Interlocked.Exchange(ref _hardwareMicMuted, -1);
        Interlocked.Exchange(ref _hardwareSurroundEnabled, -1);
    }

    private KingstonHidSession EnsureConnectedSession()
    {
        ThrowIfDisposed();

        KingstonHidSession? session = Volatile.Read(ref _session);
        if (session is null || ConnectionState != HeadsetConnectionState.Connected)
        {
            throw new InvalidOperationException("Kingston HyperX Cloud II Wireless headset is not connected.");
        }

        return session;
    }

    /// <summary>
    /// Strictly non-mutating startup/wake telemetry sequence:
    /// BB 02 (Battery), BB 03 (Charging), BB 01 (Connection), BB 1A (Auto Shut-Off),
    /// BB 11 (Firmware Version), and 06 00 00 00 FF 00 00 68 4A 8E (DSP status -> 0x0A).
    /// NEVER sends BB 19 (SET_SIDE_TONE_ON) or BB 08 (RX-only MUTE_RESPONSE_ID).
    /// </summary>
    private async Task<TelemetryDelta> QueryInitialTelemetryBestEffortAsync(
        KingstonHidSession session,
        bool includeBattery,
        bool includeConnection,
        CancellationToken cancellationToken)
    {
        TelemetryDelta delta = default;

        // 1. BB 02 (Battery + Voltage)
        if (includeBattery)
        {
            try
            {
                byte[] batReply = await session.QueryAsync(
                    Cloud2WirelessKingstonProtocol.BuildGetBattery(),
                    static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                        p.Span,
                        Cloud2WirelessKingstonProtocol.SubcmdBattery),
                    QueryTimeout,
                    cancellationToken,
                    "Cloud2WirelessKingston.GetBattery").ConfigureAwait(false);

                if (Cloud2WirelessKingstonProtocol.TryParseBatteryReport(batReply, out var reading))
                {
                    (int? level, BatteryStatus? status, _) = RecordBatteryReading(reading);
                    delta = delta.Merge(new TelemetryDelta(BatteryLevel: level, BatteryStatus: status));
                }
            }
            catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Best-effort battery read.
            }
        }

        // 2. BB 03 (Charging)
        try
        {
            byte[] chgReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetCharging(),
                static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    p.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdCharging),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetCharging").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseChargingReport(chgReply, out var chargingState))
            {
                BatteryStatus? status = RecordChargingState(chargingState);
                delta = delta.Merge(new TelemetryDelta(BatteryStatus: status));
            }
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Non-fatal Error 31 / timeout.
        }

        // 3. BB 01 (Connection / Status)
        if (includeConnection)
        {
            try
            {
                byte[] connReply = await session.QueryAsync(
                    Cloud2WirelessKingstonProtocol.BuildGetConnection(),
                    static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                        p.Span,
                        Cloud2WirelessKingstonProtocol.SubcmdConnection),
                    QueryTimeout,
                    cancellationToken,
                    "Cloud2WirelessKingston.GetConnection").ConfigureAwait(false);

                if (Cloud2WirelessKingstonProtocol.TryParseConnectionStatus(connReply, out var connStatus) &&
                    connStatus == Cloud2WirelessKingstonProtocol.KingstonConnectionStatus.Pairing)
                {
                    LogTraceInfo("Receiver reported Pairing mode (BB 01 02).");
                }
            }
            catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Non-fatal Error 31 / timeout.
            }
        }

        // 4. BB 1A (Auto Shut-Off)
        try
        {
            byte[] autoOffReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetAutoPowerOff(),
                static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    p.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdGetAutoPowerOff),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetAutoPowerOff").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseAutoPowerOffReport(autoOffReply, out int minutes))
            {
                lock (TelemetryGate)
                {
                    _lastAutoPowerOffMinutes = minutes;
                }
            }
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Non-fatal Error 31 / timeout.
        }

        // 5. BB 11 (Firmware Version)
        try
        {
            byte[] fwReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetFirmwareVersion(),
                static p => Cloud2WirelessKingstonProtocol.IsSubcommandReportMatch(
                    p.Span,
                    Cloud2WirelessKingstonProtocol.SubcmdFirmwareVersion),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetFirmwareVersion").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseFirmwareVersionReport(fwReply, out string version))
            {
                lock (TelemetryGate)
                {
                    _firmwareVersion = version;
                }

                LogTraceInfo($"Firmware version: {version}");
            }
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Non-fatal Error 31 / timeout.
        }

        // 6. DSP Status Query (06 00 00 00 FF 00 00 68 4A 8E -> 0x0A bitmask report)
        try
        {
            byte[] dspReply = await session.QueryAsync(
                Cloud2WirelessKingstonProtocol.BuildGetDspStatus(),
                static p => Cloud2WirelessKingstonProtocol.IsBitmaskStatusReport(p.Span),
                QueryTimeout,
                cancellationToken,
                "Cloud2WirelessKingston.GetDspStatus").ConfigureAwait(false);

            if (Cloud2WirelessKingstonProtocol.TryParseBitmaskStatusReport(dspReply, out var bitmask))
            {
                delta = delta.Merge(ApplyBitmaskStatus(bitmask));
            }
        }
        catch (Exception ex) when (ex is KingstonWriteRejectedException or TimeoutException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Non-fatal Error 31 / timeout.
        }

        return delta;
    }

    private void OnSessionInputReportReceived(object? sender, ReadOnlyMemory<byte> report)
    {
        if (IsDisposed)
        {
            return;
        }

        if (!Cloud2WirelessKingstonProtocol.TryParseReport(report.Span, out var parsed))
        {
            return;
        }

        HeadsetConnectionState? stateChangeToRaise = null;
        TelemetryDelta delta = default;
        bool shouldRefreshOnWake = false;

        switch (parsed.Kind)
        {
            case Cloud2WirelessKingstonProtocol.KingstonReportKind.Connection:
                switch (parsed.ConnectionStatus)
                {
                    case Cloud2WirelessKingstonProtocol.KingstonConnectionStatus.Connected:
                        stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out _);
                        shouldRefreshOnWake = true;
                        break;

                    case Cloud2WirelessKingstonProtocol.KingstonConnectionStatus.Pairing:
                        LogTraceInfo("Headset receiver reported Pairing mode (BB 01 02).");
                        stateChangeToRaise = TransitionToStandbyFromUnsolicitedEvent();
                        break;

                    case Cloud2WirelessKingstonProtocol.KingstonConnectionStatus.Standby:
                        stateChangeToRaise = TransitionToStandbyFromUnsolicitedEvent();
                        break;
                }
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.Battery:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out _);
                (int? level, BatteryStatus? status, _) = RecordBatteryReading(parsed.Battery);
                delta = new TelemetryDelta(BatteryLevel: level, BatteryStatus: status);
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.Charging:
                stateChangeToRaise = EnsureConnectedFromUnsolicitedEvent(out shouldRefreshOnWake);
                delta = new TelemetryDelta(BatteryStatus: RecordChargingState(parsed.ChargingState));
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.MicMute:
                delta = new TelemetryDelta(MicMute: RecordTriState(ref _hardwareMicMuted, parsed.BoolValue));
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.Sidetone:
                delta = new TelemetryDelta(Sidetone: RecordTriState(ref _sidetoneEnabled, parsed.BoolValue));
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.AutoPowerOff:
                lock (TelemetryGate)
                {
                    _lastAutoPowerOffMinutes = parsed.IntValue;
                }
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.FirmwareVersion:
                if (!string.IsNullOrEmpty(parsed.FirmwareVersion))
                {
                    lock (TelemetryGate)
                    {
                        _firmwareVersion = parsed.FirmwareVersion;
                    }
                }
                break;

            case Cloud2WirelessKingstonProtocol.KingstonReportKind.BitmaskStatus:
                delta = ApplyBitmaskStatus(parsed.Bitmask);
                break;
        }

        if (shouldRefreshOnWake && !IsDisposed)
        {
            ScheduleWakeTelemetryRefresh();
        }

        RaiseConnectionNotifications(stateChangeToRaise);
        RaiseTelemetryNotifications(delta);
    }

    private TelemetryDelta ApplyBitmaskStatus(Cloud2WirelessKingstonProtocol.KingstonBitmaskStatus bitmask) => new(
        MicMute: RecordTriState(ref _hardwareMicMuted, bitmask.MicMuted),
        Sidetone: RecordTriState(ref _sidetoneEnabled, bitmask.SidetoneEnabled),
        Surround: RecordTriState(ref _hardwareSurroundEnabled, bitmask.Surround71Enabled));

    private (int? Level, BatteryStatus? Status, bool Accepted) RecordBatteryReading(
        Cloud2WirelessKingstonProtocol.KingstonBatteryReading reading)
    {
        if (reading.VoltageMv <= 0 || reading.Percent < 0 || reading.Percent > 100)
        {
            return (null, null, false);
        }

        lock (TelemetryGate)
        {
            _lastBatteryVoltageMv = reading.VoltageMv;

            if (Cloud2WirelessKingstonProtocol.IsTransientBootZeroPercent(reading))
            {
                _consecutiveTransientZeroCount++;
                if (_consecutiveTransientZeroCount < TransientZeroDebounceCount)
                {
                    LogTraceInfo(
                        $"Debounced transient 0% battery reading ({reading.VoltageMv} mV, count {_consecutiveTransientZeroCount}/{TransientZeroDebounceCount}).");
                    return (null, null, false);
                }
            }
            else
            {
                _consecutiveTransientZeroCount = 0;
            }

            (int? level, BatteryStatus? status) = RecordBatteryLevelLocked(reading.Percent);
            return (level, status, true);
        }
    }

    private BatteryStatus? RecordChargingState(Cloud2WirelessKingstonProtocol.KingstonChargingState state)
    {
        bool isCharging = Cloud2WirelessKingstonProtocol.IsActivelyCharging(state);
        lock (TelemetryGate)
        {
            _lastChargingState = state;
            return RecordChargingFlagLocked(isCharging);
        }
    }

    private void RaiseTelemetryNotifications(TelemetryDelta delta)
    {
        if (delta.BatteryLevel.HasValue)
        {
            BatteryLevelChanged?.Invoke(this, delta.BatteryLevel.Value);
        }

        if (delta.BatteryStatus is not null)
        {
            BatteryStatusChanged?.Invoke(this, delta.BatteryStatus);
        }

        if (delta.MicMute.HasValue)
        {
            HardwareMicMuteChanged?.Invoke(this, delta.MicMute.Value);
        }

        if (delta.Sidetone.HasValue)
        {
            SidetoneEnabledChanged?.Invoke(this, delta.Sidetone.Value);
        }

        if (delta.Surround.HasValue)
        {
            HardwareSurroundChanged?.Invoke(this, delta.Surround.Value);
        }
    }

    private readonly record struct TelemetryDelta(
        int? BatteryLevel = null,
        BatteryStatus? BatteryStatus = null,
        bool? MicMute = null,
        bool? Sidetone = null,
        bool? Surround = null)
    {
        public TelemetryDelta Merge(TelemetryDelta other) => new(
            BatteryLevel: other.BatteryLevel ?? BatteryLevel,
            BatteryStatus: other.BatteryStatus ?? BatteryStatus,
            MicMute: other.MicMute ?? MicMute,
            Sidetone: other.Sidetone ?? Sidetone,
            Surround: other.Surround ?? Surround);
    }
}
