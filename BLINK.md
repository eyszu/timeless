# Blink: templates for Enigma

Blink is a Jinja/Nunjucks-style HTML template engine for .NET. It has no dependencies, compiles each template once, and is thread-safe. `Blink.Enigma` adds two lines of glue for Enigma.

```
src/Blink          the engine (no dependency on Enigma; use it anywhere)
src/Blink.Enigma   app.UseBlink("views") and res.Render("home", model)
tests/Blink.Tests  138 checks, including a real Enigma app
```

## Use it with Enigma

Add project references to `Blink.Enigma` (it brings `Blink`), then:

```csharp
using Blink;

var app = new EnigmaApp();
app.UseBlink("views");                       // folder with your .html files

app.Use((req, res, next) => { req.Set("user", currentUser); return next(); });

app.Get("/", (req, res) => res.Render("home", new { title = "Hello", posts }));
app.Get("/old", (req, res) => res.Status(404).Render("404"));
```

`views/base.html`
```html
<!doctype html>
<title>{% block title %}My site{% endblock %}</title>
<nav>{% if user %}Hi {{ user.name }}{% else %}<a href="/login">Sign in</a>{% endif %}</nav>
{% block body %}{% endblock %}
```

`views/home.html`
```html
{% extends "base.html" %}
{% block title %}{{ title }}{% endblock %}
{% block body %}
  <h1>{{ title }}</h1>
  {% for p in posts %}
    <article><a href="/p/{{ p.slug }}">{{ p.title }}</a> <small>{{ p.publishedAt|date("MMM d, yyyy") }}</small></article>
  {% else %}
    <p>No posts yet.</p>
  {% endfor %}
{% endblock %}
```

What templates can see, later ones winning: engine globals, then everything stored with `req.Set(...)`, then `request` (path, method, host...), then your model. The model can be an anonymous object, a record, a class, or a dictionary. Member names match in any letter case (`post.title` finds `Title`).

`UseBlink` picks its mode from `ENIGMA_ENV` (or `EnigmaOptions.Development`):

| | development (default) | production |
|---|---|---|
| Templates reload when the file changes | yes | no (cached) |
| Strict undefined (typos are errors with hints) | yes | no (missing prints nothing) |

Customise it: `app.UseBlink("views", e => { e.AddFilter(...); e.AddGlobal("site", "My Blog"); e.Options.TrimBlocks = true; })`.

Without Enigma: `var blink = new BlinkEngine("views"); string html = blink.Render("home", model);` or `blink.RenderString("Hi {{ name }}", new { name = "Ada" })`. Keep one engine for the whole app: it holds the cache.

## Syntax

```
{{ expression }}          print (escaped)
{% tag %}                 logic
{# comment #}             removed
{%- tag -%}  {{- x -}}    a dash trims the whitespace on that side
{% raw %}...{% endraw %}  printed as is
```

**Escaping is on by default.** `& < > " '` become entities. Use `{{ html|safe }}` only for HTML you trust. `{{ x|tojson }}` is safe inside `<script>`.

**Expressions:** strings `'a'` `"a"`, numbers, `true false none`, lists `[1, 2]`, dicts `{'a': 1}`; `a.b`, `a['b']`, `list[-1]`; `+ - * / // % **`; `~` joins text; `== != < > <= >=`; `and or not`; `in`, `not in`; `a if cond else b`; `x is defined`, `is none`, `is even`, `is divisibleby(3)`, `is not ...`; filters `x|upper|truncate(20)`, with named arguments `x|truncate(20, end="…")`. As in Jinja, `-3|abs` is `abs(-3)`.

**Tags**

| Tag | |
|---|---|
| `if / elif / else / endif` | |
| `for x in xs [if cond] / else / endfor` | `loop.index`, `index0`, `first`, `last`, `length`, `revindex`, `loop.cycle('a','b')`. `for k, v in dict` works. |
| `set x = expr`, `set x ... endset` | the block form captures output. `set ns.n = ...` works on a `namespace(n=0)` |
| `extends`, `block ... endblock`, `super()` | inheritance, any depth, blocks can nest |
| `include "x.html" [ignore missing]` | sees the current variables |
| `macro name(a, b=1) ... endmacro` | returns safe HTML. Sees the page's variables |
| `import "f.html" as f`, `from "f.html" import a, b as c` | macros and `set` values of another file |

