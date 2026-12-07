using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Enigma.Native;
using static Enigma.Native.Epoll;

namespace Enigma.Net;

internal enum Step { NeedMore, Handled, Async, Closed }

/// <summary>
/// One thread, one epoll, one listener (SO_REUSEPORT). Connections are owned by exactly one reactor, so
/// their state needs no locks. Handlers that finish synchronously run inline; handlers that await are
/// parked and resumed on this same thread when their task completes.
/// </summary>
internal sealed unsafe class Reactor
{
    private const ulong ListenerToken = ulong.MaxValue;
    private const ulong WakeToken = ulong.MaxValue - 1;
    private const int ReadRoom = 4096;
    private const int FlushThreshold = 64 * 1024;
    private const int MSG_NOSIGNAL = 0x4000;

    private static readonly byte[] Continue100 = "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray();

    internal readonly int Id;
    internal Thread? Thread;

    private readonly EnigmaApp _app;
    private readonly EnigmaOptions _o;
    private readonly int _cpu;
    private readonly int _epfd;
    private readonly int _wakeFd;
    private readonly byte* _events;
    private readonly ConnectionTable _table = new();
    private readonly ConcurrentQueue<Connection> _done = new();
    private int _listenFd = -1;
    private volatile bool _stopping;
    private long _now;
    private long _nextSweep;

    public Reactor(EnigmaApp app, EnigmaOptions options, int id, int cpu)
    {
        _app = app;
        _o = options;
        Id = id;
        _cpu = cpu;
        (_epfd, _wakeFd) = CreateWithWake(WakeToken);
        _events = (byte*)NativeMemory.AlignedAlloc((nuint)(options.MaxEvents * EventSize), 64);
    }

    internal void Listen(int listenFd)
    {
        _listenFd = listenFd;
        if (Add(_epfd, listenFd, EPOLLIN, ListenerToken) != 0)
        {
            throw new InvalidOperationException($"epoll_ctl on the listener failed: {Errno.Describe(Errno.Current)}");
        }
    }

    internal void RequestStop()
    {
        _stopping = true;
        Wake();
    }

    private void Wake()
    {
        ulong one = 1;
        Libc.write(_wakeFd, &one, sizeof(ulong));
    }

    /// <summary>Called from any thread when an async handler's task completes.</summary>
    internal void Post(Connection c)
    {
        _done.Enqueue(c);
        Wake();
    }

    internal void Release()
    {
        _table.ForEachOpen(c => Libc.close(c.Fd));
        Libc.close(_epfd);
        Libc.close(_wakeFd);
        if (_listenFd >= 0)
        {
            Libc.close(_listenFd);
        }

        NativeMemory.AlignedFree(_events);
    }

    internal void Run()
    {
        if (_o.Pin && _cpu >= 0)
        {
            Cpus.Pin(_cpu);
        }

        long spin = (long)_o.SpinMicroseconds * Stopwatch.Frequency / 1_000_000;
        while (!_stopping)
        {
            int n;
            try
            {
                n = Wait(spin);
            }
            catch (Exception ex)
            {
                Log.Error($"reactor {Id} stopped: {ex.Message}");
                return;
            }

            _now = Environment.TickCount64;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    Dispatch(Data(_events, i), Mask(_events, i));
                }
                catch (Exception ex)
                {
                    // A bug in the framework itself, never in user code (that is caught per request).
                    Log.Error($"internal error in reactor {Id}: {ex}");
                }
            }

