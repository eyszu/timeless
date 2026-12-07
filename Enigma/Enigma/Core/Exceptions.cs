namespace Enigma;

/// <summary>
/// Throw this from a handler to answer with a specific status. 4xx messages are shown to the client;
/// 5xx messages are only shown in development.
/// </summary>
public class HttpException : Exception
{
    public HttpException(int status, string? message = null, Exception? inner = null)
        : base(message ?? StatusText.Reason(status), inner)
    {
        Status = status;
    }

    public int Status { get; }

    /// <summary>Extra headers to send, for example <c>Allow</c> or <c>Retry-After</c>.</summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>();
}

/// <summary>A route or middleware was registered wrongly. The message says where.</summary>
public sealed class RouteException : Exception
{
    public RouteException(string message) : base(message)
    {
    }
}

/// <summary>The multipart or form body is malformed or over a limit.</summary>
public sealed class MultipartException : HttpException
{
    public MultipartException(string message, int status = 400) : base(status, message)
    {
    }
}
