-- Only the SHA-256 of a token is stored, so a database leak does not leak working tokens.
create table email_verification_tokens (
    token_hash text primary key,
    user_id    uuid not null references users (id) on delete cascade,
    expires_at timestamptz not null,
    used_at    timestamptz,
    created_at timestamptz not null default now()
);

create index email_verification_tokens_user_idx on email_verification_tokens (user_id);

create table sessions (
    token_hash text primary key,
    user_id    uuid not null references users (id) on delete cascade,
    expires_at timestamptz not null,
    user_agent text,
    created_at timestamptz not null default now()
);

create index sessions_user_idx on sessions (user_id);
create index sessions_expires_idx on sessions (expires_at);
