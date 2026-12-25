using KeyShield.Contracts.Ipc;
using KeyShield.Transport;

namespace KeyShield.NativeHost;

/// <summary>
/// Chrome Native Messaging wire format: a 32-bit payload length followed by the raw payload bytes.
/// Chrome specifies the length prefix in native byte order. KeyShield targets Windows x64 only,
/// where native byte order is little-endian; this implementation therefore pins little-endian explicitly.
/// Porting to a big-endian platform would require reviewing this framing contract.
///
/// The framing itself is shared with the Agent Named Pipe channel: every call delegates to
/// <see cref="TransportFraming"/>, so both channels use one implementation of the same wire format.
/// </summary>
public static class NativeMessageFraming
{
    /// <summary>
    /// Application-level limit for one payload, in bytes. It is the contract limit
    /// (<see cref="Contracts.Ipc.ProtocolConstants.MaxMessageSizeBytes"/>, 16 KiB), the same value
    /// <see cref="TransportFraming.MaxMessageSizeBytes"/> enforces.
    /// </summary>
    public const int MaxMessageSizeBytes = ProtocolConstants.MaxMessageSizeBytes;

    /// <summary>
    /// Reads one frame and returns its raw payload bytes.
    /// Returns null only for a clean EOF before the first length byte.
    /// Throws <see cref="EndOfStreamException"/> when the length prefix or payload is truncated.
    /// Throws <see cref="InvalidDataException"/> when the declared length exceeds
    /// <see cref="MaxMessageSizeBytes"/>, before any payload is allocated or read.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public static Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        return TransportFraming.ReadFrameAsync(stream, cancellationToken);
    }

    /// <summary>
    /// Writes one frame and flushes the stream.
    /// The length prefix and payload are sent in a single write call so that a failing write cannot
    /// leave a complete prefix followed by a partial payload. If the write or flush still fails midway,
    /// the stream is unusable and the caller must terminate the connection instead of writing again.
    /// Throws <see cref="ArgumentOutOfRangeException"/> without writing anything when the payload
    /// exceeds <see cref="MaxMessageSizeBytes"/>.
    /// Throws <see cref="OperationCanceledException"/> without writing anything when
    /// <paramref name="cancellationToken"/> is already cancelled.
    /// </summary>
    public static Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        return TransportFraming.WriteFrameAsync(stream, payload, cancellationToken);
    }
}
