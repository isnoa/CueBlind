using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace CueBlind.Agent.Services;

/// <param name="Id">Also used by installer\browser-guide.html.</param>
/// <param name="Name">What the user calls it.</param>
public sealed record SupportedBrowser(string Id, string Name, string Program);

/// <summary>What the guide shows first.</summary>
public enum GuidePart
{
    Connect,
    Update,

    /// <summary>Connecting again and other ways.</summary>
    More,
}

/// <summary>
/// Finds the browsers of this computer that can use the extension, and opens the guide for connecting one. Only the
/// names of installed programs are read, and nothing is stored or sent.
/// </summary>
public static class InstalledBrowsers
{
    /// <summary>Starts CueBlind only to open the guide, from the start menu and after the installation.</summary>
    public const string GuideArgument = "--browser-guide";

    private const string GuideFile = "browser-guide.html";
    private const string Clients = @"Software\Clients\StartMenuInternet";
    private const string UserChoice = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice";

    /// <summary>In the order in which the first one found is suggested when the default browser is none of them.</summary>
    public static IReadOnlyList<SupportedBrowser> All { get; } =
    [
        new("chrome", "Chrome", "chrome.exe"),
        new("edge", "Edge", "msedge.exe"),
        new("whale", "네이버 웨일", "whale.exe"),
        new("firefox", "Firefox", "firefox.exe"),
        new("brave", "Brave", "brave.exe"),
        new("vivaldi", "Vivaldi", "vivaldi.exe"),
        new("opera", "Opera", "opera.exe"),
    ];

    /// <summary>The browsers and their programs, the suggested one first.</summary>
    public static IReadOnlyList<(SupportedBrowser Browser, string Path)> Find()
    {
        var commands = new List<string?>();
        string? standard = null;
        try
        {
            foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using RegistryKey? clients = root.OpenSubKey(Clients);
                foreach (string name in clients?.GetSubKeyNames() ?? [])
                {
                    commands.Add(ReadCommand(clients!, name));
                }
            }

            using RegistryKey? choice = Registry.CurrentUser.OpenSubKey(UserChoice);
            if (choice?.GetValue("ProgId") is string { Length: > 0 } program)
            {
                standard = ReadCommand(Registry.ClassesRoot, program);
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // The user chooses in the guide.
        }

        return Find(commands, standard, File.Exists);
    }

    /// <param name="commands">How Windows starts each registered browser.</param>
    /// <param name="standard">How it starts the default browser, if known.</param>
    public static IReadOnlyList<(SupportedBrowser Browser, string Path)> Find(
        IEnumerable<string?> commands,
        string? standard,
        Func<string, bool> exists)
    {
        string? first = GetProgram(standard);
        string[] paths = [.. commands.Append(standard).Select(GetProgram).OfType<string>().Where(exists)];
        return
        [
            .. All
                .Select(browser => (Browser: browser, Path: paths.FirstOrDefault(path => IsProgram(path, browser))))
                .Where(found => found.Path is not null)
                .Select(found => (found.Browser, found.Path!))
                .OrderByDescending(found => first is not null && IsProgram(first, found.Browser)),
        ];
    }

    /// <summary>The guide with one browser chosen. The user can choose another one in it.</summary>
    public static string GetGuideAddress(
        string guide,
        IReadOnlyList<(SupportedBrowser Browser, string Path)> found,
        string? browser,
        GuidePart part = GuidePart.Connect)
    {
        string[] parts =
        [
            .. browser is null ? Array.Empty<string>() : [$"browser={browser}"],
            .. found.Count == 0 ? Array.Empty<string>() : [$"installed={string.Join(',', found.Select(item => item.Browser.Id))}"],
            .. part == GuidePart.Connect ? Array.Empty<string>() : [$"part={part.ToString().ToLowerInvariant()}"],
        ];
        return new Uri(guide).AbsoluteUri + (parts.Length == 0 ? "" : "#" + string.Join('&', parts));
    }

    /// <summary>Opens the guide in the browser that is connected with it. Returns false when that is not possible.</summary>
    /// <param name="browser">Null for the suggested one.</param>
    public static bool OpenGuide(string? browser = null, GuidePart part = GuidePart.Connect)
    {
        string guide = Path.Combine(AppContext.BaseDirectory, GuideFile);
        if (!File.Exists(guide))
        {
            return false;
        }

        IReadOnlyList<(SupportedBrowser Browser, string Path)> found = Find();
        if (found.Count > 0)
        {
            (SupportedBrowser Browser, string Path) target =
                found.FirstOrDefault(item => item.Browser.Id == browser, found[0]);
            var start = new ProcessStartInfo(target.Path) { UseShellExecute = false };
            start.ArgumentList.Add(GetGuideAddress(guide, found, browser ?? target.Browser.Id, part));
            if (TryStart(start))
            {
                return true;
            }
        }

        // Windows drops the part behind the "#", so the user chooses in the guide.
        return TryStart(new ProcessStartInfo(guide) { UseShellExecute = true });
    }

    private static bool TryStart(ProcessStartInfo start)
    {
        try
        {
            using Process? process = Process.Start(start);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? ReadCommand(RegistryKey parent, string name)
    {
        using RegistryKey? command = parent.OpenSubKey(name + @"\shell\open\command");
        return command?.GetValue(null) as string;
    }

    /// <summary>The program of a command such as "C:\...\chrome.exe" --single-argument %1</summary>
    private static string? GetProgram(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        command = command.Trim();
        int end = command[0] == '"'
            ? command.IndexOf('"', 1)
            : command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) + 4;
        string path = command[0] == '"'
            ? end > 1 ? command[1..end] : ""
            : end >= 4 ? command[..end] : command;
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    private static bool IsProgram(string path, SupportedBrowser browser)
    {
        string name = Path.GetFileName(path);
        return name.Equals(browser.Program, StringComparison.OrdinalIgnoreCase)
            // Opera registers its launcher.
            || (browser.Id == "opera"
                && name.Equals("launcher.exe", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(path)!.Contains("Opera", StringComparison.OrdinalIgnoreCase));
    }
}
