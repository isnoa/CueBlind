namespace KeyShield.NativeHost;

/// <summary>
/// Verifies the caller origin that Chrome passes to a native messaging host.
/// Chrome documentation (Native messaging &gt; Native messaging protocol): the first argument to the
/// native messaging host is the origin of the caller, usually "chrome-extension://[ID of allowed extension]/",
/// and on Windows the host is also passed "--parent-window=&lt;decimal handle value&gt;" (0 when the caller
/// is a service worker). This check is defence in depth; the access decision itself is made by Chrome from
/// the host manifest's "allowed_origins" entry.
/// </summary>
public static class CallerOriginValidator
{
    /// <summary>Extension ID that Chrome derives from "key" in the extension manifest.</summary>
    public const string AllowedExtensionId = "geademnohkliapiojhbpflfchfbnnjpl";

    /// <summary>Exact origin string Chrome passes for the allowlisted extension.</summary>
    public const string AllowedOrigin = "chrome-extension://" + AllowedExtensionId + "/";

    private const string ParentWindowPrefix = "--parent-window=";

    /// <summary>
    /// Accepts <see cref="AllowedOrigin"/> as the required first argument and at most one optional
    /// documented "--parent-window=&lt;digits&gt;" argument second (current Chrome on Windows).
    /// Missing, reordered, duplicate, different, wildcard or unexpected arguments are rejected.
    /// </summary>
    public static bool IsAllowed(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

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
