using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Enigma.Native;
using Enigma.Net;
using Enigma.Routing;

namespace Enigma;

/// <summary>
/// An Express-style application: register middleware and routes, then call <see cref="Listen"/>.
/// </summary>
public sealed class EnigmaApp : Router, IDisposable
{
    private readonly ManualResetEventSlim _stop = new();
    private Reactor[] _reactors = [];
    private Handler? _notFound;
    private string _notFoundWhere = "";

    public EnigmaApp(EnigmaOptions? options = null)
    {
        Settings = options ?? new EnigmaOptions();
        ErrorHandlerFn = (ex, rq, rs) => ErrorPage.Handle(this, ex, rq, rs);
    }

    public EnigmaOptions Settings { get; }

    /// <summary>True when detailed error pages are on. Decided when the app starts.</summary>
    public bool Development { get; private set; } = true;

    public int Port { get; private set; }

    public IReadOnlyList<RouteInfo> Routes { get; private set; } = [];

    internal RouteTable Table { get; private set; } = new();

    internal Layer[] FallbackChain { get; private set; } = [];

    internal ErrorHandler ErrorHandlerFn { get; private set; }

    /// <summary>Replaces the default error handler. Throwing from it falls back to the default page.</summary>
    public EnigmaApp OnError(ErrorHandler handler)
    {
        ErrorHandlerFn = handler;
        return this;
    }

    /// <summary>
    /// The built-in error handler (the rich development page, or the minimal production response).
    /// Call it from your own <see cref="OnError"/> for the errors you do not handle yourself.
    /// </summary>
    public void DefaultErrorHandler(Exception error, Request req, Response res) => ErrorPage.Handle(this, error, req, res);

    /// <summary>Handles requests no route matched. The status is already 404.</summary>
    public EnigmaApp NotFound(Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        _notFound = handler;
        _notFoundWhere = $"{Path.GetFileName(file)}:{line}";
        return this;
    }

    /// <summary>Serves files from <paramref name="directory"/> under <paramref name="urlPrefix"/>.</summary>
    public EnigmaApp Static(string urlPrefix, string directory, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Use(urlPrefix, Middlewares.Static(directory, urlPrefix), file, line);
        return this;
    }

    // ---- compile ------------------------------------------------------------------------------------------

    private List<Layer> Expand(Router r, string prefix, List<Layer> inherited, List<RouteInfo> routes, HashSet<Router> stack)
    {
        if (!stack.Add(r))
        {
            throw new RouteException("Routers are mounted in a cycle.");
        }

        var mws = new List<Layer>(inherited);
        foreach (object reg in r.Regs)
        {
            switch (reg)
            {
                case Router.MwReg m:
                    if (m.Prefix.Length == 0)
                    {
                        mws.Add(new Layer(m.Fn, "middleware", m.File, m.Line));
                    }
                    else
                    {
                        if (prefix.IndexOfAny([':', '{', '*']) >= 0)
                        {
                            throw new RouteException($"The middleware at {Path.GetFileName(m.File)}:{m.Line} has its own prefix inside a router mounted under '{prefix}', which has parameters. Register it without a prefix instead.");
                        }

                        string full = prefix + m.Prefix;
                        byte[] bytes = Encoding.UTF8.GetBytes(full);
                        Middleware inner = m.Fn;
                        mws.Add(new Layer((rq, rs, next) => rq.PathStartsWith(bytes) ? inner(rq, rs, next) : next(), "middleware", m.File, m.Line, full));
                    }

                    break;

                case Router.RouteReg rr:
                    RouteInfo info = prefix.Length == 0 ? rr.Info : rr.Info.WithPrefix(prefix);
                    info.Chain = [.. mws, .. rr.Info.Own];
                    routes.Add(info);
                    break;

                case Router.MountReg mr:
                    Expand(mr.Router, prefix + mr.Prefix, mws, routes, stack);
                    break;
            }
        }

        stack.Remove(r);
        return mws;
    }

    private void Compile()
    {
        var routes = new List<RouteInfo>();
        List<Layer> top = Expand(this, "", [], routes, []);
        var table = new RouteTable();
        foreach (RouteInfo route in routes)
        {
            (_, string[] segments) = RouteTable.ParsePattern(route.Pattern, $"registered at {route.Location}");
            table.Add(route, segments);
        }

        var notFound = new Layer((rq, rs, _) => Fallback(rq, rs), _notFound == null ? "default not-found handler" : $"custom not-found handler ({_notFoundWhere})", "", 0);
        Table = table;
        Routes = routes;
        FallbackChain = [.. top, notFound];
    }

    private ValueTask Fallback(Request req, Response res)
    {
        if (req.AllowMask != 0)
        {
            string allow = AllowHeader(req.AllowMask);
            if (req.Verb == Method.Options)
            {
                res.Status(204).Header("Allow", allow);
                return res.End();
            }

            res.Header("Allow", allow);
            ErrorPage.Simple(this, req, res, 405, $"{req.Method} is not allowed on {req.Path}. This path accepts: {allow}.");
            return default;
        }

        res.Status(404);
        if (_notFound != null)
        {
            return _notFound(req, res);
        }

        ErrorPage.NotFound(this, req, res);
        return default;
    }

