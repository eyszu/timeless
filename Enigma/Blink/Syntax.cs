using System.Text;
using System.Text.RegularExpressions;

namespace Blink;

/// <summary>A template problem with the template name, line, column, a source snippet and (often) a hint on how to fix it.</summary>
public sealed class BlinkException : Exception
{
    private string? _message;

    public BlinkException(string message, string? hint = null, Exception? inner = null) : base(message, inner)
    {
        Detail = message;
        Hint = hint;
    }

    /// <summary>The problem, without location or snippet.</summary>
    public string Detail { get; }

    public string? Hint { get; internal set; }

    public string? TemplateName { get; private set; }

    public int Line { get; private set; }

    public int Column { get; private set; }

    /// <summary>The offending line(s) with a caret under the column.</summary>
    public string? Snippet { get; private set; }

    public bool IsLocated => Line > 0;

    /// <summary>One line: where and what.</summary>
    public string Summary => Line > 0 ? $"Template error in {TemplateName} at line {Line}, column {Column}: {Detail}" : $"Template error: {Detail}";

    public override string Message => _message ??= Compose();

    internal void Locate(Source src, int line, int column)
    {
        if (Line > 0) { return; }
        TemplateName = src.Name;
        Line = line;
        Column = column;
        Snippet = src.Snippet(line, column);
        _message = null;
    }

    private string Compose()
    {
        var sb = new StringBuilder(Summary);
        if (Snippet != null) { sb.Append('\n').Append(Snippet); }
        if (Hint != null) { sb.Append("\nHint: ").Append(Hint); }
        return sb.ToString();
    }
}

internal sealed class Source
{
    private readonly int[] _lineStarts;

    public Source(string name, string text)
    {
        Name = name;
        Text = text;
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') { starts.Add(i + 1); }
        }

        _lineStarts = [.. starts];
    }

    public string Name { get; }

    public string Text { get; }

    public (int Line, int Col) Locate(int pos)
    {
        int idx = Array.BinarySearch(_lineStarts, pos);
        if (idx < 0) { idx = ~idx - 1; }
        return (idx + 1, pos - _lineStarts[idx] + 1);
    }

    public string LineText(int line)
    {
        if (line < 1 || line > _lineStarts.Length) { return ""; }
        int start = _lineStarts[line - 1];
        int end = line < _lineStarts.Length ? _lineStarts[line] : Text.Length;
        return Text[start..end].TrimEnd('\r', '\n');
    }

    public string Snippet(int line, int col)
    {
        int first = Math.Max(1, line - 2), last = Math.Min(_lineStarts.Length, line + 1);
        int width = last.ToString().Length;
        var sb = new StringBuilder();
        for (int n = first; n <= last; n++)
        {
            string text = LineText(n).Replace("\t", " ");
            sb.Append(' ').Append(n.ToString().PadLeft(width)).Append(" | ").Append(text).Append('\n');
            if (n == line)
            {
                sb.Append(' ').Append(new string(' ', width)).Append(" | ").Append(new string(' ', Math.Max(0, col - 1))).Append("^\n");
            }
        }

        return sb.ToString().TrimEnd('\n');
    }
}

internal enum SegKind { Text, Var, Block, Comment }

internal sealed class Seg
{
    public SegKind Kind;
    public string Text = "";
    public int Start, End, Pos;
}

internal static class Lexer
{
    private static readonly Regex EndRaw = new(@"\{%-?\s*endraw\s*-?%\}", RegexOptions.Compiled);

    private static BlinkException Fail(Source src, int pos, string msg, string? hint = null)
    {
        var ex = new BlinkException(msg, hint);
        (int line, int col) = src.Locate(pos);
        ex.Locate(src, line, col);
        return ex;
    }

    /// <summary>Splits the template into text and {{ }} / {% %} / {# #} parts, applying whitespace control.</summary>
    public static List<Seg> Split(Source src, BlinkOptions o)
    {
        string t = src.Text;
        var segs = new List<Seg>();
        int i = 0, n = t.Length;
        bool trimNext = false;
        while (i < n)
        {
            int idx = NextTag(t, i);
            string chunk = idx < 0 ? t[i..] : t[i..idx];
            if (trimNext) { chunk = chunk.TrimStart(); trimNext = false; }
            if (idx < 0)
            {
                if (chunk.Length > 0) { segs.Add(new Seg { Kind = SegKind.Text, Text = chunk, Pos = i }); }
                break;
            }

            char kind = t[idx + 1];
            bool dashOpen = idx + 2 < n && t[idx + 2] == '-';
            if (dashOpen) { chunk = chunk.TrimEnd(); }
            else if (kind != '{' && o.LStripBlocks) { chunk = StripLineStart(chunk); }
            if (chunk.Length > 0) { segs.Add(new Seg { Kind = SegKind.Text, Text = chunk, Pos = i }); }

            int contentStart = idx + 2 + (dashOpen ? 1 : 0);
            string close = kind == '{' ? "}}" : kind == '%' ? "%}" : "#}";
            int endIdx = FindClose(t, contentStart, close, kind != '#');
            if (endIdx < 0)
            {
                string what = kind == '{' ? "{{" : kind == '%' ? "{%" : "{#";
                throw Fail(src, idx, $"Unclosed '{what}': no matching '{close}' found.", $"Add '{close}' to finish this tag.");
            }

            int contentEnd = endIdx;
            bool dashClose = contentEnd > contentStart && t[contentEnd - 1] == '-';
            if (dashClose) { contentEnd--; trimNext = true; }
            i = endIdx + 2;
            if (kind == '%' && o.TrimBlocks && !dashClose) { i = SkipNewline(t, i); }

            if (kind == '#')
            {
                segs.Add(new Seg { Kind = SegKind.Comment, Start = contentStart, End = contentEnd, Pos = idx });
                continue;
            }

            if (kind == '%' && t[contentStart..contentEnd].Trim() == "raw")
            {
                Match m = EndRaw.Match(t, i);
                if (!m.Success) { throw Fail(src, idx, "'{% raw %}' is never closed.", "Add '{% endraw %}'."); }
                if (m.Index > i) { segs.Add(new Seg { Kind = SegKind.Text, Text = t[i..m.Index], Pos = i }); }
                i = m.Index + m.Length;
                continue;
            }

            segs.Add(new Seg { Kind = kind == '{' ? SegKind.Var : SegKind.Block, Start = contentStart, End = contentEnd, Pos = idx });
        }

        return segs;
    }

