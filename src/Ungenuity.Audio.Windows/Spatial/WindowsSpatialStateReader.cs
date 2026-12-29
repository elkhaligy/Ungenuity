using System.Runtime.InteropServices;
using Ungenuity.Core.Models;

namespace Ungenuity.Audio.Windows.Spatial;

internal readonly record struct WindowsSpatialReadback(
    bool IsReadbackAvailable,
    SpatialMode? ActiveMode,
    string? ActiveFormatGuid)
{
    public static WindowsSpatialReadback Unavailable => new(false, null, null);
}

internal interface IWindowsSpatialStateReader
{
    WindowsSpatialReadback ReadActiveSpatialState(string deviceId);
}

/// <summary>
/// Reads the real active Windows Spatial Sound format for a render endpoint directly via
/// WinRT <c>Windows.Media.Audio.SpatialAudioDeviceConfiguration</c> through <c>combase.dll</c>
/// (zero extra NuGet packages, zero spawned windows, sub-millisecond readback).
/// </summary>
internal sealed class WindowsSpatialStateReader : IWindowsSpatialStateReader
{
    public const string DtsHeadphoneXFormatGuid = "{4444acb0-8dc0-4c2c-a0d8-2c76db470f86}";
    public const string WindowsSonicFormatGuid = SpatialAudioService.WindowsSonicFormat;
    public const string EmptyFormatGuid = "{00000000-0000-0000-0000-000000000000}";

    private const string RuntimeClassName = "Windows.Media.Audio.SpatialAudioDeviceConfiguration";
    private const string AudioRenderInterfaceGuid = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    private static readonly Guid DtsHeadphoneXGuid = Guid.Parse(DtsHeadphoneXFormatGuid);
    private static readonly Guid WindowsSonicGuid = Guid.Parse(WindowsSonicFormatGuid);
    private static readonly Guid StaticsInterfaceId = new("3ec37f7b-936d-4e04-9728-2827d9f758c4");
    private static readonly Guid ConfigurationInterfaceId = new("ee830034-61cf-5749-9da4-10f0fe028199");

    private const int RoInitMultiThreaded = 1;
    private const int SOk = 0;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    // WinRT vtable indices: 0..2 IUnknown, 3..5 IInspectable, 6+ interface methods.
    private const int StaticsSlotGetForDeviceId = 6;
    private const int ConfigSlotGetIsSpatialAudioSupported = 7;
    private const int ConfigSlotGetActiveSpatialAudioFormat = 9;

    public static bool TryBuildWinRtRenderDeviceId(string? deviceId, out string winRtDeviceId)
    {
        winRtDeviceId = string.Empty;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        string trimmed = deviceId.Trim();
        if (trimmed.StartsWith(@"\\?\SWD#MMDEVAPI#", StringComparison.OrdinalIgnoreCase))
        {
            winRtDeviceId = trimmed;
            return true;
        }

        if (!AudioEndpointInfo.IsMmDeviceId(trimmed))
        {
            return false;
        }

        winRtDeviceId = $@"\\?\SWD#MMDEVAPI#{trimmed}#{AudioRenderInterfaceGuid}";
        return true;
    }

    public static SpatialMode MapFormatGuidToSpatialMode(string? formatGuid)
    {
        if (string.IsNullOrWhiteSpace(formatGuid) || !Guid.TryParse(formatGuid.Trim(), out Guid parsed))
        {
            return SpatialMode.Off;
        }

        if (parsed == Guid.Empty)
        {
            return SpatialMode.Off;
        }

        if (parsed == DtsHeadphoneXGuid)
        {
            return SpatialMode.DtsHeadphoneX;
        }

        if (parsed == WindowsSonicGuid)
        {
            return SpatialMode.WindowsSonic;
        }

        return SpatialMode.Off;
    }

