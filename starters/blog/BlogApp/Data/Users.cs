using Enigma.Postgres;

namespace BlogApp;

/// <summary>All SQL for accounts, sessions and verification tokens. Values always travel as $n parameters.</summary>
public static class Users
{
    private const string Cols = "id, email, display_name, email_verified_at, created_at";

    private static User MapUser(PgRow r) => new(r.GetGuid("id"), r.GetString("email"), r.GetString("display_name"),
        r.GetDateTimeOffsetOrNull("email_verified_at"), r.GetDateTimeOffset("created_at"));

    public static Task<User> CreateAsync(IPgExecutor db, string email, string passwordHash, string displayName) =>
        db.QueryFirstOrDefaultAsync($"insert into users (email, password_hash, display_name) values ($1, $2, $3) returning {Cols}", MapUser, email, passwordHash, displayName)!;

    public static Task<UserCredentials?> FindByEmailAsync(IPgExecutor db, string email) =>
        db.QueryFirstOrDefaultAsync($"select {Cols}, password_hash from users where lower(email) = lower($1)",
            r => new UserCredentials(MapUser(r), r.GetString("password_hash")), email);

    // ---- email verification -------------------------------------------------------------------------------

    /// <summary>Stores a new token and invalidates the user's older unused ones.</summary>
    public static async Task CreateVerificationTokenAsync(PgPool db, Guid userId, string tokenHash, DateTimeOffset expiresAt)
    {
        await using PgTransaction tx = await db.BeginTransactionAsync();
        await tx.ExecuteAsync("delete from email_verification_tokens where user_id = $1 and used_at is null", userId);
        await tx.ExecuteAsync("insert into email_verification_tokens (token_hash, user_id, expires_at) values ($1, $2, $3)", tokenHash, userId, expiresAt);
        await tx.CommitAsync();
    }

    public static async Task<VerifyResult> ConsumeVerificationTokenAsync(PgPool db, string tokenHash)
    {
        await using PgTransaction tx = await db.BeginTransactionAsync();
        // for update: two clicks on the same link at once cannot both succeed
        var row = await tx.QueryFirstOrDefaultAsync(
            "select user_id, expires_at, used_at from email_verification_tokens where token_hash = $1 for update",
            r => (UserId: r.GetGuid("user_id"), Expires: r.GetDateTimeOffset("expires_at"), Used: r.GetDateTimeOffsetOrNull("used_at")), tokenHash);
        if (row == default || row.Used != null)
        {
            return VerifyResult.Invalid;
        }

        if (row.Expires < DateTimeOffset.UtcNow)
        {
            return VerifyResult.Expired;
        }

        await tx.ExecuteAsync("update email_verification_tokens set used_at = now() where token_hash = $1", tokenHash);
        await tx.ExecuteAsync("update users set email_verified_at = coalesce(email_verified_at, now()) where id = $1", row.UserId);
        await tx.CommitAsync();
        return VerifyResult.Ok;
    }

    // ---- sessions -----------------------------------------------------------------------------------------

    public static async Task CreateSessionAsync(IPgExecutor db, string tokenHash, Guid userId, DateTimeOffset expiresAt, string? userAgent)
    {
        await db.ExecuteAsync("insert into sessions (token_hash, user_id, expires_at, user_agent) values ($1, $2, $3, $4)",
            tokenHash, userId, expiresAt, userAgent is { Length: > 300 } ? userAgent[..300] : userAgent);
        await db.ExecuteAsync("delete from sessions where expires_at < now()"); // housekeeping
    }

    public static Task<AuthUser?> FindBySessionAsync(IPgExecutor db, string tokenHash) =>
        db.QueryFirstOrDefaultAsync(
            "select u.id, u.email, u.display_name, u.email_verified_at from sessions s join users u on u.id = s.user_id where s.token_hash = $1 and s.expires_at > now()",
            r => new AuthUser(r.GetGuid("id"), r.GetString("email"), r.GetString("display_name"), r.GetDateTimeOffsetOrNull("email_verified_at")), tokenHash);

    public static Task DeleteSessionAsync(IPgExecutor db, string tokenHash) =>
        db.ExecuteAsync("delete from sessions where token_hash = $1", tokenHash);
}
