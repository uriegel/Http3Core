using System.Net.Quic;
using Http3Core.Protocol;

namespace Http3Core.Http;

public static class Http3ResponseWriter
{
    public static byte[] EncodeHeaders(Http3Response response)
    {
        var representations = new List<QpackEncodedRepresentation>
        {
            QpackHeaderFieldEncoder.EncodeIndexedStaticRepresentation(GetStatusCodeIndex(response.StatusCode))
        };

        foreach (var header in response.Headers)
            representations.Add(QpackHeaderFieldEncoder.EncodeLiteralWithLiteralNameRepresentation(header.Key, header.Value));

        var encoded = QpackFieldSectionEncoder.Encode(requiredInsertCount: 0, baseIndex: 0, representations, maximumTableCapacity: 4096);
        return encoded.Data;
    }

    public static async ValueTask WriteHeadersAsync(QuicStream stream, Http3Response response, CancellationToken cancellationToken = default)
    {
        var responseHeaders = EncodeHeaders(response);
        await Http3FrameWriter.WriteAsync(stream, Http3FrameType.Headers, responseHeaders, cancellationToken);
    }

    public static async ValueTask WriteDataAsync(QuicStream stream, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty)
            return;

        await Http3FrameWriter.WriteAsync(stream, Http3FrameType.Data, data, cancellationToken);
    }

    public static async ValueTask WriteBodyStreamAsync(QuicStream stream, Http3Response response, CancellationToken cancellationToken = default)
    {
        if (response.BodyStream is null)
            return;

        await foreach (var chunk in response.BodyStream.WithCancellation(cancellationToken))
            await WriteDataAsync(stream, chunk, cancellationToken);
    }
    
    public static async ValueTask WriteResponseAsync(QuicStream stream, Http3Response response, CancellationToken cancellationToken = default)
    {
        await WriteHeadersAsync(stream, response, cancellationToken);

        if (response.HeadersOnly)
        {
            stream.CompleteWrites();
            return;
        }
        
        if (response.BodyStream is not null)
            await WriteBodyStreamAsync(stream, response, cancellationToken);
        else if (response.Body.Length > 0)
            await WriteDataAsync(stream, EncodeBody(response), cancellationToken);

        stream.CompleteWrites();
    }

    static int GetStatusCodeIndex(int statusCode)
        => statusCode switch
        {
            200 => 25,
            204 => 26,
            206 => 27,
            304 => 28,
            400 => 29,
            404 => 30,
            421 => 31,
            425 => 32,
            500 => 33,
            _ => throw new NotSupportedException($"Status code {statusCode} is not in the QPACK static table.")
        };

    public static byte[] EncodeBody(Http3Response response)
        => response.Body.ToArray();
}