using System.Collections;
using System.Text;

namespace Blink;

internal abstract class Node
{
    public Source Src = null!;
    public int Pos;

    public abstract void Render(Ctx c);

    public static void RenderAll(Node[] nodes, Ctx c)
    {
        for (int i = 0; i < nodes.Length; i++) { nodes[i].Render(c); }
    }

    /// <summary>Attaches this node's position to an exception (once) and returns it, so callers can <c>throw Fix(ex)</c>.</summary>
    protected BlinkException Fix(Exception ex)
    {
        BlinkException b = ex as BlinkException ?? new BlinkException(ex.Message, null, ex);
        if (!b.IsLocated)
        {
            (int line, int col) = Src.Locate(Pos);
            b.Locate(Src, line, col);
        }

        return b;
    }
}

internal abstract class Expr
{
    public Source Src = null!;
    public int Pos;

    public abstract object? Eval(Ctx c);

    public virtual string Describe() => "expression";

    public BlinkException Fail(string message, string? hint = null)
    {
        var ex = new BlinkException(message, hint);
        (int line, int col) = Src.Locate(Pos);
        ex.Locate(Src, line, col);
        return ex;
    }

    /// <summary>Handles a possibly-undefined value: strict mode throws, otherwise it becomes null.</summary>
    public object? Check(Ctx c, object? v)
    {
        if (v is not Undefined u) { return v; }
        if (c.Strict && c.Lenient == 0)
        {
            throw Fail($"'{u.Name}' is not defined.", u.Hint);
        }

        return null;
    }
}

// ================================================================== statements

internal sealed class TextNode(string text) : Node
{
    public override void Render(Ctx c) => c.Out.Append(text);
}

internal sealed class OutputNode(Expr e) : Node
{
    public override void Render(Ctx c)
    {
        try
        {
            object? v = e.Eval(c);
            if (v is Undefined)
            {
                e.Check(c, v);
                return;
            }

            c.Emit(v);
        }
        catch (Exception ex) { throw Fix(ex); }
    }
}

internal sealed class IfNode((Expr Cond, Node[] Body)[] branches, Node[]? orElse) : Node
{
    public override void Render(Ctx c)
    {
        try
        {
            foreach ((Expr cond, Node[] body) in branches)
            {
                if (Rt.Truthy(cond.Eval(c))) { RenderAll(body, c); return; }
            }
        }
        catch (Exception ex) { throw Fix(ex); }

        if (orElse != null) { RenderAll(orElse, c); }
    }
}

internal sealed class ForNode(string[] targets, Expr iter, Expr? filter, Node[] body, Node[]? orElse) : Node
{
    public override void Render(Ctx c)
    {
        IList items;
        try
        {
            object? src = iter.Eval(c);
            if (src is Undefined) { iter.Check(c, src); src = null; }
            items = targets.Length > 1 && src is IDictionary d
                ? d.Keys.Cast<object?>().Select(k => (object?)new object?[] { k, d[k!] }).ToList()
                : Rt.AsList(src);
        }
        catch (Exception ex) { throw Fix(ex); }

        var scope = new Scope(c.Scope);
        Scope saved = c.Scope;
        c.Scope = scope;
        try
        {
            if (filter != null)
            {
                var kept = new List<object?>();
                foreach (object? item in items)
                {
                    Bind(scope, item);
                    if (Rt.Truthy(filter.Eval(c))) { kept.Add(item); }
                }

                items = kept;
            }

            if (items.Count == 0)
            {
                c.Scope = saved;
                if (orElse != null) { RenderAll(orElse, c); }
                return;
            }

            var loop = new LoopInfo { Length = items.Count };
            scope.Set("loop", loop);
            for (int i = 0; i < items.Count; i++)
            {
                loop.Index0 = i;
                Bind(scope, items[i]);
                RenderAll(body, c);
            }
        }
        catch (Exception ex) when (ex is not BlinkException || !((BlinkException)ex).IsLocated) { throw Fix(ex); }
        finally { c.Scope = saved; }
    }

    private void Bind(Scope scope, object? item)
    {
        if (targets.Length == 1) { scope.Set(targets[0], item); return; }
        IList? parts = item as IList;
        if (parts == null && item != null && Members.TryGet(item, "Key", out object? k) && Members.TryGet(item, "Value", out object? v)) { parts = new object?[] { k, v }; }
        if (parts == null || parts.Count != targets.Length)
        {
            throw new BlinkException($"Cannot unpack {Rt.TypeName(item)} into {targets.Length} variables ({string.Join(", ", targets)}).",
                "Loop over a dictionary with 'for key, value in dict', or over pairs such as dict|items.");
        }

        for (int i = 0; i < targets.Length; i++) { scope.Set(targets[i], parts[i]); }
    }
}

