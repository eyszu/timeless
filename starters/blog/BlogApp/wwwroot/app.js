'use strict';
// A tiny hash-router SPA. All user text goes through h()/esc() so it is always escaped.
const $app = document.getElementById('app'), $nav = document.getElementById('nav');
let me = null, routeId = 0;
class Stale extends Error {}

const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const date = d => d ? new Date(d).toLocaleDateString(undefined, {year:'numeric', month:'short', day:'numeric'}) : '';

async function api(path, opts = {}) {
  const res = await fetch('/api' + path, {
    method: opts.method || 'GET',
    headers: opts.body ? {'content-type': 'application/json'} : {},
    body: opts.body ? JSON.stringify(opts.body) : undefined,
    credentials: 'same-origin',
  });
  if (res.status === 204) return null;
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw Object.assign(new Error(data.message || res.statusText), data);
  return data;
}

// Loads for a page go through rapi(): if the user navigated elsewhere meanwhile, the result is dropped instead of overwriting the newer page.
async function rapi(path) { const mine = routeId; const d = await api(path); if (mine !== routeId) throw new Stale(); return d; }

const fieldErrors = e => e.fields ? Object.values(e.fields).join(' ') : e.message;

function renderNav() {
  $nav.innerHTML = me
    ? `<a href="#/">Posts</a><a href="#/mine">My posts</a><a href="#/new">Write</a><span class="muted">${esc(me.displayName)}</span><button class="link" id="logout">Sign out</button>`
    : `<a href="#/">Posts</a><a href="#/login">Sign in</a><a href="#/register">Register</a>`;
  const b = document.getElementById('logout');
  if (b) b.onclick = async () => { await api('/auth/logout', {method: 'POST'}); me = null; location.hash = '#/'; route(); };
}

function form(html, onSubmit) {
  $app.innerHTML = html;
  const f = $app.querySelector('form'), msg = $app.querySelector('.msg');
  f.onsubmit = async ev => {
    ev.preventDefault();
    msg.className = 'msg'; msg.textContent = '';
    try { await onSubmit(Object.fromEntries(new FormData(f))); }
    catch (e) { msg.className = 'msg err'; msg.textContent = fieldErrors(e); if (e.code === 'email_not_verified') resendOffer(f.email.value); }
  };
}

function resendOffer(email) {
  const msg = $app.querySelector('.msg');
  const b = document.createElement('button');
  b.type = 'button'; b.className = 'link'; b.textContent = ' Resend the email';
  b.onclick = async () => { await api('/auth/resend-verification', {method: 'POST', body: {email}}); msg.className = 'msg ok'; msg.textContent = 'If the account needs it, a new link was sent.'; };
  msg.append(b);
}

