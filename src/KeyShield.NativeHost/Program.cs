using System.Runtime.Versioning;
using KeyShield.Contracts.Ipc;
using KeyShield.NativeHost.Pipe;

namespace KeyShield.NativeHost;

[SupportedOSPlatform("windows")]
internal static class Program
{
    /// <summary>The Agent executable the production layout places next to this host.</summary>
    private const string AgentImageFileName = "KeyShield.Agent.exe";

    // stdout carries Native Messaging frames only. Diagnostics go to stderr as fixed strings that never
    // include message content, URLs or command-line arguments.
    private static async Task<int> Main(string[] args)
    {
        if (!CallerOriginValidator.IsAllowed(args))
        {
            Log("caller origin rejected");
            return HostExitCode.CallerOriginRejected;
        }

        using CancellationTokenSource cancellation = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            HostLoopExit exit = await HostProtocolLoop.RunAsync(
                Console.OpenStandardInput(),
                Console.OpenStandardOutput(),
                CreateDispatcher(),
                HostProtocolLoopOptions.Default,
                cancellation.Token);

            Log($"loop ended: {exit}");
            return exit switch
            {
                HostLoopExit.CleanEof => HostExitCode.Success,
                HostLoopExit.TruncatedFrame or HostLoopExit.FrameTooLarge => HostExitCode.FrameRejected,
                HostLoopExit.WriteFailed => HostExitCode.WriteFailed,
                HostLoopExit.AgentUnavailable => HostExitCode.AgentUnavailable,
                HostLoopExit.DispatchTimeout => HostExitCode.DispatchTimeout,
                _ => HostExitCode.UnhandledError,
            };
        }
        catch (OperationCanceledException)
        {
            Log("cancelled");
            return HostExitCode.Cancelled;
        }
        catch (Exception ex)
        {
            Log($"unhandled error: {ex.GetType().Name}");
            return HostExitCode.UnhandledError;
        }
    }

    /// <summary>
    /// Creates the Named Pipe dispatcher. When the pipe name or the expected Agent process scope cannot be
    /// determined, the host keeps running without an Agent: every request is then answered with the
    /// unavailable status instead of using a guessed pipe name or a weaker server check.
    /// </summary>
    private static IMessageDispatcher CreateDispatcher()
    {
        string agentImagePath = Path.Combine(AppContext.BaseDirectory, AgentImageFileName);

        if (!PipeNameResolver.TryGetCurrentPipeName(out string pipeName, out _)
            || !ServerProcessVerifier.TryCreateForCurrentUser(agentImagePath, out ServerProcessVerifier? verifier))
        {
            Log("agent pipe scope unavailable");
            return NotConnectedDispatcher.Instance;
        }

        return new NamedPipeDispatcher(pipeName, verifier, log: Log);
    }

    private static void Log(string message)
    {
        Console.Error.WriteLine($"KeyShield.NativeHost: {message}");
    }
}
