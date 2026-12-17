using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CsTools.Extensions;
using Http3Core.Http;
using Http3Core.Protocol;

var certificate = X509CertificateLoader.LoadPkcs12FromFile(
    Certificate.EncryptDirectory.AppendPath("certificate.pfx"),
    Certificate.GetPfxPassword());

Console.WriteLine($"Certificate loaded: {certificate.Subject}");
Console.WriteLine($"Valid until: {certificate.NotAfter}");

var listenerOptions = new QuicListenerOptions
{
    ListenEndPoint = new IPEndPoint(IPAddress.Any, 4433),

    ApplicationProtocols =
    [
        new SslApplicationProtocol("h3")
    ],

    ConnectionOptionsCallback = (_, _, _) =>
        ValueTask.FromResult(new QuicServerConnectionOptions
        {
            MaxInboundUnidirectionalStreams = 3,

            DefaultStreamErrorCode = 0x100,
            DefaultCloseErrorCode = 0x100,

            ServerAuthenticationOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ApplicationProtocols = [ new SslApplicationProtocol("h3") ],
                EnabledSslProtocols = SslProtocols.Tls13
            }
        })
};

var server = new Http3Server
{
    RequestHandler = async (request, response, cancellationToken) =>
    {
        if (request.Method == "POST")
        {
            var message = JsonSerializer.Deserialize<ClientMessage>(request.GetBodyText());
            if (message is not null)
                Console.WriteLine($"Client {message.Id}: {message.Message}");

            response.Headers.Add("content-type", "text/plain");
            response.Body.Write("JSON received"u8);
        }
        else
        {
            response.Headers.Add("content-type", "text/html; charset=utf-8");
            response.BodyStream = GenerateBodyAsync();
        }
        response.StatusCode = 200;
    }
};
await using var listener = await QuicListener.ListenAsync(listenerOptions);

Console.WriteLine($"QUIC server listening on {listener.LocalEndPoint}");

while (true)
{
    var connection = await listener.AcceptConnectionAsync();

    Console.WriteLine($"Connection established: {connection.RemoteEndPoint}");

    _ = HandleConnectionAsync(connection);
}

async Task HandleConnectionAsync(QuicConnection connection)
{
    await using (connection)
    {
        try
        {
            Console.WriteLine("Handling connection...");

            var http3Connection = new Http3Connection(connection, server);

            await http3Connection.RunAsync();

            Console.WriteLine("HTTP/3 connection closed.");
        }
        catch (QuicException ex)
        {
            Console.WriteLine($"QUIC error: {ex.QuicError}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Connection error: {ex}");
        }
    }
}

static async IAsyncEnumerable<ReadOnlyMemory<byte>> GenerateBodyAsync()
{
    yield return Encoding.UTF8.GetBytes("<html><body><h1>HTTP/3 Streaming</h1>");
    await Task.Delay(1000);
    yield return Encoding.UTF8.GetBytes("<p>First delayed chunk</p>");
    await Task.Delay(1000);
    yield return Encoding.UTF8.GetBytes("<p>Second delayed chunk</p></body></html>");
}

sealed class ClientMessage
{
    public int Id { get; set; }
    public string Message { get; set; } = "";
    public DateTime Timestamp { get; set; }
}