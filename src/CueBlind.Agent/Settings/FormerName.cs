using System.ComponentModel;
using System.IO;
using CueBlind.Agent.Modules.Obs;

namespace CueBlind.Agent.Settings;

/// <summary>
/// CueBlind was called KeyShield up to version 0.9.6. Takes over what the user set there, so that nothing has to
/// be entered again, and what KeyShield hid or muted in OBS, so that it can still be restored.
/// </summary>
public static class FormerName
{
    public const string Name = "KeyShield";

    private static readonly string[] Files =
        ["settings.json", "preferences.json", "automatic.json", "obs.json", "obs-restore.json"];

    /// <summary>
    /// Call it before anything reads the settings. Never replaces what CueBlind already has. What could not be
    /// moved stays where it is for the next start.
    /// </summary>
    /// <returns>False when something could not be moved.</returns>
    public static bool TakeOver(
        string formerFolder,
        string folder,
        IObsCredentialStore formerPassword,
        IObsCredentialStore password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(formerFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(formerPassword);
        ArgumentNullException.ThrowIfNull(password);

        bool complete = Try(() => MovePassword(formerPassword, password));
        if (!Directory.Exists(formerFolder))
        {
            return complete;
        }

        foreach (string file in Files)
        {
            complete &= Try(() => MoveFile(Path.Combine(formerFolder, file), Path.Combine(folder, file)));
        }

        complete &= Try(() =>
        {
            string logs = Path.Combine(formerFolder, "Logs");
            string newLogs = Path.Combine(folder, "Logs");
            if (Directory.Exists(logs) && !Directory.Exists(newLogs))
            {
                Directory.CreateDirectory(folder);
                Directory.Move(logs, newLogs);
            }
        });
        complete &= Try(() =>
        {
            string updates = Path.Combine(formerFolder, "Updates");
            if (Directory.Exists(updates))
            {
                foreach (string setup in Directory.GetFiles(updates, $"{Name}-Setup-*.exe"))
                {
                    File.Delete(setup);
                }

                DeleteIfEmpty(updates);
            }

            DeleteIfEmpty(formerFolder);
        });
        return complete;
    }

    private static void MovePassword(IObsCredentialStore former, IObsCredentialStore current)
    {
        if (former.ReadPassword() is not { } value)
        {
            return;
        }

        if (current.ReadPassword() is null)
        {
            current.SavePassword(value);
        }

        former.DeletePassword();
    }

    private static void MoveFile(string former, string current)
    {
        if (File.Exists(former) && !File.Exists(current))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(current)!);
            File.Move(former, current);
        }
    }

    private static void DeleteIfEmpty(string folder)
    {
        if (!Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    private static bool Try(Action step)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }
}