            if (_now >= _nextSweep)
            {
                _nextSweep = _now + 1000;
                Sweep();
            }
        }
    }

    private int Wait(long spin)
    {
        if (spin > 0)
        {
            long deadline = Stopwatch.GetTimestamp() + spin;
            do
            {
                int polled = Libc.epoll_poll(_epfd, _events, _o.MaxEvents, 0);
                if (polled > 0)
                {
                    return polled;
                }
            }
            while (Stopwatch.GetTimestamp() < deadline && !_stopping);
        }

        while (true)
        {
            int n = Libc.epoll_wait(_epfd, _events, _o.MaxEvents, 1000);
            if (n >= 0)
            {
                return n;
            }

            int errno = Errno.LastPInvoke;
            if (errno != Errno.EINTR)
            {
                throw new InvalidOperationException($"epoll_wait failed: {Errno.Describe(errno)}");
            }
        }
    }

    private void Sweep()
    {
        long cutoff = _now - (long)_o.IdleTimeout.TotalMilliseconds;
        _table.ForEachOpen(c =>
        {
            if (c.Draining ? _now >= c.DrainUntil : (!c.Busy && c.LastActive < cutoff))
            {
                Close(c);
            }
        });
    }

    private void Dispatch(ulong data, uint mask)
    {
        if (data >= WakeToken)
        {
            if (data == ListenerToken)
            {
                Accept();
            }
            else
            {
                Woken();
            }

            return;
        }

        Connection? c = _table[(int)(uint)data];
        if (c == null || c.Fd < 0 || c.Generation != (uint)(data >> 32))
        {
            return;
        }

        if (c.Busy)
        {
            c.WantRead = true; // the edge is consumed; read again when the handler finishes
            return;
        }

        c.LastActive = _now;
        Pump(c, mask);
    }

    private void Accept()
    {
        byte* sa = stackalloc byte[16];
        for (int i = 0; i < 64; i++)
        {
            uint len = 16;
            int fd = Libc.accept4(_listenFd, sa, &len, Sockets.AcceptFlags);
            if (fd < 0)
            {
                int errno = Errno.Current;
                if (errno is Errno.EINTR or Errno.ECONNABORTED)
                {
                    continue;
                }

                if (errno is Errno.EMFILE or Errno.ENFILE or Errno.ENOBUFS or Errno.ENOMEM)
                {
                    Log.Error($"accept failed: {Errno.Describe(errno)}");
                }

                return;
            }

            Connection c = _table.Rent(this, _o);
            c.Fd = fd;
            c.RemoteAddr = *(uint*)(sa + 4);
            c.RemotePort = (sa[2] << 8) | sa[3];
            c.LastActive = _now;

            ulong data = ((ulong)c.Generation << 32) | (uint)c.Slot;
            if (Add(_epfd, fd, EPOLLIN | EPOLLOUT | EPOLLRDHUP | EPOLLET, data) != 0)
            {
                Close(c);
            }
        }
    }

    private void Woken()
    {
        ulong value;
        Libc.read(_wakeFd, &value, sizeof(ulong));
        while (_done.TryDequeue(out Connection? c))
        {
            if (c.Fd >= 0)
            {
                Resume(c);
            }
        }
    }

    private void Close(Connection c)
    {
        if (c.Fd < 0 || c.Busy)
        {
            return;
        }

        Libc.close(c.Fd);
        c.Reset();
        _table.Return(c);
    }

    // ---- I/O ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The response is fully sent and the connection must end. After a rejected request the client may still be
    /// uploading, so say goodbye politely: half-close, then read and discard until it stops (or a short deadline),
    /// otherwise the close becomes a TCP reset that can destroy the error response.
    /// </summary>
    private void EndConversation(Connection c)
    {
        if (!c.Linger || c.Draining)
        {
            Close(c);
            return;
        }

        c.Draining = true;
        c.DrainUntil = _now + 5000;
        Libc.shutdown(c.Fd, 1);
        c.In.Clear();
        DrainRead(c);
    }

    private void DrainRead(Connection c)
    {
        while (true)
        {
            c.In.Reserve(ReadRoom);
            nint got = Libc.recv(c.Fd, c.In.Tail, (nuint)c.In.Room, 0);
            if (got > 0)
            {
                c.In.Clear();
                continue;
            }

            if (got < 0)
            {
                int errno = Errno.Current;
                if (errno == Errno.EINTR)
                {
                    continue;
                }

                if (errno == Errno.EAGAIN)
                {
                    return;
                }
            }

            Close(c);
            return;
        }
    }

    private void Pump(Connection c, uint mask)
    {
        if (c.Draining)
        {
            DrainRead(c);
            return;
        }

        if (c.Out.Length > 0 && !Flush(c))
        {
            return;
        }

        if (c.CloseAfterFlush)
        {
            EndConversation(c);
            return;
        }

        if (c.In.Length > 0 && !Answer(c))
        {
            return;
        }

        if (c.Fd >= 0 && ((mask & (EPOLLIN | EPOLLRDHUP | EPOLLHUP | EPOLLERR)) != 0 || c.WantRead))
        {
            ReadLoop(c, mask);
        }
    }

    private void ReadLoop(Connection c, uint mask)
    {
        while (true)
        {
            c.In.Reserve(ReadRoom);
            int room = c.In.Room;
            nint got = Libc.recv(c.Fd, c.In.Tail, (nuint)room, 0);
            if (got <= 0)
            {
                if (got < 0)
                {
                    int errno = Errno.Current;
                    if (errno == Errno.EINTR)
                    {
                        continue;
                    }

                    if (errno == Errno.EAGAIN)
                    {
                        c.WantRead = false;
                        break;
                    }
                }

                Close(c);
                return;
            }

            c.In.Commit((int)got);
            if (!Answer(c))
            {
                return;
            }

            if (got < room)
            {
                c.WantRead = false;
                break;
            }
        }

        if ((mask & (EPOLLRDHUP | EPOLLHUP | EPOLLERR)) != 0)
        {
            Close(c);
        }
    }

    private bool Flush(Connection c)
    {
        while (c.Out.Length > 0)
        {
            nint sent = Libc.send(c.Fd, c.Out.Head, (nuint)c.Out.Length, MSG_NOSIGNAL);
            if (sent > 0)
            {
                c.Out.Consume((int)sent);
                continue;
            }

            if (sent < 0)
            {
                int errno = Errno.Current;
                if (errno == Errno.EINTR)
                {
                    continue;
                }

                if (errno == Errno.EAGAIN)
                {
                    c.WantRead = true;
                    return false;
                }
            }

            Close(c);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Runs every complete request in the input buffer. Returns false when the caller must stop touching the
    /// connection: it closed, a handler is still running, or the socket is full.
    /// </summary>
    private bool Answer(Connection c)
    {
        while (c.In.Length > 0)
        {
            Step step = ProcessOne(c);
            if (step == Step.NeedMore)
            {
                break;
            }

            if (step == Step.Async)
            {
                c.WantRead = true;
                return false;
            }

            if (c.CloseAfterFlush)
            {
                c.In.Clear();
                break;
            }

            if (c.Out.Length >= FlushThreshold && !Flush(c))
            {
                return false;
            }
        }

        if (!Flush(c))
        {
            return false;
        }

        if (c.CloseAfterFlush)
        {
            EndConversation(c);
            return false;
        }

        return true;
    }

    private Step ProcessOne(Connection c)
    {
        Request r = c.Req;
        r.Reset();
        Span<byte> data = c.In.Written;
        r.Buf = c.In.Array;
        r.Base = c.In.Start;

        HeadStatus hs = HttpParser.ParseHead(data, r, _o.MaxHeaderBytes, ref c.ScanFrom, out int status, out string error);
        if (hs == HeadStatus.NeedMore)
        {
            return Step.NeedMore;
        }

        if (hs == HeadStatus.Error)
        {
            return Reject(c, status, error);
        }

        RouteInfo? route = _app.Table.Match(r);
        r.Matched = route;
        long limit = route?.MaxBodyBytes ?? _o.MaxBodySize;
        BodyStatus bs = HttpParser.ParseBody(data, r, limit, ref c.ChunkPos, ref c.ChunkTotal, out status, out error);
        if (bs == BodyStatus.Error)
        {
            return Reject(c, status, error);
        }

        if (bs == BodyStatus.NeedMore)
        {
            if (r.Expect100 && !c.SentContinue)
            {
                c.SentContinue = true;
                c.Out.Reserve(Continue100.Length);
                Continue100.CopyTo(c.Out.GetSpan());
                c.Out.Advance(Continue100.Length);
                if (!Flush(c))
                {
                    return c.Fd < 0 ? Step.Closed : Step.NeedMore;
                }
            }

            return Step.NeedMore;
        }

        c.ScanFrom = 0;
        c.ChunkPos = 0;
        c.ChunkTotal = 0;
        c.SentContinue = false;
        r.Sequence = ++c.Seq;
        c.Res.Begin(r, c.Out);

        Exception? failure = null;
        ValueTask task = default;
        try
        {
            task = c.Pipe.Run(route?.Chain ?? _app.FallbackChain);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (failure == null)
        {
            ValueTaskAwaiter awaiter = task.GetAwaiter();
            if (!awaiter.IsCompleted)
            {
                c.Awaiter = awaiter;
                c.Busy = true;
                awaiter.UnsafeOnCompleted(c.OnDone);
                return Step.Async;
            }

            try
            {
                awaiter.GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        FinishResponse(c, failure);
        return Step.Handled;
    }

    private void Resume(Connection c)
    {
        c.Busy = false;
        Exception? failure = null;
        try
        {
            c.Awaiter.GetResult();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        c.Awaiter = default;
        FinishResponse(c, failure);
        c.WantRead = true;
        c.LastActive = _now;
        Pump(c, 0);
    }

    private void FinishResponse(Connection c, Exception? failure)
    {
        Request r = c.Req;
        Response res = c.Res;
        try
        {
            if (failure != null)
            {
                RenderError(c, failure);
            }
            else if (!res.Sent && _app.Development)
            {
                res.Header("X-Enigma-Warning", "handler finished without sending a response");
                Log.Warn($"{r.Method} {r.Path}: the handler finished without calling res.Send/Json/End (and never called next()). Sending an empty {res.StatusCode}. " +
                         $"Route: {(r.Matched?.ToString() ?? "(none)")} {r.Matched?.Location}");
            }

            bool closing = !r.KeepAlive || res.CloseRequested;
            res.Complete(closing);
            c.CloseAfterFlush |= closing;
        }
        catch (Exception ex)
        {
            // Writing the head failed (for example an invalid header value). Replace the response.
            try
            {
                RenderError(c, ex);
                res.Complete(true);
            }
            catch
            {
                res.Reset();
                res.Status(500).Write("Internal Server Error");
                res.Complete(true);
            }

            c.CloseAfterFlush = true;
        }

        c.In.Consume(r.TotalLen);
    }

    private void RenderError(Connection c, Exception failure)
    {
        c.Res.Reset();
        try
        {
            _app.ErrorHandlerFn(failure, c.Req, c.Res);
        }
        catch (Exception inner)
        {
            c.Res.Reset();
            ErrorPage.Handle(_app, new AggregateException("The error handler itself threw while handling another error.", inner, failure), c.Req, c.Res);
        }
    }

    private Step Reject(Connection c, int status, string message)
    {
        Request r = c.Req;
        r.Verb = Method.Get;
        r.Http10 = false;
        r.Matched = null;
        r.Chain = [];
        c.Res.Begin(r, c.Out);
        c.Res.Status(status).Header("Content-Type", "text/plain; charset=utf-8");
        c.Res.Write(_app.Development ? $"{StatusText.Reason(status)}: {message}\n" : StatusText.Reason(status) + "\n");
        c.Res.Sent = true;
        if (_app.Development)
        {
            Log.Warn($"rejected a request from {c.RemoteIp} with {status}: {message}");
        }

        c.Res.Complete(true);
        c.CloseAfterFlush = true;
        c.Linger = true;
        c.In.Clear();
        return Step.Handled;
    }
}
