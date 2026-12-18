using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Http3Core.Protocol;

namespace Http3Core.Http;

public sealed class Http3Server
{
    public Http3RequestHandler? RequestHandler { get; set; }
    public Func<X509Certificate2>? CertificateProvider { get; set; }
    public int Port { get; set; } = 443;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (CertificateProvider is null)
            throw new InvalidOperationException("CertificateProvider is not configured.");

        if (listener is not null)
            throw new InvalidOperationException("HTTP/3 server is already running.");            

        if (shutdown.IsCancellationRequested)
        {
            shutdown.Dispose();
            shutdown = new CancellationTokenSource();
        }            

        var listenerOptions = new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Any, Port),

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
                        ServerCertificate = CertificateProvider(),
                        ApplicationProtocols = [new SslApplicationProtocol("h3")],
                        EnabledSslProtocols = SslProtocols.Tls13
                    }
                })
        };

        listener = await QuicListener.ListenAsync(listenerOptions, cancellationToken);
        acceptTask = AcceptConnectionsAsync(shutdown.Token);
    }

    public async Task StopAsync()
    {
        if (listener is null)
            return;

        try
        {
            shutdown.Cancel();
            await listener.DisposeAsync();

            if (acceptTask is not null)
                await acceptTask;

            var activeConnections = connections.Keys.ToArray();
            await Task.WhenAll(activeConnections.Select(async connection =>
            {
                try
                {
                    await connection.CloseAsync(0x100);
                }
                catch (QuicException)
                {
                    // Connection already closed.
                }
                catch (ObjectDisposedException)
                {
                    // Connection already disposed.
                }
            }));

            await Task.WhenAll(connections.Values);
        }
        finally
        {
            listener = null;
        }
    }

    async Task AcceptConnectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var connection = await listener!.AcceptConnectionAsync(cancellationToken);
                var task = HandleConnectionAsync(connection);
                connections.TryAdd(connection, task);
                if (task.IsCompleted)
                    connections.TryRemove(connection, out _);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    async Task HandleConnectionAsync(QuicConnection connection)
    {
        await using (connection)
        {
            try
            {
                var http3Connection = new Http3Connection(connection, this);
                await http3Connection.RunAsync();
            }
            catch (QuicException)
            {
                // Connection closed or aborted.
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"HTTP/3 connection error: {ex}");
            }
            finally
            {
                _ = connections.TryRemove(connection, out _);
            }            
        }
    }

    QuicListener? listener;
    Task? acceptTask;
    CancellationTokenSource shutdown = new();
    readonly ConcurrentDictionary<QuicConnection, Task> connections = new();
}