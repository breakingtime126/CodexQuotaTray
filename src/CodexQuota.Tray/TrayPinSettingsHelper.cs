using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using CodexQuota.Core;

namespace CodexQuota.Tray;

/// <summary>Uses Windows' native Settings switches, not Explorer private COM or mouse simulation.
/// Runs only in the bounded, own-process child launched by the tray.</summary>
internal static class TrayPinSettingsHelper
{
    public static bool TryRun(string[] args)
    {
        if (args.Length == 0 || args[0] != TrayPinPolicy.HelperArgument) return false;
        SetErrorMode(0x8003);
        var result = TrayVisibilityStatus.InvalidRequest;
        try
        {
            if (TrayPinPolicy.TryParse(args, out var parent, out var targets)) result = Run(parent, targets);
        }
        catch (Exception) { result = TrayVisibilityStatus.SettingsUnavailable; }
        Environment.ExitCode = TrayVisibilityProtocol.ExitCode(result);
        return true;
    }
    private static TrayVisibilityStatus Run(int processId, TrayPinTarget[] targets)
    {
        if (!TrayVisibilityNative.IsSupportedWindows10()) return TrayVisibilityStatus.UnsupportedPlatform;
        if (NtQueryInformationProcess(TrayVisibilityNative.GetCurrentProcess(), 0, out var basic,
            Marshal.SizeOf<ProcessBasicInformation>(), out _) < 0 || basic.ParentProcessId.ToInt64() != processId)
            return TrayVisibilityStatus.InvalidRequest;
        using var parent = OpenProcess(0x00101000, false, checked((uint)processId));
        if (parent.IsInvalid || TrayVisibilityNative.Wait(parent, 0)) return TrayVisibilityStatus.ParentUnavailable;
        var ownPath = TrayVisibilityNative.ImagePath(TrayVisibilityNative.GetCurrentProcess());
        var parentPath = TrayVisibilityNative.ImagePath(parent.DangerousGetHandle());
        if (string.IsNullOrEmpty(ownPath) || !string.Equals(ownPath, parentPath, StringComparison.OrdinalIgnoreCase) ||
            targets.Any(t => !TrayVisibilityNative.IsOwnTrayWindow(new IntPtr(t.Window), (uint)processId)))
            return TrayVisibilityStatus.InvalidRequest;

        bool ParentAlive() => !TrayVisibilityNative.Wait(parent, 0);
        var folded = targets.Where(t => TrayPinPlacementProbe.Get(t.Guid) == TrayPinPlacement.Folded).ToArray();
        if (folded.Length == 0) return targets.All(t => TrayPinPlacementProbe.Get(t.Guid) == TrayPinPlacement.Visible)
            ? TrayVisibilityStatus.AlreadyVisible : TrayVisibilityStatus.PinNotVerified;
        // Never navigate or close a Settings window the user already has open.
        var existing = FindSettingsWindows();
        if (existing is null) return TrayVisibilityStatus.SettingsUnavailable;
        if (existing.Count != 0) return TrayVisibilityStatus.SettingsInUse;
        if (!ParentAlive()) return TrayVisibilityStatus.ParentUnavailable;

        var deadline = Stopwatch.StartNew();
        IntPtr settingsWindow = IntPtr.Zero;
        AutomationElement? root = null;
        var pageRecognized = false;
        var closeAttempted = false;
        try
        {
            using var settings = Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true });
            while (deadline.Elapsed < TimeSpan.FromSeconds(7) && ParentAlive())
            {
                var windows = FindSettingsWindows();
                if (windows is null || windows.Count > 1) return TrayVisibilityStatus.SettingsUnavailable;
                if (windows.Count == 1)
                {
                    settingsWindow = windows[0];
                    root = AutomationElement.FromHandle(settingsWindow);
                    if (root is not null)
                    {
                        var link = TaskbarLink(root);
                        if (link is not null && link.TryGetCurrentPattern(InvokePattern.Pattern, out var invocation))
                        {
                            pageRecognized = true;
                            ((InvokePattern)invocation).Invoke();
                            break;
                        }
                    }
                }
                Thread.Sleep(125);
            }
            if (root is null || !pageRecognized) return TrayVisibilityStatus.SettingsUnavailable;

            var verified = 0;
            foreach (var target in folded)
            {
                if (!ParentAlive() || !TrayVisibilityNative.IsOwnTrayWindow(new IntPtr(target.Window), (uint)processId))
                    return TrayVisibilityStatus.ParentUnavailable;
                if (TrayPinPlacementProbe.Get(target.Guid) == TrayPinPlacement.Visible) { verified++; continue; }
                if (TrayPinPlacementProbe.Get(target.Guid) != TrayPinPlacement.Folded) continue;
                AutomationElement? toggle = null;
                while (deadline.Elapsed < TimeSpan.FromSeconds(12) && ParentAlive())
                {
                    toggle = FindToggle(root, target.Guid);
                    if (toggle is not null) break;
                    Thread.Sleep(125);
                }
                if (toggle is null || !toggle.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern)) continue;
                var control = (TogglePattern)pattern;
                if (FindToggle(root, target.Guid) is null) continue;
                // Recheck immediately before changing anything. The user may already have moved it.
                if (!ParentAlive() || TrayPinPlacementProbe.Get(target.Guid) != TrayPinPlacement.Folded) continue;
                if (control.Current.ToggleState == ToggleState.Off) control.Toggle();
                else if (control.Current.ToggleState != ToggleState.On) continue;

