import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import pg from 'pg';
import { createDatabase, cli, appDir, dll } from './harness.js';

let db, q;
before(async () => { db = await createDatabase(); q = new pg.Client({ connectionString: db.url }); await q.connect(); });
after(async () => { await q.end(); await db.drop(); });

const tables = async () => (await q.query(`select table_name from information_schema.tables where table_schema='public' order by 1`)).rows.map(r => r.table_name);

test('status on an empty database lists everything as pending', () => {
  const r = cli(db.url, 'status');
  assert.equal(r.code, 0, r.out);
  assert.match(r.out, /0001_create_users/);
  assert.match(r.out, /pending/);
});

test('up applies all migrations and creates the tables', async () => {
  const r = cli(db.url, 'up');
  assert.equal(r.code, 0, r.out);
  assert.deepEqual(await tables(), ['comments', 'email_verification_tokens', 'posts', 'schema_migrations', 'sessions', 'users']);
  assert.equal((await q.query('select count(*)::int n from schema_migrations')).rows[0].n, 5);
});

test('up is idempotent', () => {
  const r = cli(db.url, 'up');
  assert.equal(r.code, 0, r.out);
  assert.match(r.out, /up to date/i);
});

test('down rolls back the last migration only, then up re-applies it', async () => {
  let r = cli(db.url, 'down', '1');
  assert.equal(r.code, 0, r.out);
  assert.equal((await q.query(`select to_regclass('public.posts_search_idx') is null as gone`)).rows[0].gone, true);
  assert.equal((await q.query('select count(*)::int n from schema_migrations')).rows[0].n, 4);
  r = cli(db.url, 'up');
  assert.equal(r.code, 0, r.out);
  assert.equal((await q.query('select count(*)::int n from schema_migrations')).rows[0].n, 5);
});

test('down all the way and up again works', async () => {
  assert.equal(cli(db.url, 'down', '5').code, 0);
  assert.deepEqual(await tables(), ['schema_migrations']);
  assert.equal(cli(db.url, 'up').code, 0);
  assert.equal((await tables()).length, 6);
});

test('a changed, already-applied migration is refused (checksum)', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mig-'));
  fs.cpSync(path.join(appDir, 'migrations'), dir, { recursive: true });
  fs.appendFileSync(path.join(dir, '0001_create_users.up.sql'), '\n-- tampered\n');
  const r = cli(db.url, 'up'); // sanity: real dir still fine
  assert.equal(r.code, 0);
  const { spawnSync } = await_import();
  const t = spawnSync('dotnet', [dll, 'migrate', 'up'], { env: { ...process.env, DATABASE_URL: db.url, MIGRATIONS_DIR: dir }, encoding: 'utf8' });
  assert.notEqual(t.status, 0);
  assert.match(t.stderr, /checksum|changed/i);
});

test('a failing migration rolls back, names the file and leaves nothing half-applied', async () => {
  const d2 = await createDatabase();
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mig-'));
  fs.writeFileSync(path.join(dir, '0001_ok.up.sql'), 'create table a (id int);');
  fs.writeFileSync(path.join(dir, '0001_ok.down.sql'), 'drop table a;');
  fs.writeFileSync(path.join(dir, '0002_bad.up.sql'), 'create table b (id int);\ncreate table b (id int);');
  fs.writeFileSync(path.join(dir, '0002_bad.down.sql'), 'drop table b;');
  const { spawnSync } = await_import();
  const t = spawnSync('dotnet', [dll, 'migrate', 'up'], { env: { ...process.env, DATABASE_URL: d2.url, MIGRATIONS_DIR: dir }, encoding: 'utf8' });
  assert.notEqual(t.status, 0);
  assert.match(t.stderr, /0002_bad/);
  assert.match(t.stderr, /42P07|already exists/);
  const c = new pg.Client({ connectionString: d2.url }); await c.connect();
  const names = (await c.query(`select table_name from information_schema.tables where table_schema='public'`)).rows.map(r => r.table_name);
  await c.end(); await d2.drop();
  assert.ok(names.includes('a'), 'first migration stays applied');
  assert.ok(!names.includes('b'), 'failed migration left no table behind');
});

test('migrate new creates a pair of files', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mig-'));
  const { spawnSync } = await_import();
  const r = spawnSync('dotnet', [dll, 'migrate', 'new', 'add_tags'], { cwd: dir, env: process.env, encoding: 'utf8' });
  assert.equal(r.status, 0, r.stderr);
  const files = fs.readdirSync(path.join(dir, 'migrations'));
  assert.equal(files.length, 2);
  assert.ok(files.some(f => /^\d+_add_tags\.up\.sql$/.test(f)));
  assert.ok(files.some(f => /^\d+_add_tags\.down\.sql$/.test(f)));
});

import * as cp from 'node:child_process';
function await_import() { return cp; }
