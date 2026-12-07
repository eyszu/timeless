using System.Collections.Concurrent;

namespace Enigma.Postgres;

/// <summary>Runs SQL. Implemented by <see cref="PgPool"/> (one connection per call) and <see cref="PgTransaction"/> (one connection for the whole transaction).</summary>
public interface IPgExecutor
{
    /// <summary>Runs a query and maps every row. Use <c>$1</c>, <c>$2</c>... as placeholders. Never build SQL from user input.</summary>
    Task<List<T>> QueryAsync<T>(string sql, Func<PgRow, T> map, params object?[] args);

    /// <summary>Maps the first row, or returns default when there is none.</summary>
    Task<T?> QueryFirstOrDefaultAsync<T>(string sql, Func<PgRow, T> map, params object?[] args);

    /// <summary>Runs a statement and returns the number of rows it affected.</summary>
    Task<int> ExecuteAsync(string sql, params object?[] args);

    /// <summary>The first column of the first row.</summary>
    Task<T?> ScalarAsync<T>(string sql, params object?[] args);
}

/// <summary>A pool of connections to one database.</summary>
public sealed class PgPool : IPgExecutor, IAsyncDisposable
{
    private readonly PgOptions _o;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentStack<PgConnection> _idle = new();
    private volatile bool _disposed;

    public PgPool(string connection) : this(PgOptions.Parse(connection))
    {
    }

    public PgPool(PgOptions options)
    {
        _o = options;
        _slots = new SemaphoreSlim(options.MaxPoolSize, options.MaxPoolSize);
    }

    public PgOptions Options => _o;

