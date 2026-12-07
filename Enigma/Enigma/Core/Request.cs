using System.Globalization;
using System.Text;
using System.Text.Json;
using Enigma.Net;

namespace Enigma;

internal struct HeaderRef
{
    public int NameOff, NameLen, ValueOff, ValueLen;
}

/// <summary>
/// The incoming request. One instance is reused for every request on a connection, so do not keep it
/// (or any span/memory taken from it) after your handler's task completes.
/// </summary>
public sealed class Request
{
    private static readonly string[] MethodNames = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS", "OTHER"];

    internal readonly HeaderRef[] Headers;
    internal readonly int[] ParamOff = new int[RouteInfo.MaxParams];
    internal readonly int[] ParamLen = new int[RouteInfo.MaxParams];
    internal Connection Conn = null!;
    internal byte[] Buf = [];
    internal int Base;
    internal int PathOff, PathLen, QueryOff, QueryLen, HeaderCount;
    internal long ContentLengthValue = -1;
    internal bool Chunked, KeepAlive, Http10, Expect100;
    internal int HeadLen, BodyOff, BodyLen, TotalLen;
    internal RouteInfo? Matched;
    internal int ParamCount;
    internal uint AllowMask;
    internal int Depth;
    internal Layer[] Chain = [];
    internal long Sequence;
    internal FormLimits FormLimits = new();
    internal JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Forces JSON for error responses (404, 405, 500...). Set it in a middleware for API paths so clients always get JSON.
    /// </summary>
    public bool PreferJson { get; set; }

    private string? _path, _query, _id;
    private FormData? _form;
    private Dictionary<string, object?>? _items;

    internal Request(int maxHeaders)
    {
        Headers = new HeaderRef[maxHeaders];
    }

    internal void Reset()
    {
        HeaderCount = 0;
        ContentLengthValue = -1;
        Chunked = KeepAlive = Http10 = Expect100 = false;
        Matched = null;
        ParamCount = 0;
        AllowMask = 0;
        Depth = 0;
        _path = _query = _id = null;
        _form = null;
        PreferJson = false;
        _items?.Clear();
    }

    internal ReadOnlySpan<byte> Slice(int off, int len) => new(Buf, Base + off, len);

    // ---- request line -------------------------------------------------------------------------------------

    /// <summary>The method as text: <c>GET</c>, <c>POST</c>, ...</summary>
    public string Method => MethodNames[(int)Verb];

    /// <summary>The method as an enum, for switch statements.</summary>
    public Method Verb { get; internal set; }

    /// <summary>The path without the query string, exactly as sent (still percent-encoded).</summary>
    public string Path => _path ??= Encoding.UTF8.GetString(Slice(PathOff, PathLen));

    /// <summary>The path as raw bytes. No allocation. Only valid until your handler finishes.</summary>
    public ReadOnlySpan<byte> PathBytes => Slice(PathOff, PathLen);

    /// <summary>The query string without the <c>?</c>, or an empty string.</summary>
    public string QueryString => _query ??= QueryOff < 0 ? string.Empty : Encoding.UTF8.GetString(Slice(QueryOff, QueryLen));

    /// <summary>Path plus query string.</summary>
    public string Url => QueryOff < 0 ? Path : Path + "?" + QueryString;

    public bool IsHttp10 => Http10;

    /// <summary>The route that matched, or null when nothing did (404/405).</summary>
    public RouteInfo? Route => Matched;

    internal bool PathStartsWith(byte[] prefix)
    {
        ReadOnlySpan<byte> p = PathBytes;
        return p.StartsWith(prefix) && (p.Length == prefix.Length || p[prefix.Length] == (byte)'/');
    }

    // ---- headers ------------------------------------------------------------------------------------------

    /// <summary>The first header called <paramref name="name"/> (any case), or null.</summary>
    public string? Header(string name) => TryGetHeader(name, out ReadOnlySpan<byte> v) ? Encoding.UTF8.GetString(v) : null;

