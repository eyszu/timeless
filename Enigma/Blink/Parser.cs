namespace Blink;

internal sealed class TokenStream(Source src, List<Tok> toks)
{
    private int _i;

    public Source Src => src;

    public Tok Peek => toks[_i];

    public Tok Next() => toks[Math.Min(_i++, toks.Count - 1)];

    public bool AtEnd => Peek.Kind == TokKind.End;

    public bool IsOp(string op) => Peek.Kind == TokKind.Op && Peek.Text == op;

    public bool IsName(string name) => Peek.Kind == TokKind.Name && Peek.Text == name;

    public bool AcceptOp(string op) { if (IsOp(op)) { _i++; return true; } return false; }

    public bool AcceptName(string name) { if (IsName(name)) { _i++; return true; } return false; }

    public Tok Lookahead(int n) => toks[Math.Min(_i + n, toks.Count - 1)];

    public BlinkException Error(string msg, int pos, string? hint = null)
    {
        var ex = new BlinkException(msg, hint);
        (int line, int col) = src.Locate(pos);
        ex.Locate(src, line, col);
        return ex;
    }

    public void ExpectOp(string op, string? context = null)
    {
        if (!AcceptOp(op)) { throw Error($"Expected '{op}'{(context != null ? " " + context : "")} but found {Describe(Peek)}.", Peek.Pos); }
    }

    public string ExpectName(string what)
    {
        if (Peek.Kind != TokKind.Name) { throw Error($"Expected {what} but found {Describe(Peek)}.", Peek.Pos); }
        return Next().Text;
    }

    public void ExpectEnd(string tag)
    {
        if (!AtEnd) { throw Error($"Unexpected {Describe(Peek)} in '{tag}'.", Peek.Pos); }
    }

    public static string Describe(Tok t) => t.Kind == TokKind.End ? "the end of the tag" : $"'{t.Text}'";
}

internal sealed class Parser
{
    private static readonly string[] Tags = ["if", "elif", "else", "endif", "for", "endfor", "set", "endset", "block", "endblock", "extends", "include", "import", "from", "macro", "endmacro", "raw"];
    private static readonly string[] Keywords = ["and", "or", "not", "in", "is", "if", "else", "true", "false", "none", "True", "False", "None"];

    private readonly Source _src;
    private readonly BlinkEngine _engine;
    private readonly List<Seg> _segs;
    private int _i;
    private readonly List<BlockNode> _blocks = [];
    private ExtendsNode? _extends;

    private Parser(Source src, BlinkEngine engine)
    {
        _src = src;
        _engine = engine;
        _segs = Lexer.Split(src, engine.Options);
    }

    public static Template Parse(Source src, BlinkEngine engine)
    {
        var p = new Parser(src, engine);
        Node[] nodes = p.ParseBody([], null, 0, out _);
        return new Template(engine, src, nodes, p._blocks, p._extends);
    }

    private T At<T>(T node, int pos) where T : Node
    {
        node.Src = _src;
        node.Pos = pos;
        return node;
    }

    private T AtE<T>(T e, int pos) where T : Expr
    {
        e.Src = _src;
        e.Pos = pos;
        return e;
    }

    private BlinkException Err(string msg, int pos, string? hint = null)
    {
        var ex = new BlinkException(msg, hint);
        (int line, int col) = _src.Locate(pos);
        ex.Locate(_src, line, col);
        return ex;
    }

    /// <summary>Parses until one of <paramref name="endTags"/> (not consumed: returned as <paramref name="end"/>), or the end of the template.</summary>
    private Node[] ParseBody(string[] endTags, string? openTag, int openPos, out TokenStream? end)
    {
        var nodes = new List<Node>();
        end = null;
        while (_i < _segs.Count)
        {
            Seg s = _segs[_i++];
            switch (s.Kind)
            {
                case SegKind.Text:
                    nodes.Add(At(new TextNode(s.Text), s.Pos));
                    break;
                case SegKind.Comment:
                    break;
                case SegKind.Var:
                {
                    var ts = new TokenStream(_src, Tokenizer.Run(_src, s.Start, s.End));
                    if (ts.AtEnd) { throw Err("Empty '{{ }}': there is nothing to print.", s.Pos, "Put a variable or expression inside, e.g. {{ name }}."); }
                    Expr e = ParseExpr(ts);
                    ts.ExpectEnd("{{ }}");
                    nodes.Add(At(new OutputNode(e), e.Pos));
                    break;
                }

                default:
                {
                    var ts = new TokenStream(_src, Tokenizer.Run(_src, s.Start, s.End));
                    if (ts.AtEnd) { throw Err("Empty '{% %}' tag.", s.Pos, $"Tags are: {string.Join(", ", Tags.Where(t => !t.StartsWith("end")))}."); }
                    Tok tag = ts.Peek;
                    if (tag.Kind != TokKind.Name) { throw Err($"A tag must start with its name, but found {TokenStream.Describe(tag)}.", tag.Pos); }
                    if (Array.IndexOf(endTags, tag.Text) >= 0) { end = ts; return [.. nodes]; }
                    ts.Next();
                    nodes.Add(ParseTag(tag, ts, s));
                    break;
                }
            }
        }

        if (openTag != null)
        {
            string closer = openTag == "if" ? "endif" : "end" + openTag;
            throw Err($"The '{{% {openTag} %}}' tag is never closed.", openPos, $"Add {{% {closer} %}} where it should end.");
        }

        return [.. nodes];
    }

