using System.Text;

namespace Http3Core.Http;

public sealed class Http3Request
{
    public string Method { get; internal set; } = "";
    public string Scheme { get; internal set; } = "";
    public string Authority { get; internal set; } = "";
    public string Path { get; internal set; } = "";

    public Dictionary<string, string> Headers { get; } = [];
    public Dictionary<string, string> Trailers { get; } = [];

    public MemoryStream Body { get; } = new();
    public byte[] GetBodyBytes() => Body.ToArray();
    public string GetBodyText(Encoding? encoding = null) => (encoding ?? Encoding.UTF8).GetString(Body.ToArray());
}