using System.Collections.Concurrent;
using System.Net.Quic;
using System.Text;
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
                        await HandleQpackStreamAsync(stream, "encoder", cancellationToken);
                        break;

                    case Http3StreamType.QpackDecoder:
                        await HandleQpackStreamAsync(stream, "decoder", cancellationToken);
                        break;

                    default:
                        Console.WriteLine(
                            $"Unknown stream type: 0x{streamType:X}");
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal connection shutdown.
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Stream {stream.Id} failed: {ex.Message}");
            }
        }
    }

    async Task HandleControlStreamAsync(QuicStream stream, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref controlStreamReceived, 1) != 0)
            throw new InvalidDataException("A second HTTP/3 control stream was received.");

        Console.WriteLine("Control stream received.");

        // The first frame on a control stream MUST be SETTINGS.
        var frame = await Http3FrameReader.ReadAsync(stream, cancellationToken);
        if (frame.Type != Http3FrameWriter.SettingsFrameType)
            throw new InvalidDataException("The first control stream frame must be SETTINGS.");

        Console.WriteLine("Initial SETTINGS frame received.");

        // Decode the SETTINGS payload.
        PeerSettings = await Http3Settings.DecodePayloadAsync(frame.Payload, cancellationToken);
        foreach (var setting in PeerSettings.Values)
            Console.WriteLine($"Setting 0x{setting.Key:X} = {setting.Value}");

        // Further control frames will be handled here later.
        // Keep the stream open and wait for more frames.
        while (true)
        {
            frame = await Http3FrameReader.ReadAsync(stream, cancellationToken);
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
                var previousInsertCount = peerDynamicTable.InsertCount;
                await QpackEncoderStreamInstruction.ReadAsync(stream, peerDynamicTable, cancellationToken);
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
        }
        else
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var instruction = await QpackDecoderStreamInstruction.ReadAsync(stream, cancellationToken);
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
        bool headersReceived = false;
        bool referencesDynamicTable = false;

        using var requestBody = new MemoryStream();
        while (await Http3FrameReader.TryReadAsync(stream, cancellationToken) is { } frame)
        {
            switch (frame.Type)
            {
                case 0x01: // HEADERS
                    {
                        if (headersReceived)
                            throw new InvalidDataException("Unexpected additional HEADERS frame.");

                        headersReceived = true;
                        Console.WriteLine($"Received HEADERS frame on stream {stream.Id}");

                        using var payload = new MemoryStream(frame.Payload);
                        try
                        {
                            var fields = await QpackFieldSectionDecoder.DecodeAsync(payload, peerDynamicTable, insertCountTracker,
                                (ulong)peerDynamicTable.InsertCount, 4096, () =>
                                {
                                    if (!referencesDynamicTable)
                                    {
                                        referencesDynamicTable = true;
                                        outstandingStreams.Add(stream.Id);
                                    }
                                },
                                cancellationToken);

                            var request = Http3RequestParser.Parse(fields);
                            Console.WriteLine($"{request.Method} {request.Path} ({request.Scheme})");
                            Console.WriteLine($"Authority: {request.Authority}");
                            foreach (var header in request.Headers)
                                Console.WriteLine($"{header.Key}: {header.Value}");
                        }
                        catch
                        {
                            if (referencesDynamicTable)
                                await SendQpackStreamCancellationAsync(stream.Id, cancellationToken);

                            throw;
                        }

                        if (referencesDynamicTable)
                        {
                            byte[] instruction = QpackDecoderStreamInstruction .EncodeSectionAcknowledgment(stream.Id);
                            await WriteQpackDecoderInstructionAsync(instruction, cancellationToken);
                            Console.WriteLine($"Section Acknowledgment sent for stream {stream.Id}");
                        }

                        break;
                    }

                case 0x00: // DATA
                    {
                        if (!headersReceived)
                            throw new InvalidDataException("DATA received before HEADERS.");

                        await requestBody.WriteAsync(frame.Payload, cancellationToken);
                        break;
                    }

                default:
                    Console.WriteLine($"Ignoring frame type 0x{frame.Type:X}.");
                    break;
            }
        }

        if (!headersReceived)
            throw new InvalidDataException("Request contains no HEADERS frame.");

        byte[] body = requestBody.ToArray();
        Console.WriteLine($"Request completed on stream {stream.Id}, body length: {body.Length}");

        // QPACK field section:
        //   Required Insert Count: 0
        //   Delta Base: 0
        //   :status: 200 (static table index 25)
        //   content-type: text/plain (literal name and value)
        byte[] responseHeaders =
        [
            0x00, 0x00,             // QPACK field section prefix
            0xD9,                   // Indexed Field Line: static index 25 (:status 200)
            0x27, 0x05,             // Literal name, length 12 (prefix integer continuation)
            .. Encoding.ASCII.GetBytes("content-type"),
            0x0A,                   // Value length 10
            .. Encoding.ASCII.GetBytes("text/plain")
        ];
        byte[] responseBody = Encoding.UTF8.GetBytes("Hello from Http3Core!");

        // Send response HEADERS.
        await Http3FrameWriter.WriteAsync(stream, 0x01, responseHeaders);
        Console.WriteLine("Response HEADERS sent.");

        // Send response DATA.
        await Http3FrameWriter.WriteAsync(stream, 0x00, responseBody);
        Console.WriteLine("Response DATA sent.");

        // Finish the server's sending direction.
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
}

