using Ungenuity.Core.Capabilities;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;
using Ungenuity.Hardware.Hid.Protocols;
using Ungenuity.Hardware.Hid.Transport;

namespace Ungenuity.Hardware.Hid.Drivers;

/// <summary>
/// USB HID driver for HyperX Cloud III Wired (VID 0x03F0, PID 0x089D / 0x03CC / 0x0ACE, Usage 0x01C0:0x0001).
/// </summary>
public sealed class Cloud3WiredDriver : HidHeadsetDriverBase, ISidetoneControl
{
    public const string DefaultDisplayName = "HyperX Cloud III Wired";
    public const HeadsetCapabilities SupportedCapabilities =
        HeadsetCapabilities.SidetoneToggle | HeadsetCapabilities.SidetoneLevel;

    private readonly IHidFeatureTransport _transport;
    private readonly IReadOnlyList<ushort> _candidateProductIds;
    private readonly TimeSpan _queryResponseDelay;
    private IHidFeatureStream? _stream;
    private ushort? _activeProductId;
    private bool _defaultGainSaveAttempted;

    public Cloud3WiredDriver(IHidTraceLogger? traceLogger = null)
        : this(
            new HidSharpFeatureTransport(),
            TimeSpan.FromMilliseconds(Cloud3WiredPacketBuilder.QueryResponseDelayMs),
            traceLogger,
            preferredProductId: null)
    {
    }

    public Cloud3WiredDriver(ushort preferredProductId, IHidTraceLogger? traceLogger = null)
        : this(
            new HidSharpFeatureTransport(),
            TimeSpan.FromMilliseconds(Cloud3WiredPacketBuilder.QueryResponseDelayMs),
            traceLogger,
            preferredProductId)
    {
    }

