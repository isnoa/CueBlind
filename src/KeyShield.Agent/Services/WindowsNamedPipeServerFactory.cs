using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace KeyShield.Agent.Services;

/// <summary>
/// Creates the Agent Named Pipe server instances with an explicit current-user security descriptor and the
/// Win32 <c>PIPE_REJECT_REMOTE_CLIENTS</c> mode. .NET's <see cref="PipeOptions"/> has no member for that
/// flag, so the handle is created with <c>CreateNamedPipeW</c> and handed to a
/// <see cref="NamedPipeServerStream"/> as a <see cref="SafePipeHandle"/> that owns the handle.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsNamedPipeServerFactory
{
    public const uint PipeAccessDuplex = 0x00000003;
    public const uint FileFlagFirstPipeInstance = 0x00080000;
    public const uint FileFlagOverlapped = 0x40000000;
    public const uint PipeRejectRemoteClients = 0x00000008;

    // Byte type, byte read mode and blocking wait are all zero-valued Win32 flags.
    private const uint PipeTypeByteReadmodeByteWait = 0x00000000;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>
    /// Creates one server instance for <paramref name="pipeName"/> (without the <c>\\.\pipe\</c> root).
    /// <paramref name="pipeSecurity"/> is required; there is no fallback to a default security descriptor.
    /// <paramref name="firstPipeInstance"/> must be true only for the first instance of the server.
    /// </summary>
    public static NamedPipeServerStream Create(
        string pipeName,
        int maxNumberOfServerInstances,
        bool firstPipeInstance,
        PipeSecurity pipeSecurity)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        if (pipeName.Contains('\\') || pipeName.Contains('/'))
        {
            throw new ArgumentException("The pipe name must not contain path separators.", nameof(pipeName));
        }

        if (maxNumberOfServerInstances < 1 || maxNumberOfServerInstances > 254)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxNumberOfServerInstances),
                maxNumberOfServerInstances,
                "The maximum number of server instances must be between 1 and 254.");
        }

        ArgumentNullException.ThrowIfNull(pipeSecurity);

        byte[] securityDescriptor = pipeSecurity.GetSecurityDescriptorBinaryForm();
        if (securityDescriptor is null || securityDescriptor.Length == 0)
        {
            throw new InvalidOperationException("A security descriptor is required to create the Agent pipe.");
        }

        uint openMode = PipeAccessDuplex | FileFlagOverlapped;
        if (firstPipeInstance)
        {
            openMode |= FileFlagFirstPipeInstance;
        }

        // PIPE_REJECT_REMOTE_CLIENTS applies to every instance, not only the first one.
        uint pipeMode = PipeTypeByteReadmodeByteWait | PipeRejectRemoteClients;

        GCHandle pinnedDescriptor = default;
        try
        {
            pinnedDescriptor = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pinnedDescriptor.AddrOfPinnedObject(),
                InheritHandle = false,
            };

            IntPtr rawHandle = NativeMethods.CreateNamedPipeW(
                @"\\.\pipe\" + pipeName,
                openMode,
                pipeMode,
                (uint)maxNumberOfServerInstances,
                nOutBufferSize: 0,
                nInBufferSize: 0,
                nDefaultTimeOut: 0,
                ref attributes);

            if (rawHandle == IntPtr.Zero || rawHandle == InvalidHandleValue)
            {
                int errorCode = Marshal.GetLastPInvokeError();
                throw new Win32Exception(errorCode);
            }

            var handle = new SafePipeHandle(rawHandle, ownsHandle: true);
            try
            {
                return new NamedPipeServerStream(
                    PipeDirection.InOut,
                    isAsync: true,
                    isConnected: false,
                    handle);
            }
            catch
            {
                // The stream did not take ownership of the handle when its construction failed.
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            if (pinnedDescriptor.IsAllocated)
            {
                pinnedDescriptor.Free();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;

        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    private static class NativeMethods
    {
        private const string Kernel32 = "kernel32.dll";

        [DllImport(Kernel32, CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateNamedPipeW(
            string lpName,
            uint dwOpenMode,
            uint dwPipeMode,
            uint nMaxInstances,
            uint nOutBufferSize,
            uint nInBufferSize,
            uint nDefaultTimeOut,
            ref SecurityAttributes lpSecurityAttributes);
    }
}
