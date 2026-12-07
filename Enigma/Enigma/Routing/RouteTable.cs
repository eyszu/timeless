using System.Text;

namespace Enigma.Routing;

/// <summary>A segment trie. Literals beat parameters, parameters beat wildcards, with backtracking.</summary>
internal sealed class RouteTable
{
    private const int MethodCount = 7;
    private readonly Node _root = new();

    private sealed class Node
    {
        public byte[]? Text;
        public List<Node>? Literals;
        public Node? Param;
        public Node? Wild;
        public RouteInfo?[]? ByMethod;
        public uint Mask;
    }

    public static (string[] Names, string[] Segments) ParsePattern(string pattern, string where)
    {
        if (pattern.Length == 0 || pattern[0] != '/')
        {
            throw new RouteException($"Route pattern '{pattern}' must start with '/' ({where}).");
        }

        string trimmed = pattern.Length > 1 && pattern[^1] == '/' ? pattern[..^1] : pattern;
        string[] segments = trimmed == "/" ? [] : trimmed[1..].Split('/');
        var names = new List<string>();
        for (int i = 0; i < segments.Length; i++)
        {
            string s = segments[i];
            if (s.Length == 0)
            {
                throw new RouteException($"Route pattern '{pattern}' has an empty segment ('//') ({where}).");
            }

            string? name = null;
            if (s[0] == ':')
            {
                name = s[1..];
            }
            else if (s[0] == '{' && s[^1] == '}')
            {
                name = s[1..^1];
            }
            else if (s[0] == '*')
            {
                if (i != segments.Length - 1)
                {
                    throw new RouteException($"In route '{pattern}' the wildcard '{s}' must be the last segment ({where}).");
                }

                name = s.Length == 1 ? "*" : s[1..];
            }

            if (name != null)
            {
                if (name.Length == 0)
                {
                    throw new RouteException($"Route pattern '{pattern}' has a parameter with no name ({where}).");
                }

                if (names.Contains(name))
                {
                    throw new RouteException($"Route pattern '{pattern}' uses the parameter name '{name}' twice ({where}).");
                }

                names.Add(name);
            }
        }

        if (names.Count > RouteInfo.MaxParams)
        {
            throw new RouteException($"Route pattern '{pattern}' has more than {RouteInfo.MaxParams} parameters ({where}).");
        }

        return ([.. names], segments);
    }

    public void Add(RouteInfo route, string[] segments)
    {
        Node n = _root;
        foreach (string s in segments)
        {
            if (s[0] is ':' or '{')
            {
                n = n.Param ??= new Node();
            }
            else if (s[0] == '*')
            {
                n = n.Wild ??= new Node();
            }
            else
            {
                byte[] text = Encoding.UTF8.GetBytes(s);
                Node? child = null;
                if (n.Literals != null)
                {
                    foreach (Node c in n.Literals)
                    {
                        if (c.Text.AsSpan().SequenceEqual(text))
                        {
                            child = c;
                            break;
                        }
                    }
                }

                if (child == null)
                {
                    child = new Node { Text = text };
                    (n.Literals ??= []).Add(child);
                }

                n = child;
            }
        }

        n.ByMethod ??= new RouteInfo?[MethodCount];
        RouteInfo? existing = n.ByMethod[(int)route.Method];
        if (existing != null)
        {
            throw new RouteException(
                $"Duplicate route {route}: it is registered at {existing.Location} and again at {route.Location}. " +
                "Only the first would ever run; remove one or change the path/method.");
        }

        n.ByMethod[(int)route.Method] = route;
        n.Mask |= 1u << (int)route.Method;
    }

    /// <summary>Finds the route for a request and records its parameters on the request.</summary>
    public RouteInfo? Match(Request r)
    {
        ReadOnlySpan<byte> path = r.PathBytes;
        int end = path.Length;
        if (end == 0 || path[0] != (byte)'/')
        {
            return null; // OPTIONS *
        }

        if (end > 1 && path[end - 1] == (byte)'/')
        {
            end--;
        }

        uint allow = 0;
        RouteInfo? found = Walk(_root, path, end, end == 1 ? 2 : 1, r.Verb, r, 0, ref allow);
        r.AllowMask = found == null ? allow : 0;
        return found;
    }

    private static RouteInfo? Terminal(Node n, Method m, ref uint allow)
    {
        allow |= n.Mask;
        RouteInfo?[]? by = n.ByMethod;
        if (by == null)
        {
            return null;
        }

        RouteInfo? e = by[(int)m];
        if (e == null && m == Method.Head)
        {
            e = by[(int)Method.Get];
        }

        return e;
    }

    private static RouteInfo? Walk(Node n, ReadOnlySpan<byte> path, int end, int pos, Method m, Request r, int pc, ref uint allow)
    {
        if (pos > end)
        {
            RouteInfo? hit = Terminal(n, m, ref allow);
            if (hit != null)
            {
                r.ParamCount = pc;
            }

            return hit;
        }

        int e = path[pos..end].IndexOf((byte)'/');
        e = e < 0 ? end : pos + e;
        if (e == pos)
        {
            return null; // '//'
        }

        ReadOnlySpan<byte> seg = path[pos..e];

        if (n.Literals != null)
        {
            foreach (Node c in n.Literals)
            {
                if (seg.SequenceEqual(c.Text))
                {
                    RouteInfo? res = Walk(c, path, end, e + 1, m, r, pc, ref allow);
                    if (res != null)
                    {
                        return res;
                    }

                    break;
                }
            }
        }

        if (n.Param != null && pc < RouteInfo.MaxParams)
        {
            r.ParamOff[pc] = r.PathOff + pos;
            r.ParamLen[pc] = e - pos;
            RouteInfo? res = Walk(n.Param, path, end, e + 1, m, r, pc + 1, ref allow);
            if (res != null)
            {
                return res;
            }
        }

        if (n.Wild != null && pc < RouteInfo.MaxParams)
        {
            RouteInfo? hit = Terminal(n.Wild, m, ref allow);
            if (hit != null)
            {
                r.ParamOff[pc] = r.PathOff + pos;
                r.ParamLen[pc] = end - pos;
                r.ParamCount = pc + 1;
                return hit;
            }
        }

        return null;
    }
}
