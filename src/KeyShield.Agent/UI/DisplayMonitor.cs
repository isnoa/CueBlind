using System.Runtime.InteropServices;
using System.Windows;

namespace KeyShield.Agent.UI;

/// <param name="Device">The name Windows gives the monitor, for example \\.\DISPLAY1.</param>
/// <param name="WorkArea">In pixels, without the task bar.</param>
public sealed record DisplayMonitor(string Device, bool IsPrimary, Rect WorkArea)
{
    /// <summary>All of the monitor, in pixels.</summary>
    public Rect Bounds { get; init; }

    private const uint DefaultToPrimary = 1;
    private const uint PrimaryFlag = 1;

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr context, IntPtr area, IntPtr data);

    /// <summary>The connected monitors; the primary one first.</summary>
    public static IReadOnlyList<DisplayMonitor> GetAll()
    {
        var monitors = new List<DisplayMonitor>();
        EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (handle, _, _, _) =>
            {
                if (Read(handle) is { } monitor)
                {
                    monitors.Add(monitor);
                }

                return true;
            },
            IntPtr.Zero);
        return [.. monitors.OrderByDescending(monitor => monitor.IsPrimary).ThenBy(monitor => monitor.Device, StringComparer.Ordinal)];
    }

    /// <summary>The monitor with this name, or the primary one when it is not connected.</summary>
    public static DisplayMonitor? Find(string device)
    {
        IReadOnlyList<DisplayMonitor> monitors = GetAll();
        return monitors.FirstOrDefault(monitor => monitor.Device == device) ?? monitors.FirstOrDefault();
    }

    /// <summary>The monitor with the window the user works in.</summary>
    public static DisplayMonitor? GetInUse() => Read(MonitorFromWindow(GetForegroundWindow(), DefaultToPrimary));

    private static DisplayMonitor? Read(IntPtr handle)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(handle, ref info)
            ? new DisplayMonitor(
                info.Device,
                (info.Flags & PrimaryFlag) != 0,
                new Rect(
                    new Point(info.Work.Left, info.Work.Top),
                    new Point(info.Work.Right, info.Work.Bottom)))
            {
                Bounds = new Rect(
                    new Point(info.Monitor.Left, info.Monitor.Top),
                    new Point(info.Monitor.Right, info.Monitor.Bottom)),
            }
            : null;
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
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Monitor;
        public PixelRect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr context, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
