using Blink;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlogApp;
using Enigma;
using Enigma.Postgres;

string? envFile = DotEnv.Load();
AppConfig cfg = AppConfig.FromEnvironment();
if (envFile != null) { Console.WriteLine($"[blog] loaded settings from {envFile}"); }

// ---- CLI: `dotnet BlogApp.dll migrate up|down [n]|status|new <name>` -------------------------------------------
if (args.Length > 0 && args[0] == "migrate")
{
    return await MigrateCli.RunAsync(cfg, args[1..]);
}

// ---- compose ----------------------------------------------------------------------------------------------------
var db = new PgPool(PgOptions.Parse(cfg.DatabaseUrl));
var hasher = new PasswordHasher(cfg.Pbkdf2Iterations);
IEmailSender sender = cfg.Smtp != null ? new SmtpEmailSender(cfg.Smtp, cfg.EmailFrom) : new ConsoleEmailSender();
await using var mail = new EmailQueue(sender);
var limiter = new RateLimiter(cfg.RateLimitPerMinute, cfg.TrustProxy);

var app = new EnigmaApp(new EnigmaOptions
{
    MaxBodySize = 256 * 1024,
    Json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull },
});

if (cfg.MigrateOnStart)
{
    var migrator = new Migrator(db, cfg.MigrationsDir, Console.Out);
    await migrator.UpAsync();
}

Console.WriteLine($"[blog] emails: {mail.SenderName}{(cfg.Smtp != null ? $" via {cfg.Smtp.Host}:{cfg.Smtp.Port}" : " (printed to this console; set SMTP_HOST to really send)")}");

app.UseBlink(Path.Combine(AppContext.BaseDirectory, "views"));

// ---- middleware -------------------------------------------------------------------------------------------------
app.Use(Middlewares.Logger());
app.Use(Middlewares.RequestId());
app.Use((req, res, next) =>
{
    res.Header("X-Content-Type-Options", "nosniff");
    res.Header("X-Frame-Options", "DENY");
    res.Header("Referrer-Policy", "same-origin");
    res.Header("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'");
    if (req.PathBytes.StartsWith("/api/"u8)) { req.PreferJson = true; res.Header("Cache-Control", "no-store"); }
    return next();
});
app.Use(Auth.Authenticate(new PgPoolHolder(db)));
app.Use(Middlewares.Static(Path.Combine(AppContext.BaseDirectory, "wwwroot")));

// ---- errors: JSON for ApiException, framework default for everything else ----------------------------------------
app.OnError((ex, req, res) =>
{
    if (ex is ApiException api)
    {
        res.Status(api.Status);
        foreach (var h in api.Headers) { res.Header(h.Key, h.Value); }
        _ = res.Json(new { error = true, status = api.Status, code = api.Code, message = api.Message, fields = api.Fields, requestId = req.Id });
        return;
    }

    app.DefaultErrorHandler(ex, req, res);
});

// ---- routes -----------------------------------------------------------------------------------------------------
app.Get("/health", async (req, res) =>
{
    long one = await db.ScalarAsync<long>("select 1");
    await res.Json(new { status = one == 1 ? "ok" : "bad", time = DateTimeOffset.UtcNow });
});

AuthApi.Map(app, db, cfg, hasher, mail, limiter);
PostsApi.Map(app, db);

app.NotFound((req, res) => req.PreferJson
    ? throw new ApiException(404, "not_found", $"No route for {req.Method} {req.Path}")
    : res.Status(404).Render("404"));

Console.WriteLine($"[blog] listening on {cfg.BaseUrl} (port {cfg.Port})");
app.Listen(cfg.Port);
return 0;

static class MigrateCli
{
    public static async Task<int> RunAsync(AppConfig cfg, string[] a)
    {
        string cmd = a.Length > 0 ? a[0] : "status";
        try
        {
            if (cmd == "new")
            {
                if (a.Length < 2) { Console.Error.WriteLine("usage: migrate new <name>"); return 2; }
                Console.WriteLine("created " + Migrator.New(Path.Combine(Directory.GetCurrentDirectory(), "migrations"), a[1]));
                return 0;
            }

            await using var db = new PgPool(PgOptions.Parse(cfg.DatabaseUrl));
            var m = new Migrator(db, cfg.MigrationsDir, Console.Out);
            switch (cmd)
            {
                case "up": await m.UpAsync(); break;
                case "down": await m.DownAsync(a.Length > 1 ? int.Parse(a[1]) : 1); break;
                case "status": await m.StatusAsync(); break;
                default: Console.Error.WriteLine("usage: migrate up | down [n] | status | new <name>"); return 2;
            }

            return 0;
        }
        catch (Exception ex) when (ex is MigrationException or PgException)
        {
            Console.Error.WriteLine("migration failed: " + ex.Message);
            return 1;
        }
    }
}
