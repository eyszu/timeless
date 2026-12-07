namespace BlogApp;

public sealed record User(Guid Id, string Email, string DisplayName, DateTimeOffset? EmailVerifiedAt, DateTimeOffset CreatedAt);

public sealed record UserCredentials(User User, string PasswordHash);

public sealed record PostSummary(Guid Id, string Slug, string Title, string Excerpt, string Status, Guid AuthorId, string AuthorName,
    DateTimeOffset? PublishedAt, DateTimeOffset CreatedAt);

public sealed record Post(Guid Id, string Slug, string Title, string Body, string Status, Guid AuthorId, string AuthorName,
    DateTimeOffset? PublishedAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record Comment(Guid Id, Guid PostId, Guid AuthorId, string AuthorName, string Body, DateTimeOffset CreatedAt);

public sealed record AuthUser(Guid Id, string Email, string DisplayName, DateTimeOffset? EmailVerifiedAt);

public enum VerifyResult { Ok, Invalid, Expired }