internal sealed class SetNode(Expr target, Expr value) : Node
{
    public override void Render(Ctx c)
    {
        try
        {
            object? v = value.Eval(c);
            if (target is NameExpr n) { c.Scope.Set(n.Name, v); return; }
            var m = (MemberExpr)target;
            object? obj = m.Target.Check(c, m.Target.Eval(c));
            if (obj is IDictionary<string, object?> d) { d[m.Name] = v; return; }
            throw target.Fail($"Cannot assign to '{m.Describe()}'.", "Only a namespace or a dictionary supports 'set x.y'. Create one with {% set ns = namespace(count=0) %}.");
        }
        catch (Exception ex) { throw Fix(ex); }
    }
}

internal sealed class SetBlockNode(string name, Node[] body) : Node
{
    public override void Render(Ctx c)
    {
        StringBuilder saved = c.Out;
        c.Out = new StringBuilder();
        try { RenderAll(body, c); c.Scope.Set(name, new SafeString(c.Out.ToString())); }
        finally { c.Out = saved; }
    }
}

internal sealed class BlockNode(string name, Node[] body) : Node
{
    public string Name => name;

    public Node[] Body => body;

    public override void Render(Ctx c)
    {
        if (c.Blocks != null && c.Blocks.TryGetValue(name, out List<BlockNode>? chain)) { RenderLevel(c, chain, 0); }
        else { RenderAll(body, c); }
    }

    public static void RenderLevel(Ctx c, List<BlockNode> chain, int level)
    {
        string? savedName = c.BlockName;
        int savedLevel = c.BlockLevel;
        c.BlockName = chain[level].Name;
        c.BlockLevel = level;
        try { RenderAll(chain[level].Body, c); }
        finally { c.BlockName = savedName; c.BlockLevel = savedLevel; }
    }
}

internal sealed class ExtendsNode(Expr parent) : Node
{
    public Expr Parent => parent;

    public override void Render(Ctx c) { }
}

internal sealed class IncludeNode(Expr name, bool ignoreMissing) : Node
{
    public override void Render(Ctx c)
    {
        try
        {
            string n = Rt.ToStr(name.Eval(c));
            Template? t = ignoreMissing ? c.Engine.TryGetTemplate(n) : c.Engine.GetTemplate(n);
            if (t == null) { return; }
            c.Enter($"include '{n}'");
            Scope saved = c.Scope;
            var savedBlocks = c.Blocks;
            c.Scope = new Scope(saved);
            c.Blocks = null;
            try { t.Exec(c); }
            finally { c.Scope = saved; c.Blocks = savedBlocks; c.Depth--; }
        }
        catch (Exception ex) { throw Fix(ex); }
    }
}

internal sealed class ImportNode(Expr name, string alias, (string Name, string Alias)[]? names) : Node
{
    public override void Render(Ctx c)
    {
        try
        {
            string n = Rt.ToStr(name.Eval(c));
            Dictionary<string, object?> module = c.Engine.LoadModule(c, n);
            if (names == null) { c.Scope.Set(alias, module); return; }
            foreach ((string what, string asName) in names)
            {
                if (!module.TryGetValue(what, out object? v))
                {
                    throw name.Fail($"'{n}' does not define '{what}'.", Suggest.Closest(what, module.Keys) is { } s ? $"Did you mean '{s}'? It defines: {string.Join(", ", module.Keys)}." : $"It defines: {string.Join(", ", module.Keys)}.");
                }

                c.Scope.Set(asName, v);
            }
        }
        catch (Exception ex) { throw Fix(ex); }
    }
}

internal sealed class MacroNode(string name, string[] ps, Expr?[] defaults, Node[] body) : Node
{
    public string Name => name;

    public string[] Params => ps;

    public Expr?[] Defaults => defaults;

    public Node[] Body => body;

    public override void Render(Ctx c) => c.Scope.Set(name, new Macro(this, c.Scope));
}

// ================================================================== expressions

internal sealed class Lit(object? value) : Expr
{
    public override object? Eval(Ctx c) => value;

    public override string Describe() => value is string s ? $"\"{s}\"" : Rt.ToStr(value);
}

internal sealed class NameExpr(string name) : Expr
{
    public string Name => name;

    public override string Describe() => name;

