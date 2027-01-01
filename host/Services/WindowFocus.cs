using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BayControl.Host.Models;

namespace BayControl.Host.Services;

/// <summary>
/// Finds the sim window and forces it foreground before injecting keys.
/// Needed when the Bay Control browser on the same PC steals focus on click.
/// </summary>
public static class WindowFocus
{
    // Listing every process and window is slow, and trackpad drags ask many times a second.
    private const long LookupCacheMs = 1000;
    private static readonly object LookupGate = new();
    private static SimWindow? _lastFound;
    private static string? _lastKey;
    private static long _lastLookupMs;

    /// <summary>
    /// Finds the sim to control. Each kind of match is tried for every profile before the next kind,
    /// so an open Remote Desktop window or a similarly named tab never beats a sim running on this PC.
    /// </summary>
    public static SimWindow? FindSim(IEnumerable<SimProfile> profiles)
    {
        var ordered = profiles.ToList();
        var key = string.Join('|', ordered.Select(p => p.Id));
        lock (LookupGate)
        {
            if (key == _lastKey &&
                Environment.TickCount64 - _lastLookupMs <= LookupCacheMs &&
                (_lastFound is null || IsWindow(_lastFound.Hwnd)))
            {
                return _lastFound;
            }

            _lastFound = Search(ordered);
            _lastKey = key;
            _lastLookupMs = Environment.TickCount64;
            return _lastFound;
        }
    }

    private static SimWindow? Search(IReadOnlyList<SimProfile> profiles)
    {
        Func<SimProfile, (bool Found, IntPtr Hwnd, string Detail)>[] kinds =
        [
            p => (TryMatchProcesses(p.ProcessNames, [], p.DisplayName, "process", out var h, out var d), h, d),
            p => (TryMatchProcesses([], p.WindowTitleContains, p.DisplayName, "title", out var h, out var d), h, d),
            p => (TryEnumTitles(p.WindowTitleContains, p.DisplayName, "enum", out var h, out var d), h, d),
            p => (TryMatchProcesses(p.ForwardProcessNames, p.ForwardWindowTitleContains, p.DisplayName, "RDP forward",
                out var h, out var d), h, d),
            p => (TryEnumTitles(p.ForwardWindowTitleContains, p.DisplayName, "RDP enum", out var h, out var d), h, d)
        ];

        foreach (var kind in kinds)
        {
            foreach (var profile in profiles)
            {
                var (found, hwnd, detail) = kind(profile);
                if (found)
                {
                    return new SimWindow(profile, hwnd, detail);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Brings the window to the front and confirms it got there. Windows can refuse, and keys sent
    /// after a refusal would land in whatever is in front, such as the browser that was clicked.
    /// </summary>
    public static bool BringToFront(IntPtr hwnd)
    {
        if (IsInFront(hwnd))
        {
            return true;
        }

        ForceForeground(hwnd);
        for (var i = 0; i < 25; i++)
        {
            Thread.Sleep(20);
            if (IsInFront(hwnd))
            {
                Thread.Sleep(20); // let the focus change settle before keys are sent
                return true;
            }
        }

        return false;
    }

    private static bool IsInFront(IntPtr hwnd)
    {
        var foreground = GetForegroundWindow();
        if (foreground == hwnd)
        {
            return true;
        }

        // The sim may put its own dialog or splash window in front of its main window.
        _ = GetWindowThreadProcessId(foreground, out var foregroundPid);
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        return pid != 0 && pid == foregroundPid;
    }

    private static bool TryMatchProcesses(
        IReadOnlyList<string> processNames,
        IReadOnlyList<string> titleContains,
        string displayName,
        string via,
        out IntPtr hwnd,
        out string detail)
    {
        hwnd = IntPtr.Zero;
        detail = "";

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.MainWindowHandle == IntPtr.Zero)
                {
                    continue;
                }

                var name = process.ProcessName;
                var title = process.MainWindowTitle;

                var processHit = processNames.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
                var titleHit = !string.IsNullOrWhiteSpace(title) &&
                               titleContains.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));

                if (processHit || titleHit)
                {
                    hwnd = process.MainWindowHandle;
                    detail = $"{displayName} via {via} ({name} / '{title}')";
                    return true;
                }
            }
            catch
            {
                // process exited
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    private static bool TryEnumTitles(
        IReadOnlyList<string> titleContains,
        string displayName,
        string via,
        out IntPtr hwnd,
        out string detail)
    {
        hwnd = IntPtr.Zero;
        detail = "";
        if (titleContains.Count == 0)
        {
            return false;
        }

        IntPtr found = IntPtr.Zero;
        string foundDetail = "";
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h))
            {
                return true;
            }

            var sb = new StringBuilder(512);
            _ = GetWindowText(h, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            if (titleContains.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                found = h;
                foundDetail = $"{displayName} via {via} '{title}'";
                return false;
            }

            return true;
        }, IntPtr.Zero);

        if (found == IntPtr.Zero)
        {
            return false;
        }

        hwnd = found;
        detail = foundDetail;
        return true;
    }

    private static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var foreground = GetForegroundWindow();
        if (foreground == hwnd)
        {
            return;
        }

        var targetThread = GetWindowThreadProcessId(hwnd, out _);
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();

        try
        {
            if (foregroundThread != currentThread)
            {
                _ = AttachThreadInput(currentThread, foregroundThread, true);
            }

            if (targetThread != currentThread)
            {
                _ = AttachThreadInput(currentThread, targetThread, true);
            }

            // SW_RESTORE would also shrink a maximized sim, so only use it on a minimized one.
            if (IsIconic(hwnd))
            {
                _ = ShowWindow(hwnd, 9); // SW_RESTORE
            }

            _ = SetForegroundWindow(hwnd);
            _ = BringWindowToTop(hwnd);
        }
        finally
        {
            if (targetThread != currentThread)
            {
                _ = AttachThreadInput(currentThread, targetThread, false);
            }

            if (foregroundThread != currentThread)
            {
                _ = AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
}

public sealed record SimWindow(SimProfile Profile, IntPtr Hwnd, string Detail);
