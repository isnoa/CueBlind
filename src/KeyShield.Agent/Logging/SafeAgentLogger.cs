using Microsoft.Extensions.Logging;

namespace KeyShield.Agent.Logging;

public interface ISafeAgentLogger
{
    void Info(string eventCode);

    void Warning(string eventCode);

    void Error(string eventCode, Exception? exception = null);
}

public sealed class SafeAgentLogger : ISafeAgentLogger
{
    private readonly ILogger<SafeAgentLogger> _logger;

    public SafeAgentLogger(ILogger<SafeAgentLogger> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public void Info(string eventCode)
    {
        _logger.LogInformation("Event {EventCode}", NormalizeEventCode(eventCode));
    }

    public void Warning(string eventCode)
    {
        _logger.LogWarning("Event {EventCode}", NormalizeEventCode(eventCode));
    }

    public void Error(string eventCode, Exception? exception = null)
    {
        _logger.LogError(exception, "Event {EventCode}", NormalizeEventCode(eventCode));
    }

    private static string NormalizeEventCode(string? eventCode)
    {
        return SafeLogEventName.IsValid(eventCode) ? eventCode! : SafeLogEvents.InvalidEvent;
    }
}