    public override object? Eval(Ctx c)
    {
        if (c.Scope.TryGet(name, out object? v)) { return v; }
        Scope scope = c.Scope;
        return new Undefined(name, () =>
        {
            List<string> names = scope.Names();
            string? near = Suggest.Closest(name, names);
            string list = names.Count == 0 ? "No variables are available." : "Variables available here: " + string.Join(", ", names.Take(15)) + (names.Count > 15 ? ", ..." : ".");
            return (near != null ? $"Did you mean '{near}'? " : "") + list + " Pass it to Render(), or use {{ x|default('...') }} if it is optional.";
        });
    }
}

internal sealed class MemberExpr(Expr target, string name) : Expr
{
    public Expr Target => target;

    public string Name => name;

    public override string Describe() => target.Describe() + "." + name;

    public override object? Eval(Ctx c)
    {
        object? t = target.Eval(c);
        if (t is Undefined) { target.Check(c, t); return t; }
        return Get(c, t, name, this);
    }

    public static object? Get(Ctx c, object? t, string name, Expr site)
    {
        if (t == null)
        {
            if (c.Lenient > 0 || !c.Strict) { return new Undefined(site.Describe()); }
            throw site.Fail($"Cannot read '{name}' of none ('{site.Describe()}' is empty).", "Check the value is set, or guard it with {% if x %}.");
        }

        if (Members.TryGet(t, name, out object? v)) { return v; }
        return new Undefined(site.Describe(), () =>
        {
            List<string> names = Members.Names(t).ToList();
            string? near = Suggest.Closest(name, names);
            return (near != null ? $"Did you mean '{near}'? " : "") + (names.Count == 0 ? $"{t.GetType().Name} has no readable members." : $"{t.GetType().Name} has: {string.Join(", ", names.Take(15))}.");
        });
    }
}

internal sealed class IndexExpr(Expr target, Expr index) : Expr
{
    public override string Describe() => target.Describe() + "[...]";

    public override object? Eval(Ctx c)
    {
        object? t = target.Eval(c);
        if (t is Undefined) { target.Check(c, t); return t; }
        object? i = index.Eval(c);
        if (i is Undefined) { index.Check(c, i); }
        switch (t)
        {
            case null:
                if (!c.Strict || c.Lenient > 0) { return new Undefined(Describe()); }
                throw Fail($"Cannot index into none ('{target.Describe()}' is empty).");
            case string or SafeString when Rt.TryNumber(i, out object sn) && sn is long si:
            {
                string s = Rt.ToStr(t);
                if (si < 0) { si += s.Length; }
                return si >= 0 && si < s.Length ? s[(int)si].ToString() : new Undefined(Describe());
            }

            case IList list when Rt.TryNumber(i, out object ln) && ln is long li:
            {
                if (li < 0) { li += list.Count; }
                return li >= 0 && li < list.Count ? list[(int)li] : new Undefined(Describe(), () => $"The list has {list.Count} item(s).");
            }

            case IDictionary d:
                if (i != null && d.Contains(i)) { return d[i]; }
                if (i is string or SafeString && d.Contains(Rt.ToStr(i))) { return d[Rt.ToStr(i)]; }
                return new Undefined(Describe(), () => $"Keys: {string.Join(", ", d.Keys.Cast<object?>().Take(15).Select(Rt.ToStr))}.");
            default:
                if (i is string or SafeString) { return MemberExpr.Get(c, t, Rt.ToStr(i), this); }
                throw Fail($"Cannot index {Rt.TypeName(t)} with {Rt.TypeName(i)}.");
        }
    }
}

internal sealed class CallExpr(Expr callee, Expr[] args, (string Name, Expr Value)[] named) : Expr
{
    public override string Describe() => callee.Describe() + "(...)";

    private Args BuildArgs(Ctx c)
    {
        object?[] pos = args.Length == 0 ? [] : new object?[args.Length];
        for (int i = 0; i < args.Length; i++) { pos[i] = args[i].Eval(c); }
        Dictionary<string, object?>? nm = null;
        if (named.Length > 0)
        {
            nm = new Dictionary<string, object?>(named.Length);
            foreach ((string n, Expr v) in named) { nm[n] = v.Eval(c); }
        }

        return pos.Length == 0 && nm == null ? Args.Empty : new Args(pos, nm);
    }

