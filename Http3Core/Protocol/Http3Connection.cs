using System.Collections.Concurrent;
using System.Net.Quic;
using System.Text;
using System.Threading.Channels;
using Http3Core.Http;

namespace Http3Core.Protocol;

public sealed class Http3Connection
{
    public Http3Settings? PeerSettings { get; private set; }
    public QuicStream? QpackEncoderStream { get; private set; }
    public Task Initialized => initialized.Task;
    public Task SectionAcknowledged => sectionAcknowledged.Task;
    public Task<long> StreamCancelled => streamCancelled.Task;

    public Http3Connection(QuicConnection connection) => this.connection = connection;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectionToken = connectionCts.Token;        

        // Open the server's own HTTP/3 control stream.
        await using var controlStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);

        // Identify it as an HTTP/3 control stream.
        await QuicVariableInteger.WriteAsync(controlStream, Http3StreamType.Control, cancellationToken);

        // Send the initial SETTINGS frame.
        var settings = new Http3Settings();

        settings.Set(Http3Settings.QpackMaxTableCapacity, 4096);
        settings.Set(Http3Settings.MaxFieldSectionSize, 65536);
        settings.Set(Http3Settings.QpackBlockedStreams, 10);
        settings.Set(0x21, 0);
        await Http3FrameWriter.WriteSettingsAsync(controlStream, settings, cancellationToken);

        Console.WriteLine("Server control stream opened.");
        Console.WriteLine("Server SETTINGS sent.");

        await OpenQpackStreamsAsync(cancellationToken);
        initialized.TrySetResult(true);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                QuicStream stream;

                try
                {
                    stream = await connection.AcceptInboundStreamAsync(cancellationToken);
                }
                catch (QuicException ex)
                {
                    Console.WriteLine($"QUIC connection closed: {ex.QuicError}");
                    break;
                }

                var task = HandleStreamAsync(stream, cancellationToken);
                activeStreams[stream.Id] = task;
                _ = RemoveCompletedStreamAsync(stream.Id, task);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine("HTTP/3 connection shutting down.");
        }
        finally
        {
            connectionCts.Cancel();
            Console.WriteLine($"Waiting for {activeStreams.Count} active stream handlers...");
            await Task.WhenAll([.. activeStreams.Values]);
            Console.WriteLine("All stream handlers finished.");
        }
    }

    public void RegisterOutstandingFieldSection(long streamId, bool referencesDynamicTable)
    {
        if (referencesDynamicTable)
            outstandingStreams.Add(streamId);
    }    

    public int GetOutstandingFieldSectionCount(long streamId) => outstandingStreams.GetOutstandingCount(streamId);

    public async Task CancelQpackStreamAsync(long streamId, CancellationToken cancellationToken = default)
    {
        if (qpackDecoderStream is null)
            throw new InvalidOperationException("QPACK decoder stream is not initialized.");

        var instruction = QpackDecoderStreamInstruction.EncodeStreamCancellation(streamId);
        await qpackDecoderStream.WriteAsync(instruction, cancellationToken);
    }

    public ValueTask<List<QpackHeaderField>> DecodeFieldSectionAsync(Stream stream, CancellationToken cancellationToken = default)
        => QpackFieldSectionDecoder.DecodeAsync(stream, peerDynamicTable, insertCountTracker, (ulong)peerDynamicTable.InsertCount,
            4096, cancellationToken: cancellationToken);

    async Task HandleStreamAsync(QuicStream stream, CancellationToken cancellationToken)
    {
        await using (stream)
        {
            try
            {
                if (stream.Type == QuicStreamType.Bidirectional)
                {
                    Console.WriteLine($"Received bidirectional stream {stream.Id}");
                    await HandleRequestStreamAsync(stream, cancellationToken);
                    return;
                }

                var streamType = await QuicVariableInteger.ReadAsync(stream, cancellationToken);

                Console.WriteLine($"Received unidirectional stream {stream.Id}, type: 0x{streamType:X}");

                switch (streamType)
                {
                    case Http3StreamType.Control:
                        await HandleControlStreamAsync(stream, cancellationToken);
                        break;

                    case Http3StreamType.Push:
                        Console.WriteLine("Push stream received.");
                        break;

                    case Http3StreamType.QpackEncoder:
                        if (Interlocked.Exchange(ref qpackEncoderStreamReceived, 1) != 0)
                            throw new Http3Exception(Http3ErrorCode.StreamCreationError, isConnectionError: true, "A second QPACK encoder stream was received.");
                        await HandleQpackStreamAsync(stream, "encoder", cancellationToken);
                        break;

                    case Http3StreamType.QpackDecoder:
                        if (Interlocked.Exchange(ref qpackDecoderStreamReceived, 1) != 0)
                            throw new Http3Exception(Http3ErrorCode.StreamCreationError, isConnectionError: true, "A second QPACK decoder stream was received.");

                        await HandleQpackStreamAsync(stream, "decoder", cancellationToken);
                        break;

                    default:
                        Console.WriteLine($"Ignoring unknown unidirectional stream type: 0x{streamType:X}");
                        await stream.CopyToAsync(Stream.Null, cancellationToken);
                        break;
                }
            }
            catch (Http3Exception ex)
            {
                Console.WriteLine($"HTTP/3 error on stream {stream.Id}: {ex.ErrorCode} - {ex.Message}");

                if (ex.IsConnectionError)
                {
                    Console.WriteLine("Closing HTTP/3 connection.");

                    try
                    {
                        await connection.CloseAsync((long)ex.ErrorCode, cancellationToken);
                    }
                    catch (QuicException closeException)
                    {
                        Console.WriteLine($"Connection close failed: {closeException.Message}");
                    }
                }
                else
                {
                    Console.WriteLine($"Aborting stream {stream.Id}.");

                    stream.Abort(QuicAbortDirection.Both, (long)ex.ErrorCode);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal connection shutdown.
            }
            catch (QuicException ex)
            {
                // QUIC transport errors are not HTTP/3 protocol errors.
                Console.WriteLine($"QUIC error on stream {stream.Id}: {ex.QuicError}");
            }
            catch (ChannelClosedException ex)
            {
                Console.WriteLine($"Channel closed on stream {stream.Id}: {ex.Message}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Unexpected error on stream {stream.Id}: {ex}");

                try
                {
                    await connection.CloseAsync((long)Http3ErrorCode.InternalError, cancellationToken);
                }
                catch (QuicException) { } // The connection may already be closed.
            }
        }
    }

    async Task HandleControlStreamAsync(QuicStream stream, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref controlStreamReceived, 1) != 0)
            throw new Http3Exception(Http3ErrorCode.StreamCreationError, isConnectionError: true, "A second HTTP/3 control stream was received.");
        
        Console.WriteLine("Control stream received.");

        // The first frame on a control stream MUST be SETTINGS.
        var frame = await Http3FrameReader.ReadAsync(stream, cancellationToken);
        if (frame.Type != Http3FrameType.Settings)
            throw new Http3Exception(Http3ErrorCode.MissingSettings, isConnectionError: true, "The first control stream frame must be SETTINGS.");

        Console.WriteLine("Initial SETTINGS frame received.");

        try
        {
            // Decode the SETTINGS payload.
            PeerSettings = await Http3Settings.DecodePayloadAsync(frame.Payload, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            throw new Http3Exception(Http3ErrorCode.SettingsError, isConnectionError: true, $"Invalid SETTINGS frame: {ex.Message}");
        }
        
        foreach (var setting in PeerSettings.Values)
            Console.WriteLine($"Setting 0x{setting.Key:X} = {setting.Value}");

        // Further control frames will be handled here later.
        // Keep the stream open and wait for more frames.
        while (true)
        {
            frame = await Http3FrameReader.ReadAsync(stream, cancellationToken);
            if (frame.Type == Http3FrameType.Settings)
                throw new Http3Exception(Http3ErrorCode.SettingsError, isConnectionError: true, "A SETTINGS frame must not occur more than once.");

            Console.WriteLine($"Control frame received: 0x{frame.Type:X}");
        }
    }

    async Task RemoveCompletedStreamAsync(long streamId, Task task)
    {
        try
        {
            await task;
        }
        finally
        {
            activeStreams.TryRemove(streamId, out _);
        }
    }

    async Task OpenQpackStreamsAsync(CancellationToken cancellationToken)
    {
        // QPACK encoder stream
        QpackEncoderStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);
        await QuicVariableInteger.WriteAsync(QpackEncoderStream, Http3StreamType.QpackEncoder, cancellationToken);

        // QPACK decoder stream
        qpackDecoderStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);

        await QuicVariableInteger.WriteAsync(qpackDecoderStream, Http3StreamType.QpackDecoder, cancellationToken);

        Console.WriteLine("QPACK encoder and decoder streams opened.");
    }

    async Task HandleQpackStreamAsync(QuicStream stream, string name, CancellationToken cancellationToken)
    {
        Console.WriteLine($"QPACK {name} stream received: {stream.Id}");

        if (name == "encoder")
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var previousInsertCount = peerDynamicTable.InsertCount;
                    bool success = await QpackEncoderStreamInstruction.TryReadAsync(
                        stream, peerDynamicTable, cancellationToken);
                    if (!success)
                        throw new Http3Exception(Http3ErrorCode.ClosedCriticalStream, isConnectionError: true,
                            "The QPACK encoder stream was closed.");

                    var newInsertCount = peerDynamicTable.InsertCount;
                    insertCountTracker.NotifyInsertCountChanged();
                    if (newInsertCount > previousInsertCount)
                    {
                        var increment = (ulong)(newInsertCount - previousInsertCount);
                        var instruction = QpackDecoderStreamInstruction.EncodeInsertCountIncrement(increment);
                        await WriteQpackDecoderInstructionAsync(instruction, cancellationToken);
                    }

                    Console.WriteLine($"QPACK Insert Count: {newInsertCount}");
                }
                catch (InvalidDataException ex)
                {
                    throw new Http3Exception(Http3ErrorCode.QpackEncoderStreamError, isConnectionError: true, ex.Message);
                }
                catch (EndOfStreamException ex)
                {
                    throw new Http3Exception(Http3ErrorCode.QpackEncoderStreamError, isConnectionError: true, $"Incomplete QPACK encoder instruction: {ex.Message}");
                }
                catch (QuicException ex)
                {
                    Console.WriteLine($"QUIC exception in QPACK {name} stream {stream.Id}: {ex.QuicError}, {ex.Message}");
                    throw;
                }                
            }
        }
        else
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var (success, instruction) = await QpackDecoderStreamInstruction.TryReadAsync(stream, cancellationToken);
                    if (!success)
                        throw new Http3Exception(Http3ErrorCode.ClosedCriticalStream, isConnectionError: true, "The QPACK decoder stream was closed.");

                    Console.WriteLine($"QPACK decoder instruction: {instruction.Type}: {instruction.Value}");
                    
                    switch (instruction.Type)
                    {
                        case QpackDecoderStreamInstructionType.SectionAcknowledgment:
                            outstandingStreams.Acknowledge((long)instruction.Value);
                            sectionAcknowledged.TrySetResult(true);
                            Console.WriteLine($"Section Acknowledgment received for stream {instruction.Value}");
                            break;
                        case QpackDecoderStreamInstructionType.StreamCancellation:
                            outstandingStreams.Cancel((long)instruction.Value);
                            streamCancelled.TrySetResult((long)instruction.Value);
                            Console.WriteLine($"Stream Cancellation received for stream {instruction.Value}");
                            Console.WriteLine(
                                $"Outstanding after cancellation: " +
                                $"{outstandingStreams.GetOutstandingCount((long)instruction.Value)}");
                            break;
                        case QpackDecoderStreamInstructionType.InsertCountIncrement:
                            // Already handled by the existing insert-count logic.
                            break;
                    }
                }
                catch (InvalidDataException ex)
                {
                    throw new Http3Exception(Http3ErrorCode.QpackDecoderStreamError, isConnectionError: true, ex.Message);
                }
                catch (EndOfStreamException ex)
                {
                    throw new Http3Exception(Http3ErrorCode.QpackDecoderStreamError, isConnectionError: true, $"Incomplete QPACK decoder instruction: {ex.Message}");
                }
            }
        }
    }

    async Task WriteQpackDecoderInstructionAsync(byte[] instruction, CancellationToken cancellationToken)
    {
        await qpackDecoderWriteLock.WaitAsync(cancellationToken);
        try
        {
            await qpackDecoderStream!.WriteAsync(instruction, cancellationToken);
        }
        finally
        {
            qpackDecoderWriteLock.Release();
        }
    }

    async Task HandleRequestStreamAsync(QuicStream stream, CancellationToken cancellationToken)
    {
        bool firstFrame = true;
        bool headersReceived = false;
        bool trailersReceived = false;

        Http3Request? request = null;

        using var requestBody = new MemoryStream();

        while (await Http3FrameReader.TryReadAsync(stream, cancellationToken) is { } frame)
        {
            // The first frame on a request stream must be HEADERS.
            if (firstFrame)
            {
                firstFrame = false;

                if (frame.Type != Http3FrameType.Headers)
                    throw new Http3Exception(Http3ErrorCode.FrameUnexpected, isConnectionError: true, "The first frame on a request stream must be HEADERS.");
            }

            switch (frame.Type)
            {
                case Http3FrameType.Headers:
                {
                    if (trailersReceived)
                        throw new Http3Exception(Http3ErrorCode.FrameUnexpected, isConnectionError: true, "Unexpected HEADERS frame after trailers.");

                    bool isTrailers = headersReceived;
                    bool referencesDynamicTable = false;

                    Console.WriteLine($"Received {(isTrailers ? "trailing " : "")}HEADERS frame on stream {stream.Id}");

                    using var payload = new MemoryStream(frame.Payload);

                    List<QpackHeaderField> fields;

                    // First: decode the QPACK field section.
                    try
                    {
                        fields = await QpackFieldSectionDecoder.DecodeAsync(payload, peerDynamicTable, insertCountTracker, (ulong)peerDynamicTable.InsertCount,
                            4096, () =>
                            {
                                if (!referencesDynamicTable)
                                {
                                    referencesDynamicTable = true;
                                    outstandingStreams.Add(stream.Id);
                                }
                            }, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new Http3Exception(Http3ErrorCode.QpackDecompressionFailed, isConnectionError: true, $"QPACK field section decoding failed: {ex.Message}");
                    }

                    // Second: acknowledge successful QPACK decoding.
                    if (referencesDynamicTable)
                    {
                        var instruction = QpackDecoderStreamInstruction.EncodeSectionAcknowledgment(stream.Id);
                        await WriteQpackDecoderInstructionAsync(instruction, cancellationToken);

                        Console.WriteLine($"Section Acknowledgment sent for stream {stream.Id}");
                    }

                    // Third: interpret the decoded fields.
                    try
                    {
                        if (isTrailers)
                        {
                            var trailers = Http3RequestParser.ParseTrailers(fields);

                            foreach (var trailer in trailers)
                                request!.Trailers.Add(trailer.Key, trailer.Value);

                            trailersReceived = true;

                            foreach (var trailer in request!.Trailers)
                                Console.WriteLine($"{trailer.Key}: {trailer.Value}");
                        }
                        else
                        {
                            request = Http3RequestParser.Parse(fields);
                            headersReceived = true;

                            Console.WriteLine($"{request.Method} {request.Path} ({request.Scheme})");

                            Console.WriteLine($"Authority: {request.Authority}");

                            foreach (var header in request.Headers)
                                Console.WriteLine($"{header.Key}: {header.Value}");
                        }
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new Http3Exception(Http3ErrorCode.MessageError, isConnectionError: false, $"Invalid HTTP request: {ex.Message}");
                    }

                    break;
                }

                case Http3FrameType.Data:
                {
                    if (!headersReceived)
                        throw new Http3Exception(Http3ErrorCode.FrameUnexpected, isConnectionError: true, "DATA received before HEADERS.");

                    if (trailersReceived)
                        throw new Http3Exception(Http3ErrorCode.FrameUnexpected, isConnectionError: true, "DATA received after trailers.");

                    await requestBody.WriteAsync(frame.Payload, cancellationToken);

                    break;
                }

                case Http3FrameType.CancelPush:
                case Http3FrameType.Settings:
                case Http3FrameType.PushPromise:
                case Http3FrameType.GoAway:
                case Http3FrameType.MaxPushId:
                    throw new Http3Exception(Http3ErrorCode.FrameUnexpected, isConnectionError: true, $"Frame type 0x{(ulong)frame.Type:X} is not permitted on a client request stream.");

                default:
                    Console.WriteLine($"Ignoring frame type 0x{(ulong)frame.Type:X}.");
                    break;
            }
        }

        if (firstFrame)
            throw new Http3Exception(Http3ErrorCode.RequestIncomplete, isConnectionError: false, "Request stream ended without HEADERS.");

        var body = requestBody.ToArray();

        Console.WriteLine($"Request completed on stream {stream.Id}, body length: {body.Length}");
        Console.WriteLine($"Trailer count: {request!.Trailers.Count}");

        // Create response.
        var response = new Http3Response
        {
            StatusCode = 200
        };

        response.Headers.Add("content-type", "text/html");
        await Http3ResponseWriter.WriteHeadersAsync(stream, response, cancellationToken);

        //var responseBody = Encoding.UTF8.GetBytes("<html><head><link rel=\"icon\" href=\"data:,\"></head><body><h1>HTTP 3 Test</h1>Das ist ein HTTP Test</body></html>");
        var responseBody = Encoding.UTF8.GetBytes("<html><head></head><body><h1>HTTP 3 Test</h1>Das ist ein HTTP Test</body></html>");
        int chunkSize = responseBody.Length / 3;
        
        await Http3ResponseWriter.WriteDataAsync(stream, responseBody.AsMemory(0, chunkSize), cancellationToken);
        await Task.Delay(500, cancellationToken);

        await Http3ResponseWriter.WriteDataAsync(stream, responseBody.AsMemory(chunkSize, chunkSize), cancellationToken);
        await Task.Delay(500, cancellationToken);

        await Http3ResponseWriter.WriteDataAsync(stream, responseBody.AsMemory(chunkSize * 2), cancellationToken);

        stream.CompleteWrites();
    }
    
    async Task SendQpackStreamCancellationAsync(long streamId, CancellationToken cancellationToken)
    {
        var instruction = QpackDecoderStreamInstruction.EncodeStreamCancellation(streamId);
        await WriteQpackDecoderInstructionAsync(instruction, cancellationToken);
        Console.WriteLine($"Stream Cancellation sent for stream {streamId}");
    }
    
    readonly QuicConnection connection;
    readonly ConcurrentDictionary<long, Task> activeStreams = [];
    readonly QpackDynamicTable peerDynamicTable = new(4096);
    readonly QpackInsertCountTracker insertCountTracker = new();
    readonly SemaphoreSlim qpackDecoderWriteLock = new(1, 1);
    readonly TaskCompletionSource<bool> initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly QpackOutstandingStreamManager outstandingStreams = new();
    readonly TaskCompletionSource<bool> sectionAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);    
    readonly TaskCompletionSource<long> streamCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    QuicStream? qpackDecoderStream;
    int controlStreamReceived;
    int qpackEncoderStreamReceived;
    int qpackDecoderStreamReceived;    
}

