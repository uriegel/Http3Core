namespace Http3Core.Protocol;

public static class Http3FrameReader
{
    public static async ValueTask<Http3Frame> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var type = await QuicVariableInteger.ReadAsync(stream, cancellationToken);
        return await ReadFrameAsync(stream, (Http3FrameType)type, cancellationToken);
    }

    public static async ValueTask<Http3Frame?> TryReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var (success, type) = await QuicVariableInteger.TryReadAsync(stream, cancellationToken);
        if (!success)
            return null;

        return await ReadFrameAsync(stream, (Http3FrameType)type, cancellationToken);
    }

    static async ValueTask<Http3Frame> ReadFrameAsync(Stream stream, Http3FrameType type, CancellationToken cancellationToken)
    {
        try
        {
            var length = await QuicVariableInteger.ReadAsync(stream, cancellationToken);
            if (length > int.MaxValue)
                throw new Http3Exception(Http3ErrorCode.FrameError, isConnectionError: true, "HTTP/3 frame is too large.");

            var payload = new byte[(int)length];
            if (payload.Length > 0)
                await stream.ReadExactlyAsync(payload, cancellationToken);

            return new Http3Frame(type, payload);
        }
        catch (EndOfStreamException ex)
        {
            throw new Http3Exception(Http3ErrorCode.FrameError, isConnectionError: true, $"Incomplete HTTP/3 frame: {ex.Message}");
        }
    }
}

