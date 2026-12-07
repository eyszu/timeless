-- Accounts. Email is unique ignoring case; the password is stored as a PBKDF2 hash, never in clear.
create table users (
    id                uuid primary key default gen_random_uuid(),
    email             text not null,
    password_hash     text not null,
    display_name      text not null,
    email_verified_at timestamptz,
    created_at        timestamptz not null default now()
);

create unique index users_email_lower_key on users (lower(email));
