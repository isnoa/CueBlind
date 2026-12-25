using System.IO;
using CueBlind.Agent.Modules.Obs;
using CueBlind.Agent.Settings;
using static CueBlind.Obs.Tests.Program;

namespace CueBlind.Obs.Tests;

/// <summary>The first start after KeyShield, in folders and credentials of their own.</summary>
internal static class FormerNameTests
{
    private static readonly string[] Files =
        ["settings.json", "preferences.json", "automatic.json", "obs.json", "obs-restore.json"];

    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(FormerName_EverythingIsTakenOver), FormerName_EverythingIsTakenOver);
        yield return (nameof(FormerName_NothingOfCueBlindIsReplaced), FormerName_NothingOfCueBlindIsReplaced);
        yield return (nameof(FormerName_WhatIsInUseStaysForTheNextStart), FormerName_WhatIsInUseStaysForTheNextStart);
        yield return (nameof(FormerName_NewUserHasNothingToTakeOver), FormerName_NewUserHasNothingToTakeOver);
        yield return (nameof(FormerName_PasswordMovesInWindows), FormerName_PasswordMovesInWindows);
    }

    private static Task FormerName_EverythingIsTakenOver() => InFolders((former, current) =>
    {
        foreach (string file in Files)
        {
            Write(former, file, "old " + file);
        }

        Write(former, @"Logs\agent.log", "log");
        Write(former, @"Updates\KeyShield-Setup-0.9.6.exe", "setup");
        var oldPassword = new FakeCredentials { Password = "secret" };
        var password = new FakeCredentials { Password = null };

        AssertTrue(FormerName.TakeOver(former, current, oldPassword, password), "complete");
        foreach (string file in Files)
        {
            AssertEqual("old " + file, File.ReadAllText(Path.Combine(current, file)), file);
        }

        AssertEqual("log", File.ReadAllText(Path.Combine(current, "Logs", "agent.log")), "log");
        AssertEqual("secret", password.Password, "password");
        AssertTrue(oldPassword.Password is null, "the password is not left behind");
        AssertTrue(!Directory.Exists(former), "the old folder is gone");
        AssertTrue(FormerName.TakeOver(former, current, oldPassword, password), "the next start");
        AssertEqual("secret", password.Password, "password after the next start");
    });

    private static Task FormerName_NothingOfCueBlindIsReplaced() => InFolders((former, current) =>
    {
        Write(former, "obs.json", "old");
        Write(former, @"own\notes.txt", "not ours");
        Write(current, "obs.json", "new");
        var oldPassword = new FakeCredentials { Password = "old" };
        var password = new FakeCredentials { Password = "new" };

        AssertTrue(FormerName.TakeOver(former, current, oldPassword, password), "complete");
        AssertEqual("new", File.ReadAllText(Path.Combine(current, "obs.json")), "settings");
        AssertEqual("new", password.Password, "password");
        AssertTrue(File.Exists(Path.Combine(former, "own", "notes.txt")), "unknown files stay");
    });

    private static Task FormerName_WhatIsInUseStaysForTheNextStart() => InFolders((former, current) =>
    {
        Write(former, "settings.json", "settings");
        Write(former, "obs.json", "obs");
        var none = new FakeCredentials { Password = null };
        using (new FileStream(Path.Combine(former, "obs.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            AssertTrue(!FormerName.TakeOver(former, current, none, none), "not complete");
            AssertTrue(File.Exists(Path.Combine(current, "settings.json")), "the others are moved");
        }

        AssertTrue(FormerName.TakeOver(former, current, none, none), "complete at the next start");
        AssertEqual("obs", File.ReadAllText(Path.Combine(current, "obs.json")), "obs.json");
    });

    private static Task FormerName_NewUserHasNothingToTakeOver() => InFolders((former, current) =>
    {
        var none = new FakeCredentials { Password = null };
        AssertTrue(FormerName.TakeOver(former, current, none, none), "complete");
        AssertTrue(!Directory.Exists(former) && !Directory.Exists(current), "no folder is made");
    });

    private static Task FormerName_PasswordMovesInWindows() => InFolders((former, current) =>
    {
        // Entries of their own, never those of the product.
        string name = "CueBlind.Tests/" + Guid.NewGuid().ToString("N");
        var oldPassword = new WindowsObsCredentialStore(name + "/old");
        var password = new WindowsObsCredentialStore(name + "/new");
        try
        {
            oldPassword.SavePassword("비밀 \"test\"");
            AssertTrue(FormerName.TakeOver(former, current, oldPassword, password), "complete");
            AssertEqual("비밀 \"test\"", password.ReadPassword(), "moved");
            AssertTrue(oldPassword.ReadPassword() is null, "not left behind");
        }
        finally
        {
            oldPassword.DeletePassword();
            password.DeletePassword();
        }
    });

    private static Task InFolders(Action<string, string> test)
    {
        string root = Path.Combine(Path.GetTempPath(), "CueBlind-Obs-Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            test(Path.Combine(root, "former"), Path.Combine(root, "current"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static void Write(string folder, string file, string content)
    {
        string path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
