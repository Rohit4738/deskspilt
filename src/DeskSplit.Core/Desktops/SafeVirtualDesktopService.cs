using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskSplit.Core.Contracts;

namespace DeskSplit.Core.Desktops;

/// <summary>
/// Inspects Windows Virtual Desktops and manages non-destructive window state
/// using only documented user-mode Shell (<see cref="IVirtualDesktopManager"/>) and Win32 APIs.
/// </summary>
public sealed class SafeVirtualDesktopService : IVirtualDesktopService
{
    private const string LogCategory = "Desktops";

    private static readonly HashSet<string> ExcludedShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "Windows.UI.Core.CoreWindow"
    };

    private readonly IDeskSplitLogger _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="SafeVirtualDesktopService"/>.
    /// </summary>
    public SafeVirtualDesktopService(IDeskSplitLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public IReadOnlyList<VirtualDesktopGroup> GetWindowsGroupedByDesktop()
    {
        var discoveredWindows = new List<WindowInfo>();
        IVirtualDesktopManager? vdm = TryCreateVirtualDesktopManager();

        try
        {
            VirtualDesktopComInterop.EnumWindows((hWnd, _) =>
            {
                try
                {
                    if (!ShouldIncludeWindow(hWnd, out string title))
                    {
                        return true;
                    }

                    int processId = 0;
                    if (VirtualDesktopComInterop.GetWindowThreadProcessId(hWnd, out uint rawPid) != 0)
                    {
                        processId = unchecked((int)rawPid);
                    }

                    string processName = ResolveProcessName(processId);
                    bool isMinimized = VirtualDesktopComInterop.IsIconic(hWnd);

                    (Guid? desktopId, bool isOnCurrentDesktop) = QueryVirtualDesktopAssociation(vdm, hWnd);

                    discoveredWindows.Add(new WindowInfo(
                        Handle: hWnd,
                        ProcessId: processId,
                        ProcessName: processName,
                        Title: title,
                        VirtualDesktopId: desktopId,
                        IsOnCurrentVirtualDesktop: isOnCurrentDesktop,
                        IsMinimized: isMinimized));
                }
                catch (Exception ex)
                {
                    _logger.Warning(LogCategory, $"Skipped window 0x{hWnd:X} during enumeration: {ex.Message}");
                }

                return true;
            }, 0);
        }
        finally
        {
            ReleaseComObjectSafe(vdm);
        }

        return GroupWindowsByDesktop(discoveredWindows);
    }

    /// <inheritdoc />
    public bool? TryGetWindowMinimized(nint windowHandle)
    {
        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return null;
        }

        return VirtualDesktopComInterop.IsIconic(windowHandle);
    }

    /// <inheritdoc />
    public OperationResult SetWindowMinimized(nint windowHandle, bool minimize)
    {
        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window is no longer open.");
        }

        int command = minimize ? VirtualDesktopComInterop.SwMinimize : VirtualDesktopComInterop.SwRestore;
        Marshal.SetLastPInvokeError(0);
        bool result = VirtualDesktopComInterop.ShowWindowAsync(windowHandle, command);
        int lastError = Marshal.GetLastWin32Error();

        if (!result && lastError == VirtualDesktopComInterop.ErrorAccessDenied)
        {
            return new OperationResult(
                false,
                "Windows blocked changing this window because it is running with elevated (Administrator) privileges.",
                IsSupportedLimitation: true);
        }

        if (!VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window closed before its state could be changed.");
        }

        return new OperationResult(true, minimize ? "Window minimized." : "Window restored.");
    }

    /// <inheritdoc />
    public OperationResult TryMoveOwnWindowToDesktop(nint windowHandle, Guid targetDesktopId)
    {
        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window is no longer valid.");
        }

        if (targetDesktopId == Guid.Empty)
        {
            return new OperationResult(false, "Target Virtual Desktop ID cannot be empty.");
        }

        _ = VirtualDesktopComInterop.GetWindowThreadProcessId(windowHandle, out uint rawPid);
        int ownerPid = unchecked((int)rawPid);
        if (ownerPid != Environment.ProcessId)
        {
            return new OperationResult(
                false,
                "Windows restricts moving windows owned by other apps via documented APIs. Use Win + Tab (Task View) to move third-party app windows safely.",
                IsSupportedLimitation: true);
        }

        IVirtualDesktopManager? vdm = TryCreateVirtualDesktopManager();
        if (vdm is null)
        {
            return new OperationResult(
                false,
                "Windows VirtualDesktopManager COM service is unavailable in this session.",
                IsSupportedLimitation: true);
        }

        try
        {
            Guid desktopId = targetDesktopId;
            int hr = vdm.MoveWindowToDesktop(windowHandle, ref desktopId);
            if (hr == VirtualDesktopComInterop.S_OK)
            {
                return new OperationResult(true, "Moved DeskSplit window to the target Virtual Desktop.");
            }

            Exception? ex = Marshal.GetExceptionForHR(hr);
            _logger.Warning(LogCategory, $"MoveWindowToDesktop failed with HRESULT 0x{hr:X8}.");
            return new OperationResult(
                false,
                $"Windows declined moving the DeskSplit window (HRESULT 0x{hr:X8}).",
                Error: ex);
        }
        catch (COMException ex)
        {
            _logger.Error(LogCategory, "COM failure while moving DeskSplit window to Virtual Desktop.", ex);
            return new OperationResult(false, $"Failed to move DeskSplit window: {ex.Message}", Error: ex);
        }
        finally
        {
            ReleaseComObjectSafe(vdm);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<DisplayMonitorInfo> GetDisplays()
    {
        var rawMonitors = new List<(string DeviceName, bool IsPrimary, int WorkLeft, int WorkTop, int WorkWidth, int WorkHeight)>();

        try
        {
            VirtualDesktopComInterop.EnumDisplayMonitors(
                0,
                0,
                (hMonitor, _, _, _) =>
                {
                    try
                    {
                        var info = new VirtualDesktopComInterop.MONITORINFOEXW
                        {
                            cbSize = (uint)Marshal.SizeOf<VirtualDesktopComInterop.MONITORINFOEXW>(),
                            szDevice = string.Empty
                        };

                        if (!VirtualDesktopComInterop.GetMonitorInfoW(hMonitor, ref info))
                        {
                            return true;
                        }

                        bool isPrimary = (info.dwFlags & VirtualDesktopComInterop.MonitorInfoFPrimary) != 0;
                        string deviceName = string.IsNullOrWhiteSpace(info.szDevice)
                            ? $"DISPLAY_{rawMonitors.Count + 1}"
                            : info.szDevice.TrimEnd('\0');

                        int workWidth = Math.Max(0, info.rcWork.Right - info.rcWork.Left);
                        int workHeight = Math.Max(0, info.rcWork.Bottom - info.rcWork.Top);

                        rawMonitors.Add((
                            deviceName,
                            isPrimary,
                            info.rcWork.Left,
                            info.rcWork.Top,
                            workWidth,
                            workHeight));
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(LogCategory, $"Skipped monitor 0x{hMonitor:X} during enumeration: {ex.Message}");
                    }

                    return true;
                },
                0);
        }
        catch (Exception ex)
        {
            _logger.Warning(LogCategory, $"Display enumeration failed: {ex.Message}");
        }

        if (rawMonitors.Count == 0)
        {
            return Array.Empty<DisplayMonitorInfo>();
        }

        var ordered = rawMonitors
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.WorkLeft)
            .ThenBy(m => m.WorkTop)
            .ThenBy(m => m.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var displays = new List<DisplayMonitorInfo>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var m = ordered[i];
            int index = i + 1;
            string label = m.IsPrimary ? $"Display {index} (Primary)" : $"Display {index}";
            displays.Add(new DisplayMonitorInfo(
                DeviceName: m.DeviceName,
                Index: index,
                FriendlyLabel: label,
                IsPrimary: m.IsPrimary,
                WorkAreaLeft: m.WorkLeft,
                WorkAreaTop: m.WorkTop,
                WorkAreaWidth: m.WorkWidth,
                WorkAreaHeight: m.WorkHeight));
        }

        return displays;
    }

    /// <inheritdoc />
    public WindowPlacementSnapshot? TryGetWindowPlacement(nint windowHandle)
    {
        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return null;
        }

        var placement = new VirtualDesktopComInterop.WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<VirtualDesktopComInterop.WINDOWPLACEMENT>()
        };
        if (!VirtualDesktopComInterop.GetWindowPlacement(windowHandle, ref placement))
        {
            return null;
        }

        bool wasMaximized = placement.showCmd == VirtualDesktopComInterop.SwMaximize;
        bool wasMinimized = placement.showCmd == VirtualDesktopComInterop.SwShowMinimized ||
                            placement.showCmd == VirtualDesktopComInterop.SwMinimize ||
                            VirtualDesktopComInterop.IsIconic(windowHandle);

        VirtualDesktopComInterop.RECT bounds;
        if (wasMinimized || !VirtualDesktopComInterop.GetWindowRect(windowHandle, out bounds))
        {
            bounds = placement.rcNormalPosition;
        }

        int width = Math.Max(1, bounds.Right - bounds.Left);
        int height = Math.Max(1, bounds.Bottom - bounds.Top);

        return new WindowPlacementSnapshot(
            Left: bounds.Left,
            Top: bounds.Top,
            Width: width,
            Height: height,
            WasMaximized: wasMaximized,
            WasMinimized: wasMinimized);
    }

    /// <inheritdoc />
    public OperationResult MoveWindowToDisplay(nint windowHandle, string monitorDeviceName)
    {
        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window is no longer open.");
        }

        DisplayMonitorInfo? targetDisplay = GetDisplays()
            .FirstOrDefault(d => string.Equals(d.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase));

        if (targetDisplay is null)
        {
            return new OperationResult(false, $"Display '{monitorDeviceName}' is no longer connected.");
        }

        var placement = new VirtualDesktopComInterop.WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<VirtualDesktopComInterop.WINDOWPLACEMENT>()
        };
        bool hasPlacement = VirtualDesktopComInterop.GetWindowPlacement(windowHandle, ref placement);
        bool isMinimized = (hasPlacement && (placement.showCmd == VirtualDesktopComInterop.SwShowMinimized ||
                                             placement.showCmd == VirtualDesktopComInterop.SwMinimize)) ||
                           VirtualDesktopComInterop.IsIconic(windowHandle);
        bool isMaximized = hasPlacement && placement.showCmd == VirtualDesktopComInterop.SwMaximize;

        if (isMinimized || isMaximized)
        {
            Marshal.SetLastPInvokeError(0);
            bool restoreResult = VirtualDesktopComInterop.ShowWindowAsync(windowHandle, VirtualDesktopComInterop.SwRestore);
            int restoreError = Marshal.GetLastWin32Error();
            if (!restoreResult && restoreError == VirtualDesktopComInterop.ErrorAccessDenied)
            {
                return new OperationResult(
                    false,
                    "Windows blocked moving this window because it is running with elevated (Administrator) privileges.",
                    IsSupportedLimitation: true);
            }
        }

        (int currentWidth, int currentHeight) = ReadWindowDimensions(windowHandle, hasPlacement, placement, isMinimized || isMaximized);

        int minWidth = Math.Min(200, targetDisplay.WorkAreaWidth);
        int minHeight = Math.Min(150, targetDisplay.WorkAreaHeight);
        int targetWidth = Math.Clamp(currentWidth, minWidth, Math.Max(minWidth, targetDisplay.WorkAreaWidth));
        int targetHeight = Math.Clamp(currentHeight, minHeight, Math.Max(minHeight, targetDisplay.WorkAreaHeight));

        int targetLeft = targetDisplay.WorkAreaLeft + Math.Max(0, (targetDisplay.WorkAreaWidth - targetWidth) / 2);
        int targetTop = targetDisplay.WorkAreaTop + Math.Max(0, (targetDisplay.WorkAreaHeight - targetHeight) / 2);

        Marshal.SetLastPInvokeError(0);
        bool moved = VirtualDesktopComInterop.SetWindowPos(
            windowHandle,
            0,
            targetLeft,
            targetTop,
            targetWidth,
            targetHeight,
            VirtualDesktopComInterop.SwpNoZOrder | VirtualDesktopComInterop.SwpNoActivate);
        int lastError = Marshal.GetLastWin32Error();

        if (!moved && lastError == VirtualDesktopComInterop.ErrorAccessDenied)
        {
            return new OperationResult(
                false,
                "Windows blocked moving this window because it is running with elevated (Administrator) privileges.",
                IsSupportedLimitation: true);
        }

        if (!VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window closed before it could be moved.");
        }

        if (!moved)
        {
            string errorSuffix = lastError != 0 ? $" (Win32 error {lastError})" : string.Empty;
            return new OperationResult(false, $"Windows declined moving the window to {targetDisplay.FriendlyLabel}{errorSuffix}.");
        }

        return new OperationResult(true, $"Moved window to {targetDisplay.FriendlyLabel}.");
    }

    /// <inheritdoc />
    public OperationResult RestoreWindowPlacement(nint windowHandle, WindowPlacementSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window is no longer open.");
        }

        int width = Math.Max(200, snapshot.Width);
        int height = Math.Max(150, snapshot.Height);

        Marshal.SetLastPInvokeError(0);
        bool positioned = VirtualDesktopComInterop.SetWindowPos(
            windowHandle,
            0,
            snapshot.Left,
            snapshot.Top,
            width,
            height,
            VirtualDesktopComInterop.SwpNoZOrder | VirtualDesktopComInterop.SwpNoActivate);
        int posError = Marshal.GetLastWin32Error();

        if (!positioned && posError == VirtualDesktopComInterop.ErrorAccessDenied)
        {
            return new OperationResult(
                false,
                "Windows blocked restoring this window because it is running with elevated (Administrator) privileges.",
                IsSupportedLimitation: true);
        }

        if (!VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window closed before its placement could be restored.");
        }

        if (!positioned)
        {
            string errorSuffix = posError != 0 ? $" (Win32 error {posError})" : string.Empty;
            return new OperationResult(false, $"Windows declined restoring the window placement{errorSuffix}.");
        }

        int showCommand = snapshot.WasMaximized
            ? VirtualDesktopComInterop.SwMaximize
            : snapshot.WasMinimized
                ? VirtualDesktopComInterop.SwMinimize
                : VirtualDesktopComInterop.SwRestore;

        Marshal.SetLastPInvokeError(0);
        bool shown = VirtualDesktopComInterop.ShowWindowAsync(windowHandle, showCommand);
        int showError = Marshal.GetLastWin32Error();

        if (!shown && showError == VirtualDesktopComInterop.ErrorAccessDenied)
        {
            return new OperationResult(
                false,
                "Windows blocked restoring this window's state because it is running with elevated (Administrator) privileges.",
                IsSupportedLimitation: true);
        }

        if (!VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window closed before its placement could be restored.");
        }

        return new OperationResult(true, "Window placement restored.");
    }

    /// <inheritdoc />
    public OperationResult SetOwnWindowExcludeFromCapture(nint windowHandle, bool exclude)
    {
        if (windowHandle == 0 || !VirtualDesktopComInterop.IsWindow(windowHandle))
        {
            return new OperationResult(false, "The target window is not open.");
        }

        uint threadId = VirtualDesktopComInterop.GetWindowThreadProcessId(windowHandle, out uint rawPid);
        int ownerPid = unchecked((int)rawPid);
        if (threadId == 0 || ownerPid != Environment.ProcessId)
        {
            return new OperationResult(
                false,
                "Windows restricts SetWindowDisplayAffinity to windows owned by DeskSplit itself. Third-party apps like VLC cannot be hidden from capture without unsafe DLL injection.",
                IsSupportedLimitation: true);
        }

        uint affinity = exclude
            ? VirtualDesktopComInterop.WdaExcludeFromCapture
            : VirtualDesktopComInterop.WdaNone;

        Marshal.SetLastPInvokeError(0);
        bool applied = VirtualDesktopComInterop.SetWindowDisplayAffinity(windowHandle, affinity);
        if (applied)
        {
            return new OperationResult(
                true,
                exclude
                    ? "Window is now hidden from Windows screen capture (WDA_EXCLUDEFROMCAPTURE)."
                    : "Window screen capture visibility restored.");
        }

        int lastError = Marshal.GetLastWin32Error();
        _logger.Warning(
            LogCategory,
            $"SetWindowDisplayAffinity(0x{windowHandle:X}, 0x{affinity:X8}) failed with Win32 error {lastError}.");

        return new OperationResult(
            false,
            $"Windows could not apply capture exclusion (Win32 error {lastError}). Requires Windows 10 version 2004+ or Windows 11.",
            IsSupportedLimitation: true);
    }

    private static (int Width, int Height) ReadWindowDimensions(
        nint windowHandle,
        bool hasPlacement,
        VirtualDesktopComInterop.WINDOWPLACEMENT placement,
        bool preferNormalRect)
    {
        int width = 0;
        int height = 0;

        if (!preferNormalRect && VirtualDesktopComInterop.GetWindowRect(windowHandle, out VirtualDesktopComInterop.RECT rect))
        {
            width = rect.Right - rect.Left;
            height = rect.Bottom - rect.Top;
        }
        else if (hasPlacement)
        {
            width = placement.rcNormalPosition.Right - placement.rcNormalPosition.Left;
            height = placement.rcNormalPosition.Bottom - placement.rcNormalPosition.Top;
        }
        else if (VirtualDesktopComInterop.GetWindowRect(windowHandle, out VirtualDesktopComInterop.RECT fallbackRect))
        {
            width = fallbackRect.Right - fallbackRect.Left;
            height = fallbackRect.Bottom - fallbackRect.Top;
        }

        return (width > 0 ? width : 800, height > 0 ? height : 600);
    }

    private IVirtualDesktopManager? TryCreateVirtualDesktopManager()
    {
        try
        {
            return (object)new VirtualDesktopManagerComObject() as IVirtualDesktopManager;
        }
        catch (COMException ex)
        {
            _logger.Warning(LogCategory, $"VirtualDesktopManager COM activation failed (0x{ex.HResult:X8}).");
            return null;
        }
    }

    private (Guid? DesktopId, bool IsOnCurrentDesktop) QueryVirtualDesktopAssociation(
        IVirtualDesktopManager? vdm,
        nint hWnd)
    {
        if (vdm is null)
        {
            return (null, false);
        }

        bool isOnCurrent = false;
        Guid? desktopId = null;

        try
        {
            if (vdm.IsWindowOnCurrentVirtualDesktop(hWnd, out bool onCurrent) == VirtualDesktopComInterop.S_OK)
            {
                isOnCurrent = onCurrent;
            }
        }
        catch (COMException)
        {
            // Protected or UWP-hosted windows may reject Virtual Desktop queries.
        }

        try
        {
            if (vdm.GetWindowDesktopId(hWnd, out Guid rawId) == VirtualDesktopComInterop.S_OK &&
                rawId != Guid.Empty)
            {
                desktopId = rawId;
            }
        }
        catch (COMException)
        {
            // Protected or pinned windows may throw COMException when querying desktop ID.
        }

        return (desktopId, isOnCurrent);
    }

    private static bool ShouldIncludeWindow(nint hWnd, out string title)
    {
        title = string.Empty;

        if (!VirtualDesktopComInterop.IsWindowVisible(hWnd))
        {
            return false;
        }

        nint exStyle = VirtualDesktopComInterop.GetWindowLongPtr(hWnd, VirtualDesktopComInterop.GwlExStyle);
        if ((exStyle & VirtualDesktopComInterop.WsExToolWindow) != 0)
        {
            return false;
        }

        string className = ReadWindowClassName(hWnd);
        if (!string.IsNullOrEmpty(className) && ExcludedShellClasses.Contains(className))
        {
            return false;
        }

        title = ReadWindowTitle(hWnd);
        return !string.IsNullOrWhiteSpace(title);
    }

    private static string ReadWindowTitle(nint hWnd)
    {
        int length = VirtualDesktopComInterop.GetWindowTextLength(hWnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = new char[length + 1];
        int copied = VirtualDesktopComInterop.GetWindowText(hWnd, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied).Trim() : string.Empty;
    }

    private static string ReadWindowClassName(nint hWnd)
    {
        var buffer = new char[256];
        int copied = VirtualDesktopComInterop.GetClassName(hWnd, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
    }

    private static string ResolveProcessName(int processId)
    {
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

    private static IReadOnlyList<VirtualDesktopGroup> GroupWindowsByDesktop(List<WindowInfo> windows)
    {
        if (windows.Count == 0)
        {
            return Array.Empty<VirtualDesktopGroup>();
        }

        var groups = new List<VirtualDesktopGroup>();
        var groupedById = windows
            .Where(w => w.VirtualDesktopId.HasValue)
            .GroupBy(w => w.VirtualDesktopId!.Value)
            .ToList();

        var currentGroup = groupedById.FirstOrDefault(g => g.Any(w => w.IsOnCurrentVirtualDesktop));
        if (currentGroup is not null)
        {
            groups.Add(new VirtualDesktopGroup(
                DesktopId: currentGroup.Key,
                DisplayLabel: "Current Desktop",
                IsCurrentDesktop: true,
                Windows: SortWindows(currentGroup)));
        }

        int otherIndex = 2;
        foreach (var group in groupedById.Where(g => currentGroup is null || g.Key != currentGroup.Key))
        {
            groups.Add(new VirtualDesktopGroup(
                DesktopId: group.Key,
                DisplayLabel: $"Desktop {otherIndex++}",
                IsCurrentDesktop: false,
                Windows: SortWindows(group)));
        }

        var unassigned = windows.Where(w => !w.VirtualDesktopId.HasValue).ToList();
        if (unassigned.Count > 0)
        {
            groups.Add(new VirtualDesktopGroup(
                DesktopId: null,
                DisplayLabel: "Unassigned / Protected",
                IsCurrentDesktop: false,
                Windows: SortWindows(unassigned)));
        }

        return groups;
    }

    private static IReadOnlyList<WindowInfo> SortWindows(IEnumerable<WindowInfo> windows)
        => windows
            .OrderBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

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
}
