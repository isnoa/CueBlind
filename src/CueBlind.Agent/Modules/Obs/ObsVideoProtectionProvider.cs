using CueBlind.Agent.Providers;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;

namespace CueBlind.Agent.Modules.Obs;

/// <summary>
/// Protects the camera or the screen in the OBS program output in the way the user chose: by hiding the sources of
/// the current scene that can show it, or by switching to a scene prepared without them. Protected is reported only
/// after OBS confirms that the transition has finished and that nothing visible can show it.
/// Other routes, such as an app that opens the camera directly, are not covered.
/// </summary>
public sealed class ObsVideoProtectionProvider : ObsProtectionProvider
{
    // Leaves time for the last checks after waiting for a transition.
    private static readonly TimeSpan TransitionReserve = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan TransitionPollInterval = TimeSpan.FromMilliseconds(40);

    private readonly ObsRestoreStore _restore;
    private ObsVideoMethod _method;
    private string _privacyScene = "";
    private IReadOnlyList<string> _keepVisible = [];

    /// <param name="channel">The camera or the screen.</param>
    public ObsVideoProtectionProvider(
        MediaChannel channel,
        ObsSettingsStore settings,
        IObsCredentialStore credentials,
        ObsRestoreStore restore)
        : base(
            settings,
            credentials,
            GetTargetMediaPath(channel),
            ProtectionProviderDetailCodes.NotConfigured(channel),
            ObsChanges.Program)
    {
        ArgumentNullException.ThrowIfNull(restore);
        Channel = channel;
        _restore = restore;
    }

    public override MediaChannel Channel { get; }

    public override string ProviderId => Channel == MediaChannel.Camera ? "obs_camera" : "obs_screen";

    public static string GetTargetMediaPath(MediaChannel channel) => channel switch
    {
        MediaChannel.Camera => "obs.camera_sources",
        MediaChannel.Screen => "obs.screen_sources",
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    protected override bool TryUseSettings(ObsSettings settings)
    {
        _method = settings.VideoMethod;
        _keepVisible = settings.KeepVisible;
        _privacyScene = settings.PrivacyScene;
        _restore.UsePort(settings.Port);
        _restore.UsePrivacyScene(settings.PrivacyScene);
        return settings.Protects(Channel);
    }

    protected override async Task<ProtectionChannelObservation> QueryAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        string scene = await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false);
        if (_method == ObsVideoMethod.SwitchScene)
        {
            if (scene != _privacyScene)
            {
                return await DescribeInactiveAsync(client, token).ConfigureAwait(false);
            }

            // The other channel still needs the privacy scene, or is just returning to the scene from before.
            ObsRestoreRecord record = _restore.Current;
            if (!record.Channels.Contains(Channel) && (record.Channels.Count > 0 || record.PreviousScene is not null))
            {
                return Inactive(Detail(ObsDetailCodes.PrivacySceneShared));
            }
        }
        else
        {
            IReadOnlyList<ObsExposedItem> found = await FindAsync(client, scene, token).ConfigureAwait(false);
            // The user showed them again. If they are hidden later, that is the user's choice.
            Forget([.. found.Where(IsVisible).Select(ToHiddenItem)]);
            if (DescribeVisible(found) is { } inactive)
            {
                return inactive;
            }

            // A scene without a camera or screen is no protection; the next one may have it.
            if (!_restore.Current.Channels.Contains(Channel))
            {
                return Inactive(Detail(ObsDetailCodes.NothingVisible));
            }
        }

        // In these two cases OBS may be running a transition that the cursor below does not describe.
        if (await client.GetStudioModeEnabledAsync(token).ConfigureAwait(false))
        {
            return Unknown(ObsDetailCodes.StudioModeUnsupported);
        }

        if (await client.HasTransitionOverrideAsync(scene, token).ConfigureAwait(false))
        {
            return Unknown(ObsDetailCodes.TransitionOverrideUnsupported);
        }

        // The previous scene stays visible until the transition ends.
        if (!await WaitForTransitionEndAsync(client, budget, token).ConfigureAwait(false))
        {
            return Unknown(ObsDetailCodes.TransitionInProgress);
        }

