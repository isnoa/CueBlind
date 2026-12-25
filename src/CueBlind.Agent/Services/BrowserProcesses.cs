using System.Runtime.InteropServices;

namespace CueBlind.Agent.Services;

/// <summary>One running program. The name has no path.</summary>
public readonly record struct RunningProcess(uint Id, uint ParentId, string Name);

/// <summary>
/// Tells which browser has started a NativeHost. Only a browser with the extension does that, and it ends the host when
/// it closes or the extension is removed.
/// </summary>
public static class BrowserProcesses
{
    private const uint SnapshotProcesses = 2;
    private const string NativeHost = "CueBlind.NativeHost.exe";

    /// <summary>The browser that started this host, or null when it was started by something else.</summary>
    public static RunningProcess? FindBrowser(IReadOnlyCollection<RunningProcess> processes, uint hostId)
    {
        RunningProcess? parent = GetParent(hostId);
        // Older Chromium starts the host through a command prompt.
        return parent is { } shell && shell.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
            ? GetParent(shell.Id)
            : parent;

        RunningProcess? GetParent(uint id)
        {
            foreach (RunningProcess process in processes)
            {
                if (process.Id == id)
                {
                    foreach (RunningProcess candidate in processes)
                    {
                        if (candidate.Id == process.ParentId)
                        {
                            return candidate;
                        }
                    }
                }
            }

            return null;
        }
    }

    /// <summary>The browsers that have a NativeHost now.</summary>
    public static IReadOnlyList<RunningProcess> FindConnected(IReadOnlyCollection<RunningProcess> processes) =>
    [
        .. processes
            .Where(process => process.Name.Equals(NativeHost, StringComparison.OrdinalIgnoreCase))
            .Select(host => FindBrowser(processes, host.Id))
            .OfType<RunningProcess>()
            .Distinct(),
    ];

    /// <summary>All programs that run now, or nothing when Windows does not tell.</summary>
    public static IReadOnlyCollection<RunningProcess> GetAll()
    {
        var processes = new List<RunningProcess>();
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
                processes.Add(new RunningProcess(entry.ProcessId, entry.ParentProcessId, entry.ExeFile));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return processes;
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
}
