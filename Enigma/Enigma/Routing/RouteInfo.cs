using Enigma.Routing;

namespace Enigma;

/// <summary>One layer of a pipeline (a middleware or the final handler) plus where it was registered.</summary>
internal sealed class Layer
{
    public Layer(Middleware fn, string kind, string file, int line, string? prefix = null)
    {
        Fn = fn;
        Kind = kind;
        File = file;
        Line = line;
        Prefix = prefix;
    }

    public Middleware Fn { get; }

    public string Kind { get; }

    public string File { get; }

    public int Line { get; }

    public string? Prefix { get; }

    public string Location => File.Length == 0 ? "(framework)" : $"{Path.GetFileName(File)}:{Line}";

    public override string ToString() => Prefix == null ? $"{Kind} at {Location}" : $"{Kind} for '{Prefix}' at {Location}";
}

/// <summary>A registered route.</summary>
public sealed class RouteInfo
{
    internal const int MaxParams = 16;

    internal RouteInfo(Method method, string pattern, string[] paramNames, string file, int line)
    {
        Method = method;
        Pattern = pattern;
        ParamNames = paramNames;
        File = file;
        Line = line;
    }

    public Method Method { get; }

    /// <summary>The pattern as registered, for example <c>/users/:id</c>.</summary>
    public string Pattern { get; }

    public string[] ParamNames { get; }

    public string File { get; }

    public int Line { get; }

    /// <summary>Per-route body limit. Null means <see cref="EnigmaOptions.MaxBodySize"/>.</summary>
    public long? MaxBodyBytes { get; private set; }

    internal Layer[] Own { get; set; } = [];

    internal Layer[] Chain { get; set; } = [];

    public string Location => File.Length == 0 ? "(unknown)" : $"{System.IO.Path.GetFileName(File)}:{Line}";

    /// <summary>Allows request bodies up to <paramref name="bytes"/> on this route, for example for uploads.</summary>
    public RouteInfo MaxBody(long bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "MaxBody must be zero or more bytes.");
        }

        MaxBodyBytes = bytes;
        return this;
    }

    internal RouteInfo WithPrefix(string prefix)
    {
        string joined = Pattern == "/" ? prefix : prefix + Pattern;
        (string[] names, _) = RouteTable.ParsePattern(joined, $"registered at {Location}");
        var copy = new RouteInfo(Method, joined, names, File, Line) { Own = Own };
        if (MaxBodyBytes is long m)
        {
            copy.MaxBody(m);
        }

        return copy;
    }

    public override string ToString() => $"{Method.ToString().ToUpperInvariant()} {Pattern}";
}
