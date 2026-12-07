using System.Text;

namespace Enigma;

internal static class FormParser
{
    public static IEnumerable<KeyValuePair<string, string>> ParseUrlEncoded(string s)
    {
        foreach (string pair in s.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string k = eq < 0 ? pair : pair[..eq];
            string v = eq < 0 ? string.Empty : pair[(eq + 1)..];
            yield return new(Decode(k), Decode(v));
        }
    }

    private static string Decode(string s)
    {
        if (s.IndexOfAny(['%', '+']) < 0)
        {
            return s;
        }

        try
        {
            return Uri.UnescapeDataString(s.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return s;
        }
    }

    public static FormData ParseUrlEncodedBody(ReadOnlySpan<byte> body, FormLimits limits)
    {
        var form = new FormData();
        foreach (KeyValuePair<string, string> kv in ParseUrlEncoded(Encoding.UTF8.GetString(body)))
        {
            if (form.FieldList.Count >= limits.MaxUrlencodedFields)
            {
                throw new HttpException(413, $"The form has more than {limits.MaxUrlencodedFields} fields (FormLimits.MaxUrlencodedFields).");
            }

            form.FieldList.Add(new FormField(kv.Key, kv.Value));
        }

        return form;
    }

    /// <summary>Pulls <c>boundary=</c> out of a Content-Type header.</summary>
    internal static string? Boundary(string contentType)
    {
        foreach (KeyValuePair<string, string> p in Parameters(contentType))
        {
            if (p.Key.Equals("boundary", StringComparison.OrdinalIgnoreCase))
            {
                return p.Value;
            }
        }

        return null;
    }

    /// <summary>Parses <c>; key=value; key="quoted \"value\""</c> parameters, including RFC 5987 <c>key*=UTF-8''...</c>.</summary>
    internal static List<KeyValuePair<string, string>> Parameters(string header)
    {
        var result = new List<KeyValuePair<string, string>>();
        int i = header.IndexOf(';');
        if (i < 0)
        {
            return result;
        }

        i++;
        while (i < header.Length)
        {
            while (i < header.Length && (header[i] is ' ' or '\t' or ';'))
            {
                i++;
            }

            int eq = header.IndexOf('=', i);
            if (eq < 0)
            {
                break;
            }

            string key = header[i..eq].Trim();
            i = eq + 1;
            string value;
            if (i < header.Length && header[i] == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < header.Length && header[i] != '"')
                {
                    if (header[i] == '\\' && i + 1 < header.Length)
                    {
                        i++;
                    }

                    sb.Append(header[i++]);
                }

                i++;
                value = sb.ToString();
            }
            else
            {
                int end = header.IndexOf(';', i);
                end = end < 0 ? header.Length : end;
                value = header[i..end].Trim();
                i = end;
            }

            if (key.EndsWith('*'))
            {
                int q1 = value.IndexOf('\'');
                int q2 = q1 < 0 ? -1 : value.IndexOf('\'', q1 + 1);
                if (q2 > 0)
                {
                    try
                    {
                        value = Uri.UnescapeDataString(value[(q2 + 1)..]);
                        key = key[..^1];
                    }
                    catch (UriFormatException)
                    {
                    }
                }
            }

            result.Add(new(key, value));
        }

        return result;
    }

