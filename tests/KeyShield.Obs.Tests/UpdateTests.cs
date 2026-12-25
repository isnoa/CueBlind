using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Controls;
using KeyShield.Agent;
using KeyShield.Agent.Logging;
using KeyShield.Agent.Services;
using KeyShield.Agent.UI;
using Microsoft.Extensions.DependencyInjection;
using static KeyShield.Obs.Tests.ControlTests;
using static KeyShield.Obs.Tests.Program;

namespace KeyShield.Obs.Tests;

/// <summary>Updates from the GitHub releases, without the network and without a real setup.</summary>
internal static class UpdateTests
{
    private const string Setup = "KeyShield-Setup-1.2.0.exe";
    private static readonly byte[] SetupContent = Encoding.UTF8.GetBytes(new string('x', 300_000));

    public static IEnumerable<(string Name, Func<Task> Run)> GetTests()
    {
        yield return (nameof(Update_IsFoundAndInstalledOnlyWhenAsked), Update_IsFoundAndInstalledOnlyWhenAsked);
        yield return (nameof(Update_IsOfferedNextToTheClock), Update_IsOfferedNextToTheClock);
        yield return (nameof(Update_NeverInterruptsProtection), Update_NeverInterruptsProtection);
        yield return (nameof(Update_RunsOnlyThePublishedFile), Update_RunsOnlyThePublishedFile);
        yield return (nameof(Update_AcceptsOnlyTheOwnReleases), Update_AcceptsOnlyTheOwnReleases);
    }

    private static async Task Update_IsFoundAndInstalledOnlyWhenAsked()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        var server = new Releases();
        var setups = new List<string>();
        using UpdateService updates = Create(host, server, setups);
        var view = new UpdateViewModel(updates);
        AssertTrue(!view.HasUpdate, "nothing is known at first");

        await updates.CheckAsync();
        AssertEqual(UpdateStage.Available, updates.Status.Stage, "found");
        AssertTrue(view is { HasUpdate: true, CanInstall: true, Title: "새 버전 1.2.0" }, "offered in the window");
        AssertEqual(1, server.Requests.Count, "nothing is downloaded before the user asks");
        AssertEqual("KeyShield", server.UserAgent, "says nothing about the user or the computer");

        await updates.InstallAsync();
        AssertEqual(1, setups.Count, "the setup ran once");
        AssertEqual(Setup, Path.GetFileName(setups[0]), "the published name");
        AssertEqual(UpdateStage.Failed, updates.Status.Stage, "still running afterwards means that it did not work");
        AssertTrue(view.CanInstall, "can be tried again");

        server.IsOffline = true;
        await updates.CheckAsync();
        AssertEqual(UpdateStage.Available, updates.Status.Stage, "stays known without a connection");

