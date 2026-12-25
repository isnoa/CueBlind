namespace KeyShield.NativeHost;

/// <summary>
/// Process exit codes of the Native Messaging host. They are diagnostics only: Chrome does not surface
/// them to the extension, which must treat every path except a confirmed Agent status as unconfirmed.
/// </summary>
public static class HostExitCode
{
    /// <summary>stdin reached a clean EOF (Chrome closed the connection).</summary>
    public const int Success = 0;

    /// <summary>The caller origin argument was missing, different or accompanied by unexpected arguments.</summary>
    public const int CallerOriginRejected = 2;

    /// <summary>A frame was truncated or declared an oversized length.</summary>
    public const int FrameRejected = 3;

    /// <summary>A response frame could not be written completely.</summary>
    public const int WriteFailed = 4;

    /// <summary>A valid message arrived but no Agent connection is available.</summary>
    public const int AgentUnavailable = 5;

    /// <summary>The Agent did not answer within the dispatch timeout.</summary>
    public const int DispatchTimeout = 6;

    /// <summary>The host was cancelled (Ctrl+C or Ctrl+Break) before the loop finished.</summary>
    public const int Cancelled = 7;

    /// <summary>An unexpected error ended the host.</summary>
    public const int UnhandledError = 8;
}
