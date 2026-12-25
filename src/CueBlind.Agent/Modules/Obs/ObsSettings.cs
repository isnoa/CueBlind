using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Modules.Obs;

/// <summary>How protection keeps the camera and the screen out of the OBS output.</summary>
public enum ObsVideoMethod
{
    /// <summary>Switches to the privacy scene.</summary>
    SwitchScene,

    /// <summary>Hides the cameras and captures of the current scene in the source list.</summary>
    HideSources,
}

/// <summary>Non-secret OBS connection settings. The password is never part of this file.</summary>
public sealed record ObsSettings
{
    [JsonPropertyName("port")]
    public required int Port { get; init; }

    /// <summary>
    /// Scene the user prepared in OBS without the camera. May be empty when sources are hidden instead.
    /// </summary>
    [JsonPropertyName("privacyScene")]
    public required string PrivacyScene { get; init; }

    [JsonPropertyName("videoMethod")]
    [JsonConverter(typeof(JsonStringEnumConverter<ObsVideoMethod>))]
    public ObsVideoMethod VideoMethod { get; init; }

    /// <summary>Both were always protected until they became separate choices.</summary>
    [JsonPropertyName("protectCamera")]
    public bool ProtectCamera { get; init; } = true;

    [JsonPropertyName("protectScreen")]
    public bool ProtectScreen { get; init; } = true;

    /// <summary>True when the user allowed audio protection to mute the microphones in OBS.</summary>
    [JsonPropertyName("muteMicrophones")]
    public bool MuteMicrophones { get; init; }

    /// <summary>
    /// Names of sources that stay visible during protection, such as an avatar. Only the exceptions are kept, so
    /// that a source added to OBS later is protected.
    /// </summary>
    [JsonPropertyName("keepVisible")]
    public IReadOnlyList<string> KeepVisible { get; init; } = [];

    /// <summary>Names of inputs that audio protection does not mute.</summary>
    [JsonPropertyName("keepAudible")]
    public IReadOnlyList<string> KeepAudible { get; init; } = [];

    public bool Protects(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => ProtectCamera,
        MediaChannel.Screen => ProtectScreen,
        MediaChannel.Audio => MuteMicrophones,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };
}

public enum ObsSettingsStatus
{
    Loaded,
    Missing,
    Invalid,
}

public sealed class ObsSettingsStore
{
    private const int MaxFileBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly string _path;
    private int _revision;

    public ObsSettingsStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <summary>Changes after every save or delete, so that an open connection is not reused.</summary>
    public int Revision => Volatile.Read(ref _revision);

    public bool TrySave(ObsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(settings, Options);
        if (content.Length > MaxFileBytes)
        {
            return false; // It could not be loaded again.
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            File.WriteAllBytes(tempPath, content);
            File.Move(tempPath, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteTempFile(tempPath);
            return false;
        }
        finally
        {
            Interlocked.Increment(ref _revision);
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"CueBlind temp OBS settings cleanup failed: {ex.GetType().Name}");
        }
    }

    public bool TryDelete()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            Interlocked.Increment(ref _revision);
        }
    }

    public ObsSettingsStatus TryLoad(out ObsSettings? settings)
    {
        settings = null;
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists)
            {
                return ObsSettingsStatus.Missing;
            }

            if (file.Length > MaxFileBytes)
            {
                return ObsSettingsStatus.Invalid;
            }

            ObsSettings? loaded = JsonSerializer.Deserialize<ObsSettings>(File.ReadAllBytes(_path), Options);
            if (loaded is not { Port: >= 1 and <= 65535, PrivacyScene: not null, KeepVisible: not null, KeepAudible: not null }
                || loaded.KeepVisible.Concat(loaded.KeepAudible).Any(string.IsNullOrEmpty)
                || !Enum.IsDefined(loaded.VideoMethod)
                || (loaded.PrivacyScene.Length == 0 && loaded.VideoMethod == ObsVideoMethod.SwitchScene))
            {
                return ObsSettingsStatus.Invalid;
            }

            settings = loaded;
            return ObsSettingsStatus.Loaded;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return ObsSettingsStatus.Invalid;
        }
    }
}
