using System.Collections.Concurrent;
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
    public static bool TryFocusSim(ProfileService profiles, out IntPtr hwnd, out string detail)
    {
        hwnd = IntPtr.Zero;
        detail = "sim window not found";

        foreach (var profile in profiles.InPriorityOrder())
        {
            if (TryFindRunning(profile, out hwnd, out detail))
            {
                EnsureForeground(hwnd);
                return true;
            }
        }

        return false;
    }

    public static bool TryFocusProfile(SimProfile profile, out IntPtr hwnd, out string detail)
    {
        if (!TryFindRunning(profile, out hwnd, out detail))
        {
            return false;
        }

        EnsureForeground(hwnd);
        return true;
    }

    private static void EnsureForeground(IntPtr hwnd)
    {
        if (GetForegroundWindow() == hwnd)
        {
            return;
        }

        ForceForeground(hwnd);
        Thread.Sleep(40); // let the focus change settle before keys are sent
    }

    // Listing every process and window is slow, and trackpad drags ask many times a second.
    private const long LookupCacheMs = 1000;
    private static readonly ConcurrentDictionary<string, Lookup> LookupCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Lookup(long AtMs, IntPtr Hwnd, string Detail);

    public static bool TryFindRunning(SimProfile profile, out IntPtr hwnd, out string detail)
    {
        if (!LookupCache.TryGetValue(profile.Id, out var hit) ||
            Environment.TickCount64 - hit.AtMs > LookupCacheMs ||
            (hit.Hwnd != IntPtr.Zero && !IsWindow(hit.Hwnd)))
        {
            var found = FindRunning(profile, out var h, out var d);
            hit = new Lookup(Environment.TickCount64, found ? h : IntPtr.Zero, d);
            LookupCache[profile.Id] = hit;
        }

        hwnd = hit.Hwnd;
        detail = hit.Detail;
        return hwnd != IntPtr.Zero;
    }

    private static bool FindRunning(SimProfile profile, out IntPtr hwnd, out string detail)
    {
        hwnd = IntPtr.Zero;
        detail = $"no window for {profile.Id}";

        // 1) Native sim process on this PC. Checked before titles so a browser tab or folder
        //    that merely mentions the sim cannot take the keys while the sim is running.
        if (TryMatchProcesses(profile.ProcessNames, [], profile.DisplayName, "native",
                out hwnd, out detail))
        {
            return true;
        }

        if (TryMatchProcesses([], profile.WindowTitleContains, profile.DisplayName, "native",
                out hwnd, out detail))
        {
            return true;
        }

        // 2) Remote Desktop client forwarding (GSPro/Pureplay inside an RDP session)
        if (TryMatchProcesses(profile.ForwardProcessNames, profile.ForwardWindowTitleContains, profile.DisplayName,
                "RDP forward", out hwnd, out detail))
        {
            return true;
        }

        // 3) Enumerate top-level windows (title match)
        if (TryEnumTitles(profile.WindowTitleContains, profile.DisplayName, "enum", out hwnd, out detail))
        {
            return true;
        }

        if (TryEnumTitles(profile.ForwardWindowTitleContains, profile.DisplayName, "RDP enum", out hwnd, out detail))
        {
            return true;
        }

        return false;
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
