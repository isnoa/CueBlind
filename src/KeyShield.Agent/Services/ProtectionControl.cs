using KeyShield.Agent.Logging;
using KeyShield.Agent.Modules.Obs;
using KeyShield.Agent.Providers;
using KeyShield.Agent.Settings;
using KeyShield.Contracts.Policy;
using KeyShield.Contracts.Protection;

namespace KeyShield.Agent.Services;

/// <summary>What the user is told about a shortcut or automatic protection.</summary>
/// <param name="Channels">The channels that were changed; empty when no target is set up.</param>
/// <param name="Status">The checked result, or null while it is being applied.</param>
/// <param name="IsReminder">A sensitive page is open and nothing was changed, because automatic protection is off.</param>
/// <param name="IsRelease">Automatic protection ended because the user left the page.</param>
public sealed record ProtectionNotice(
    IReadOnlyList<MediaChannel> Channels,
    ProtectionStatus? Status,
    bool IsReminder = false,
    bool IsRelease = false);

/// <summary>
/// The only way to turn protection on or off: for the popup, the shortcut and, unless the user turned it
/// off in the Agent, for sensitive pages. Only allowlisted targets are used, and automatic protection is only
/// ended automatically when the user did not touch that channel.
/// </summary>
public sealed class ProtectionControl : IDisposable
{
    // Bridges a short loss of the connection or a reload of the extension. The extension itself waits for the
    // next step of a login before it reports a page as left.
    private static readonly TimeSpan DefaultReleaseDelay = TimeSpan.FromMilliseconds(300);

    // How often the extension repeats the report of an open page (REPEAT_REPORT_MS in background.js).
    private static readonly TimeSpan DefaultRepeatInterval = TimeSpan.FromSeconds(5);

    // After this many missing reports the page is gone: Chrome was ended without a chance to report it.
    private const int MissedReports = 3;

    // How often it is checked whether a full-screen program hides the open pages.
    private static readonly TimeSpan CoverCheckInterval = TimeSpan.FromMilliseconds(100);

    // Stands for the pages from before a restart, and for a release that waits for OBS. A real report replaces it.
    private const string WaitingPage = "waiting";

    private readonly IPolicyExecutionService _policy;
    private readonly ProtectionProviderCoordinator _coordinator;
    private readonly ISafeAgentLogger _logger;
    private readonly PreferencesStore? _preferences;
    private readonly TimeSpan _releaseDelay;
    private readonly Func<bool> _isObsRunning;
    private readonly TimeSpan _repeatInterval;

    private readonly CancellationTokenSource _stop = new();

    // One shortcut or automatic change at a time. Popup requests wait only for a change of the same channel.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // One change of a channel at a time, so that the last choice is also what OBS does in the end.
    private readonly Dictionary<MediaChannel, SemaphoreSlim> _changes = new()
    {
        [MediaChannel.Audio] = new SemaphoreSlim(1, 1),
        [MediaChannel.Video] = new SemaphoreSlim(1, 1),
    };

    private readonly object _sync = new();
    private readonly HashSet<MediaChannel> _automatic;
    private readonly AutomaticProtectionStore? _automaticStore;
    private readonly HashSet<MediaChannel> _chosenByUser = [];

    // Turned on automatically, but not confirmed yet.
    private readonly HashSet<MediaChannel> _unconfirmed = [];
    private bool _failureShown;

    // The open sensitive pages by origin.
    private readonly Dictionary<string, OpenPage> _pages = new(StringComparer.Ordinal);
    private int _reportCount;
    private readonly Func<bool> _isBrowserCovered;
    private bool _isWatchingCover;

    // The open pages are hidden, so protection ended although the extension still reports them.
    private bool _isCovered;

    public ProtectionControl(
        IPolicyExecutionService policy,
        ProtectionProviderCoordinator coordinator,
        ISafeAgentLogger logger,
        PreferencesStore? preferences = null,
        TimeSpan? releaseDelay = null,
        Func<bool>? isObsRunning = null,
        TimeSpan? repeatInterval = null,
        AutomaticProtectionStore? automaticStore = null,
        Func<bool>? isBrowserCovered = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(logger);
        _policy = policy;
        _coordinator = coordinator;
        _logger = logger;
        _preferences = preferences;
        _releaseDelay = releaseDelay ?? DefaultReleaseDelay;
        _isObsRunning = isObsRunning ?? ObsProcess.IsRunning;
        _repeatInterval = repeatInterval ?? DefaultRepeatInterval;
        _automaticStore = automaticStore;
        _isBrowserCovered = isBrowserCovered ?? BrowserCover.IsBrowserCovered;
        _automatic = [.. automaticStore?.Load() ?? []];
        if (_automatic.Count > 0)
        {
            // An open page is reported again within this time.
            WaitForPages(_repeatInterval * MissedReports);
        }
    }

