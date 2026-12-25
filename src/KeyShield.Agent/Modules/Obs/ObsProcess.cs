using System.Diagnostics;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>Tells a closed OBS from one that KeyShield cannot reach, which the user has to know about.</summary>
internal static class ObsProcess
{
    public static bool IsRunning()
    {
        Process[] processes = Process.GetProcessesByName("obs64");
        foreach (Process process in processes)
        {
            process.Dispose();
        }

        return processes.Length > 0;
    }
}
