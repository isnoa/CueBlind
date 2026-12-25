using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CueBlind.Agent.Logging;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Modules.Obs;

/// <summary>One scene item that CueBlind hid for one channel. What hides for both has an entry for each.</summary>
public sealed record ObsHiddenItem(
    [property: JsonPropertyName("container")] string Container,
    [property: JsonPropertyName("isGroup")] bool IsGroup,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("source")] string SourceName,
    [property: JsonPropertyName("channel")] MediaChannel Channel)
{
    public bool IsSameItem(ObsHiddenItem other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return this with { Channel = other.Channel } == other;
    }
}

/// <summary>What CueBlind changed in OBS and may undo. What the user changed is never part of it.</summary>
public sealed record ObsRestoreRecord
{
    [JsonPropertyName("port")]
    public int Port { get; init; }

    [JsonPropertyName("previousScene")]
    public string? PreviousScene { get; init; }

    /// <summary>
    /// For which of camera and screen protection is on, also when there was nothing to hide. The privacy scene ends
    /// when none is left.
    /// </summary>
    [JsonPropertyName("channels")]
    public IReadOnlyList<MediaChannel> Channels { get; init; } = [];

    [JsonPropertyName("hiddenItems")]
    public IReadOnlyList<ObsHiddenItem> HiddenItems { get; init; } = [];

    [JsonPropertyName("mutedInputs")]
    public IReadOnlyList<string> MutedInputs { get; init; } = [];

    [JsonIgnore]
    public bool IsEmpty =>
        PreviousScene is null && Channels.Count == 0 && HiddenItems.Count == 0 && MutedInputs.Count == 0;

    /// <summary>Whether turning off this channel would undo something.</summary>
    public bool HasChanged(MediaChannel channel) => channel == MediaChannel.Audio
        ? MutedInputs.Count > 0
        : HiddenItems.Any(item => item.Channel == channel)
            || (PreviousScene is not null && Channels.Contains(channel));
}

/// <summary>
/// Keeps the record in a file, so that protection can still be undone after CueBlind was closed or crashed.
/// It holds only names from OBS and is deleted as soon as nothing is left to undo. Without the file CueBlind
/// leaves OBS as it is.
/// </summary>
public sealed class ObsRestoreStore
{
    private const int MaxFileBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<MediaChannel>(namingPolicy: null, allowIntegerValues: false) },
    };

    private readonly object _sync = new();
    private readonly string _path;
    private readonly ISafeAgentLogger? _logger;
    private ObsRestoreRecord _current;
    private string? _privacyScene;

    public ObsRestoreStore(string path, ISafeAgentLogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _logger = logger;
        _current = Load();
        LastScene = _current.PreviousScene;
    }

    /// <summary>
    /// Held while the camera or the screen is hidden or shown, because both can need the same scene or source.
    /// </summary>
    public SemaphoreSlim PictureGate { get; } = new(1, 1);

    /// <summary>
    /// The scene from before the privacy scene. Also known after returning to it, but only until CueBlind is closed:
    /// a scene from an earlier day would be a guess.
    /// </summary>
    public string? LastScene { get; private set; }

    public ObsRestoreRecord Current
    {
        get
        {
            lock (_sync)
            {
                return _current;
            }
        }
    }

    /// <summary>Another port is another OBS: a record for the previous one must not be used there.</summary>
    public void UsePort(int port)
    {
        lock (_sync)
        {
            if (_current.Port != port)
            {
                LastScene = null;
                Update(_ => new ObsRestoreRecord { Port = port });
            }
        }
    }

    /// <summary>With another privacy scene the scene from before the former one no longer counts.</summary>
    public void UsePrivacyScene(string scene)
    {
        lock (_sync)
        {
            if (_privacyScene is not null && _privacyScene != scene)
            {
                RememberScene(null);
            }

            _privacyScene = scene;
        }
    }

    public void RememberScene(string? scene)
    {
        lock (_sync)
        {
            LastScene = scene;
            Update(record => record.PreviousScene == scene
                ? record
                : record with { PreviousScene = scene });
        }
    }

    public void SetProtected(MediaChannel channel, bool isProtected)
    {
        Update(record => record.Channels.Contains(channel) == isProtected
            ? record
            : record with
            {
                Channels = isProtected
                    ? [.. record.Channels, channel]
                    : [.. record.Channels.Where(other => other != channel)],
            });
    }

    /// <summary>
    /// Changes the record. When the file cannot be written the change still counts until CueBlind is closed:
    /// a full disk must not prevent protection.
    /// </summary>
    public void Update(Func<ObsRestoreRecord, ObsRestoreRecord> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_sync)
        {
            ObsRestoreRecord changed = change(_current);
            if (ReferenceEquals(changed, _current))
            {
                return;
            }

            bool hadFile = !_current.IsEmpty;
            _current = changed;
            if (changed.IsEmpty)
            {
                if (hadFile)
                {
                    TryDeleteFile(_path);
                }
            }
            else
            {
                TryWrite(changed);
            }
        }
    }

    /// <summary>Forgets everything. Returns false when the file is still there.</summary>
    public bool TryClear()
    {
        lock (_sync)
        {
            _current = new ObsRestoreRecord { Port = _current.Port };
            LastScene = null;
            return TryDeleteFile(_path);
        }
    }

    private void TryWrite(ObsRestoreRecord record)
    {
        string tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(record, Options));
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Error(SafeLogEvents.ObsRestoreSaveFailed, ex);
            TryDeleteFile(tempPath);
            // An older record could show what the user hid in the meantime.
            TryDeleteFile(_path);
        }
    }

    private bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Error(SafeLogEvents.ObsRestoreSaveFailed, ex);
            return false;
        }
    }

    private ObsRestoreRecord Load()
    {
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists || file.Length > MaxFileBytes)
            {
                return new ObsRestoreRecord();
            }

            ObsRestoreRecord? loaded = JsonSerializer.Deserialize<ObsRestoreRecord>(File.ReadAllBytes(_path), Options);
            return loaded is { HiddenItems: not null, MutedInputs: not null, Channels: not null }
                && loaded.HiddenItems.All(item => item is { Container: not null, SourceName: not null })
                && loaded.MutedInputs.All(name => name is not null)
                    ? loaded
                    : new ObsRestoreRecord();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ObsRestoreRecord();
        }
    }
}
