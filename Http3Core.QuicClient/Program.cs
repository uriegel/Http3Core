using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using Http3Core.Protocol;

var connectionOptions = new QuicClientConnectionOptions
{
    RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 5000),

    MaxInboundUnidirectionalStreams = 3,

    DefaultStreamErrorCode = 0x100,
    DefaultCloseErrorCode = 0x100,

    ClientAuthenticationOptions = new SslClientAuthenticationOptions
    {
        TargetHost = "uriegel.de",

        ApplicationProtocols =
        [
            new SslApplicationProtocol("myquic-test")
        ],

        EnabledSslProtocols = SslProtocols.Tls13
    }
};

Console.WriteLine("Connecting to QUIC server...");

await using var connection = await QuicConnection.ConnectAsync(connectionOptions);

Console.WriteLine("QUIC connection established!");
Console.WriteLine($"Remote endpoint: {connection.RemoteEndPoint}");
Console.WriteLine($"Negotiated ALPN: {connection.NegotiatedApplicationProtocol}");

// Start HTTP/3 connection management.
using var cancellation = new CancellationTokenSource();

var http3Connection = new Http3Connection(connection);
var http3Task = http3Connection.RunAsync(cancellation.Token);
Console.WriteLine("HTTP/3 connection started.");

await http3Connection.Initialized;

var encoderStream = http3Connection.QpackEncoderStream!;
Console.WriteLine($"Client encoder stream ID: {encoderStream.Id}");
byte[] instruction1 = QpackEncoderStreamInstruction.EncodeSetDynamicTableCapacity(4096);
byte[] instruction2 = QpackEncoderStreamInstruction.EncodeInsertWithoutNameReference("x-custom-header", "hello");
Console.WriteLine($"Writing capacity: {Convert.ToHexString(instruction1)}");
await encoderStream.WriteAsync(instruction1);
Console.WriteLine($"Writing insertion: {Convert.ToHexString(instruction2)}");
await encoderStream.WriteAsync(instruction2);

Console.WriteLine("QPACK encoder instructions written.");

var requestStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
var representations = new List<QpackEncodedRepresentation>
{
    QpackHeaderFieldEncoder.EncodeIndexedStaticRepresentation(17), // :method: GET
    QpackHeaderFieldEncoder.EncodeIndexedStaticRepresentation(23), // :scheme: https
    QpackHeaderFieldEncoder.EncodeLiteralWithNameReferenceStaticRepresentation(0, "localhost:5000"), // :authority
    QpackHeaderFieldEncoder.EncodeIndexedStaticRepresentation(1),  // :path: /
    QpackHeaderFieldEncoder.EncodeLiteralWithLiteralNameRepresentation("user-agent", "Http3Core")
};
var encoded = QpackFieldSectionEncoder.Encode(requiredInsertCount: 0, baseIndex: 0, representations, maximumTableCapacity: 4096);
byte[] fieldSection = encoded.Data;

// Register the dynamic-table reference before sending HEADERS.
if (encoded.ReferencesDynamicTable)
    http3Connection.RegisterOutstandingFieldSection(requestStream.Id, referencesDynamicTable: true);
await Http3FrameWriter.WriteAsync(requestStream, 0x01, fieldSection);

Console.WriteLine(
    $"Outstanding before ACK: " +
    $"{http3Connection.GetOutstandingFieldSectionCount(requestStream.Id)}");

// Signal that the request is complete.
requestStream.CompleteWrites();

// Wait for the server's Section Acknowledgment.
// NOT NOW await http3Connection.SectionAcknowledged;

Console.WriteLine($"Outstanding after ACK: " +
    $"{http3Connection.GetOutstandingFieldSectionCount(requestStream.Id)}");

await ReadResponseAsync(requestStream, http3Connection, cancellation.Token);    

Console.WriteLine("HTTP/3 connection closed.");

static async Task ReadResponseAsync(QuicStream stream, Http3Connection http3Connection, CancellationToken cancellationToken = default)
{
    var headersReceived = false;            
    var body = new MemoryStream();
    while (await Http3FrameReader.TryReadAsync(stream, cancellationToken) is { } frame)
    {
        switch (frame.Type)
        {
            case 0x01: // HEADERS
            {
                if (headersReceived)
                    throw new InvalidDataException("Unexpected additional HEADERS frame.");

                headersReceived = true;

                using var payload = new MemoryStream(frame.Payload);
                var fields = await http3Connection.DecodeFieldSectionAsync(payload, cancellationToken);

                Console.WriteLine("Response headers:");
                foreach (var field in fields)
                    Console.WriteLine($"{field.Name}: {field.Value}");

                break;
            }

            case 0x00: // DATA
            {
                if (!headersReceived)
                    throw new InvalidDataException("DATA received before HEADERS.");

                await body.WriteAsync(frame.Payload, cancellationToken);
                break;
            }

            default:
                Console.WriteLine($"Ignoring response frame type 0x{frame.Type:X}.");
                break;
        }
    }

    if (!headersReceived)
        throw new InvalidDataException("Response contains no HEADERS frame.");

    string responseBody = Encoding.UTF8.GetString(body.ToArray());

    Console.WriteLine();
    Console.WriteLine("Response body:");
    Console.WriteLine(responseBody);
}