    public static FormData ParseMultipart(ReadOnlyMemory<byte> bodyMemory, string contentType, FormLimits limits)
    {
        string? boundary = Boundary(contentType);
        if (string.IsNullOrEmpty(boundary))
        {
            throw new MultipartException($"The multipart Content-Type has no boundary parameter: '{contentType}'. Clients must send 'multipart/form-data; boundary=...'.");
        }

        if (boundary.Length > 200)
        {
            throw new MultipartException("The multipart boundary is longer than 200 characters.");
        }

        ReadOnlySpan<byte> body = bodyMemory.Span;
        byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        byte[] needle = Encoding.ASCII.GetBytes("\r\n--" + boundary);
        var form = new FormData();

        int pos;
        if (body.StartsWith(delimiter))
        {
            pos = delimiter.Length;
        }
        else
        {
            int first = body.IndexOf(needle);
            if (first < 0)
            {
                throw new MultipartException($"The multipart body never contains the opening boundary '--{boundary}'. Is the body empty or the boundary wrong? (body is {body.Length} bytes)");
            }

            pos = first + needle.Length;
        }

        int partNo = 0;
        while (true)
        {
            if (body[pos..].StartsWith("--"u8))
            {
                return form;
            }

            while (pos < body.Length && body[pos] is (byte)' ' or (byte)'\t')
            {
                pos++;
            }

            if (body[pos..].StartsWith("\r\n"u8))
            {
                pos += 2;
            }
            else if (pos < body.Length && body[pos] == (byte)'\n')
            {
                pos++;
            }
            else
            {
                throw new MultipartException($"Malformed multipart body: expected a line break after the boundary at byte {pos}.");
            }

            if (++partNo > limits.MaxParts)
            {
                throw new MultipartException($"The multipart body has more than {limits.MaxParts} parts (FormLimits.MaxParts).", 413);
            }

            int bodyStart;
            ReadOnlySpan<byte> headerBlock;
            if (body[pos..].StartsWith("\r\n"u8))
            {
                headerBlock = default;
                bodyStart = pos + 2;
            }
            else
            {
                int he = body[pos..].IndexOf("\r\n\r\n"u8);
                if (he < 0)
                {
                    throw new MultipartException($"Part #{partNo} has no blank line after its headers (the body ends mid-headers).");
                }

                if (he > limits.MaxPartHeaderBytes)
                {
                    throw new MultipartException($"Part #{partNo} has more than {limits.MaxPartHeaderBytes} bytes of headers (FormLimits.MaxPartHeaderBytes).", 431);
                }

                headerBlock = body.Slice(pos, he);
                bodyStart = pos + he + 4;
            }

            int end = body[bodyStart..].IndexOf(needle);
            if (end < 0)
            {
                throw new MultipartException($"Part #{partNo} is never closed: the boundary '--{boundary}' does not follow it. The upload may be truncated.");
            }

            int dataLen = end;
            pos = bodyStart + end + needle.Length;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in Encoding.UTF8.GetString(headerBlock).Split('\n'))
            {
                string l = line.TrimEnd('\r');
                int colon = l.IndexOf(':');
                if (colon > 0)
                {
                    headers[l[..colon].Trim()] = l[(colon + 1)..].Trim();
                }
            }

            if (!headers.TryGetValue("Content-Disposition", out string? disposition))
            {
                throw new MultipartException($"Part #{partNo} has no Content-Disposition header.");
            }

            string? name = null, fileName = null;
            foreach (KeyValuePair<string, string> p in Parameters(disposition))
            {
                if (p.Key.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    name = p.Value;
                }
                else if (p.Key.Equals("filename", StringComparison.OrdinalIgnoreCase))
                {
                    fileName = p.Value;
                }
            }

            if (name == null)
            {
                throw new MultipartException($"Part #{partNo} has a Content-Disposition without a name: '{disposition}'.");
            }

            ReadOnlyMemory<byte> data = bodyMemory.Slice(bodyStart, dataLen);
            if (fileName != null)
            {
                headers.TryGetValue("Content-Type", out string? ct);
                form.FileList.Add(new UploadedFile(name, fileName, ct ?? "application/octet-stream", data, headers));
            }
            else
            {
                if (dataLen > limits.MaxFieldBytes)
                {
                    throw new MultipartException($"The field '{name}' is {dataLen:N0} bytes, over FormLimits.MaxFieldBytes ({limits.MaxFieldBytes:N0}). If it is a file, the client should send a filename.", 413);
                }

                form.FieldList.Add(new FormField(name, Encoding.UTF8.GetString(data.Span)));
            }

            if (pos >= body.Length)
            {
                throw new MultipartException("The multipart body ends without the closing boundary '--" + boundary + "--'. The upload may be truncated.");
            }
        }
    }
}