    public string? this[string headerName] => Header(headerName);

    public bool TryGetHeader(string name, out ReadOnlySpan<byte> value)
    {
        for (int i = 0; i < HeaderCount; i++)
        {
            ref readonly HeaderRef h = ref Headers[i];
            if (System.Text.Ascii.EqualsIgnoreCase(Slice(h.NameOff, h.NameLen), name))
            {
                value = Slice(h.ValueOff, h.ValueLen);
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Every header, in the order received.</summary>
    public IEnumerable<KeyValuePair<string, string>> AllHeaders()
    {
        for (int i = 0; i < HeaderCount; i++)
        {
            HeaderRef h = Headers[i];
            yield return new(Encoding.Latin1.GetString(Slice(h.NameOff, h.NameLen)), Encoding.UTF8.GetString(Slice(h.ValueOff, h.ValueLen)));
        }
    }

    public string? ContentType => Header("Content-Type");

    public long? ContentLength => ContentLengthValue >= 0 ? ContentLengthValue : null;

    public string? Host => Header("Host");

    /// <summary>The remote IPv4 address.</summary>
    public string Ip => Conn.RemoteIp;

    /// <summary>A short unique id for this request, handy in logs. Also sent back by the default error page.</summary>
    public string Id => _id ??= $"{Conn.Id:x}-{Sequence:x}";

    public bool Accepts(string mediaType) => Header("Accept") is string a && a.Contains(mediaType, StringComparison.OrdinalIgnoreCase);

    // ---- cookies ------------------------------------------------------------------------------------------

    public string? Cookie(string name)
    {
        if (!TryGetHeader("Cookie", out ReadOnlySpan<byte> raw))
        {
            return null;
        }

        ReadOnlySpan<char> all = Encoding.UTF8.GetString(raw);
        while (!all.IsEmpty)
        {
            int semi = all.IndexOf(';');
            ReadOnlySpan<char> pair = (semi < 0 ? all : all[..semi]).Trim();
            all = semi < 0 ? default : all[(semi + 1)..];
            int eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].Trim().Equals(name, StringComparison.Ordinal))
            {
                string v = pair[(eq + 1)..].Trim().Trim('"').ToString();
                return v.Contains('%') ? Uri.UnescapeDataString(v) : v;
            }
        }

        return null;
    }

    // ---- route parameters ---------------------------------------------------------------------------------

    /// <summary>A route parameter such as the <c>id</c> of <c>/users/:id</c>, percent-decoded. Null when the route has none by that name.</summary>
    public string? Param(string name)
    {
        string[] names = Matched?.ParamNames ?? [];
        for (int i = 0; i < ParamCount && i < names.Length; i++)
        {
            if (names[i] == name)
            {
                string s = Encoding.UTF8.GetString(Slice(ParamOff[i], ParamLen[i]));
                return s.Contains('%') ? Uri.UnescapeDataString(s) : s;
            }
        }

        return null;
    }

    /// <summary>A route parameter parsed as <typeparamref name="T"/>. A value that does not parse is a 400.</summary>
    public T Param<T>(string name) where T : IParsable<T>
    {
        string? s = Param(name);
        if (s == null)
        {
            string known = Matched is { ParamNames.Length: > 0 } ? string.Join(", ", Matched.ParamNames) : "(none)";
            throw new InvalidOperationException(
                $"req.Param(\"{name}\"): the route '{Matched?.Method} {Matched?.Pattern}' has no parameter with that name. Its parameters are: {known}. Names are case-sensitive.");
        }

        if (T.TryParse(s, CultureInfo.InvariantCulture, out T? value))
        {
            return value;
        }

        throw new HttpException(400, $"Route parameter '{name}' must be a valid {typeof(T).Name}, but it was '{s}'.");
    }

    // ---- query string -------------------------------------------------------------------------------------

    /// <summary>The first query parameter called <paramref name="name"/>, decoded, or null.</summary>
    public string? Query(string name)
    {
        foreach (string v in QueryAll(name))
        {
            return v;
        }

        return null;
    }

    public T Query<T>(string name, T defaultValue) where T : IParsable<T>
    {
        string? s = Query(name);
        if (s == null)
        {
            return defaultValue;
        }

        if (T.TryParse(s, CultureInfo.InvariantCulture, out T? value))
        {
            return value;
        }

        throw new HttpException(400, $"Query parameter '{name}' must be a valid {typeof(T).Name}, but it was '{s}'.");
    }

    public IEnumerable<string> QueryAll(string name)
    {
        if (QueryOff < 0)
        {
            yield break;
        }

        foreach (KeyValuePair<string, string> kv in FormParser.ParseUrlEncoded(QueryString))
        {
            if (kv.Key == name)
            {
                yield return kv.Value;
            }
        }
    }

    public IEnumerable<KeyValuePair<string, string>> QueryPairs() =>
        QueryOff < 0 ? [] : FormParser.ParseUrlEncoded(QueryString);

    // ---- body ---------------------------------------------------------------------------------------------

    /// <summary>The whole body, chunked encoding already removed. Only valid until your handler finishes.</summary>
    public ReadOnlySpan<byte> Body => Slice(BodyOff, BodyLen);

    /// <summary>Same as <see cref="Body"/> but usable across <c>await</c>. Only valid until your handler finishes.</summary>
    public ReadOnlyMemory<byte> BodyMemory => new(Buf, Base + BodyOff, BodyLen);

    public bool HasBody => BodyLen > 0;

    public string Text() => Encoding.UTF8.GetString(Body);

    /// <summary>Deserializes the body as JSON. Bad JSON is a 400 that says where it went wrong.</summary>
    public T Json<T>(JsonSerializerOptions? options = null)
    {
        if (BodyLen == 0)
        {
            throw new HttpException(400, $"Expected a JSON body for {typeof(T).Name} but the request body is empty.");
        }

        try
        {
            T? value = JsonSerializer.Deserialize<T>(Body, options ?? JsonOptions);
            return value ?? throw new HttpException(400, $"The JSON body was 'null' but a {typeof(T).Name} is required.");
        }
        catch (JsonException ex)
        {
            string ct = ContentType ?? "(none)";
            throw new HttpException(400,
                $"Invalid JSON for {typeof(T).Name}: {ex.Message} (Content-Type was '{ct}')", ex);
        }
    }

    public bool IsMultipart => ContentType is string ct && ct.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase);

