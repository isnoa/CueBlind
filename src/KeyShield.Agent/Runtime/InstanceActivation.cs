using System.Runtime.InteropServices;

namespace KeyShield.Agent.Runtime;

/// <summary>Lets a second start of KeyShield open the window of the one that is already running.</summary>
public sealed class InstanceActivation : IDisposable
{
    private const int AnyProcess = -1;

    private readonly EventWaitHandle _requested;
    private readonly RegisteredWaitHandle _registration;

    /// <param name="onRequested">Called on any thread.</param>
    public InstanceActivation(string instanceName, Action onRequested)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        ArgumentNullException.ThrowIfNull(onRequested);
        _requested = new EventWaitHandle(false, EventResetMode.AutoReset, GetName(instanceName));
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _requested,
            (_, _) => onRequested(),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>Returns false when no running KeyShield listens.</summary>
    public static bool TryRequest(string instanceName)
    {
        if (!EventWaitHandle.TryOpenExisting(GetName(instanceName), out EventWaitHandle? requested))
        {
            return false;
        }

        using (requested)
        {
            // The user started this process, so only it may hand over the foreground.
            AllowSetForegroundWindow(AnyProcess);
            return requested.Set();
        }
    }

    public void Dispose()
    {
        _registration.Unregister(null);
        _requested.Dispose();
    }

    private static string GetName(string instanceName) => instanceName + ".Open";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
