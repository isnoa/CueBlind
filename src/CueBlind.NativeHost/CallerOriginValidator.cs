namespace CueBlind.NativeHost;

/// <summary>
/// Verifies the caller that Chrome or Firefox passes to a native messaging host.
/// Chrome documentation (Native messaging &gt; Native messaging protocol): the first argument to the
/// native messaging host is the origin of the caller, usually "chrome-extension://[ID of allowed extension]/",
/// and on Windows the host is also passed "--parent-window=&lt;decimal handle value&gt;" (0 when the caller
/// is a service worker). Firefox passes the full path of the host manifest and the ID of the add-on.
/// This check is defence in depth; the access decision itself is made by the browser from the host manifest's
/// "allowed_origins" or "allowed_extensions" entry.
/// </summary>
public static class CallerOriginValidator
{
    /// <summary>Extension ID that Chrome derives from "key" in the extension manifest.</summary>
    public const string AllowedExtensionId = "geademnohkliapiojhbpflfchfbnnjpl";

    /// <summary>Exact origin string Chrome passes for the allowlisted extension.</summary>
    public const string AllowedOrigin = "chrome-extension://" + AllowedExtensionId + "/";

    /// <summary>"browser_specific_settings.gecko.id" in the manifest of the Firefox extension.</summary>
    public const string AllowedFirefoxAddonId = "cueblind@isnoa.github.io";

    /// <summary>The host manifest for Firefox is always installed under this name next to the NativeHost.</summary>
    public const string FirefoxManifestFileName = "com.cueblind.native_host.firefox.json";

    private const string ParentWindowPrefix = "--parent-window=";

    /// <summary>
    /// Accepts the caller of the allowlisted extension in Chrome or Firefox.
    /// Missing, reordered, duplicate, different, wildcard or unexpected arguments are rejected.
    /// </summary>
    public static bool IsAllowed(IReadOnlyList<string> arguments) =>
        IsAllowed(arguments, Path.Combine(AppContext.BaseDirectory, FirefoxManifestFileName));

    /// <param name="firefoxManifestPath">Where the host manifest for Firefox is installed.</param>
    public static bool IsAllowed(IReadOnlyList<string> arguments, string firefoxManifestPath)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrEmpty(firefoxManifestPath);
        return IsChrome(arguments) || IsFirefox(arguments, firefoxManifestPath);
    }

    /// <summary>
    /// <see cref="AllowedOrigin"/> as the required first argument and at most one optional documented
    /// "--parent-window=&lt;digits&gt;" argument second (current Chrome on Windows).
    /// </summary>
    private static bool IsChrome(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0
            || !string.Equals(arguments[0], AllowedOrigin, StringComparison.Ordinal))
        {
            return false;
        }

        if (arguments.Count == 1)
        {
            return true;
        }

        return arguments.Count == 2 && IsParentWindowArgument(arguments[1]);
    }

    /// <summary>Exactly the path of the installed host manifest and the add-on ID, in this order.</summary>
    private static bool IsFirefox(IReadOnlyList<string> arguments, string manifestPath)
    {
        if (arguments.Count != 2
            || !string.Equals(arguments[1], AllowedFirefoxAddonId, StringComparison.Ordinal)
            || arguments[0] is not { Length: > 0 } path
            || path.Contains('\0')
            || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        // Firefox passes the path as the setup registered it. A path that only leads to the same file, for example
        // through "..", did not come from there.
        string normalized = Path.GetFullPath(path);
        return string.Equals(path, normalized, StringComparison.Ordinal)
            && string.Equals(normalized, Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsParentWindowArgument(string? argument)
    {
        if (argument is null || !argument.StartsWith(ParentWindowPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string digits = argument[ParentWindowPrefix.Length..];
        if (digits.Length == 0)
        {
            return false;
        }

        foreach (char c in digits)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