    internal Cloud3WiredDriver(
        IHidFeatureTransport transport,
        TimeSpan queryResponseDelay,
        IHidTraceLogger? traceLogger = null,
        ushort? preferredProductId = null)
        : base(traceLogger)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _queryResponseDelay = queryResponseDelay < TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(queryResponseDelay))
            : queryResponseDelay;
        _candidateProductIds = BuildCandidateProductIds(preferredProductId);
    }

    public override string DisplayName => DefaultDisplayName;

    public override HeadsetCapabilities Capabilities => SupportedCapabilities;

    public override HeadsetAudioTarget AudioTarget => HeadsetAudioTarget.Cloud3Wired;

    public SidetoneGainRange SidetoneGainRange => SidetoneGainRange.Cloud3WiredDefault;

    public override ushort? VendorId => Cloud3WiredPacketBuilder.VendorId;

    public override ushort? ProductId => _activeProductId ?? _candidateProductIds[0];

    public Task<bool> GetSidetoneEnabledAsync(CancellationToken cancellationToken = default) =>
        ExecuteFeatureOperationAsync(async ct =>
        {
            byte[] response = await ExecuteFeatureQueryLockedAsync(
                Cloud3WiredPacketBuilder.BuildGetSidetoneToggle(),
                ct).ConfigureAwait(false);

            return Cloud3WiredPacketBuilder.ParseSidetoneToggleResponse(response);
        }, cancellationToken);

    public Task SetSidetoneEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        ExecuteFeatureOperationAsync(async ct =>
        {
            if (enabled)
            {
                byte[] levelResponse = await ExecuteFeatureQueryLockedAsync(
                    Cloud3WiredPacketBuilder.BuildGetSidetoneLevel(),
                    ct).ConfigureAwait(false);

                byte rawGain = Cloud3WiredPacketBuilder.ParseSidetoneLevelRawResponse(levelResponse);
                if (!Cloud3WiredPacketBuilder.IsRawGainInRange(rawGain))
                {
                    ExecuteFeatureWriteLocked(Cloud3WiredPacketBuilder.BuildInitializeDefaultGain());

                    if (!_defaultGainSaveAttempted)
                    {
                        _defaultGainSaveAttempted = true;
                        ExecuteFeatureWriteLocked(Cloud3WiredPacketBuilder.BuildSaveDefaultGain());
                    }
                    else
                    {
                        LogTraceInfo(
                            $"Raw sidetone gain 0x{rawGain:X2} remains outside [0x{Cloud3WiredPacketBuilder.MinGainRaw:X2}, 0x{Cloud3WiredPacketBuilder.MaxGainRaw:X2}]; " +
                            "skipping 0x87 save commit to prevent a USB re-enumeration loop.");
                    }
                }
            }

            ExecuteFeatureWriteLocked(Cloud3WiredPacketBuilder.BuildSetSidetoneToggle(enabled));
            return true;
        }, cancellationToken);

    /// <summary>
    /// Reads the raw hardware sidetone gain byte at buffer[2] (for diagnostics and out-of-range checks).
    /// </summary>
    public Task<byte> GetSidetoneLevelRawAsync(CancellationToken cancellationToken = default) =>
        ExecuteFeatureOperationAsync(async ct =>
        {
            byte[] response = await ExecuteFeatureQueryLockedAsync(
                Cloud3WiredPacketBuilder.BuildGetSidetoneLevel(),
                ct).ConfigureAwait(false);

            return Cloud3WiredPacketBuilder.ParseSidetoneLevelRawResponse(response);
        }, cancellationToken);

    public async Task<int> GetSidetoneLevelAsync(CancellationToken cancellationToken = default)
    {
        byte rawGain = await GetSidetoneLevelRawAsync(cancellationToken).ConfigureAwait(false);
        return Cloud3WiredPacketBuilder.RawGainToPercent(rawGain);
    }

    public Task SetSidetoneLevelAsync(int level, CancellationToken cancellationToken = default) =>
        ExecuteFeatureOperationAsync(_ =>
        {
            ExecuteFeatureWriteLocked(Cloud3WiredPacketBuilder.BuildSetSidetoneLevel(level));
            return Task.FromResult(true);
        }, cancellationToken);

    protected override bool HasOpenTransportLocked => _stream is not null;

    protected override bool IsTransportOpenAndPresentLocked() =>
        _stream is not null &&
        _activeProductId.HasValue &&
        _transport.IsDevicePresent(
            Cloud3WiredPacketBuilder.VendorId,
            _activeProductId.Value,
            Cloud3WiredPacketBuilder.TargetUsagePage,
            Cloud3WiredPacketBuilder.TargetUsage,
            Cloud3WiredPacketBuilder.ReportLength,
            _stream.DevicePath);

    protected override bool TryOpenTransportLocked()
    {
        foreach (ushort pid in _candidateProductIds)
        {
            if (_transport.TryOpenFeatureStream(
                    Cloud3WiredPacketBuilder.VendorId,
                    pid,
                    Cloud3WiredPacketBuilder.TargetUsagePage,
                    Cloud3WiredPacketBuilder.TargetUsage,
                    Cloud3WiredPacketBuilder.ReportLength,
                    out IHidFeatureStream? newStream))
            {
                _stream = newStream;
                _activeProductId = pid;
                LogTraceInfo($"Connected ({newStream.DevicePath}).");
                return true;
            }
        }

        LogTraceInfo("Connect failed: HID control interface not found or could not be opened.");
        return false;
    }

    protected override IOException CreateTransportOpenFailedException() =>
        new(
            $"HyperX Cloud III Wired HID control interface (VID 0x{Cloud3WiredPacketBuilder.VendorId:X4}, " +
            $"PIDs {string.Join(" / ", _candidateProductIds.Select(static p => $"0x{p:X4}"))}, " +
            $"Usage 0x{Cloud3WiredPacketBuilder.TargetUsagePage:X4}:" +
            $"0x{Cloud3WiredPacketBuilder.TargetUsage:X4}, {Cloud3WiredPacketBuilder.ReportLength}-byte Feature Report) " +
            "was not found or could not be opened.");

    protected override Task CloseTransportCoreAsync()
    {
        CloseStreamLocked();
        return Task.CompletedTask;
    }

    protected override void SubscribeDeviceWatcher(EventHandler handler) =>
        _transport.DevicesChanged += handler;

    protected override void UnsubscribeDeviceWatcher(EventHandler handler) =>
        _transport.DevicesChanged -= handler;

    private async Task<T> ExecuteFeatureOperationAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        HeadsetConnectionState? stateChangeToRaise = null;
        await LifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            CloseStreamLocked();
            LogTraceInfo("HID stream faulted; disconnected.");
            stateChangeToRaise = UpdateConnectionState(HeadsetConnectionState.Disconnected);
            throw;
        }
        finally
        {
            LifecycleLock.Release();
            RaiseConnectionNotifications(stateChangeToRaise);
        }
    }

    private void ExecuteFeatureWriteLocked(byte[] frame)
    {
        IHidFeatureStream stream = EnsureConnectedStreamLocked();
        LogTraceTx(frame);
        try
        {
            stream.SetFeature(frame);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new IOException("HID SetFeature failed; the headset may have been disconnected.", ex);
        }
    }

    private async Task<byte[]> ExecuteFeatureQueryLockedAsync(byte[] requestFrame, CancellationToken cancellationToken)
    {
        IHidFeatureStream stream = EnsureConnectedStreamLocked();
        LogTraceTx(requestFrame);
        try
        {
            stream.SetFeature(requestFrame);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new IOException("HID SetFeature request failed; the headset may have been disconnected.", ex);
        }

        if (_queryResponseDelay > TimeSpan.Zero)
        {
            await Task.Delay(_queryResponseDelay, cancellationToken).ConfigureAwait(false);
        }

        // Re-check stream after delay in case another teardown occurred while waiting.
        stream = EnsureConnectedStreamLocked();
        byte[] response = Cloud3WiredPacketBuilder.CreateFeatureResponseBuffer();
        try
        {
            stream.GetFeature(response);
            LogTraceRx(response);
            return response;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new IOException("HID GetFeature failed; the headset may have been disconnected.", ex);
        }
    }

    private IHidFeatureStream EnsureConnectedStreamLocked()
    {
        ThrowIfDisposed();

        if (_stream is null)
        {
            throw new InvalidOperationException("Headset driver is not connected. Call ConnectAsync() first.");
        }

        return _stream;
    }

    private void CloseStreamLocked()
    {
        if (_stream is null)
        {
            return;
        }

        try
        {
            _stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Ignore errors while tearing down a disconnected HID handle.
        }
        finally
        {
            _stream = null;
            _activeProductId = null;
        }
    }

    private static IReadOnlyList<ushort> BuildCandidateProductIds(ushort? preferredProductId)
    {
        if (!preferredProductId.HasValue)
        {
            return Cloud3WiredPacketBuilder.ProductIds;
        }

        var list = new List<ushort> { preferredProductId.Value };
        foreach (ushort pid in Cloud3WiredPacketBuilder.ProductIds)
        {
            if (pid != preferredProductId.Value)
            {
                list.Add(pid);
            }
        }

        return list;
    }
}
