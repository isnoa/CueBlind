using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace KeyShield.NativeHost.Pipe;

/// <summary>Result of checking the process at the server end of the Agent pipe.</summary>
public enum ServerVerificationFailure
{
    /// <summary>The server process is the KeyShield Agent executable of the current user, in the current session.</summary>
    None = 0,

    /// <summary>
    /// The server process could not be identified, or one of its properties could not be read. Every check must
    /// succeed, so an unreadable property is a failure, not a pass.
    /// </summary>
    Unverifiable,

    /// <summary>The server process runs under a different Windows user than this host.</summary>
    OwnerMismatch,

    /// <summary>The server process runs in a different Windows logon session than this host.</summary>
    SessionMismatch,

    /// <summary>The server process is not the KeyShield Agent executable at the expected location.</summary>
    ImagePathMismatch,
}

/// <summary>
/// Verifies, before anything is written to it, that the process serving the Agent Named Pipe is the KeyShield
/// Agent of the current Windows user in the current logon session. The check uses the Windows APIs behind the
/// connected pipe handle (server process ID, process token owner, session ID and image path) rather than
/// anything the server says about itself.
///
/// A process running as the same user could still present a forged pipe; that case is outside the threat
/// model. The image path is compared as a path, not as file content.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServerProcessVerifier
{
    private const int MaxImagePathChars = 1024;

    private const uint ProcessQueryLimitedInformation = 0x1000;

    private const uint TokenQuery = 0x0008;

    /// <summary>
    /// Creates a verifier that accepts only the Agent image at <paramref name="expectedAgentImagePath"/>,
    /// owned by <paramref name="currentUserSid"/> and running in session <paramref name="currentSessionId"/>.
    /// </summary>
    public ServerProcessVerifier(string expectedAgentImagePath, string currentUserSid, int currentSessionId)
    {
        ArgumentNullException.ThrowIfNull(expectedAgentImagePath);
        ArgumentNullException.ThrowIfNull(currentUserSid);

        ExpectedAgentImagePath = Path.GetFullPath(expectedAgentImagePath);
        CurrentUserSid = new SecurityIdentifier(currentUserSid).Value;
        if (currentSessionId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentSessionId), currentSessionId, "A Windows session ID cannot be negative.");
        }

        CurrentSessionId = currentSessionId;
    }

    /// <summary>Full path of the only executable accepted as the Agent.</summary>
    public string ExpectedAgentImagePath { get; }

    /// <summary>Canonical SID of the only Windows user accepted as the Agent's owner.</summary>
    public string CurrentUserSid { get; }

    /// <summary>Windows session the Agent must run in.</summary>
    public int CurrentSessionId { get; }

    /// <summary>
    /// Creates a verifier for this process's Windows user and logon session. Returns false when either value
    /// cannot be determined; the caller must then treat the Agent as unavailable.
    /// </summary>
    public static bool TryCreateForCurrentUser(
        string expectedAgentImagePath,
        [NotNullWhen(true)] out ServerProcessVerifier? verifier)
    {
        verifier = null;
        if (!PipeNameResolver.TryGetCurrentUserScope(out string userSid, out int sessionId))
        {
            return false;
        }

        verifier = new ServerProcessVerifier(expectedAgentImagePath, userSid, sessionId);
        return true;
    }

    /// <summary>
    /// Checks the server process of a connected client pipe. Every property must be readable and must match;
    /// any doubt is reported as a failure so the caller closes the connection without writing to it.
    /// </summary>
    public ServerVerificationFailure Verify(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);

        if (!NativeMethods.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverProcessId)
            || serverProcessId == 0
            || serverProcessId > int.MaxValue)
        {
            return ServerVerificationFailure.Unverifiable;
        }

        using SafeProcessHandle process = NativeMethods.OpenProcess(ProcessQueryLimitedInformation, false, serverProcessId);
        if (process.IsInvalid)
        {
            return ServerVerificationFailure.Unverifiable;
        }

        if (!TryGetOwnerSid(process, out string ownerSid))
        {
            return ServerVerificationFailure.Unverifiable;
        }

        if (!string.Equals(ownerSid, CurrentUserSid, StringComparison.Ordinal))
        {
            return ServerVerificationFailure.OwnerMismatch;
        }

        if (!TryGetSessionId(serverProcessId, out int sessionId))
        {
            return ServerVerificationFailure.Unverifiable;
        }

        if (sessionId != CurrentSessionId)
        {
            return ServerVerificationFailure.SessionMismatch;
        }

        if (!TryGetImagePath(process, out string imagePath))
        {
            return ServerVerificationFailure.Unverifiable;
        }

        return string.Equals(imagePath, ExpectedAgentImagePath, StringComparison.OrdinalIgnoreCase)
            ? ServerVerificationFailure.None
            : ServerVerificationFailure.ImagePathMismatch;
    }

    private static bool TryGetOwnerSid(SafeProcessHandle process, out string ownerSid)
    {
        ownerSid = string.Empty;
        if (!NativeMethods.OpenProcessToken(process, TokenQuery, out IntPtr tokenHandle) || tokenHandle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            // The identity duplicates the token, so this handle stays owned by this method.
            using WindowsIdentity identity = new(tokenHandle);
            ownerSid = identity.User?.Value ?? string.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(tokenHandle);
        }

        return ownerSid.Length > 0;
    }

    private static bool TryGetSessionId(uint serverProcessId, out int sessionId)
    {
        try
        {
            using Process serverProcess = Process.GetProcessById((int)serverProcessId);
            sessionId = serverProcess.SessionId;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            sessionId = -1;
            return false;
        }

        return sessionId >= 0;
    }

    private static bool TryGetImagePath(SafeProcessHandle process, out string imagePath)
    {
        StringBuilder buffer = new(MaxImagePathChars);
        uint size = (uint)buffer.Capacity;
        if (!NativeMethods.QueryFullProcessImageName(process, 0, buffer, ref size) || size == 0)
        {
            imagePath = string.Empty;
            return false;
        }

        try
        {
            imagePath = Path.GetFullPath(buffer.ToString());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            imagePath = string.Empty;
            return false;
        }

        return true;
    }

    private static class NativeMethods
    {
        private const string Kernel32 = "kernel32.dll";

        private const string Advapi32 = "advapi32.dll";

        [DllImport(Kernel32, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

        [DllImport(Kernel32, SetLastError = true)]
        internal static extern SafeProcessHandle OpenProcess(
            uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
            uint processId);

        [DllImport(Advapi32, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenProcessToken(SafeProcessHandle processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport(Kernel32, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageName(
            SafeProcessHandle process,
            uint flags,
            StringBuilder exeName,
            ref uint size);

        [DllImport(Kernel32, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);
    }
}
