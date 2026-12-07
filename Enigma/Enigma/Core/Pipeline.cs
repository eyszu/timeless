namespace Enigma;

/// <summary>
/// Runs a chain of layers for one connection. The <see cref="Next"/> delegates are created once per
/// connection and position, so running a request allocates nothing.
/// </summary>
internal sealed class Pipeline
{
    private readonly Request _req;
    private readonly Response _res;
    private Layer[] _chain = [];
    private long _serial;
    private Frame?[] _frames = new Frame?[8];

    public Pipeline(Request req, Response res)
    {
        _req = req;
        _res = res;
    }

    public ValueTask Run(Layer[] chain)
    {
        _chain = chain;
        _req.Chain = chain;
        _serial++;
        return Step(0);
    }

    private ValueTask Step(int i)
    {
        if (i >= _chain.Length)
        {
            return default;
        }

        _req.Depth = i;
        if (i >= _frames.Length)
        {
            Array.Resize(ref _frames, Math.Max(i + 1, _frames.Length * 2));
        }

        Frame f = _frames[i] ??= new Frame(this, i);
        return _chain[i].Fn(_req, _res, f.Next);
    }

    private sealed class Frame
    {
        private readonly Pipeline _p;
        private readonly int _index;
        private long _stamp = -1;

        public Frame(Pipeline p, int index)
        {
            _p = p;
            _index = index;
            Next = Invoke;
        }

        public Next Next { get; }

        private ValueTask Invoke()
        {
            if (_stamp == _p._serial)
            {
                throw new InvalidOperationException(
                    $"next() was called more than once by the {_p._chain[_index]} while handling {_p._req.Method} {_p._req.Path}. " +
                    "A middleware may call next() at most once; check for a missing 'return' or a call inside a loop.");
            }

            _stamp = _p._serial;
            return _p.Step(_index + 1);
        }
    }
}
