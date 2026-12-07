import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import pg from 'pg';
import { createDatabase, cli, startApp, client, signUp } from './harness.js';

let db, app, q, anon;
before(async () => {
  db = await createDatabase();
  assert.equal(cli(db.url, 'up').code, 0);
  app = await startApp(db.url);
  q = new pg.Client({ connectionString: db.url }); await q.connect();
  anon = client(app.base);
});
after(async () => { await q.end(); await app.stop(); await db.drop(); });

test('health check reports ok and talks to the database', async () => {
  const r = await anon.get('/health');
  assert.equal(r.status, 200);
  assert.equal(r.body.status, 'ok');
});

test('register validates input with per-field messages (422)', async () => {
  const r = await anon.post('/api/auth/register', { email: 'nope', password: 'short', displayName: '' });
  assert.equal(r.status, 422);
  assert.equal(r.body.code, 'validation_failed');
  assert.ok(r.body.fields.email && r.body.fields.password && r.body.fields.displayName);
  assert.ok(r.body.requestId);
});

test('malformed JSON is a clean 400 JSON error, not a crash', async () => {
  const res = await fetch(app.base + '/api/auth/register', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{not json' });
  assert.equal(res.status, 400);
  assert.match(res.headers.get('content-type'), /json/);
});

test('full flow: register -> email in console -> blocked login -> verify -> login -> me', async () => {
  const c = client(app.base);
  const from = app.log.length;
  const reg = await c.post('/api/auth/register', { email: 'Ada@Example.com', password: 'correct horse', displayName: 'Ada' });
  assert.equal(reg.status, 201);
  assert.equal(reg.body.user.email, 'ada@example.com', 'email is normalised to lower case');
  assert.equal(reg.body.user.password, undefined);
  assert.equal(reg.body.user.passwordHash, undefined);

  // the "email" is printed to the console
  const m = await app.waitForLog(/to=ada@example\.com subject="Verify your email address"[\s\S]*?(http:\/\/[^\s]+\/verify\?token=([A-Za-z0-9_-]+))/, 8000, from);
  const link = m[1], token = m[2];
  assert.ok(link.startsWith(`http://localhost:${app.port}/verify?token=`));

  // cannot log in before verifying
  let l = await c.post('/api/auth/login', { email: 'ada@example.com', password: 'correct horse' });
  assert.equal(l.status, 403);
  assert.equal(l.body.code, 'email_not_verified');

  // wrong password is 401 even for an unverified account (no state leak)
  l = await c.post('/api/auth/login', { email: 'ada@example.com', password: 'wrong password' });
  assert.equal(l.status, 401);

  // click the link
  const page = await fetch(link);
  assert.equal(page.status, 200);
  assert.match(await page.text(), /Email verified/);

  l = await c.post('/api/auth/login', { email: 'ADA@example.com', password: 'correct horse' });
  assert.equal(l.status, 200);
  assert.ok(l.body.token.length >= 40);
  assert.ok(l.headers.get('set-cookie').includes('sid='));
  assert.match(l.headers.get('set-cookie'), /HttpOnly/i);

  c.token = l.body.token;
  const me = await c.get('/api/auth/me');
  assert.equal(me.status, 200);
  assert.equal(me.body.user.email, 'ada@example.com');
  assert.ok(me.body.user.emailVerifiedAt);

  // the session cookie works as well as the bearer token
  const viaCookie = await fetch(app.base + '/api/auth/me', { headers: { cookie: `sid=${l.body.token}` } });
  assert.equal(viaCookie.status, 200);
});

test('the verification link only works once (replay is 400)', async () => {
  const c = client(app.base);
  const { verifyToken } = await signUp(app, c, { email: 'once@example.com', verify: false });
  assert.equal((await c.post('/api/auth/verify', { token: verifyToken })).status, 200);
  const again = await c.post('/api/auth/verify', { token: verifyToken });
  assert.equal(again.status, 400);
  assert.equal(again.body.code, 'token_invalid');
  const page = await fetch(`${app.base}/verify?token=${verifyToken}`);
  assert.equal(page.status, 400);
});

test('a bogus token is rejected', async () => {
  const r = await anon.post('/api/auth/verify', { token: 'definitely-not-a-token' });
  assert.equal(r.status, 400);
});

test('an expired token is 410 and does not verify the account', async () => {
  const c = client(app.base);
  const { verifyToken } = await signUp(app, c, { email: 'late@example.com', verify: false });
  await q.query(`update email_verification_tokens set expires_at = now() - interval '1 minute'`);
  const r = await c.post('/api/auth/verify', { token: verifyToken });
  assert.equal(r.status, 410);
  assert.equal(r.body.code, 'token_expired');
  const row = (await q.query(`select email_verified_at from users where email='late@example.com'`)).rows[0];
  assert.equal(row.email_verified_at, null);
  const page = await fetch(`${app.base}/verify?token=${verifyToken}`);
  assert.equal(page.status, 410);
});

test('resend invalidates the old link and sends a fresh one', async () => {
  const c = client(app.base);
  const { verifyToken: oldToken } = await signUp(app, c, { email: 'resend@example.com', verify: false });
  const from = app.log.length;
  const r = await c.post('/api/auth/resend-verification', { email: 'resend@example.com' });
  assert.equal(r.status, 202);
  const m = await app.waitForLog(/to=resend@example\.com [\s\S]*?\/verify\?token=([A-Za-z0-9_-]+)/, 8000, from);
  assert.notEqual(m[1], oldToken);
  assert.equal((await c.post('/api/auth/verify', { token: oldToken })).status, 400);
  assert.equal((await c.post('/api/auth/verify', { token: m[1] })).status, 200);
});

test('resend answers the same for unknown emails (no account enumeration) and sends nothing', async () => {
  const from = app.log.length;
  const r = await anon.post('/api/auth/resend-verification', { email: 'ghost@example.com' });
  assert.equal(r.status, 202);
  await new Promise(r => setTimeout(r, 300));
  assert.ok(!app.log.slice(from).includes('ghost@example.com'));
});

test('duplicate email (any case) is 409', async () => {
  const c = client(app.base);
  await signUp(app, c, { email: 'dup@example.com', verify: false });
  const r = await c.post('/api/auth/register', { email: 'DUP@example.com', password: 'another pass', displayName: 'Dup' });
  assert.equal(r.status, 409);
  assert.equal(r.body.code, 'email_taken');
});

test('unknown user and wrong password give the same 401', async () => {
  const a = await anon.post('/api/auth/login', { email: 'nobody@example.com', password: 'whatever pass' });
  const c = client(app.base);
  await signUp(app, c, { email: 'same@example.com' });
  const b = await anon.post('/api/auth/login', { email: 'same@example.com', password: 'wrong pass!' });
  assert.equal(a.status, 401); assert.equal(b.status, 401);
  assert.equal(a.body.message, b.body.message);
});

test('logout kills the session server-side', async () => {
  const c = client(app.base);
  const { session } = await signUp(app, c, { email: 'bye@example.com' });
  assert.equal((await c.get('/api/auth/me')).status, 200);
  assert.equal((await c.post('/api/auth/logout')).status, 204);
  const after = await fetch(app.base + '/api/auth/me', { headers: { authorization: 'Bearer ' + session } });
  assert.equal(after.status, 401);
});

test('protected endpoints need a valid token', async () => {
  assert.equal((await anon.get('/api/auth/me')).status, 401);
  assert.equal((await anon.get('/api/auth/me', { authorization: 'Bearer garbage' })).status, 401);
});

test('secrets are never stored in plain text', async () => {
  const c = client(app.base);
  const { verifyToken, session } = await signUp(app, c, { email: 'secret@example.com', password: 'my plain password' });
  const u = (await q.query(`select password_hash from users where email='secret@example.com'`)).rows[0];
  assert.match(u.password_hash, /^pbkdf2-sha256\$\d+\$/);
  assert.ok(!u.password_hash.includes('my plain password'));
  const tokens = (await q.query('select token_hash from email_verification_tokens')).rows.map(r => r.token_hash);
  assert.ok(!tokens.includes(verifyToken), 'verification token stored hashed');
  const sess = (await q.query('select token_hash from sessions')).rows.map(r => r.token_hash);
  assert.ok(!sess.includes(session), 'session token stored hashed');
});

test('SQL injection strings are treated as data', async () => {
  const evil = `x'); drop table users; --`;
  const r = await anon.post('/api/auth/login', { email: `a@b.co`, password: evil });
  assert.equal(r.status, 401);
  const c = client(app.base);
  const { user } = await signUp(app, c, { email: 'inject@example.com', name: evil });
  assert.equal(user.displayName, evil);
  assert.equal((await q.query('select count(*)::int n from users')).rows[0].n > 0, true);
});

test('unknown API routes are JSON 404, unknown pages are HTML 404', async () => {
  const a = await anon.get('/api/nope');
  assert.equal(a.status, 404);
  assert.equal(a.body.code, 'not_found');
  const b = await fetch(app.base + '/nope');
  assert.equal(b.status, 404);
  assert.match(b.headers.get('content-type'), /html/);
});
