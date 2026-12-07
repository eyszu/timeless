using System.Text;

namespace Enigma;

public static class StatusText
{
    private static readonly byte[]?[] Lines = new byte[]?[600];

    public static string Reason(int status) => status switch
    {
        100 => "Continue", 101 => "Switching Protocols",
        200 => "OK", 201 => "Created", 202 => "Accepted", 203 => "Non-Authoritative Information", 204 => "No Content",
        205 => "Reset Content", 206 => "Partial Content",
        301 => "Moved Permanently", 302 => "Found", 303 => "See Other", 304 => "Not Modified",
        307 => "Temporary Redirect", 308 => "Permanent Redirect",
        400 => "Bad Request", 401 => "Unauthorized", 402 => "Payment Required", 403 => "Forbidden", 404 => "Not Found",
        405 => "Method Not Allowed", 406 => "Not Acceptable", 408 => "Request Timeout", 409 => "Conflict", 410 => "Gone",
        411 => "Length Required", 412 => "Precondition Failed", 413 => "Payload Too Large", 414 => "URI Too Long",
        415 => "Unsupported Media Type", 416 => "Range Not Satisfiable", 417 => "Expectation Failed",
        418 => "I'm a teapot", 422 => "Unprocessable Entity", 426 => "Upgrade Required", 428 => "Precondition Required",
        429 => "Too Many Requests", 431 => "Request Header Fields Too Large",
        500 => "Internal Server Error", 501 => "Not Implemented", 502 => "Bad Gateway", 503 => "Service Unavailable",
        504 => "Gateway Timeout", 505 => "HTTP Version Not Supported",
        _ => status is >= 100 and < 200 ? "Informational" : status is >= 200 and < 300 ? "Success"
            : status is >= 300 and < 400 ? "Redirection" : status is >= 400 and < 500 ? "Client Error" : "Server Error",
    };

    internal static byte[] StatusLine(int status)
    {
        byte[]? line = Lines[status];
        if (line == null)
        {
            line = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\n");
            Lines[status] = line;
        }

        return line;
    }
}
