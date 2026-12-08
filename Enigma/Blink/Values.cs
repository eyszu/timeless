using System.Collections;
using System.Globalization;
using System.Text;

namespace Blink;

/// <summary>A filter: takes the value on the left of the pipe plus its arguments, returns the new value.</summary>
public delegate object? FilterFn(object? value, Args args);

/// <summary>A function callable from a template: <c>{{ greet("Ada") }}</c>.</summary>
public delegate object? Callable(Args args);

/// <summary>Text that is already HTML and must not be escaped again. Create with <see cref="BlinkEngine.Safe"/> or the <c>|safe</c> filter.</summary>
public sealed class SafeString(string value)
{
    public string Value { get; } = value;

    public override string ToString() => Value;
}

/// <summary>What a missing variable evaluates to. It prints as nothing, is false, and in strict mode printing it is an error.</summary>
public sealed class Undefined(string name, Func<string?>? hint = null)
{
    public string Name { get; } = name;

    public string? Hint => hint?.Invoke();

    public override string ToString() => "";
}

/// <summary>Arguments of a filter, test or function call: positional values plus named ones.</summary>
public sealed class Args
{
    public static readonly Args Empty = new([], null);

    public Args(object?[] positional, IReadOnlyDictionary<string, object?>? named)
    {
        Positional = positional;
        Named = named;
    }

    public object?[] Positional { get; }

    public IReadOnlyDictionary<string, object?>? Named { get; }

    public int Count => Positional.Length;

    public object? this[int index] => index < Positional.Length ? Positional[index] : null;

    /// <summary>The argument at <paramref name="index"/> or named <paramref name="name"/>; <paramref name="fallback"/> if neither was given.</summary>
    public object? Get(int index, string? name = null, object? fallback = null)
    {
        if (index >= 0 && index < Positional.Length) { return Positional[index]; }
        if (name != null && Named != null && Named.TryGetValue(name, out object? v)) { return v; }
        return fallback;
    }

    public bool Has(int index, string? name = null) =>
        (index >= 0 && index < Positional.Length) || (name != null && Named != null && Named.ContainsKey(name));

    public string Str(int index, string? name = null, string fallback = "") =>
        Get(index, name, null) is { } v and not Undefined ? Rt.ToStr(v) : fallback;

    public long Int(int index, string? name = null, long fallback = 0) =>
        Get(index, name, null) is { } v and not Undefined && Rt.TryNumber(v, out object n) ? Convert.ToInt64(n, CultureInfo.InvariantCulture) : fallback;

    public bool Bool(int index, string? name = null, bool fallback = false) =>
        Has(index, name) ? Rt.Truthy(Get(index, name)) : fallback;
}

/// <summary>Runtime helpers: conversion to text, truthiness, comparison, arithmetic, iteration.</summary>
public static class Rt
{
    public static bool Truthy(object? v) => v switch
    {
        null => false,
        Undefined => false,
        bool b => b,
        string s => s.Length > 0,
        SafeString s => s.Value.Length > 0,
        long l => l != 0,
        int i => i != 0,
        double d => d != 0,
        ICollection c => c.Count > 0,
        IEnumerable e => e.GetEnumerator().MoveNext(),
        _ => true,
    };

    public static string ToStr(object? v)
    {
        switch (v)
        {
            case null: return "";
            case string s: return s;
            case SafeString ss: return ss.Value;
            case Undefined: return "";
            case bool b: return b ? "true" : "false";
            case int i: return i.ToString(CultureInfo.InvariantCulture);
            case long l: return l.ToString(CultureInfo.InvariantCulture);
            case double d: return d.ToString("R", CultureInfo.InvariantCulture);
            case float f: return f.ToString("R", CultureInfo.InvariantCulture);
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
            case DateTime dt: return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            case DateTimeOffset dto: return dto.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            case Enum e: return e.ToString();
            case IDictionary d:
            {
                var sb = new StringBuilder("{");
                bool first = true;
                foreach (DictionaryEntry kv in d)
                {
                    if (!first) { sb.Append(", "); }
                    first = false;
                    sb.Append(ToStr(kv.Key)).Append(": ").Append(ToStr(kv.Value));
                }

                return sb.Append('}').ToString();
            }

            case IEnumerable seq:
            {
                var sb = new StringBuilder("[");
                bool first = true;
                foreach (object? item in seq)
                {
                    if (!first) { sb.Append(", "); }
                    first = false;
                    sb.Append(ToStr(item));
                }

                return sb.Append(']').ToString();
            }

            case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
            default: return v.ToString() ?? "";
        }
    }

