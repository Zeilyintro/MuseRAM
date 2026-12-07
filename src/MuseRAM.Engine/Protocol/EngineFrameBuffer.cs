using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;

namespace MuseRAM.Engine.Protocol;

// One reader and one writer belong to each connection. Never rent from the shared pool.
internal sealed class EngineFrameBuffer : IBufferWriter<byte>, IDisposable
{
    internal const int RetainedCapacityLimit = 4 * 1024 * 1024;
    private byte[]? _bytes;
    private int _written;
    private Utf8JsonWriter? _writer;
    internal int Capacity => _bytes?.Length ?? 0;
    internal byte[]? Storage => _bytes;
    private const int MaximumFrameBytes = EngineMessageCodec.MaximumPayloadBytes + 4;

    public void Advance(int count)
    {
        if (count < 0 || (long)_written + count > Capacity) throw new ArgumentOutOfRangeException(nameof(count));
        if ((long)_written + count > MaximumFrameBytes) throw new ArgumentException("Engine message is too large.");
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    { Ensure(sizeHint); return _bytes!.AsMemory(_written); }
    public Span<byte> GetSpan(int sizeHint = 0)
    { Ensure(sizeHint); return _bytes!.AsSpan(_written); }

    private void Ensure(int sizeHint)
    {
        var required = (long)_written + Math.Max(1, sizeHint);
        // Utf8JsonWriter may reserve 6x a string's UTF-8 size for escaping even when
        // its actual ASCII output fits the protocol. Advance enforces the wire limit.
        if (required > MaximumFrameBytes * 6L) throw new ArgumentException("Engine message is too large.");
        if (required <= Capacity) return;
        Array.Resize(ref _bytes, (int)Math.Min(MaximumFrameBytes * 6L, Math.Max(required, Math.Max(4096L, Capacity * 2L))));
    }

    internal ReadOnlyMemory<byte> Encode(EngineMessage message)
    {
        _written = 0;
        Ensure(4);
        _written = 4;
        if (_writer is null) _writer = new(this);
        else _writer.Reset(this);
        try
        {
            JsonSerializer.Serialize(_writer, message, EngineJsonContext.Default.EngineMessage);
            _writer.Flush();
        }
        catch
        {
            // Dispose flushes pending bytes. Reset first so a rejected frame cannot throw
            // again during transport cleanup and prevent Completion/connection release.
            _writer.Reset(this);
            throw;
        }
        BinaryPrimitives.WriteInt32LittleEndian(_bytes, _written - 4);
        return _bytes.AsMemory(0, _written);
    }

    internal async ValueTask<EngineDecodeResult> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        _written = 0;
        Ensure(4);
        if (await FillAsync(stream, _bytes!.AsMemory(0, 4), cancellationToken).ConfigureAwait(false) is var count && count != 4)
            return new(count == 0 ? EngineDecodeStatus.EndOfStream : EngineDecodeStatus.NeedMoreData);
        var length = BinaryPrimitives.ReadInt32LittleEndian(_bytes);
        if (length <= 0 || length > EngineMessageCodec.MaximumPayloadBytes) return new(EngineDecodeStatus.InvalidLength);
        // Preserve the prefix when growing. Decoding completes before this storage can be reused.
        Ensure(length + 4);
        if (await FillAsync(stream, _bytes.AsMemory(4, length), cancellationToken).ConfigureAwait(false) != length)
            return new(EngineDecodeStatus.NeedMoreData);
        return EngineMessageCodec.Decode(_bytes.AsSpan(0, length + 4), out _);
    }

    private static async ValueTask<int> FillAsync(Stream stream, Memory<byte> target, CancellationToken token)
    {
        var read = 0;
        while (read < target.Length)
        {
            var count = await stream.ReadAsync(target[read..], token).ConfigureAwait(false);
            if (count == 0) break;
            read += count;
        }
        return read;
    }

    internal void ReleaseOversized()
    {
        if (Capacity <= RetainedCapacityLimit) return;
        // Reset also drops the writer's Memory pointing into the old array.
        _writer?.Dispose();
        _writer = null;
        _bytes = null;
        _written = 0;
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _writer = null;
        _bytes = null;
        _written = 0;
    }
}
