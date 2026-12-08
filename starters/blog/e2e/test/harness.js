// Starts a real BlogApp against a throwaway Postgres database and gives tests a tiny HTTP client.
import { spawn, spawnSync } from 'node:child_process';
import net from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomBytes } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import pg from 'pg';

const here = path.dirname(fileURLToPath(import.meta.url));
export const appDir = path.resolve(here, '../../BlogApp');
export const dll = process.env.BLOG_DLL || path.join(appDir, 'bin/Release/net8.0/BlogApp.dll');
export const adminUrl = process.env.PG_ADMIN_URL || 'postgres://postgres:postgres@localhost:5432/postgres';

// Run from an empty temp dir so a developer's own .env (searched upward from the cwd) can never leak into the tests.
function isolatedCwd() { return fs.mkdtempSync(path.join(os.tmpdir(), 'blog-e2e-')); }

export function freePort() {
  return new Promise((resolve, reject) => {
    const s = net.createServer().listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => resolve(p)); });
    s.on('error', reject);
  });
}

export async function createDatabase() {
  const name = 'blog_e2e_' + randomBytes(4).toString('hex');
  const admin = new pg.Client({ connectionString: adminUrl });
  await admin.connect();
  await admin.query(`create database ${name}`);
  await admin.end();
  const url = new URL(adminUrl); url.pathname = '/' + name;
  return {
    name, url: url.toString(),
    async drop() {
      const a = new pg.Client({ connectionString: adminUrl });
      await a.connect();
      await a.query(`drop database if exists ${name} with (force)`);
      await a.end();
    },
  };
}

export function cli(dbUrl, ...args) {
  const r = spawnSync('dotnet', [dll, 'migrate', ...args], { env: { ...process.env, DATABASE_URL: dbUrl }, encoding: 'utf8', cwd: isolatedCwd() });
  return { code: r.status, out: (r.stdout || '') + (r.stderr || '') };
}

export async function startApp(dbUrl, extraEnv = {}) {
  const port = await freePort();
  const env = { ...process.env, PORT: String(port), DATABASE_URL: dbUrl, PBKDF2_ITERATIONS: '1000', MIGRATE_ON_START: 'false',
    RATE_LIMIT_PER_MINUTE: '1000', ...extraEnv };
  const child = spawn('dotnet', [dll], { env, cwd: isolatedCwd() });
  let log = '';
  const listeners = new Set();
  const onData = d => { log += d; listeners.forEach(f => f()); };
  child.stdout.on('data', onData); child.stderr.on('data', onData);
  const base = `http://127.0.0.1:${port}`;
  const app = {
    base, port, get log() { return log; },
    /** Waits until the console log matches a regex and returns the match. */
    waitForLog(re, ms = 8000, from = 0) {
      return new Promise((resolve, reject) => {
        const check = () => { const m = re.exec(log.slice(from)); if (m) { listeners.delete(check); clearTimeout(t); resolve(m); } };
        const t = setTimeout(() => { listeners.delete(check); reject(new Error(`timed out waiting for ${re}\n--- app log ---\n${log}`)); }, ms);
        listeners.add(check); check();
      });
    },
    async stop() { child.kill('SIGTERM'); await new Promise(r => { child.on('exit', r); setTimeout(r, 3000); }); },
  };
  const deadline = Date.now() + 15000;
  for (;;) {
    try { if ((await fetch(base + '/health')).ok) break; } catch {}
    if (child.exitCode !== null) throw new Error('app exited early:\n' + log);
    if (Date.now() > deadline) throw new Error('app did not start:\n' + log);
    await new Promise(r => setTimeout(r, 100));
  }
  return app;
}

/** Minimal client. Returns {status, body, headers}. */
export function client(base) {
  const c = {
    token: null,
    async req(method, p, body, headers = {}) {
      const h = { ...headers };
      if (body !== undefined) h['content-type'] = 'application/json';
      if (c.token && !h.authorization) h.authorization = 'Bearer ' + c.token;
      const res = await fetch(base + p, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body), redirect: 'manual' });
      const text = await res.text();
      let json; try { json = JSON.parse(text); } catch {}
      return { status: res.status, body: json, text, headers: res.headers };
    },
    get: (p, h) => c.req('GET', p, undefined, h), post: (p, b, h) => c.req('POST', p, b ?? {}, h),
    put: (p, b) => c.req('PUT', p, b), del: p => c.req('DELETE', p),
  };
  return c;
}

/** Registers, reads the verification link from the app's console, and (optionally) verifies and logs in. */
export async function signUp(app, c, { email, name = 'Test User', password = 'correct horse', verify = true } = {}) {
  const from = app.log.length;
  const r = await c.post('/api/auth/register', { email, password, displayName: name });
  if (r.status !== 201) throw new Error('register failed: ' + r.text);
  const m = await app.waitForLog(new RegExp(`to=${email.replace(/[.+]/g, '\\$&')} [\\s\\S]*?/verify\\?token=([A-Za-z0-9_-]+)`), 8000, from);
  const token = m[1];
  if (!verify) return { user: r.body.user, verifyToken: token };
  await c.post('/api/auth/verify', { token });
  const l = await c.post('/api/auth/login', { email, password });
  if (l.status !== 200) throw new Error('login failed: ' + l.text);
  c.token = l.body.token;
  return { user: l.body.user, verifyToken: token, session: l.body.token };
}
