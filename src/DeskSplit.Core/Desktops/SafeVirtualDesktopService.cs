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
