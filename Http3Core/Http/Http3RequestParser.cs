using Http3Core.Protocol;

namespace Http3Core.Http;

public static class Http3RequestParser
{
    public static Http3Request Parse(IReadOnlyList<QpackHeaderField> fields)
    {
        var request = new Http3Request();

        bool regularHeaderSeen = false;
        HashSet<string> pseudoHeaders = [];

        foreach (var field in fields)
        {
            if (field.Name != field.Name.ToLowerInvariant())
                throw new InvalidDataException($"HTTP/3 header names must be lowercase: {field.Name}");
        
            if (field.Name.StartsWith(':'))
            {
                if (regularHeaderSeen)
                    throw new InvalidDataException("Pseudo-headers must precede regular headers.");

                if (!pseudoHeaders.Add(field.Name))
                    throw new InvalidDataException($"Duplicate pseudo-header: {field.Name}");

                switch (field.Name)
                {
                    case ":method":
                        request.Method = field.Value;
                        break;

                    case ":scheme":
                        request.Scheme = field.Value;
                        break;

                    case ":authority":
                        request.Authority = field.Value;
                        break;

                    case ":path":
                        request.Path = field.Value;
                        break;

                    default:
                        throw new InvalidDataException($"Unknown request pseudo-header: {field.Name}");
                }
            }
            else
            {
                regularHeaderSeen = true;

                if (!IsValidHeaderName(field.Name))
                    throw new InvalidDataException($"Invalid HTTP header name: {field.Name}");                

                if (!request.Headers.TryAdd(field.Name, field.Value))
                    throw new InvalidDataException($"Duplicate header: {field.Name}");
            }
        }

        if (string.IsNullOrEmpty(request.Method))
            throw new InvalidDataException("Missing :method pseudo-header.");

        if (string.IsNullOrEmpty(request.Scheme))
            throw new InvalidDataException("Missing :scheme pseudo-header.");

        if (string.IsNullOrEmpty(request.Authority))
            throw new InvalidDataException("Missing :authority pseudo-header.");

        if (string.IsNullOrEmpty(request.Path))
            throw new InvalidDataException("Missing :path pseudo-header.");

        return request;
    }

    public static Dictionary<string, string> ParseTrailers(IReadOnlyList<QpackHeaderField> fields)
    {
        var trailers = new Dictionary<string, string>();

        foreach (var field in fields)
        {
            if (field.Name.StartsWith(':'))
                throw new InvalidDataException("Pseudo-headers are not permitted in trailers.");

            if (!trailers.TryAdd(field.Name, field.Value))
                throw new InvalidDataException($"Duplicate trailer: {field.Name}");
        }

        return trailers;
    }    

    static bool IsValidHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        foreach (char c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
                continue;

            if ("!#$%&'*+-.^_`|~".Contains(c))
                continue;

            return false;
        }

        return true;
    }    
}