        if (_method == ObsVideoMethod.HideSources)
        {
            // The scene checked above must still be the one on the air.
            return await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false) == scene
                ? await ConfirmAsync(client, scene, ObsDetailCodes.SourcesHidden, token).ConfigureAwait(false)
                : Unknown(ObsDetailCodes.TransitionInProgress);
        }

        string? problem = await ObsSceneContent
            .FindPrivacySceneProblemAsync(client, _privacyScene, Channel, _keepVisible, token)
            .ConfigureAwait(false);
        if (await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false) != _privacyScene)
        {
            return await DescribeInactiveAsync(client, token).ConfigureAwait(false);
        }

        if (problem is not null)
        {
            return ObsDetailCodes.Split(problem).Code == ObsDetailCodes.PrivacySceneHasSource
                ? ProtectionChannelObservation.AttentionRequired(problem)
                : ProtectionChannelObservation.Unknown(problem);
        }

        return await ConfirmAsync(client, _privacyScene, ObsDetailCodes.ProgramSceneVerified, token)
            .ConfigureAwait(false);
    }

    /// <summary>Also tells the user when a source that they excluded can still be seen.</summary>
    private async Task<ProtectionChannelObservation> ConfirmAsync(
        ObsWebSocketClient client,
        string scene,
        string code,
        CancellationToken token)
    {
        if (_keepVisible.Count > 0)
        {
            // Something may have been shown since the first check.
            IReadOnlyList<ObsExposedItem> found = await FindAsync(client, scene, token).ConfigureAwait(false);
            if (found.Any(item => IsVisible(item) && IsProtected(item)))
            {
                return Inactive(Detail(ObsDetailCodes.SourceVisible));
            }

            code = found.Any(IsVisible) ? ObsDetailCodes.SourcesExcluded : code;
        }

        string detail = Detail(code);
        return ProtectionChannelObservation.VerifiedProtected(
            ProtectionVerificationEvidence.Complete(detail),
            [detail]);
    }

    /// <summary>Returns null when nothing of the scene speaks against protection.</summary>
    private ProtectionChannelObservation? DescribeVisible(IReadOnlyList<ObsExposedItem> found)
    {
        if (found.Any(item => IsVisible(item) && IsProtected(item)))
        {
            return Inactive(Detail(ObsDetailCodes.SourceVisible));
        }

        // Without anything to keep back, "protected" would only be said about what the user lets through.
        return found.Any(IsVisible) && !found.Any(IsProtected)
            ? Inactive(Detail(ObsDetailCodes.SourcesNotBlocked))
            : null;
    }

    private async Task<ProtectionChannelObservation> DescribeInactiveAsync(
        ObsWebSocketClient client,
        CancellationToken token)
    {
        IReadOnlyList<string> scenes = await client.GetSceneNamesAsync(token).ConfigureAwait(false);
        return scenes.Contains(_privacyScene, StringComparer.Ordinal)
            ? Inactive(Detail(ObsDetailCodes.PrivacySceneInactive))
            : ProtectionChannelObservation.Unavailable(ObsDetailCodes.SceneNotFound);
    }

    protected override async Task<ProtectionApplyResult> EnableAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        await _restore.PictureGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string current = await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false);
            if (_method == ObsVideoMethod.HideSources)
            {
                _restore.SetProtected(Channel, true);
                await HideAsync(client, current, token).ConfigureAwait(false);
            }
            else
            {
                if (current != _privacyScene)
                {
                    // Remember it first: OBS may switch even when its answer never arrives.
                    _restore.RememberScene(current);
                }

                _restore.SetProtected(Channel, true);
                if (current != _privacyScene)
                {
                    await client.SetCurrentProgramSceneAsync(_privacyScene, token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _restore.PictureGate.Release();
        }

        // Gives longer transitions time to finish. The query afterwards decides the status.
        await WaitForTransitionEndAsync(client, budget, token).ConfigureAwait(false);
        return ProtectionApplyResult.Applied;
    }

    private async Task HideAsync(ObsWebSocketClient client, string scene, CancellationToken token)
    {
        ObsExposedItem[] found = [.. (await FindAsync(client, scene, token).ConfigureAwait(false)).Where(IsProtected)];
        IReadOnlyList<ObsHiddenItem> known = _restore.Current.HiddenItems;
        ObsHiddenItem[] hidden =
        [
            .. found
                // What the other channel hid must also stay hidden for this one.
                .Where(item => IsVisible(item) || known.Any(ToHiddenItem(item).IsSameItem))
                .Select(ToHiddenItem),
        ];
        if (hidden.Except(known).Any())
        {
            // Remember them first: OBS may hide them even when its answer never arrives.
            _restore.Update(record => record with { HiddenItems = [.. record.HiddenItems.Union(hidden)] });
        }

        foreach (ObsExposedItem item in found.Where(IsVisible))
        {
            await client
                .SetSceneItemEnabledAsync(item.Container, item.Item.Id, enabled: false, token)
                .ConfigureAwait(false);
        }
    }

    protected override async Task<ProtectionApplyResult> DisableAsync(
        ObsWebSocketClient client,
        CancellationToken token)
    {
        await _restore.PictureGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Also after the user changed the method while sources were hidden.
            _restore.SetProtected(Channel, false);
            bool shownAgain = await ShowHiddenAsync(client, token).ConfigureAwait(false);
            string current = await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false);
            if (_method == ObsVideoMethod.HideSources)
            {
                // Never show what the user hid, or what CueBlind has no record of.
                return !shownAgain && await HasOnlyHiddenItemsAsync(client, current, token).ConfigureAwait(false)
                    ? ProtectionApplyResult.Rejected(Detail(ObsDetailCodes.SourcesLeftHidden))
                    : ProtectionApplyResult.Applied;
            }

            if (current != _privacyScene)
            {
                // The user already left the privacy scene; there is nothing to return to.
                _restore.Update(record => record.PreviousScene is null ? record : record with { PreviousScene = null });
                return ProtectionApplyResult.Applied;
            }

            if (_restore.Current.Channels.Count > 0)
            {
                // The other channel still needs the privacy scene.
                return ProtectionApplyResult.Applied;
            }

            if (_restore.LastScene is not { } previous)
            {
                // Never guess which scene to show; it could contain the camera.
                return ProtectionApplyResult.Rejected(Detail(ObsDetailCodes.PreviousSceneUnknown));
            }

            await client.SetCurrentProgramSceneAsync(previous, token).ConfigureAwait(false);
            _restore.Update(record => record with { PreviousScene = null });
            return ProtectionApplyResult.Applied;
        }
        finally
        {
            _restore.PictureGate.Release();
        }
    }

    /// <summary>Shows the items CueBlind hid for this channel, also in scenes that are no longer active.</summary>
    private async Task<bool> ShowHiddenAsync(ObsWebSocketClient client, CancellationToken token)
    {
        bool shownAgain = false;
        foreach (var container in _restore.Current.HiddenItems
            .Where(hidden => hidden.Channel == Channel)
            .GroupBy(hidden => (hidden.Container, hidden.IsGroup)))
        {
            IReadOnlyList<ObsSceneItem> items;
            try
            {
                items = await client
                    .GetSceneItemsAsync(container.Key.Container, container.Key.IsGroup, token)
                    .ConfigureAwait(false);
            }
            catch (ObsClientException ex) when (ex.Failure == ObsFailure.ResourceNotFound)
            {
                // The user removed or renamed that scene.
                items = [];
            }

            foreach (ObsHiddenItem hidden in container)
            {
                // The name guards against an item that reuses the number of a removed one.
                if (!IsHiddenForOther(hidden)
                    && items.Any(item => item.Id == hidden.Id && item.SourceName == hidden.SourceName && !item.IsEnabled))
                {
                    await client
                        .SetSceneItemEnabledAsync(hidden.Container, hidden.Id, enabled: true, token)
                        .ConfigureAwait(false);
                    shownAgain = true;
                }

                Forget([hidden]);
            }
        }

        return shownAgain;
    }

    private async Task<bool> HasOnlyHiddenItemsAsync(
        ObsWebSocketClient client,
        string scene,
        CancellationToken token)
    {
        ObsExposedItem[] items =
        [
            .. (await FindAsync(client, scene, token).ConfigureAwait(false))
                .Where(found => IsProtected(found) && !IsHiddenForOther(ToHiddenItem(found))),
        ];
        return items.Length > 0 && !items.Any(IsVisible);
    }

    private static async Task<bool> WaitForTransitionEndAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        while (await client.GetTransitionCursorAsync(token).ConfigureAwait(false) < 1.0)
        {
            if (budget.Remaining <= TransitionReserve)
            {
                return false;
            }

            await Task.Delay(TransitionPollInterval, token).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Every item of the scene that can show this channel, hidden or not.</summary>
    private async Task<IReadOnlyList<ObsExposedItem>> FindAsync(
        ObsWebSocketClient client,
        string scene,
        CancellationToken token)
    {
        IReadOnlyList<ObsExposedItem> found = await ObsSceneContent
            .FindExposedAsync(client, scene, token, includeHidden: true)
            .ConfigureAwait(false);
        return [.. found.Where(item => item.CanShow(Channel))];
    }

    private void Forget(IReadOnlyCollection<ObsHiddenItem> items)
    {
        _restore.Update(record => record.HiddenItems.Any(items.Contains)
            ? record with { HiddenItems = [.. record.HiddenItems.Except(items)] }
            : record);
    }

    private bool IsHiddenForOther(ObsHiddenItem hidden) =>
        _restore.Current.HiddenItems.Any(item => item.Channel != Channel && item.IsSameItem(hidden));

    private bool IsProtected(ObsExposedItem found) => !_keepVisible.Contains(found.Item.SourceName);

    private static bool IsVisible(ObsExposedItem found) => found.Item.IsEnabled;

    private ObsHiddenItem ToHiddenItem(ObsExposedItem found) =>
        new(found.Container, found.ContainerIsGroup, found.Item.Id, found.Item.SourceName, Channel);

    private string Detail(string code) => ObsDetailCodes.For(Channel, code);

    private ProtectionChannelObservation Unknown(string code) => ProtectionChannelObservation.Unknown(Detail(code));
}
