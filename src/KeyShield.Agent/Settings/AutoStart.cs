using System.IO;
using System.Security;
using Microsoft.Win32;

namespace KeyShield.Agent.Settings;

/// <summary>
/// Starts KeyShield when the current user signs in to Windows. Off until the user turns it on; turning it
/// off removes the entry. Windows holds the setting, so there is no second copy that could differ.
/// </summary>
public sealed class AutoStart
{
    /// <summary>Starts without opening the window.</summary>
    public const string BackgroundArgument = "--background";

    private const string DefaultKeyPath = @"Software\Microsoft\Windows\CurrentVersion";
    private const string ValueName = "KeyShield";

    private readonly string _command;
    private readonly string _runPath;
    private readonly string _approvedPath;

    public AutoStart(string executablePath, string keyPath = DefaultKeyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);
        _command = $"\"{executablePath}\" {BackgroundArgument}";
        _runPath = keyPath + @"\Run";
        _approvedPath = keyPath + @"\Explorer\StartupApproved\Run";
    }

    /// <summary>True when Windows starts this copy of KeyShield.</summary>
    public bool IsEnabled => IsRegistered && !IsBlockedByWindows;

    /// <summary>True when the user turned the entry off in Task Manager. KeyShield never changes that.</summary>
    public bool IsBlockedByWindows =>
        Read(_approvedPath) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;

    private bool IsRegistered => string.Equals(Read(_runPath) as string, _command, StringComparison.OrdinalIgnoreCase);

    public bool TrySet(bool enabled)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(_runPath);
            if (enabled)
            {
                key.SetValue(ValueName, _command);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return IsRegistered == enabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static object? Read(string path)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(path);
            return key?.GetValue(ValueName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }
}
