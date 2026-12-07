using System.Buffers.Binary;
using System.Text;

namespace Enigma.Postgres;

/// <summary>Builds frontend messages into one reusable buffer so a whole query goes out in a single write.</summary>
internal sealed class PgWriter
{
    private byte[] _b = new byte[2048];
    private int _n;
    private int _lenAt;
    private int _start;

    public ReadOnlyMemory<byte> Memory => new(_b, 0, _n);

    public void Reset() => _n = 0;

    private void Ensure(int extra)
    {
        if (_n + extra > _b.Length)
        {
            Array.Resize(ref _b, Math.Max(_b.Length * 2, _n + extra));
        }
    }

    public void Begin(char type)
    {
        Ensure(5);
        _start = _n;
        _b[_n++] = (byte)type;
        _lenAt = _n;
        _n += 4;
    }

    /// <summary>StartupMessage and SSLRequest have no type byte.</summary>
    public void BeginUntyped()
    {
        Ensure(4);
        _start = _n;
        _lenAt = _n;
        _n += 4;
    }

    public void End() => BinaryPrimitives.WriteInt32BigEndian(_b.AsSpan(_lenAt), _n - _lenAt);

    public void Byte(byte v)
    {
        Ensure(1);
        _b[_n++] = v;
    }

    public void Int16(int v)
    {
        Ensure(2);
        BinaryPrimitives.WriteInt16BigEndian(_b.AsSpan(_n), (short)v);
        _n += 2;
    }

    public void Int32(int v)
    {
        Ensure(4);
        BinaryPrimitives.WriteInt32BigEndian(_b.AsSpan(_n), v);
        _n += 4;
    }

    public void CString(string s)
    {
        int count = Encoding.UTF8.GetByteCount(s);
        Ensure(count + 1);
        Encoding.UTF8.GetBytes(s, _b.AsSpan(_n));
        _n += count;
        _b[_n++] = 0;
    }

    public void Bytes(ReadOnlySpan<byte> v)
    {
        Ensure(v.Length);
        v.CopyTo(_b.AsSpan(_n));
        _n += v.Length;
    }

    /// <summary>A length-prefixed UTF-8 value, as used for bind parameters.</summary>
    public void Param(string text)
    {
        int count = Encoding.UTF8.GetByteCount(text);
        Ensure(count + 4);
        BinaryPrimitives.WriteInt32BigEndian(_b.AsSpan(_n), count);
        _n += 4;
        Encoding.UTF8.GetBytes(text, _b.AsSpan(_n));
        _n += count;
    }
}

internal static class PgBytes
{
    public static int Int32(ReadOnlySpan<byte> b, ref int pos)
    {
        int v = BinaryPrimitives.ReadInt32BigEndian(b[pos..]);
        pos += 4;
        return v;
    }

    public static int Int16(ReadOnlySpan<byte> b, ref int pos)
    {
        int v = BinaryPrimitives.ReadInt16BigEndian(b[pos..]);
        pos += 2;
        return v;
    }

    public static string CString(ReadOnlySpan<byte> b, ref int pos)
    {
        int end = b[pos..].IndexOf((byte)0);
        if (end < 0)
        {
            throw new PgProtocolException("malformed message: unterminated string");
        }

        string s = Encoding.UTF8.GetString(b.Slice(pos, end));
        pos += end + 1;
        return s;
    }
}
