using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace KeyShield.Agent.Runtime;

public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexPrefix = "Local\\KeyShield.Agent.";
    private static readonly object ProcessRegistryLock = new();
    private static readonly HashSet<string> ProcessOwnedNames = new(StringComparer.Ordinal);

    private readonly string _name;
    private Mutex? _mutex;
    private bool _owned;
    private int _owningThreadId;
    private bool _disposed;

    public SingleInstanceGuard(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Mutex name is required.", nameof(name));
        }

        _name = name;
    }

    public string Name => _name;

    public bool Acquired => _owned;

    public bool RecoveredAbandonedMutex { get; private set; }

    public static SingleInstanceGuard CreateForCurrentUser()
    {
        string userScope = GetCurrentUserScope();
        return new SingleInstanceGuard($"{MutexPrefix}{userScope}");
    }

    public bool TryAcquire()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mutex is not null)
        {
            throw new InvalidOperationException("Single-instance acquisition was already attempted.");
        }

        lock (ProcessRegistryLock)
        {
            if (!ProcessOwnedNames.Add(_name))
            {
                return false;
            }
        }

        var mutex = new Mutex(initiallyOwned: false, name: _name);
        try
        {
            bool acquired;
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // The previous owner exited without releasing the mutex. The OS grants us ownership.
                acquired = true;
                RecoveredAbandonedMutex = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                RemoveFromProcessRegistry();
                return false;
            }

            _mutex = mutex;
            _owned = true;
            _owningThreadId = Environment.CurrentManagedThreadId;
            return true;
        }
        catch
        {
            mutex.Dispose();
            RemoveFromProcessRegistry();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Mutex? mutex = _mutex;
        _mutex = null;
        if (mutex is null)
        {
            return;
        }

        try
        {
            if (_owned)
            {
                if (Environment.CurrentManagedThreadId != _owningThreadId)
                {
                    Debug.WriteLine("KeyShield single-instance mutex release skipped: not the owning thread.");
                }
                else
                {
                    try
                    {
                        mutex.ReleaseMutex();
                    }
                    catch (ApplicationException ex)
                    {
                        Debug.WriteLine($"KeyShield mutex release failed: {ex.GetType().Name}");
                    }
                }
            }
        }
        finally
        {
            _owned = false;
            mutex.Dispose();
            RemoveFromProcessRegistry();
        }
    }

    private void RemoveFromProcessRegistry()
    {
        lock (ProcessRegistryLock)
        {
            ProcessOwnedNames.Remove(_name);
        }
    }

    private static string GetCurrentUserScope()
    {
        string? sid = null;
        try
        {
            sid = WindowsIdentity.GetCurrent().User?.Value;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Debug.WriteLine($"KeyShield user SID lookup failed: {ex.GetType().Name}");
        }

        if (!string.IsNullOrEmpty(sid))
        {
            return sid;
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName));
        return "user-" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }
}
