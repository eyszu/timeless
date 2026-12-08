using System.Collections.Concurrent;
using System.Text;

namespace Blink;

public sealed class BlinkOptions
{
    /// <summary>Escape &amp; &lt; &gt; " ' in everything printed with {{ }} unless it is marked |safe. On by default.</summary>
    public bool AutoEscape { get; set; } = true;

    /// <summary>Printing, indexing or calling something undefined is an error (with a hint) instead of printing nothing. Recommended in development.</summary>
    public bool StrictUndefined { get; set; }

    /// <summary>Re-read a template file when it changed on disk. Recommended in development; leave off in production.</summary>
    public bool AutoReload { get; set; }

    /// <summary>Remove the first newline after a {% block tag %}.</summary>
    public bool TrimBlocks { get; set; }

    /// <summary>Strip spaces and tabs before a {% block tag %} at the start of a line.</summary>
    public bool LStripBlocks { get; set; }

    /// <summary>Added to template names that have no extension: Render("home") loads home.html.</summary>
    public string DefaultExtension { get; set; } = ".html";
}

public sealed record TemplateSource(string DisplayName, string Text, long Version);

public interface ITemplateLoader
{
    /// <summary>Returns the template text, or null if there is no such template.</summary>
    TemplateSource? Load(string name);

    /// <summary>A number that changes when the template changes (for AutoReload), or null if it is missing.</summary>
    long? GetVersion(string name);

    /// <summary>Known template names, used for "did you mean" hints.</summary>
    IEnumerable<string> Names();

    /// <summary>Where templates are looked for, for error messages.</summary>
    string Describe();
}

/// <summary>Loads templates from a directory. Names cannot escape it.</summary>
public sealed class FileSystemLoader : ITemplateLoader
{
    private readonly string _root;

    public FileSystemLoader(string directory) => _root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private string? Resolve(string name)
    {
        if (name.Contains('\0')) { return null; }
        string full = Path.GetFullPath(Path.Combine(_root, name.TrimStart('/', '\\')));
        return full.StartsWith(_root, StringComparison.Ordinal) ? full : null;
    }

    public TemplateSource? Load(string name)
    {
        string? path = Resolve(name);
        if (path == null || !File.Exists(path)) { return null; }
        return new TemplateSource(Path.GetRelativePath(_root, path).Replace('\\', '/'), File.ReadAllText(path), File.GetLastWriteTimeUtc(path).Ticks);
    }

    public long? GetVersion(string name)
    {
        string? path = Resolve(name);
        return path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : null;
    }

    public IEnumerable<string> Names() =>
        Directory.Exists(_root) ? Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')) : [];

    public string Describe() => _root;
}

/// <summary>Templates held in memory: handy for tests and for templates embedded in your code.</summary>
public sealed class DictionaryLoader(IDictionary<string, string> templates) : ITemplateLoader
{
    public TemplateSource? Load(string name) => templates.TryGetValue(name, out string? t) ? new TemplateSource(name, t, t.GetHashCode()) : null;

    public long? GetVersion(string name) => templates.TryGetValue(name, out string? t) ? t.GetHashCode() : null;

    public IEnumerable<string> Names() => templates.Keys;

    public string Describe() => "the in-memory template dictionary";
}

/// <summary>A compiled template. Thread-safe: render it from as many threads as you like.</summary>
public sealed class Template
{
    internal readonly BlinkEngine Engine;
    internal readonly Source Src;
    internal readonly Node[] Nodes;
    internal readonly List<BlockNode> BlockList;
    internal readonly ExtendsNode? Extends;

    internal Template(BlinkEngine engine, Source src, Node[] nodes, List<BlockNode> blocks, ExtendsNode? extends)
    {
        Engine = engine;
        Src = src;
        Nodes = nodes;
        BlockList = blocks;
        Extends = extends;
    }

    public string Name => Src.Name;

    public string Render(object? model = null, IDictionary<string, object?>? locals = null) => Engine.Render(this, model, locals);