    public static string Escape(string s)
    {
        int i = 0;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '&' or '<' or '>' or '"' or '\'') { break; }
        }

        if (i == s.Length) { return s; }
        var sb = new StringBuilder(s.Length + 16);
        AppendEscaped(sb, s);
        return sb.ToString();
    }

    public static void AppendEscaped(StringBuilder sb, string s)
    {
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            string? rep = s[i] switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&#39;", _ => null };
            if (rep == null) { continue; }
            sb.Append(s, start, i - start).Append(rep);
            start = i + 1;
        }

        sb.Append(s, start, s.Length - start);
    }

    /// <summary>Converts any numeric type to long or double. Returns false for non-numbers.</summary>
    public static bool TryNumber(object? v, out object number)
    {
        switch (v)
        {
            case long l: number = l; return true;
            case int i: number = (long)i; return true;
            case double d: number = d; return true;
            case short s: number = (long)s; return true;
            case byte b: number = (long)b; return true;
            case uint u: number = (long)u; return true;
            case ulong ul when ul <= long.MaxValue: number = (long)ul; return true;
            case float f: number = (double)f; return true;
            case decimal m: number = (double)m; return true;
            case sbyte sb: number = (long)sb; return true;
            case ushort us: number = (long)us; return true;
            default: number = 0L; return false;
        }
    }

    public static bool IsNumber(object? v) => TryNumber(v, out _);

    public static double ToDouble(object n) => n is long l ? l : (double)n;

    public static new bool Equals(object? a, object? b)
    {
        if (a is Undefined) { a = null; }
        if (b is Undefined) { b = null; }
        if (a == null || b == null) { return a == null && b == null; }
        if (TryNumber(a, out object x) && TryNumber(b, out object y))
        {
            return x is long lx && y is long ly ? lx == ly : ToDouble(x) == ToDouble(y);
        }

        if (a is SafeString sa) { a = sa.Value; }
        if (b is SafeString sb) { b = sb.Value; }
        if (a is string s1 && b is string s2) { return string.Equals(s1, s2, StringComparison.Ordinal); }
        if (a is string || b is string)
        {
            // Guid vs string, enum vs string...: compare their text form
            if (a is Guid or Enum || b is Guid or Enum) { return string.Equals(ToStr(a), ToStr(b), StringComparison.OrdinalIgnoreCase); }
        }

        return a.Equals(b);
    }

    public static int Compare(object? a, object? b)
    {
        if (a is SafeString sa) { a = sa.Value; }
        if (b is SafeString sb) { b = sb.Value; }
        if (TryNumber(a, out object x) && TryNumber(b, out object y))
        {
            return x is long lx && y is long ly ? lx.CompareTo(ly) : ToDouble(x).CompareTo(ToDouble(y));
        }

        if (a is string s1 && b is string s2) { return string.CompareOrdinal(s1, s2); }
        if (a is DateTime d1 && b is DateTime d2) { return d1.CompareTo(d2); }
        if (a is DateTimeOffset o1 && b is DateTimeOffset o2) { return o1.CompareTo(o2); }
        if (a is IComparable c && b != null && a.GetType() == b.GetType()) { return c.CompareTo(b); }
        throw new BlinkException($"Cannot compare {TypeName(a)} with {TypeName(b)}.");
    }

    public static string TypeName(object? v) => v switch
    {
        null => "none",
        Undefined u => $"undefined ('{u.Name}')",
        string => "a string",
        SafeString => "a string",
        bool => "a boolean",
        long or int or double or decimal or float => "a number",
        IDictionary => "a dictionary",
        IEnumerable => "a list",
        _ => v.GetType().Name,
    };

    /// <summary>Turns anything list-like into an IList (strings become a list of characters).</summary>
    public static IList AsList(object? v)
    {
        switch (v)
        {
            case null or Undefined: return Array.Empty<object>();
            case IList l: return l;
            case string s: return s.Select(c => (object?)c.ToString()).ToList();
            case SafeString ss: return ss.Value.Select(c => (object?)c.ToString()).ToList();
            case IDictionary d:
            {
                var keys = new List<object?>(d.Count);
                foreach (object? k in d.Keys) { keys.Add(k); }
                return keys;
            }

            case IEnumerable e:
            {
                var list = new List<object?>();
                foreach (object? item in e) { list.Add(item); }
                return list;
            }

            default: throw new BlinkException($"Cannot loop over {TypeName(v)}.");
        }
    }
}
