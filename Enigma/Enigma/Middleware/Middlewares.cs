using System.Diagnostics;
using System.Text;

namespace Enigma;

public sealed class CorsOptions
{
    public string Origin { get; set; } = "*";

    public string Methods { get; set; } = "GET, POST, PUT, PATCH, DELETE, OPTIONS";

    public string Headers { get; set; } = "Content-Type, Authorization";

    public bool Credentials { get; set; }

    public int MaxAgeSeconds { get; set; } = 600;
}

/// <summary>Ready-made middleware, in the spirit of morgan, cors and express.static.</summary>
public static class Middlewares
{
    /// <summary>Prints one line per request after it finishes: <c>GET /path 200 1.23ms</c>.</summary>
    public static Middleware Logger(Action<string>? write = null)
    {
        write ??= static line => Console.WriteLine(line);
        return async (req, res, next) =>
        {
            long t0 = Stopwatch.GetTimestamp();
            await next().ConfigureAwait(false);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            write($"{req.Method} {req.Url} {res.StatusCode} {ms:F2}ms");
        };
    }

    /// <summary>Adds CORS headers and answers preflight (OPTIONS) requests.</summary>
    public static Middleware Cors(CorsOptions? options = null)
    {
        options ??= new CorsOptions();
        return (req, res, next) =>
        {
            res.Header("Access-Control-Allow-Origin", options.Origin);
            if (options.Origin != "*")
            {
                res.Header("Vary", "Origin");
            }

            if (options.Credentials)
            {
                res.Header("Access-Control-Allow-Credentials", "true");
            }

            if (req.Verb == Method.Options && req.Header("Access-Control-Request-Method") != null)
            {
                res.Status(204)
                    .Header("Access-Control-Allow-Methods", options.Methods)
                    .Header("Access-Control-Allow-Headers", options.Headers)
                    .Header("Access-Control-Max-Age", options.MaxAgeSeconds.ToString());
                return res.End();
            }

            return next();
        };
    }

    /// <summary>Gives every request an id, echoes it in the X-Request-Id header and honours one sent by the client.</summary>
    public static Middleware RequestId() => (req, res, next) =>
    {
        res.Header("X-Request-Id", req.Header("X-Request-Id") is { Length: > 0 and <= 128 } given && given.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? given : req.Id);
        return next();
    };

    /// <summary>Serves static files from <paramref name="directory"/>. Unknown paths fall through to the next layer.</summary>
    public static Middleware Static(string directory, string urlPrefix = "")
    {
        string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string prefix = Router.NormalizePrefix(urlPrefix, "Static()");
        return async (req, res, next) =>
        {
            if (req.Verb is not (Method.Get or Method.Head))
            {
                await next().ConfigureAwait(false);
                return;
            }

            string path = Uri.UnescapeDataString(req.Path);
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                await next().ConfigureAwait(false);
                return;
            }

            string relative = path[prefix.Length..].TrimStart('/');
            if (relative.Contains('\0'))
            {
                throw new HttpException(400, "Invalid path.");
            }

            string full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root, StringComparison.Ordinal) && full + Path.DirectorySeparatorChar != root)
            {
                throw new HttpException(403, "That path is outside the static directory.");
            }

            if (Directory.Exists(full))
            {
                full = Path.Combine(full, "index.html");
            }

            if (!File.Exists(full))
            {
                await next().ConfigureAwait(false);
                return;
            }

            await res.SendFile(full).ConfigureAwait(false);
        };
    }
}
