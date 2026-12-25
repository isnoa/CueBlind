using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using KeyShield.Agent.Logging;

namespace KeyShield.Agent.Services;

/// <summary>A published version that is newer than this one.</summary>
public sealed record AvailableUpdate(Version Version, Uri Address, string Sha256, long Size);

public enum UpdateStage
{
    NotChecked,
    Checking,
    CheckFailed,
    UpToDate,
    Available,

    /// <summary>Not installed, because protection is on or a sensitive page is open.</summary>
    Blocked,
    Downloading,
    Installing,

    /// <summary>The download was incomplete or changed, or the setup did not finish.</summary>
    Failed,
}

/// <param name="Percent">Progress of the download.</param>
public sealed record UpdateStatus(UpdateStage Stage, AvailableUpdate? Update = null, int Percent = 0);

/// <summary>
/// Looks for a newer version in the GitHub releases of KeyShield and installs it when the user asks for it.
/// It sends nothing about the user, and never installs by itself: that ends KeyShield for a few seconds.
/// </summary>
public sealed partial class UpdateService : IDisposable
{
    public const string ReleasesPage = "https://github.com/isnoa/KeyShield/releases/";

    private const string LatestRelease = "https://api.github.com/repos/isnoa/KeyShield/releases/latest";
    private const long MaxSetupSize = 300 * 1024 * 1024;
    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(3);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    private readonly ProtectionControl _control;
    private readonly ISafeAgentLogger _logger;
    private readonly string _folder;
    private readonly HttpClient _client;
    private readonly Func<string, Task> _runSetup;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="folder">Where the setup is kept until it was run.</param>
    /// <param name="runSetup">Runs the setup, which ends this process when it works.</param>
    public UpdateService(
        ProtectionControl control,
        ISafeAgentLogger logger,
        string folder,
        Version? current = null,
        HttpMessageHandler? handler = null,
        Func<string, Task>? runSetup = null)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        _control = control;
        _logger = logger;
        _folder = folder;
        Current = current ?? ReadCurrentVersion();
        _runSetup = runSetup ?? RunSetupAsync;
        _client = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        // GitHub refuses requests without a name.
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KeyShield", null));
    }

    /// <summary>Raised on any thread.</summary>
    public event Action? Changed;

    public Version Current { get; }

    public UpdateStatus Status { get; private set; } = new(UpdateStage.NotChecked);

    /// <summary>Checks soon after the start and then again and again, until KeyShield ends.</summary>
    public void Start() => _ = CheckRegularlyAsync();

    public async Task CheckAsync()
    {
        // While a check or an installation runs, another one changes nothing.
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            AvailableUpdate? known = Status.Update;
            Set(new UpdateStatus(UpdateStage.Checking, known));
            try
            {
                AvailableUpdate latest = await ReadLatestAsync().ConfigureAwait(false);
                Set(latest.Version > Current
                    ? new UpdateStatus(UpdateStage.Available, latest)
                    : new UpdateStatus(UpdateStage.UpToDate));
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                _logger.Error(SafeLogEvents.UpdateCheckFailed, ex);
                // What was found before is still there.
                Set(known is null
                    ? new UpdateStatus(UpdateStage.CheckFailed)
                    : new UpdateStatus(UpdateStage.Available, known));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Downloads and checks the setup, and runs it. Only for an explicit action of the user.</summary>
    public async Task InstallAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (Status.Update is not { } update)
            {
                return;
            }

            if (!_control.CanRestart)
            {
                Set(new UpdateStatus(UpdateStage.Blocked, update));
                return;
            }

            try
            {
                string setup = await DownloadAsync(update).ConfigureAwait(false);
                // The user can open a login page during the download.
                if (!_control.CanRestart)
                {
                    Set(new UpdateStatus(UpdateStage.Blocked, update));
                    return;
                }

                _logger.Info(SafeLogEvents.UpdateInstalling);
                Set(new UpdateStatus(UpdateStage.Installing, update));
                await _runSetup(setup).ConfigureAwait(false);
                // The setup ends KeyShield before it changes anything, so it did not get that far.
                Set(new UpdateStatus(UpdateStage.Failed, update));
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                _logger.Error(SafeLogEvents.UpdateFailed, ex);
                Set(new UpdateStatus(UpdateStage.Failed, update));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _client.Dispose();
    }

    /// <summary>Accepts only a release that looks exactly like the ones KeyShield publishes.</summary>
    internal static AvailableUpdate ParseRelease(JsonElement release)
    {
        try
        {
            string tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!TagPattern().IsMatch(tag) || !Version.TryParse(tag[1..], out Version? version))
            {
                throw new InvalidDataException("Unexpected release.");
            }

            string name = $"KeyShield-Setup-{version}.exe";
            JsonElement asset = release.GetProperty("assets").EnumerateArray()
                .Single(candidate => candidate.GetProperty("name").GetString() == name);
            string digest = asset.GetProperty("digest").GetString() ?? "";
            long size = asset.GetProperty("size").GetInt64();
            string address = $"{ReleasesPage}download/{tag}/{name}";
            if (!DigestPattern().IsMatch(digest)
                || size is <= 0 or > MaxSetupSize
                || asset.GetProperty("browser_download_url").GetString() != address)
            {
                throw new InvalidDataException("Unexpected release.");
            }

            return new AvailableUpdate(version, new Uri(address), digest["sha256:".Length..], size);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Unexpected release.", ex);
        }
    }

    private async Task CheckRegularlyAsync()
    {
        try
        {
            await Task.Delay(FirstCheck, _stop.Token).ConfigureAwait(false);
            DeleteOldSetups();
            while (true)
            {
                await CheckAsync().ConfigureAwait(false);
                await Task.Delay(CheckInterval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    private async Task<AvailableUpdate> ReadLatestAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(CheckTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using HttpResponseMessage response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream content = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using JsonDocument release = await JsonDocument
            .ParseAsync(content, cancellationToken: timeout.Token)
            .ConfigureAwait(false);
        return ParseRelease(release.RootElement);
    }

    private async Task<string> DownloadAsync(AvailableUpdate update)
    {
        Set(new UpdateStatus(UpdateStage.Downloading, update));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(DownloadTimeout);
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, $"KeyShield-Setup-{update.Version}.exe");
        try
        {
            using HttpResponseMessage response = await _client
                .GetAsync(update.Address, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream content = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                long received = 0;
                int read;
                while ((read = await content.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > update.Size)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    int percent = (int)(received * 100 / update.Size);
                    if (percent != Status.Percent)
                    {
                        Set(new UpdateStatus(UpdateStage.Downloading, update, percent));
                    }
                }

                if (received != update.Size
                    || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), update.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The download is not the published file.");
                }
            }

            return path;
        }
        catch
        {
            // Never leave a setup behind that was not checked.
            DeleteOldSetups();
            throw;
        }
    }

    private static async Task RunSetupAsync(string path)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        // Shows only the progress. The setup closes KeyShield and starts the new version.
        foreach (string argument in new[] { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RELAUNCH=1" })
        {
            start.ArgumentList.Add(argument);
        }

        using Process setup = Process.Start(start) ?? throw new InvalidOperationException("The setup did not start.");
        await setup.WaitForExitAsync().ConfigureAwait(false);
    }

    private void DeleteOldSetups()
    {
        try
        {
            if (Directory.Exists(_folder))
            {
                foreach (string setup in Directory.GetFiles(_folder, "KeyShield-Setup-*.exe"))
                {
                    File.Delete(setup);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still running, just after an update. The next start deletes it.
        }
    }

    private void Set(UpdateStatus status)
    {
        Status = status;
        Changed?.Invoke();
    }

    /// <summary>Only the build script sets the file version. A build without it is 1.0.0.</summary>
    private static Version ReadCurrentVersion()
    {
        string? text = typeof(UpdateService).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        return Version.TryParse(text, out Version? version)
            ? new Version(version.Major, version.Minor, Math.Max(version.Build, 0))
            : new Version(int.MaxValue, 0, 0);
    }

    private static bool IsExpected(Exception exception) => exception is HttpRequestException
        or IOException
        or InvalidDataException
        or JsonException
        or OperationCanceledException
        or UnauthorizedAccessException
        or ObjectDisposedException
        or InvalidOperationException
        or System.ComponentModel.Win32Exception;

    [GeneratedRegex(@"^v\d{1,5}\.\d{1,5}\.\d{1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();
}
