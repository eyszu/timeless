using System.Runtime.CompilerServices;
using System.Text;
using Enigma.Routing;

namespace Enigma;

/// <summary>
/// Collects middleware and routes in registration order. <see cref="EnigmaApp"/> is a router that also runs a server;
/// create extra routers with <c>new Router()</c> or <see cref="Group"/> and attach them with <see cref="Mount"/>.
/// </summary>
public class Router
{
    internal sealed class MwReg(Middleware fn, string prefix, string file, int line)
    {
        public Middleware Fn = fn;
        public string Prefix = prefix;
        public string File = file;
        public int Line = line;
    }

    internal sealed class RouteReg(RouteInfo info)
    {
        public RouteInfo Info = info;
    }

    internal sealed class MountReg(string prefix, Router router)
    {
        public string Prefix = prefix;
        public Router Router = router;
    }

    internal readonly List<object> Regs = [];

    private static Handler Sync(Action<Request, Response> action) => (rq, rs) =>
    {
        action(rq, rs);
        return default;
    };

    private static string Where(string file, int line) => file.Length == 0 ? "unknown location" : $"{Path.GetFileName(file)}:{line}";

    internal static string NormalizePrefix(string prefix, string where)
    {
        if (prefix.Length == 0 || prefix == "/")
        {
            return "";
        }

        if (prefix[0] != '/')
        {
            throw new RouteException($"The prefix '{prefix}' must start with '/' ({where}).");
        }

        return prefix.TrimEnd('/');
    }

    /// <summary>Runs <paramref name="middleware"/> for every request that reaches this point in the registration order.</summary>
    public Router Use(Middleware middleware, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Regs.Add(new MwReg(middleware, "", file, line));
        return this;
    }

    /// <summary>Runs <paramref name="middleware"/> for paths under <paramref name="prefix"/>.</summary>
    public Router Use(string prefix, Middleware middleware, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        string p = NormalizePrefix(prefix, "Use() at " + Where(file, line));
        if (p.IndexOfAny([':', '{', '*']) >= 0)
        {
            throw new RouteException($"Use(\"{prefix}\") at {Where(file, line)}: middleware prefixes must be literal paths, without parameters.");
        }

        Regs.Add(new MwReg(middleware, p, file, line));
        return this;
    }

    /// <summary>Builds a sub-router, mounts it under <paramref name="prefix"/> and returns it.</summary>
    public Router Group(string prefix, Action<Router> configure, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var router = new Router();
        configure(router);
        Mount(prefix, router, file, line);
        return router;
    }

    /// <summary>Mounts a router under a path prefix. Middleware registered on the router only affects its own routes.</summary>
    public Router Mount(string prefix, Router router, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (ReferenceEquals(router, this))
        {
            throw new RouteException($"A router cannot be mounted on itself ({Where(file, line)}).");
        }

        Regs.Add(new MountReg(NormalizePrefix(prefix, "Mount() at " + Where(file, line)), router));
        return this;
    }

    private RouteInfo Add(Method method, string pattern, Middleware[] before, Handler handler, string file, int line)
    {
        string where = $"registered at {Where(file, line)}";
        ArgumentNullException.ThrowIfNull(handler);
        (string[] names, _) = RouteTable.ParsePattern(pattern, where);
        var info = new RouteInfo(method, pattern, names, file, line);
        var own = new List<Layer>();
        foreach (Middleware m in before)
        {
            own.Add(new Layer(m, "route middleware", file, line));
        }

        own.Add(new Layer((rq, rs, _) => handler(rq, rs), "handler", file, line));
        info.Own = [.. own];
        Regs.Add(new RouteReg(info));
        return info;
    }

    /// <summary>Registers a GET route.</summary>
    public RouteInfo Get(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Get, pattern, [], handler, file, line);

    public RouteInfo Get(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Get, pattern, [], Sync(handler), file, line);

    public RouteInfo Get(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Get, pattern, [before], handler, file, line);

    public RouteInfo Get(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Get, pattern, [before1, before2], handler, file, line);

    /// <summary>Registers a POST route.</summary>
    public RouteInfo Post(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Post, pattern, [], handler, file, line);

    public RouteInfo Post(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Post, pattern, [], Sync(handler), file, line);

    public RouteInfo Post(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Post, pattern, [before], handler, file, line);

    public RouteInfo Post(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Post, pattern, [before1, before2], handler, file, line);

    /// <summary>Registers a PUT route.</summary>
    public RouteInfo Put(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Put, pattern, [], handler, file, line);

    public RouteInfo Put(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Put, pattern, [], Sync(handler), file, line);

    public RouteInfo Put(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Put, pattern, [before], handler, file, line);

    public RouteInfo Put(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Put, pattern, [before1, before2], handler, file, line);

    /// <summary>Registers a DELETE route.</summary>
    public RouteInfo Delete(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Delete, pattern, [], handler, file, line);

    public RouteInfo Delete(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Delete, pattern, [], Sync(handler), file, line);

    public RouteInfo Delete(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Delete, pattern, [before], handler, file, line);

    public RouteInfo Delete(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Delete, pattern, [before1, before2], handler, file, line);

    /// <summary>Registers a PATCH route.</summary>
    public RouteInfo Patch(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Patch, pattern, [], handler, file, line);

    public RouteInfo Patch(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Patch, pattern, [], Sync(handler), file, line);

    public RouteInfo Patch(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Patch, pattern, [before], handler, file, line);

    public RouteInfo Patch(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Patch, pattern, [before1, before2], handler, file, line);

    /// <summary>Registers a HEAD route.</summary>
    public RouteInfo Head(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Head, pattern, [], handler, file, line);

    public RouteInfo Head(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Head, pattern, [], Sync(handler), file, line);

    public RouteInfo Head(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Head, pattern, [before], handler, file, line);

    public RouteInfo Head(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Head, pattern, [before1, before2], handler, file, line);

    /// <summary>Registers a OPTIONS route.</summary>
    public RouteInfo Options(string pattern, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Options, pattern, [], handler, file, line);

    public RouteInfo Options(string pattern, Action<Request, Response> handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Options, pattern, [], Sync(handler), file, line);

    public RouteInfo Options(string pattern, Middleware before, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Options, pattern, [before], handler, file, line);

    public RouteInfo Options(string pattern, Middleware before1, Middleware before2, Handler handler, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Add(Method.Options, pattern, [before1, before2], handler, file, line);
}
