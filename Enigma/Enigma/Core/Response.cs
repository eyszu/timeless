using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Enigma.Net;

namespace Enigma;

public sealed class CookieOptions
{
    public string Path { get; set; } = "/";

    public string? Domain { get; set; }

    public TimeSpan? MaxAge { get; set; }

    public bool HttpOnly { get; set; } = true;

    public bool Secure { get; set; }

    /// <summary>Strict, Lax or None.</summary>
    public string? SameSite { get; set; } = "Lax";
}

/// <summary>
/// The outgoing response. The body is built in the connection's send buffer and written to the socket
/// after the pipeline finishes. One instance is reused for every request on a connection.
/// </summary>
public sealed class Response : IBufferWriter<byte>
{
    private const int HeadReserve = 512;
    private const long MaxSendFileBytes = 256L * 1024 * 1024;

    private static readonly byte[] CtText = "Content-Type: text/plain; charset=utf-8\r\n"u8.ToArray();
    private static readonly byte[] CtHtml = "Content-Type: text/html; charset=utf-8\r\n"u8.ToArray();
    private static readonly byte[] CtJson = "Content-Type: application/json\r\n"u8.ToArray();
    private static readonly byte[] CtBinary = "Content-Type: application/octet-stream\r\n"u8.ToArray();
    private static readonly byte[] ServerLine = "Server: Enigma\r\n"u8.ToArray();
    private static readonly ConcurrentDictionary<string, byte[]> CustomTypes = new();

    [ThreadStatic]
    private static Utf8JsonWriter? t_json;

    private string[] _names = new string[8];
    private string[] _values = new string[8];
    private int _count;
    private byte[] _hdr = new byte[768];
    private int _hl;
    private byte[]? _ctLine;
    private Request _req = null!;
    private ByteBuffer _out = null!;
    private int _headAt, _bodyAt;

    internal JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    internal bool CloseRequested;

    /// <summary>True once <c>Send</c>, <c>Json</c>, <c>End</c> or similar ran. Sending twice is an error.</summary>
    public bool Sent { get; internal set; }

    /// <summary>The request this response answers (view engines use it to expose <c>req.Set(...)</c> values to templates).</summary>
    public Request Request => _req;

    public int StatusCode { get; private set; } = 200;

    internal void Begin(Request req, ByteBuffer output)
    {
        _req = req;
        _out = output;
        _out.Reserve(HeadReserve + 64);
        _headAt = _out.Length;
        _bodyAt = _headAt + HeadReserve;
        _out.End += HeadReserve;
        ResetState();
    }

    private void ResetState()
    {
        StatusCode = 200;
        _count = 0;
        _ctLine = null;
        Sent = false;
        CloseRequested = false;
    }

    /// <summary>Throws away everything written so far. Used before rendering an error.</summary>
    internal void Reset()
    {
        _out.End = _out.Start + _bodyAt;
        ResetState();
    }

    public int BodyLength => _out.Length - _bodyAt;

    // ---- status & headers ---------------------------------------------------------------------------------

    public Response Status(int code)
    {
        if (code is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, "An HTTP status code must be between 100 and 599.");
        }