    public override object? Eval(Ctx c)
    {
        if (callee is NameExpr { Name: "super" }) { return Super(c); }
        if (callee is MemberExpr m)
        {
            object? t = m.Target.Eval(c);
            t = m.Target.Check(c, t);
            Args a = BuildArgs(c);
            if (t != null && Members.TryGet(t, m.Name, out object? fv) && Methods.IsCallable(fv)) { return Methods.Invoke(c, fv, a, this); }
            if (t == null) { throw Fail($"Cannot call '{m.Name}' on none ('{m.Target.Describe()}' is empty)."); }
            return Methods.Call(this, t, m.Name, a);
        }

        object? f = callee.Eval(c);
        if (f is Undefined)
        {
            callee.Check(c, f);
            throw Fail($"'{callee.Describe()}' is not defined, so it cannot be called.", ((Undefined)f).Hint);
        }

        return Methods.Invoke(c, f, BuildArgs(c), this);
    }

    private object? Super(Ctx c)
    {
        if (c.BlockName == null || c.Blocks == null || !c.Blocks.TryGetValue(c.BlockName, out List<BlockNode>? chain))
        {
            throw Fail("super() can only be used inside a {% block %} of a template that extends another.");
        }

        int next = c.BlockLevel + 1;
        if (next >= chain.Count) { throw Fail($"The block '{c.BlockName}' has no parent block to call with super()."); }
        StringBuilder saved = c.Out;
        c.Out = new StringBuilder();
        try { BlockNode.RenderLevel(c, chain, next); return new SafeString(c.Out.ToString()); }
        finally { c.Out = saved; }
    }
}

internal sealed class FilterExpr(Expr target, string name, Expr[] args, (string Name, Expr Value)[] named) : Expr
{
    public string Name => name;

    public override string Describe() => target.Describe() + "|" + name;

    public override object? Eval(Ctx c)
    {
        bool lenient = name is "default" or "d";
        object? v;
        if (lenient)
        {
            c.Lenient++;
            try { v = target.Eval(c); }
            finally { c.Lenient--; }
        }
        else
        {
            v = target.Eval(c);
            if (v is Undefined) { v = target.Check(c, v); }
        }

        object?[] pos = args.Length == 0 ? [] : new object?[args.Length];
        for (int i = 0; i < args.Length; i++) { pos[i] = args[i].Eval(c); }
        Dictionary<string, object?>? nm = null;
        if (named.Length > 0)
        {
            nm = new Dictionary<string, object?>(named.Length);
            foreach ((string n, Expr x) in named) { nm[n] = x.Eval(c); }
        }

        FilterFn fn = c.Engine.Filters[name];
        try { return fn(v, pos.Length == 0 && nm == null ? Args.Empty : new Args(pos, nm)); }
        catch (BlinkException ex) when (!ex.IsLocated) { throw Fail($"Filter '{name}': {ex.Detail}", ex.Hint); }
        catch (Exception ex) when (ex is not BlinkException) { throw Fail($"Filter '{name}' failed: {ex.Message}"); }
    }
}

internal sealed class TestExpr(Expr target, string name, Expr[] args, bool negate) : Expr
{
    public override string Describe() => target.Describe() + " is " + name;

    public override object? Eval(Ctx c)
    {
        object? v;
        c.Lenient++;
        try { v = target.Eval(c); }
        finally { c.Lenient--; }
        bool result;
        switch (name)
        {
            case "defined": result = v is not Undefined; break;
            case "undefined": result = v is Undefined; break;
            default:
            {
                if (v is Undefined) { v = target.Check(c, v); }
                var pos = new object?[args.Length];
                for (int i = 0; i < args.Length; i++) { pos[i] = args[i].Eval(c); }
                try { result = c.Engine.Tests[name](v, new Args(pos, null)); }
                catch (Exception ex) when (ex is not BlinkException) { throw Fail($"Test '{name}' failed: {ex.Message}"); }
                break;
            }
        }

        return negate ? !result : result;
    }
}

internal sealed class UnaryExpr(char op, Expr x) : Expr
{
    public override object? Eval(Ctx c)
    {
        object? v = x.Check(c, x.Eval(c));
        if (!Rt.TryNumber(v, out object n)) { throw Fail($"Cannot apply '{op}' to {Rt.TypeName(v)}."); }
        if (op == '+') { return n; }
        return n is long l ? (object)(-l) : -(double)n;
    }
}

internal sealed class NotExpr(Expr x) : Expr
{
    public override object? Eval(Ctx c) => !Rt.Truthy(x.Eval(c));
}

internal sealed class AndExpr(Expr l, Expr r) : Expr
{
    public override object? Eval(Ctx c)
    {
        object? a = l.Eval(c);
        return Rt.Truthy(a) ? r.Eval(c) : a;
    }
}

internal sealed class OrExpr(Expr l, Expr r) : Expr
{
    public override object? Eval(Ctx c)
    {
        object? a = l.Eval(c);
        return Rt.Truthy(a) ? a : r.Eval(c);
    }
}

