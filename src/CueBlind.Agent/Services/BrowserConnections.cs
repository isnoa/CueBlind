using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using CueBlind.Agent.Logging;
using CueBlind.Contracts.Ipc;

namespace CueBlind.Agent.Services;

public enum BrowserLinkState
{
    /// <summary>The extension was never heard of.</summary>
    Never,

    /// <summary>It was connected before. The browser is closed, or the extension is gone.</summary>
    NotNow,
    Connected,

    /// <summary>The extension is older than this program needs.</summary>
    ExtensionOutdated,

    /// <summary>The extension needs a newer program.</summary>
    ProgramOutdated,
}

/// <param name="Version">Of the extension when it was last heard of, or null when it did not tell.</param>
/// <param name="LastSeen">Null when it was never heard of, although it may be connected now.</param>
/// <param name="NeededProgram">Only for <see cref="BrowserLinkState.ProgramOutdated"/>.</param>
public sealed record BrowserLink(
    SupportedBrowser Browser,
    BrowserLinkState State,
    string? Version = null,
    DateTimeOffset? LastSeen = null,
    bool? PageAccess = null,
    Version? NeededProgram = null);

/// <summary>
/// Remembers which browsers the extension runs in and in which version, so that CueBlind can tell what is left to do.
/// Holds the name of the browser and what the extension tells about itself, never a page.
/// </summary>
public sealed class BrowserConnections
{
    private const int MaxFileBytes = 16 * 1024;
    private static readonly TimeSpan ClientLifetime = TimeSpan.FromMinutes(1);

    private readonly string _path;
    private readonly ISafeAgentLogger _logger;
    private readonly Version _program;
    private readonly string _minExtension;
    private readonly Func<IReadOnlyCollection<RunningProcess>> _getProcesses;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<uint, (string? Browser, DateTimeOffset At)> _clients = new();
    private readonly Lock _sync = new();
    private readonly Dictionary<string, Entry> _entries;

    public BrowserConnections(
        string path,
        ISafeAgentLogger logger,
        Version program,
        string minExtension = ProtocolConstants.MinExtensionVersion,
        Func<IReadOnlyCollection<RunningProcess>>? getProcesses = null,
        TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(program);
        _path = path;
        _logger = logger;
        _program = program;
        _minExtension = minExtension;
        _getProcesses = getProcesses ?? BrowserProcesses.GetAll;
        _time = time ?? TimeProvider.System;
        _entries = Load();
    }

    /// <summary>Something that the user should know changed.</summary>
    public event Action? Changed;

    /// <param name="hostId">The NativeHost that passed the message on.</param>
    /// <param name="extension">Null for extensions up to 0.11.2.</param>
    public void Report(uint hostId, ExtensionInfo? extension)
    {
        if (FindBrowserOf(hostId) is not { } browser)
        {
            return;
        }

        lock (_sync)
        {
            DateTimeOffset now = _time.GetUtcNow();
            _entries.TryGetValue(browser, out Entry? known);
            // The extension does not know its access in the first moment after a start.
            bool? access = extension?.PageAccess ?? (known?.Extension == extension?.Version ? known?.PageAccess : null);
            Entry entry = new(extension?.Version, extension?.MinProgramVersion, access, now);
            // The popup asks ten times a second. The file only needs the day.
            bool isNews = known is null
                || known with { Seen = now } != entry
                || known.Seen.ToLocalTime().Date != now.ToLocalTime().Date;
            _entries[browser] = entry;
            if (!isNews)
            {
                return;
            }

            Save();
        }

        Changed?.Invoke();
    }

    /// <summary>The installed browsers first, then others that were connected before.</summary>
    public IReadOnlyList<BrowserLink> GetLinks(IEnumerable<SupportedBrowser> installed)
    {
        IReadOnlyList<RunningProcess> running = BrowserProcesses.FindConnected(_getProcesses());
        bool IsRunning(SupportedBrowser browser) =>
            running.Any(process => process.Name.Equals(browser.Program, StringComparison.OrdinalIgnoreCase));
        lock (_sync)
        {
            return
            [
                .. installed
                    .Concat(InstalledBrowsers.All.Where(browser => _entries.ContainsKey(browser.Id) || IsRunning(browser)))
                    .Distinct()
                    .Select(browser => Describe(browser, _entries.GetValueOrDefault(browser.Id), IsRunning(browser))),
            ];
        }
    }

    private BrowserLink Describe(SupportedBrowser browser, Entry? entry, bool isRunning)
    {
        if (entry is null)
        {
            return new BrowserLink(browser, isRunning ? BrowserLinkState.Connected : BrowserLinkState.Never);
        }

        Version? needed = entry.MinProgram is null ? null : Version.Parse(entry.MinProgram);
        BrowserLinkState state = needed > _program ? BrowserLinkState.ProgramOutdated
            : ExtensionCompatibility.IsOutdated(entry.Extension, _minExtension) ? BrowserLinkState.ExtensionOutdated
            : isRunning ? BrowserLinkState.Connected
            : BrowserLinkState.NotNow;
        return new BrowserLink(
            browser, state, entry.Extension, entry.Seen, entry.PageAccess,
            state == BrowserLinkState.ProgramOutdated ? needed : null);
    }

    private string? FindBrowserOf(uint hostId)
    {
        DateTimeOffset now = _time.GetUtcNow();
        // Windows gives the number of an ended program to another one, but not at once.
        if (_clients.TryGetValue(hostId, out (string? Browser, DateTimeOffset At) known) && now - known.At < ClientLifetime)
        {
            return known.Browser;
        }

        foreach ((uint id, (string?, DateTimeOffset At) client) in _clients)
        {
            if (now - client.At >= ClientLifetime)
            {
                _clients.TryRemove(id, out _);
            }
        }

        string? name = BrowserProcesses.FindBrowser(_getProcesses(), hostId)?.Name;
        string? browser = InstalledBrowsers.All
            .FirstOrDefault(item => item.Program.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id;
        _clients[hostId] = (browser, now);
        return browser;
    }

    private Dictionary<string, Entry> Load()
    {
        try
        {
            var file = new FileInfo(_path);
            Dictionary<string, Entry?>? entries = file.Exists && file.Length <= MaxFileBytes
                ? JsonSerializer.Deserialize<Dictionary<string, Entry?>>(File.ReadAllBytes(_path))
                : null;
            return (entries ?? [])
                .Where(item => InstalledBrowsers.All.Any(browser => browser.Id == item.Key)
                    && item.Value is { } entry
                    && (entry.Extension is null || ExtensionCompatibility.IsValidVersion(entry.Extension))
                    && (entry.MinProgram is null || ExtensionCompatibility.IsValidVersion(entry.MinProgram)))
                .ToDictionary(item => item.Key, item => item.Value!, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // The next message of each browser fills it again.
            return [];
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            string tempPath = _path + ".tmp";
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(_entries));
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only what the window shows after the next start depends on it.
            _logger.Error(SafeLogEvents.BrowserConnectionsSaveFailed, ex);
        }
    }

    private sealed record Entry(string? Extension, string? MinProgram, bool? PageAccess, DateTimeOffset Seen);
}
