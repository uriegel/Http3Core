namespace Http3Core.Http;

public delegate ValueTask Http3RequestHandler(Http3Request request, Http3Response response, CancellationToken cancellationToken);