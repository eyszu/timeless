using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Enigma.Postgres;

/// <summary>One physical connection. Not thread-safe; the pool hands it to one caller at a time.</summary>
internal sealed class PgConnection : IDisposable
{
    private readonly PgOptions _o;
    private readonly PgWriter _w = new();
    private readonly PgRow _row = new();
    private Socket? _socket;
    private Stream _stream = Stream.Null;
    private byte[] _rb = new byte[16 * 1024];
    private int _rpos, _rlen;
    private byte[] _msg = new byte[4096];
    private int _msgLen;
    private char _type;

    private PgConnection(PgOptions options) => _o = options;

    public bool IsBroken { get; private set; }

    /// <summary>I = idle, T = in a transaction, E = in a failed transaction.</summary>
    public char TxStatus { get; private set; } = 'I';

    public long LastUsedTicks { get; set; } = Environment.TickCount64;

    public static async Task<PgConnection> OpenAsync(PgOptions o, CancellationToken ct)
    {
        var c = new PgConnection(o);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(o.ConnectTimeout);
        try
        {
            await c.ConnectAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            c.Dispose();
            throw new TimeoutException($"Could not connect to PostgreSQL at {o.Host}:{o.Port} within {o.ConnectTimeout.TotalSeconds:0}s.");
        }
        catch
        {
            c.Dispose();
            throw;
        }

        return c;
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        _socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await _socket.ConnectAsync(_o.Host, _o.Port, ct).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new PgProtocolException($"Could not connect to PostgreSQL at {_o.Host}:{_o.Port}: {ex.Message}. Is the server running and reachable?", ex);
        }

        _stream = new NetworkStream(_socket, ownsSocket: false);

        if (_o.SslMode != PgSslMode.Disable)
        {
            _w.Reset();
            _w.BeginUntyped();
            _w.Int32(80877103);
            _w.End();
            await WriteAsync(ct).ConfigureAwait(false);
            var answer = new byte[1];
            await ReadExactAsync(answer, ct).ConfigureAwait(false);
            if (answer[0] == (byte)'S')
            {
                // Like libpq, Prefer encrypts without judging the certificate. Require validates unless TrustServerCertificate is set.
                var ssl = new SslStream(_stream, false, (_, _, _, errors) =>
                    _o.TrustServerCertificate || _o.SslMode == PgSslMode.Prefer || errors == SslPolicyErrors.None);
                try
                {
                    await ssl.AuthenticateAsClientAsync(_o.Host).ConfigureAwait(false);
                }
                catch (System.Security.Authentication.AuthenticationException ex)
                {
                    throw new PgProtocolException(
                        $"The TLS certificate of {_o.Host} is not trusted ({ex.Message}). Install the server's CA certificate on this machine, " +
                        "or for development add 'TrustServerCertificate=true' to the connection string.", ex);
                }

                _stream = ssl;
                _rpos = _rlen = 0;
            }
            else if (_o.SslMode == PgSslMode.Require)
            {
                throw new PgProtocolException($"The server at {_o.Host} does not support TLS but SSL Mode is Require.");
            }
        }

        _w.Reset();
        _w.BeginUntyped();
        _w.Int32(196608);
        foreach ((string k, string v) in new[]
        {
            ("user", _o.Username), ("database", _o.Database), ("application_name", _o.ApplicationName),
            ("client_encoding", "UTF8"), ("TimeZone", "UTC"), ("DateStyle", "ISO, MDY"),
        })
        {
            _w.CString(k);
            _w.CString(v);
        }

        _w.Byte(0);
        _w.End();
        await WriteAsync(ct).ConfigureAwait(false);