        using UpdateService same = Create(host, new Releases(), setups, new Version(1, 2, 0));
        await same.CheckAsync();
        AssertEqual(UpdateStage.UpToDate, same.Status.Stage, "same version");
        using UpdateService newer = Create(host, new Releases(), setups, new Version(1, 10, 0));
        await newer.CheckAsync();
        AssertEqual(UpdateStage.UpToDate, newer.Status.Stage, "never an older version, and compared as numbers");
        await newer.InstallAsync();
        AssertEqual(1, setups.Count, "nothing to install");
        using UpdateService offline = Create(host, new Releases { IsOffline = true }, setups);
        await offline.CheckAsync();
        AssertEqual(UpdateStage.CheckFailed, offline.Status.Stage, "said when it could not be checked");
    }

    private static async Task Update_IsOfferedNextToTheClock()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        var setups = new List<string>();
        using UpdateService updates = Create(host, new Releases(), setups);
        await ResidentTests.RunOnUiThreadAsync(async () =>
        {
            using var tray = new TrayController(
                host.Services.GetRequiredService<ProtectionControl>(),
                host.Policy,
                host.Services.GetRequiredService<ShortcutController>(),
                updates);
            AssertTrue(tray.Start(host.Services.GetRequiredService<MainWindow>(), () => { }), "Windows accepted the icon");
            AssertEqual(0, Offers(tray).Length, "nothing to offer");
            await updates.CheckAsync();
            MenuItem offer = Offers(tray).Single();
            offer.RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
            await WaitAsync(() => setups.Count == 1, "installed from the menu");
        });

        static MenuItem[] Offers(TrayController tray) => [.. tray.CreateMenu().Items.OfType<MenuItem>()
            .Where(item => (string)item.Header == "1.2.0 버전으로 업데이트(_U)")];
    }

    private static async Task Update_NeverInterruptsProtection()
    {
        await using var server = new MockObsServer();
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        await host.Setup.SaveAsync(server.Port, MockObsServer.Password, "Privacy", muteMicrophones: true);
        var releases = new Releases();
        var setups = new List<string>();
        using UpdateService updates = Create(host, releases, setups);
        await updates.CheckAsync();

        await host.SetVideoAsync(true);
        await updates.InstallAsync();
        AssertEqual(UpdateStage.Blocked, updates.Status.Stage, "refused while protection is on");
        AssertEqual(1, releases.Requests.Count, "not even downloaded");
        await host.SetVideoAsync(false);

        // A login page is opened during the download.
        ProtectionControl control = host.Services.GetRequiredService<ProtectionControl>();
        releases.OnDownload = () => control.HandleDetectionAsync(ControlTests.Page(sensitive: true));
        await updates.InstallAsync();
        AssertEqual(UpdateStage.Blocked, updates.Status.Stage, "refused while a sensitive page is open");
        AssertEqual(0, setups.Count, "never run");

        releases.OnDownload = () => Task.CompletedTask;
        await control.HandleDetectionAsync(ControlTests.Page(sensitive: false));
        await WaitAsync(() => control.CanRestart, "page left and protection ended");
        await updates.InstallAsync();
        AssertEqual(1, setups.Count, "possible again");
    }

    private static async Task Update_RunsOnlyThePublishedFile()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        byte[] changed = [.. SetupContent];
        changed[1000]++;
        foreach ((string name, byte[] content) in new[]
        {
            ("changed", changed),
            ("too short", SetupContent[..^1]),
            ("too long", [.. SetupContent, 0]),
        })
        {
            var setups = new List<string>();
            using UpdateService updates = Create(host, new Releases { Download = content }, setups);
            await updates.CheckAsync();
            await updates.InstallAsync();
            AssertEqual(UpdateStage.Failed, updates.Status.Stage, $"{name}: refused");
            AssertEqual(0, setups.Count, $"{name}: never run");
            AssertEqual(0, Directory.GetFiles(Folder(host)).Length, $"{name}: not kept");
        }
    }

    private static async Task Update_AcceptsOnlyTheOwnReleases()
    {
        await using var host = await ObsSetupTests.HostFixture.StartAsync();
        string valid = Releases.Describe(SetupContent);
        foreach (string text in new[]
        {
            valid.Replace("isnoa/KeyShield/releases/download", "someone/else/releases/download"),
            valid.Replace("https://github.com", "http://github.com"),
            valid.Replace("sha256:", "md5:"),
            valid.Replace("\"digest\"", "\"other\""),
            valid.Replace("\"v1.2.0\"", "\"v1.2.0/../9\""),
            valid.Replace("\"v1.2.0\"", "\"nightly\""),
            valid.Replace($"\"{Setup}\"", "\"other.exe\""),
            valid.Replace($"\"size\":{SetupContent.Length}", "\"size\":999999999999"),
            valid.Replace($"\"size\":{SetupContent.Length}", "\"size\":\"1\""),
            "[]",
            "not json",
        })
        {
            AssertTrue(text != valid, "the text was changed");
            using UpdateService updates = Create(host, new Releases { Text = text }, []);
            await updates.CheckAsync();
            AssertEqual(UpdateStage.CheckFailed, updates.Status.Stage, text);
        }
    }

    private static string Folder(ObsSetupTests.HostFixture host) => Path.Combine(host.Root, "Updates");

    private static UpdateService Create(
        ObsSetupTests.HostFixture host,
        Releases server,
        List<string> setups,
        Version? current = null) => new(
            host.Services.GetRequiredService<ProtectionControl>(),
            host.Services.GetRequiredService<ISafeAgentLogger>(),
            Folder(host),
            current ?? new Version(1, 1, 9),
            server,
            path =>
            {
                AssertTrue(File.ReadAllBytes(path).AsSpan().SequenceEqual(SetupContent), "complete when it runs");
                setups.Add(path);
                return Task.CompletedTask;
            });

    private sealed class Releases : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        public string? UserAgent { get; private set; }

        public bool IsOffline { get; set; }

        public byte[] Download { get; init; } = SetupContent;

        public string Text { get; init; } = Describe(SetupContent);

        public Func<Task> OnDownload { get; set; } = () => Task.CompletedTask;

        public static string Describe(byte[] setup) =>
            $$"""{"tag_name":"v1.2.0","assets":[{"name":"{{Setup}}","size":{{setup.Length}},"digest":"sha256:{{Convert.ToHexString(SHA256.HashData(setup)).ToLowerInvariant()}}","browser_download_url":"https://github.com/isnoa/KeyShield/releases/download/v1.2.0/{{Setup}}"}]}""";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            UserAgent = request.Headers.UserAgent.ToString();
            if (IsOffline)
            {
                throw new HttpRequestException("offline");
            }

            if (request.RequestUri!.Host == "api.github.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Text) };
            }

            await OnDownload();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Download) };
        }
    }
}
