namespace KeyShield.Agent.Modules.Obs;

/// <summary>An OBS input. <paramref name="Kind"/> has no version suffix.</summary>
public sealed record ObsInput(string Name, string Kind);

public sealed record ObsMicrophone(string Name, bool IsMuted, string Kind);

/// <summary>
/// Finds the OBS inputs that could pick up typing sounds. Only sources known to carry computer sound
/// or media files are left out. Cameras, browser sources and unknown plugins count as microphones.
/// </summary>
public static class ObsMicrophones
{
    private static readonly HashSet<string> PlaybackKinds = new(StringComparer.Ordinal)
    {
        "wasapi_output_capture",
        "wasapi_process_output_capture",
        "game_capture",
        "window_capture",
        "monitor_capture",
        "ffmpeg_source",
        "vlc_source",
    };

    public static async Task<IReadOnlyList<ObsMicrophone>> FindAsync(
        ObsWebSocketClient client,
        CancellationToken cancellationToken = default)
    {
        var microphones = new List<ObsMicrophone>();
        foreach (ObsInput input in await client.GetInputsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (PlaybackKinds.Contains(input.Kind))
            {
                continue;
            }

            bool? muted = await client.GetInputMuteAsync(input.Name, cancellationToken).ConfigureAwait(false);
            if (muted is not null)
            {
                microphones.Add(new ObsMicrophone(input.Name, muted.Value, input.Kind));
            }
        }

        return microphones;
    }
}
