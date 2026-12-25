using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows.Input;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Settings;

/// <summary>Part of the screen where the status is shown, in reading order of a 3 by 3 grid.</summary>
public enum OverlayPosition
{
    TopLeft,
    Top,
    TopRight,
    Left,
    Center,
    Right,
    BottomLeft,
    Bottom,
    BottomRight,
}

/// <summary>A system-wide shortcut of at most two keys: one key, or one modifier and one key.</summary>
public sealed record Hotkey(
    [property: JsonPropertyName("modifier"), JsonConverter(typeof(JsonStringEnumConverter<ModifierKeys>))]
    ModifierKeys Modifier,
    [property: JsonPropertyName("key"), JsonConverter(typeof(JsonStringEnumConverter<Key>))]
    Key Key)
{
    // Taking these from every program would break normal work.
    private static readonly HashSet<Key> CommonControlKeys =
    [
        Key.A, Key.C, Key.F, Key.N, Key.O, Key.P, Key.R, Key.S, Key.T, Key.V, Key.W, Key.X, Key.Y, Key.Z,
    ];

    [JsonIgnore]
    public bool IsAllowed
    {
        get
        {
            // Windows keeps F12 for debuggers.
            bool typesNothing = (Key is >= Key.F1 and <= Key.F24 && Key != Key.F12) || Key is Key.Pause or Key.Scroll;
            bool typesText = Key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or >= Key.NumPad0 and <= Key.NumPad9;
            return Modifier switch
            {
                ModifierKeys.None or ModifierKeys.Shift => typesNothing,
                ModifierKeys.Control => typesNothing || (typesText && !CommonControlKeys.Contains(Key)),
                ModifierKeys.Alt => (typesNothing && Key != Key.F4) || typesText,
                _ => false,
            };
        }
    }

    public override string ToString()
    {
        string key = Key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(Key - Key.D0)).ToString(),
            Key.Scroll => "Scroll Lock",
            _ => Key.ToString(),
        };
        return Modifier switch
        {
            ModifierKeys.None => key,
            ModifierKeys.Control => $"Ctrl + {key}",
            _ => $"{Modifier} + {key}",
        };
    }
}

/// <summary>How the user controls protection on this computer. Automatic protection is on by default.</summary>
public sealed record AgentPreferences
{
    /// <summary>
    /// Automatic protection is on by default since version 2; files without a version are older. Version 3 has one
    /// choice for the camera and one for the screen instead of one for both.
    /// </summary>
    internal const int CurrentVersion = 3;

    [JsonPropertyName("version")]
    [JsonInclude]
    internal int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("hotkey")]
    public Hotkey? Hotkey { get; init; }

    // The name in the file is older than the grid. Keeping it keeps the choice of earlier versions.
    [JsonPropertyName("overlayEdge")]
    [JsonConverter(typeof(JsonStringEnumConverter<OverlayPosition>))]
    public OverlayPosition OverlayPosition { get; init; } = OverlayPosition.Top;

    /// <summary>The monitor that shows the status, or null for the one the user works on.</summary>
    [JsonPropertyName("overlayMonitor")]
    public string? OverlayMonitor { get; init; }

    [JsonPropertyName("autoProtectCamera")]
    public bool AutoProtectCamera { get; init; } = true;

    [JsonPropertyName("autoProtectScreen")]
    public bool AutoProtectScreen { get; init; } = true;

    [JsonPropertyName("autoProtectAudio")]
    public bool AutoProtectAudio { get; init; } = true;

    /// <summary>Ends automatic protection when the user leaves the page. Never ends the user's own.</summary>
    [JsonPropertyName("autoRelease")]
    public bool AutoRelease { get; init; } = true;

    [JsonIgnore]
    public bool AutoProtectsAny => AutoProtectCamera || AutoProtectScreen || AutoProtectAudio;

    public bool AutoProtects(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => AutoProtectCamera,
        MediaChannel.Screen => AutoProtectScreen,
        MediaChannel.Audio => AutoProtectAudio,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };
}

/// <summary>Keeps <see cref="AgentPreferences"/> in a file. An unreadable file gives the defaults.</summary>
public sealed class PreferencesStore
{
    private const int MaxFileBytes = 16 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly string _path;
    private volatile AgentPreferences _current;

    public PreferencesStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _current = Load();
    }

    public AgentPreferences Current => _current;

    /// <summary>Returns false and keeps the previous values when the file could not be written.</summary>
    public bool TrySave(AgentPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        string tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(preferences, Options));
            File.Move(tempPath, _path, overwrite: true);
            _current = preferences;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"CueBlind temp preferences cleanup failed: {cleanup.GetType().Name}");
            }

            return false;
        }
    }

    private AgentPreferences Load()
    {
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists || file.Length > MaxFileBytes)
            {
                return new AgentPreferences();
            }

            JsonNode? content = JsonNode.Parse(
                File.ReadAllBytes(_path),
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (content is JsonObject older)
            {
                Upgrade(older);
            }

            AgentPreferences? loaded = content.Deserialize<AgentPreferences>(Options);
            return loaded is { Version: AgentPreferences.CurrentVersion } && Enum.IsDefined(loaded.OverlayPosition) && loaded.Hotkey is not { IsAllowed: false }
                ? loaded
                : new AgentPreferences();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new AgentPreferences();
        }
    }

    /// <summary>Keeps the choices of earlier versions. The next save writes the version.</summary>
    private static void Upgrade(JsonObject file)
    {
        if (!file.ContainsKey("version"))
        {
            // Both were off unless the user had found them.
            file.Remove("autoProtectVideo");
            file.Remove("autoProtectAudio");
            file["version"] = AgentPreferences.CurrentVersion;
        }
        else if (file["version"] is JsonValue version && version.TryGetValue(out int number) && number == 2)
        {
            if (file["autoProtectVideo"] is { } video)
            {
                file["autoProtectCamera"] = video.DeepClone();
                file["autoProtectScreen"] = video.DeepClone();
            }

            file.Remove("autoProtectVideo");
            file["version"] = AgentPreferences.CurrentVersion;
        }
    }
}
