using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Enigma;

/// <summary>
/// The default error handler. In development it explains what went wrong and where: the failing source line,
/// the request, the route and the middleware that was running. In production it says as little as possible
/// and logs the details with a request id.
/// </summary>
internal static partial class ErrorPage
{
    private enum Kind { Text, Json, Html }

    private sealed record FrameInfo(string Name, string? File, int Line, bool User);

    private static readonly HashSet<string> Redacted = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "cookie", "set-cookie", "proxy-authorization", "x-api-key",
    };

    private static Kind Negotiate(Request req)
    {
        if (req.PreferJson)
        {
            return Kind.Json;
        }

        string accept = req.Header("Accept") ?? "";
        if (accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            return Kind.Html;
        }

        if (accept.Contains("json", StringComparison.OrdinalIgnoreCase) || (req.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return Kind.Json;
        }

        return Kind.Text;
    }

    private static Exception Unwrap(Exception ex)
    {
        while (true)
        {
            if (ex is AggregateException { InnerExceptions.Count: 1 } agg)
            {
                ex = agg.InnerExceptions[0];
            }
            else if (ex is TargetInvocationException { InnerException: not null } tie)
            {
                ex = tie.InnerException!;
            }
            else
            {
                return ex;
            }
        }
    }

    // ---- the default handler ------------------------------------------------------------------------------

    public static void Handle(EnigmaApp app, Exception error, Request req, Response res)
    {
        Exception ex = Unwrap(error);
        int status = ex is HttpException he ? he.Status : 500;
        res.Reset();
        res.Status(status);
        if (ex is HttpException h)
        {
            foreach (KeyValuePair<string, string> kv in h.Headers)
            {
                res.Header(kv.Key, kv.Value);
            }
        }

        bool dev = app.Development;
        List<FrameInfo> frames = Frames(ex);
        if (status >= 500)
        {
            LogServerError(dev, req, status, error, frames);
        }
        else if (dev && app.Settings.Log)
        {
            Log.Warn($"{req.Method} {req.Url} -> {status}: {ex.Message}");
        }

        Kind kind = Negotiate(req);
        string reason = StatusText.Reason(status);
        // 4xx from HttpException carries a message meant for the client. 5xx details stay in development.
        string publicMessage = ex is HttpException && status < 500 ? ex.Message : reason;

        if (!dev)
        {
            WriteSimple(res, kind, status, publicMessage, req.Id);
            return;
        }

        switch (kind)
        {
            case Kind.Html:
                res.Html(RenderHtml(app, ex, error, req, status, frames)).GetAwaiter().GetResult();
                break;
            case Kind.Json:
                res.Json(DevObject(ex, req, status, frames)).GetAwaiter().GetResult();
                break;
            default:
                res.Send(RenderText(ex, req, status, frames)).GetAwaiter().GetResult();
                break;
        }
    }

    /// <summary>A plain error for things like 405.</summary>
    public static void Simple(EnigmaApp app, Request req, Response res, int status, string message)
    {
        res.Status(status);
        if (app.Development && app.Settings.Log)
        {
            Log.Warn($"{req.Method} {req.Url} -> {status}: {message}");
        }

        WriteSimple(res, Negotiate(req), status, app.Development ? message : StatusText.Reason(status), req.Id);
    }

    public static void NotFound(EnigmaApp app, Request req, Response res)
    {
        string message = $"Cannot {req.Method} {req.Path}";
        if (app.Development)
        {
            string path = req.Path;
            string first = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var suggestions = app.Routes
                .Where(r => FirstSegment(r.Pattern) is string f && (f == first || (f.Length > 0 && !f.StartsWith(':') && Distance(f, first) <= 2)))
                .Take(6)
                .Select(r => $"{r.Method.ToString().ToUpperInvariant()} {r.Pattern}  ({r.Location})")
                .ToList();
            if (suggestions.Count > 0)
            {
                message += ". Did you mean: " + string.Join("; ", suggestions);
            }
            else if (app.Routes.Count > 0)
            {
                message += ". Registered routes: " + string.Join(", ", app.Routes.Take(8).Select(r => r.ToString())) + (app.Routes.Count > 8 ? ", ..." : "");
            }
        }

        res.Status(404);
        WriteSimple(res, Negotiate(req), 404, message, req.Id);
    }

    private static string? FirstSegment(string pattern) => pattern.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    private static int Distance(string a, string b)
    {
        int[] prev = new int[b.Length + 1], cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }

    private static void WriteSimple(Response res, Kind kind, int status, string message, string requestId)
    {
        switch (kind)
        {
            case Kind.Json:
                res.Json(new Dictionary<string, object?> { ["error"] = StatusText.Reason(status), ["status"] = status, ["message"] = message, ["requestId"] = requestId }).GetAwaiter().GetResult();
                break;
            case Kind.Html:
                res.Html($"<!doctype html><meta charset=utf-8><title>{status} {StatusText.Reason(status)}</title><body style=\"font:16px system-ui;margin:3rem\"><h1>{status} {WebUtility.HtmlEncode(StatusText.Reason(status))}</h1><p>{WebUtility.HtmlEncode(message)}</p><small>request {requestId}</small>").GetAwaiter().GetResult();
                break;
            default:
                res.Send(message == StatusText.Reason(status) ? $"{message} (request {requestId})\n" : $"{message}\n").GetAwaiter().GetResult();
                break;
        }
    }

    // ---- logging ------------------------------------------------------------------------------------------

    private static void LogServerError(bool dev, Request req, int status, Exception original, List<FrameInfo> frames)
    {
        Exception ex = Unwrap(original);
        var sb = new StringBuilder();
        sb.Append($"{Log.Bold($"{req.Method} {req.Url}")} -> {status}  {Log.Red(ex.GetType().Name)}: {ex.Message}  {Log.Dim("[request " + req.Id + "]")}");
        if (dev)
        {
            FrameInfo? first = frames.FirstOrDefault(f => f.User);
            if (first != null)
            {
                sb.Append($"\n         at {Log.Cyan($"{first.File}:{first.Line}")} in {first.Name}");
            }

            if (req.Matched != null)
            {
                sb.Append($"\n         route {req.Matched} registered at {req.Matched.Location}");
            }

            sb.Append(Log.Dim("\n         (full stack trace is in the error page: open the URL in a browser or send Accept: text/plain)"));
        }
        else
        {
            sb.Append('\n').Append(original);
        }

        Log.Error(sb.ToString());
    }

    // ---- frames & hints -----------------------------------------------------------------------------------

    private static List<FrameInfo> Frames(Exception ex)
    {
        var list = new List<FrameInfo>();
        Assembly self = typeof(ErrorPage).Assembly;
        foreach (StackFrame f in new StackTrace(ex, true).GetFrames())
        {
            MethodBase? m = f.GetMethod();
            Type? t = m?.DeclaringType;
            if (m == null || t == null)
            {
                continue;
            }

            bool framework = t.Assembly == self || (t.Namespace?.StartsWith("System", StringComparison.Ordinal) ?? false)
                || (t.Namespace?.StartsWith("Microsoft", StringComparison.Ordinal) ?? false);
            Type outer = t;
            while (outer.DeclaringType != null && outer.Name.Contains('<'))
            {
                outer = outer.DeclaringType;
            }

            string name = m.Name;
            string generated = name == "MoveNext" ? t.Name : name;
            if (generated.Contains("b__", StringComparison.Ordinal) || generated.StartsWith("<<", StringComparison.Ordinal))
            {
                name = "(lambda)";
            }
            else if (GeneratedName().Match(generated) is { Success: true } gen)
            {
                name = gen.Groups[1].Value;
            }

            list.Add(new FrameInfo($"{outer.Name}.{name}", f.GetFileName(), f.GetFileLineNumber(), !framework && f.GetFileName() != null));
        }

        return list;
    }

    [GeneratedRegex("^<(.+?)>")]
    private static partial Regex GeneratedName();

    private static string? Hint(Exception ex, Request req, int status)
    {
        Exception? inner = ex.InnerException;
        return ex switch
        {
            MultipartException => "The client must send multipart/form-data with a boundary. With curl: curl -F 'file=@photo.png' -F 'title=hi' URL. If the upload is large, check the route's .MaxBody(...) and FormLimits.",
            HttpException { Status: 413 } => "The body is bigger than allowed. Raise EnigmaOptions.MaxBodySize, or use .MaxBody(bytes) on just the upload route.",
            HttpException { Status: 415 } => "The Content-Type of the request does not match what the handler reads. For req.Json<T>() send application/json; for req.Form() send multipart/form-data or application/x-www-form-urlencoded.",
            HttpException when inner is System.Text.Json.JsonException => "The body is not valid JSON for that type. Property names are matched case-insensitively (camelCase by default, see EnigmaOptions.Json); check the types too (a string where a number is expected fails).",
            NullReferenceException => "Something was null. Note that req.Param(...), req.Query(...), req.Header(...) and req.Cookie(...) return null when the value is missing.",
            InvalidOperationException when ex.Message.Contains("already sent") => "Something wrote to the response after it was finished. Add 'return' after res.Send()/Json()/End(), and don't call next() after responding.",
            InvalidOperationException when ex.Message.Contains("next() was called more") => "Each middleware may call next() once. Look for a missing 'return' before a second next() call.",
            KeyNotFoundException => "A dictionary or JSON lookup used a key that is not there.",
            UnauthorizedAccessException => "The process may not touch that path. Check the file or directory permissions of the user running the app.",
            DirectoryNotFoundException => "The directory does not exist (for uploads, create it first with Directory.CreateDirectory).",
            TaskCanceledException or OperationCanceledException => "An awaited operation was cancelled or timed out.",
            _ when status == 500 && ex.GetType().Name.Contains("Sql", StringComparison.Ordinal) => "A database call failed. The inner exception usually has the server's message.",
            _ => null,
        };
    }

    // ---- development renderings ---------------------------------------------------------------------------

    private static string? Snippet(FrameInfo? f, bool html)
    {
        if (f?.File == null || !File.Exists(f.File) || f.Line <= 0)
        {
            return null;
        }

        try
        {
            string[] lines = File.ReadAllLines(f.File);
            int from = Math.Max(1, f.Line - 4), to = Math.Min(lines.Length, f.Line + 3);
            var sb = new StringBuilder();
            for (int n = from; n <= to; n++)
            {
                string text = lines[n - 1];
                string row = $"{(n == f.Line ? ">" : " ")} {n,4} | {text}";
                sb.AppendLine(html ? (n == f.Line ? $"<mark>{WebUtility.HtmlEncode(row)}</mark>" : WebUtility.HtmlEncode(row)) : row);
            }

            return sb.ToString().TrimEnd();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static IEnumerable<string> PipelineLines(Request req)
    {
        Layer[] chain = req.Chain;
        for (int i = 0; i < chain.Length; i++)
        {
            string marker = i == req.Depth ? ">" : " ";
            yield return $"{marker} {i + 1}. {chain[i]}";
        }
    }

    private static string BodyPreview(Request req)
    {
        if (req.BodyLen == 0)
        {
            return "(empty)";
        }

        string ct = req.ContentType ?? "";
        if (ct.Contains("json") || ct.StartsWith("text/") || ct.Contains("xml") || ct.Contains("urlencoded"))
        {
            string text = Encoding.UTF8.GetString(req.Body[..Math.Min(req.BodyLen, 1000)]);
            return req.BodyLen > 1000 ? text + $"... ({req.BodyLen:N0} bytes total)" : text;
        }

        return $"({req.BodyLen:N0} bytes of {(ct.Length == 0 ? "unknown type" : ct)})";
    }

    private static List<KeyValuePair<string, string>> SafeHeaders(Request req) =>
        [.. req.AllHeaders().Select(h => Redacted.Contains(h.Key) ? new KeyValuePair<string, string>(h.Key, "[redacted]") : h)];

    private static List<KeyValuePair<string, string>> RouteParams(Request req)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (string n in req.Matched?.ParamNames ?? [])
        {
            list.Add(new(n, req.Param(n) ?? ""));
        }

        return list;
    }

    private static string RenderText(Exception ex, Request req, int status, List<FrameInfo> frames)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{status} {StatusText.Reason(status)}");
        sb.AppendLine($"{ex.GetType().FullName}: {ex.Message}");
        if (Hint(ex, req, status) is string hint)
        {
            sb.AppendLine().AppendLine("Hint: " + hint);
        }

        FrameInfo? first = frames.FirstOrDefault(f => f.User);
        if (first != null)
        {
            sb.AppendLine().AppendLine($"Thrown at {first.File}:{first.Line} in {first.Name}");
            if (Snippet(first, false) is string code)
            {
                sb.AppendLine(code);
            }
        }

        sb.AppendLine().AppendLine($"Request {req.Id}: {req.Method} {req.Url}");
        sb.AppendLine($"Route: {(req.Matched == null ? "(none matched)" : $"{req.Matched} registered at {req.Matched.Location}")}");
        sb.AppendLine("Pipeline (> is the deepest layer reached):");
        foreach (string l in PipelineLines(req))
        {
            sb.AppendLine("  " + l);
        }

        foreach (KeyValuePair<string, string> p in RouteParams(req))
        {
            sb.AppendLine($"Param {p.Key} = {p.Value}");
        }

        sb.AppendLine($"Body: {BodyPreview(req)}");
        sb.AppendLine().AppendLine("Stack trace:").AppendLine(ex.ToString());
        return sb.ToString();
    }

    private static object DevObject(Exception ex, Request req, int status, List<FrameInfo> frames) => new Dictionary<string, object?>
    {
        ["error"] = StatusText.Reason(status),
        ["status"] = status,
        ["type"] = ex.GetType().FullName,
        ["message"] = ex.Message,
        ["hint"] = Hint(ex, req, status),
        ["requestId"] = req.Id,
        ["location"] = frames.FirstOrDefault(f => f.User) is { } f ? $"{f.File}:{f.Line}" : null,
        ["code"] = Snippet(frames.FirstOrDefault(f => f.User), false),
        ["request"] = new Dictionary<string, object?>
        {
            ["method"] = req.Method,
            ["url"] = req.Url,
            ["route"] = req.Matched == null ? null : $"{req.Matched} ({req.Matched.Location})",
            ["params"] = RouteParams(req).ToDictionary(p => p.Key, p => p.Value),
            ["body"] = BodyPreview(req),
        },
        ["pipeline"] = PipelineLines(req).ToArray(),
        ["stack"] = frames.Select(f => $"{f.Name} {(f.File == null ? "" : $"{f.File}:{f.Line}")}".Trim()).ToArray(),
    };

    private static string RenderHtml(EnigmaApp app, Exception ex, Exception original, Request req, int status, List<FrameInfo> frames)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.Append("""
<!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>
""").Append(status).Append(' ').Append(E(StatusText.Reason(status))).Append("""
</title>
<style>
:root{--bg:#fff;--fg:#1b1f24;--mut:#6a737d;--card:#f6f8fa;--line:#d0d7de;--err:#cf222e;--hl:#fff1c2}
@media(prefers-color-scheme:dark){:root{--bg:#0d1117;--fg:#e6edf3;--mut:#8b949e;--card:#161b22;--line:#30363d;--err:#ff7b72;--hl:#4a3b00}}
body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.5 system-ui,sans-serif}
main{max-width:980px;margin:0 auto;padding:24px 16px 64px}
h1{font-size:22px;margin:0 0 4px;color:var(--err)}h2{font-size:14px;text-transform:uppercase;letter-spacing:.06em;color:var(--mut);margin:28px 0 8px}
.msg{font-size:17px;margin:0 0 8px;word-break:break-word}.hint{background:var(--card);border-left:4px solid #2da44e;padding:10px 14px;border-radius:4px}
pre,code{font:13px/1.5 ui-monospace,Menlo,Consolas,monospace}pre{background:var(--card);border:1px solid var(--line);border-radius:6px;padding:12px;overflow:auto;margin:0}
mark{background:var(--hl);color:inherit;display:block}table{border-collapse:collapse;width:100%}td{border-bottom:1px solid var(--line);padding:4px 8px;vertical-align:top;word-break:break-word}
td:first-child{color:var(--mut);white-space:nowrap;width:1%}.user{font-weight:600}.fw{color:var(--mut)}.here{color:var(--err);font-weight:700}
</style><main>
""");
        sb.Append($"<h1>{status} {E(StatusText.Reason(status))}</h1>");
        sb.Append($"<p class=msg><b>{E(ex.GetType().FullName)}</b>: {E(ex.Message)}</p>");
        if (Hint(ex, req, status) is string hint)
        {
            sb.Append($"<p class=hint><b>Hint.</b> {E(hint)}</p>");
        }

        FrameInfo? first = frames.FirstOrDefault(f => f.User);
        if (first != null)
        {
            sb.Append($"<h2>Thrown at</h2><p><code>{E(first.File)}:{first.Line}</code> in <code>{E(first.Name)}</code></p>");
            if (Snippet(first, true) is string code)
            {
                sb.Append($"<pre>{code}</pre>");
            }
        }

        sb.Append("<h2>Request</h2><table>");
        sb.Append($"<tr><td>request</td><td>{E(req.Method)} {E(req.Url)} <span class=fw>(id {E(req.Id)}, from {E(req.Ip)})</span></td></tr>");
        sb.Append($"<tr><td>route</td><td>{(req.Matched == null ? "no route matched" : $"<code>{E(req.Matched.ToString())}</code> registered at <code>{E(req.Matched.Location)}</code>")}</td></tr>");
        foreach (KeyValuePair<string, string> p in RouteParams(req))
        {
            sb.Append($"<tr><td>param {E(p.Key)}</td><td>{E(p.Value)}</td></tr>");
        }

        foreach (KeyValuePair<string, string> q in req.QueryPairs())
        {
            sb.Append($"<tr><td>query {E(q.Key)}</td><td>{E(q.Value)}</td></tr>");
        }

        sb.Append($"<tr><td>body</td><td><code>{E(BodyPreview(req))}</code></td></tr></table>");

        sb.Append("<h2>Pipeline</h2><pre>");
        foreach (string l in PipelineLines(req))
        {
            sb.Append(l.StartsWith('>') ? $"<span class=here>{E(l)}</span>\n" : E(l) + "\n");
        }

        sb.Append("</pre><p class=fw>The arrow marks the deepest layer that had started when the error happened. Layers above it called next().</p>");

        sb.Append("<h2>Stack</h2><pre>");
        foreach (FrameInfo f in frames)
        {
            string loc = f.File == null ? "" : $"  {f.File}:{f.Line}";
            sb.Append(f.User ? $"<span class=user>{E(f.Name + loc)}</span>\n" : $"<span class=fw>{E(f.Name + loc)}</span>\n");
        }

        sb.Append("</pre>");
        Exception? inner = ex.InnerException;
        if (inner != null)
        {
            sb.Append("<h2>Caused by</h2><pre>");
            for (; inner != null; inner = inner.InnerException)
            {
                sb.Append(E($"{inner.GetType().FullName}: {inner.Message}\n"));
            }

            sb.Append("</pre>");
        }

        sb.Append("<h2>Headers</h2><table>");
        foreach (KeyValuePair<string, string> h in SafeHeaders(req))
        {
            sb.Append($"<tr><td>{E(h.Key)}</td><td>{E(h.Value)}</td></tr>");
        }

        sb.Append("</table><p class=fw>This page only appears in development mode. Set ENIGMA_ENV=production to hide it.</p></main>");
        return sb.ToString();
    }
}
