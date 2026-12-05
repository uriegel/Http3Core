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

    static int GetStatusCodeIndex(int statusCode)
    {
        return statusCode switch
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
    }

    public static byte[] EncodeBody(Http3Response response)
        => response.Body.ToArray();
}