namespace Http3Core.Protocol;

public sealed class Http3Exception : Exception
{
    public Http3ErrorCode ErrorCode { get; }
    public bool IsConnectionError { get; }

    public Http3Exception(Http3ErrorCode errorCode, bool isConnectionError, string message)
        : base(message)
    {
        ErrorCode = errorCode;
        IsConnectionError = isConnectionError;
    }
}