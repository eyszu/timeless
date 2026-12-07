import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createDatabase, cli, startApp, client, signUp } from './harness.js';

let db, app, alice, bob, anon, unverified;
before(async () => {
  db = await createDatabase();
  assert.equal(cli(db.url, 'up').code, 0);
  app = await startApp(db.url);
  anon = client(app.base);
  alice = client(app.base); bob = client(app.base); unverified = client(app.base);
  alice.user = (await signUp(app, alice, { email: 'alice@example.com', name: 'Alice' })).user;
  bob.user = (await signUp(app, bob, { email: 'bob@example.com', name: 'Bob' })).user;
});
after(async () => { await app.stop(); await db.drop(); });

let hello;
test('creating a post needs sign-in and a verified email', async () => {
  assert.equal((await anon.post('/api/posts', { title: 'Nope', body: 'x' })).status, 401);
  // an account that registered but never verified cannot even log in, so it has no token to try with
  await signUp(app, unverified, { email: 'unv@example.com', verify: false });
  assert.equal((await unverified.post('/api/posts', { title: 'Nope', body: 'x' })).status, 401);
});

test('create a published post: 201, Location header, slug from title', async () => {
  const r = await alice.post('/api/posts', { title: 'Hello, World!', body: 'The first post about Postgres and Enigma.', status: 'published' });
  assert.equal(r.status, 201);
  assert.equal(r.body.slug, 'hello-world');
  assert.equal(r.headers.get('location'), '/api/posts/hello-world');
  assert.ok(r.body.publishedAt);
  assert.equal(r.body.authorName, 'Alice');
  hello = r.body;
});

test('validation: title and body are required, status must be known', async () => {
  const r = await alice.post('/api/posts', { title: 'x', body: '', status: 'weird' });
  assert.equal(r.status, 422);
  assert.ok(r.body.fields.title && r.body.fields.body && r.body.fields.status);
});

test('same title gets a unique slug, even created at the same time', async () => {
  const rs = await Promise.all(Array.from({ length: 6 }, () => alice.post('/api/posts', { title: 'Race', body: 'b', status: 'published' })));
  assert.ok(rs.every(r => r.status === 201), JSON.stringify(rs.map(r => r.status)));
  const slugs = rs.map(r => r.body.slug);
  assert.equal(new Set(slugs).size, 6);
  assert.ok(slugs.every(s => s.startsWith('race')));
});

test('anyone can read a published post and the public list', async () => {
  const r = await anon.get('/api/posts/hello-world');
  assert.equal(r.status, 200);
  assert.equal(r.body.title, 'Hello, World!');
  const list = await anon.get('/api/posts');
  assert.equal(list.status, 200);
  assert.ok(list.body.items.some(p => p.slug === 'hello-world'));
  assert.equal(list.body.items[0].body, undefined, 'list holds excerpts, not full bodies');
});

let draft;
test('drafts are visible only to their author', async () => {
  draft = (await alice.post('/api/posts', { title: 'Secret draft', body: 'not yet' })).body;
  assert.equal(draft.status, 'draft');
  assert.equal(draft.publishedAt, undefined);
  assert.equal((await alice.get('/api/posts/' + draft.slug)).status, 200);
  assert.equal((await bob.get('/api/posts/' + draft.slug)).status, 404);
  assert.equal((await anon.get('/api/posts/' + draft.slug)).status, 404);
  assert.ok(!(await anon.get('/api/posts?pageSize=50')).body.items.some(p => p.id === draft.id));
  assert.equal((await bob.put('/api/posts/' + draft.id, { title: 'Hijack', body: 'x' })).status, 404);
  const mine = await alice.get('/api/me/posts');
  assert.ok(mine.body.items.some(p => p.id === draft.id));
});

test('publishing a draft sets published_at and makes it public', async () => {
  const r = await alice.put('/api/posts/' + draft.id, { title: 'Secret draft', body: 'now public', status: 'published' });
  assert.equal(r.status, 200);
  assert.ok(r.body.publishedAt);
  assert.equal((await anon.get('/api/posts/' + draft.slug)).status, 200);
});

test('only the author can edit or delete (403 for others)', async () => {
  assert.equal((await bob.put('/api/posts/' + hello.id, { title: 'Hacked', body: 'x' })).status, 403);
  assert.equal((await bob.del('/api/posts/' + hello.id)).status, 403);
  assert.equal((await anon.del('/api/posts/' + hello.id)).status, 401);
  const r = await alice.put('/api/posts/' + hello.id, { title: 'Hello, World! (edited)', body: 'Edited body.' });
  assert.equal(r.status, 200);
  assert.equal(r.body.title, 'Hello, World! (edited)');
  assert.equal(r.body.status, 'published', 'status is kept when omitted');
  assert.equal(r.body.slug, 'hello-world', 'slug stays stable so links keep working');
});

test('a bad id is a clear 400, an unknown id is 404', async () => {
  assert.equal((await alice.put('/api/posts/not-a-uuid', { title: 'abc', body: 'x' })).status, 400);
  assert.equal((await alice.del('/api/posts/00000000-0000-0000-0000-000000000000')).status, 404);
  assert.equal((await anon.get('/api/posts/does-not-exist')).status, 404);
});

