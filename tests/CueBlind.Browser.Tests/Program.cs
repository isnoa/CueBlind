using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CueBlind.Contracts.Ipc;
using CueBlind.Contracts.Policy;
using CueBlind.Contracts.Protection;
using CueBlind.NativeHost;
using CueBlind.Transport;

namespace CueBlind.Browser.Tests;

internal static class Program
{
    private const string ExtensionId = "geademnohkliapiojhbpflfchfbnnjpl";
    private const string ExpectedOrigin = "chrome-extension://" + ExtensionId + "/";

    private static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            (nameof(ExtensionManifest_HasMv3AndMinimalNativeMessagingPermissions), ExtensionManifest_HasMv3AndMinimalNativeMessagingPermissions),
            (nameof(ExtensionScripts_KeepNativeMessagingInServiceWorkerAndAvoidSensitiveLogs), ExtensionScripts_KeepNativeMessagingInServiceWorkerAndAvoidSensitiveLogs),
            (nameof(NativeHostManifestTemplate_UsesPlaceholderAndExactExtensionOrigin), NativeHostManifestTemplate_UsesPlaceholderAndExactExtensionOrigin),
            (nameof(InstallScripts_UseHkcuRegistryAndGenerateValidManifest), InstallScripts_UseHkcuRegistryAndGenerateValidManifest),
            (nameof(Installer_RegistersTheHostOfItsOwnFolder), Installer_RegistersTheHostOfItsOwnFolder),
            (nameof(BackgroundBehavior_PassesNodeHarness), BackgroundBehavior_PassesNodeHarness),
            (nameof(NativeHostProcess_RejectsWrongOriginAndKeepsStdoutProtocolOnly), NativeHostProcess_RejectsWrongOriginAndKeepsStdoutProtocolOnly),
            (nameof(NativeHostProcess_AnswersAgentUnavailableWithVerifiedFrame), NativeHostProcess_AnswersAgentUnavailableWithVerifiedFrame),
        };

        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{tests.Length - failed} passed, {failed} failed, {tests.Length} total");
        return failed == 0 ? 0 : 1;
    }

    private static string RepoRoot
    {
        get
        {
            string root = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            AssertTrue(File.Exists(Path.Combine(root, "global.json")), "repository root detected");
            return root;
        }
    }

    private static string BrowserDirectory => Path.Combine(RepoRoot, "src", "CueBlind.Browser");

    private static Task ExtensionManifest_HasMv3AndMinimalNativeMessagingPermissions()
    {
        string manifestPath = Path.Combine(BrowserDirectory, "manifest.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = document.RootElement;

        AssertEqual(3, root.GetProperty("manifest_version").GetInt32(), "MV3 manifest");
        AssertTrue(root.GetProperty("name").GetString() is { Length: > 0 }, "extension name present");
        AssertTrue(root.GetProperty("version").GetString() is { Length: > 0 }, "extension version present");
        byte[] keyHash = SHA256.HashData(Convert.FromBase64String(root.GetProperty("key").GetString()!));
        AssertEqual(
            ExtensionId,
            string.Concat(Convert.ToHexString(keyHash, 0, 16).Select(digit => (char)('a' + Convert.ToInt32(digit.ToString(), 16)))),
            "the key gives the extension the same ID on every computer");
        AssertEqual(ExtensionId, CallerOriginValidator.AllowedExtensionId, "the NativeHost accepts this extension");
        AssertEqual("background.js", root.GetProperty("background").GetProperty("service_worker").GetString(), "service worker entry");
        AssertEqual("popup.html", root.GetProperty("action").GetProperty("default_popup").GetString(), "popup entry");
        foreach (JsonProperty icon in root.GetProperty("icons").EnumerateObject()
            .Concat(root.GetProperty("action").GetProperty("default_icon").EnumerateObject()))
        {
            // Chrome shows a grey letter when it cannot read the icon. A PNG has its width at byte 16.
            byte[] png = File.ReadAllBytes(Path.Combine(BrowserDirectory, icon.Value.GetString()!));
            AssertEqual(icon.Name, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)).ToString(), "icon size");
        }

        string[] permissions = root.GetProperty("permissions")
            .EnumerateArray()
            .Select(element => element.GetString() ?? string.Empty)
            .ToArray();
        AssertTrue(permissions.Contains("nativeMessaging"), "nativeMessaging permission present");
        AssertTrue(permissions.Contains("activeTab"), "activeTab permission present");
        AssertTrue(permissions.Contains("scripting"), "scripting permission present");
        AssertEqual(3, permissions.Length, "no extra permissions");
        AssertTrue(!root.TryGetProperty("host_permissions", out _), "no broad host_permissions");
        AssertTrue(
            root.GetProperty("optional_host_permissions").EnumerateArray().Select(element => element.GetString())
                .SequenceEqual(["http://*/*", "https://*/*"]),
            "web page access is optional: the user grants it in Chrome");
        AssertTrue(!root.TryGetProperty("content_scripts", out _), "no all-sites content script declaration");
        return Task.CompletedTask;
    }

    private static Task ExtensionScripts_KeepNativeMessagingInServiceWorkerAndAvoidSensitiveLogs()
    {
        string background = File.ReadAllText(Path.Combine(BrowserDirectory, "background.js"));
        string contentScript = string.Concat(new[] { "detect.js", "content-script.js", "page-watch.js" }
            .Select(name => File.ReadAllText(Path.Combine(BrowserDirectory, name))));
        string popup = File.ReadAllText(Path.Combine(BrowserDirectory, "popup.js"));
        string popupHtml = File.ReadAllText(Path.Combine(BrowserDirectory, "popup.html"));

        AssertTrue(background.Contains("\"com.cueblind.native_host\"", StringComparison.Ordinal), "background uses exact native host name");
        AssertTrue(background.Contains("connectNative", StringComparison.Ordinal), "background opens native messaging port");
        AssertTrue(background.Contains("sensitive_context.detected", StringComparison.Ordinal), "request type allowlisted");
        AssertTrue(background.Contains("protection.set", StringComparison.Ordinal), "protection set type present");
        AssertTrue(background.Contains("protection.status", StringComparison.Ordinal), "status response type present");
        AssertTrue(background.Contains("protocol.error", StringComparison.Ordinal), "protocol error response type present");
        AssertTrue(!contentScript.Contains("connectNative", StringComparison.Ordinal), "content script cannot call Native Host directly");
        AssertTrue(!popup.Contains("connectNative", StringComparison.Ordinal), "popup cannot call Native Host directly");
        AssertTrue(contentScript.Contains("content_script.detection", StringComparison.Ordinal), "content script reports through service worker");
        AssertTrue(!contentScript.Contains(".value", StringComparison.Ordinal), "content script does not read form values");
        AssertTrue(!contentScript.Contains("keydown", StringComparison.OrdinalIgnoreCase), "content script does not listen to key events");
        AssertTrue(!contentScript.Contains("keypress", StringComparison.OrdinalIgnoreCase), "content script does not listen to key events");
        AssertTrue(!contentScript.Contains("keyup", StringComparison.OrdinalIgnoreCase), "content script does not listen to key events");
        AssertTrue(!background.Contains("console.", StringComparison.Ordinal), "background does not log message content");
        AssertTrue(!contentScript.Contains("console.", StringComparison.Ordinal), "content script does not log page data");
        AssertTrue(!popup.Contains("console.", StringComparison.Ordinal), "popup does not log sensitive state");
        AssertTrue(popupHtml.Contains("src=\"popup.js\"", StringComparison.Ordinal), "popup uses external script");
        AssertTrue(File.Exists(Path.Combine(BrowserDirectory, "popup.css")), "popup style sheet exists");
        AssertTrue(!popupHtml.Contains("<style", StringComparison.OrdinalIgnoreCase), "popup has no inline style");
        AssertTrue(!popupHtml.Contains("<script>", StringComparison.OrdinalIgnoreCase), "popup has no inline script");
        AssertTrue(popup.Contains("PROTOCOL_ERROR_LABELS", StringComparison.Ordinal), "popup maps protocol errors to fixed labels");
        AssertTrue(popup.Contains("invalid_schema", StringComparison.Ordinal), "popup has invalid_schema guidance");
        string detailCodes = File.ReadAllText(Path.Combine(RepoRoot, "src", "CueBlind.Agent", "Modules", "Obs", "ObsDetailCodes.cs"));
        string[] obsCodes = Regex.Matches(detailCodes, "\"(obs_[a-z_]+)\"").Select(match => match.Groups[1].Value).ToArray();
        AssertTrue(obsCodes.Length > 20, "OBS detail codes found");
        foreach (string code in obsCodes)
        {
            AssertTrue(popup.Contains($" {code}: \"", StringComparison.Ordinal), $"popup explains {code}");
        }

        AssertTrue(popup.Contains("agent_unavailable", StringComparison.Ordinal), "popup distinguishes Agent unavailable");
        AssertTrue(popup.Contains("no_sensitive_signals", StringComparison.Ordinal), "popup handles no-signal notice");
        AssertTrue(popup.Contains("보호 중 (확인됨)", StringComparison.Ordinal), "popup distinguishes confirmed protection");
        AssertTrue(background.Contains("setDiagnostic", StringComparison.Ordinal), "background publishes staged diagnostics");
        AssertTrue(background.Contains("content_origin_mismatch", StringComparison.Ordinal), "origin mismatch diagnostic present");
        AssertTrue(background.Contains("native_response_received", StringComparison.Ordinal), "native response diagnostic present");
        AssertTrue(contentScript.Contains("content_script.failure", StringComparison.Ordinal), "content script reports fixed failure codes");
        AssertTrue(popup.Contains("DIAGNOSTIC_LABELS", StringComparison.Ordinal), "popup maps fixed diagnostic codes");
        AssertTrue(popupHtml.Contains("id=\"diagnostic\"", StringComparison.Ordinal), "popup exposes diagnostic status");
        AssertTrue(!popup.Contains("현재 페이지 확인 요청을 보냈습니다", StringComparison.Ordinal), "popup does not overwrite result with generic success text");
        return Task.CompletedTask;
    }

    private static Task NativeHostManifestTemplate_UsesPlaceholderAndExactExtensionOrigin()
    {
        string templatePath = Path.Combine(
            RepoRoot,
            "src",
            "CueBlind.NativeHost",
            "native-messaging",
            "com.cueblind.native_host.manifest.template.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(templatePath));
        JsonElement root = document.RootElement;

        AssertEqual("com.cueblind.native_host", root.GetProperty("name").GetString(), "manifest host name");
        AssertEqual("stdio", root.GetProperty("type").GetString(), "manifest type");
        AssertEqual("__NATIVE_HOST_EXE__", root.GetProperty("path").GetString(), "template has no fixed absolute path");

        string[] origins = root.GetProperty("allowed_origins")
            .EnumerateArray()
            .Select(element => element.GetString() ?? string.Empty)
            .ToArray();
        AssertEqual(1, origins.Length, "single allowed origin");
        AssertEqual(ExpectedOrigin, origins[0], "exact extension origin");
        AssertTrue(origins.All(origin => !origin.Contains('*')), "no wildcard allowed origin");
        return Task.CompletedTask;
    }

    private static Task Installer_RegistersTheHostOfItsOwnFolder()
    {
        using JsonDocument document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoRoot, "installer", "com.cueblind.native_host.json")));
        JsonElement root = document.RootElement;
        AssertEqual("com.cueblind.native_host", root.GetProperty("name").GetString(), "host name");
        AssertEqual("stdio", root.GetProperty("type").GetString(), "type");
        // Chrome resolves it against the folder of the manifest.
        AssertEqual("CueBlind.NativeHost.exe", root.GetProperty("path").GetString(), "relative path");
        AssertTrue(
            root.GetProperty("allowed_origins").EnumerateArray().Select(element => element.GetString()).SequenceEqual([ExpectedOrigin]),
            "exact origin only");

        string script = File.ReadAllText(Path.Combine(RepoRoot, "installer", "CueBlind.iss"));
        AssertTrue(script.Contains("PrivilegesRequired=lowest", StringComparison.Ordinal), "no administrator rights");
        AssertTrue(!script.Contains("HKLM", StringComparison.Ordinal), "current user only");
        return Task.CompletedTask;
    }

    private static async Task InstallScripts_UseHkcuRegistryAndGenerateValidManifest()
    {
        string installScript = File.ReadAllText(Path.Combine(RepoRoot, "scripts", "install-native-messaging.ps1"));
        string uninstallScript = File.ReadAllText(Path.Combine(RepoRoot, "scripts", "uninstall-native-messaging.ps1"));

        AssertTrue(installScript.Contains("HKCU:\\Software\\Google\\Chrome\\NativeMessagingHosts", StringComparison.Ordinal), "install uses HKCU Chrome native messaging registry root");
        AssertTrue(installScript.Contains("com.cueblind.native_host", StringComparison.Ordinal), "install registers exact host name");
        AssertTrue(installScript.Contains(ExtensionId, StringComparison.Ordinal), "install uses verified extension ID");
        AssertTrue(installScript.Contains("CueBlind.Agent.exe", StringComparison.Ordinal), "install validates Agent executable placement");
        AssertTrue(installScript.Contains("CueBlind.NativeHost.exe", StringComparison.Ordinal), "install validates NativeHost executable name");
        AssertTrue(installScript.Contains("GenerateOnly", StringComparison.Ordinal), "install supports registry-free generation");
        AssertTrue(uninstallScript.Contains("Remove-Item", StringComparison.Ordinal), "uninstall removes registration");
        AssertTrue(uninstallScript.Contains("HKCU:\\Software\\Google\\Chrome\\NativeMessagingHosts", StringComparison.Ordinal), "uninstall targets HKCU registry root");

        string workspace = Path.Combine(
            Path.GetTempPath(),
            "CueBlind-Browser-Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            string fakeNativeHost = Path.Combine(workspace, "CueBlind.NativeHost.exe");
            string fakeAgent = Path.Combine(workspace, "CueBlind.Agent.exe");
            string generatedManifest = Path.Combine(workspace, "generated", "com.cueblind.native_host.manifest.json");
            await File.WriteAllTextAsync(fakeNativeHost, string.Empty);
            await File.WriteAllTextAsync(fakeAgent, string.Empty);

            ProcessResult result = await RunProcessAsync(
                "powershell.exe",
                [
                    "-NoProfile",
                    "-ExecutionPolicy", "Bypass",
                    "-File", Path.Combine(RepoRoot, "scripts", "install-native-messaging.ps1"),
                    "-NativeHostExe", fakeNativeHost,
                    "-ManifestPath", generatedManifest,
                    "-GenerateOnly",
                ],
                TimeSpan.FromSeconds(15));
            AssertEqual(0, result.ExitCode, "manifest generation succeeded: " + result.StandardError);
            AssertTrue(File.Exists(generatedManifest), "generated manifest exists");

            using JsonDocument generated = JsonDocument.Parse(File.ReadAllText(generatedManifest));
            JsonElement root = generated.RootElement;
            AssertEqual("com.cueblind.native_host", root.GetProperty("name").GetString(), "generated host name");
            AssertEqual("stdio", root.GetProperty("type").GetString(), "generated type");
            AssertEqual(
                Path.GetFullPath(fakeNativeHost),
                root.GetProperty("path").GetString(),
                "generated manifest uses actual executable path");
            string[] origins = root.GetProperty("allowed_origins")
                .EnumerateArray()
                .Select(element => element.GetString() ?? string.Empty)
                .ToArray();
            AssertTrue(origins.SequenceEqual([ExpectedOrigin]), "generated manifest uses exact origin only");
            AssertTrue(result.StandardOutput.Contains("HKCU registry was not modified", StringComparison.Ordinal), "GenerateOnly does not touch registry");
        }
        finally
        {
            try
            {
                Directory.Delete(workspace, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task BackgroundBehavior_PassesNodeHarness()
    {
        string harness = Path.Combine(RepoRoot, "tests", "CueBlind.Browser.Tests", "background.test.cjs");
        string background = Path.Combine(BrowserDirectory, "background.js");
        ProcessResult result = await RunProcessAsync(
            "node",
            [harness, background],
            TimeSpan.FromSeconds(20));
        Console.WriteLine(result.StandardOutput.TrimEnd());
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            Console.WriteLine(result.StandardError.TrimEnd());
        }

        AssertEqual(0, result.ExitCode, "Node behavior harness passed");
        AssertTrue(result.StandardOutput.Contains("34 passed, 0 failed", StringComparison.Ordinal), "all browser behavior cases passed");
    }

    private static async Task NativeHostProcess_RejectsWrongOriginAndKeepsStdoutProtocolOnly()
    {
        string nativeHostDll = FindNativeHostDll();
        ProcessResult result = await RunProcessAsync(
            "dotnet",
            [nativeHostDll, "chrome-extension://wrong-extension-id/"],
            TimeSpan.FromSeconds(10),
            standardInput: string.Empty);
        AssertEqual(HostExitCode.CallerOriginRejected, result.ExitCode, "wrong origin rejected");
        AssertEqual(string.Empty, result.StandardOutput, "wrong origin writes nothing to stdout");
        AssertTrue(result.StandardError.Contains("caller origin rejected", StringComparison.Ordinal), "origin rejection is fixed diagnostic");
        AssertTrue(!result.StandardError.Contains("wrong-extension-id", StringComparison.Ordinal), "stderr does not echo untrusted origin");
    }

    private static async Task NativeHostProcess_AnswersAgentUnavailableWithVerifiedFrame()
    {
        string nativeHostDll = FindNativeHostDll();
        string origin = CallerOriginValidator.AllowedOrigin;
        string requestId = "req-native-host-process";

        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(nativeHostDll);
        startInfo.ArgumentList.Add(origin);

        using var child = new Process { StartInfo = startInfo };
        AssertTrue(child.Start(), "NativeHost process started");
        try
        {
            SensitiveContextDetectedMessage request = SensitiveContextDetectedMessage.Create(
                requestId,
                SensitiveContextDetection.Create(
                    "https://example.test",
                    new SensitiveContextSignals(true, true, false)));
            byte[] payload = ProtocolCodec.Serialize(request);
            await NativeMessageFraming.WriteFrameAsync(child.StandardInput.BaseStream, payload);
            await child.StandardInput.BaseStream.FlushAsync();
            child.StandardInput.Close();

            byte[]? responsePayload = await NativeMessageFraming
                .ReadFrameAsync(child.StandardOutput.BaseStream)
                .WaitAsync(TimeSpan.FromSeconds(10));
            AssertTrue(responsePayload is not null, "NativeHost wrote a response frame");
            ProtocolParseResult parsed = ProtocolCodec.Parse(responsePayload!);
            AssertTrue(parsed.IsSuccess && parsed.Message is ProtectionStatusMessage, "response parses as protection.status");
            var status = (ProtectionStatusMessage)parsed.Message!;
            AssertEqual(requestId, status.RequestId, "requestId preserved through process framing");
            AssertEqual(ProtectionState.Unavailable, status.Overall, "Agent unavailable overall");
            AssertEqual(ProtectionState.Unavailable, status.Audio, "Agent unavailable audio");
            AssertEqual(ProtectionState.Unavailable, status.Video, "Agent unavailable video");
            AssertTrue(status.Details.SequenceEqual(["agent_unavailable"]), "agent_unavailable detail");

            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            AssertEqual(HostExitCode.Success, child.ExitCode, "NativeHost exits cleanly after stdin EOF");

            using var remaining = new MemoryStream();
            await child.StandardOutput.BaseStream.CopyToAsync(remaining);
            AssertEqual(0L, remaining.Length, "stdout contains no extra bytes after the response frame");
            string stderr = await child.StandardError.ReadToEndAsync();
            AssertTrue(!stderr.Contains(requestId, StringComparison.Ordinal), "stderr does not log requestId");
            AssertTrue(!stderr.Contains("example.test", StringComparison.Ordinal), "stderr does not log origin or payload");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
    }

    private static string FindNativeHostDll()
    {
        string referenced = typeof(CallerOriginValidator).Assembly.Location;
        string referencedRuntimeConfig = Path.ChangeExtension(referenced, ".runtimeconfig.json");
        if (File.Exists(referencedRuntimeConfig))
        {
            return referenced;
        }

        string configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string productPath = Path.Combine(
            RepoRoot,
            "src",
            "CueBlind.NativeHost",
            "bin",
            configuration,
            "net10.0",
            "CueBlind.NativeHost.dll");
        AssertTrue(File.Exists(productPath), "built NativeHost assembly is available");
        return productPath;
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        string? standardInput = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardInput = standardInput is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        AssertTrue(process.Start(), $"{fileName} started");
        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput);
                process.StandardInput.Close();
            }

            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(timeout);
            return new ProcessResult(
                process.ExitCode,
                await outputTask.WaitAsync(timeout),
                await errorTask.WaitAsync(timeout));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailureException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailureException($"{message}: expected '{expected}', got '{actual}'");
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed class TestFailureException(string message) : Exception(message);
}