Names without an extension get `.html`: `res.Render("home")` loads `home.html`, and `{% extends "base" %}` works.

**Filters:** `upper lower capitalize title trim safe escape(e) striptags nl2br urlencode length(count) default(d) first last reverse join list sort(reverse, attribute) unique batch sum min max map(attribute) selectattr rejectattr items keys values replace truncate wordcount indent int float string abs round tojson date pluralize filesizeformat format`.
`date` takes a .NET format: `{{ d|date("yyyy-MM-dd HH:mm") }}`. It accepts DateTime, DateTimeOffset, ISO strings and Unix seconds.
**Tests:** `defined undefined none string number integer float boolean true false mapping iterable sequence even odd divisibleby lower upper empty`.
**Globals:** `range(n)`, `range(a, b, step)`, `namespace(...)`, `now()`, `dict(...)`.
**String and dict methods** (a small safe set): `.upper() .lower() .strip() .split(",") .replace(a, b) .startswith() .endswith() .title() .capitalize()`, `d.get(k, default)`, `d.items() .keys() .values()`.

## Extend it

```csharp
var blink = app.UseBlink("views");
blink.AddFilter("money", (v, args) => Convert.ToDecimal(v).ToString("C", culture));   // {{ price|money }}
blink.AddFilter("shout", v => Rt.ToStr(v).ToUpperInvariant() + "!");
blink.AddFunction("url_for", args => "/" + args.Str(0));                               // {{ url_for("login") }}
blink.AddGlobal("siteName", "My Blog");
blink.AddTest("positive", (v, args) => Convert.ToDouble(v) > 0);                       // {% if n is positive %}
```
Return `BlinkEngine.Safe(html)` from a filter or function if its result is HTML that must not be escaped.

## Errors you can act on

Blink names the file, line and column, shows the line with a caret, and often a hint. In Enigma development mode this is on the error page; in production the browser only gets a plain 500.

```
Template error in post.html at line 12, column 13: 'user' is not defined.
  11 |   <h1>{{ post.title }}</h1>
  12 |   <p>By {{ user.name }}</p>
     |            ^
Hint: Did you mean 'users'? Variables available here: post, users. Pass it to Render(), or use {{ x|default('...') }} if it is optional.
```

It also reports: unknown filters, tests and tags (with "did you mean"), unclosed tags (naming the tag and where it opened), a stray `{% endif %}`, duplicate blocks, templates that cannot be found (listing the ones that exist), wrong macro arguments, infinite include/extends loops, and errors inside included files (reported against that file). `BlinkException` has `TemplateName`, `Line`, `Column`, `Snippet`, `Hint`, `Detail`.

In strict mode, using a missing value is an error, but `{% if missing %}`, `missing|default(...)` and `missing is defined` still work, so optional values stay easy.

## Notes and limits

- **Templates are code.** Only load templates you wrote. Do not render template text supplied by users. (Their *data* is fine: it is escaped.) Templates can read public properties, fields and dictionary keys, but cannot call arbitrary methods, `Type` or reflection objects.
- Not supported (yet): `{% call %}`/`caller()`, `{% filter %}`, `{% with %}`, `{% autoescape %}` blocks, slices `x[1:3]`, `loop.previtem`, line statements, and async rendering (templates render synchronously from memory, so there is nothing to await; load your data first).
- Filters on a `|safe` value return plain text, which is escaped again. Apply `|safe` last: `{{ x|upper|safe }}`.
- Missing keys: `d['k']` on a dictionary without it is "undefined", like Jinja.
- `{{ x }}` prints `true`/`false`, nothing for `none`, and dates as `yyyy-MM-dd HH:mm:ss`. Use `|date` for anything else.
- Rendering one 50-row list page that extends a layout takes about 30-35 µs on one thread on the sandbox machine (roughly 27,000-32,000 per second, 3.7 KB output). I did not compare it with other engines, so I make no speed claim against them.
- Packaging: `dotnet pack src/Blink` and `dotnet pack src/Blink.Enigma`. Not published anywhere. If you copy the folders into another solution, copy `src/Blink` (and `src/Blink.Enigma` for the Enigma glue).
