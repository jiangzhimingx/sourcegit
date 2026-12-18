using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SourceGit.Contracts;

namespace SourceGit.Protocol;

public sealed record Fault(int Code, string Message);
public sealed record ReplyChunk(int Offset, int Size, ReadOnlyMemory<byte> Data);
public sealed record Frame
{
    [JsonPropertyName("jsonrpc")]
    public string Protocol { get; init; } = "2.0";
    public string Id { get; init; }
    public string Method { get; init; }
    public Query Params { get; init; }
    public Reply Result { get; init; }
    public Fault Error { get; init; }
    public ReplyChunk Chunk { get; init; }
    [JsonIgnore] public int PayloadBytes { get; init; }
    [JsonIgnore] public int PartCount { get; init; } = 1;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true,
    MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Frame))]
public partial class WireJson : JsonSerializerContext { }

public sealed class Wire(Stream input, Stream output)
{
    public const int Version = 4;
    public const int MaxFrame = 4 * 1024 * 1024;
    public const int MaxReply = 64 * 1024 * 1024;
    private const int PartSize = 1024 * 1024;
    private readonly BufferedStream _reader = new(input, 32768);
    private readonly SemaphoreSlim _writer = new(1);

    public async Task SendAsync(Frame frame, CancellationToken ct)
    {
        // Prepare the complete reply before sending its first part. A serialization
        // failure can still produce a regular RPC error without corrupting the stream.
        var limit = frame.Result == null ? MaxFrame : MaxReply;
        using var buffer = new BoundedBuffer(limit);
        JsonSerializer.Serialize(buffer, frame, WireJson.Default.Frame);
        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (bytes.Length <= MaxFrame)
            {
                await WritePartAsync(bytes, ct).ConfigureAwait(false);
            }
            else
            {
                // Keep the writer lock until the final part so even watcher
                // notifications cannot interleave with a partially sent response.
                for (var offset = 0; offset < bytes.Length; offset += PartSize)
                {
                    var part = bytes.Slice(offset, Math.Min(PartSize, bytes.Length - offset));
                    var packet = new Frame { Id = frame.Id, Chunk = new(offset, bytes.Length, part) };
                    await WritePartAsync(JsonSerializer.SerializeToUtf8Bytes(packet, WireJson.Default.Frame), ct).ConfigureAwait(false);
                }
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task WritePartAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.Length > MaxFrame)
            throw new InvalidDataException("RPC frame exceeds the size limit.");
        await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {data.Length}\r\n\r\n"), ct).ConfigureAwait(false);
        await output.WriteAsync(data, ct).ConfigureAwait(false);
    }

    // Requests are always single frames. Only the desktop accepts chunked replies.
    public async Task<Frame> ReceiveAsync(CancellationToken ct)
    {
        var frame = await ReadPartAsync(ct).ConfigureAwait(false);
        if (frame?.Chunk != null)
            throw new InvalidDataException("Unexpected chunked request.");
        return frame;
    }

    public async Task<Frame> ReceiveReplyAsync(CancellationToken ct)
    {
        var frame = await ReadPartAsync(ct).ConfigureAwait(false);
        if (frame?.Chunk == null)
            return frame;

        var id = frame.Id;
        int size = frame.Chunk.Size;
        if (string.IsNullOrEmpty(id) || size <= MaxFrame || size > MaxReply)
            throw new InvalidDataException("Invalid chunked response header.");

        // Grow only as data arrives. Do not allocate a remote-declared size up front.
        using var payload = new MemoryStream();
        var parts = 0;
        while (true)
        {
            if (frame.Chunk is not { } part || frame.Id != id || part.Size != size ||
                frame.Result != null || frame.Error != null || frame.Method != null || frame.Params != null ||
                part.Offset != payload.Length || part.Data.Length != Math.Min(PartSize, size - part.Offset))
                throw new InvalidDataException("Invalid or out-of-order response chunk.");

            payload.Write(part.Data.Span);
            parts++;
            if (payload.Length == size)
                break;
            frame = await ReadPartAsync(ct).ConfigureAwait(false) ?? throw new EndOfStreamException();
        }

        var result = JsonSerializer.Deserialize(payload.GetBuffer().AsSpan(0, size), WireJson.Default.Frame);
        if (result?.Protocol != "2.0" || result.Id != id || result.Result == null || result.Chunk != null ||
            result.Method != null || result.Params != null || result.Error != null)
            throw new InvalidDataException("Invalid reassembled RPC response.");
        return result with { PayloadBytes = size, PartCount = parts };
    }

    private async Task<Frame> ReadPartAsync(CancellationToken ct)
    {
        const string prefix = "Content-Length: ";
        byte[] header = new byte[64];
        var n = 0;
        while (true)
        {
            if (n == header.Length)
                throw new InvalidDataException("Invalid server header.");
            int read = await _reader.ReadAsync(header.AsMemory(n, 1), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (n == 0)
                    return null;
                throw new EndOfStreamException();
            }
            n++;
            if (n >= 4 && header.AsSpan(n - 4, 4).SequenceEqual("\r\n\r\n"u8))
                break;
        }

        var line = Encoding.ASCII.GetString(header, 0, n - 4);
        if (!line.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(line.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var size) || size <= 0 || size > MaxFrame)
            throw new InvalidDataException("Expected SourceGit RPC. Check server version and shell startup output.");

        byte[] data = new byte[size];
        await _reader.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        var frame = JsonSerializer.Deserialize(data, WireJson.Default.Frame);
        if (frame?.Protocol != "2.0" || frame.Id?.Length > 80)
            throw new InvalidDataException("Invalid RPC frame.");
        return frame with { PayloadBytes = size };
    }

    private sealed class BoundedBuffer(int limit) : MemoryStream
    {
        private void Check(int count)
        {
            if (Length + count > limit)
                throw new RepositoryException(limit == MaxReply ? "SSH response exceeds the 64 MiB limit." :
                    "SSH request exceeds the 4 MiB limit.", -32030);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }
    }
}
