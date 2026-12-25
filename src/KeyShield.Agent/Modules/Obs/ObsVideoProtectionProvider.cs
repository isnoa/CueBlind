using KeyShield.Agent.Providers;
using KeyShield.Agent.Services;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Modules.Obs;

/// <summary>
/// Protects the OBS program output in the way the user chose: by switching to a scene prepared without
/// the camera, or by hiding the cameras and captures of the current scene. Protected is reported only
/// after OBS confirms that the transition has finished and that nothing visible can show the camera.
/// Other routes, such as an app that opens the camera directly, are not covered.
/// </summary>
public sealed class ObsVideoProtectionProvider : ObsProtectionProvider
{
    public const string TargetMediaPath = "obs.program_scene";

    // Leaves time for the last checks after waiting for a transition.
    private static readonly TimeSpan TransitionReserve = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan TransitionPollInterval = TimeSpan.FromMilliseconds(40);

    private readonly ObsRestoreStore _restore;
    private int _port;
    private ObsVideoMethod _method;
    private string _privacyScene = "";
    private IReadOnlyList<string> _keepVisible = [];
    private string? _previousScene;

    public ObsVideoProtectionProvider(
        ObsSettingsStore settings,
        IObsCredentialStore credentials,
        ObsRestoreStore restore)
        : base(
            settings,
            credentials,
            TargetMediaPath,
            UnavailableProtectionStatusProvider.VideoNotConfiguredDetail,
            ObsChanges.Program)
    {
        ArgumentNullException.ThrowIfNull(restore);
        _restore = restore;
    }

    public override MediaChannel Channel => MediaChannel.Video;

    public override string ProviderId => "obs_program_video";

    protected override bool TryUseSettings(ObsSettings settings)
    {
        _method = settings.VideoMethod;
        _keepVisible = settings.KeepVisible;
        _restore.UsePort(settings.Port);
        if (_port != settings.Port)
        {
            _port = settings.Port;
            _privacyScene = settings.PrivacyScene;
            _previousScene = _restore.Current.PreviousScene;
        }
        else if (_privacyScene != settings.PrivacyScene)
        {
            _privacyScene = settings.PrivacyScene;
            RememberScene(null);
        }

        return true;
    }

