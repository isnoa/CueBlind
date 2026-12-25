using System.Text.RegularExpressions;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Modules.Obs;

/// <summary>One item of a scene. <paramref name="InputKind"/> is null for a nested scene or group.</summary>
/// <param name="Id">Identifies the item within its scene or group.</param>
public sealed record ObsSceneItem(string SourceName, string? InputKind, bool IsGroup, bool IsEnabled, int Id = 0);

/// <summary>What a source can show. A source of an unknown type counts as both.</summary>
public enum ObsPicture
{
    Camera,
    Screen,
    Either,
}

/// <summary>An item that can show the camera or the screen, and the scene or group that contains it.</summary>
public sealed record ObsExposedItem(string Container, bool ContainerIsGroup, ObsSceneItem Item, ObsPicture Picture)
{
    public bool CanShow(MediaChannel channel) => ObsSceneContent.CanShow(Picture, channel);
}

/// <summary>
/// Finds the items of a scene that can show the camera or the screen, including nested scenes and
/// groups. Only sources known to be harmless pass.
/// </summary>
public static partial class ObsSceneContent
{
    private static readonly HashSet<string> CameraKinds = new(StringComparer.Ordinal)
    {
        "dshow_input",
        "decklink-input",
    };

    // Shows the screen, a page or a file. A source of a plugin is not in either list.
    private static readonly HashSet<string> ScreenKinds = new(StringComparer.Ordinal)
    {
        "monitor_capture",
        "window_capture",
        "game_capture",
        "browser_source",
        "ffmpeg_source",
        "vlc_source",
    };

    private static readonly HashSet<string> HarmlessKinds = new(StringComparer.Ordinal)
    {
        "image_source",
        "slideshow",
        "color_source",
        "text_gdiplus",
        "text_ft2_source",
        // Audio only; nothing to see.
        "wasapi_input_capture",
        "wasapi_output_capture",
        "wasapi_process_output_capture",
    };

    public static bool CanShow(ObsPicture picture, MediaChannel channel) =>
        picture == ObsPicture.Either || (picture == ObsPicture.Camera) == (channel == MediaChannel.Camera);

    public static ObsPicture GetPicture(string kind) => CameraKinds.Contains(kind)
        ? ObsPicture.Camera
        : ScreenKinds.Contains(kind) ? ObsPicture.Screen : ObsPicture.Either;

    /// <summary>The inputs of all scenes that can show the camera or the screen.</summary>
    public static async Task<IReadOnlyList<ObsInput>> FindInputsAsync(
        ObsWebSocketClient client,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ObsInput> inputs = await client.GetInputsAsync(cancellationToken).ConfigureAwait(false);
        return [.. inputs.Where(input => !HarmlessKinds.Contains(input.Kind))];
    }

    /// <summary>
    /// Returns a fixed <see cref="ObsDetailCodes"/> value, or null when the privacy scene is fine for the channel.
    /// </summary>
    /// <param name="keepVisible">Sources that the user allows in the output during protection.</param>
    public static async Task<string?> FindPrivacySceneProblemAsync(
        ObsWebSocketClient client,
        string privacyScene,
        MediaChannel channel,
        IReadOnlyCollection<string> keepVisible,
        CancellationToken cancellationToken = default)
    {
        ObsExposedItem[] exposed =
        [
            .. (await FindExposedAsync(client, privacyScene, cancellationToken).ConfigureAwait(false))
                .Where(found => found.CanShow(channel) && !keepVisible.Contains(found.Item.SourceName)),
        ];
        return exposed.Length == 0
            ? null
            : ObsDetailCodes.For(
                channel,
                exposed.Any(found => found.Picture != ObsPicture.Either)
                    ? ObsDetailCodes.PrivacySceneHasSource
                    : ObsDetailCodes.PrivacySceneUnverified);
    }

    /// <param name="includeHidden">Also returns hidden items, but never looks inside a hidden scene or group.</param>
    public static async Task<IReadOnlyList<ObsExposedItem>> FindExposedAsync(
        ObsWebSocketClient client,
        string scene,
        CancellationToken cancellationToken = default,
        bool includeHidden = false)
    {
        var exposed = new List<ObsExposedItem>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { scene };
        var pending = new Queue<(string Name, bool IsGroup)>();
        pending.Enqueue((scene, false));
        while (pending.TryDequeue(out (string Name, bool IsGroup) container))
        {
            IReadOnlyList<ObsSceneItem> items = await client
                .GetSceneItemsAsync(container.Name, container.IsGroup, cancellationToken)
                .ConfigureAwait(false);
            foreach (ObsSceneItem item in items)
            {
                if (item.InputKind is null)
                {
                    if (item.IsEnabled && visited.Add(item.SourceName))
                    {
                        pending.Enqueue((item.SourceName, item.IsGroup));
                    }

                    continue;
                }

                string kind = VersionSuffix().Replace(item.InputKind, "");
                if ((item.IsEnabled || includeHidden) && !HarmlessKinds.Contains(kind))
                {
                    exposed.Add(new ObsExposedItem(
                        container.Name, container.IsGroup, item, GetPicture(kind)));
                }
            }
        }

        return exposed;
    }

    // OBS appends the version of a source type, for example "color_source_v3".
    [GeneratedRegex(@"_v\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffix();
}
