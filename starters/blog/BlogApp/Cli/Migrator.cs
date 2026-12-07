using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Enigma.Postgres;

namespace BlogApp;

public sealed class MigrationException(string message) : Exception(message);

/// <summary>
/// Plain SQL migrations. Files live in migrations/ as NNNN_name.up.sql and NNNN_name.down.sql.
/// Applied versions are recorded in schema_migrations together with a checksum of the file, so editing an
/// applied migration is detected. Each migration runs in one transaction with its bookkeeping row.
/// </summary>
public sealed partial class Migrator(PgPool db, string directory, TextWriter log)
{
    private const long LockKey = 727_274; // arbitrary: stops two instances migrating at once

    public sealed record Migration(string Version, string Name, string UpPath, string? DownPath, string Checksum)
    {
        public string Label => $"{Version}_{Name}";
    }

    [GeneratedRegex(@"^(\d{4})_([a-z0-9_]+)\.up\.sql$")]
    private static partial Regex UpFile();

    public List<Migration> Load()
    {
        if (!Directory.Exists(directory))
        {
            throw new MigrationException($"Migrations directory not found: {directory}. Set MIGRATIONS_DIR or run from the project folder.");
        }

        var list = new List<Migration>();
        foreach (string path in Directory.GetFiles(directory, "*.up.sql").Order())
        {
            Match m = UpFile().Match(Path.GetFileName(path));
            if (!m.Success)
            {
                throw new MigrationException($"'{Path.GetFileName(path)}' is not a valid migration name. Use NNNN_snake_case.up.sql, for example 0006_add_tags.up.sql.");
            }

            string down = Path.Combine(directory, $"{m.Groups[1].Value}_{m.Groups[2].Value}.down.sql");
            list.Add(new Migration(m.Groups[1].Value, m.Groups[2].Value, path, File.Exists(down) ? down : null, Checksum(path)));
        }

        for (int i = 1; i < list.Count; i++)
        {
            if (list[i].Version == list[i - 1].Version)
            {
                throw new MigrationException($"Two migrations share the version {list[i].Version}: {list[i - 1].Label} and {list[i].Label}.");
            }
        }

        return list;
    }

