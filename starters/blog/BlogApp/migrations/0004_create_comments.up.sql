create table comments (
    id         uuid primary key default gen_random_uuid(),
    post_id    uuid not null references posts (id) on delete cascade,
    author_id  uuid not null references users (id) on delete cascade,
    body       text not null,
    created_at timestamptz not null default now()
);

create index comments_post_idx on comments (post_id, created_at);
