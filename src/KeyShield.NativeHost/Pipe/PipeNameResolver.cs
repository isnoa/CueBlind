using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using KeyShield.Contracts.Ipc;

namespace KeyShield.NativeHost.Pipe;

/// <summary>
/// Builds the Agent's Named Pipe name:
/// <c>\\.\pipe\KeyShield.Agent.&lt;UserSid&gt;.s&lt;WindowsSessionId&gt;.v&lt;SchemaVersion&gt;</c>.
/// The name scopes the pipe to one Windows user in one logon session, the same scope as the Agent's
/// <c>Local\KeyShield.Agent.&lt;SID&gt;</c> single-instance mutex. When the user SID or the session ID
/// cannot be determined, no name is produced: the host must not guess or fall back to another name.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PipeNameResolver
{
    /// <summary>Pipe name as passed to <see cref="IO.Pipes.NamedPipeClientStream"/>, without the pipe root.</summary>
    public const string PipeNamePrefix = "KeyShield.Agent.";

    /// <summary>Windows Named Pipe root; <see cref="PipeNamePrefix"/> and the identity follow it.</summary>
    public const string PipeRoot = @"\\.\pipe\";

    /// <summary>
    /// Builds the pipe name for an explicit user SID, Windows session ID and schema version.
    /// Returns false, without a name, when any of the values is invalid.
    /// </summary>
    public static bool TryGetPipeName(
        string? userSid,
        int sessionId,
        int schemaVersion,
        out string pipeName,
        out string fullPath)
    {
        pipeName = string.Empty;
        fullPath = string.Empty;

        if (!TryNormalizeSid(userSid, out string sid) || sessionId < 0 || schemaVersion < 1)
        {
            return false;
        }

        pipeName = $"{PipeNamePrefix}{sid}.s{sessionId}.v{schemaVersion}";
        fullPath = PipeRoot + pipeName;
        return true;
    }

    /// <summary>
    /// Builds the pipe name of this process's Windows user and logon session for the current schema version.
    /// Returns false, without a name, when the user SID or the session ID cannot be determined.
    /// </summary>
    public static bool TryGetCurrentPipeName(out string pipeName, out string fullPath)
    {
        pipeName = string.Empty;
        fullPath = string.Empty;

        if (!TryGetCurrentUserScope(out string userSid, out int sessionId))
        {
            return false;
        }

        return TryGetPipeName(userSid, sessionId, ProtocolConstants.CurrentSchemaVersion, out pipeName, out fullPath);
    }

    /// <summary>
    /// Gets the Windows user SID and the Windows session ID of this process. Returns false when either
    /// value is unavailable; callers must then fail closed instead of using a substitute.
    /// </summary>
    public static bool TryGetCurrentUserScope(out string userSid, out int sessionId)
    {
        userSid = string.Empty;
        sessionId = -1;

        string? sid;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            return false;
        }

        int session;
        try
        {
            using Process process = Process.GetCurrentProcess();
            session = process.SessionId;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException or Win32Exception)
        {
            return false;
        }

        if (!TryNormalizeSid(sid, out string normalizedSid) || session < 0)
        {
            return false;
        }

        userSid = normalizedSid;
        sessionId = session;
        return true;
    }

    /// <summary>Accepts a well-formed SID string and returns it in canonical form.</summary>
    private static bool TryNormalizeSid(string? userSid, out string normalizedSid)
    {
        normalizedSid = string.Empty;
        if (userSid is null || !userSid.StartsWith("S-1-", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            normalizedSid = new SecurityIdentifier(userSid).Value;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
