using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SourceGit.Contracts;

namespace SourceGit.Protocol;

public sealed record Fault(int Code, string Message);
public sealed record Frame
{
    [JsonPropertyName("jsonrpc")]
    public string Protocol { get; init; } = "2.0";
    public string Id { get; init; }
    public string Method { get; init; }
    public Query Params { get; init; }
    public Reply Result { get; init; }
    public Fault Error { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true,
    MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Frame))]
public partial class WireJson : JsonSerializerContext { }

public sealed class Wire(Stream input, Stream output)
{
    public const int Version = 2;
    private const int MaxFrame = 4 * 1024 * 1024;
    private readonly BufferedStream _reader = new(input, 32768);
    private readonly SemaphoreSlim _writer = new(1);

    public async Task SendAsync(Frame frame, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(frame, WireJson.Default.Frame);
        if (bytes.Length > MaxFrame)
            throw new RepositoryException("Response too large. Narrow the query.", -32030);
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"), ct).ConfigureAwait(false);
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writer.Release();
        }
    }

    public async Task<Frame> ReceiveAsync(CancellationToken ct)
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
        return frame;
    }
}
