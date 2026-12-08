using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Blink;

/// <summary>The built-in filters and tests.</summary>
internal static partial class Filters
{
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default };

    public static string Title(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool start = true;
        foreach (char ch in s)
        {
            sb.Append(start ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch));
            start = !char.IsLetterOrDigit(ch) && ch != '\'';
        }

        return sb.ToString();
    }

    private static string S(object? v) => Rt.ToStr(v);

    private static object? Attr(object? item, string path)
    {
        object? cur = item;
        foreach (string part in path.Split('.'))
        {
            if (cur == null || !Members.TryGet(cur, part, out cur)) { return null; }
        }

        return cur;
    }

    public static Dictionary<string, FilterFn> BuildFilters()
    {
        var f = new Dictionary<string, FilterFn>(StringComparer.Ordinal)
        {
            ["upper"] = (v, a) => S(v).ToUpperInvariant(),
            ["lower"] = (v, a) => S(v).ToLowerInvariant(),
            ["capitalize"] = (v, a) => { string s = S(v); return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant(); },
            ["title"] = (v, a) => Title(S(v)),
            ["trim"] = (v, a) => a.Count > 0 ? S(v).Trim(a.Str(0).ToCharArray()) : S(v).Trim(),
            ["safe"] = (v, a) => v is SafeString ? v : new SafeString(S(v)),
            ["escape"] = (v, a) => v is SafeString ? v : new SafeString(Rt.Escape(S(v))),
            ["striptags"] = (v, a) => Spaces().Replace(Tags().Replace(S(v), ""), " ").Trim(),
            ["nl2br"] = (v, a) => new SafeString(Rt.Escape(S(v)).Replace("\r\n", "\n").Replace("\n", "<br>\n")),
            ["urlencode"] = (v, a) => Uri.EscapeDataString(S(v)),
            ["length"] = (v, a) => Length(v),
            ["default"] = (v, a) => v is Undefined || v == null && !a.Has(1, "boolean") || (a.Bool(1, "boolean") && !Rt.Truthy(v)) ? a.Get(0, "default_value", "") : v,
            ["first"] = (v, a) => First(v),
            ["last"] = (v, a) => { IList l = Rt.AsList(v); return l.Count > 0 ? l[l.Count - 1] : null; },
            ["reverse"] = (v, a) => v is string s ? new string(s.Reverse().ToArray()) : Rt.AsList(v).Cast<object?>().Reverse().ToList(),
            ["join"] = (v, a) => string.Join(a.Str(0, "d"), Rt.AsList(v).Cast<object?>().Select(x => S(a.Has(1, "attribute") ? Attr(x, a.Str(1, "attribute")) : x))),
            ["list"] = (v, a) => Rt.AsList(v).Cast<object?>().ToList(),
            ["sort"] = (v, a) => Sort(v, a),
            ["unique"] = (v, a) => Rt.AsList(v).Cast<object?>().DistinctBy(x => S(x)).ToList(),
            ["batch"] = (v, a) => Batch(v, (int)Math.Max(1, a.Int(0, "linecount", 1))),
            ["sum"] = (v, a) => Sum(v, a),
            ["min"] = (v, a) => Extreme(v, a, -1),
            ["max"] = (v, a) => Extreme(v, a, 1),
            ["map"] = (v, a) => Rt.AsList(v).Cast<object?>().Select(x => Attr(x, a.Str(0, "attribute"))).ToList(),
            ["selectattr"] = (v, a) => Rt.AsList(v).Cast<object?>().Where(x => Rt.Truthy(Attr(x, a.Str(0, "attribute")))).ToList(),
            ["rejectattr"] = (v, a) => Rt.AsList(v).Cast<object?>().Where(x => !Rt.Truthy(Attr(x, a.Str(0, "attribute")))).ToList(),
            ["items"] = (v, a) => v is IDictionary d ? d.Keys.Cast<object?>().Select(k => (object?)new object?[] { k, d[k!] }).ToList() : new List<object?>(),
            ["keys"] = (v, a) => v is IDictionary d ? d.Keys.Cast<object?>().ToList() : new List<object?>(),
            ["values"] = (v, a) => v is IDictionary d ? d.Values.Cast<object?>().ToList() : new List<object?>(),
            ["replace"] = (v, a) => a.Has(2, "count") ? ReplaceN(S(v), a.Str(0), a.Str(1), (int)a.Int(2, "count")) : S(v).Replace(a.Str(0), a.Str(1)),
            ["truncate"] = (v, a) => Truncate(S(v), (int)a.Int(0, "length", 255), a.Str(2, "end", "..."), a.Bool(1, "killwords")),
            ["wordcount"] = (v, a) => (long)S(v).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length,
            ["indent"] = (v, a) => string.Join("\n", S(v).Split('\n').Select((l, i) => i == 0 || l.Length == 0 ? l : new string(' ', (int)a.Int(0, "width", 4)) + l)),
            ["int"] = (v, a) => ToInt(v, a.Get(0, "default", 0L)),
            ["float"] = (v, a) => ToFloat(v, a.Get(0, "default", 0.0)),
            ["string"] = (v, a) => S(v),
            ["abs"] = (v, a) => Rt.TryNumber(v, out object n) ? n is long l ? Math.Abs(l) : Math.Abs((double)n) : v,
            ["round"] = (v, a) => Round(v, a),
            ["tojson"] = (v, a) => new SafeString(JsonSerializer.Serialize(v is Undefined ? null : v, JsonOpts)),
            ["date"] = (v, a) => FormatDate(v, a.Str(0, "format", "yyyy-MM-dd")),
            ["pluralize"] = (v, a) => Rt.TryNumber(v, out object n) && Rt.ToDouble(n) == 1 ? a.Str(0, "singular", "") : a.Str(1, "plural", "s"),
            ["filesizeformat"] = (v, a) => FileSize(v),
            ["format"] = (v, a) => Format(S(v), a.Positional),
        };
        f["e"] = f["escape"];
        f["d"] = f["default"];
        f["count"] = f["length"];
        return f;
    }

    public static Dictionary<string, Func<object?, Args, bool>> BuildTests() => new(StringComparer.Ordinal)
    {
        ["defined"] = (v, a) => v is not Undefined,
        ["undefined"] = (v, a) => v is Undefined,
        ["none"] = (v, a) => v == null,
        ["string"] = (v, a) => v is string or SafeString,
        ["number"] = (v, a) => Rt.IsNumber(v),
        ["integer"] = (v, a) => Rt.TryNumber(v, out object n) && n is long,
        ["float"] = (v, a) => Rt.TryNumber(v, out object n) && n is double,
        ["boolean"] = (v, a) => v is bool,
        ["true"] = (v, a) => v is true,
        ["false"] = (v, a) => v is false,
        ["mapping"] = (v, a) => v is IDictionary,
        ["iterable"] = (v, a) => v is IEnumerable and not string,
        ["sequence"] = (v, a) => v is IList or string,
        ["even"] = (v, a) => Rt.TryNumber(v, out object n) && n is long l && l % 2 == 0,
        ["odd"] = (v, a) => Rt.TryNumber(v, out object n) && n is long l && l % 2 != 0,
        ["divisibleby"] = (v, a) => Rt.TryNumber(v, out object n) && n is long l && a.Int(0) != 0 && l % a.Int(0) == 0,
        ["lower"] = (v, a) => v is string s && s == s.ToLowerInvariant(),
        ["upper"] = (v, a) => v is string s && s == s.ToUpperInvariant(),
        ["empty"] = (v, a) => !Rt.Truthy(v),
    };

    private static object Length(object? v) => v switch
    {
        null or Undefined => 0L,
        string s => (long)s.Length,
        SafeString s => (long)s.Value.Length,
        ICollection c => (long)c.Count,
        IEnumerable e => (long)e.Cast<object?>().Count(),
        _ => throw new BlinkException($"'length' needs a string or list, not {Rt.TypeName(v)}."),
    };

    private static object? First(object? v)
    {
        if (v is string s) { return s.Length > 0 ? s[0].ToString() : null; }
        IList l = Rt.AsList(v);
        return l.Count > 0 ? l[0] : null;
    }

    private static object Sort(object? v, Args a)
    {
        string? attr = a.Has(1, "attribute") ? a.Str(1, "attribute") : null;
        List<object?> items = Rt.AsList(v).Cast<object?>().ToList();
        Comparison<object?> cmp = (x, y) => Rt.Compare(attr == null ? x : Attr(x, attr), attr == null ? y : Attr(y, attr));
        // stable sort
        List<object?> sorted = items.Select((x, i) => (x, i)).OrderBy(p => p, Comparer<(object? x, int i)>.Create((p, q) => { int c = cmp(p.x, q.x); return c != 0 ? c : p.i.CompareTo(q.i); })).Select(p => p.x).ToList();
        if (a.Bool(0, "reverse")) { sorted.Reverse(); }
        return sorted;
    }

    private static object Batch(object? v, int n)
    {
        var rows = new List<object?>();
        List<object?>? cur = null;
        foreach (object? x in Rt.AsList(v))
        {
            if (cur == null || cur.Count == n) { cur = []; rows.Add(cur); }
            cur.Add(x);
        }

        return rows;
    }

    private static object? Sum(object? v, Args a)
    {
        string? attr = a.Has(0, "attribute") ? a.Str(0, "attribute") : null;
        long li = 0;
        double d = 0;
        bool isDouble = false;
        foreach (object? x in Rt.AsList(v))
        {
            object? y = attr == null ? x : Attr(x, attr);
            if (!Rt.TryNumber(y, out object n)) { throw new BlinkException($"'sum' needs numbers but found {Rt.TypeName(y)}."); }
            if (n is long l) { li += l; d += l; } else { isDouble = true; d += (double)n; }
        }

        return isDouble ? d : li;
    }

    private static object? Extreme(object? v, Args a, int dir)
    {
        string? attr = a.Has(0, "attribute") ? a.Str(0, "attribute") : null;
        object? best = null;
        bool any = false;
        foreach (object? x in Rt.AsList(v))
        {
            object? k = attr == null ? x : Attr(x, attr);
            if (!any || Rt.Compare(k, attr == null ? best : Attr(best, attr)) * dir > 0) { best = x; any = true; }
        }

        return best;
    }

    private static string ReplaceN(string s, string old, string rep, int count)
    {
        if (old.Length == 0 || count <= 0) { return s; }
        var sb = new StringBuilder();
        int i = 0;
        while (count-- > 0)
        {
            int idx = s.IndexOf(old, i, StringComparison.Ordinal);
            if (idx < 0) { break; }
            sb.Append(s, i, idx - i).Append(rep);
            i = idx + old.Length;
        }

        return sb.Append(s, i, s.Length - i).ToString();
    }

    private static string Truncate(string s, int length, string end, bool killWords)
    {
        if (s.Length <= length) { return s; }
        int cut = Math.Max(0, length - end.Length);
        string head = s[..cut];
        if (!killWords)
        {
            int sp = head.LastIndexOf(' ');
            if (sp > 0) { head = head[..sp]; }
        }

        return head.TrimEnd() + end;
    }

    private static object? ToInt(object? v, object? fallback)
    {
        if (Rt.TryNumber(v, out object n)) { return n is long ? n : (long)Math.Truncate((double)n); }
        if (v is string or SafeString)
        {
            string s = S(v).Trim();
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) { return l; }
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) { return (long)Math.Truncate(d); }
        }

        return fallback;
    }

    private static object? ToFloat(object? v, object? fallback)
    {
        if (Rt.TryNumber(v, out object n)) { return Rt.ToDouble(n); }
        if ((v is string or SafeString) && double.TryParse(S(v).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) { return d; }
        return fallback;
    }

    private static object? Round(object? v, Args a)
    {
        if (!Rt.TryNumber(v, out object n)) { return v; }
        int digits = (int)a.Int(0, "precision", 0);
        string method = a.Str(1, "method", "common");
        double x = Rt.ToDouble(n);
        double r = method switch
        {
            "ceil" => Math.Ceiling(x * Math.Pow(10, digits)) / Math.Pow(10, digits),
            "floor" => Math.Floor(x * Math.Pow(10, digits)) / Math.Pow(10, digits),
            _ => Math.Round(x, Math.Clamp(digits, 0, 15), MidpointRounding.AwayFromZero),
        };
        return r;
    }

    private static string FormatDate(object? v, string format)
    {
        switch (v)
        {
            case DateTime dt: return dt.ToString(format, CultureInfo.InvariantCulture);
            case DateTimeOffset dto: return dto.ToString(format, CultureInfo.InvariantCulture);
            case DateOnly d: return d.ToString(format, CultureInfo.InvariantCulture);
            case string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset p): return p.ToString(format, CultureInfo.InvariantCulture);
            case long unix: return DateTimeOffset.FromUnixTimeSeconds(unix).ToString(format, CultureInfo.InvariantCulture);
            case null or Undefined: return "";
            default: throw new BlinkException($"'date' needs a date, but got {Rt.TypeName(v)}.", "Pass a DateTime/DateTimeOffset, an ISO date string or a Unix timestamp.");
        }
    }

    private static string FileSize(object? v)
    {
        if (!Rt.TryNumber(v, out object n)) { return S(v); }
        double b = Rt.ToDouble(n);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int u = 0;
        while (b >= 1024 && u < units.Length - 1) { b /= 1024; u++; }
        return u == 0 ? $"{(long)b} B" : $"{b.ToString("0.#", CultureInfo.InvariantCulture)} {units[u]}";
    }

    private static string Format(string fmt, object?[] args)
    {
        if (fmt.Contains('{')) { return string.Format(CultureInfo.InvariantCulture, fmt, args.Select(S).Cast<object>().ToArray()); }
        int i = 0;
        return Regex.Replace(fmt, "%[sd]", _ => i < args.Length ? S(args[i++]) : "");
    }
}