    private Node ParseTag(Tok tag, TokenStream ts, Seg seg)
    {
        int pos = tag.Pos;
        switch (tag.Text)
        {
            case "if":
            {
                var branches = new List<(Expr, Node[])>();
                Node[]? orElse = null;
                Expr cond = ParseExpr(ts);
                ts.ExpectEnd("if");
                for (;;)
                {
                    Node[] body = ParseBody(["elif", "else", "endif"], "if", pos, out TokenStream? end);
                    branches.Add((cond, body));
                    string which = end!.Next().Text;
                    if (which == "elif") { cond = ParseExpr(end); end.ExpectEnd("elif"); continue; }
                    end.ExpectEnd(which);
                    if (which == "else")
                    {
                        orElse = ParseBody(["endif"], "if", pos, out TokenStream? e2);
                        e2!.Next();
                        e2.ExpectEnd("endif");
                    }

                    break;
                }

                return At(new IfNode([.. branches], orElse), pos);
            }

            case "for":
            {
                var targets = new List<string> { ts.ExpectName("a loop variable name") };
                while (ts.AcceptOp(",")) { targets.Add(ts.ExpectName("a loop variable name")); }
                if (!ts.AcceptName("in")) { throw ts.Error($"Expected 'in' after the loop variable but found {TokenStream.Describe(ts.Peek)}.", ts.Peek.Pos, "Write {% for item in items %}."); }
                Expr iter = ParseOr(ts);
                Expr? filter = ts.AcceptName("if") ? ParseOr(ts) : null;
                ts.ExpectEnd("for");
                Node[] body = ParseBody(["else", "endfor"], "for", pos, out TokenStream? end);
                Node[]? orElse = null;
                string which = end!.Next().Text;
                end.ExpectEnd(which);
                if (which == "else")
                {
                    orElse = ParseBody(["endfor"], "for", pos, out TokenStream? e2);
                    e2!.Next();
                    e2.ExpectEnd("endfor");
                }

                return At(new ForNode([.. targets], iter, filter, body, orElse), pos);
            }

            case "set":
            {
                Expr target = ParsePostfix(ts, noCalls: true);
                if (target is not (NameExpr or MemberExpr { Target: NameExpr }))
                {
                    throw ts.Error("You can only 'set' a variable name (or name.attribute of a namespace).", target.Pos);
                }

                if (ts.AcceptOp("="))
                {
                    Expr value = ParseExpr(ts);
                    ts.ExpectEnd("set");
                    return At(new SetNode(target, value), pos);
                }

                if (target is not NameExpr n) { throw ts.Error("Expected '=' after the variable name.", ts.Peek.Pos); }
                ts.ExpectEnd("set");
                Node[] body = ParseBody(["endset"], "set", pos, out TokenStream? end);
                end!.Next();
                end.ExpectEnd("endset");
                return At(new SetBlockNode(n.Name, body), pos);
            }

            case "block":
            {
                string name = ts.ExpectName("a block name");
                ts.AcceptName("scoped");
                ts.ExpectEnd("block");
                if (_blocks.Any(b => b.Name == name)) { throw Err($"The block '{name}' is defined twice in this template.", pos, "Block names must be unique within one template."); }
                var node = At(new BlockNode(name, []), pos);
                _blocks.Add(node);
                Node[] body = ParseBody(["endblock"], "block", pos, out TokenStream? end);
                end!.Next();
                if (end.Peek.Kind == TokKind.Name)
                {
                    string closing = end.Next().Text;
                    if (closing != name) { throw end.Error($"'{{% endblock {closing} %}}' does not match '{{% block {name} %}}'.", end.Peek.Pos); }
                }

                end.ExpectEnd("endblock");
                var real = At(new BlockNode(name, body), pos);
                _blocks[_blocks.IndexOf(node)] = real;
                return real;
            }

            case "extends":
            {
                if (_extends != null) { throw Err("A template can only 'extends' one parent.", pos); }
                Expr parent = ParseExpr(ts);
                ts.ExpectEnd("extends");
                _extends = At(new ExtendsNode(parent), pos);
                return _extends;
            }

            case "include":
            {
                Expr name = ParseExpr(ts);
                bool ignore = false;
                if (ts.AcceptName("ignore")) { if (!ts.AcceptName("missing")) { throw ts.Error("Expected 'missing' after 'ignore'.", ts.Peek.Pos); } ignore = true; }
                if (ts.AcceptName("with") || ts.AcceptName("without")) { ts.AcceptName("context"); }
                ts.ExpectEnd("include");
                return At(new IncludeNode(name, ignore), pos);
            }

            case "import":
            {
                Expr name = ParseExpr(ts);
                if (!ts.AcceptName("as")) { throw ts.Error("Expected 'as' after the template name.", ts.Peek.Pos, "Write {% import \"forms.html\" as forms %}."); }
                string alias = ts.ExpectName("a name");
                ts.ExpectEnd("import");
                return At(new ImportNode(name, alias, null), pos);
            }

            case "from":
            {
                Expr name = ParseExpr(ts);
                if (!ts.AcceptName("import")) { throw ts.Error("Expected 'import' after the template name.", ts.Peek.Pos, "Write {% from \"forms.html\" import input, label %}."); }
                var names = new List<(string, string)>();
                do
                {
                    string what = ts.ExpectName("a name to import");
                    names.Add((what, ts.AcceptName("as") ? ts.ExpectName("a name") : what));
                }
                while (ts.AcceptOp(","));
                ts.ExpectEnd("from");
                return At(new ImportNode(name, "", [.. names]), pos);
            }

            case "macro":
            {
                string name = ts.ExpectName("a macro name");
                var ps = new List<string>();
                var defaults = new List<Expr?>();
                ts.ExpectOp("(", "after the macro name");
                while (!ts.IsOp(")"))
                {
                    ps.Add(ts.ExpectName("a parameter name"));
                    defaults.Add(ts.AcceptOp("=") ? ParseExpr(ts) : null);
                    if (!ts.AcceptOp(",")) { break; }
                }

                ts.ExpectOp(")", "to close the macro parameters");
                ts.ExpectEnd("macro");
                Node[] body = ParseBody(["endmacro"], "macro", pos, out TokenStream? end);
                end!.Next();
                if (end.Peek.Kind == TokKind.Name) { end.Next(); }
                end.ExpectEnd("endmacro");
                return At(new MacroNode(name, [.. ps], [.. defaults], body), pos);
            }

            default:
            {
                if (tag.Text.StartsWith("end") || tag.Text is "elif" or "else")
                {
                    throw Err($"Unexpected '{{% {tag.Text} %}}': there is no open tag for it to close.", pos,
                        "Check that every {% if %}, {% for %}, {% block %} and {% macro %} is closed in the right order.");
                }

                string? near = Suggest.Closest(tag.Text, Tags.Where(t => !t.StartsWith("end") && t is not ("elif" or "else")));
                throw Err($"Unknown tag '{{% {tag.Text} %}}'.", pos,
                    (near != null ? $"Did you mean '{near}'? " : "") + "Tags are: if, for, set, block, extends, include, import, from, macro, raw.");
            }
        }
    }

