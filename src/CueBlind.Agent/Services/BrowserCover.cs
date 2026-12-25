using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using CueBlind.Agent.UI;

namespace CueBlind.Agent.Services;

/// <param name="Bounds">In pixels, without the invisible border.</param>
/// <param name="IsFramed">Whether it has a title bar. Games in full screen have none.</param>
/// <param name="IsOpaque">Whether nothing behind it can be seen, as far as Windows tells.</param>
public sealed record DesktopWindow(Rect Bounds, bool IsBrowser, bool IsMaximized, bool IsFramed, bool IsOpaque);

/// <summary>
/// Tells whether full-screen programs hide the browser completely. Chrome itself does not notice a window without a
/// frame (WS_POPUP), as games in full screen use it, and still calls the page visible. In doubt the answer is no,
/// because protection ends when it is yes.
/// </summary>
public static class BrowserCover
{
    private const int StyleIndex = -16;
    private const int ExtendedStyleIndex = -20;
    private const int Caption = 0x00C00000;
    private const int Transparent = 0x20;
    private const int ToolWindow = 0x80;
    private const int Layered = 0x80000;
    private const int NoRedirectionBitmap = 0x200000;
    private const int NoActivate = 0x8000000;
    private const int ExtendedFrameBounds = 9;
    private const int Cloaked = 14;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint SnapshotProcesses = 2;
    private const int ProcessCheckInterval = 500;
    private const string NativeHost = "CueBlind.NativeHost.exe";
    private static readonly IntPtr PerMonitorAware = new(-4);
    private static readonly Lock Sync = new();
    private static long _processesReadAt = long.MinValue;
    private static IReadOnlyCollection<(uint Id, uint ParentId, string Name)> _processes = [];

    private delegate bool WindowCallback(IntPtr window, IntPtr data);

    public static bool IsBrowserCovered()
    {
        // Otherwise Windows scales the sizes on monitors with different zoom levels.
        IntPtr previous = SetThreadDpiAwarenessContext(PerMonitorAware);
        try
        {
            return IsBrowserCovered(GetWindows(), [.. DisplayMonitor.GetAll().Select(monitor => monitor.Bounds)]);
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                SetThreadDpiAwarenessContext(previous);
            }
        }
    }

    /// <param name="windows">The visible windows, front first.</param>
    public static bool IsBrowserCovered(IReadOnlyList<DesktopWindow> windows, IReadOnlyList<Rect> monitors)
    {
        bool found = false;
        for (int index = 0; index < windows.Count; index++)
        {
            DesktopWindow browser = windows[index];
            if (!browser.IsBrowser)
            {
                continue;
            }

            var parts = monitors
                .Select(monitor => (Monitor: monitor, Part: Rect.Intersect(monitor, browser.Bounds)))
                .Where(item => item.Part is { IsEmpty: false, Width: >= 1, Height: >= 1 })
                .OrderByDescending(item => item.Part.Width * item.Part.Height)
                // The border of a maximized window reaches into the next monitor, where it is not shown.
                .Take(browser.IsMaximized ? 1 : monitors.Count);
            foreach ((Rect monitor, Rect part) in parts)
            {
                found = true;
                // A window without a frame could be a menu or a notice, so it has to fill the monitor.
                if (!windows.Take(index).Any(window =>
                    window.IsOpaque && window.Bounds.Contains(window.IsFramed ? part : monitor)))
                {
                    return false;
                }
            }
        }

        // Without a window the browser is minimized or closed, and the extension reports that itself.
        return found;
    }

    private static List<DesktopWindow> GetWindows()
    {
        var windows = new List<DesktopWindow>();
        EnumWindows(
            (handle, _) =>
            {
                if (IsWindowVisible(handle)
                    && !IsIconic(handle)
                    && DwmGetWindowAttribute(handle, Cloaked, out int cloaked, sizeof(int)) == 0
                    && cloaked == 0
                    && DwmGetWindowAttribute(handle, ExtendedFrameBounds, out PixelRect bounds, Marshal.SizeOf<PixelRect>()) == 0
                    && bounds.Right > bounds.Left
                    && bounds.Bottom > bounds.Top)
                {
                    int extended = GetWindowLong(handle, ExtendedStyleIndex);
                    bool isFramed = (GetWindowLong(handle, StyleIndex) & Caption) == Caption;
                    int seeThrough = Transparent | ToolWindow | Layered | NoActivate | (isFramed ? 0 : NoRedirectionBitmap);
                    windows.Add(new DesktopWindow(
                        new Rect(new Point(bounds.Left, bounds.Top), new Point(bounds.Right, bounds.Bottom)),
                        // Clicks go through a notice, such as the one about leaving full screen. It shows no page.
                        (extended & Transparent) == 0 && IsBrowser(handle),
                        IsZoomed(handle),
                        isFramed,
                        (extended & seeThrough) == 0 && GetWindowRgnBox(handle, out PixelRect _) == 0));
                }

                return true;
            },
            IntPtr.Zero);
        return windows;
    }

    private static bool IsBrowser(IntPtr window)
    {
        var text = new StringBuilder(1024);
        if (GetClassName(window, text, text.Capacity) == 0)
        {
            return false;
        }

        string windowClass = text.ToString();
        bool isChromium = windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal);
        if (!isChromium && windowClass != "MozillaWindowClass")
        {
            return false;
        }

        if (isChromium && IsChrome(window, text))
        {
            return true;
        }

        // Someone who uses CueBlind only in Chrome may have another browser open next to a game all the time, so only
        // one with the extension counts. It has started a NativeHost.
        _ = GetWindowThreadProcessId(window, out uint processId);
        lock (Sync)
        {
            long now = Environment.TickCount64;
            if (_processesReadAt == long.MinValue || now - _processesReadAt >= ProcessCheckInterval)
            {
                _processes = GetProcesses();
                _processesReadAt = now;
            }

            return HasStartedNativeHost(_processes, processId);
        }
    }

    public static bool HasStartedNativeHost(
        IReadOnlyCollection<(uint Id, uint ParentId, string Name)> processes,
        uint browserId)
    {
        // Nothing is known, so the window may show a login page.
        return processes.Count == 0 || processes.Any(host =>
            host.Name.Equals(NativeHost, StringComparison.OrdinalIgnoreCase)
            && (host.ParentId == browserId
                // Older Chromium starts the host through a command prompt.
                || processes.Any(shell => shell.Id == host.ParentId
                    && shell.ParentId == browserId
                    && shell.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))));
    }

    private static List<(uint Id, uint ParentId, string Name)> GetProcesses()
    {
        var processes = new List<(uint, uint, string)>();
        IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == new IntPtr(-1))
        {
            return processes;
        }

        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool found = Process32First(snapshot, ref entry); found; found = Process32Next(snapshot, ref entry))
            {
                processes.Add((entry.ProcessId, entry.ParentProcessId, entry.ExeFile));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return processes;
    }

    private static bool IsChrome(IntPtr window, StringBuilder text)
    {
        // Many other programs are built with the same window class.
        _ = GetWindowThreadProcessId(window, out uint processId);
        IntPtr process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero)
        {
            return true; // Not known, so it counts as a Chrome window that may be visible.
        }

        try
        {
            int length = text.Capacity;
            return !QueryFullProcessImageName(process, 0, text, ref length)
                || Path.GetFileName(text.ToString()).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgnBox(IntPtr window, out PixelRect box);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out PixelRect value, int size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int length);
}