        PgScram? scram = null;
        while (true)
        {
            await ReadMessageAsync(ct).ConfigureAwait(false);
            switch (_type)
            {
                case 'R':
                    int pos = 0;
                    int code = PgBytes.Int32(_msg, ref pos);
                    switch (code)
                    {
                        case 0:
                            break;
                        case 10:
                            scram = new PgScram(_o.Password ?? throw new PgProtocolException("The server wants a password but none was given."));
                            byte[] first = scram.ClientFirst();
                            _w.Reset();
                            _w.Begin('p');
                            _w.CString("SCRAM-SHA-256");
                            _w.Int32(first.Length);
                            _w.Bytes(first);
                            _w.End();
                            await WriteAsync(ct).ConfigureAwait(false);
                            break;
                        case 11:
                            byte[] final = scram!.ClientFinal(Encoding.UTF8.GetString(_msg, 4, _msgLen - 4));
                            _w.Reset();
                            _w.Begin('p');
                            _w.Bytes(final);
                            _w.End();
                            await WriteAsync(ct).ConfigureAwait(false);
                            break;
                        case 12:
                            scram!.VerifyServerFinal(Encoding.UTF8.GetString(_msg, 4, _msgLen - 4));
                            break;
                        default:
                            throw new PgProtocolException(
                                $"The server asked for authentication method {code} ({(code is 3 or 5 ? "cleartext/md5 password" : "unsupported")}), which this client does not support. " +
                                "Use scram-sha-256 (the default in PostgreSQL 14+) or trust authentication in pg_hba.conf.");
                    }

                    break;
                case 'E':
                    throw ParseError();
                case 'Z':
                    TxStatus = (char)_msg[0];
                    return;
                default:
                    break; // ParameterStatus, BackendKeyData, NoticeResponse
            }
        }
    }

    // ---- low level I/O ------------------------------------------------------------------------------------

    private async ValueTask WriteAsync(CancellationToken ct)
    {
        await _stream.WriteAsync(_w.Memory, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask ReadExactAsync(Memory<byte> dest, CancellationToken ct)
    {
        while (dest.Length > 0)
        {
            if (_rpos < _rlen)
            {
                int n = Math.Min(dest.Length, _rlen - _rpos);
                _rb.AsMemory(_rpos, n).CopyTo(dest);
                _rpos += n;
                dest = dest[n..];
                continue;
            }

            if (dest.Length >= _rb.Length)
            {
                int direct = await _stream.ReadAsync(dest, ct).ConfigureAwait(false);
                if (direct == 0)
                {
                    throw new PgProtocolException("The connection was closed by the server.");
                }

                dest = dest[direct..];
                continue;
            }

            int got = await _stream.ReadAsync(_rb, ct).ConfigureAwait(false);
            if (got == 0)
            {
                throw new PgProtocolException("The connection was closed by the server.");
            }

            _rpos = 0;
            _rlen = got;
        }
    }

    private readonly byte[] _hdr = new byte[5];

    private async ValueTask ReadMessageAsync(CancellationToken ct)
    {
        await ReadExactAsync(_hdr, ct).ConfigureAwait(false);
        _type = (char)_hdr[0];
        int len = BinaryPrimitives.ReadInt32BigEndian(_hdr.AsSpan(1)) - 4;
        if (len < 0)
        {
            throw new PgProtocolException("received a message with an invalid length");
        }

        if (len > _msg.Length)
        {
            _msg = new byte[Math.Max(len, _msg.Length * 2)];
        }

        _msgLen = len;
        await ReadExactAsync(_msg.AsMemory(0, len), ct).ConfigureAwait(false);
    }

    private PgException ParseError()
    {
        string? message = null, code = null, detail = null, hint = null, constraint = null, table = null, column = null, position = null;
        int pos = 0;
        ReadOnlySpan<byte> m = _msg.AsSpan(0, _msgLen);
        while (pos < m.Length && m[pos] != 0)
        {
            byte field = m[pos++];
            string value = PgBytes.CString(m, ref pos);
            switch ((char)field)
            {
                case 'M': message = value; break;
                case 'C': code = value; break;
                case 'D': detail = value; break;
                case 'H': hint = value; break;
                case 'n': constraint = value; break;
                case 't': table = value; break;
                case 'c': column = value; break;
                case 'P': position = value; break;
            }
        }

        return new PgException(message ?? "unknown error", code ?? "XX000", detail, hint, constraint, table, column, position);
    }

    // ---- commands -----------------------------------------------------------------------------------------

    /// <summary>Runs one parameterised statement with the extended protocol.</summary>
    public async Task<(List<T>? Rows, int Affected)> ExecuteAsync<T>(string sql, object?[] args, Func<PgRow, T>? map)
    {
        if (IsBroken)
        {
            throw new PgProtocolException("This connection is broken.");
        }

        using var cts = new CancellationTokenSource(_o.CommandTimeout);
        try
        {
            _w.Reset();
            _w.Begin('P');
            _w.CString("");
            _w.CString(sql);
            _w.Int16(0);
            _w.End();

            _w.Begin('B');
            _w.CString("");
            _w.CString("");
            _w.Int16(0);
            _w.Int16(args.Length);
            foreach (object? a in args)
            {
                string? text = PgParams.ToText(a);
                if (text == null)
                {
                    _w.Int32(-1);
                }
                else
                {
                    _w.Param(text);
                }
            }

            _w.Int16(0);
            _w.End();

            _w.Begin('D');
            _w.Byte((byte)'P');
            _w.CString("");
            _w.End();

            _w.Begin('E');
            _w.CString("");
            _w.Int32(0);
            _w.End();

            _w.Begin('S');
            _w.End();

            await WriteAsync(cts.Token).ConfigureAwait(false);
            return await ReadResultAsync(map, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            IsBroken = true;
            throw new TimeoutException($"The query exceeded CommandTimeout ({_o.CommandTimeout.TotalSeconds:0}s): {Truncate(sql)}");
        }
        catch (Exception ex) when (ex is not PgException)
        {
            IsBroken = true;
            throw;
        }
        finally
        {
            LastUsedTicks = Environment.TickCount64;
        }
    }

    /// <summary>Runs one or more statements without parameters (simple protocol), for example a migration script.</summary>
    public async Task ExecuteScriptAsync(string sql)
    {
        if (IsBroken)
        {
            throw new PgProtocolException("This connection is broken.");
        }

        using var cts = new CancellationTokenSource(_o.CommandTimeout);
        try
        {
            _w.Reset();
            _w.Begin('Q');
            _w.CString(sql);
            _w.End();
            await WriteAsync(cts.Token).ConfigureAwait(false);
            await ReadResultAsync<object>(null, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            IsBroken = true;
            throw new TimeoutException($"The script exceeded CommandTimeout ({_o.CommandTimeout.TotalSeconds:0}s).");
        }
        catch (Exception ex) when (ex is not PgException)
        {
            IsBroken = true;
            throw;
        }
        finally
        {
            LastUsedTicks = Environment.TickCount64;
        }
    }

    private async Task<(List<T>? Rows, int Affected)> ReadResultAsync<T>(Func<PgRow, T>? map, CancellationToken ct)
    {
        List<T>? rows = map == null ? null : [];
        int affected = 0;
        PgException? error = null;
        ExceptionDispatchInfo? mapperFailure = null;

        while (true)
        {
            await ReadMessageAsync(ct).ConfigureAwait(false);
            switch (_type)
            {
                case 'T':
                    int pos = 0;
                    int n = PgBytes.Int16(_msg, ref pos);
                    var names = new string[n];
                    for (int i = 0; i < n; i++)
                    {
                        names[i] = PgBytes.CString(_msg, ref pos);
                        pos += 18; // table oid, attr number, type oid, size, modifier, format
                    }

                    _row.Init(names);
                    break;
                case 'D':
                    if (map != null && error == null && mapperFailure == null)
                    {
                        try
                        {
                            _row.Load(_msg);
                            rows!.Add(map(_row));
                        }
                        catch (Exception ex)
                        {
                            mapperFailure = ExceptionDispatchInfo.Capture(ex); // keep reading so the connection stays in sync
                        }
                    }

                    break;
                case 'C':
                    string tag = Encoding.UTF8.GetString(_msg, 0, Math.Max(0, _msgLen - 1));
                    int sp = tag.LastIndexOf(' ');
                    affected = sp >= 0 && int.TryParse(tag.AsSpan(sp + 1), out int count) ? count : 0;
                    break;
                case 'E':
                    error ??= ParseError();
                    break;
                case 'Z':
                    TxStatus = (char)_msg[0];
                    if (error != null)
                    {
                        throw error;
                    }

                    mapperFailure?.Throw();
                    return (rows, affected);
                case '1' or '2' or '3' or 'n' or 'I' or 's' or 'N' or 'S' or 'A' or 'K':
                    break;
                default:
                    throw new PgProtocolException($"unexpected message '{_type}' from the server");
            }
        }
    }

    /// <summary>Gets a connection that was left inside a transaction back to idle.</summary>
    public Task ResetAsync() => ExecuteScriptAsync("rollback");

    private static string Truncate(string sql) => sql.Length <= 120 ? sql : sql[..120] + "...";

    public void Dispose()
    {
        IsBroken = true;
        try
        {
            _stream.Dispose();
            _socket?.Dispose();
        }
        catch (Exception)
        {
            // already gone
        }
    }
}
