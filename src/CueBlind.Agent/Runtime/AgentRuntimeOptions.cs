using System.IO;

namespace CueBlind.Agent.Runtime;

public sealed record AgentRuntimeOptions
{
    public string SettingsPath { get; }

    public string LogPath { get; }

    private AgentRuntimeOptions(string settingsPath, string logPath)
    {
        SettingsPath = settingsPath;
        LogPath = logPath;
    }

    public static AgentRuntimeOptions Create(string settingsPath, string logPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            throw new ArgumentException("Settings path is required.", nameof(settingsPath));
        }

        if (string.IsNullOrWhiteSpace(logPath))
        {
            throw new ArgumentException("Log path is required.", nameof(logPath));
        }

        return new AgentRuntimeOptions(settingsPath, logPath);
    }

    public static AgentRuntimeOptions CreateDefault()
    {
        string root = GetUserFolder("CueBlind");
        return Create(
            Path.Combine(root, "settings.json"),
            Path.Combine(root, "Logs", "agent.log"));
    }

    internal static string GetUserFolder(string name) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        name);
}