                while (deadline.Elapsed < TimeSpan.FromSeconds(15) && ParentAlive())
                {
                    if (control.Current.ToggleState == ToggleState.On &&
                        TrayPinPlacementProbe.Get(target.Guid) == TrayPinPlacement.Visible)
                    { verified++; break; }
                    Thread.Sleep(125);
                }
            }
            closeAttempted = true;
            var closed = CloseOwnedSettings(settingsWindow, folded);
            return verified == folded.Length
                ? closed ? TrayVisibilityStatus.PinnedVerified : TrayVisibilityStatus.SettingsCloseUnconfirmed
                : TrayVisibilityStatus.PinNotVerified;
        }
        finally
        {
            // On a partial failure still close only the window we opened, if it remains on our page.
            if (!closeAttempted && pageRecognized && settingsWindow != IntPtr.Zero)
                _ = CloseOwnedSettings(settingsWindow, folded);
        }
    }

    private static bool CloseOwnedSettings(IntPtr window, TrayPinTarget[] targets)
    {
        try
        {
            if (window == IntPtr.Zero) return false;
            if (!IsWindow(window)) return FindSettingsWindows() is { Count: 0 };
            // Settings initially presents its CoreWindow, then Explorer reparents that
            // same HWND into an ApplicationFrameWindow. Follow the original window's
            // actual root, never guess from a different Settings HWND.
            var frame = GetAncestor(window, 2); // GA_ROOT
            if (frame == IntPtr.Zero) return false;
            window = frame;
            if (!IsWindowVisible(window)) return true;
            var windows = FindSettingsWindows();
            if (windows is not { Count: 1 } || windows[0] != window) return false;
            // Ask for a fresh automation root after navigation. Never close another page.
            var root = AutomationElement.FromHandle(window);
            if (TaskbarLink(root) is null && !targets.Any(t => FindToggle(root, t.Guid) is not null) &&
                Single(root, new AndCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, "pageTitle"),
                    new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "选择哪些图标显示在任务栏上"),
                        new PropertyCondition(AutomationElement.NameProperty, "Select which icons appear on the taskbar")))) is null)
                return false;
            // Native, documented WM_CLOSE against this exact FrameWindow. The UIA Close
            // pattern can return without actually closing early Windows 10 Settings.
            if (!PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero)) return false;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(2))
            {
                if (!IsWindow(window) || !IsWindowVisible(window)) return true;
                Thread.Sleep(100);
            }
            return !IsWindow(window) || !IsWindowVisible(window);
        }
        catch (Exception) { return false; }
    }

    private static AutomationElement? TaskbarLink(AutomationElement root)
    {
        var names = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemSettings_Taskbar_SelectIconsToAppearOnTaskbar_HyperlinkButton"),
            new PropertyCondition(AutomationElement.NameProperty, "选择哪些图标显示在任务栏上"),
            new PropertyCondition(AutomationElement.NameProperty, "Select which icons appear on the taskbar"));
        return Single(root, new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink), names));
    }

    private static AutomationElement? FindToggle(AutomationElement root, Guid guid) =>
        TrayPinPolicy.IsKnown(guid) ? Single(root, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.AutomationIdProperty, TrayPinPolicy.ToggleId(guid)))) : null;

    private static AutomationElement? Single(AutomationElement root, Condition condition)
    {
        var found = root.FindAll(TreeScope.Descendants, condition);
        return found.Count == 1 ? found[0] : null;
    }

    private static List<IntPtr>? FindSettingsWindows()
    {
        try
        {
            var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ImmersiveControlPanel", "SystemSettings.exe");
            var pids = new HashSet<uint>();
            foreach (var process in Process.GetProcessesByName("SystemSettings"))
            {
                using (process)
                {
                    if (!string.Equals(process.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase)) return null;
                    pids.Add(checked((uint)process.Id));
                }
            }
            var windows = new List<IntPtr>();
            if (pids.Count == 0) return windows;
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var owner);
                if (pids.Contains(owner)) { if (IsWindowVisible(hwnd) || IsIconic(hwnd)) windows.Add(hwnd); return true; }
                var name = new StringBuilder(80);
                GetClassName(hwnd, name, name.Capacity);
                if (name.ToString() != "ApplicationFrameWindow") return true;
                var found = false;
                EnumChildWindows(hwnd, (child, _) =>
                {
                    GetWindowThreadProcessId(child, out var pid);
                    if (!pids.Contains(pid)) return true;
                    found = true; return false;
                }, IntPtr.Zero);
                if (found) windows.Add(hwnd);
                return true;
            }, IntPtr.Zero);
            return windows.Select(w => GetAncestor(w, 2)).Where(w => w != IntPtr.Zero).Distinct().ToList();
        }
        catch (Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation { public IntPtr Reserved1, Peb, Reserved2, Reserved3, ProcessId, ParentProcessId; }
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr argument);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, out ProcessBasicInformation information, int length, out int returnedLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeKernelHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint id);
    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr argument);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr argument);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
}
