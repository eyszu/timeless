using System.Globalization;

namespace Enigma.Postgres;

public enum PgSslMode
{
    /// <summary>Never use TLS.</summary>
    Disable,

    /// <summary>Use TLS if the server offers it, otherwise continue unencrypted.</summary>
    Prefer,

    /// <summary>Fail unless the connection is encrypted.</summary>
    Require,
}

public sealed class PgOptions
{
    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = 5432;

    public string Database { get; set; } = "postgres";

    public string Username { get; set; } = "postgres";

    public string? Password { get; set; }

    public PgSslMode SslMode { get; set; } = PgSslMode.Prefer;

    /// <summary>Accept any server certificate. Only for development or private networks.</summary>
    public bool TrustServerCertificate { get; set; }

    public int MaxPoolSize { get; set; } = 10;

    public string ApplicationName { get; set; } = "enigma";

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Longest a single command may run. The connection is discarded when it is exceeded.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest to wait for a free pooled connection.</summary>
    public TimeSpan AcquireTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Idle connections older than this are closed instead of reused.</summary>
    public TimeSpan MaxIdleTime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Accepts a URL (<c>postgres://user:pass@host:5432/db?sslmode=require</c>) or a key=value string
    /// (<c>Host=..;Port=..;Database=..;Username=..;Password=..;SSL Mode=Require;Maximum Pool Size=20</c>).
    /// </summary>
    public static PgOptions Parse(string connection)
    {
        var o = new PgOptions();
        if (connection.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || connection.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(connection);
            o.Host = uri.Host;
            o.Port = uri.Port > 0 ? uri.Port : 5432;
            string db = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
            if (db.Length > 0)
            {
                o.Database = db;
            }

            if (uri.UserInfo.Length > 0)
            {
                string[] up = uri.UserInfo.Split(':', 2);
                o.Username = Uri.UnescapeDataString(up[0]);
                o.Password = up.Length > 1 ? Uri.UnescapeDataString(up[1]) : null;
            }

            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = pair.Split('=', 2);
                o.Set(Uri.UnescapeDataString(kv[0]), kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "");
            }

            return o;
        }

        foreach (string pair in connection.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            if (kv.Length == 2)
            {
                o.Set(kv[0].Trim(), kv[1].Trim());
            }
        }

        return o;
    }

    private void Set(string key, string value)
    {
        switch (key.Replace(" ", "").ToLowerInvariant())
        {
            case "host" or "server": Host = value; break;
            case "port": Port = int.Parse(value, CultureInfo.InvariantCulture); break;
            case "database" or "dbname": Database = value; break;
            case "username" or "user" or "userid": Username = value; break;
            case "password": Password = value; break;
            case "sslmode":
                SslMode = value.ToLowerInvariant() switch
                {
                    "disable" => PgSslMode.Disable,
                    "require" or "verify-ca" or "verify-full" => PgSslMode.Require,
                    _ => PgSslMode.Prefer,
                };
                break;
            case "trustservercertificate": TrustServerCertificate = value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
            case "maximumpoolsize" or "maxpoolsize" or "max_pool_size": MaxPoolSize = int.Parse(value, CultureInfo.InvariantCulture); break;
            case "applicationname" or "application_name": ApplicationName = value; break;
            case "commandtimeout": CommandTimeout = TimeSpan.FromSeconds(int.Parse(value, CultureInfo.InvariantCulture)); break;
        }
    }
}
