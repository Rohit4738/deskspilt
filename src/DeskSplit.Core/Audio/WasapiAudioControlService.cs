using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskSplit.Core.Contracts;

namespace DeskSplit.Core.Audio;

/// <summary>
/// Manages per-application audio session volume and mute state using only documented
/// user-mode Windows Core Audio (WASAPI) COM APIs. Never alters system default playback devices.
/// </summary>
public sealed class WasapiAudioControlService : IAudioControlService
{
    private const string LogCategory = "Audio";

    private readonly IDeskSplitLogger _logger;
    private readonly object _syncRoot = new();
    private IMMDeviceEnumerator? _deviceEnumerator;
    private EndpointNotificationClient? _notificationClient;
    private bool _notificationRegistered;
    private int _disposed;

    /// <summary>
    /// Fired when an audio endpoint device is added, removed, changes state, or changes default assignment.
    /// </summary>
    public event EventHandler<string>? AudioTopologyChanged;

    /// <summary>
    /// Initializes a new instance of <see cref="WasapiAudioControlService"/> and registers
    /// a safe endpoint notification callback when supported.
    /// </summary>
    public WasapiAudioControlService(IDeskSplitLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        InitializeDeviceEnumerator();
    }

    /// <inheritdoc />
    public IReadOnlyList<AudioDeviceInfo> GetPlaybackDevices()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Array.Empty<AudioDeviceInfo>();
        }

        var devices = new List<AudioDeviceInfo>();

        lock (_syncRoot)
        {
            var enumerator = EnsureDeviceEnumerator();
            if (enumerator is null)
            {
                return devices;
            }

            string? defaultDeviceId = TryGetDefaultPlaybackDeviceId(enumerator);

            IMMDeviceCollection? collection = null;
            try
            {
                int hr = enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceState.Active, out collection);
                if (hr != WasapiConstants.S_OK || collection is null)
                {
                    _logger.Warning(LogCategory, $"Failed to enumerate active playback devices (HRESULT 0x{hr:X8}).");
                    return devices;
                }

                hr = collection.GetCount(out uint count);
                if (hr != WasapiConstants.S_OK)
                {
                    _logger.Warning(LogCategory, $"Failed to query playback device count (HRESULT 0x{hr:X8}).");
                    return devices;
                }

                for (uint i = 0; i < count; i++)
                {
                    IMMDevice? device = null;
                    try
                    {
                        if (collection.Item(i, out device) != WasapiConstants.S_OK || device is null)
                        {
                            continue;
                        }

                        if (device.GetId(out string? deviceId) != WasapiConstants.S_OK || string.IsNullOrWhiteSpace(deviceId))
                        {
                            continue;
                        }

                        string friendlyName = TryGetDeviceFriendlyName(device, deviceId);
                        bool isDefault = defaultDeviceId is not null &&
                                         string.Equals(deviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase);

                        devices.Add(new AudioDeviceInfo(
                            DeviceId: deviceId,
                            FriendlyName: friendlyName,
                            IsDefaultPlaybackDevice: isDefault,
                            IsActive: true));
                    }
                    catch (COMException ex)
                    {
                        _logger.Warning(LogCategory, $"Skipped disconnected audio device during enumeration (0x{ex.HResult:X8}).");
                    }
                    finally
                    {
                        ReleaseComObjectSafe(device);
                    }
                }
            }
            catch (COMException ex)
            {
                _logger.Error(LogCategory, "COM failure while enumerating playback devices.", ex);
            }
            finally
            {
                ReleaseComObjectSafe(collection);
            }
        }

        return devices;
    }

    /// <inheritdoc />
    public IReadOnlyList<AppAudioSessionInfo> GetAppAudioSessions()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Array.Empty<AppAudioSessionInfo>();
        }

        var results = new List<AppAudioSessionInfo>();

        lock (_syncRoot)
        {
            var enumerator = EnsureDeviceEnumerator();
            if (enumerator is null)
            {
                return results;
            }

            IMMDeviceCollection? collection = null;
            try
            {
                int hr = enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceState.Active, out collection);
                if (hr != WasapiConstants.S_OK || collection is null)
                {
                    _logger.Warning(LogCategory, $"Unable to enumerate playback endpoints for sessions (HRESULT 0x{hr:X8}).");
                    return results;
                }

                if (collection.GetCount(out uint deviceCount) != WasapiConstants.S_OK)
                {
                    return results;
                }

                for (uint d = 0; d < deviceCount; d++)
                {
                    IMMDevice? device = null;
                    try
                    {
                        if (collection.Item(d, out device) != WasapiConstants.S_OK || device is null)
                        {
                            continue;
                        }

                        EnumerateDeviceSessions(device, results);
                    }
                    catch (COMException ex)
                    {
                        _logger.Warning(LogCategory, $"Audio device disconnected while reading sessions (0x{ex.HResult:X8}).");
                    }
                    finally
                    {
                        ReleaseComObjectSafe(device);
                    }
                }
            }
            catch (COMException ex)
            {
                _logger.Error(LogCategory, "COM failure while enumerating application audio sessions.", ex);
            }
            finally
            {
                ReleaseComObjectSafe(collection);
            }
        }

        return results;
    }

    /// <inheritdoc />
    public bool? TryGetSessionMute(string sessionInstanceId)
    {
        if (string.IsNullOrWhiteSpace(sessionInstanceId) || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        bool? muted = null;
        TryExecuteOnSession(sessionInstanceId, simpleVolume =>
        {
            int hr = simpleVolume.GetMute(out bool isMuted);
            if (hr == WasapiConstants.S_OK)
            {
                muted = isMuted;
            }

            return hr;
        });

        return muted;
    }

    /// <inheritdoc />
    public float? TryGetSessionVolume(string sessionInstanceId)
    {
        if (string.IsNullOrWhiteSpace(sessionInstanceId) || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        float? volume = null;
        TryExecuteOnSession(sessionInstanceId, simpleVolume =>
        {
            int hr = simpleVolume.GetMasterVolume(out float level);
            if (hr == WasapiConstants.S_OK)
            {
                volume = Math.Clamp(level, 0.0f, 1.0f);
            }

            return hr;
        });

        return volume;
    }

    /// <inheritdoc />
    public OperationResult SetSessionMute(string sessionInstanceId, bool mute)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new OperationResult(false, "Audio control service has been disposed.");
        }

        if (string.IsNullOrWhiteSpace(sessionInstanceId))
        {
            return new OperationResult(false, "Session identifier cannot be empty.");
        }

        return TryExecuteOnSession(sessionInstanceId, simpleVolume =>
        {
            var context = Guid.Empty;
            return simpleVolume.SetMute(mute, ref context);
        }, mute ? "Application audio muted." : "Application audio unmuted.");
    }

    /// <inheritdoc />
    public OperationResult SetSessionVolume(string sessionInstanceId, float volume)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new OperationResult(false, "Audio control service has been disposed.");
        }

        if (string.IsNullOrWhiteSpace(sessionInstanceId))
        {
            return new OperationResult(false, "Session identifier cannot be empty.");
        }

        if (float.IsNaN(volume) || float.IsInfinity(volume))
        {
            return new OperationResult(false, "Volume value must be a finite number between 0.0 and 1.0.");
        }

        float clamped = Math.Clamp(volume, 0.0f, 1.0f);
        return TryExecuteOnSession(sessionInstanceId, simpleVolume =>
        {
            var context = Guid.Empty;
            return simpleVolume.SetMasterVolume(clamped, ref context);
        }, $"Application volume set to {Math.Round(clamped * 100)}%.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_syncRoot)
        {
            if (_deviceEnumerator is not null && _notificationClient is not null && _notificationRegistered)
            {
                try
                {
                    _deviceEnumerator.UnregisterEndpointNotificationCallback(_notificationClient);
                }
                catch (COMException ex)
                {
                    _logger.Warning(LogCategory, $"Failed to unregister audio notification callback cleanly (0x{ex.HResult:X8}).");
                }
                finally
                {
                    _notificationRegistered = false;
                }
            }

            _notificationClient = null;
            ReleaseComObjectSafe(_deviceEnumerator);
            _deviceEnumerator = null;
        }
    }

    private void InitializeDeviceEnumerator()
    {
        lock (_syncRoot)
        {
            var enumerator = EnsureDeviceEnumerator();
            if (enumerator is null)
            {
                return;
            }

            try
            {
                var client = new EndpointNotificationClient(this);
                int hr = enumerator.RegisterEndpointNotificationCallback(client);
                if (hr == WasapiConstants.S_OK)
                {
                    _notificationClient = client;
                    _notificationRegistered = true;
                }
                else
                {
                    _logger.Warning(LogCategory, $"WASAPI endpoint notification registration returned HRESULT 0x{hr:X8}; continuing without live topology events.");
                }
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException)
            {
                _logger.Warning(LogCategory, $"Could not register WASAPI endpoint notifications: {ex.Message}");
            }
        }
    }

    private IMMDeviceEnumerator? EnsureDeviceEnumerator()
    {
        if (_deviceEnumerator is not null)
        {
            return _deviceEnumerator;
        }

        try
        {
            _deviceEnumerator = (object)new MMDeviceEnumeratorComObject() as IMMDeviceEnumerator;
        }
        catch (COMException ex)
        {
            _logger.Error(LogCategory, "Unable to instantiate Windows MMDeviceEnumerator.", ex);
        }

        return _deviceEnumerator;
    }

    private void EnumerateDeviceSessions(IMMDevice device, List<AppAudioSessionInfo> results)
    {
        if (device.GetId(out string? deviceId) != WasapiConstants.S_OK || string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        string deviceFriendlyName = TryGetDeviceFriendlyName(device, deviceId);

        IAudioSessionManager2? sessionManager = null;
        IAudioSessionEnumerator? sessionEnumerator = null;

        try
        {
            var iid = WasapiConstants.IID_IAudioSessionManager2;
            int hr = device.Activate(ref iid, WasapiConstants.ClsCtxAll, 0, out object? mgrObj);
            if (hr != WasapiConstants.S_OK || mgrObj is not IAudioSessionManager2 manager)
            {
                return;
            }

            sessionManager = manager;
            hr = sessionManager.GetSessionEnumerator(out sessionEnumerator);
            if (hr != WasapiConstants.S_OK || sessionEnumerator is null)
            {
                return;
            }

            if (sessionEnumerator.GetCount(out int sessionCount) != WasapiConstants.S_OK || sessionCount <= 0)
            {
                return;
            }

            for (int i = 0; i < sessionCount; i++)
            {
                IAudioSessionControl? sessionControl = null;
                try
                {
                    if (sessionEnumerator.GetSession(i, out sessionControl) != WasapiConstants.S_OK || sessionControl is null)
                    {
                        continue;
                    }

                    if (sessionControl.GetState(out AudioSessionState state) != WasapiConstants.S_OK ||
                        state == AudioSessionState.Expired)
                    {
                        continue;
                    }

                    if (sessionControl is not IAudioSessionControl2 control2)
                    {
                        continue;
                    }

                    int pid = 0;
                    if (control2.GetProcessId(out uint rawPid) == WasapiConstants.S_OK)
                    {
                        pid = unchecked((int)rawPid);
                    }

                    bool isSystemSound = control2.IsSystemSoundsSession() == WasapiConstants.S_OK;
                    string processName = ResolveProcessName(pid, isSystemSound);
                    string displayName = ResolveSessionDisplayName(sessionControl, processName, isSystemSound);
                    string sessionInstanceId = BuildSessionKey(control2, deviceId, pid, processName, isSystemSound, i);

                    float volume = 1.0f;
                    bool isMuted = false;

                    if (sessionControl is ISimpleAudioVolume simpleVolume)
                    {
                        if (simpleVolume.GetMasterVolume(out float rawVol) == WasapiConstants.S_OK)
                        {
                            volume = Math.Clamp(rawVol, 0.0f, 1.0f);
                        }

                        if (simpleVolume.GetMute(out bool rawMute) == WasapiConstants.S_OK)
                        {
                            isMuted = rawMute;
                        }
                    }

                    results.Add(new AppAudioSessionInfo(
                        SessionInstanceId: sessionInstanceId,
                        DeviceId: deviceId,
                        DeviceFriendlyName: deviceFriendlyName,
                        ProcessId: pid,
                        ProcessName: processName,
                        DisplayName: displayName,
                        Volume: volume,
                        IsMuted: isMuted,
                        IsSystemSoundSession: isSystemSound));
                }
                catch (COMException ex)
                {
                    _logger.Warning(LogCategory, $"Skipped audio session on '{deviceFriendlyName}' due to COM error (0x{ex.HResult:X8}).");
                }
                finally
                {
                    // IAudioSessionControl2 and ISimpleAudioVolume share the same RCW as sessionControl.
                    ReleaseComObjectSafe(sessionControl);
                }
            }
        }
        finally
        {
            ReleaseComObjectSafe(sessionEnumerator);
            ReleaseComObjectSafe(sessionManager);
        }
    }

    private OperationResult TryExecuteOnSession(
        string targetSessionInstanceId,
        Func<ISimpleAudioVolume, int> operation,
        string successMessage = "Completed.")
    {
        lock (_syncRoot)
        {
            var enumerator = EnsureDeviceEnumerator();
            if (enumerator is null)
            {
                return new OperationResult(false, "Windows audio device enumerator is unavailable.");
            }

            IMMDeviceCollection? collection = null;
            try
            {
                int hr = enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceState.Active, out collection);
                if (hr != WasapiConstants.S_OK || collection is null)
                {
                    return CreateHResultFailure("Unable to query active playback devices.", hr);
                }

                if (collection.GetCount(out uint deviceCount) != WasapiConstants.S_OK)
                {
                    return new OperationResult(false, "Unable to read playback device count.");
                }

                for (uint d = 0; d < deviceCount; d++)
                {
                    IMMDevice? device = null;
                    IAudioSessionManager2? sessionManager = null;
                    IAudioSessionEnumerator? sessionEnumerator = null;

                    try
                    {
                        if (collection.Item(d, out device) != WasapiConstants.S_OK || device is null)
                        {
                            continue;
                        }

                        if (device.GetId(out string? deviceId) != WasapiConstants.S_OK || string.IsNullOrWhiteSpace(deviceId))
                        {
                            continue;
                        }

                        var iid = WasapiConstants.IID_IAudioSessionManager2;
                        if (device.Activate(ref iid, WasapiConstants.ClsCtxAll, 0, out object? mgrObj) != WasapiConstants.S_OK ||
                            mgrObj is not IAudioSessionManager2 manager)
                        {
                            continue;
                        }

                        sessionManager = manager;
                        if (sessionManager.GetSessionEnumerator(out sessionEnumerator) != WasapiConstants.S_OK ||
                            sessionEnumerator is null)
                        {
                            continue;
                        }

                        if (sessionEnumerator.GetCount(out int sessionCount) != WasapiConstants.S_OK)
                        {
                            continue;
                        }

                        for (int i = 0; i < sessionCount; i++)
                        {
                            IAudioSessionControl? sessionControl = null;
                            try
                            {
                                if (sessionEnumerator.GetSession(i, out sessionControl) != WasapiConstants.S_OK ||
                                    sessionControl is null)
                                {
                                    continue;
                                }

                                if (sessionControl.GetState(out AudioSessionState state) != WasapiConstants.S_OK ||
                                    state == AudioSessionState.Expired)
                                {
                                    continue;
                                }

                                if (sessionControl is not IAudioSessionControl2 control2)
                                {
                                    continue;
                                }

                                int pid = 0;
                                if (control2.GetProcessId(out uint rawPid) == WasapiConstants.S_OK)
                                {
                                    pid = unchecked((int)rawPid);
                                }

                                bool isSystemSound = control2.IsSystemSoundsSession() == WasapiConstants.S_OK;
                                string processName = ResolveProcessName(pid, isSystemSound);
                                string key = BuildSessionKey(control2, deviceId, pid, processName, isSystemSound, i);

                                if (!string.Equals(key, targetSessionInstanceId, StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                if (sessionControl is not ISimpleAudioVolume simpleVolume)
                                {
                                    return new OperationResult(
                                        false,
                                        "Target audio session does not expose ISimpleAudioVolume.",
                                        IsSupportedLimitation: true);
                                }

                                int opHr = operation(simpleVolume);
                                if (opHr >= WasapiConstants.S_OK)
                                {
                                    return new OperationResult(true, successMessage);
                                }

                                return CreateHResultFailure("Failed to update application audio state.", opHr);
                            }
                            finally
                            {
                                ReleaseComObjectSafe(sessionControl);
                            }
                        }
                    }
                    catch (COMException ex)
                    {
                        if (ex.HResult == WasapiConstants.AUDCLNT_E_DEVICE_INVALIDATED)
                        {
                            _logger.Warning(LogCategory, "Audio device invalidated while updating session.");
                            return new OperationResult(false, "The audio device was disconnected or invalidated.", Error: ex);
                        }

                        _logger.Warning(LogCategory, $"COM error while accessing audio device (0x{ex.HResult:X8}).");
                    }
                    finally
                    {
                        ReleaseComObjectSafe(sessionEnumerator);
                        ReleaseComObjectSafe(sessionManager);
                        ReleaseComObjectSafe(device);
                    }
                }
            }
            catch (COMException ex)
            {
                _logger.Error(LogCategory, "COM failure while locating application audio session.", ex);
                return CreateHResultFailure("Audio subsystem error occurred.", ex.HResult, ex);
            }
            finally
            {
                ReleaseComObjectSafe(collection);
            }
        }

        return new OperationResult(false, "The target application audio session is no longer active.");
    }

    private static string? TryGetDefaultPlaybackDeviceId(IMMDeviceEnumerator enumerator)
    {
        IMMDevice? defaultDevice = null;
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out defaultDevice);
            if (hr != WasapiConstants.S_OK || defaultDevice is null)
            {
                return null;
            }

            return defaultDevice.GetId(out string? id) == WasapiConstants.S_OK ? id : null;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            ReleaseComObjectSafe(defaultDevice);
        }
    }

    private static string TryGetDeviceFriendlyName(IMMDevice device, string fallbackId)
    {
        IPropertyStore? store = null;
        var propVariant = default(PropVariant);
        try
        {
            if (device.OpenPropertyStore(WasapiConstants.StgmRead, out store) != WasapiConstants.S_OK || store is null)
            {
                return fallbackId;
            }

            var key = WasapiConstants.PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out propVariant) == WasapiConstants.S_OK &&
                propVariant.vt == WasapiConstants.VtLpwstr &&
                propVariant.pwszVal != 0)
            {
                string? name = Marshal.PtrToStringUni(propVariant.pwszVal);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
        }
        catch (COMException)
        {
            // Fallback to device ID if property store cannot be read on a disconnecting device.
        }
        finally
        {
            _ = WasapiConstants.PropVariantClear(ref propVariant);
            ReleaseComObjectSafe(store);
        }

        return fallbackId;
    }

    private static string ResolveProcessName(int processId, bool isSystemSound)
    {
        if (isSystemSound && processId == 0)
        {
            return "System Sounds";
        }

        if (processId <= 0)
        {
            return $"Process #{processId}";
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return string.IsNullOrWhiteSpace(process.ProcessName)
                ? $"Process #{processId}"
                : process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return $"Process #{processId}";
        }
    }

    private static string ResolveSessionDisplayName(
        IAudioSessionControl sessionControl,
        string processName,
        bool isSystemSound)
    {
        try
        {
            if (sessionControl.GetDisplayName(out string? rawName) == WasapiConstants.S_OK &&
                !string.IsNullOrWhiteSpace(rawName) &&
                !rawName.StartsWith('@'))
            {
                return rawName;
            }
        }
        catch (COMException)
        {
            // Ignore and fall back to resolved process name.
        }

        return isSystemSound ? "System Sounds" : processName;
    }

    private static string BuildSessionKey(
        IAudioSessionControl2 control2,
        string deviceId,
        int pid,
        string processName,
        bool isSystemSound,
        int index)
    {
        try
        {
            if (control2.GetSessionInstanceIdentifier(out string? instanceId) == WasapiConstants.S_OK &&
                !string.IsNullOrWhiteSpace(instanceId))
            {
                return instanceId;
            }
        }
        catch (COMException)
        {
            // Fall through to deterministic fallback key.
        }

        return $"{deviceId}|{pid}|{(isSystemSound ? "system" : processName)}|{index}";
    }

    private static OperationResult CreateHResultFailure(string prefix, int hresult, Exception? existingException = null)
    {
        Exception? ex = existingException ?? Marshal.GetExceptionForHR(hresult);
        string detail = hresult switch
        {
            WasapiConstants.AUDCLNT_E_DEVICE_INVALIDATED => "The audio device was disconnected or invalidated.",
            WasapiConstants.AUDCLNT_E_SERVICE_NOT_RUNNING => "The Windows Audio service is not running.",
            _ => $"{prefix} (HRESULT 0x{hresult:X8})"
        };

        return new OperationResult(false, detail, Error: ex);
    }

    private void RaiseTopologyChanged(string reason)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            AudioTopologyChanged?.Invoke(this, reason);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogCategory, $"AudioTopologyChanged handler threw an exception: {ex.Message}");
        }
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(comObj))
            {
                Marshal.FinalReleaseComObject(comObj);
            }
        }
        catch (Exception)
        {
            // Ignore cleanup failures during COM teardown.
        }
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class EndpointNotificationClient : IMMNotificationClient
    {
        private readonly WasapiAudioControlService _owner;

        public EndpointNotificationClient(WasapiAudioControlService owner)
        {
            _owner = owner;
        }

        public void OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
            => _owner.RaiseTopologyChanged($"DeviceStateChanged:{pwstrDeviceId}:{dwNewState}");

        public void OnDeviceAdded(string pwstrDeviceId)
            => _owner.RaiseTopologyChanged($"DeviceAdded:{pwstrDeviceId}");

        public void OnDeviceRemoved(string pwstrDeviceId)
            => _owner.RaiseTopologyChanged($"DeviceRemoved:{pwstrDeviceId}");

        public void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            if (flow == EDataFlow.eRender)
            {
                _owner.RaiseTopologyChanged($"DefaultDeviceChanged:{role}:{pwstrDefaultDeviceId ?? "none"}");
            }
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            // Intentionally ignored to avoid noisy topology refreshes on unrelated property edits.
        }
    }
}
