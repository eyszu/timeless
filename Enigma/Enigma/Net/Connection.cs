using System.Runtime.CompilerServices;

namespace Enigma.Net;

internal sealed class Connection
{
    private static long s_nextId;

    public int Fd = -1;
    public int Slot;
    public uint Generation;
    public readonly long Id = Interlocked.Increment(ref s_nextId);

    public readonly ByteBuffer In = new(4096);
    public readonly ByteBuffer Out = new(4096);
    public readonly Request Req;
    public readonly Response Res;
    public readonly Pipeline Pipe;
    public readonly Action OnDone;

    public bool Busy, CloseAfterFlush, WantRead, SentContinue, Linger, Draining;
    public int ScanFrom, ChunkPos;
    public long DrainUntil;
    public long ChunkTotal, LastActive, Seq;
    public uint RemoteAddr;
    public int RemotePort;
    public ValueTaskAwaiter Awaiter;

    public Connection(Reactor owner, EnigmaOptions options)
    {
        Req = new Request(options.MaxHeaders) { Conn = this, FormLimits = options.Form, JsonOptions = options.Json };
        Res = new Response { JsonOptions = options.Json };
        Pipe = new Pipeline(Req, Res);
        OnDone = () => owner.Post(this);
    }

    public string RemoteIp
    {
        get
        {
            uint a = RemoteAddr;
            return $"{a & 0xFF}.{(a >> 8) & 0xFF}.{(a >> 16) & 0xFF}.{a >> 24}";
        }
    }

    public void Reset()
    {
        Fd = -1;
        Busy = CloseAfterFlush = WantRead = SentContinue = Linger = Draining = false;
        ScanFrom = ChunkPos = 0;
        ChunkTotal = 0;
        Seq = 0;
        In.Clear();
        Out.Clear();
        Awaiter = default;
    }
}

internal sealed class ConnectionTable
{
    private Connection?[] _slots = new Connection?[1024];
    private readonly Stack<int> _free = new();
    private int _next;

    public Connection? this[int slot] => (uint)slot < (uint)_slots.Length ? _slots[slot] : null;

    public Connection Rent(Reactor owner, EnigmaOptions options)
    {
        if (_free.TryPop(out int slot))
        {
            return _slots[slot]!;
        }

        slot = _next++;
        if (slot == _slots.Length)
        {
            Array.Resize(ref _slots, _slots.Length * 2);
        }

        return _slots[slot] = new Connection(owner, options) { Slot = slot };
    }

    public void Return(Connection c)
    {
        c.Generation++;
        _free.Push(c.Slot);
    }

    public void ForEachOpen(Action<Connection> action)
    {
        for (int i = 0; i < _next; i++)
        {
            Connection? c = _slots[i];
            if (c is { Fd: >= 0 })
            {
                action(c);
            }
        }
    }
}