        StatusCode = code;
        return this;
    }

    /// <summary>Sets a header, replacing an earlier one with the same name.</summary>
    public Response Header(string name, string value)
    {
        Validate(name, value);
        if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
        {
            return Type(value);
        }

        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{name}' is set by Enigma from the body and cannot be set by hand.", nameof(name));
        }

        for (int i = 0; i < _count; i++)
        {
            if (_names[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                _values[i] = value;
                return this;
            }
        }

        return Append(name, value);
    }

    /// <summary>Adds a header even if one with that name exists (for example several <c>Set-Cookie</c>).</summary>
    public Response Append(string name, string value)
    {
        Validate(name, value);
        if (_count == _names.Length)
        {
            Array.Resize(ref _names, _count * 2);
            Array.Resize(ref _values, _count * 2);
        }

        _names[_count] = name;
        _values[_count++] = value;
        return this;
    }

    public string? GetHeader(string name)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_names[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return _values[i];
            }
        }

        return null;
    }

    private static void Validate(string name, string value)
    {
        if (string.IsNullOrEmpty(name) || name.AsSpan().IndexOfAny(" \t\r\n:") >= 0)
        {
            throw new ArgumentException($"'{name}' is not a valid header name (no spaces, colons or line breaks).", nameof(name));
        }

        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new ArgumentException($"The value of header '{name}' contains a line break or NUL. That would let a client inject headers, so Enigma refuses it.", nameof(value));
        }
    }

    /// <summary>Sets Content-Type. Accepts short names (json, html, text, xml, css, js) or a full media type.</summary>
    public Response Type(string type)
    {
        Validate("Content-Type", type);
        string full = type switch
        {
            "json" => "application/json",
            "html" => "text/html; charset=utf-8",
            "text" or "txt" => "text/plain; charset=utf-8",
            "xml" => "application/xml",
            "css" => "text/css; charset=utf-8",
            "js" => "text/javascript; charset=utf-8",
            "bin" => "application/octet-stream",
            _ => type,
        };
        _ctLine = full switch
        {
            "application/json" => CtJson,
            "text/html; charset=utf-8" => CtHtml,
            "text/plain; charset=utf-8" => CtText,
            "application/octet-stream" => CtBinary,
            _ => CustomTypes.GetOrAdd(full, static t => Encoding.Latin1.GetBytes($"Content-Type: {t}\r\n")),
        };
        return this;
    }

    public Response Cookie(string name, string value, CookieOptions? options = null)
    {
        options ??= new CookieOptions();
        var sb = new StringBuilder();
        sb.Append(name).Append('=').Append(Uri.EscapeDataString(value));
        sb.Append("; Path=").Append(options.Path);
        if (options.Domain != null)
        {
            sb.Append("; Domain=").Append(options.Domain);
        }

        if (options.MaxAge is TimeSpan age)
        {
            sb.Append("; Max-Age=").Append((long)age.TotalSeconds);
        }

        if (options.HttpOnly)
        {
            sb.Append("; HttpOnly");
        }

        if (options.Secure)
        {
            sb.Append("; Secure");
        }

        if (options.SameSite != null)
        {
            sb.Append("; SameSite=").Append(options.SameSite);
        }

        return Append("Set-Cookie", sb.ToString());
    }

    public Response ClearCookie(string name, string path = "/") =>
        Append("Set-Cookie", $"{name}=; Path={path}; Max-Age=0");

    /// <summary>Close the connection after this response.</summary>
    public Response Close()
    {
        CloseRequested = true;
        return this;
    }

    // ---- body ---------------------------------------------------------------------------------------------

    private void Writable()
    {
        if (Sent)
        {
            throw new InvalidOperationException(
                $"The response to {_req.Method} {_req.Path} was already sent, but something tried to write to it again. " +
                "A handler or middleware probably forgot to 'return' after sending, or called next() after responding.");
        }
    }

    /// <summary>Appends to the body without finishing the response. Call <see cref="End"/> (or Send) when done.</summary>
    public Response Write(ReadOnlySpan<byte> bytes)
    {
        Writable();
        bytes.CopyTo(GetSpan(bytes.Length));
        _out.End += bytes.Length;
        return this;
    }

    public Response Write(string text)
    {
        Writable();
        int n = Encoding.UTF8.GetByteCount(text);
        Encoding.UTF8.GetBytes(text, GetSpan(n));
        _out.End += n;
        return this;
    }

    private ValueTask Finish(byte[] defaultType)
    {
        Sent = true;
        if (_ctLine == null && BodyLength > 0)
        {
            _ctLine = defaultType;
        }

        return default;
    }

    public ValueTask Send(string text)
    {
        Write(text);
        return Finish(CtText);
    }

    public ValueTask Send(ReadOnlySpan<byte> bytes)
    {
        Write(bytes);
        return Finish(CtBinary);
    }

    public ValueTask Send(byte[] bytes) => Send(bytes.AsSpan());

    public ValueTask Text(string text) => Send(text);

    public ValueTask Html(string html)
    {
        Write(html);
        return Finish(CtHtml);
    }

    /// <summary>Finishes the response with whatever was written (possibly nothing).</summary>
    public ValueTask End()
    {
        Writable();
        return Finish(CtText);
    }

    /// <summary>Sets the status and sends its reason phrase as the body, like Express' <c>sendStatus</c>.</summary>
    public ValueTask SendStatus(int code) => Status(code).Send(StatusText.Reason(code));

    public ValueTask Redirect(string url, int code = 302)
    {
        if (code is < 300 or > 399)
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, "A redirect status must be 3xx.");
        }

        Status(code).Header("Location", url);
        return End();
    }

    public ValueTask Json<T>(T value, JsonSerializerOptions? options = null)
    {
        Writable();
        Utf8JsonWriter w = JsonWriter();
        JsonSerializer.Serialize(w, value, options ?? JsonOptions);
        w.Flush();
        return Finish(CtJson);
    }

    /// <summary>Source-generated (AOT friendly) JSON.</summary>
    public ValueTask Json<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        Writable();
        Utf8JsonWriter w = JsonWriter();
        JsonSerializer.Serialize(w, value, typeInfo);
        w.Flush();
        return Finish(CtJson);
    }

    private Utf8JsonWriter JsonWriter()
    {
        Utf8JsonWriter? w = t_json;
        if (w == null)
        {
            return t_json = new Utf8JsonWriter(this);
        }

        w.Reset(this);
        return w;
    }

    /// <summary>Reads a file asynchronously into the response. The file is buffered in memory, so it is meant for small and medium files.</summary>
    public async ValueTask SendFile(string path, string? contentType = null)
    {
        Writable();
        if (!File.Exists(path))
        {
            throw new HttpException(404, $"File not found: {System.IO.Path.GetFileName(path)}");
        }

        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        long length = RandomAccess.GetLength(handle);
        if (length > MaxSendFileBytes)
        {
            throw new InvalidOperationException(
                $"SendFile buffers the whole file in memory and '{System.IO.Path.GetFileName(path)}' is {length:N0} bytes (limit {MaxSendFileBytes:N0}). Serve big files from a CDN or a file server.");
        }

        Memory<byte> memory = GetMemory((int)length);
        int read = 0;
        while (read < length)
        {
            int n = await RandomAccess.ReadAsync(handle, memory.Slice(read, (int)length - read), read).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        Advance(read);
        Type(contentType ?? MimeTypes.ForPath(path));
        Sent = true;
    }

    // IBufferWriter<byte> so Utf8JsonWriter and friends can write straight into the send buffer
    public void Advance(int count)
    {
        Writable();
        _out.End += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Writable();
        return _out.GetMemory(sizeHint);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Writable();
        return _out.GetSpan(sizeHint);
    }

    // ---- serialisation ------------------------------------------------------------------------------------

    private void Put(ReadOnlySpan<byte> bytes)
    {
        if (_hl + bytes.Length > _hdr.Length)
        {
            Array.Resize(ref _hdr, Math.Max(_hdr.Length * 2, _hl + bytes.Length));
        }

        bytes.CopyTo(_hdr.AsSpan(_hl));
        _hl += bytes.Length;
    }

    private void PutAscii(string s)
    {
        if (_hl + s.Length > _hdr.Length)
        {
            Array.Resize(ref _hdr, Math.Max(_hdr.Length * 2, _hl + s.Length));
        }

        _hl += Encoding.Latin1.GetBytes(s, _hdr.AsSpan(_hl));
    }

    /// <summary>Writes the status line and headers in front of the body.</summary>
    internal void Complete(bool closing)
    {
        int bodyLen = _out.Length - _bodyAt;
        bool noBody = StatusCode < 200 || StatusCode is 204 or 304;
        bool head = _req.Verb == Method.Head;
        if (noBody)
        {
            bodyLen = 0;
        }

        _hl = 0;
        Put(StatusText.StatusLine(StatusCode));
        Put(DateCache.Get());
        Put(ServerLine);
        if (!noBody)
        {
            if (_ctLine != null)
            {
                Put(_ctLine);
            }

            Put("Content-Length: "u8);
            if (_hl + 24 > _hdr.Length)
            {
                Array.Resize(ref _hdr, _hdr.Length * 2);
            }

            Utf8Formatter.TryFormat(bodyLen, _hdr.AsSpan(_hl), out int w);
            _hl += w;
            Put("\r\n"u8);
        }

        for (int i = 0; i < _count; i++)
        {
            PutAscii(_names[i]);
            Put(": "u8);
            PutAscii(_values[i]);
            Put("\r\n"u8);
        }

        if (closing)
        {
            Put("Connection: close\r\n"u8);
        }
        else if (_req.Http10)
        {
            Put("Connection: keep-alive\r\n"u8);
        }

        Put("\r\n"u8);

        bool dropBody = head || noBody;
        if (dropBody)
        {
            _out.End = _out.Start + _bodyAt;
        }

        int hl = _hl;
        if (hl <= HeadReserve)
        {
            byte[] arr = _out.Array;
            int absHead = _out.Start + _headAt;
            int absBody = _out.Start + _bodyAt;
            if (dropBody)
            {
                Buffer.BlockCopy(_hdr, 0, arr, absHead, hl);
                _out.End = absHead + hl;
            }
            else if (_headAt == 0)
            {
                // Nothing pending ahead of us: the head fits just before the body, no copy of the body at all.
                int s = absBody - hl;
                Buffer.BlockCopy(_hdr, 0, arr, s, hl);
                _out.Start = s;
            }
            else
            {
                Buffer.BlockCopy(_hdr, 0, arr, absHead, hl);
                Buffer.BlockCopy(arr, absBody, arr, absHead + hl, bodyLen);
                _out.End = absHead + hl + bodyLen;
            }
        }
        else
        {
            int extra = hl - HeadReserve;
            _out.Reserve(extra);
            byte[] arr = _out.Array;
            int absHead = _out.Start + _headAt;
            int absBody = _out.Start + _bodyAt;
            if (!dropBody)
            {
                Buffer.BlockCopy(arr, absBody, arr, absBody + extra, bodyLen);
            }

            Buffer.BlockCopy(_hdr, 0, arr, absHead, hl);
            _out.End = absHead + hl + (dropBody ? 0 : bodyLen);
        }
    }
}

internal static class DateCache
{
    private sealed class Snapshot(long tick, byte[] header)
    {
        public readonly long Tick = tick;
        public readonly byte[] Header = header;
    }

    private static volatile Snapshot _snap = new(-1, []);

    public static byte[] Get()
    {
        long tick = Environment.TickCount64 >> 10;
        Snapshot s = _snap;
        if (s.Tick != tick)
        {
            s = new Snapshot(tick, Encoding.ASCII.GetBytes($"Date: {DateTime.UtcNow:R}\r\n"));
            _snap = s;
        }

        return s.Header;
    }
}

internal static class MimeTypes
{
    public static string ForPath(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".json" or ".map" => "application/json",
        ".txt" or ".md" => "text/plain; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".xml" => "application/xml",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".pdf" => "application/pdf",
        ".wasm" => "application/wasm",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".zip" => "application/zip",
        _ => "application/octet-stream",
    };
}
