using System.Buffers.Binary;
using System.Text;
using KeyShield.Contracts.Ipc;
using KeyShield.Transport;

namespace KeyShield.Transport.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            (nameof(Frame_RoundTripNormalAndLittleEndianPrefix), Frame_RoundTripNormalAndLittleEndianPrefix),
            (nameof(Frame_ZeroLengthAndMaxSize), Frame_ZeroLengthAndMaxSize),
            (nameof(Frame_OversizedLengthPrefixRejectedBeforeBodyRead), Frame_OversizedLengthPrefixRejectedBeforeBodyRead),
            (nameof(Frame_OversizedPayloadRejectedBeforeWrite), Frame_OversizedPayloadRejectedBeforeWrite),
            (nameof(Frame_PartialReads), Frame_PartialReads),
            (nameof(Frame_TruncatedPrefixAndBodyThrow), Frame_TruncatedPrefixAndBodyThrow),
            (nameof(Frame_CleanEofAndConsecutiveFrames), Frame_CleanEofAndConsecutiveFrames),
            (nameof(Text_StrictUtf8RoundTripUsesByteLength), Text_StrictUtf8RoundTripUsesByteLength),
            (nameof(Text_InvalidUtf8AndSurrogateRejected), Text_InvalidUtf8AndSurrogateRejected),
            (nameof(Text_MaxSizeUsesUtf8Bytes), Text_MaxSizeUsesUtf8Bytes),
            (nameof(Frame_PreCancelledTokenDoesNotReadOrWrite), Frame_PreCancelledTokenDoesNotReadOrWrite),
            (nameof(Frame_ReadAndWriteCancellation), Frame_ReadAndWriteCancellation),
            (nameof(Frame_PartialWriteFailureAndFlushFailure), Frame_PartialWriteFailureAndFlushFailure),
            (nameof(Frame_LimitMatchesContractsConstant), Frame_LimitMatchesContractsConstant),
        };

        int failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{tests.Length - failed} passed, {failed} failed, {tests.Length} total");
        return failed == 0 ? 0 : 1;
    }

    private static async Task Frame_RoundTripNormalAndLittleEndianPrefix()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"type\":\"test\"}");
        var wire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(wire, payload);
        byte[] frame = wire.ToArray();

        AssertEqual(4 + payload.Length, frame.Length, "frame length");
        AssertEqual((uint)payload.Length, BinaryPrimitives.ReadUInt32LittleEndian(frame), "little-endian prefix");
        AssertTrue(
            frame.AsSpan(4).SequenceEqual(payload),
            "payload preserved");

        using var input = new MemoryStream(frame);
        byte[]? read = await TransportFraming.ReadFrameAsync(input);
        AssertTrue(read is not null && read.AsSpan().SequenceEqual(payload), "round trip payload");
        AssertTrue(await TransportFraming.ReadFrameAsync(input) is null, "clean EOF after frame");
    }

    private static async Task Frame_ZeroLengthAndMaxSize()
    {
        var zeroWire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(zeroWire, ReadOnlyMemory<byte>.Empty);
        byte[] zeroFrame = zeroWire.ToArray();
        AssertEqual(4, zeroFrame.Length, "zero-length frame is prefix only");
        AssertTrue(zeroFrame.AsSpan().SequenceEqual(new byte[4]), "zero prefix bytes");

        using var zeroInput = new MemoryStream(zeroFrame);
        byte[]? zeroRead = await TransportFraming.ReadFrameAsync(zeroInput);
        AssertTrue(zeroRead is not null, "zero-length frame is not EOF");
        AssertEqual(0, zeroRead!.Length, "zero-length payload");
        AssertTrue(await TransportFraming.ReadFrameAsync(zeroInput) is null, "EOF after zero-length frame");

        byte[] maxPayload = new byte[TransportFraming.MaxMessageSizeBytes];
        Random.Shared.NextBytes(maxPayload);
        var maxWire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(maxWire, maxPayload);
        using var maxInput = new MemoryStream(maxWire.ToArray());
        byte[]? maxRead = await TransportFraming.ReadFrameAsync(maxInput);
        AssertTrue(maxRead is not null && maxRead.AsSpan().SequenceEqual(maxPayload), "max-size round trip");
    }

    private static async Task Frame_OversizedLengthPrefixRejectedBeforeBodyRead()
    {
        foreach (uint declaredLength in new uint[]
        {
            (uint)TransportFraming.MaxMessageSizeBytes + 1,
            uint.MaxValue,
        })
        {
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(prefix, declaredLength);
            using var input = new MemoryStream(prefix); // no body follows

            await AssertThrowsAsync<InvalidDataException>(
                () => TransportFraming.ReadFrameAsync(input),
                "oversized prefix rejected before body read");
        }
    }

    private static async Task Frame_OversizedPayloadRejectedBeforeWrite()
    {
        var wire = new MemoryStream();
        byte[] oversized = new byte[TransportFraming.MaxMessageSizeBytes + 1];
        await AssertThrowsAsync<ArgumentOutOfRangeException>(
            () => TransportFraming.WriteFrameAsync(wire, oversized),
            "oversized payload rejected");
        AssertEqual(0L, wire.Length, "oversized write writes nothing");
    }

    private static async Task Frame_PartialReads()
    {
        byte[] payload = Encoding.UTF8.GetBytes("partial read payload");
        var wire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(wire, payload);

        foreach (int maxChunk in new[] { 1, 2, 3, 5 })
        {
            using var input = new ChunkedReadStream(wire.ToArray(), maxChunk);
            byte[]? read = await TransportFraming.ReadFrameAsync(input);
            AssertTrue(
                read is not null && read.AsSpan().SequenceEqual(payload),
                $"payload preserved with {maxChunk}-byte chunks");
        }
    }

    private static async Task Frame_TruncatedPrefixAndBodyThrow()
    {
        for (int prefixBytes = 1; prefixBytes <= 3; prefixBytes++)
        {
            using var input = new MemoryStream(new byte[prefixBytes]);
            await AssertThrowsAsync<EndOfStreamException>(
                () => TransportFraming.ReadFrameAsync(input),
                $"truncated {prefixBytes}-byte prefix");
        }

        var wire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(wire, new byte[10]);
        using var truncatedBody = new MemoryStream(wire.ToArray()[..9]);
        await AssertThrowsAsync<EndOfStreamException>(
            () => TransportFraming.ReadFrameAsync(truncatedBody),
            "truncated body");
    }

    private static async Task Frame_CleanEofAndConsecutiveFrames()
    {
        using var empty = new MemoryStream();
        AssertTrue(await TransportFraming.ReadFrameAsync(empty) is null, "empty stream is clean EOF");

        var wire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(wire, Encoding.UTF8.GetBytes("first"));
        await TransportFraming.WriteFrameAsync(wire, Encoding.UTF8.GetBytes("두 번째"));

        using var input = new MemoryStream(wire.ToArray());
        byte[]? first = await TransportFraming.ReadFrameAsync(input);
        byte[]? second = await TransportFraming.ReadFrameAsync(input);
        AssertTrue(first is not null && Encoding.UTF8.GetString(first) == "first", "first frame");
        AssertTrue(second is not null && Encoding.UTF8.GetString(second) == "두 번째", "second frame");
        AssertTrue(await TransportFraming.ReadFrameAsync(input) is null, "clean EOF after consecutive frames");
    }

    private static async Task Text_StrictUtf8RoundTripUsesByteLength()
    {
        const string text = "로그인 폼이 감지되었습니다 — café 😀";
        byte[] expectedBytes = Encoding.UTF8.GetBytes(text);
        AssertTrue(expectedBytes.Length > text.Length, "test premise: UTF-8 bytes exceed chars");

        var wire = new MemoryStream();
        await TransportFraming.WriteTextFrameAsync(wire, text);
        byte[] frame = wire.ToArray();
        AssertEqual((uint)expectedBytes.Length, BinaryPrimitives.ReadUInt32LittleEndian(frame), "prefix uses UTF-8 byte count");

        using var input = new MemoryStream(frame);
        string? read = await TransportFraming.ReadTextFrameAsync(input);
        AssertEqual(text, read, "strict UTF-8 text round trip");
        AssertTrue(await TransportFraming.ReadTextFrameAsync(input) is null, "clean EOF after text frame");
    }

    private static async Task Text_InvalidUtf8AndSurrogateRejected()
    {
        byte[] invalidUtf8 = [0xFF, 0xFE];
        var wire = new MemoryStream();
        await TransportFraming.WriteFrameAsync(wire, invalidUtf8);
        using var input = new MemoryStream(wire.ToArray());
        await AssertThrowsAsync<DecoderFallbackException>(
            () => TransportFraming.ReadTextFrameAsync(input),
            "invalid UTF-8 payload rejected");

        AssertThrows<DecoderFallbackException>(
            () => TransportFraming.DecodeStrictUtf8(invalidUtf8),
            "strict decode rejects invalid bytes");

        string loneSurrogate = "\uD800";
        AssertThrows<EncoderFallbackException>(
            () => TransportFraming.EncodeStrictUtf8(loneSurrogate),
            "strict encode rejects lone surrogate");

        var textWire = new MemoryStream();
        await AssertThrowsAsync<EncoderFallbackException>(
            () => TransportFraming.WriteTextFrameAsync(textWire, loneSurrogate),
            "text frame rejects lone surrogate");
        AssertEqual(0L, textWire.Length, "invalid text writes nothing");
    }

    private static async Task Text_MaxSizeUsesUtf8Bytes()
    {
        string maxAscii = new('a', TransportFraming.MaxMessageSizeBytes);
        var maxWire = new MemoryStream();
        await TransportFraming.WriteTextFrameAsync(maxWire, maxAscii);
        AssertEqual(4 + TransportFraming.MaxMessageSizeBytes, (int)maxWire.Length, "max ASCII UTF-8 frame accepted");

        string multibyteOverLimit = new('가', TransportFraming.MaxMessageSizeBytes / 3 + 1);
        AssertTrue(
            multibyteOverLimit.Length < TransportFraming.MaxMessageSizeBytes,
            "test premise: char count below limit");
        var oversizedWire = new MemoryStream();
        await AssertThrowsAsync<ArgumentOutOfRangeException>(
            () => TransportFraming.WriteTextFrameAsync(oversizedWire, multibyteOverLimit),
            "multibyte payload rejected by UTF-8 byte count");
        AssertEqual(0L, oversizedWire.Length, "oversized text writes nothing");
    }

    private static async Task Frame_PreCancelledTokenDoesNotReadOrWrite()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await AssertThrowsAsync<OperationCanceledException>(
            () => TransportFraming.ReadFrameAsync(new MemoryStream(), cancellation.Token),
            "pre-cancelled read");
        await AssertThrowsAsync<OperationCanceledException>(
            () => TransportFraming.ReadTextFrameAsync(new MemoryStream(), cancellation.Token),
            "pre-cancelled text read");

        var wire = new MemoryStream();
        await AssertThrowsAsync<OperationCanceledException>(
            () => TransportFraming.WriteFrameAsync(wire, new byte[] { 1 }, cancellation.Token),
            "pre-cancelled write");
        AssertEqual(0L, wire.Length, "pre-cancelled write writes nothing");

        await AssertThrowsAsync<OperationCanceledException>(
            () => TransportFraming.WriteTextFrameAsync(wire, "cancelled", cancellation.Token),
            "pre-cancelled text write");
        AssertEqual(0L, wire.Length, "pre-cancelled text write writes nothing");
    }

    private static async Task Frame_ReadAndWriteCancellation()
    {
        using var readCancellation = new CancellationTokenSource();
        Task<byte[]?> readTask = TransportFraming.ReadFrameAsync(
            new BlockingReadStream(),
            readCancellation.Token);
        readCancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => readTask, "read cancelled while waiting");

        using var writeCancellation = new CancellationTokenSource();
        Task writeTask = TransportFraming.WriteFrameAsync(
            new BlockingWriteStream(),
            Encoding.UTF8.GetBytes("cancel"),
            writeCancellation.Token);
        writeCancellation.Cancel();
        await AssertThrowsAsync<OperationCanceledException>(() => writeTask, "write cancelled while waiting");
    }

    private static async Task Frame_PartialWriteFailureAndFlushFailure()
    {
        using var partial = new PartialFailingWriteStream();
        await AssertThrowsAsync<IOException>(
            () => TransportFraming.WriteFrameAsync(partial, Encoding.UTF8.GetBytes("partial")),
            "partial write failure propagates");
        AssertEqual(2L, partial.Length, "partial write left partial frame and must not be reused");

        using var flushFailure = new FlushFailingStream();
        await AssertThrowsAsync<IOException>(
            () => TransportFraming.WriteFrameAsync(flushFailure, Encoding.UTF8.GetBytes("flush")),
            "flush failure propagates");
        AssertTrue(flushFailure.Length > 0, "flush failure occurred after frame write");
    }

    private static Task Frame_LimitMatchesContractsConstant()
    {
        AssertEqual(ProtocolConstants.MaxMessageSizeBytes, TransportFraming.MaxMessageSizeBytes, "limit matches Contracts");
        AssertEqual(4, TransportFraming.LengthPrefixBytes, "length prefix is 4 bytes");
        return Task.CompletedTask;
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailureException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailureException($"{message}: expected '{expected}', got '{actual}'");
        }
    }

    private static void AssertThrows<TException>(Action action, string context) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private static async Task AssertThrowsAsync<TException>(Func<Task> action, string context) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{context}: expected {typeof(TException).Name}, got {ex.GetType().Name}");
        }

        throw new TestFailureException($"{context}: expected {typeof(TException).Name}");
    }

    private sealed class ChunkedReadStream(byte[] buffer, int maxChunk) : MemoryStream(buffer, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunk)], cancellationToken);
    }

    private sealed class BlockingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask<int>(WaitForCancellationAsync(cancellationToken));
        }

        private static async Task<int> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class BlockingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new ValueTask(WaitForCancellationAsync(cancellationToken));
        }

        private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class PartialFailingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int bytesToWrite = Math.Min(2, buffer.Length);
            Write(buffer.Span[..bytesToWrite]);
            return ValueTask.FromException(new IOException("Simulated partial write failure."));
        }
    }

    private sealed class FlushFailingStream : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return Task.FromException(new IOException("Simulated flush failure."));
        }
    }

    private sealed class TestFailureException(string message) : Exception(message);
}