internal sealed class TernaryExpr(Expr cond, Expr yes, Expr? no) : Expr
{
    public override object? Eval(Ctx c) => Rt.Truthy(cond.Eval(c)) ? yes.Eval(c) : no == null ? new Undefined("else") : no.Eval(c);
}

internal sealed class ListExpr(Expr[] items) : Expr
{
    public override object? Eval(Ctx c)
    {
        var list = new List<object?>(items.Length);
        foreach (Expr e in items) { list.Add(e.Eval(c)); }
        return list;
    }
}

internal sealed class DictExpr((Expr Key, Expr Value)[] pairs) : Expr
{
    public override object? Eval(Ctx c)
    {
        var d = new Dictionary<string, object?>(pairs.Length);
        foreach ((Expr k, Expr v) in pairs) { d[Rt.ToStr(k.Eval(c))] = v.Eval(c); }
        return d;
    }
}

internal sealed class BinaryExpr(string op, Expr l, Expr r) : Expr
{
    public override string Describe() => $"{l.Describe()} {op} {r.Describe()}";

    public override object? Eval(Ctx c)
    {
        object? a = l.Eval(c), b = r.Eval(c);
        switch (op)
        {
            case "==": return Rt.Equals(a, b);
            case "!=": return !Rt.Equals(a, b);
            case "in": return Contains(r.Check(c, b), l.Check(c, a), false);
            case "not in": return !Contains(r.Check(c, b), l.Check(c, a), true);
        }

        a = l.Check(c, a);
        b = r.Check(c, b);
        try
        {
            switch (op)
            {
                case "<": return Rt.Compare(a, b) < 0;
                case ">": return Rt.Compare(a, b) > 0;
                case "<=": return Rt.Compare(a, b) <= 0;
                case ">=": return Rt.Compare(a, b) >= 0;
                case "~": return Rt.ToStr(a) + Rt.ToStr(b);
                default: return Arith(a, b);
            }
        }
        catch (BlinkException ex) when (!ex.IsLocated) { throw Fail(ex.Detail, ex.Hint); }
    }

    private bool Contains(object? container, object? item, bool _)
    {
        switch (container)
        {
            case null: return false;
            case string or SafeString: return Rt.ToStr(container).Contains(Rt.ToStr(item), StringComparison.Ordinal);
            case IDictionary d: return item != null && (d.Contains(item) || d.Contains(Rt.ToStr(item)));
            case IEnumerable e:
                foreach (object? x in e) { if (Rt.Equals(x, item)) { return true; } }
                return false;
            default: throw Fail($"'in' needs a string, list or dictionary on the right, but got {Rt.TypeName(container)}.");
        }
    }

    private object? Arith(object? a, object? b)
    {
        if (Rt.TryNumber(a, out object x) && Rt.TryNumber(b, out object y))
        {
            bool ints = x is long && y is long;
            long lx = ints ? (long)x : 0, ly = ints ? (long)y : 0;
            double dx = Rt.ToDouble(x), dy = Rt.ToDouble(y);
            switch (op)
            {
                case "+": return ints ? lx + ly : dx + dy;
                case "-": return ints ? lx - ly : dx - dy;
                case "*": return ints ? lx * ly : dx * dy;
                case "/":
                    if (dy == 0) { throw Fail("Division by zero."); }
                    return dx / dy;
                case "//":
                    if (dy == 0) { throw Fail("Division by zero."); }
                    return ints ? (long)Math.Floor((double)lx / ly) : Math.Floor(dx / dy);
                case "%":
                    if (dy == 0) { throw Fail("Division by zero."); }
                    return ints ? ((lx % ly) + ly) % ly : dx - (dy * Math.Floor(dx / dy));
                case "**":
                    double p = Math.Pow(dx, dy);
                    return ints && ly >= 0 && Math.Abs(p) < long.MaxValue ? (long)p : p;
            }
        }

        if (op == "+")
        {
            if (a is string or SafeString || b is string or SafeString) { return Rt.ToStr(a) + Rt.ToStr(b); }
            if (a is IList la && b is IList lb) { return la.Cast<object?>().Concat(lb.Cast<object?>()).ToList(); }
        }

        if (op == "*" && a is string sa && Rt.TryNumber(b, out object n) && n is long cnt && cnt >= 0 && cnt < 100000) { return string.Concat(Enumerable.Repeat(sa, (int)cnt)); }
        throw Fail($"Cannot use '{op}' with {Rt.TypeName(a)} and {Rt.TypeName(b)}.", op == "+" ? "To join text use the ~ operator: {{ a ~ b }}." : null);
    }
}
