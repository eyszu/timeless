using Enigma.Postgres;

namespace BlogApp;

public static class Posts
{
    private const string SummaryCols =
        "p.id, p.slug, p.title, left(p.body, 280) as excerpt, p.status, p.author_id, u.display_name as author_name, p.published_at, p.created_at";

    private const string DetailCols =
        "p.id, p.slug, p.title, p.body, p.status, p.author_id, u.display_name as author_name, p.published_at, p.created_at, p.updated_at";

    private static PostSummary MapSummary(PgRow r) => new(r.GetGuid("id"), r.GetString("slug"), r.GetString("title"), r.GetString("excerpt"),
        r.GetString("status"), r.GetGuid("author_id"), r.GetString("author_name"), r.GetDateTimeOffsetOrNull("published_at"), r.GetDateTimeOffset("created_at"));

    private static Post MapPost(PgRow r) => new(r.GetGuid("id"), r.GetString("slug"), r.GetString("title"), r.GetString("body"),
        r.GetString("status"), r.GetGuid("author_id"), r.GetString("author_name"), r.GetDateTimeOffsetOrNull("published_at"),
        r.GetDateTimeOffset("created_at"), r.GetDateTimeOffset("updated_at"));

    /// <summary>The public list. The WHERE text is built only from fixed fragments; every value is a $n parameter.</summary>
    public static async Task<(List<PostSummary> Items, long Total)> ListPublishedAsync(IPgExecutor db, int page, int pageSize, string? search, Guid? authorId)
    {
        var where = new List<string> { "p.status = 'published'" };
        var args = new List<object?>();
        if (!string.IsNullOrWhiteSpace(search))
        {
            args.Add(search);
            where.Add($"to_tsvector('english', p.title || ' ' || p.body) @@ plainto_tsquery('english', ${args.Count})");
        }

        if (authorId != null)
        {
            args.Add(authorId.Value);
            where.Add($"p.author_id = ${args.Count}::uuid");
        }

        string w = string.Join(" and ", where);
        int n = args.Count;
        object?[] listArgs = [.. args, pageSize, (page - 1) * pageSize];

        // Two independent queries: run them at the same time on two pooled connections.
        Task<List<PostSummary>> items = db.QueryAsync(
            $"select {SummaryCols} from posts p join users u on u.id = p.author_id where {w} order by p.published_at desc, p.id desc limit ${n + 1} offset ${n + 2}",
            MapSummary, listArgs);
        Task<long> total = db.ScalarAsync<long>($"select count(*) from posts p where {w}", [.. args]);
        await Task.WhenAll(items, total);
        return (items.Result, total.Result);
    }

    public static Task<List<Post>> ListByAuthorAsync(IPgExecutor db, Guid authorId) =>
        db.QueryAsync($"select {DetailCols} from posts p join users u on u.id = p.author_id where p.author_id = $1 order by p.created_at desc", MapPost, authorId);

    public static Task<Post?> BySlugAsync(IPgExecutor db, string slug) =>
        db.QueryFirstOrDefaultAsync($"select {DetailCols} from posts p join users u on u.id = p.author_id where p.slug = $1", MapPost, slug);

    public static Task<Post?> ByIdAsync(IPgExecutor db, Guid id) =>
        db.QueryFirstOrDefaultAsync($"select {DetailCols} from posts p join users u on u.id = p.author_id where p.id = $1", MapPost, id);

    /// <summary>Inserts a post. Slugs are unique, so a taken slug gets a random suffix and is retried.</summary>
    public static async Task<Post> CreateAsync(IPgExecutor db, Guid authorId, string title, string body, string status)
    {
        string baseSlug = Slugs.From(title), slug = baseSlug;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Guid id = await db.ScalarAsync<Guid>(
                    "insert into posts (author_id, slug, title, body, status, published_at) values ($1, $2, $3, $4, $5::text, case when $5::text = 'published' then now() end) returning id",
                    authorId, slug, title, body, status);
                return (await ByIdAsync(db, id))!;
            }
            catch (PgException ex) when (ex.IsUniqueViolation && ex.ConstraintName == "posts_slug_key" && attempt < 5)
            {
                slug = Slugs.WithSuffix(baseSlug);
            }
        }
    }

    public static async Task<Post> UpdateAsync(IPgExecutor db, Guid id, string title, string body, string status)
    {
        await db.ExecuteAsync(
            "update posts set title = $2, body = $3, status = $4::text, published_at = case when $4::text = 'published' then coalesce(published_at, now()) else published_at end, updated_at = now() where id = $1",
            id, title, body, status);
        return (await ByIdAsync(db, id))!;
    }

    public static Task<int> DeleteAsync(IPgExecutor db, Guid id) => db.ExecuteAsync("delete from posts where id = $1", id);

    // ---- comments -----------------------------------------------------------------------------------------

    private static Comment MapComment(PgRow r) => new(r.GetGuid("id"), r.GetGuid("post_id"), r.GetGuid("author_id"), r.GetString("author_name"),
        r.GetString("body"), r.GetDateTimeOffset("created_at"));

    private const string CommentCols = "c.id, c.post_id, c.author_id, u.display_name as author_name, c.body, c.created_at";

    public static Task<List<Comment>> CommentsAsync(IPgExecutor db, Guid postId, int limit, int offset) =>
        db.QueryAsync($"select {CommentCols} from comments c join users u on u.id = c.author_id where c.post_id = $1 order by c.created_at, c.id limit $2 offset $3",
            MapComment, postId, limit, offset);

    public static async Task<Comment> AddCommentAsync(IPgExecutor db, Guid postId, Guid authorId, string body)
    {
        Guid id = await db.ScalarAsync<Guid>("insert into comments (post_id, author_id, body) values ($1, $2, $3) returning id", postId, authorId, body);
        return (await db.QueryFirstOrDefaultAsync($"select {CommentCols} from comments c join users u on u.id = c.author_id where c.id = $1", MapComment, id))!;
    }

    public static Task<Comment?> CommentByIdAsync(IPgExecutor db, Guid id) =>
        db.QueryFirstOrDefaultAsync($"select {CommentCols} from comments c join users u on u.id = c.author_id where c.id = $1", MapComment, id);

    public static Task<int> DeleteCommentAsync(IPgExecutor db, Guid id) => db.ExecuteAsync("delete from comments where id = $1", id);
}
