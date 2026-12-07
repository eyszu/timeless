namespace Enigma;

/// <summary>Calls the next layer of the pipeline. Await it to run code after the rest of the pipeline.</summary>
public delegate ValueTask Next();

/// <summary>Express-style middleware: <c>async (req, res, next) =&gt; { ...; await next(); ... }</c>.</summary>
public delegate ValueTask Middleware(Request req, Response res, Next next);

/// <summary>The last layer of a route.</summary>
public delegate ValueTask Handler(Request req, Response res);

/// <summary>Turns an exception into a response. Keep it synchronous.</summary>
public delegate void ErrorHandler(Exception error, Request req, Response res);

/// <summary>HTTP request methods Enigma can route.</summary>
public enum Method : byte
{
    Get = 0,
    Post = 1,
    Put = 2,
    Delete = 3,
    Patch = 4,
    Head = 5,
    Options = 6,
    Other = 7,
}
