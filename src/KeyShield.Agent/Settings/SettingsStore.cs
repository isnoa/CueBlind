using System.Diagnostics;
using System.IO;
using System.Text.Json;
using KeyShield.Contracts;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Settings;

public enum SettingsLoadStatus
{
    Loaded,
    Missing,
    Invalid,
    UnsupportedVersion,
    IoError,
}

public enum SettingsSaveStatus
{
    Saved,
    InvalidSettings,
    IoError,
}

public sealed record SettingsLoadResult(AgentSettings Settings, SettingsLoadStatus Status);

public sealed record SettingsSaveResult(SettingsSaveStatus Status);

public sealed class SettingsStore
{
    public const int MaxSettingsFileBytes = 64 * 1024;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8,
    };

    // A backup or a virus scanner holds the file only for a moment.
    private const int ReadAttempts = 5;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly string _settingsPath;

    public SettingsStore(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            throw new ArgumentException("Settings path is required.", nameof(settingsPath));
        }

        _settingsPath = settingsPath;
    }

    public string SettingsPath => _settingsPath;

    public SettingsLoadResult Load()
    {
        SettingsLoadResult result = LoadOnce();
        for (int attempt = 1; attempt < ReadAttempts && result.Status == SettingsLoadStatus.IoError; attempt++)
        {
            Thread.Sleep(ReadRetryDelay);
            result = LoadOnce();
        }

        return result;
    }

    private SettingsLoadResult LoadOnce()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new SettingsLoadResult(AgentSettings.Default, SettingsLoadStatus.Missing);
            }

            using var stream = new FileStream(
                _settingsPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            if (stream.Length > MaxSettingsFileBytes)
            {
                return new SettingsLoadResult(AgentSettings.Default, SettingsLoadStatus.Invalid);
            }

            byte[] buffer = new byte[MaxSettingsFileBytes + 1];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead > MaxSettingsFileBytes)
            {
                return new SettingsLoadResult(AgentSettings.Default, SettingsLoadStatus.Invalid);
            }

            AgentSettings settings = Parse(buffer.AsSpan(0, totalRead).ToArray());
            return new SettingsLoadResult(settings, SettingsLoadStatus.Loaded);
        }
        catch (UnsupportedSettingsVersionException)
        {
            return new SettingsLoadResult(AgentSettings.Default, SettingsLoadStatus.UnsupportedVersion);
        }
        catch (Exception ex) when (ex is JsonException
            or ContractValidationException
            or ArgumentException
            or InvalidOperationException) // An escape that is no text, such as "\ud800" alone.
        {
            return new SettingsLoadResult(AgentSettings.Default, SettingsLoadStatus.Invalid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new SettingsLoadResult(AgentSettings.Default, SettingsLoadStatus.IoError);
        }
    }

    public SettingsSaveResult TrySave(AgentSettings settings)
    {
        if (settings is null || settings.Version != AgentSettings.CurrentVersion)
        {
            return new SettingsSaveResult(SettingsSaveStatus.InvalidSettings);
        }

        byte[]? bytes;
        try
        {
            bytes = Serialize(settings);
        }
        catch (ContractValidationException)
        {
            return new SettingsSaveResult(SettingsSaveStatus.InvalidSettings);
        }

        string tempPath = _settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string? directory = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, _settingsPath, overwrite: true);
            return new SettingsSaveResult(SettingsSaveStatus.Saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            TryDeleteTempFile(tempPath);
            return new SettingsSaveResult(SettingsSaveStatus.IoError);
        }
    }

    private static AgentSettings Parse(byte[] bytes)
    {
        using JsonDocument document = JsonDocument.Parse(bytes, DocumentOptions);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("Settings root must be a JSON object.");
        }

        Dictionary<string, JsonElement> properties = ReadProperties(root);
        string[] allowed =
            ["settingsVersion", "protectionMode", "audioProtectionEnabled", "videoProtectionEnabled", "allowedTargets"];
        ValidateAllowedFields(properties, allowed);

        if (!properties.TryGetValue("settingsVersion", out JsonElement versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out int version))
        {
            throw new ContractValidationException("Settings version must be an integer.");
        }

        if (version != AgentSettings.CurrentVersion)
        {
            throw new UnsupportedSettingsVersionException();
        }

        ProtectionMode mode = ParseMode(RequireString(properties, "protectionMode"));
        bool audio = RequireBool(properties, "audioProtectionEnabled");
        bool video = RequireBool(properties, "videoProtectionEnabled");

        if (!properties.TryGetValue("allowedTargets", out JsonElement targetsElement)
            || targetsElement.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("Allowed targets must be an array.");
        }

        var targets = new List<ProtectionTarget>();
        foreach (JsonElement targetElement in targetsElement.EnumerateArray())
        {
            if (targets.Count >= ProtectionAllowlist.MaxTargets
                || targetElement.ValueKind != JsonValueKind.Object)
            {
                throw new ContractValidationException("Invalid allowed target entry.");
            }

            Dictionary<string, JsonElement> targetProperties = ReadProperties(targetElement);
            ValidateAllowedFields(
                targetProperties,
                ["targetId", "applicationId", "mediaPath", "channel"]);

            string targetId = RequireString(targetProperties, "targetId");
            string applicationId = RequireString(targetProperties, "applicationId");
            string mediaPath = RequireString(targetProperties, "mediaPath");
            MediaChannel channel = ParseChannel(RequireString(targetProperties, "channel"));
            targets.Add(ProtectionTarget.Create(targetId, applicationId, mediaPath, channel));
        }

        ProtectionAllowlist allowlist = ProtectionAllowlist.Create(targets);
        return AgentSettings.Create(mode, audio, video, allowlist);
    }

    private static byte[] Serialize(AgentSettings settings)
    {
        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("settingsVersion", settings.Version);
            writer.WriteString("protectionMode", settings.Mode == ProtectionMode.Automatic ? "automatic" : "manual");
            writer.WriteBoolean("audioProtectionEnabled", settings.AudioProtectionEnabled);
            writer.WriteBoolean("videoProtectionEnabled", settings.VideoProtectionEnabled);
            writer.WritePropertyName("allowedTargets");
            writer.WriteStartArray();
            foreach (ProtectionTarget target in settings.Allowlist.Targets)
            {
                writer.WriteStartObject();
                writer.WriteString("targetId", target.TargetId);
                writer.WriteString("applicationId", target.ApplicationId);
                writer.WriteString("mediaPath", target.MediaPath);
                writer.WriteString("channel", target.Channel == MediaChannel.Audio ? "audio" : "video");
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return memory.ToArray();
    }

    private static Dictionary<string, JsonElement> ReadProperties(JsonElement element)
    {
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
            {
                throw new ContractValidationException("Duplicate settings field.");
            }
        }

        return properties;
    }

    private static void ValidateAllowedFields(Dictionary<string, JsonElement> properties, string[] allowed)
    {
        foreach (string key in properties.Keys)
        {
            if (!allowed.Contains(key, StringComparer.Ordinal))
            {
                throw new ContractValidationException("Unknown settings field.");
            }
        }
    }

    private static string RequireString(Dictionary<string, JsonElement> properties, string name)
    {
        if (!properties.TryGetValue(name, out JsonElement element)
            || element.ValueKind != JsonValueKind.String)
        {
            throw new ContractValidationException("Settings string field is missing or invalid.");
        }

        return element.GetString() ?? throw new ContractValidationException("Settings string field is null.");
    }

    private static bool RequireBool(Dictionary<string, JsonElement> properties, string name)
    {
        if (!properties.TryGetValue(name, out JsonElement element))
        {
            throw new ContractValidationException("Settings boolean field is missing.");
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        throw new ContractValidationException("Settings boolean field is invalid.");
    }

    private static ProtectionMode ParseMode(string value)
    {
        return value switch
        {
            "manual" => ProtectionMode.Manual,
            "automatic" => ProtectionMode.Automatic,
            _ => throw new ContractValidationException("Unknown protection mode."),
        };
    }

    private static MediaChannel ParseChannel(string value)
    {
        return value switch
        {
            "audio" => MediaChannel.Audio,
            "video" => MediaChannel.Video,
            _ => throw new ContractValidationException("Unknown media channel."),
        };
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Debug.WriteLine($"KeyShield temp settings cleanup failed: {ex.GetType().Name}");
        }
    }

    private sealed class UnsupportedSettingsVersionException : Exception;
}
