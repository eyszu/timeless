using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Enigma.Postgres;

/// <summary>Converts .NET values to PostgreSQL text-format parameters.</summary>
internal static class PgParams
{
    public static string? ToText(object? value) => value switch
    {
        null or DBNull => null,
        string s => s,
        bool b => b ? "true" : "false",
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        short sh => sh.ToString(CultureInfo.InvariantCulture),
        byte by => by.ToString(CultureInfo.InvariantCulture),
        uint ui => ui.ToString(CultureInfo.InvariantCulture),
        ulong ul => ul.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        Guid g => g.ToString("D"),
        DateTimeOffset o => o.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture),
        DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc))
            .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture),
        char c => c.ToString(),
        byte[] bytes => "\\x" + Convert.ToHexString(bytes).ToLowerInvariant(),
        JsonElement je => je.GetRawText(),
        JsonDocument jd => jd.RootElement.GetRawText(),
        Array a => ArrayLiteral(a),
        _ => throw new NotSupportedException(
            $"Parameter type {value.GetType().Name} is not supported. Pass a string, number, bool, Guid, DateTimeOffset, byte[], JsonElement or an array of those."),
    };

    private static string ArrayLiteral(Array array)
    {
        var sb = new StringBuilder("{");
        bool first = true;
        foreach (object? item in (IEnumerable)array)
        {
            if (!first)
            {
                sb.Append(',');
            }

            first = false;
            string? text = ToText(item);
            if (text == null)
            {
                sb.Append("NULL");
                continue;
            }

            sb.Append('"');
            foreach (char ch in text)
            {
                if (ch is '"' or '\\')
                {
                    sb.Append('\\');
                }

                sb.Append(ch);
            }

            sb.Append('"');
        }

        return sb.Append('}').ToString();
    }
}