    // ================================================================ expressions

    private Expr ParseExpr(TokenStream ts)
    {
        Expr e = ParseOr(ts);
        if (ts.IsName("if"))
        {
            int pos = ts.Next().Pos;
            Expr cond = ParseOr(ts);
            Expr? no = ts.AcceptName("else") ? ParseExpr(ts) : null;
            return AtE(new TernaryExpr(cond, e, no), pos);
        }

        return e;
    }

    private Expr ParseOr(TokenStream ts)
    {
        Expr l = ParseAnd(ts);
        while (ts.IsName("or")) { int p = ts.Next().Pos; l = AtE(new OrExpr(l, ParseAnd(ts)), p); }
        return l;
    }

    private Expr ParseAnd(TokenStream ts)
    {
        Expr l = ParseNot(ts);
        while (ts.IsName("and")) { int p = ts.Next().Pos; l = AtE(new AndExpr(l, ParseNot(ts)), p); }
        return l;
    }

    private Expr ParseNot(TokenStream ts)
    {
        if (ts.IsName("not") && !(ts.Lookahead(1).Kind == TokKind.Name && ts.Lookahead(1).Text == "in"))
        {
            int p = ts.Next().Pos;
            return AtE(new NotExpr(ParseNot(ts)), p);
        }

        return ParseCompare(ts);
    }

