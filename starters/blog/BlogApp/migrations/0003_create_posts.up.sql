create table posts (
    id           uuid primary key default gen_random_uuid(),
    author_id    uuid not null references users (id) on delete cascade,
    slug         text not null,
    title        text not null,
    body         text not null,
    status       text not null default 'draft' check (status in ('draft', 'published')),
    published_at timestamptz,
    created_at   timestamptz not null default now(),
    updated_at   timestamptz not null default now(),
    constraint posts_slug_key unique (slug),
    constraint posts_published_has_date check (status <> 'published' or published_at is not null)
);

-- The public list: newest published first.
create index posts_published_idx on posts (published_at desc, id desc) where status = 'published';
create index posts_author_idx on posts (author_id, created_at desc);
