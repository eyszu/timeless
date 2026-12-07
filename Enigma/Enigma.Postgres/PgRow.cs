using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Enigma.Postgres;

/// <summary>
/// The current row while a mapper runs. Read what you need inside the mapper and return your own object;
/// the row's memory is reused for the next row, so never keep a <see cref="PgRow"/>.
/// </summary>
public sealed class PgRow
{
    private byte[] _buf = [];
    private int[] _off = new int[16];
    private int[] _len = new int[16];
    private string[] _names = [];

    public int FieldCount { get; private set; }

    internal void Init(string[] names)
    {
        _names = names;
        if (names.Length > _off.Length)
        {
            _off = new int[names.Length];
            _len = new int[names.Length];
        }
    }

    internal void Load(byte[] message)
    {
        int pos = 0;
        int n = PgBytes.Int16(message, ref pos);
        FieldCount = n;
        _buf = message;
        for (int i = 0; i < n; i++)
        {
            int len = PgBytes.Int32(message, ref pos);
            _len[i] = len;
            _off[i] = pos;
            if (len > 0)
            {
                pos += len;
            }
        }
    }

    public int Ordinal(string name)
    {
        for (int i = 0; i < _names.Length; i++)
        {
            if (string.Equals(_names[i], name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new KeyNotFoundException($"The result has no column '{name}'. Columns: {string.Join(", ", _names)}. (Use `select ... as name` to rename.)");
    }

    public bool IsNull(int i) => _len[i] < 0;

    public bool IsNull(string name) => IsNull(Ordinal(name));

    private ReadOnlySpan<byte> Raw(int i)
    {
        if (_len[i] < 0)
        {
            throw new InvalidOperationException($"Column '{_names[i]}' is NULL. Use the ...OrNull getter, or `coalesce(...)` in the query.");
        }

        return new ReadOnlySpan<byte>(_buf, _off[i], _len[i]);
    }

    // ---- by ordinal ---------------------------------------------------------------------------------------

    public string GetString(int i) => Encoding.UTF8.GetString(Raw(i));

    public string? GetStringOrNull(int i) => IsNull(i) ? null : GetString(i);

    public int GetInt(int i) => Utf8Parser.TryParse(Raw(i), out int v, out int used) && used == _len[i] ? v : throw Bad(i, "int");

    public long GetLong(int i) => Utf8Parser.TryParse(Raw(i), out long v, out int used) && used == _len[i] ? v : throw Bad(i, "bigint");

    public bool GetBool(int i)
    {
        ReadOnlySpan<byte> r = Raw(i);
        return r.Length == 1 && r[0] is (byte)'t' or (byte)'f' ? r[0] == (byte)'t' : throw Bad(i, "boolean");
    }

    public Guid GetGuid(int i) => Utf8Parser.TryParse(Raw(i), out Guid v, out _, 'D') ? v : throw Bad(i, "uuid");

    public decimal GetDecimal(int i) => decimal.Parse(GetString(i), CultureInfo.InvariantCulture);

    public double GetDouble(int i) => double.Parse(GetString(i), CultureInfo.InvariantCulture);

    /// <summary>Reads timestamptz (the session time zone is UTC) or timestamp (treated as UTC).</summary>
    public DateTimeOffset GetDateTimeOffset(int i) => ParseTimestamp(GetString(i), _names[i]);

    // ---- by name ------------------------------------------------------------------------------------------

    public string GetString(string name) => GetString(Ordinal(name));

    public string? GetStringOrNull(string name) => GetStringOrNull(Ordinal(name));

    public int GetInt(string name) => GetInt(Ordinal(name));

    public int? GetIntOrNull(string name) => OrNull(name, GetInt);

    public long GetLong(string name) => GetLong(Ordinal(name));

    public long? GetLongOrNull(string name) => OrNull(name, GetLong);

    public bool GetBool(string name) => GetBool(Ordinal(name));

    public Guid GetGuid(string name) => GetGuid(Ordinal(name));

    public Guid? GetGuidOrNull(string name) => OrNull(name, GetGuid);

    public decimal GetDecimal(string name) => GetDecimal(Ordinal(name));

    public double GetDouble(string name) => GetDouble(Ordinal(name));

    public DateTimeOffset GetDateTimeOffset(string name) => GetDateTimeOffset(Ordinal(name));

    public DateTimeOffset? GetDateTimeOffsetOrNull(string name) => OrNull(name, GetDateTimeOffset);

    private T? OrNull<T>(string name, Func<int, T> get) where T : struct
    {
        int i = Ordinal(name);
        return IsNull(i) ? null : get(i);
    }

    /// <summary>Reads column <paramref name="i"/> as <typeparamref name="T"/> (string, int, long, bool, Guid, decimal, double, DateTimeOffset, and their nullable forms).</summary>
    public T Get<T>(int i)
    {
        Type t = typeof(T);
        Type? inner = Nullable.GetUnderlyingType(t);
        if (IsNull(i))
        {
            if (inner != null || !t.IsValueType)
            {
                return default!;
            }

            throw new InvalidOperationException($"Column '{_names[i]}' is NULL but {t.Name} cannot be null. Ask for {t.Name}? instead.");
        }

        Type u = inner ?? t;
        object v = u == typeof(string) ? GetString(i)
            : u == typeof(int) ? GetInt(i)
            : u == typeof(long) ? GetLong(i)
            : u == typeof(bool) ? GetBool(i)
            : u == typeof(Guid) ? GetGuid(i)
            : u == typeof(decimal) ? GetDecimal(i)
            : u == typeof(double) ? GetDouble(i)
            : u == typeof(DateTimeOffset) ? GetDateTimeOffset(i)
            : throw new NotSupportedException($"Get<{t.Name}> is not supported. Read it as a string and convert it yourself.");
        return (T)v;
    }

    private Exception Bad(int i, string type) =>
        new InvalidCastException($"Column '{_names[i]}' holds '{GetString(i)}', which is not a valid {type}.");

    internal static DateTimeOffset ParseTimestamp(string s, string column)
    {
        if (s.EndsWith("infinity", StringComparison.Ordinal))
        {
            throw new InvalidCastException($"Column '{column}' is '{s}', which has no .NET equivalent.");
        }

        int tz = s.LastIndexOfAny(['+', '-']);
        if (tz <= 10)
        {
            return DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        }

        string offset = s[tz..];
        if (offset.Length == 3)
        {
            offset += ":00";
        }
        else if (offset.Length == 5)
        {
            offset = offset[..3] + ":" + offset[3..];
        }

        return DateTimeOffset.Parse(s[..tz] + offset, CultureInfo.InvariantCulture, DateTimeStyles.None);
    }
}
