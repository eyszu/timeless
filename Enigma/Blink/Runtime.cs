using System.Collections;
using System.Text;

namespace Blink;

internal sealed class Scope
{
    public IDictionary<string, object?>? Vars;
    public object? Model;
    public Scope? Parent;

    public Scope(Scope? parent, object? model = null, IDictionary<string, object?>? vars = null)
    {
        Parent = parent;
        Model = model;
        Vars = vars;
    }

    public bool TryGet(string name, out object? value)
    {
        for (Scope? s = this; s != null; s = s.Parent)
        {
            if (s.Vars != null && s.Vars.TryGetValue(name, out value)) { return true; }
            if (s.Model != null && Members.TryGet(s.Model, name, out value)) { return true; }
        }

        value = null;
        return false;
    }

    public void Set(string name, object? value) => (Vars ??= new Dictionary<string, object?>(StringComparer.Ordinal))[name] = value;

    public List<string> Names()
    {
        var names = new List<string>();
        for (Scope? s = this; s != null; s = s.Parent)
        {
            if (s.Vars != null) { names.AddRange(s.Vars.Keys); }
            if (s.Model != null) { names.AddRange(Members.Names(s.Model)); }
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

internal sealed class Ctx(BlinkEngine engine, StringBuilder output, Scope scope)
{
    public readonly BlinkEngine Engine = engine;
    public StringBuilder Out = output;
    public Scope Scope = scope;
    public int Depth;
    public int Lenient;
    public Dictionary<string, List<BlockNode>>? Blocks;
    public string? BlockName;
    public int BlockLevel;
    public readonly Dictionary<string, Dictionary<string, object?>> Modules = new();

    public bool Strict => Engine.Options.StrictUndefined;

    public void Emit(object? v)
    {
        if (v is SafeString s) { Out.Append(s.Value); return; }
        string str = Rt.ToStr(v);
        if (Engine.Options.AutoEscape) { Rt.AppendEscaped(Out, str); } else { Out.Append(str); }
    }

    public void Enter(string what)
    {
        if (++Depth > 100) { throw new BlinkException($"Templates are nested too deeply while rendering {what} (more than 100 levels).", "This usually means a template includes, extends or calls itself in a loop."); }
    }
}

/// <summary>The <c>loop</c> variable inside <c>{% for %}</c>.</summary>
public sealed class LoopInfo
{
    public int Index0 { get; internal set; }

    public int Index => Index0 + 1;

    public int Length { get; internal set; }

    public int Revindex => Length - Index0;

    public int Revindex0 => Length - Index0 - 1;

    public bool First => Index0 == 0;

    public bool Last => Index0 == Length - 1;
}

/// <summary>A mutable bag for counting in loops: <c>{% set ns = namespace(n=0) %}{% set ns.n = ns.n + 1 %}</c>.</summary>
public sealed class Namespace : Dictionary<string, object?>
{
}

/// <summary>A callable template macro.</summary>
internal sealed class Macro(MacroNode def, Scope closure)
{
    public string Name => def.Name;

    public object? Call(Ctx c, Args a, Expr site)
    {
        string[] ps = def.Params;
        if (a.Count > ps.Length)
        {
            throw site.Fail($"Macro '{Name}' takes {ps.Length} argument(s) but {a.Count} were given.", ps.Length == 0 ? null : $"Its parameters are: {string.Join(", ", ps)}.");
        }

        if (a.Named != null)
        {
            foreach (string key in a.Named.Keys)
            {
                if (Array.IndexOf(ps, key) < 0)
                {
                    throw site.Fail($"Macro '{Name}' has no parameter named '{key}'.", $"Its parameters are: {string.Join(", ", ps)}.");
                }
            }
        }

        var scope = new Scope(closure);
        Scope savedScope = c.Scope;
        StringBuilder savedOut = c.Out;
        c.Enter($"macro '{Name}'");
        c.Scope = scope;
        c.Out = new StringBuilder();
        try
        {
            for (int i = 0; i < ps.Length; i++)
            {
                if (a.Has(i, ps[i])) { scope.Set(ps[i], a.Get(i, ps[i])); }
                else if (def.Defaults[i] is { } d) { scope.Set(ps[i], d.Eval(c)); }
                else { scope.Set(ps[i], new Undefined(ps[i], () => $"The macro '{Name}' was called without its '{ps[i]}' argument.")); }
            }

            Node.RenderAll(def.Body, c);
            return new SafeString(c.Out.ToString());
        }
        finally
        {
            c.Scope = savedScope;
            c.Out = savedOut;
            c.Depth--;
        }
    }
}

internal static class Methods
{
    private static readonly string[] StringMethods = ["upper", "lower", "strip", "lstrip", "rstrip", "title", "capitalize", "startswith", "endswith", "split", "replace"];

    public static bool IsCallable(object? v) => v is Macro or Callable;

    public static object? Invoke(Ctx c, object? f, Args args, Expr site)
    {
        switch (f)
        {
            case Macro m: return m.Call(c, args, site);
            case Callable fn: return fn(args);
            default: throw site.Fail($"'{site.Describe()}' is not a function (it is {Rt.TypeName(f)}).");
        }
    }

    public static object? Call(Expr site, object? target, string name, Args a)
    {
        switch (target)
        {
            case string or SafeString:
            {
                string s = Rt.ToStr(target);
                switch (name)
                {
                    case "upper": return s.ToUpperInvariant();
                    case "lower": return s.ToLowerInvariant();
                    case "strip": return a.Count > 0 ? s.Trim(a.Str(0).ToCharArray()) : s.Trim();
                    case "lstrip": return s.TrimStart();
                    case "rstrip": return s.TrimEnd();
                    case "title": return Filters.Title(s);
                    case "capitalize": return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
                    case "startswith": return s.StartsWith(a.Str(0), StringComparison.Ordinal);
                    case "endswith": return s.EndsWith(a.Str(0), StringComparison.Ordinal);
                    case "split": return (a.Count > 0 ? s.Split(a.Str(0)) : s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Select(x => (object?)x).ToList();
                    case "replace": return s.Replace(a.Str(0), a.Str(1));
                }

                break;
            }

            case IDictionary d:
                switch (name)
                {
                    case "get": return d.Contains(a[0]!) ? d[a[0]!] : a[1];
                    case "items": return d.Keys.Cast<object?>().Select(k => (object?)new object?[] { k, d[k!] }).ToList();
                    case "keys": return d.Keys.Cast<object?>().ToList();
                    case "values": return d.Values.Cast<object?>().ToList();
                }

                break;
            case LoopInfo loop when name == "cycle":
                return a.Count == 0 ? null : a[loop.Index0 % a.Count];
        }

        string? hint = target is string or SafeString ? $"Available string methods: {string.Join(", ", StringMethods)}. Filters such as |upper or |trim also work."
            : Rt.IsNumber(target) ? "Use a filter instead, e.g. {{ value|round(2) }}." : "Methods are limited for safety. Use a filter ({{ x|name }}) or pass a function in as a global.";
        throw site.Fail($"{Rt.TypeName(target)} has no method '{name}'.", hint);
    }
}
