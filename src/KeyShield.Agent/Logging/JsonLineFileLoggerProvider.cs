using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace KeyShield.Agent.Logging;

/// <summary>
/// Writes structured JSON lines with a fixed field set. It intentionally does not write
/// formatted messages, structured state values, or exception messages/stack traces so that
/// callers cannot leak passwords, URLs, form values, raw media, or connection secrets.
/// </summary>
public sealed class JsonLineFileLoggerProvider : ILoggerProvider
{
    public const long MaxLogFileBytes = 1024 * 1024;

    private readonly string _logFilePath;
    private readonly object _writeLock = new();
    private bool _disposed;

    public JsonLineFileLoggerProvider(string logFilePath)
    {
        if (string.IsNullOrWhiteSpace(logFilePath))
        {
            throw new ArgumentException("Log file path is required.", nameof(logFilePath));
        }

        _logFilePath = logFilePath;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new JsonLineLogger(this);
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private void WriteEntry(LogLevel level, string? eventCode, Exception? exception)
    {
        if (_disposed
            || level < LogLevel.Information
            || eventCode is null
            || !SafeLogEventName.IsValid(eventCode))
        {
            return;
        }

        string safeEvent = eventCode;
        string? exceptionType = exception is null ? null : GetSafeExceptionType(exception);

        try
        {
            byte[] line = SerializeLine(level, safeEvent, exceptionType);
            lock (_writeLock)
            {
                if (_disposed)
                {
                    return;
                }

                string? directory = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var fileInfo = new FileInfo(_logFilePath);
                if (fileInfo.Exists && fileInfo.Length >= MaxLogFileBytes)
                {
                    File.Move(_logFilePath, _logFilePath + ".1", overwrite: true);
                }

                using var stream = new FileStream(
                    _logFilePath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite);
                stream.Write(line);
                stream.WriteByte((byte)'\n');
                stream.Flush(flushToDisk: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Debug.WriteLine($"KeyShield log write failed: {ex.GetType().Name}");
        }
    }

    private static byte[] SerializeLine(LogLevel level, string eventCode, string? exceptionType)
    {
        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory))
        {
            writer.WriteStartObject();
            writer.WriteString("timestampUtc", DateTimeOffset.UtcNow.ToString("O"));
            writer.WriteString("level", level.ToString());
            writer.WriteString("event", eventCode);
            if (exceptionType is not null)
            {
                writer.WriteString("exceptionType", exceptionType);
            }

            writer.WriteEndObject();
        }

        return memory.ToArray();
    }

    private static string GetSafeExceptionType(Exception exception)
    {
        string? fullName = exception.GetType().FullName;
        if (string.IsNullOrEmpty(fullName) || fullName.Length > 200)
        {
            return "System.Exception";
        }

        foreach (char c in fullName)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '_' && c != '+' && c != '`')
            {
                return "System.Exception";
            }
        }

        return fullName;
    }

    private sealed class JsonLineLogger : ILogger
    {
        private readonly JsonLineFileLoggerProvider _provider;

        public JsonLineLogger(JsonLineFileLoggerProvider provider)
        {
            _provider = provider;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return !_provider._disposed && logLevel >= LogLevel.Information;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Deliberately do not call formatter(state, exception); message templates may contain secrets.
            string? eventCode = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> properties)
            {
                foreach (KeyValuePair<string, object?> property in properties)
                {
                    if (string.Equals(property.Key, "EventCode", StringComparison.Ordinal)
                        && property.Value is string value)
                    {
                        eventCode = value;
                        break;
                    }
                }
            }

            _provider.WriteEntry(logLevel, eventCode, exception);
        }
    }
}
