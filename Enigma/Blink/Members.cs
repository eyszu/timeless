using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;

namespace Blink;

/// <summary>
/// Looks up <c>user.name</c>: dictionary keys, JSON objects and public properties/fields (any letter case).
/// Only data is reachable: templates cannot call arbitrary methods.
/// </summary>
internal static class Members
{
    private sealed class TypeMap
    {
        public readonly Dictionary<string, Func<object, object?>> Getters = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly ConcurrentDictionary<Type, TypeMap> Cache = new();

    public static bool TryGet(object? obj, string name, out object? value)
    {
        switch (obj)
        {
            case null:
                value = null;
                return false;
            case IDictionary d:
                if (d.Contains(name)) { value = d[name]; return true; }
                break;
            case IReadOnlyDictionary<string, object?> ro:
                if (ro.TryGetValue(name, out value)) { return true; }
                break;
            case JsonElement je:
                return TryJson(je, name, out value);
        }

        TypeMap map = Cache.GetOrAdd(obj.GetType(), Build);
        if (map.Getters.TryGetValue(name, out Func<object, object?>? getter))
        {
            value = getter(obj);
            return true;
        }

        if (obj is ICollection c && name.Equals("length", StringComparison.OrdinalIgnoreCase)) { value = c.Count; return true; }
        value = null;
        return false;
    }

    public static IEnumerable<string> Names(object? obj)
    {
        switch (obj)
        {
            case null: return [];
            case IDictionary d: return d.Keys.Cast<object?>().Select(k => k?.ToString() ?? "");
            case JsonElement { ValueKind: JsonValueKind.Object } je: return je.EnumerateObject().Select(p => p.Name);
            default: return Cache.GetOrAdd(obj.GetType(), Build).Getters.Keys;
        }
    }

    private static bool TryJson(JsonElement e, string name, out object? value)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement p)) { value = FromJson(p); return true; }
        value = null;
        return false;
    }

    public static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out long l) ? l : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => e.EnumerateArray().Select(FromJson).ToList(),
        _ => e,
    };

    private static TypeMap Build(Type type)
    {
        var map = new TypeMap();
        foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead || IsBlocked(p.PropertyType)) { continue; }
            map.Getters.TryAdd(p.Name, Compile(type, p));
        }

        foreach (FieldInfo f in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!IsBlocked(f.FieldType)) { map.Getters.TryAdd(f.Name, Compile(type, f)); }
        }

        return map;
    }

    // Keep reflection objects and delegates out of reach of templates.
    private static bool IsBlocked(Type t) =>
        t == typeof(Type) || typeof(MemberInfo).IsAssignableFrom(t) || typeof(Assembly).IsAssignableFrom(t) || typeof(Delegate).IsAssignableFrom(t);

    private static Func<object, object?> Compile(Type type, MemberInfo member)
    {
        try
        {
            ParameterExpression arg = Expression.Parameter(typeof(object));
            Expression body = Expression.Convert(Expression.MakeMemberAccess(Expression.Convert(arg, type), member), typeof(object));
            return Expression.Lambda<Func<object, object?>>(body, arg).Compile();
        }
        catch
        {
            return member is PropertyInfo p ? o => p.GetValue(o) : o => ((FieldInfo)member).GetValue(o);
        }
    }
}
