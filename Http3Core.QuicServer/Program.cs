using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CsTools.Extensions;
using Http3Core.Http;

using static CsTools.Functional.Memoization;

var server = new Http3Server
{
    Port = 4433,
    CertificateProvider = CertificateLoader.Get,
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

await server.StartAsync();
Console.WriteLine("Http 3 server started");
Console.ReadLine();
await server.StopAsync();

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

static class CertificateLoader
{
    public static Func<X509Certificate2> Get { get; } = Memoize(InitCertificate);

    static X509Certificate2 InitCertificate()
    {
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            Certificate.EncryptDirectory.AppendPath("certificate.pfx"),
            Certificate.GetPfxPassword());
        Console.WriteLine($"Certificate loaded: {certificate.Subject}");
        Console.WriteLine($"Valid until: {certificate.NotAfter}");
        return certificate;
    }
}