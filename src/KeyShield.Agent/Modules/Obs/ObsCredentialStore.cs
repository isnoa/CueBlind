using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace KeyShield.Agent.Modules.Obs;

public interface IObsCredentialStore
{
    /// <summary>Returns null when no password is stored.</summary>
    string? ReadPassword();

    void SavePassword(string password);

    void DeletePassword();
}

/// <summary>
/// Keeps the OBS WebSocket password in Windows Credential Manager for the current user. The entry
/// stays on this computer (it does not roam) and the user can inspect or remove it in Windows.
/// </summary>
public sealed class WindowsObsCredentialStore : IObsCredentialStore
{
    public const string DefaultTargetName = "KeyShield/OBS WebSocket";

    private const int CredentialTypeGeneric = 1;
    private const int PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    private readonly string _targetName;

    public WindowsObsCredentialStore(string targetName = DefaultTargetName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        _targetName = targetName;
    }

    public string? ReadPassword()
    {
        if (!CredRead(_targetName, CredentialTypeGeneric, 0, out IntPtr pointer))
        {
            int error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? null : throw new Win32Exception(error);
        }

        try
        {
            Credential credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.BlobSize == 0
                ? null
                : Marshal.PtrToStringUni(credential.Blob, credential.BlobSize / sizeof(char));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void SavePassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        byte[] bytes = Encoding.Unicode.GetBytes(password);
        IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = CredentialTypeGeneric,
                TargetName = _targetName,
                UserName = "OBS",
                Blob = blob,
                BlobSize = bytes.Length,
                Persist = PersistLocalMachine,
            };
            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Array.Clear(bytes);
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public void DeletePassword()
    {
        if (!CredDelete(_targetName, CredentialTypeGeneric, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
            {
                throw new Win32Exception(error);
            }
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string targetName, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string targetName, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);

    /// <summary>CREDENTIALW.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public int BlobSize;
        public IntPtr Blob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }
}
