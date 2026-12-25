using System.Diagnostics.CodeAnalysis;

namespace CueBlind.Contracts.Ipc;

/// <summary>Compares the version of the browser extension with the one that this program needs.</summary>
public static class ExtensionCompatibility
{
    /// <summary>In the details of a status: the extension works, but waits for a newer version.</summary>
    public const string UpdateRequired = "extension_update_required";

    /// <summary>Three numbers, as in the manifest of the extension.</summary>
    public static bool IsValidVersion([NotNullWhen(true)] string? version)
    {
        return version?.Split('.') is { Length: 3 } parts
            && parts.All(part => part.Length is > 0 and <= 5 && part.All(char.IsAsciiDigit));
    }

    /// <param name="version">What the extension told, or null.</param>
    public static bool IsOutdated(string? version, string minimum = ProtocolConstants.MinExtensionVersion)
    {
        version ??= ProtocolConstants.LastSilentExtensionVersion;
        return !IsValidVersion(version) || Version.Parse(version) < Version.Parse(minimum);
    }
}
