using Enigma;

namespace Blink;

/// <summary>
/// <code>
/// app.UseBlink("views");
/// app.Get("/", (req, res) => res.Render("home", new { title = "Hello" }));
/// </code>
/// Everything stored with <c>req.Set("user", u)</c> is visible in templates, and so is <c>request</c> (path, method, ...).
/// </summary>
public static class BlinkEnigma
{
    private static BlinkEngine? _engine;

    /// <summary>The engine created by <see cref="UseBlink"/>. Add filters and globals to it.</summary>
    public static BlinkEngine Engine => _engine ?? throw new InvalidOperationException("Call app.UseBlink(\"views\") before res.Render(...).");

    /// <summary>
    /// Sets up templates from a directory. In development (the default; ENIGMA_ENV=production turns it off) templates reload when
    /// edited and a typo in a variable is an error with a hint. In production templates are cached and missing variables print nothing.
    /// </summary>
    public static BlinkEngine UseBlink(this EnigmaApp app, string viewsDirectory = "views", Action<BlinkEngine>? configure = null)
    {
        bool dev = app.Settings.Development ?? !string.Equals(Environment.GetEnvironmentVariable("ENIGMA_ENV"), "production", StringComparison.OrdinalIgnoreCase);
        string dir = Path.IsPathRooted(viewsDirectory) ? viewsDirectory : Path.Combine(Directory.GetCurrentDirectory(), viewsDirectory);
        if (!Directory.Exists(dir) && Path.Combine(AppContext.BaseDirectory, viewsDirectory) is { } alt && Directory.Exists(alt)) { dir = alt; }
        var engine = new BlinkEngine(dir, new BlinkOptions { AutoReload = dev, StrictUndefined = dev });
        configure?.Invoke(engine);
        _engine = engine;
        return engine;
    }

    /// <summary>Uses an engine you built yourself.</summary>
    public static void UseBlink(this EnigmaApp app, BlinkEngine engine) => _engine = engine;

    /// <summary>Renders a view and sends it as text/html. Chain a status first: <c>res.Status(404).Render("404")</c>.</summary>
    public static ValueTask Render(this Response res, string view, object? model = null)
    {
        BlinkEngine engine = Engine;
        Request req = res.Request;
        IDictionary<string, object?> locals = req.Items;
        string html;
        try
        {
            if (!locals.ContainsKey("request")) { locals = new Dictionary<string, object?>(locals) { ["request"] = req }; }
            html = engine.Render(view, model, locals);
        }
        catch (BlinkException ex)
        {
            // The one-line summary is the error; the full message (snippet + hint) shows up under "Caused by" on Enigma's error page.
            throw new HttpException(500, ex.Summary, ex);
        }

        return res.Html(html);
    }
}