    internal void Exec(Ctx c)
    {
        if (Extends == null)
        {
            Node.RenderAll(Nodes, c);
            return;
        }

        // Collect block overrides from the most derived template up to the root, then render the root.
        c.Blocks ??= new Dictionary<string, List<BlockNode>>(StringComparer.Ordinal);
        var derived = new List<Template>();
        Template cur = this;
        while (cur.Extends is { } ext)
        {
            derived.Add(cur);
            foreach (BlockNode b in cur.BlockList)
            {
                if (!c.Blocks.TryGetValue(b.Name, out List<BlockNode>? list)) { c.Blocks[b.Name] = list = []; }
                list.Add(b);
            }

            string parentName;
            try { parentName = Rt.ToStr(ext.Parent.Eval(c)); }
            catch (BlinkException ex) when (!ex.IsLocated) { throw ext.Parent.Fail(ex.Detail, ex.Hint); }
            c.Enter($"extends '{parentName}'");
            try { cur = Engine.GetTemplate(parentName); }
            catch (BlinkException ex) when (!ex.IsLocated)
            {
                (int line, int col) = cur.Src.Locate(ext.Pos);
                ex.Locate(cur.Src, line, col);
                throw;
            }
        }

        foreach (BlockNode b in cur.BlockList)
        {
            if (!c.Blocks.TryGetValue(b.Name, out List<BlockNode>? list)) { c.Blocks[b.Name] = list = []; }
            list.Add(b);
        }

        // top-level {% set %}, {% macro %} and imports of the child templates run before the parent renders
        for (int i = derived.Count - 1; i >= 0; i--)
        {
            foreach (Node n in derived[i].Nodes)
            {
                if (n is SetNode or SetBlockNode or MacroNode or ImportNode) { n.Render(c); }
            }
        }

        try { Node.RenderAll(cur.Nodes, c); }
        finally { c.Depth -= derived.Count; }
    }
}

/// <summary>
/// The template engine. Create one per application and keep it: it caches compiled templates.
/// <code>
/// var blink = new BlinkEngine("views");
/// string html = blink.Render("home", new { title = "Hi", posts });
/// </code>
/// </summary>
public sealed class BlinkEngine
{
    private sealed record Cached(Template Template, long Version);

    private readonly ConcurrentDictionary<string, Cached> _cache = new(StringComparer.Ordinal);

    public BlinkEngine(string directory, BlinkOptions? options = null) : this(new FileSystemLoader(directory), options)
    {
    }