    internal async ValueTask<PgConnection> RentAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await _slots.WaitAsync(_o.AcquireTimeout).ConfigureAwait(false))
        {
            throw new TimeoutException(
                $"No database connection became free within {_o.AcquireTimeout.TotalSeconds:0}s (MaxPoolSize={_o.MaxPoolSize}). " +
                "Something is holding connections (an unfinished transaction?) or the pool is too small.");
        }

        try
        {
            while (_idle.TryPop(out PgConnection? c))
            {
                if (!c.IsBroken && Environment.TickCount64 - c.LastUsedTicks < _o.MaxIdleTime.TotalMilliseconds)
                {
                    return c;
                }

                c.Dispose();
            }

            return await PgConnection.OpenAsync(_o, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    internal async ValueTask ReturnAsync(PgConnection c)
    {
        try
        {
            if (!c.IsBroken && !_disposed)
            {
                if (c.TxStatus != 'I')
                {
                    await c.ResetAsync().ConfigureAwait(false);
                }

                _idle.Push(c);
            }
            else
            {
                c.Dispose();
            }
        }
        catch
        {
            c.Dispose();
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<TResult> WithConnectionAsync<TResult>(Func<PgConnection, Task<TResult>> work)
    {
        PgConnection c = await RentAsync().ConfigureAwait(false);
        try
        {
            return await work(c).ConfigureAwait(false);
        }
        finally
        {
            await ReturnAsync(c).ConfigureAwait(false);
        }
    }

    public Task<List<T>> QueryAsync<T>(string sql, Func<PgRow, T> map, params object?[] args) =>
        WithConnectionAsync(async c => (await c.ExecuteAsync(sql, args, map).ConfigureAwait(false)).Rows!);

    public async Task<T?> QueryFirstOrDefaultAsync<T>(string sql, Func<PgRow, T> map, params object?[] args)
    {
        List<T> rows = await QueryAsync(sql, map, args).ConfigureAwait(false);
        return rows.Count == 0 ? default : rows[0];
    }

    public Task<int> ExecuteAsync(string sql, params object?[] args) =>
        WithConnectionAsync(async c => (await c.ExecuteAsync<object>(sql, args, null).ConfigureAwait(false)).Affected);

    public async Task<T?> ScalarAsync<T>(string sql, params object?[] args)
    {
        List<T> rows = await QueryAsync(sql, r => r.Get<T>(0), args).ConfigureAwait(false);
        return rows.Count == 0 ? default : rows[0];
    }

    /// <summary>Runs several statements at once, without parameters. Good for migrations.</summary>
    public Task ExecuteScriptAsync(string sql) =>
        WithConnectionAsync(async c =>
        {
            await c.ExecuteScriptAsync(sql).ConfigureAwait(false);
            return 0;
        });

    /// <summary>Starts a transaction on its own connection. Dispose it (await using) to roll back if you did not commit.</summary>
    public async Task<PgTransaction> BeginTransactionAsync()
    {
        PgConnection c = await RentAsync().ConfigureAwait(false);
        try
        {
            await c.ExecuteScriptAsync("begin").ConfigureAwait(false);
        }
        catch
        {
            await ReturnAsync(c).ConfigureAwait(false);
            throw;
        }

        return new PgTransaction(this, c);
    }

    /// <summary>Holds one connection (for session-level features such as advisory locks) until disposed.</summary>
    public async Task<PgSession> OpenSessionAsync() => new(this, await RentAsync().ConfigureAwait(false));

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        while (_idle.TryPop(out PgConnection? c))
        {
            c.Dispose();
        }

        await Task.CompletedTask;
    }
}

/// <summary>One connection reserved for a series of calls. Needed for session state such as advisory locks.</summary>
public sealed class PgSession : IPgExecutor, IAsyncDisposable
{
    private readonly PgPool _pool;
    private readonly PgConnection _c;
    private bool _released;

    internal PgSession(PgPool pool, PgConnection connection)
    {
        _pool = pool;
        _c = connection;
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<PgRow, T> map, params object?[] args) =>
        (await _c.ExecuteAsync(sql, args, map).ConfigureAwait(false)).Rows!;

    public async Task<T?> QueryFirstOrDefaultAsync<T>(string sql, Func<PgRow, T> map, params object?[] args)
    {
        List<T> rows = await QueryAsync(sql, map, args).ConfigureAwait(false);
        return rows.Count == 0 ? default : rows[0];
    }

    public async Task<int> ExecuteAsync(string sql, params object?[] args) =>
        (await _c.ExecuteAsync<object>(sql, args, null).ConfigureAwait(false)).Affected;

    public async Task<T?> ScalarAsync<T>(string sql, params object?[] args)
    {
        List<T> rows = await QueryAsync(sql, r => r.Get<T>(0), args).ConfigureAwait(false);
        return rows.Count == 0 ? default : rows[0];
    }

    public Task ExecuteScriptAsync(string sql) => _c.ExecuteScriptAsync(sql);

    public async ValueTask DisposeAsync()
    {
        if (!_released)
        {
            _released = true;
            await _pool.ReturnAsync(_c).ConfigureAwait(false);
        }
    }
}

public sealed class PgTransaction : IPgExecutor, IAsyncDisposable
{
    private readonly PgPool _pool;
    private readonly PgConnection _c;
    private bool _done;

    internal PgTransaction(PgPool pool, PgConnection connection)
    {
        _pool = pool;
        _c = connection;
    }

    private void Active()
    {
        if (_done)
        {
            throw new InvalidOperationException("This transaction has already been committed or rolled back.");
        }
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<PgRow, T> map, params object?[] args)
    {
        Active();
        return (await _c.ExecuteAsync(sql, args, map).ConfigureAwait(false)).Rows!;
    }

    public async Task<T?> QueryFirstOrDefaultAsync<T>(string sql, Func<PgRow, T> map, params object?[] args)
    {
        List<T> rows = await QueryAsync(sql, map, args).ConfigureAwait(false);
        return rows.Count == 0 ? default : rows[0];
    }

    public async Task<int> ExecuteAsync(string sql, params object?[] args)
    {
        Active();
        return (await _c.ExecuteAsync<object>(sql, args, null).ConfigureAwait(false)).Affected;
    }

    public async Task<T?> ScalarAsync<T>(string sql, params object?[] args)
    {
        List<T> rows = await QueryAsync(sql, r => r.Get<T>(0), args).ConfigureAwait(false);
        return rows.Count == 0 ? default : rows[0];
    }

    public async Task CommitAsync()
    {
        Active();
        _done = true;
        try
        {
            await _c.ExecuteScriptAsync("commit").ConfigureAwait(false);
        }
        finally
        {
            await _pool.ReturnAsync(_c).ConfigureAwait(false);
        }
    }

    public async Task RollbackAsync()
    {
        Active();
        _done = true;
        try
        {
            await _c.ExecuteScriptAsync("rollback").ConfigureAwait(false);
        }
        finally
        {
            await _pool.ReturnAsync(_c).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_done)
        {
            _done = true;
            await _pool.ReturnAsync(_c).ConfigureAwait(false); // ReturnAsync rolls back a connection left in a transaction
        }
    }
}
