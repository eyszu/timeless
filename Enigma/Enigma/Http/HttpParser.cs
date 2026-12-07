using System.Buffers;
using System.Text;

namespace Enigma.Net;

internal enum HeadStatus { NeedMore, Done, Error }

internal enum BodyStatus { NeedMore, Complete, Error }

internal static class HttpParser
{
    private static readonly SearchValues<byte> TokenChars =
        SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    private static string Show(ReadOnlySpan<byte> bytes)
    {
        int n = Math.Min(bytes.Length, 80);
        var sb = new StringBuilder();
        foreach (byte b in bytes[..n])
        {
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
        }

        return bytes.Length > n ? sb.Append("...").ToString() : sb.ToString();
    }

    public static HeadStatus ParseHead(Span<byte> data, Request r, int maxHeaderBytes, ref int scanned, out int status, out string error)
    {
        status = 0;
        error = "";

        int from = Math.Max(0, scanned - 3);
        int idx = ((ReadOnlySpan<byte>)data[from..]).IndexOf("\r\n\r\n"u8);
        if (idx < 0)
        {
            if (data.Length > maxHeaderBytes)
            {
                status = 431;
                error = $"The request line and headers are larger than {maxHeaderBytes} bytes (EnigmaOptions.MaxHeaderBytes).";
                return HeadStatus.Error;
            }

            scanned = data.Length;
            return HeadStatus.NeedMore;
        }

        int headEnd = from + idx;
        int headLen = headEnd + 4;
        if (headLen > maxHeaderBytes)
        {
            status = 431;
            error = $"The request line and headers are larger than {maxHeaderBytes} bytes (EnigmaOptions.MaxHeaderBytes).";
            return HeadStatus.Error;
        }

        scanned = 0;
        ReadOnlySpan<byte> head = data[..headEnd];

        // ---- request line
        int lineEnd = head.IndexOf("\r\n"u8);
        ReadOnlySpan<byte> line = lineEnd < 0 ? head : head[..lineEnd];
        int sp1 = line.IndexOf((byte)' ');
        int sp2 = sp1 < 0 ? -1 : line[(sp1 + 1)..].IndexOf((byte)' ');
        if (sp1 <= 0 || sp2 < 0)
        {
            status = 400;
            error = $"Malformed request line. Expected 'METHOD /path HTTP/1.1' but got '{Show(line)}'.";
            return HeadStatus.Error;
        }

        sp2 += sp1 + 1;
        ReadOnlySpan<byte> method = line[..sp1];
        ReadOnlySpan<byte> target = line[(sp1 + 1)..sp2];
        ReadOnlySpan<byte> version = line[(sp2 + 1)..];

        r.Verb = ParseMethod(method);
        if (r.Verb == Method.Other)
        {
            status = 501;
            error = $"The method '{Show(method)}' is not implemented.";
            return HeadStatus.Error;
        }

        if (version.SequenceEqual("HTTP/1.1"u8))
        {
            r.Http10 = false;
        }
        else if (version.SequenceEqual("HTTP/1.0"u8))
        {
            r.Http10 = true;
        }
        else
        {
            status = version.StartsWith("HTTP/"u8) ? 505 : 400;
            error = $"Unsupported protocol version '{Show(version)}'. Enigma speaks HTTP/1.0 and HTTP/1.1.";
            return HeadStatus.Error;
        }

        int tOff = sp1 + 1;
        if (target.IsEmpty || target.IndexOfAnyInRange((byte)0, (byte)0x20) >= 0 || target.Contains((byte)0x7F))
        {
            status = 400;
            error = "The request target is empty or contains control characters or spaces.";
            return HeadStatus.Error;
        }

        if (target[0] != (byte)'/')
        {
            // absolute-form: http://host/path
            int scheme = target.IndexOf("://"u8);
            int slash = scheme < 0 ? -1 : target[(scheme + 3)..].IndexOf((byte)'/');
            if (scheme > 0 && slash >= 0)
            {
                int skip = scheme + 3 + slash;
                target = target[skip..];
                tOff += skip;
            }
            else if (!(target.Length == 1 && target[0] == (byte)'*' && r.Verb == Method.Options))
            {
                status = 400;
                error = $"The request target must start with '/' but was '{Show(target)}'.";
                return HeadStatus.Error;
            }
        }

        int q = target.IndexOf((byte)'?');
        r.PathOff = tOff;
        r.PathLen = q < 0 ? target.Length : q;
        r.QueryOff = q < 0 ? -1 : tOff + q + 1;
        r.QueryLen = q < 0 ? 0 : target.Length - q - 1;

        // ---- headers
        bool connClose = false, connKeepAlive = false;
        int pos = lineEnd < 0 ? head.Length : lineEnd + 2;
        while (pos < head.Length)
        {
            int e = head[pos..].IndexOf("\r\n"u8);
            int len = e < 0 ? head.Length - pos : e;
            ReadOnlySpan<byte> h = head.Slice(pos, len);

            if (len == 0 || h[0] is (byte)' ' or (byte)'\t')
            {
                status = 400;
                error = "Obsolete header line folding (a header line starting with whitespace) is not supported.";
                return HeadStatus.Error;
            }

            int colon = h.IndexOf((byte)':');
            if (colon <= 0)
            {
                status = 400;
                error = $"Malformed header line (no ':'): '{Show(h)}'.";
                return HeadStatus.Error;
            }

            ReadOnlySpan<byte> name = h[..colon];
            if (name.IndexOfAnyExcept(TokenChars) >= 0)
            {
                status = 400;
                error = $"Invalid header name '{Show(name)}'. Spaces and control characters are not allowed before the ':'.";
                return HeadStatus.Error;
            }

            int vs = colon + 1, ve = len;
            while (vs < ve && h[vs] is (byte)' ' or (byte)'\t')
            {
                vs++;
            }

            while (ve > vs && h[ve - 1] is (byte)' ' or (byte)'\t')
            {
                ve--;
            }

            ReadOnlySpan<byte> value = h[vs..ve];
            if (value.IndexOfAny((byte)0, (byte)'\r', (byte)'\n') >= 0)
            {
                status = 400;
                error = $"Header '{Show(name)}' contains a NUL or bare CR/LF character.";
                return HeadStatus.Error;
            }

            if (r.HeaderCount == r.Headers.Length)
            {
                status = 431;
                error = $"The request has more than {r.Headers.Length} headers (EnigmaOptions.MaxHeaders).";
                return HeadStatus.Error;
            }

            r.Headers[r.HeaderCount++] = new HeaderRef { NameOff = pos, NameLen = colon, ValueOff = pos + vs, ValueLen = ve - vs };

            switch (name.Length)
            {
                case 14 when Ascii.EqualsIgnoreCase(name, "content-length"u8):
                    if (!TryParseLength(value, out long cl) || (r.ContentLengthValue >= 0 && r.ContentLengthValue != cl))
                    {
                        status = 400;
                        error = $"Invalid or conflicting Content-Length '{Show(value)}'.";
                        return HeadStatus.Error;
                    }

                    r.ContentLengthValue = cl;
                    break;

                case 17 when Ascii.EqualsIgnoreCase(name, "transfer-encoding"u8):
                    if (!Ascii.EqualsIgnoreCase(value, "chunked"u8))
                    {
                        status = 501;
                        error = $"Transfer-Encoding '{Show(value)}' is not supported. Only 'chunked' is.";
                        return HeadStatus.Error;
                    }

                    r.Chunked = true;
                    break;

                case 10 when Ascii.EqualsIgnoreCase(name, "connection"u8):
                    ReadOnlySpan<byte> rest = value;
                    while (!rest.IsEmpty)
                    {
                        int comma = rest.IndexOf((byte)',');
                        ReadOnlySpan<byte> token = (comma < 0 ? rest : rest[..comma]).Trim((byte)' ');
                        rest = comma < 0 ? default : rest[(comma + 1)..];
                        if (Ascii.EqualsIgnoreCase(token, "close"u8))
                        {
                            connClose = true;
                        }
                        else if (Ascii.EqualsIgnoreCase(token, "keep-alive"u8))
                        {
                            connKeepAlive = true;
                        }
                    }

                    break;

                case 6 when Ascii.EqualsIgnoreCase(name, "expect"u8):
                    r.Expect100 = Ascii.EqualsIgnoreCase(value, "100-continue"u8);
                    break;
            }

            pos += len + 2;
        }

        if (r.Chunked && r.ContentLengthValue >= 0)
        {
            status = 400;
            error = "The request has both Content-Length and Transfer-Encoding: chunked, which is not allowed.";
            return HeadStatus.Error;
        }

        r.KeepAlive = connClose ? false : r.Http10 ? connKeepAlive : true;
        r.HeadLen = headLen;
        return HeadStatus.Done;
    }

