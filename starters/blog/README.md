# Timeless

A small blog built on the [Enigma](https://github.com/eyszu/enigma) web framework: PostgreSQL with **no ORM** (plain SQL through the async `Enigma.Postgres` driver), email verification, SQL migrations, a REST API, a tiny vanilla-JS front end and a Node.js end-to-end test suite.

## Run it

```bash
docker compose up -d                      # or use any Postgres; create a database called "blog"
cd BlogApp
dotnet run -c Release                     # migrates on start in development; http://localhost:3000
```

Settings are read from environment variables, and from a `.env` file if there is one (`cp .env.example .env`). The app looks in the current directory and up to four parents, so `BlogApp/` or the project root both work, and the console says which file it loaded. Real environment variables win over `.env`. Remember `BASE_URL` if you change `PORT`: it is used for the links in emails.

Register in the browser. The verification email is **printed in the console** (look for `[email] to=...` and the `/verify?token=...` link). Open the link, sign in, write.

To send real email, set `SMTP_HOST` (and `SMTP_PORT`, `SMTP_USER`, `SMTP_PASSWORD`, `EMAIL_FROM`); see `.env.example`. Nothing else changes.

## Tests

```bash
cd BlogApp && dotnet build -c Release     # the tests run the built app
cd ../e2e && npm install && npm test
```

The tests create a random database per file, run the migrations through the real CLI, start the real app as a child process and talk to it over HTTP with `fetch`. They read verification links from the app's console, like a developer would. One test starts a tiny SMTP server to prove real sending works. Needs Postgres reachable at `PG_ADMIN_URL` (default `postgres://postgres:postgres@localhost:5432/postgres`) and Node 20+.

## Migrations

Plain SQL files in `BlogApp/migrations`: `0001_name.up.sql` and `0001_name.down.sql`.

```bash
dotnet BlogApp.dll migrate status
dotnet BlogApp.dll migrate up
dotnet BlogApp.dll migrate down [n]       # roll back n (default 1)
dotnet BlogApp.dll migrate new add_tags   # creates the numbered pair in ./migrations
```

Each migration runs in one transaction together with its bookkeeping row. A failing one rolls back and the error names the file, line and SQLSTATE. Applied files are checksummed, so editing one afterwards is refused. A Postgres advisory lock stops two instances migrating at once. In production set `MIGRATE_ON_START=false` and run `migrate up` as a deploy step.

## REST API

JSON in and out. Errors look like `{ "error": true, "status": 422, "code": "validation_failed", "message": "...", "fields": { "email": "..." }, "requestId": "..." }`.
Send `Authorization: Bearer <token>` (the browser uses the `sid` HttpOnly cookie).

| Method | Path | Notes |
|---|---|---|
| POST | `/api/auth/register` | `{email, password, displayName}` → 201; 409 `email_taken`; sends the verification email |
| POST | `/api/auth/verify` | `{token}` → 200; 400 `token_invalid`; 410 `token_expired` |
| GET | `/verify?token=` | The link in the email (HTML page) |
| POST | `/api/auth/resend-verification` | `{email}` → always 202 |
| POST | `/api/auth/login` | → `{token, expiresAt, user}`; 401 wrong credentials; 403 `email_not_verified` |
| POST | `/api/auth/logout` | 204 |
| GET | `/api/auth/me` | current user |
| GET | `/api/posts?page&pageSize&q&author` | published posts; `q` is full text search |
| GET | `/api/posts/:slug` | drafts are visible to their author only (others get 404) |
| GET | `/api/me/posts` | all my posts incl. drafts |
| POST | `/api/posts` | `{title, body, status: draft\|published}` → 201 + `Location` |
| PUT | `/api/posts/:id` | author only |
| DELETE | `/api/posts/:id` | author only; comments are deleted with it |
| GET/POST | `/api/posts/:slug/comments` | posting needs a verified account |
| DELETE | `/api/comments/:id` | the comment's author or the post's author |
| GET | `/health` | checks the database |

## Layout

```
BlogApp/
  Program.cs        composition: services, middleware, routes
  Config.cs         environment variables
  Api/              HTTP handlers (AuthApi, PostsApi), rate limiter, auth middleware
  Data/             all SQL, one static class per area (Users, Posts)
  Services/         password hashing, tokens, email (console/SMTP + queue), validation
  Cli/Migrator.cs   migration runner
  migrations/       *.up.sql / *.down.sql
  views/            Blink templates for the server-rendered pages (/verify, 404)
  wwwroot/          the front end (no build step)
e2e/                Node.js tests (node:test, no framework)
```

## Design notes and limits

- Passwords: PBKDF2-SHA256, 600,000 iterations (tests use 1,000 for speed), run on the thread pool so reactors never block.
- Verification, and session tokens are random 256-bit values; only their SHA-256 is stored.
- Emails go through an in-memory queue with retries (1s, 5s, 20s), so a slow mail server never slows a request. If the process dies, unsent mail is lost; use an outbox table if that matters to you.
- The rate limiter is in memory (one instance). Registration returns 409 for a taken email, which reveals that an account exists; that is a usability choice you may want to reverse.
- `SmtpClient` is used for SMTP: STARTTLS works, implicit TLS (port 465) does not.
- `Enigma.Postgres` supports SCRAM-SHA-256 only (the default in Postgres 14+), no prepared-statement cache, no COPY, no LISTEN/NOTIFY.
