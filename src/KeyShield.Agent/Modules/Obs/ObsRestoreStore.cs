using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using KeyShield.Agent.Logging;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>One scene item that KeyShield hid.</summary>
public sealed record ObsHiddenItem(
    [property: JsonPropertyName("container")] string Container,
    [property: JsonPropertyName("isGroup")] bool IsGroup,
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("source")] string SourceName);

/// <summary>What KeyShield changed in OBS and may undo. What the user changed is never part of it.</summary>
public sealed record ObsRestoreRecord
{
    [JsonPropertyName("port")]
    public int Port { get; init; }

    [JsonPropertyName("previousScene")]
    public string? PreviousScene { get; init; }

    [JsonPropertyName("hiddenItems")]
    public IReadOnlyList<ObsHiddenItem> HiddenItems { get; init; } = [];

    [JsonPropertyName("mutedInputs")]
    public IReadOnlyList<string> MutedInputs { get; init; } = [];

    [JsonIgnore]
    public bool IsEmpty => PreviousScene is null && HiddenItems.Count == 0 && MutedInputs.Count == 0;
}

/// <summary>
/// Keeps the record in a file, so that protection can still be undone after KeyShield was closed or crashed.
/// It holds only names from OBS and is deleted as soon as nothing is left to undo. Without the file KeyShield
/// leaves OBS as it is.
/// </summary>
public sealed class ObsRestoreStore
{
    private const int MaxFileBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly object _sync = new();
    private readonly string _path;
    private readonly ISafeAgentLogger? _logger;
    private ObsRestoreRecord _current;

    public ObsRestoreStore(string path, ISafeAgentLogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _logger = logger;
        _current = Load();
    }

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
        Update(record => record.Port == port ? record : new ObsRestoreRecord { Port = port });
    }

    /// <summary>
    /// Changes the record. When the file cannot be written the change still counts until KeyShield is closed:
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
            return loaded is { HiddenItems: not null, MutedInputs: not null }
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
