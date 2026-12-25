namespace KeyShield.Contracts.Policy;

public enum DetectionConfidence
{
    None,
    Low,
    Medium,
    High,
}

public enum ProtectionMode
{
    Manual,
    Automatic,
}

public sealed record SensitiveContextSignals(
    bool UrlKeywordMatched,
    bool PasswordInputPresent,
    bool AuthFormHintPresent)
{
    public bool HasAnySignal => UrlKeywordMatched || PasswordInputPresent || AuthFormHintPresent;
}

public sealed record SensitiveContextDetection
{
    public const int MaxOriginLength = 256;

    public string? Origin { get; }

    public SensitiveContextSignals Signals { get; }

    public DetectionConfidence Confidence { get; }

    private SensitiveContextDetection(
        string? origin,
        SensitiveContextSignals signals,
        DetectionConfidence confidence)
    {
        Origin = origin;
        Signals = signals;
        Confidence = confidence;
    }

    public static SensitiveContextDetection Create(string? origin, SensitiveContextSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        if (origin is not null && !IsValidOrigin(origin))
        {
            throw new ContractValidationException(
                "Origin must be an http or https origin without path, query, fragment, or user information.");
        }

        return new SensitiveContextDetection(origin, signals, EvaluateConfidence(signals));
    }

    public static DetectionConfidence EvaluateConfidence(SensitiveContextSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        bool domSignal = signals.PasswordInputPresent || signals.AuthFormHintPresent;
        if (signals.UrlKeywordMatched && domSignal)
        {
            return DetectionConfidence.High;
        }

        if (domSignal)
        {
            return DetectionConfidence.Medium;
        }

        return signals.UrlKeywordMatched ? DetectionConfidence.Low : DetectionConfidence.None;
    }

    public static bool IsValidOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin) || origin.Length > MaxOriginLength)
        {
            return false;
        }

        foreach (char c in origin)
        {
            if (c > 0x7F || char.IsControl(c) || char.IsWhiteSpace(c) || char.IsAsciiLetterUpper(c))
            {
                return false;
            }
        }

        string scheme;
        if (origin.StartsWith("https://", StringComparison.Ordinal))
        {
            scheme = "https";
        }
        else if (origin.StartsWith("http://", StringComparison.Ordinal))
        {
            scheme = "http";
        }
        else
        {
            return false;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme != scheme
            || uri.UserInfo.Length != 0
            || uri.AbsolutePath != "/"
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0)
        {
            return false;
        }

        if (!string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal))
        {
            return false;
        }

        string authority = origin[(scheme.Length + 3)..];
        return IsValidAuthority(authority, scheme);
    }

    private static bool IsValidAuthority(string authority, string scheme)
    {
        if (authority.Length == 0 || authority.Length > 253)
        {
            return false;
        }

        if (authority[0] == '[')
        {
            int closingBracket = authority.IndexOf(']');
            if (closingBracket <= 1)
            {
                return false;
            }

            string address = authority[1..closingBracket];
            if (!System.Net.IPAddress.TryParse(address, out System.Net.IPAddress? ip)
                || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return false;
            }

            string suffix = authority[(closingBracket + 1)..];
            return suffix.Length == 0 || TryParsePort(suffix, scheme, out _);
        }

        string host;
        bool hasPort = false;
        int port = 0;
        int colon = authority.IndexOf(':');
        if (colon >= 0)
        {
            if (authority.IndexOf(':', colon + 1) >= 0)
            {
                return false;
            }

            host = authority[..colon];
            hasPort = true;
            if (!TryParsePort(authority[colon..], scheme, out port))
            {
                return false;
            }
        }
        else
        {
            host = authority;
        }

        if (host.Length == 0 || host.Length > 253)
        {
            return false;
        }

        string[] labels = host.Split('.');
        foreach (string label in labels)
        {
            if (label.Length == 0
                || label.Length > 63
                || label[0] == '-'
                || label[^1] == '-')
            {
                return false;
            }

            foreach (char c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    return false;
                }
            }
        }

        return !hasPort || port is >= 1 and <= 65535;
    }

    private static bool TryParsePort(string suffix, string scheme, out int port)
    {
        port = 0;
        if (suffix.Length < 2 || suffix[0] != ':' || suffix.Length > 6)
        {
            return false;
        }

        foreach (char c in suffix.AsSpan(1))
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        if (!int.TryParse(suffix.AsSpan(1), System.Globalization.NumberStyles.None, null, out port)
            || port is < 1 or > 65535)
        {
            return false;
        }

        int defaultPort = scheme == "http" ? 80 : 443;
        return port != defaultPort;
    }
}