    protected override async Task<ProtectionChannelObservation> QueryAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        string scene = await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false);
        if (_method == ObsVideoMethod.SwitchScene && scene != _privacyScene)
        {
            return await DescribeInactiveAsync(client, token).ConfigureAwait(false);
        }

        if (_method == ObsVideoMethod.HideSources)
        {
            IReadOnlyList<ObsExposedItem> visible = await ObsSceneContent
                .FindExposedAsync(client, scene, token)
                .ConfigureAwait(false);
            // The user showed them again. If they are hidden later, that is the user's choice.
            Forget([.. visible.Select(ToHiddenItem)]);
            if (visible.Any(IsProtected))
            {
                return Inactive(ObsDetailCodes.SourceVisible);
            }
        }

        // In these two cases OBS may be running a transition that the cursor below does not describe.
        if (await client.GetStudioModeEnabledAsync(token).ConfigureAwait(false))
        {
            return ProtectionChannelObservation.Unknown(ObsDetailCodes.StudioModeUnsupported);
        }

        if (await client.HasTransitionOverrideAsync(scene, token).ConfigureAwait(false))
        {
            return ProtectionChannelObservation.Unknown(ObsDetailCodes.TransitionOverrideUnsupported);
        }

        // The previous scene stays visible until the transition ends.
        if (!await WaitForTransitionEndAsync(client, budget, token).ConfigureAwait(false))
        {
            return ProtectionChannelObservation.Unknown(ObsDetailCodes.TransitionInProgress);
        }

        if (_method == ObsVideoMethod.HideSources)
        {
            // The scene checked above must still be the one on the air.
            return await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false) == scene
                ? await ConfirmAsync(client, scene, ObsDetailCodes.SourcesHidden, token).ConfigureAwait(false)
                : ProtectionChannelObservation.Unknown(ObsDetailCodes.TransitionInProgress);
        }

        string? problem = await ObsSceneContent
            .FindPrivacySceneProblemAsync(client, _privacyScene, _keepVisible, token)
            .ConfigureAwait(false);
        if (problem is not null)
        {
            return problem == ObsDetailCodes.PrivacySceneHasCamera
                ? ProtectionChannelObservation.AttentionRequired(problem)
                : ProtectionChannelObservation.Unknown(problem);
        }

        if (await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false) != _privacyScene)
        {
            return await DescribeInactiveAsync(client, token).ConfigureAwait(false);
        }

        return await ConfirmAsync(client, _privacyScene, ObsDetailCodes.ProgramSceneVerified, token)
            .ConfigureAwait(false);
    }

    /// <summary>Also tells the user when a source that they excluded can still be seen.</summary>
    private async Task<ProtectionChannelObservation> ConfirmAsync(
        ObsWebSocketClient client,
        string scene,
        string detail,
        CancellationToken token)
    {
        if (_keepVisible.Count > 0)
        {
            IReadOnlyList<ObsExposedItem> visible = await ObsSceneContent
                .FindExposedAsync(client, scene, token)
                .ConfigureAwait(false);
            if (visible.Any(IsProtected))
            {
                return Inactive(ObsDetailCodes.SourceVisible); // Shown since the first check.
            }

            detail = visible.Count > 0 ? ObsDetailCodes.SourcesExcluded : detail;
        }

        return ProtectionChannelObservation.VerifiedProtected(
            ProtectionVerificationEvidence.Complete(detail),
            [detail]);
    }

    private async Task<ProtectionChannelObservation> DescribeInactiveAsync(
        ObsWebSocketClient client,
        CancellationToken token)
    {
        IReadOnlyList<string> scenes = await client.GetSceneNamesAsync(token).ConfigureAwait(false);
        return scenes.Contains(_privacyScene, StringComparer.Ordinal)
            ? Inactive(ObsDetailCodes.PrivacySceneInactive)
            : ProtectionChannelObservation.Unavailable(ObsDetailCodes.SceneNotFound);
    }

    protected override async Task<ProtectionApplyResult> EnableAsync(
        ObsWebSocketClient client,
        Budget budget,
        CancellationToken token)
    {
        string current = await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false);
        if (_method == ObsVideoMethod.HideSources)
        {
            ObsHiddenItem[] visible =
            [
                .. (await ObsSceneContent.FindExposedAsync(client, current, token).ConfigureAwait(false))
                    .Where(IsProtected)
                    .Select(ToHiddenItem),
            ];
            if (visible.Length > 0)
            {
                // Remember them first: OBS may hide them even when its answer never arrives.
                _restore.Update(record => record with { HiddenItems = [.. record.HiddenItems.Union(visible)] });
            }

            foreach (ObsHiddenItem item in visible)
            {
                await client
                    .SetSceneItemEnabledAsync(item.Container, item.Id, enabled: false, token)
                    .ConfigureAwait(false);
            }
        }
        else if (current != _privacyScene)
        {
            // Remember it first: OBS may switch even when its answer never arrives.
            RememberScene(current);
            await client.SetCurrentProgramSceneAsync(_privacyScene, token).ConfigureAwait(false);
        }

        // Gives longer transitions time to finish. The query afterwards decides the status.
        await WaitForTransitionEndAsync(client, budget, token).ConfigureAwait(false);
        return ProtectionApplyResult.Applied;
    }

    protected override async Task<ProtectionApplyResult> DisableAsync(
        ObsWebSocketClient client,
        CancellationToken token)
    {
        // Also after the user changed the method while sources were hidden.
        bool shownAgain = await ShowHiddenAsync(client, token).ConfigureAwait(false);
        string current = await client.GetCurrentProgramSceneAsync(token).ConfigureAwait(false);
        if (_method == ObsVideoMethod.HideSources)
        {
            // Never show what the user hid, or what KeyShield has no record of.
            return !shownAgain && await HasOnlyHiddenItemsAsync(client, current, token).ConfigureAwait(false)
                ? ProtectionApplyResult.Rejected(ObsDetailCodes.SourcesLeftHidden)
                : ProtectionApplyResult.Applied;
        }

        if (current != _privacyScene)
        {
            // The user already left the privacy scene; there is nothing to return to.
            _restore.Update(record => record.PreviousScene is null ? record : record with { PreviousScene = null });
            return ProtectionApplyResult.Applied;
        }

        if (_previousScene is null)
        {
            // Never guess which scene to show; it could contain the camera.
            return ProtectionApplyResult.Rejected(ObsDetailCodes.PreviousSceneUnknown);
        }

        await client.SetCurrentProgramSceneAsync(_previousScene, token).ConfigureAwait(false);
        // Kept only until KeyShield is closed: a scene from an earlier day would be a guess.
        _restore.Update(record => record with { PreviousScene = null });
        return ProtectionApplyResult.Applied;
    }

    /// <summary>Shows the items KeyShield hid, also in scenes that are no longer active.</summary>
    private async Task<bool> ShowHiddenAsync(ObsWebSocketClient client, CancellationToken token)
    {
        bool shownAgain = false;
        foreach (var container in _restore.Current.HiddenItems.GroupBy(hidden => (hidden.Container, hidden.IsGroup)))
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
                if (items.Any(item => item.Id == hidden.Id && item.SourceName == hidden.SourceName && !item.IsEnabled))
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
            .. (await ObsSceneContent
                .FindExposedAsync(client, scene, token, includeHidden: true)
                .ConfigureAwait(false)).Where(IsProtected),
        ];
        return items.Length > 0 && items.All(found => !found.Item.IsEnabled);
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

    private void RememberScene(string? scene)
    {
        _previousScene = scene;
        _restore.Update(record => record.PreviousScene == scene ? record : record with { PreviousScene = scene });
    }

    private void Forget(IReadOnlyCollection<ObsHiddenItem> items)
    {
        _restore.Update(record => record.HiddenItems.Any(items.Contains)
            ? record with { HiddenItems = [.. record.HiddenItems.Except(items)] }
            : record);
    }

    private bool IsProtected(ObsExposedItem found) => !_keepVisible.Contains(found.Item.SourceName);

    private static ObsHiddenItem ToHiddenItem(ObsExposedItem found) =>
        new(found.Container, found.ContainerIsGroup, found.Item.Id, found.Item.SourceName);
}