    public static BodyStatus ParseBody(Span<byte> data, Request r, long maxBody, ref int chunkPos, ref long chunkTotal, out int status, out string error)
    {
        status = 0;
        error = "";

        if (r.Chunked)
        {
            return ParseChunked(data, r, maxBody, ref chunkPos, ref chunkTotal, out status, out error);
        }

        long cl = Math.Max(0, r.ContentLengthValue);
        if (cl > maxBody)
        {
            status = 413;
            error = $"The request body is {cl:N0} bytes but this route accepts at most {maxBody:N0} bytes. Raise EnigmaOptions.MaxBodySize or use .MaxBody(...) on the route.";
            return BodyStatus.Error;
        }

        if (data.Length - r.HeadLen < cl)
        {
            return BodyStatus.NeedMore;
        }

        r.BodyOff = r.HeadLen;
        r.BodyLen = (int)cl;
        r.TotalLen = r.HeadLen + (int)cl;
        return BodyStatus.Complete;
    }

    private static BodyStatus ParseChunked(Span<byte> data, Request r, long maxBody, ref int chunkPos, ref long chunkTotal, out int status, out string error)
    {
        status = 0;
        error = "";
        int p = chunkPos == 0 ? r.HeadLen : chunkPos;
        long total = chunkTotal;
        bool done = false;

        while (!done)
        {
            ReadOnlySpan<byte> rest = data[p..];
            int e = rest.IndexOf("\r\n"u8);
            if (e < 0)
            {
                if (rest.Length > 1024)
                {
                    status = 400;
                    error = "A chunk-size line is longer than 1024 bytes.";
                    return BodyStatus.Error;
                }

                break;
            }

            ReadOnlySpan<byte> sizeLine = rest[..e];
            int semi = sizeLine.IndexOf((byte)';');
            if (semi >= 0)
            {
                sizeLine = sizeLine[..semi];
            }

            if (!TryParseHex(sizeLine, out long size))
            {
                status = 400;
                error = $"Invalid chunk size '{Show(sizeLine)}'.";
                return BodyStatus.Error;
            }

            if (size == 0)
            {
                // trailers, then the final blank line
                int t = p + e + 2;
                bool complete = false;
                while (true)
                {
                    int te = ((ReadOnlySpan<byte>)data[t..]).IndexOf("\r\n"u8);
                    if (te < 0)
                    {
                        break;
                    }

                    t += te + 2;
                    if (te == 0)
                    {
                        complete = true;
                        break;
                    }
                }

                if (!complete)
                {
                    break;
                }

                p = t;
                done = true;
                continue;
            }

            if (total + size > maxBody)
            {
                status = 413;
                error = $"The chunked request body is larger than the {maxBody:N0} bytes this route accepts. Raise EnigmaOptions.MaxBodySize or use .MaxBody(...) on the route.";
                return BodyStatus.Error;
            }

            if (data.Length - (p + e + 2) < size + 2)
            {
                break;
            }

            int dataAt = p + e + 2;
            if (data[dataAt + (int)size] != (byte)'\r' || data[dataAt + (int)size + 1] != (byte)'\n')
            {
                status = 400;
                error = "A chunk is not followed by CRLF.";
                return BodyStatus.Error;
            }

            total += size;
            p = dataAt + (int)size + 2;
            chunkPos = p;
            chunkTotal = total;
        }

        if (!done)
        {
            return BodyStatus.NeedMore;
        }

        // Compact the chunks in place so the handler sees one contiguous body.
        int src = r.HeadLen, dst = r.HeadLen;
        while (true)
        {
            ReadOnlySpan<byte> rest = data[src..];
            int e = rest.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> sizeLine = rest[..e];
            int semi = sizeLine.IndexOf((byte)';');
            TryParseHex(semi >= 0 ? sizeLine[..semi] : sizeLine, out long size);
            if (size == 0)
            {
                break;
            }

            src += e + 2;
            data.Slice(src, (int)size).CopyTo(data[dst..]);
            dst += (int)size;
            src += (int)size + 2;
        }

        r.BodyOff = r.HeadLen;
        r.BodyLen = (int)total;
        r.TotalLen = p;
        return BodyStatus.Complete;
    }

