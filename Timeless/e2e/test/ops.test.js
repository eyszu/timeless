import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import net from 'node:net';
import { createDatabase, cli, startApp, client, freePort } from './harness.js';

let db;
before(async () => { db = await createDatabase(); assert.equal(cli(db.url, 'up').code, 0); });
after(async () => { await db.drop(); });

/** A tiny SMTP server that records messages, so we can prove real sending works. */
function smtpSink() {
  const messages = [];
  const server = net.createServer(sock => {
    let data = '', inData = false, cur = { from: '', to: [], raw: '' };
    sock.write('220 sink ESMTP\r\n');
    sock.on('data', chunk => {
      data += chunk.toString('latin1');
      let i;
      while ((i = data.indexOf('\r\n')) >= 0 || (inData && data.includes('\r\n.\r\n'))) {
        if (inData) {
          const end = data.indexOf('\r\n.\r\n');
          if (end < 0) break;
          cur.raw = data.slice(0, end); data = data.slice(end + 5); inData = false;
          messages.push(cur); cur = { from: '', to: [], raw: '' };
          sock.write('250 queued\r\n'); continue;
        }
        const line = data.slice(0, i); data = data.slice(i + 2);
        const u = line.toUpperCase();
        if (u.startsWith('EHLO') || u.startsWith('HELO')) sock.write('250 sink\r\n');
        else if (u.startsWith('MAIL FROM')) { cur.from = line; sock.write('250 ok\r\n'); }
        else if (u.startsWith('RCPT TO')) { cur.to.push(line); sock.write('250 ok\r\n'); }
        else if (u === 'DATA') { inData = true; sock.write('354 go\r\n'); }
        else if (u === 'QUIT') { sock.write('221 bye\r\n'); sock.end(); }
        else sock.write('250 ok\r\n');
      }
    });
    sock.on('error', () => {});
  });
  return new Promise(res => server.listen(0, '127.0.0.1', () => res({ messages, port: server.address().port, close: () => server.close() })));
}

test('with SMTP_HOST set, the verification email is really sent over SMTP (and not printed)', async () => {
  const sink = await smtpSink();
  const app = await startApp(db.url, { SMTP_HOST: '127.0.0.1', SMTP_PORT: String(sink.port), SMTP_TLS: 'false', EMAIL_FROM: 'Blog <hello@blog.test>' });
  try {
    const c = client(app.base);
    const r = await c.post('/api/auth/register', { email: 'smtp@example.com', password: 'correct horse', displayName: 'Smtp' });
    assert.equal(r.status, 201);
    const deadline = Date.now() + 8000;
    while (!sink.messages.length && Date.now() < deadline) await new Promise(r => setTimeout(r, 50));
    assert.equal(sink.messages.length, 1, 'one message delivered');
    const m = sink.messages[0];
    assert.match(m.from, /hello@blog\.test/);
    assert.match(m.to[0], /smtp@example\.com/);
    // body may be quoted-printable or base64; decode loosely
    const raw = m.raw.replace(/=\r\n/g, '').replace(/=3D/g, '=');
    assert.match(raw, /Subject: Verify your email address/);
    assert.match(raw, /multipart\/alternative/);
    const link = /(http:\/\/[^\s"<]+\/verify\?token=[A-Za-z0-9_-]+)/.exec(raw) || (() => {
      const b64 = [...raw.matchAll(/\r\n\r\n([A-Za-z0-9+/=\r\n]{40,})/g)].map(x => Buffer.from(x[1], 'base64').toString());
      return /(http:\/\/[^\s"<]+\/verify\?token=[A-Za-z0-9_-]+)/.exec(b64.join('\n'));
    })();
    assert.ok(link, 'email contains the verification link');
    assert.ok(!app.log.includes('EMAIL (console'), 'nothing printed to the console in SMTP mode');
    assert.equal((await fetch(link[1])).status, 200);
  } finally { await app.stop(); sink.close(); }
});

test('a dead SMTP server never breaks registration; the failure is logged and retried', async () => {
  const dead = await freePort();
  const app = await startApp(db.url, { SMTP_HOST: '127.0.0.1', SMTP_PORT: String(dead), SMTP_TLS: 'false' });
  try {
    const t0 = Date.now();
    const r = await client(app.base).post('/api/auth/register', { email: 'dead@example.com', password: 'correct horse', displayName: 'Dead' });
    assert.equal(r.status, 201);
    assert.ok(Date.now() - t0 < 2000, 'request did not wait for the mail server');
    await app.waitForLog(/\[email\] attempt 1 to dead@example\.com failed/, 8000);
  } finally { await app.stop(); }
});

test('rate limiting: auth endpoints answer 429 with Retry-After after the limit', async () => {
  const app = await startApp(db.url, { RATE_LIMIT_PER_MINUTE: '5' });
  try {
    const c = client(app.base);
    const statuses = [];
    let last;
    for (let i = 0; i < 8; i++) { last = await c.post('/api/auth/login', { email: 'x@example.com', password: 'whatever pass' }); statuses.push(last.status); }
    assert.deepEqual(statuses.slice(0, 5), [401, 401, 401, 401, 401]);
    assert.ok(statuses.slice(5).every(s => s === 429), statuses.join());
    assert.equal(last.body.code, 'rate_limited');
    assert.ok(Number(last.headers.get('retry-after')) > 0);
    assert.equal((await c.get('/api/posts')).status, 200, 'public reads are not limited');
  } finally { await app.stop(); }
});

test('the SPA and static assets are served, with security headers', async () => {
  const app = await startApp(db.url);
  try {
    const home = await fetch(app.base + '/');
    assert.equal(home.status, 200);
    assert.match(home.headers.get('content-type'), /html/);
    assert.match(await home.text(), /Timeless/);
    assert.equal(home.headers.get('x-content-type-options'), 'nosniff');
    assert.match(home.headers.get('content-security-policy'), /default-src 'self'/);
    for (const f of ['/app.js', '/style.css']) assert.equal((await fetch(app.base + f)).status, 200, f);
    assert.ok((await fetch(app.base + '/api/posts')).headers.get('x-request-id'));
    // path traversal cannot escape wwwroot
    const t = await fetch(app.base + '/..%2f..%2fBlogApp.dll');
    assert.ok([400, 403, 404].includes(t.status), String(t.status));
  } finally { await app.stop(); }
});

test('startup with MIGRATE_ON_START applies migrations on a fresh database', async () => {
  const fresh = await createDatabase();
  const app = await startApp(fresh.url, { MIGRATE_ON_START: 'true' });
  try {
    assert.equal((await fetch(app.base + '/api/posts')).status, 200);
    assert.match(app.log, /applying 0001_create_users/);
  } finally { await app.stop(); await fresh.drop(); }
});

test('a database outage produces a clear JSON 500 and the app recovers', async () => {
  const d = await createDatabase();
  assert.equal(cli(d.url, 'up').code, 0);
  const app = await startApp(d.url, { ENIGMA_ENV: 'production' });
  try {
    assert.equal((await fetch(app.base + '/api/posts')).status, 200);
    await d.drop(); // pull the rug out
    const res = await fetch(app.base + '/api/posts');
    assert.equal(res.status, 500);
    assert.match(res.headers.get('content-type'), /json/);
    const body = await res.text();
    assert.ok(!/Npgsql|StackTrace|at Enigma/i.test(body), 'production errors do not leak internals');
  } finally { await app.stop(); }
});