    private Expr ParseCompare(TokenStream ts)
    {
        Expr l = ParseAdd(ts);
        for (;;)
        {
            Tok t = ts.Peek;
            if (t.Kind == TokKind.Op && t.Text is "==" or "!=" or "<" or ">" or "<=" or ">=")
            {
                ts.Next();
                l = AtE(new BinaryExpr(t.Text, l, ParseAdd(ts)), t.Pos);
            }
            else if (t.Kind == TokKind.Name && t.Text == "in")
            {
                ts.Next();
                l = AtE(new BinaryExpr("in", l, ParseAdd(ts)), t.Pos);
            }
            else if (t.Kind == TokKind.Name && t.Text == "not" && ts.Lookahead(1) is { Kind: TokKind.Name, Text: "in" })
            {
                ts.Next();
                ts.Next();
                l = AtE(new BinaryExpr("not in", l, ParseAdd(ts)), t.Pos);
            }
            else if (t.Kind == TokKind.Name && t.Text == "is")
            {
                ts.Next();
                bool negate = ts.AcceptName("not");
                Tok nameTok = ts.Peek;
                string name = ts.ExpectName("a test name (such as defined, none, even)");
                if (name is not ("defined" or "undefined") && !_engine.Tests.ContainsKey(name))
                {
                    string? near = Suggest.Closest(name, _engine.Tests.Keys);
                    throw ts.Error($"Unknown test '{name}'.", nameTok.Pos, (near != null ? $"Did you mean '{near}'? " : "") + $"Tests are: {string.Join(", ", _engine.Tests.Keys.Order())}.");
                }

                var args = new List<Expr>();
                if (ts.AcceptOp("("))
                {
                    while (!ts.IsOp(")")) { args.Add(ParseExpr(ts)); if (!ts.AcceptOp(",")) { break; } }
                    ts.ExpectOp(")");
                }

                l = AtE(new TestExpr(l, name, [.. args], negate), t.Pos);
            }
            else { return l; }
        }
    }

    private Expr ParseAdd(TokenStream ts)
    {
        Expr l = ParseMul(ts);
        while (ts.Peek.Kind == TokKind.Op && ts.Peek.Text is "+" or "-" or "~")
        {
            Tok t = ts.Next();
            l = AtE(new BinaryExpr(t.Text, l, ParseMul(ts)), t.Pos);
        }

        return l;
    }

    private Expr ParseMul(TokenStream ts)
    {
        Expr l = ParseUnary(ts);
        while (ts.Peek.Kind == TokKind.Op && ts.Peek.Text is "*" or "/" or "//" or "%")
        {
            Tok t = ts.Next();
            l = AtE(new BinaryExpr(t.Text, l, ParseUnary(ts)), t.Pos);
        }

        return l;
    }

    // Like Jinja, a filter applies after unary minus: -3|abs is abs(-3).
    private Expr ParseUnary(TokenStream ts, bool withFilters = true)
    {
        if (ts.IsOp("-") || ts.IsOp("+"))
        {
            Tok t = ts.Next();
            Expr node = AtE(new UnaryExpr(t.Text[0], ParseUnary(ts, false)), t.Pos);
            return withFilters ? ParsePostfix(ts, false, node) : node;
        }

        Expr b = ParsePostfix(ts, false, null, !withFilters);
        if (ts.IsOp("**"))
        {
            Tok t = ts.Next();
            return AtE(new BinaryExpr("**", b, ParseUnary(ts)), t.Pos);
        }

        return b;
    }