    private static int NextTag(string t, int from)
    {
        for (int i = from; i < t.Length - 1; i++)
        {
            if (t[i] == '{' && (t[i + 1] is '{' or '%' or '#')) { return i; }
        }

        return -1;
    }

    private static int SkipNewline(string t, int i)
    {
        if (i < t.Length && t[i] == '\n') { return i + 1; }
        if (i + 1 < t.Length && t[i] == '\r' && t[i + 1] == '\n') { return i + 2; }
        return i;
    }

    private static string StripLineStart(string chunk)
    {
        int nl = chunk.LastIndexOf('\n');
        string last = nl < 0 ? chunk : chunk[(nl + 1)..];
        if (last.Length > 0 && last.All(c => c is ' ' or '\t'))
        {
            return nl < 0 ? "" : chunk[..(nl + 1)];
        }

        return chunk;
    }

    private static int FindClose(string t, int from, string close, bool quoteAware)
    {
        char quote = '\0';
        for (int i = from; i < t.Length - 1; i++)
        {
            char c = t[i];
            if (quote != '\0')
            {
                if (c == '\\') { i++; }
                else if (c == quote) { quote = '\0'; }
                continue;
            }

            if (quoteAware && (c == '"' || c == '\'')) { quote = c; continue; }
            if (c == close[0] && t[i + 1] == close[1]) { return i; }
        }

        return -1;
    }
}

internal enum TokKind { Name, Number, String, Op, End }

internal readonly record struct Tok(TokKind Kind, string Text, object? Value, int Pos);

internal static class Tokenizer
{
    private static readonly string[] TwoChar = ["==", "!=", "<=", ">=", "//", "**"];
    private const string OneChar = "+-*/%<>=|.,:()[]{}~";

    public static List<Tok> Run(Source src, int start, int end)
    {
        string t = src.Text;
        var toks = new List<Tok>();
        int i = start;
        while (i < end)
        {
            char c = t[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (char.IsLetter(c) || c == '_')
            {
                int s = i;
                while (i < end && (char.IsLetterOrDigit(t[i]) || t[i] == '_')) { i++; }
                toks.Add(new Tok(TokKind.Name, t[s..i], null, s));
            }
            else if (char.IsDigit(c))
            {
                int s = i;
                bool isFloat = false;
                while (i < end && char.IsDigit(t[i])) { i++; }
                if (i + 1 < end && t[i] == '.' && char.IsDigit(t[i + 1]))
                {
                    isFloat = true;
                    i++;
                    while (i < end && char.IsDigit(t[i])) { i++; }
                }

                string num = t[s..i];
                object value = isFloat ? (object)double.Parse(num, System.Globalization.CultureInfo.InvariantCulture) : long.TryParse(num, out long l) ? (object)l : double.Parse(num, System.Globalization.CultureInfo.InvariantCulture);
                toks.Add(new Tok(TokKind.Number, num, value, s));
            }
            else if (c is '"' or '\'')
            {
                int s = i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < end)
                {
                    char d = t[i++];
                    if (d == c) { closed = true; break; }
                    if (d == '\\' && i < end)
                    {
                        char e = t[i++];
                        sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => e });
                    }
                    else { sb.Append(d); }
                }

                if (!closed) { throw Err(src, s, "This string is never closed.", $"Add a closing {c}."); }
                toks.Add(new Tok(TokKind.String, sb.ToString(), sb.ToString(), s));
            }
            else
            {
                string? op = null;
                if (i + 1 < end)
                {
                    string two = t.Substring(i, 2);
                    if (Array.IndexOf(TwoChar, two) >= 0) { op = two; }
                }

                if (op == null && OneChar.Contains(c)) { op = c.ToString(); }
                if (op == null) { throw Err(src, i, $"Unexpected character '{c}'."); }
                toks.Add(new Tok(TokKind.Op, op, null, i));
                i += op.Length;
            }
        }

        toks.Add(new Tok(TokKind.End, "", null, end));
        return toks;
    }

    private static BlinkException Err(Source src, int pos, string msg, string? hint = null)
    {
        var ex = new BlinkException(msg, hint);
        (int line, int col) = src.Locate(pos);
        ex.Locate(src, line, col);
        return ex;
    }
}

internal static class Suggest
{
    /// <summary>"Did you mean 'x'?" for the closest candidate, or null.</summary>
    public static string? Closest(string name, IEnumerable<string> candidates)
    {
        string? best = null;
        int bestDist = int.MaxValue;
        foreach (string c in candidates)
        {
            int d = Distance(name.ToLowerInvariant(), c.ToLowerInvariant());
            if (d < bestDist) { bestDist = d; best = c; }
        }

        return best != null && bestDist <= Math.Max(2, name.Length / 3) ? best : null;
    }

    private static int Distance(string a, string b)
    {
        int[] prev = new int[b.Length + 1], cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) { prev[j] = j; }
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }
}