const routes = {
  async home(params) {
    const q = params.get('q') || '', page = +params.get('page') || 1;
    const d = await rapi(`/posts?page=${page}&q=${encodeURIComponent(q)}`);
    $app.innerHTML = `<form id="s" class="row"><input name="q" placeholder="Search posts" value="${esc(q)}"><button>Search</button></form>` +
      (d.items.length ? d.items.map(p => `<article class="post"><h2><a href="#/post/${esc(p.slug)}">${esc(p.title)}</a></h2>
        <div class="muted">${esc(p.authorName)} · ${date(p.publishedAt)}</div><p>${esc(p.excerpt)}</p></article>`).join('') : '<p class="muted">No posts yet.</p>') +
      `<div class="row muted">${page > 1 ? `<a href="#/?q=${encodeURIComponent(q)}&page=${page - 1}">← Newer</a>` : ''}${page < d.totalPages ? `<a href="#/?q=${encodeURIComponent(q)}&page=${page + 1}">Older →</a>` : ''}</div>`;
    $app.querySelector('#s').onsubmit = e => { e.preventDefault(); location.hash = '#/?q=' + encodeURIComponent(e.target.q.value); };
  },

  async post(_, slug) {
    const p = await rapi('/posts/' + encodeURIComponent(slug));
    const cs = (await rapi(`/posts/${encodeURIComponent(slug)}/comments`)).items;
    const mine = me && me.id === p.authorId;
    $app.innerHTML = `<article><h1>${esc(p.title)} ${p.status === 'draft' ? '<span class="badge">draft</span>' : ''}</h1>
      <div class="muted">${esc(p.authorName)} · ${date(p.publishedAt || p.createdAt)}</div>
      <div class="body">${esc(p.body)}</div>
      ${mine ? `<p class="row"><a href="#/edit/${esc(p.id)}">Edit</a><button class="link" id="del">Delete</button></p>` : ''}</article>
      <h3>Comments (${cs.length})</h3>
      ${cs.map(c => `<div class="comment"><div class="muted">${esc(c.authorName)} · ${date(c.createdAt)}
        ${me && (me.id === c.authorId || mine) ? `<button class="link" data-del="${esc(c.id)}">delete</button>` : ''}</div><div class="body">${esc(c.body)}</div></div>`).join('')}
      ${me ? `<form id="cf"><label>Add a comment<textarea name="body" style="min-height:80px" required></textarea></label><button>Post comment</button><div class="msg"></div></form>`
           : '<p class="muted"><a href="#/login">Sign in</a> to comment.</p>'}`;
    const del = document.getElementById('del');
    if (del) del.onclick = async () => { if (confirm('Delete this post?')) { await api('/posts/' + p.id, {method: 'DELETE'}); location.hash = '#/'; } };
    $app.querySelectorAll('[data-del]').forEach(b => b.onclick = async () => { await api('/comments/' + b.dataset.del, {method: 'DELETE'}); route(); });
    const cf = document.getElementById('cf');
    if (cf) cf.onsubmit = async e => {
      e.preventDefault();
      const msg = cf.querySelector('.msg');
      try { await api(`/posts/${encodeURIComponent(slug)}/comments`, {method: 'POST', body: {body: cf.body.value}}); route(); }
      catch (err) { msg.className = 'msg err'; msg.textContent = fieldErrors(err); }
    };
  },

  async mine() {
    if (!me) return (location.hash = '#/login');
    const d = await rapi('/me/posts');
    $app.innerHTML = '<h1>My posts</h1>' + (d.items.map(p => `<div class="post"><a href="#/post/${esc(p.slug)}">${esc(p.title)}</a> <span class="badge">${esc(p.status)}</span> · <a href="#/edit/${esc(p.id)}">edit</a></div>`).join('') || '<p class="muted">Nothing yet.</p>');
  },

  async editor(_, id) {
    if (!me) return (location.hash = '#/login');
    const p = id ? (await rapi('/me/posts')).items.find(x => x.id === id) : { title: '', body: '', status: 'draft' };
    if (!p) throw new Error('Post not found');
    form(`<h1>${id ? 'Edit' : 'Write'} a post</h1><form>
      <label>Title<input name="title" value="${esc(p.title)}" required></label>
      <label>Body<textarea name="body" required>${esc(p.body)}</textarea></label>
      <label>Status<select name="status"><option value="draft" ${p.status === 'draft' ? 'selected' : ''}>Draft</option><option value="published" ${p.status === 'published' ? 'selected' : ''}>Published</option></select></label>
      <button>Save</button><div class="msg"></div></form>`, async v => {
      const saved = await api(id ? '/posts/' + id : '/posts', {method: id ? 'PUT' : 'POST', body: v});
      location.hash = '#/post/' + saved.slug;
    });
  },

  login() {
    form(`<div class="card"><h1>Sign in</h1><form><label>Email<input name="email" type="email" required></label>
      <label>Password<input name="password" type="password" required></label><button>Sign in</button><div class="msg"></div></form></div>`, async v => {
      const r = await api('/auth/login', {method: 'POST', body: v}); me = r.user; location.hash = '#/';
    });
  },

  register() {
    form(`<div class="card"><h1>Create account</h1><form><label>Display name<input name="displayName" required></label>
      <label>Email<input name="email" type="email" required></label><label>Password (8+ characters)<input name="password" type="password" required></label>
      <button>Register</button><div class="msg"></div></form></div>`, async v => {
      const r = await api('/auth/register', {method: 'POST', body: v});
      $app.innerHTML = `<div class="card"><h1>Check your email</h1><p>${esc(r.message)}</p><p class="muted">In development the link is printed in the server console.</p></div>`;
    });
  },
};

async function route() {
  const mine = ++routeId;
  renderNav();
  const [path, qs] = (location.hash.slice(1) || '/').split('?');
  const params = new URLSearchParams(qs || ''), seg = path.split('/').filter(Boolean);
  try {
    if (!seg.length) await routes.home(params);
    else if (seg[0] === 'post') await routes.post(params, decodeURIComponent(seg[1]));
    else if (seg[0] === 'edit') await routes.editor(params, seg[1]);
    else if (routes[seg[0] === 'new' ? 'editor' : seg[0]]) await routes[seg[0] === 'new' ? 'editor' : seg[0]](params);
    else $app.innerHTML = '<h1>Not found</h1>';
  } catch (e) { if (e instanceof Stale || mine !== routeId) return; $app.innerHTML = `<p class="err">${esc(e.message)}</p>`; }
}

addEventListener('hashchange', route);
(async () => { try { me = (await api('/auth/me')).user; } catch { me = null; } route(); })();
