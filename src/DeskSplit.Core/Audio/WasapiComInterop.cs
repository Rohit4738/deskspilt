using System.Runtime.InteropServices;

namespace DeskSplit.Core.Audio;

/// <summary>
/// Documented Windows Core Audio (WASAPI) COM CoClass for enumerating audio endpoints.
/// </summary>
[ComImport]
[Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal sealed class MMDeviceEnumeratorComObject
{
}

/// <summary>
/// Direction of audio data flow for an audio endpoint device.
/// </summary>
internal enum EDataFlow
{
    eRender = 0,
    eCapture = 1,
    eAll = 2
}

/// <summary>
/// Role assigned to an audio endpoint device.
/// </summary>
internal enum ERole
{
    eConsole = 0,
    eMultimedia = 1,
    eCommunications = 2
}

/// <summary>
/// State flags for Windows audio endpoint devices.
/// </summary>
internal static class DeviceState
{
    public const uint Active = 0x00000001;
    public const uint Disabled = 0x00000002;
    public const uint NotPresent = 0x00000004;
    public const uint Unplugged = 0x00000008;
    public const uint MaskAll = 0x0000000F;
}

/// <summary>
/// Current state of a WASAPI audio session.
/// </summary>
internal enum AudioSessionState
{
    Inactive = 0,
    Active = 1,
    Expired = 2
}

/// <summary>
/// Identifies a Windows property in an <see cref="IPropertyStore"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid fmtid;
    public uint pid;
}

/// <summary>
/// Managed representation of a native PROPVARIANT for reading string properties.
/// </summary>
[StructLayout(LayoutKind.Explicit)]
internal struct PropVariant
{
    [FieldOffset(0)]
    public ushort vt;

    [FieldOffset(2)]
    public ushort wReserved1;

    [FieldOffset(4)]
    public ushort wReserved2;

    [FieldOffset(6)]
    public ushort wReserved3;

    [FieldOffset(8)]
    public nint pwszVal;

    // Ensures 24-byte total size on 64-bit Windows matching native PROPVARIANT.
    [FieldOffset(16)]
    public nint padding;
}

/// <summary>
/// Well-known documented WASAPI GUIDs, property keys, and HRESULT constants.
/// </summary>
internal static class WasapiConstants
{
    public const uint ClsCtxAll = 23;
    public const uint StgmRead = 0x00000000;
    public const ushort VtLpwstr = 31;

    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    public const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
    public const int E_NOTFOUND = unchecked((int)0x80070490);

    public static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static readonly PropertyKey PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PropVariant pvar);
}

/// <summary>
/// Documented IMMDeviceEnumerator interface for enumerating Windows audio endpoint devices.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection? ppDevices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? ppEndpoint);

    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
}

/// <summary>
/// Documented IMMDeviceCollection interface representing a collection of audio endpoints.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
internal interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out uint pcDevices);

    [PreserveSig]
    int Item(uint nDevice, out IMMDevice? ppDevice);
}

/// <summary>
/// Documented IMMDevice interface representing a single Windows audio endpoint device.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(
        ref Guid iid,
        uint dwClsCtx,
        nint pActivationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);

    [PreserveSig]
    int OpenPropertyStore(uint stgmAccess, out IPropertyStore? ppProperties);

    [PreserveSig]
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);

    [PreserveSig]
    int GetState(out uint pdwState);
}

/// <summary>
/// Documented IMMNotificationClient callback interface for audio endpoint topology changes.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal interface IMMNotificationClient
{
    void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

    void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

    void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

    void OnDefaultDeviceChanged(
        EDataFlow flow,
        ERole role,
        [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

    void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
}

/// <summary>
/// Documented IPropertyStore interface for reading audio endpoint metadata properties.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint cProps);

    [PreserveSig]
    int GetAt(uint iProp, out PropertyKey pkey);

    [PreserveSig]
    int GetValue(ref PropertyKey key, out PropVariant pv);

    [PreserveSig]
    int SetValue(ref PropertyKey key, ref PropVariant propvar);

    [PreserveSig]
    int Commit();
}

/// <summary>
/// Documented IAudioSessionManager2 interface for enumerating per-application audio sessions.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
internal interface IAudioSessionManager2
{
    // IAudioSessionManager base vtable slots
    [PreserveSig]
    int GetAudioSessionControl(
        ref Guid audioSessionGuid,
        uint streamFlags,
        out IAudioSessionControl? sessionControl);

    [PreserveSig]
    int GetSimpleAudioVolume(
        ref Guid audioSessionGuid,
        uint streamFlags,
        out ISimpleAudioVolume? audioVolume);

    // IAudioSessionManager2 slots
    [PreserveSig]
    int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);

    [PreserveSig]
    int RegisterSessionNotification(nint sessionNotification);

    [PreserveSig]
    int UnregisterSessionNotification(nint sessionNotification);

    [PreserveSig]
    int RegisterDuckNotification(
        [MarshalAs(UnmanagedType.LPWStr)] string sessionId,
        nint duckNotification);

    [PreserveSig]
    int UnregisterDuckNotification(nint duckNotification);
}

/// <summary>
/// Documented IAudioSessionEnumerator interface for iterating audio sessions on an endpoint.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
internal interface IAudioSessionEnumerator
{
    [PreserveSig]
    int GetCount(out int sessionCount);

    [PreserveSig]
    int GetSession(int sessionCount, out IAudioSessionControl? session);
}

/// <summary>
/// Documented IAudioSessionControl interface for querying basic session state and metadata.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
internal interface IAudioSessionControl
{
    [PreserveSig]
    int GetState(out AudioSessionState pRetVal);

    [PreserveSig]
    int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

    [PreserveSig]
    int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid pRetVal);

    [PreserveSig]
    int SetGroupingParam(ref Guid @override, ref Guid eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(nint newNotifications);

    [PreserveSig]
    int UnregisterAudioSessionNotification(nint newNotifications);
}

/// <summary>
/// Documented IAudioSessionControl2 interface for querying session process ID and instance identifiers.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
internal interface IAudioSessionControl2
{
    // IAudioSessionControl base vtable slots
    [PreserveSig]
    int GetState(out AudioSessionState pRetVal);

    [PreserveSig]
    int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);

    [PreserveSig]
    int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

    [PreserveSig]
    int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);

    [PreserveSig]
    int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

    [PreserveSig]
    int GetGroupingParam(out Guid pRetVal);

    [PreserveSig]
    int SetGroupingParam(ref Guid @override, ref Guid eventContext);

    [PreserveSig]
    int RegisterAudioSessionNotification(nint newNotifications);

    [PreserveSig]
    int UnregisterAudioSessionNotification(nint newNotifications);

    // IAudioSessionControl2 slots
    [PreserveSig]
    int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);

    [PreserveSig]
    int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string? pRetVal);

    [PreserveSig]
    int GetProcessId(out uint pRetVal);

    [PreserveSig]
    int IsSystemSoundsSession();

    [PreserveSig]
    int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}

/// <summary>
/// Documented ISimpleAudioVolume interface for reading and setting per-session volume and mute state.
/// </summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
internal interface ISimpleAudioVolume
{
    [PreserveSig]
    int SetMasterVolume(float fLevel, ref Guid eventContext);

    [PreserveSig]
    int GetMasterVolume(out float pfLevel);

    [PreserveSig]
    int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);

    [PreserveSig]
    int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
}