    public bool IsUrlEncoded => ContentType is string ct && ct.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses a <c>multipart/form-data</c> or urlencoded body into fields and files. Parsing happens once per request.
    /// Files point into the request buffer: save or copy them before your handler finishes.
    /// </summary>
    public FormData Form()
    {
        if (_form != null)
        {
            return _form;
        }

        string? ct = ContentType;
        if (ct == null)
        {
            throw new HttpException(415, "req.Form() needs a Content-Type of multipart/form-data or application/x-www-form-urlencoded, but the request has no Content-Type header.");
        }

        if (ct.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return _form = FormParser.ParseMultipart(BodyMemory, ct, FormLimits);
        }

        if (ct.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            return _form = FormParser.ParseUrlEncodedBody(Body, FormLimits);
        }

        throw new HttpException(415, $"req.Form() needs multipart/form-data or application/x-www-form-urlencoded, but the Content-Type was '{ct}'.");
    }

    // ---- per-request state shared between middleware ------------------------------------------------------

    /// <summary>Scratch space for passing data from middleware to handlers (like Express' <c>res.locals</c>).</summary>
    public IDictionary<string, object?> Items => _items ??= new Dictionary<string, object?>();

    public Request Set(string key, object? value)
    {
        Items[key] = value;
        return this;
    }

    public T? Get<T>(string key) => _items != null && _items.TryGetValue(key, out object? v) && v is T t ? t : default;
}