    public BlinkEngine(ITemplateLoader loader, BlinkOptions? options = null)
    {
        Loader = loader;
        Options = options ?? new BlinkOptions();
        Filters = Blink.Filters.BuildFilters();
        Tests = Blink.Filters.BuildTests();
        Globals = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["range"] = (Callable)Range,
            ["namespace"] = (Callable)(a => { var ns = new Namespace(); if (a.Named != null) { foreach (var kv in a.Named) { ns[kv.Key] = kv.Value; } } return ns; }),
            ["now"] = (Callable)(a => DateTimeOffset.UtcNow),
            ["dict"] = (Callable)(a => { var d = new Dictionary<string, object?>(); if (a.Named != null) { foreach (var kv in a.Named) { d[kv.Key] = kv.Value; } } return d; }),
        };
    }

    public ITemplateLoader Loader { get; }

    public BlinkOptions Options { get; }

    internal Dictionary<string, FilterFn> Filters { get; }

    internal Dictionary<string, Func<object?, Args, bool>> Tests { get; }

    /// <summary>Variables every template can see (functions, site name, ...).</summary>
    public IDictionary<string, object?> Globals { get; }

    /// <summary>Marks text as already-safe HTML so it is not escaped.</summary>
    public static SafeString Safe(string html) => new(html);

    public BlinkEngine AddFilter(string name, FilterFn filter)
    {
        Filters[name] = filter;
        return this;
    }

    public BlinkEngine AddFilter(string name, Func<object?, object?> filter) => AddFilter(name, (v, a) => filter(v));

    public BlinkEngine AddTest(string name, Func<object?, Args, bool> test)
    {
        Tests[name] = test;
        return this;
    }

    public BlinkEngine AddGlobal(string name, object? value)
    {
        Globals[name] = value;
        return this;
    }

    public BlinkEngine AddFunction(string name, Callable fn) => AddGlobal(name, fn);

    private static object? Range(Args a)
    {
        long start = 0, stop, step = 1;
        if (a.Count == 1) { stop = a.Int(0); }
        else { start = a.Int(0); stop = a.Int(1); step = a.Count > 2 ? a.Int(2) : 1; }
        if (step == 0) { throw new BlinkException("range() step cannot be 0."); }
        var list = new List<object?>();
        for (long i = start; step > 0 ? i < stop : i > stop; i += step)
        {
            list.Add(i);
            if (list.Count > 1_000_000) { throw new BlinkException("range() is too large (more than 1,000,000 items)."); }
        }

        return list;
    }

    private string Normalize(string name)
    {
        name = name.Replace('\\', '/').TrimStart('/');
        return Path.GetExtension(name).Length == 0 && Options.DefaultExtension.Length > 0 ? name + Options.DefaultExtension : name;
    }

    public void ClearCache() => _cache.Clear();

    /// <summary>Compiles a template from text (not cached).</summary>
    public Template Compile(string source, string name = "<string>") => Parser.Parse(new Source(name, source), this);

    public Template GetTemplate(string name) => TryGetTemplate(name) ?? throw NotFound(name);

    internal Template? TryGetTemplate(string name)
    {
        string key = Normalize(name);
        if (_cache.TryGetValue(key, out Cached? hit))
        {
            if (!Options.AutoReload || Loader.GetVersion(key) == hit.Version) { return hit.Template; }
        }

        TemplateSource? src = Loader.Load(key);
        if (src == null) { return null; }
        Template t = Parser.Parse(new Source(src.DisplayName, src.Text), this);
        _cache[key] = new Cached(t, src.Version);
        return t;
    }

    private BlinkException NotFound(string name)
    {
        string key = Normalize(name);
        string? near = Suggest.Closest(key, Loader.Names());
        string[] all = Loader.Names().Order().Take(12).ToArray();
        return new BlinkException($"Template '{key}' was not found in {Loader.Describe()}.",
            (near != null ? $"Did you mean '{near}'? " : "") + (all.Length > 0 ? $"Templates found: {string.Join(", ", all)}." : "No templates were found there at all: check the views directory path."));
    }

    // ---- rendering ----------------------------------------------------------------------------------------

    /// <summary>Renders a template by name. <paramref name="model"/> may be a dictionary or any object (its properties become variables).</summary>
    public string Render(string name, object? model = null, IDictionary<string, object?>? locals = null) =>
        Render(GetTemplate(name), model, locals);

    /// <summary>Renders template text directly, e.g. <c>RenderString("Hi {{ name }}", new { name = "Ada" })</c>.</summary>
    public string RenderString(string source, object? model = null, IDictionary<string, object?>? locals = null) =>
        Render(Compile(source), model, locals);

    internal string Render(Template t, object? model, IDictionary<string, object?>? locals)
    {
        var globals = new Scope(null, null, Globals);
        var local = new Scope(globals, null, locals);
        var c = new Ctx(this, new StringBuilder(2048), new Scope(local, model));
        t.Exec(c);
        return c.Out.ToString();
    }

    internal Dictionary<string, object?> LoadModule(Ctx c, string name)
    {
        string key = Normalize(name);
        if (c.Modules.TryGetValue(key, out Dictionary<string, object?>? m)) { return m; }
        Template t = GetTemplate(name);
        var scope = new Scope(new Scope(null, null, Globals));
        var sub = new Ctx(this, new StringBuilder(), scope) { Depth = c.Depth };
        sub.Enter($"import '{name}'");
        t.Exec(sub);
        var module = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (scope.Vars != null) { foreach (var kv in scope.Vars) { module[kv.Key] = kv.Value; } }
        c.Modules[key] = module;
        return module;
    }
}
