using System.IO;
using System.Text.Json;
using KeyShield.Agent.Logging;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Settings;

/// <summary>
/// Remembers which channels KeyShield turned on by itself, so that it also turns them off again after it was
/// restarted meanwhile. Holds only the names of the channels, never a page. There is no file while there is nothing
/// to remember, and an unreadable one means that the user keeps the decision.
/// </summary>
public sealed class AutomaticProtectionStore
{
    private const int MaxFileBytes = 1024;
    private readonly string _path;
    private readonly ISafeAgentLogger _logger;

    public AutomaticProtectionStore(string path, ISafeAgentLogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(logger);
        _path = path;
        _logger = logger;
    }

    public IReadOnlyCollection<MediaChannel> Load()
    {
        try
        {
            var file = new FileInfo(_path);
            string?[]? names = file.Exists && file.Length <= MaxFileBytes
                ? JsonSerializer.Deserialize<string?[]>(File.ReadAllBytes(_path))
                : null;
            MediaChannel[] channels = [.. Enum.GetValues<MediaChannel>().Where(channel => names?.Contains(channel.ToString()) == true)];
            return channels.Length == names?.Length ? channels : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Save(IEnumerable<MediaChannel> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        string[] names = [.. channels.Order().Select(channel => channel.ToString())];
        try
        {
            if (names.Length == 0)
            {
                File.Delete(_path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            // An older record could turn off what the user turned on in the meantime.
            File.Delete(_path);
            string tempPath = _path + ".tmp";
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(names));
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Protection works without it; only a restart meanwhile leaves turning it off to the user.
            _logger.Error(SafeLogEvents.ObsRestoreSaveFailed, ex);
        }
    }
}
