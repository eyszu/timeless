-- Full text search over title and body. The query in Data/Posts.cs uses this exact expression so the index is used.
create index posts_search_idx on posts using gin (to_tsvector('english', title || ' ' || body));
