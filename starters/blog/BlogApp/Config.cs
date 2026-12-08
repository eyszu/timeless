using System.Globalization;

namespace BlogApp;

public sealed record SmtpConfig(string Host, int Port, string? User, string? Password, bool UseTls);

/// <summary>All settings come from environment variables, so the same build runs everywhere. See .env.example.</summary>
public sealed record AppConfig(
    int Port,
    string BaseUrl,
    string DatabaseUrl,
    bool MigrateOnStart,
    int Pbkdf2Iterations,
    int RateLimitPerMinute,
    bool TrustProxy,
    SmtpConfig? Smtp,
    string EmailFrom,
    TimeSpan VerifyTokenTtl,
    TimeSpan SessionTtl,
    string MigrationsDir)
{
    public bool IsHttps => BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static AppConfig FromEnvironment()
    {
        static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        static int Int(string name, int fallback) => Env(name) is string v ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;
        static bool Bool(string name, bool fallback) => Env(name) is string v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" : fallback;

        int port = Int("PORT", 3000);
        string? smtpHost = Env("SMTP_HOST");
        int smtpPort = Int("SMTP_PORT", 587);
        bool development = !(Env("ENIGMA_ENV")?.Equals("production", StringComparison.OrdinalIgnoreCase) ?? false);

        return new AppConfig(
            Port: port,
            BaseUrl: (Env("BASE_URL") ?? $"http://localhost:{port}").TrimEnd('/'),
            DatabaseUrl: Env("DATABASE_URL") ?? "postgres://postgres:postgres@localhost:5432/blog",
            MigrateOnStart: Bool("MIGRATE_ON_START", development),
            Pbkdf2Iterations: Int("PBKDF2_ITERATIONS", 600_000),
            RateLimitPerMinute: Int("RATE_LIMIT_PER_MINUTE", 30),
            TrustProxy: Bool("TRUST_PROXY", false),
            Smtp: smtpHost == null ? null : new SmtpConfig(smtpHost, smtpPort, Env("SMTP_USER"), Env("SMTP_PASSWORD"), Bool("SMTP_TLS", smtpPort != 25)),
            EmailFrom: Env("EMAIL_FROM") ?? "Blog <no-reply@localhost>",
            VerifyTokenTtl: TimeSpan.FromHours(Int("VERIFY_TOKEN_HOURS", 24)),
            SessionTtl: TimeSpan.FromDays(Int("SESSION_DAYS", 14)),
            MigrationsDir: Env("MIGRATIONS_DIR") ?? Path.Combine(AppContext.BaseDirectory, "migrations"));
    }
}
