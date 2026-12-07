using System.Text.Json;

namespace Enigma;

public sealed class EnigmaOptions
{
    /// <summary>IPv4 address to listen on.</summary>
    public string Host { get; set; } = "0.0.0.0";

    /// <summary>Reactor threads, each with its own epoll and listener. 0 means one per CPU.</summary>
    public int Reactors { get; set; }

    /// <summary>Pin each reactor thread to a CPU.</summary>
    public bool Pin { get; set; }

    /// <summary>Busy-poll epoll for this long before sleeping. Lowers latency, burns CPU.</summary>
    public int SpinMicroseconds { get; set; }

    /// <summary>Largest request body accepted. Individual routes can raise it with <c>.MaxBody(...)</c>.</summary>
    public long MaxBodySize { get; set; } = 8 * 1024 * 1024;

    /// <summary>Largest request line plus headers.</summary>
    public int MaxHeaderBytes { get; set; } = 16 * 1024;

    public int MaxHeaders { get; set; } = 100;

    /// <summary>Idle keep-alive connections are closed after this long.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public int Backlog { get; set; } = 4096;

    public int MaxEvents { get; set; } = 512;

    /// <summary>Limits for multipart/form-data and urlencoded bodies.</summary>
    public FormLimits Form { get; set; } = new();

    /// <summary>
    /// Development mode shows detailed error pages and prints the route table.
    /// Null means: on, unless ENIGMA_ENV, DOTNET_ENVIRONMENT or ASPNETCORE_ENVIRONMENT is "Production".
    /// </summary>
    public bool? Development { get; set; }

    /// <summary>Print the banner and route table, and log errors, to the console.</summary>
    public bool Log { get; set; } = true;

    public JsonSerializerOptions Json { get; set; } = new(JsonSerializerDefaults.Web);

    internal bool ResolveDevelopment()
    {
        if (Development is bool d)
        {
            return d;
        }

        foreach (string name in new[] { "ENIGMA_ENV", "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT" })
        {
            string? v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(v))
            {
                return !v.Equals("Production", StringComparison.OrdinalIgnoreCase);
            }
        }

        return true;
    }
}

public sealed class FormLimits
{
    /// <summary>Most parts a multipart body may have.</summary>
    public int MaxParts { get; set; } = 1000;

    /// <summary>Largest non-file field.</summary>
    public int MaxFieldBytes { get; set; } = 1024 * 1024;

    /// <summary>Largest header block of a single part.</summary>
    public int MaxPartHeaderBytes { get; set; } = 8 * 1024;

    /// <summary>Most fields in an urlencoded body.</summary>
    public int MaxUrlencodedFields { get; set; } = 2000;
}
