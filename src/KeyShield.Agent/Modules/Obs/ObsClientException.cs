namespace KeyShield.Agent.Modules.Obs;

public enum ObsFailure
{
    ConnectFailed,
    AuthenticationNotEnabled,
    AuthenticationFailed,
    UnsupportedVersion,
    ProtocolError,
    TimedOut,
    Disconnected,
    NotReady,
    ResourceNotFound,
    InvalidResourceState,
    RequestRejected,
}

/// <summary>
/// OBS control failure. Carries only a fixed category: text received from OBS, scene names and
/// credentials are never copied into the message.
/// </summary>
public sealed class ObsClientException : Exception
{
    public ObsFailure Failure { get; }

    public ObsClientException(ObsFailure failure, Exception? innerException = null)
        : base($"OBS WebSocket operation failed: {failure}.", innerException)
    {
        Failure = failure;
    }
}