    private static string Checksum(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(path).Replace("\r\n", "\n")))).ToLowerInvariant();

    private Task EnsureTableAsync(IPgExecutor x) => x.ExecuteAsync(
        "create table if not exists schema_migrations (version text primary key, name text not null, checksum text not null, applied_at timestamptz not null default now())");

    private async Task<Dictionary<string, string>> AppliedAsync(IPgExecutor x) =>
        (await x.QueryAsync("select version, checksum from schema_migrations order by version", r => (Version: r.GetString("version"), Checksum: r.GetString("checksum"))))
        .ToDictionary(r => r.Version, r => r.Checksum);

    /// <summary>Applies every pending migration, in order. Returns how many ran.</summary>
    public async Task<int> UpAsync()
    {
        List<Migration> all = Load();
        await using PgSession session = await db.OpenSessionAsync();
        await session.ExecuteAsync("select pg_advisory_lock($1)", LockKey);
        try
        {
            await EnsureTableAsync(session);
            Dictionary<string, string> applied = await AppliedAsync(session);
            foreach (Migration m in all.Where(m => applied.TryGetValue(m.Version, out string? sum) && sum != m.Checksum))
            {
                throw new MigrationException(
                    $"Migration {m.Label} was changed after it was applied (checksum differs). Never edit an applied migration: revert your change and add a new migration instead.");
            }

            List<Migration> pending = all.Where(m => !applied.ContainsKey(m.Version)).ToList();
            if (pending.Count == 0)
            {
                log.WriteLine("Database is up to date.");
                return 0;
            }

            foreach (Migration m in pending)
            {
                log.Write($"  applying {m.Label} ... ");
                string sql = File.ReadAllText(m.UpPath);
                await RunAsync(session, m.UpPath, sql,
                    $"insert into schema_migrations (version, name, checksum) values ('{m.Version}', '{m.Name}', '{m.Checksum}');");
                log.WriteLine("done");
            }

            return pending.Count;
        }
        finally
        {
            await session.ExecuteAsync("select pg_advisory_unlock($1)", LockKey);
        }
    }

    /// <summary>Rolls back the last <paramref name="count"/> applied migrations using their .down.sql files.</summary>
    public async Task<int> DownAsync(int count)
    {
        List<Migration> all = Load();
        await using PgSession session = await db.OpenSessionAsync();
        await session.ExecuteAsync("select pg_advisory_lock($1)", LockKey);
        try
        {
            await EnsureTableAsync(session);
            Dictionary<string, string> applied = await AppliedAsync(session);
            List<Migration> toRevert = all.Where(m => applied.ContainsKey(m.Version)).OrderByDescending(m => m.Version).Take(count).ToList();
            if (toRevert.Count == 0)
            {
                log.WriteLine("Nothing to roll back.");
                return 0;
            }

            foreach (Migration m in toRevert)
            {
                if (m.DownPath == null)
                {
                    throw new MigrationException($"Migration {m.Label} has no down file. Create {m.Version}_{m.Name}.down.sql to make it reversible.");
                }

                log.Write($"  reverting {m.Label} ... ");
                await RunAsync(session, m.DownPath, File.ReadAllText(m.DownPath),
                    $"delete from schema_migrations where version = '{m.Version}';");
                log.WriteLine("done");
            }

            return toRevert.Count;
        }
        finally
        {
            await session.ExecuteAsync("select pg_advisory_unlock($1)", LockKey);
        }
    }

    // One simple-protocol message with several statements runs as a single transaction: the script and its bookkeeping row commit together or not at all.
    // Do not put BEGIN/COMMIT in a migration file; that would break this guarantee.
    private static async Task RunAsync(PgSession session, string path, string sql, string bookkeeping)
    {
        string script = sql.TrimEnd() + "\n;\n" + bookkeeping;
        try
        {
            await session.ExecuteScriptAsync(script);
        }
        catch (PgException ex)
        {
            string where = "";
            if (int.TryParse(ex.Position, out int pos) && pos > 0 && pos <= script.Length)
            {
                int line = script.Take(pos - 1).Count(c => c == '\n') + 1;
                where = $" at line {line}: {script.Split('\n')[line - 1].Trim()}";
            }

            throw new MigrationException($"{Path.GetFileName(path)} failed{where}\n  {ex.SqlState}: {ex.Message}" + (ex.Hint != null ? $"\n  hint: {ex.Hint}" : "") +
                                         "\n  The migration was rolled back; nothing was applied.");
        }
    }

    public async Task StatusAsync()
    {
        List<Migration> all = Load();
        await EnsureTableAsync(db);
        Dictionary<string, string> applied = await AppliedAsync(db);
        foreach (Migration m in all)
        {
            string state = !applied.TryGetValue(m.Version, out string? sum) ? "pending" : sum == m.Checksum ? "applied" : "MODIFIED";
            log.WriteLine($"  {state,-8} {m.Label}{(m.DownPath == null ? "  (no down file)" : "")}");
        }

        foreach (string missing in applied.Keys.Where(v => all.All(m => m.Version != v)))
        {
            log.WriteLine($"  MISSING  {missing} is applied but its file is gone");
        }
    }

    /// <summary>Creates the next numbered pair of migration files in <paramref name="dir"/>.</summary>
    public static string New(string dir, string name)
    {
        string slug = Regex.Replace(name.ToLowerInvariant().Trim(), "[^a-z0-9]+", "_").Trim('_');
        if (slug.Length == 0)
        {
            throw new MigrationException("Give the migration a name, for example: migrate new add_tags");
        }

        Directory.CreateDirectory(dir);
        int next = Directory.GetFiles(dir, "*.up.sql").Select(f => int.TryParse(Path.GetFileName(f)[..4], out int n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        string stem = Path.Combine(dir, $"{next:0000}_{slug}");
        File.WriteAllText(stem + ".up.sql", $"-- {slug}\n");
        File.WriteAllText(stem + ".down.sql", $"-- undo {slug}\n");
        return stem;
    }
}
