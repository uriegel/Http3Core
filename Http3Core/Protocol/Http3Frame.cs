namespace Http3Core.Protocol;

public sealed record Http3Frame(
    Http3FrameType Type,
    byte[] Payload
);