test('full-text search and author filter', async () => {
  await alice.post('/api/posts', { title: 'Zebra crossing', body: 'Striped animals cross roads.', status: 'published' });
  await bob.post('/api/posts', { title: 'Bob on penguins', body: 'Penguins are flightless birds.', status: 'published' });
  const z = await anon.get('/api/posts?q=zebra');
  assert.deepEqual(z.body.items.map(p => p.title), ['Zebra crossing']);
  assert.equal(z.body.total, 1);
  const p = await anon.get('/api/posts?q=' + encodeURIComponent('penguin'));
  assert.equal(p.body.items.length, 1, 'stemming: penguin matches penguins');
  const byBob = await anon.get('/api/posts?author=' + bob.user.id);
  assert.ok(byBob.body.items.length === 1 && byBob.body.items[0].authorName === 'Bob');
  const evil = await anon.get('/api/posts?q=' + encodeURIComponent(`'; drop table posts; --`));
  assert.equal(evil.status, 200);
  assert.equal((await anon.get('/api/posts')).status, 200);
});

test('pagination: pages, totals and stable ordering', async () => {
  for (let i = 0; i < 12; i++) await bob.post('/api/posts', { title: `Page filler ${i}`, body: 'filler text', status: 'published' });
  const p1 = (await anon.get('/api/posts?pageSize=5&page=1')).body;
  const p2 = (await anon.get('/api/posts?pageSize=5&page=2')).body;
  assert.equal(p1.items.length, 5); assert.equal(p2.items.length, 5);
  assert.ok(p1.total >= 17);
  assert.equal(p1.totalPages, Math.ceil(p1.total / 5));
  const ids = new Set([...p1.items, ...p2.items].map(p => p.id));
  assert.equal(ids.size, 10, 'no overlap between pages');
  const dates = p1.items.map(p => +new Date(p.publishedAt));
  assert.deepEqual(dates, [...dates].sort((a, b) => b - a), 'newest first');
  assert.equal((await anon.get('/api/posts?pageSize=1000')).body.pageSize, 50, 'page size is capped');
});

test('comments: add, list, validate, permissions', async () => {
  assert.equal((await anon.post('/api/posts/hello-world/comments', { body: 'hi' })).status, 401);
  const c1 = await bob.post('/api/posts/hello-world/comments', { body: 'Nice post!' });
  assert.equal(c1.status, 201);
  assert.equal(c1.body.authorName, 'Bob');
  assert.equal((await bob.post('/api/posts/hello-world/comments', { body: '   ' })).status, 422);
  const xss = '<script>alert(1)</script>';
  assert.equal((await alice.post('/api/posts/hello-world/comments', { body: xss })).status, 201);
  const list = await anon.get('/api/posts/hello-world/comments');
  assert.equal(list.body.items.length, 2);
  assert.equal(list.body.items[1].body, xss, 'stored verbatim; the UI escapes on output');
  // cannot comment on someone else's draft
  const d = (await alice.post('/api/posts', { title: 'Another draft', body: 'x' })).body;
  assert.equal((await bob.post(`/api/posts/${d.slug}/comments`, { body: 'peek' })).status, 404);

  // a stranger can't delete it, the commenter can, and so can the post's author
  const stranger = client(app.base);
  await signUp(app, stranger, { email: 'carol@example.com', name: 'Carol' });
  assert.equal((await stranger.del('/api/comments/' + c1.body.id)).status, 403);
  assert.equal((await bob.del('/api/comments/' + c1.body.id)).status, 204);
  const c2 = (await bob.post('/api/posts/hello-world/comments', { body: 'again' })).body;
  assert.equal((await alice.del('/api/comments/' + c2.id)).status, 204, 'post author moderates');
  assert.equal((await anon.del('/api/comments/' + c2.id)).status, 401);
  assert.equal((await bob.del('/api/comments/' + c2.id)).status, 404);
});

test('deleting a post removes its comments (cascade) and the post', async () => {
  const p = (await alice.post('/api/posts', { title: 'Short lived', body: 'bye', status: 'published' })).body;
  await bob.post(`/api/posts/${p.slug}/comments`, { body: 'rip' });
  assert.equal((await alice.del('/api/posts/' + p.id)).status, 204);
  assert.equal((await anon.get('/api/posts/' + p.slug)).status, 404);
});

test('unicode, emoji and long bodies round-trip exactly', async () => {
  const body = 'Zażółć gęślą jaźń 🚀 日本語 — “quotes” \n\tline\n' + 'x'.repeat(50_000);
  const r = await alice.post('/api/posts', { title: 'Ünïcödé 🚀', body, status: 'published' });
  assert.equal(r.status, 201);
  const got = await anon.get('/api/posts/' + r.body.slug);
  assert.equal(got.body.body, body);
  assert.equal(got.body.title, 'Ünïcödé 🚀');
});

test('oversized request bodies are rejected with 413', async () => {
  const r = await alice.post('/api/posts', { title: 'Huge', body: 'x'.repeat(400_000), status: 'draft' });
  assert.equal(r.status, 413);
});

test('concurrent reads are served in parallel without errors', async () => {
  const rs = await Promise.all(Array.from({ length: 200 }, () => anon.get('/api/posts?pageSize=5')));
  assert.ok(rs.every(r => r.status === 200));
});
