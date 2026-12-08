namespace BlogApp;

/// <summary>
/// Loads a .env file into the process environment. It looks in the current directory and then up to 4 parent
/// directories (so it works from BlogApp/ or from the project root). Real environment variables always win.
/// Supports KEY=value, "quoted values", 'single quotes', `export KEY=value`, full-line and trailing # comments.
/// </summary>
public static class DotEnv
{
    public static string? Load()
    {
        string? dir = Directory.GetCurrentDirectory();
        for (int i = 0; i < 5 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            string file = Path.Combine(dir, ".env");
            if (File.Exists(file))
            {
                Apply(File.ReadAllLines(file));
                return file;
            }
        }

        return null;
    }

    public static void Apply(IEnumerable<string> lines)
    {
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') { continue; }
            if (line.StartsWith("export ", StringComparison.Ordinal)) { line = line[7..].TrimStart(); }
            int eq = line.IndexOf('=');
            if (eq <= 0) { continue; }

            string key = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value.IndexOf(value[0], 1) is int end and > 0)
            {
                value = value[1..end];
            }
            else
            {
                int hash = value.IndexOf(" #", StringComparison.Ordinal);
                if (hash >= 0) { value = value[..hash].TrimEnd(); }
                else if (value.StartsWith('#')) { value = ""; }
            }

            if (Environment.GetEnvironmentVariable(key) == null) { Environment.SetEnvironmentVariable(key, value); }
        }
    }
}