    private Expr ParsePostfix(TokenStream ts, bool noCalls = false, Expr? start = null, bool noFilters = false)
    {
        Expr e = start ?? ParsePrimary(ts);
        for (;;)
        {
            Tok t = ts.Peek;
            if (t.Kind != TokKind.Op) { return e; }
            if (t.Text == ".")
            {
                ts.Next();
                Tok nameTok = ts.Peek;
                string name = nameTok.Kind == TokKind.Number ? ts.Next().Text : ts.ExpectName("a property name after '.'");
                e = AtE(new MemberExpr(e, name), e.Pos);
            }
            else if (t.Text == "[" && !noCalls)
            {
                ts.Next();
                Expr idx = ParseExpr(ts);
                ts.ExpectOp("]", "to close the index");
                e = AtE(new IndexExpr(e, idx), e.Pos);
            }
            else if (t.Text == "(" && !noCalls)
            {
                ts.Next();
                (Expr[] args, (string, Expr)[] named) = ParseArgs(ts);
                e = AtE(new CallExpr(e, args, named), e.Pos);
            }
            else if (t.Text == "|" && !noCalls && !noFilters)
            {
                ts.Next();
                Tok nameTok = ts.Peek;
                string name = ts.ExpectName("a filter name after '|'");
                if (!_engine.Filters.ContainsKey(name))
                {
                    string? near = Suggest.Closest(name, _engine.Filters.Keys);
                    throw ts.Error($"Unknown filter '{name}'.", nameTok.Pos, (near != null ? $"Did you mean '{near}'? " : "") + "Register your own with engine.AddFilter(\"" + name + "\", ...).");
                }

                Expr[] args = [];
                (string, Expr)[] named = [];
                if (ts.AcceptOp("(")) { (args, named) = ParseArgs(ts); }
                e = AtE(new FilterExpr(e, name, args, named), e.Pos);
            }
            else { return e; }
        }
    }

    private (Expr[], (string, Expr)[]) ParseArgs(TokenStream ts)
    {
        var args = new List<Expr>();
        var named = new List<(string, Expr)>();
        while (!ts.IsOp(")"))
        {
            if (ts.Peek.Kind == TokKind.Name && ts.Lookahead(1) is { Kind: TokKind.Op, Text: "=" })
            {
                string n = ts.Next().Text;
                ts.Next();
                named.Add((n, ParseExpr(ts)));
            }
            else
            {
                if (named.Count > 0) { throw ts.Error("A positional argument cannot follow a named one.", ts.Peek.Pos); }
                args.Add(ParseExpr(ts));
            }

            if (!ts.AcceptOp(",")) { break; }
        }

        ts.ExpectOp(")", "to close the argument list");
        return ([.. args], [.. named]);
    }

    private Expr ParsePrimary(TokenStream ts)
    {
        Tok t = ts.Next();
        switch (t.Kind)
        {
            case TokKind.Number: return AtE(new Lit(t.Value), t.Pos);
            case TokKind.String: return AtE(new Lit(t.Value), t.Pos);
            case TokKind.Name:
                switch (t.Text)
                {
                    case "true" or "True": return AtE(new Lit(true), t.Pos);
                    case "false" or "False": return AtE(new Lit(false), t.Pos);
                    case "none" or "None" or "null": return AtE(new Lit(null), t.Pos);
                }

                if (Array.IndexOf(Keywords, t.Text) >= 0) { throw ts.Error($"Unexpected '{t.Text}': a value was expected here.", t.Pos); }
                return AtE(new NameExpr(t.Text), t.Pos);
            case TokKind.Op when t.Text == "(":
            {
                Expr first = ParseExpr(ts);
                if (ts.IsOp(","))
                {
                    var items = new List<Expr> { first };
                    while (ts.AcceptOp(",")) { if (ts.IsOp(")")) { break; } items.Add(ParseExpr(ts)); }
                    ts.ExpectOp(")");
                    return AtE(new ListExpr([.. items]), t.Pos);
                }

                ts.ExpectOp(")", "to close the parenthesis");
                return first;
            }

            case TokKind.Op when t.Text == "[":
            {
                var items = new List<Expr>();
                while (!ts.IsOp("]")) { items.Add(ParseExpr(ts)); if (!ts.AcceptOp(",")) { break; } }
                ts.ExpectOp("]", "to close the list");
                return AtE(new ListExpr([.. items]), t.Pos);
            }

            case TokKind.Op when t.Text == "{":
            {
                var pairs = new List<(Expr, Expr)>();
                while (!ts.IsOp("}"))
                {
                    Expr k = ParseExpr(ts);
                    ts.ExpectOp(":", "between a dictionary key and its value");
                    pairs.Add((k, ParseExpr(ts)));
                    if (!ts.AcceptOp(",")) { break; }
                }

                ts.ExpectOp("}", "to close the dictionary");
                return AtE(new DictExpr([.. pairs]), t.Pos);
            }

            default:
                throw ts.Error($"Unexpected {TokenStream.Describe(t)}: a value was expected here.", t.Pos,
                    t.Kind == TokKind.End ? "The expression seems to be unfinished." : null);
        }
    }
}
