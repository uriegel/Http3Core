namespace Http3Core.Http;

public sealed class Http3Response
{
    public int StatusCode { get; set; } = 200;

    public Dictionary<string, string> Headers { get; } = [];

    public MemoryStream Body { get; } = new();

    public IAsyncEnumerable<ReadOnlyMemory<byte>>? BodyStream { get; set; }
}