    /// <summary>Raised on any thread for the shortcut and automatic protection, not for the popup.</summary>
    public event Action<ProtectionNotice>? Notified;

    /// <summary>
    /// What <see cref="ToggleAsync"/> does next. A lost or unavailable protection is turned on again instead of off.
    /// </summary>
    public bool TogglesOn => !_policy.Policy.Allowlist.Targets.All(target => IsEnabled(target.Channel)
        && GetState(target.Channel) is not (ProtectionState.AttentionRequired or ProtectionState.Unavailable));

    /// <summary>Whether <see cref="TurnOffAsync"/> has something to turn off, even when part of it was lost.</summary>
    public bool IsAnyEnabled => _policy.Policy.Allowlist.Targets.Any(target => IsEnabled(target.Channel));

    /// <summary>
    /// Whether KeyShield can end for a moment, as for an update: nothing is protected and no sensitive page is open.
    /// </summary>
    public bool CanRestart
    {
        get
        {
            lock (_sync)
            {
                return !_policy.Policy.AudioProtectionEnabled
                    && !_policy.Policy.VideoProtectionEnabled
                    && _pages.Count == 0;
            }
        }
    }

    /// <summary>Applies the user's choice for one allowlisted target and returns the checked status.</summary>
    public Task<ProtectionStatus> SetAsync(
        ProtectionTarget target,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            if (_automatic.Remove(target.Channel))
            {
                _automaticStore?.Save(_automatic);
            }

            _unconfirmed.Remove(target.Channel);
            if (_pages.Count > 0)
            {
                _chosenByUser.Add(target.Channel);
            }
        }

