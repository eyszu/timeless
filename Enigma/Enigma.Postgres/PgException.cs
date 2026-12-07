namespace Enigma.Postgres;

/// <summary>An error reported by the PostgreSQL server.</summary>
public sealed class PgException : Exception
{
    internal PgException(string message, string sqlState, string? detail, string? hint, string? constraint, string? table, string? column, string? position)
        : base(message)
    {
        SqlState = sqlState;
        Detail = detail;
        Hint = hint;
        ConstraintName = constraint;
        TableName = table;
        ColumnName = column;
        Position = position;
    }

    /// <summary>The five character SQLSTATE, for example 23505.</summary>
    public string SqlState { get; }

    public string? Detail { get; }

    public string? Hint { get; }

    public string? ConstraintName { get; }

    public string? TableName { get; }

    public string? ColumnName { get; }

    /// <summary>1-based character offset of the error in the query text, if the server gave one.</summary>
    public string? Position { get; }

    public bool IsUniqueViolation => SqlState == "23505";

    public bool IsForeignKeyViolation => SqlState == "23503";

    public bool IsNotNullViolation => SqlState == "23502";

    public bool IsCheckViolation => SqlState == "23514";

    public override string ToString()
    {
        string s = $"{GetType().Name} {SqlState}: {Message}";
        if (Detail != null)
        {
            s += $"\n  detail: {Detail}";
        }

        if (Hint != null)
        {
            s += $"\n  hint: {Hint}";
        }

        if (ConstraintName != null)
        {
            s += $"\n  constraint: {ConstraintName}";
        }

        return s + (StackTrace == null ? "" : "\n" + StackTrace);
    }
}

/// <summary>The connection broke or the server sent something unexpected. The connection is discarded.</summary>
public sealed class PgProtocolException : Exception
{
    public PgProtocolException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