    private static string AllowHeader(uint mask)
    {
        var list = new List<string>();
        string[] names = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS"];
        for (int i = 0; i < names.Length; i++)
        {
            if ((mask & (1u << i)) != 0)
            {
                list.Add(names[i]);
            }
        }

        if (list.Contains("GET") && !list.Contains("HEAD"))
        {
            list.Add("HEAD");
        }

        if (!list.Contains("OPTIONS"))
        {
            list.Add("OPTIONS");
        }

        return string.Join(", ", list);
    }

    // ---- lifecycle ----------------------------------------------------------------------------------------

    /// <summary>Starts listening and returns the bound port (useful with port 0).</summary>
    public int Start(int port)
    {
        if (_reactors.Length > 0)
        {
            throw new InvalidOperationException("The app is already running.");
        }

        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException(
                "Enigma runs on Linux only because it is built directly on epoll. On Windows use WSL2, on macOS use Docker or a Linux VM.");
        }

        Development = Settings.ResolveDevelopment();
        Compile();

        if (!IPAddress.TryParse(Settings.Host, out IPAddress? address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new ArgumentException($"EnigmaOptions.Host '{Settings.Host}' is not an IPv4 address (for example 0.0.0.0 or 127.0.0.1).");
        }

        if (port != 0)
        {
            // SO_REUSEPORT would let another process quietly share the port, so check for a real owner first.
            Libc.close(Sockets.OpenListener(address, port, reusePort: false, 1, out _));
        }

        int[] cpus = Cpus.Allowed();
        int count = Settings.Reactors > 0 ? Settings.Reactors : Math.Max(1, cpus.Length);
        var reactors = new Reactor[count];
        try
        {
            for (int i = 0; i < count; i++)
            {
                reactors[i] = new Reactor(this, Settings, i, cpus.Length > 0 ? cpus[i % cpus.Length] : -1);
                int fd = Sockets.OpenListener(address, port, reusePort: true, Settings.Backlog, out int bound);
                port = bound;
                reactors[i].Listen(fd);
            }
        }
        catch
        {
            foreach (Reactor? r in reactors)
            {
                r?.Release();
            }

            throw;
        }

        Port = port;
        _reactors = reactors;
        _stop.Reset();
        foreach (Reactor reactor in reactors)
        {
            reactor.Thread = new Thread(reactor.Run) { Name = $"enigma-r{reactor.Id}", IsBackground = true };
            reactor.Thread.Start();
        }

        return port;
    }

    /// <summary>Starts, prints the banner and blocks until SIGINT or SIGTERM.</summary>
    public void Listen(int port)
    {
        Start(port);
        PrintBanner();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        _stop.Wait();
        Stop();

        void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            _stop.Set();
        }
    }

    /// <summary>Starts and completes when <paramref name="cancellation"/> is cancelled or the app is stopped.</summary>
    public async Task ListenAsync(int port, CancellationToken cancellation = default)
    {
        Start(port);
        PrintBanner();
        var tcs = new TaskCompletionSource();
        using CancellationTokenRegistration reg = cancellation.Register(() => tcs.TrySetResult());
        await tcs.Task.ConfigureAwait(false);
        Stop();
    }

    public void Stop()
    {
        Reactor[] reactors = _reactors;
        if (reactors.Length == 0)
        {
            return;
        }

        _reactors = [];
        foreach (Reactor r in reactors)
        {
            r.RequestStop();
        }

        foreach (Reactor r in reactors)
        {
            r.Thread?.Join(TimeSpan.FromSeconds(2));
        }

        foreach (Reactor r in reactors)
        {
            r.Release();
        }

        _stop.Set();
    }

    public void Dispose() => Stop();

    private void PrintBanner()
    {
        if (!Settings.Log)
        {
            return;
        }

        var sb = new StringBuilder();
        string version = typeof(EnigmaApp).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        sb.AppendLine($"{Log.Bold("Enigma " + version)} listening on {Log.Cyan($"http://{Settings.Host}:{Port}")}");
        sb.AppendLine(Log.Dim($"  {(Development ? "development" : "production")} mode, {_reactors.Length} reactor(s)" +
                              (Development ? "; detailed error pages are ON (set ENIGMA_ENV=production to turn them off)" : "")));
        if (Development)
        {
            if (Routes.Count == 0)
            {
                sb.AppendLine(Log.Yellow("  no routes registered: every request will be a 404"));
            }

            int w = Routes.Count == 0 ? 0 : Routes.Max(r => r.Pattern.Length);
            foreach (RouteInfo r in Routes)
            {
                sb.AppendLine($"  {r.Method.ToString().ToUpperInvariant(),-7} {r.Pattern.PadRight(w)}  {Log.Dim(r.Location)}");
            }
        }

        Log.Info(sb.ToString().TrimEnd());
    }
}
