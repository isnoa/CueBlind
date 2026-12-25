using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace KeyShield.Agent.Settings;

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
    /// <summary>Automatic protection is on by default since version 2. Files without a version are older.</summary>
    internal const int CurrentVersion = 2;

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

    [JsonPropertyName("autoProtectVideo")]
    public bool AutoProtectVideo { get; init; } = true;

    [JsonPropertyName("autoProtectAudio")]
    public bool AutoProtectAudio { get; init; } = true;

    /// <summary>Ends automatic protection when the user leaves the page. Never ends the user's own.</summary>
    [JsonPropertyName("autoRelease")]
    public bool AutoRelease { get; init; } = true;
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
                Debug.WriteLine($"KeyShield temp preferences cleanup failed: {cleanup.GetType().Name}");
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

            byte[] content = File.ReadAllBytes(_path);
            AgentPreferences? loaded = JsonSerializer.Deserialize<AgentPreferences>(content, Options);
            using (JsonDocument document = JsonDocument.Parse(content))
            {
                if (loaded is not null && !document.RootElement.TryGetProperty("version", out _))
                {
                    // Both were off unless the user had found them. The next save writes the version.
                    loaded = loaded with { AutoProtectVideo = true, AutoProtectAudio = true };
                }
            }

            return loaded is { Version: AgentPreferences.CurrentVersion } && Enum.IsDefined(loaded.OverlayPosition) && loaded.Hotkey is not { IsAllowed: false }
                ? loaded
                : new AgentPreferences();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new AgentPreferences();
        }
    }
}