    public WindowsSpatialReadback ReadActiveSpatialState(string deviceId)
    {
        if (!TryBuildWinRtRenderDeviceId(deviceId, out string winRtDeviceId))
        {
            return WindowsSpatialReadback.Unavailable;
        }

        bool shouldUninitialize = false;
        IntPtr classNameHString = IntPtr.Zero;
        IntPtr deviceIdHString = IntPtr.Zero;
        IntPtr activeFormatHString = IntPtr.Zero;
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr rawConfigPtr = IntPtr.Zero;
        IntPtr configPtr = IntPtr.Zero;

        try
        {
            int initHr = RoInitialize(RoInitMultiThreaded);
            if (initHr == SOk || initHr == SFalse)
            {
                shouldUninitialize = true;
            }
            else if (initHr != RpcEChangedMode)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            if (WindowsCreateString(RuntimeClassName, RuntimeClassName.Length, out classNameHString) < 0)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            Guid staticsIid = StaticsInterfaceId;
            if (RoGetActivationFactory(classNameHString, ref staticsIid, out factoryPtr) < 0 || factoryPtr == IntPtr.Zero)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            if (WindowsCreateString(winRtDeviceId, winRtDeviceId.Length, out deviceIdHString) < 0)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            var getForDeviceId = GetVTableDelegate<GetForDeviceIdDelegate>(factoryPtr, StaticsSlotGetForDeviceId);
            if (getForDeviceId(factoryPtr, deviceIdHString, out rawConfigPtr) < 0 || rawConfigPtr == IntPtr.Zero)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            Guid configIid = ConfigurationInterfaceId;
            if (Marshal.QueryInterface(rawConfigPtr, in configIid, out configPtr) < 0 || configPtr == IntPtr.Zero)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            var getIsSupported = GetVTableDelegate<GetBoolDelegate>(configPtr, ConfigSlotGetIsSpatialAudioSupported);
            if (getIsSupported(configPtr, out byte isSupported) < 0)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            if (isSupported == 0)
            {
                return new WindowsSpatialReadback(true, SpatialMode.Off, EmptyFormatGuid);
            }

            var getActiveFormat = GetVTableDelegate<GetStringDelegate>(configPtr, ConfigSlotGetActiveSpatialAudioFormat);
            if (getActiveFormat(configPtr, out activeFormatHString) < 0)
            {
                return WindowsSpatialReadback.Unavailable;
            }

            string formatGuid = ReadHString(activeFormatHString);
            SpatialMode activeMode = MapFormatGuidToSpatialMode(formatGuid);
            return new WindowsSpatialReadback(true, activeMode, formatGuid);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException)
        {
            return WindowsSpatialReadback.Unavailable;
        }
        finally
        {
            if (activeFormatHString != IntPtr.Zero)
            {
                _ = WindowsDeleteString(activeFormatHString);
            }

            if (deviceIdHString != IntPtr.Zero)
            {
                _ = WindowsDeleteString(deviceIdHString);
            }

            if (classNameHString != IntPtr.Zero)
            {
                _ = WindowsDeleteString(classNameHString);
            }

            if (configPtr != IntPtr.Zero)
            {
                Marshal.Release(configPtr);
            }

            if (rawConfigPtr != IntPtr.Zero)
            {
                Marshal.Release(rawConfigPtr);
            }

            if (factoryPtr != IntPtr.Zero)
            {
                Marshal.Release(factoryPtr);
            }

            if (shouldUninitialize)
            {
                RoUninitialize();
            }
        }
    }

    private static TDelegate GetVTableDelegate<TDelegate>(IntPtr comObject, int slotIndex)
        where TDelegate : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comObject);
        IntPtr methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    private static string ReadHString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero)
        {
            return string.Empty;
        }

        IntPtr buffer = WindowsGetStringRawBuffer(hstring, out uint length);
        return buffer == IntPtr.Zero || length == 0
            ? string.Empty
            : Marshal.PtrToStringUni(buffer, checked((int)length));
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetForDeviceIdDelegate(IntPtr instance, IntPtr deviceId, out IntPtr config);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBoolDelegate(IntPtr instance, out byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStringDelegate(IntPtr instance, out IntPtr value);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
