using System.Buffers.Binary;
using System.Text;
using KeyShield.Contracts.Ipc;

namespace KeyShield.Transport;

/// <summary>
/// Shared length-prefixed framing for KeyShield control channels (Native Messaging and Named Pipes).
/// The wire format is a 32-bit unsigned little-endian payload length followed by the payload bytes.
/// This layer only frames bytes and strict UTF-8 text; it does not parse JSON, validate message types,
/// or handle media or application messages.
/// </summary>
public static class TransportFraming
{
    public const int LengthPrefixBytes = 4;

    /// <summary>Maximum payload size in bytes, directly referencing the contract limit.</summary>
    public const int MaxMessageSizeBytes = ProtocolConstants.MaxMessageSizeBytes;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    /// <summary>
    /// Reads one frame and returns its raw payload bytes.
    /// Returns null only for a clean EOF before any length-prefix byte is read.
    /// Throws <see cref="EndOfStreamException"/> when the prefix or payload is truncated.
    /// Throws <see cref="InvalidDataException"/> when the declared length exceeds
    /// <see cref="MaxMessageSizeBytes"/>, before any payload is allocated or read.
    /// Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] prefix = new byte[LengthPrefixBytes];
        int prefixRead = 0;
        while (prefixRead < prefix.Length)
        {
            int bytesRead = await stream.ReadAsync(prefix.AsMemory(prefixRead), cancellationToken);
            if (bytesRead == 0)
            {
                if (prefixRead == 0)
                {
                    return null;
                }

                throw new EndOfStreamException("A frame ended inside the length prefix.");
            }

            prefixRead += bytesRead;
            cancellationToken.ThrowIfCancellationRequested();
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length > (uint)MaxMessageSizeBytes)
        {
            throw new InvalidDataException(
                $"Frame length {length} exceeds the {MaxMessageSizeBytes}-byte limit.");
        }

        byte[] payload = new byte[length];
        int payloadRead = 0;
        while (payloadRead < payload.Length)
        {
            int bytesRead = await stream.ReadAsync(payload.AsMemory(payloadRead), cancellationToken);
            if (bytesRead == 0)
            {
                throw new EndOfStreamException("A frame ended inside the payload.");
            }

            payloadRead += bytesRead;
            cancellationToken.ThrowIfCancellationRequested();
        }

        return payload;
    }

    /// <summary>
    /// Reads one frame and strictly decodes its payload as UTF-8 text.
    /// Returns null only for a clean EOF before any length-prefix byte is read.
    /// Throws <see cref="DecoderFallbackException"/> when the payload is not valid UTF-8.
    /// </summary>
    public static async Task<string?> ReadTextFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[]? payload = await ReadFrameAsync(stream, cancellationToken);
        return payload is null ? null : DecodeStrictUtf8(payload);
    }

    /// <summary>
    /// Writes one raw frame using a single frame buffer and flushes the stream.
    /// Throws <see cref="ArgumentOutOfRangeException"/> without writing anything when the payload
    /// exceeds <see cref="MaxMessageSizeBytes"/>.
    /// Throws <see cref="OperationCanceledException"/> without writing anything when cancelled
    /// before the write starts.
    /// If the write or flush fails, a partial frame may remain on the stream; the caller must close
    /// and not reuse that stream.
    /// </summary>
    public static async Task WriteFrameAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (payload.Length > MaxMessageSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                payload.Length,
                $"Frame payload exceeds the {MaxMessageSizeBytes}-byte limit.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        byte[] frame = new byte[LengthPrefixBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.Span.CopyTo(frame.AsSpan(LengthPrefixBytes));

        await stream.WriteAsync(frame, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Strictly encodes UTF-8 text and writes one frame. Fails before writing when the encoded payload
    /// exceeds <see cref="MaxMessageSizeBytes"/> or the text contains invalid UTF-16 surrogates.
    /// </summary>
    public static async Task WriteTextFrameAsync(
        Stream stream,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();

        int byteCount = StrictUtf8.GetByteCount(text);
        if (byteCount > MaxMessageSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(text),
                byteCount,
                $"Frame payload exceeds the {MaxMessageSizeBytes}-byte limit.");
        }

        byte[] payload = StrictUtf8.GetBytes(text);
        await WriteFrameAsync(stream, payload, cancellationToken);
    }

    /// <summary>Strictly encodes text as UTF-8; invalid surrogates throw <see cref="EncoderFallbackException"/>.</summary>
    public static byte[] EncodeStrictUtf8(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return StrictUtf8.GetBytes(text);
    }

    /// <summary>Strictly decodes UTF-8 bytes; invalid byte sequences throw <see cref="DecoderFallbackException"/>.</summary>
    public static string DecodeStrictUtf8(ReadOnlySpan<byte> payload)
    {
        return StrictUtf8.GetString(payload);
    }
}