        return ApplyAsync(target, enabled, cancellationToken);
    }

    /// <summary>Turns everything on, or off when all of it is on already.</summary>
    public async Task ToggleAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            IReadOnlyList<ProtectionTarget> targets = _policy.Policy.Allowlist.Targets;
            bool enable = TogglesOn;
            await ChangeAsync(targets, target => SetAsync(target, enable)).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Turns off what is on, without turning a lost protection on again first.</summary>
    public async Task TurnOffAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ProtectionTarget[] targets =
                [.. _policy.Policy.Allowlist.Targets.Where(target => IsEnabled(target.Channel))];
            if (targets.Length > 0)
            {
                await ChangeAsync(targets, target => SetAsync(target, enabled: false)).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Handles what the extension reports about the visible pages of one site; no signal means that they were
    /// left. What the user turned off stays off on the open sites, but not on the next one. The extension repeats
    /// the report while the page is open, so that protection also starts when KeyShield or OBS is started later. Only reminds the user when they turned automatic protection off.
    /// </summary>
    public async Task HandleDetectionAsync(SensitiveContextDetection detection)
    {
        ArgumentNullException.ThrowIfNull(detection);
        string origin = detection.Origin ?? "";
        if (detection.Confidence == DetectionConfidence.None)
        {
            lock (_sync)
            {
                if (_pages.TryGetValue(origin, out OpenPage left))
                {
                    _pages[origin] = left with { Report = ++_reportCount };
                    _ = LeaveLaterAsync(origin, _reportCount, _releaseDelay);
                }
            }

            return;
        }

        if (_preferences is null)
        {
            return;
        }

        bool isNewVisit;
        lock (_sync)
        {
            long now = Environment.TickCount64;
            _pages.Remove(WaitingPage);
            isNewVisit = !_pages.TryGetValue(origin, out OpenPage page);
            // The check that the user starts in the popup is not repeated, so it never ends by itself.
            double intervals = isNewVisit ? 0 : (now - page.ReportedAt) / _repeatInterval.TotalMilliseconds;
            bool isRepeated = page.IsRepeated || intervals is > 0.8 and < 1.6;
            _pages[origin] = new OpenPage(++_reportCount, now, isRepeated);
            if (isRepeated)
            {
                _ = LeaveLaterAsync(origin, _reportCount, _repeatInterval * MissedReports);
            }

            if (isNewVisit)
            {
                _failureShown = false;
                _chosenByUser.Clear();
            }

            if (!_isWatchingCover)
            {
                _isWatchingCover = true;
                _ = WatchCoverAsync();
            }
        }

        if (_preferences.Current is { AutoProtectVideo: false, AutoProtectAudio: false })
        {
            // Once for each visit, and only while OBS is connected and shows or sends something.
            if (isNewVisit
                && !IsAnyEnabled
                && _policy.Policy.Allowlist.Targets.Any(target =>
                    GetState(target.Channel) == ProtectionState.AttentionRequired))
            {
                Notified?.Invoke(new ProtectionNotice([], _policy.Status, IsReminder: true));
            }

            return;
        }

        await ProtectPagesAsync(_preferences, isNewVisit).ConfigureAwait(false);
    }

    private async Task ProtectPagesAsync(PreferencesStore store, bool isNewVisit)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            AgentPreferences preferences = store.Current;
            var targets = new List<ProtectionTarget>();
            lock (_sync)
            {
                if (_isCovered)
                {
                    return; // Protected as soon as the user can see the page again.
                }

                foreach (ProtectionTarget target in _policy.Policy.Allowlist.Targets)
                {
                    bool wanted = target.Channel == MediaChannel.Audio
                        ? preferences.AutoProtectAudio
                        : preferences.AutoProtectVideo;
                    bool isEnabled = IsEnabled(target.Channel);
                    ProtectionState state = GetState(target.Channel);
                    if (!wanted
                        || _chosenByUser.Contains(target.Channel)
                        || (isEnabled && state == ProtectionState.Protected)
                        // Confirmed before on this page: the user changed it in OBS since then.
                        || (isEnabled && !isNewVisit && !_unconfirmed.Contains(target.Channel))
                        // Nothing to protect yet. The next report tries again.
                        || (state == ProtectionState.Unavailable && !_isObsRunning()))
                    {
                        continue;
                    }

                    targets.Add(target);
                    _unconfirmed.Add(target.Channel);
                    if (!isEnabled && _automatic.Add(target.Channel))
                    {
                        _automaticStore?.Save(_automatic);
                    }
                }
            }

            if (targets.Count > 0)
            {
                // Not tied to the browser connection: a closing browser must not interrupt protection.
                await ProtectAutomaticallyAsync(targets).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ProtectAutomaticallyAsync(IReadOnlyList<ProtectionTarget> targets)
    {
        MediaChannel[] channels = [.. targets.Select(target => target.Channel).Distinct().Order()];
        if (!_failureShown)
        {
            Notified?.Invoke(new ProtectionNotice(channels, null));
        }

        await Task.WhenAll(targets.Select(target => ApplyAsync(target, enabled: true, CancellationToken.None)))
            .ConfigureAwait(false);
        lock (_sync)
        {
            _unconfirmed.RemoveWhere(channel => GetState(channel) == ProtectionState.Protected);
        }

        // A failure is shown once for each visit, not again with every report.
        bool isProtected = channels.All(channel => GetState(channel) == ProtectionState.Protected);
        if (isProtected || !_failureShown)
        {
            _failureShown = !isProtected;
            Notified?.Invoke(new ProtectionNotice(channels, _policy.Status));
        }
    }

    /// <summary>Leaves OBS as it is, so closing KeyShield never exposes the camera or microphone.</summary>
    public void Dispose()
    {
        _stop.Cancel();
    }

    private void WaitForPages(TimeSpan delay)
    {
        _pages[WaitingPage] = new OpenPage(++_reportCount, Environment.TickCount64, IsRepeated: true);
        _ = LeaveLaterAsync(WaitingPage, _reportCount, delay);
    }

    private async Task LeaveLaterAsync(string origin, int report, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
            await _gate.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            lock (_sync)
            {
                if (!_pages.TryGetValue(origin, out OpenPage page) || page.Report != report)
                {
                    return; // Reported again meanwhile, for example by the next step of the login.
                }

                _pages.Remove(origin);
                // A page whose reports ended before they were repeated does not keep protection on either.
                long oldest = Environment.TickCount64 - (long)(_repeatInterval * MissedReports).TotalMilliseconds;
                foreach (string lost in _pages.Where(open => open.Value.ReportedAt < oldest).Select(open => open.Key).ToArray())
                {
                    _pages.Remove(lost);
                }

                if (_pages.Count > 0)
                {
                    return;
                }
            }

            if (!await ReleaseAsync(isCovered: false).ConfigureAwait(false))
            {
                lock (_sync)
                {
                    WaitForPages(_repeatInterval);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Nobody awaits this. Protection stays on and the status shows it.
            _logger.Error(SafeLogEvents.PipeRequestProviderFailed, ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs while a sensitive page is open. A program in full screen that hides Chrome counts as leaving the page,
    /// and showing Chrome again as opening it.
    /// </summary>
    private async Task WatchCoverAsync()
    {
        long? coveredSince = null;
        while (true)
        {
            try
            {
                await Task.Delay(CoverCheckInterval, _stop.Token).ConfigureAwait(false);
                bool wasCovered;
                lock (_sync)
                {
                    if (_pages.Count == 0)
                    {
                        _isCovered = false;
                        _isWatchingCover = false;
                        return;
                    }

                    wasCovered = _isCovered;
                }

                if (_preferences is not { Current.AutoRelease: true } || !_isBrowserCovered())
                {
                    coveredSince = null;
                    if (wasCovered)
                    {
                        lock (_sync)
                        {
                            _isCovered = false;
                            _failureShown = false;
                            _chosenByUser.Clear();
                        }

                        await ProtectPagesAsync(_preferences!, isNewVisit: true).ConfigureAwait(false);
                    }

                    continue;
                }

                coveredSince ??= Environment.TickCount64;
                if (wasCovered || Environment.TickCount64 - coveredSince < _releaseDelay.TotalMilliseconds)
                {
                    continue;
                }

                await _gate.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    // Tried again with the next check while OBS cannot be reached.
                    await ReleaseAsync(isCovered: true).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Nobody awaits this. The status shows what is on, and the next check tries again.
                _logger.Error(SafeLogEvents.PipeRequestProviderFailed, ex);
            }
        }
    }

    /// <summary>Ends automatic protection. Returns false when OBS cannot be reached to undo it.</summary>
    private async Task<bool> ReleaseAsync(bool isCovered)
    {
        ProtectionTarget[] targets;
        lock (_sync)
        {
            targets = _preferences is { Current.AutoRelease: true }
                ? [.. _policy.Policy.Allowlist.Targets.Where(target =>
                    _automatic.Contains(target.Channel) && IsEnabled(target.Channel))]
                : [];
            if (targets.Any(target => GetState(target.Channel) == ProtectionState.Unavailable))
            {
                // OBS keeps what was hidden or muted while it is closed, so this has to be undone when it runs.
                return false;
            }

            _chosenByUser.Clear();
            _unconfirmed.Clear();
            _automatic.Clear();
            _automaticStore?.Save(_automatic);
            _isCovered = isCovered;
        }

        if (targets.Length > 0)
        {
            await ChangeAsync(targets, target => ApplyAsync(target, enabled: false, _stop.Token), isRelease: true)
                .ConfigureAwait(false);
        }

        return true;
    }

    private async Task ChangeAsync(
        IReadOnlyList<ProtectionTarget> targets,
        Func<ProtectionTarget, Task<ProtectionStatus>> change,
        bool isRelease = false)
    {
        MediaChannel[] channels = [.. targets.Select(target => target.Channel).Distinct().Order()];
        if (channels.Length > 0)
        {
            Notified?.Invoke(new ProtectionNotice(channels, null, IsRelease: isRelease));
        }

        await Task.WhenAll(targets.Select(change)).ConfigureAwait(false);
        Notified?.Invoke(new ProtectionNotice(channels, _policy.Status, IsRelease: isRelease));
    }

    private async Task<ProtectionStatus> ApplyAsync(
        ProtectionTarget target,
        bool enabled,
        CancellationToken cancellationToken)
    {
        SemaphoreSlim change = _changes[target.Channel];
        await change.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ApplyLockedAsync(target, enabled, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            change.Release();
        }
    }

    private async Task<ProtectionStatus> ApplyLockedAsync(
        ProtectionTarget target,
        bool enabled,
        CancellationToken cancellationToken)
    {
        _policy.SetChannelSelection(target.Channel, enabled);
        ProtectionStatus status;
        try
        {
            await _coordinator.RecoverQuarantinedChannelAsync(target.Channel, cancellationToken)
                .ConfigureAwait(false);
            status = await _coordinator.ApplyAsync(target.Channel, target, enabled, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException
            and not StackOverflowException
            and not AccessViolationException
            and not AppDomainUnloadedException)
        {
            _logger.Error(SafeLogEvents.PipeRequestProviderFailed, ex);
            status = CreateUnavailableStatus(ProtectionProviderDetailCodes.Unavailable);
        }

        _policy.RefreshStatus();
        return status;
    }

    private bool IsEnabled(MediaChannel channel)
    {
        return channel == MediaChannel.Audio
            ? _policy.Policy.AudioProtectionEnabled
            : _policy.Policy.VideoProtectionEnabled;
    }

    private ProtectionState GetState(MediaChannel channel)
    {
        return channel == MediaChannel.Audio ? _policy.Status.Audio.State : _policy.Status.Video.State;
    }

    internal static ProtectionStatus CreateUnavailableStatus(string detail)
    {
        return ProtectionStatus.Create(
            ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
            ProtectionObservation.Unconfirmed(ProtectionState.Unavailable),
            [detail]);
    }

    /// <param name="Report">Number of the last report.</param>
    /// <param name="IsRepeated">Whether the extension keeps reporting it, so that silence means that it is gone.</param>
    private readonly record struct OpenPage(int Report, long ReportedAt, bool IsRepeated);
}