    private static Method ParseMethod(ReadOnlySpan<byte> m) => m.Length switch
    {
        3 when m.SequenceEqual("GET"u8) => Method.Get,
        3 when m.SequenceEqual("PUT"u8) => Method.Put,
        4 when m.SequenceEqual("POST"u8) => Method.Post,
        4 when m.SequenceEqual("HEAD"u8) => Method.Head,
        5 when m.SequenceEqual("PATCH"u8) => Method.Patch,
        6 when m.SequenceEqual("DELETE"u8) => Method.Delete,
        7 when m.SequenceEqual("OPTIONS"u8) => Method.Options,
        _ => Method.Other,
    };

    private static bool TryParseLength(ReadOnlySpan<byte> v, out long result)
    {
        result = 0;
        if (v.IsEmpty || v.Length > 18)
        {
            return false;
        }

        foreach (byte b in v)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }

            result = (result * 10) + (b - '0');
        }

        return true;
    }

    private static bool TryParseHex(ReadOnlySpan<byte> v, out long result)
    {
        result = 0;
        v = v.Trim((byte)' ');
        if (v.IsEmpty || v.Length > 15)
        {
            return false;
        }

        foreach (byte b in v)
        {
            int d = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => -1,
            };
            if (d < 0)
            {
                return false;
            }

            result = (result << 4) | (uint)d;
        }

        return true;
    }
}
