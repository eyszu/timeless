using System.Collections.Concurrent;
using Enigma;

namespace BlogApp;

/// <summary>Fixed-window in-memory rate limiter, keyed by client IP and bucket. One process only; use Redis/etc. when you scale out.</summary>
public sealed class RateLimiter(int perMinute, bool trustProxy)
{
    private readonly ConcurrentDictionary<string, (long Window, int Count)> _hits = new();
    private long _lastSweep;

    public Middleware For(string bucket) => (req, res, next) =>
    {
        if (perMinute <= 0) { return next(); }
        string ip = trustProxy && req.Header("X-Forwarded-For") is { Length: > 0 } xff ? xff.Split(',')[0].Trim() : req.Ip;
        long window = Environment.TickCount64 / 60_000;
        var entry = _hits.AddOrUpdate($"{bucket}|{ip}", (window, 1), (_, old) => old.Window == window ? (window, old.Count + 1) : (window, 1));
        Sweep(window);
        if (entry.Count > perMinute)
        {
            var ex = new ApiException(429, "rate_limited", "Too many requests. Try again in a minute.");
            ex.Headers["Retry-After"] = (60 - Environment.TickCount64 / 1000 % 60).ToString();
            throw ex;
        }

        return next();
    };

    private void Sweep(long window)
    {
        if (Interlocked.Exchange(ref _lastSweep, window) == window) { return; }
        foreach (var kv in _hits)
        {
            if (kv.Value.Window < window) { _hits.TryRemove(kv.Key, out _); }
        }
    }
}

public static class Auth
{
    public const string Cookie = "sid";

    public static string? TokenFrom(Request req)
    {
        string? h = req.Header("Authorization");
        if (h != null && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) { return h[7..].Trim(); }
        return req.Cookie(Cookie);
    }

    /// <summary>Loads the signed-in user (if any) into the request. Never fails: anonymous requests just have no user.</summary>
    public static Middleware Authenticate(PgPoolHolder db) => async (req, res, next) =>
    {
        string? token = TokenFrom(req);
        if (!string.IsNullOrEmpty(token) && token.Length <= 200)
        {
            AuthUser? u = await Users.FindBySessionAsync(db.Pool, Tokens.Hash(token));
            if (u != null) { req.Set("user", u); }
        }

        await next();
    };

    public static AuthUser Require(Request req) =>
        req.Get<AuthUser>("user") ?? throw new ApiException(401, "unauthenticated", "Sign in first.");

    public static AuthUser RequireVerified(Request req)
    {
        AuthUser u = Require(req);
        return u.EmailVerifiedAt != null ? u : throw new ApiException(403, "email_not_verified", "Verify your email address first.");
    }
}

/// <summary>Tiny wrapper so middleware can be built before/independently of DI. (Just holds the pool.)</summary>
public sealed record PgPoolHolder(Enigma.Postgres.PgPool Pool);
