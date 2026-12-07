using System.Net;
using Enigma;
using Enigma.Postgres;

namespace BlogApp;

public sealed record RegisterBody(string? Email, string? Password, string? DisplayName);
public sealed record LoginBody(string? Email, string? Password);
public sealed record TokenBody(string? Token);
public sealed record EmailBody(string? Email);

public static class AuthApi
{
    public static void Map(Router r, PgPool db, AppConfig cfg, PasswordHasher hasher, EmailQueue mail, RateLimiter limiter)
    {
        var ttl = cfg.VerifyTokenTtl;

        async Task SendVerification(User user)
        {
            string token = Tokens.New();
            await Users.CreateVerificationTokenAsync(db, user.Id, Tokens.Hash(token), DateTimeOffset.UtcNow + ttl);
            string link = $"{cfg.BaseUrl.TrimEnd('/')}/verify?token={token}";
            mail.Enqueue(Emails.Verification(user.Email, user.DisplayName, link, ttl));
        }

        r.Post("/api/auth/register", limiter.For("auth"), async (req, res) =>
        {
            var b = req.Json<RegisterBody>();
            var v = new Validator();
            string email = v.Email("email", b.Email);
            string password = v.Password("password", b.Password);
            string name = v.Text("displayName", b.DisplayName, 2, 50, "Display name");
            v.ThrowIfInvalid();

            string hash = await hasher.HashAsync(password);
            User user;
            try { user = await Users.CreateAsync(db, email, hash, name); }
            catch (PgException ex) when (ex.IsUniqueViolation)
            {
                throw new ApiException(409, "email_taken", "An account with this email already exists.");
            }

            await SendVerification(user);
            await res.Status(201).Json(new { user, message = "Account created. Check your email for the verification link." });
        });

        r.Post("/api/auth/verify", limiter.For("auth"), async (req, res) =>
        {
            string token = req.Json<TokenBody>().Token ?? "";
            await Respond(res, await Users.ConsumeVerificationTokenAsync(db, Tokens.Hash(token)));
        });

        // The link in the email lands here. It returns a small HTML page.
        r.Get("/verify", limiter.For("auth"), async (req, res) =>
        {
            string token = req.Query("token") ?? "";
            VerifyResult result = await Users.ConsumeVerificationTokenAsync(db, Tokens.Hash(token));
            (int status, string title, string text) = result switch
            {
                VerifyResult.Ok => (200, "Email verified", "Your email is verified. You can sign in now."),
                VerifyResult.Expired => (410, "Link expired", "This link has expired. Sign in and request a new one."),
                _ => (400, "Invalid link", "This link is invalid or was already used."),
            };
            res.Status(status);
            await res.Html($"<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>{title}</title><link rel=stylesheet href=/style.css><main class=card><h1>{title}</h1><p>{WebUtility.HtmlEncode(text)}</p><p><a href='/#/login'>Go to sign in</a></p></main>");
        });

        r.Post("/api/auth/resend-verification", limiter.For("auth"), async (req, res) =>
        {
            var v = new Validator();
            string email = v.Email("email", req.Json<EmailBody>().Email);
            v.ThrowIfInvalid();
            UserCredentials? c = await Users.FindByEmailAsync(db, email);
            if (c != null && c.User.EmailVerifiedAt == null) { await SendVerification(c.User); }
            // Same answer whether or not the account exists, so this endpoint can't be used to find accounts.
            await res.Status(202).Json(new { message = "If that account exists and is not verified, a new link was sent." });
        });

        r.Post("/api/auth/login", limiter.For("auth"), async (req, res) =>
        {
            var b = req.Json<LoginBody>();
            var v = new Validator();
            string email = v.Email("email", b.Email);
            v.ThrowIfInvalid();

            UserCredentials? c = await Users.FindByEmailAsync(db, email);
            // Always run the hash (a dummy one for unknown emails) so timing doesn't reveal which emails exist.
            bool ok = await hasher.VerifyAsync(b.Password ?? "", c?.PasswordHash);
            if (!ok || c == null) { throw new ApiException(401, "invalid_credentials", "Wrong email or password."); }
            if (c.User.EmailVerifiedAt == null) { throw new ApiException(403, "email_not_verified", "Verify your email address before signing in."); }

            string token = Tokens.New();
            var expires = DateTimeOffset.UtcNow.Add(cfg.SessionTtl);
            await Users.CreateSessionAsync(db, Tokens.Hash(token), c.User.Id, expires, req.Header("User-Agent"));
            res.Cookie(Auth.Cookie, token, new CookieOptions { MaxAge = cfg.SessionTtl, Secure = cfg.IsHttps, SameSite = "Lax" });
            await res.Json(new { token, expiresAt = expires, user = c.User });
        });

        r.Post("/api/auth/logout", async (req, res) =>
        {
            string? token = Auth.TokenFrom(req);
            if (token != null) { await Users.DeleteSessionAsync(db, Tokens.Hash(token)); }
            res.ClearCookie(Auth.Cookie);
            await res.Status(204).End();
        });

        r.Get("/api/auth/me", (req, res) => res.Json(new { user = Auth.Require(req) }));
    }

    private static ValueTask Respond(Response res, VerifyResult result) => result switch
    {
        VerifyResult.Ok => res.Json(new { verified = true }),
        VerifyResult.Expired => throw new ApiException(410, "token_expired", "This verification link has expired."),
        _ => throw new ApiException(400, "token_invalid", "This verification link is invalid or was already used."),
    };
}
