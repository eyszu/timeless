using Enigma;
using Enigma.Postgres;

namespace BlogApp;

public sealed record PostBody(string? Title, string? Body, string? Status);
public sealed record CommentBody(string? Body);

public static class PostsApi
{
    private static readonly string[] Statuses = ["draft", "published"];

    public static void Map(Router r, PgPool db)
    {
        // Drafts are only visible to their author. Everyone else gets a plain 404 so drafts can't be discovered.
        async Task<Post> Visible(Request req, string slug)
        {
            Post? p = await Posts.BySlugAsync(db, slug);
            if (p == null || (p.Status != "published" && req.Get<AuthUser>("user")?.Id != p.AuthorId))
            {
                throw new ApiException(404, "not_found", "Post not found.");
            }

            return p;
        }

        async Task<Post> Owned(AuthUser me, Guid id)
        {
            Post? p = await Posts.ByIdAsync(db, id);
            if (p == null || (p.AuthorId != me.Id && p.Status != "published")) { throw new ApiException(404, "not_found", "Post not found."); }
            if (p.AuthorId != me.Id) { throw new ApiException(403, "forbidden", "Only the author can change this post."); }
            return p;
        }

        r.Get("/api/posts", async (req, res) =>
        {
            int page = Math.Max(1, req.Query("page", 1));
            int size = Math.Clamp(req.Query("pageSize", 10), 1, 50);
            Guid? author = Guid.TryParse(req.Query("author"), out Guid a) ? a : null;
            var (items, total) = await Posts.ListPublishedAsync(db, page, size, req.Query("q"), author);
            await res.Json(new { items, page, pageSize = size, total, totalPages = (int)Math.Ceiling(total / (double)size) });
        });

        r.Get("/api/me/posts", async (req, res) =>
        {
            AuthUser me = Auth.Require(req);
            await res.Json(new { items = await Posts.ListByAuthorAsync(db, me.Id) });
        });

        r.Get("/api/posts/:slug", async (req, res) =>
        {
            Post post = await Visible(req, req.Param("slug")!);
            await res.Json(post);
        });

        r.Post("/api/posts", async (req, res) =>
        {
            AuthUser me = Auth.RequireVerified(req);
            var (title, body, status) = Validate(req.Json<PostBody>());
            Post p = await Posts.CreateAsync(db, me.Id, title, body, status);
            res.Header("Location", $"/api/posts/{p.Slug}");
            await res.Status(201).Json(p);
        });

        r.Put("/api/posts/:id", async (req, res) =>
        {
            AuthUser me = Auth.RequireVerified(req);
            Post existing = await Owned(me, req.Param<Guid>("id"));
            var b = req.Json<PostBody>();
            var (title, body, status) = Validate(b with { Status = b.Status ?? existing.Status });
            await res.Json(await Posts.UpdateAsync(db, existing.Id, title, body, status));
        });

        r.Delete("/api/posts/:id", async (req, res) =>
        {
            AuthUser me = Auth.RequireVerified(req);
            Post existing = await Owned(me, req.Param<Guid>("id"));
            await Posts.DeleteAsync(db, existing.Id);
            await res.Status(204).End();
        });

        // ---- comments ----
        r.Get("/api/posts/:slug/comments", async (req, res) =>
        {
            Post post = await Visible(req, req.Param("slug")!);
            int size = Math.Clamp(req.Query("pageSize", 50), 1, 100);
            int page = Math.Max(1, req.Query("page", 1));
            await res.Json(new { items = await Posts.CommentsAsync(db, post.Id, size, (page - 1) * size), page, pageSize = size });
        });

        r.Post("/api/posts/:slug/comments", async (req, res) =>
        {
            AuthUser me = Auth.RequireVerified(req);
            Post post = await Visible(req, req.Param("slug")!);
            var v = new Validator();
            string text = v.Text("body", req.Json<CommentBody>().Body, 1, 2000, "Comment");
            v.ThrowIfInvalid();
            await res.Status(201).Json(await Posts.AddCommentAsync(db, post.Id, me.Id, text));
        });

        r.Delete("/api/comments/:id", async (req, res) =>
        {
            AuthUser me = Auth.Require(req);
            Comment c = await Posts.CommentByIdAsync(db, req.Param<Guid>("id")) ?? throw new ApiException(404, "not_found", "Comment not found.");
            if (c.AuthorId != me.Id)
            {
                // the post's author may also remove comments on their own post
                Post? post = await Posts.ByIdAsync(db, c.PostId);
                if (post?.AuthorId != me.Id) { throw new ApiException(403, "forbidden", "You can't delete this comment."); }
            }

            await Posts.DeleteCommentAsync(db, c.Id);
            await res.Status(204).End();
        });
    }

    private static (string Title, string Body, string Status) Validate(PostBody b)
    {
        var v = new Validator();
        string title = v.Text("title", b.Title, 3, 200, "Title");
        string body = v.Text("body", b.Body, 1, 100_000, "Body");
        string status = b.Status ?? "draft";
        v.OneOf("status", status, Statuses);
        v.ThrowIfInvalid();
        return (title, body, status);
    }
}
