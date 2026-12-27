using System.Globalization;

namespace Hmis.Api.Hr;

/// <summary>
/// A small, safe expression language for salary heads (change 103). Numbers, head codes (BASIC, HRA …), GROSS and CTC,
/// + - * / and brackets, a postfix % (12% = 0.12), comparisons (&lt; &lt;= &gt; &gt;= = &lt;&gt;) giving 1 or 0, and
/// MIN, MAX, ROUND(x[, digits]), FLOOR, CEIL, ABS, IF(condition, then, else).
/// Example: MIN((BASIC + DA) * 12%, 1800)
/// </summary>
public sealed class PayFormula
{
    private abstract record Node;
    private sealed record Num(decimal V) : Node;
    private sealed record Ref(string Code) : Node;
    private sealed record Neg(Node X) : Node;
    private sealed record Bin(char Op, Node A, Node B) : Node;
    private sealed record Cmp(string Op, Node A, Node B) : Node;
    private sealed record Call(string Fn, List<Node> Args) : Node;

    private readonly Node _root;
    public string Text { get; }
    public IReadOnlyCollection<string> Refs { get; }

    private PayFormula(string text, Node root, HashSet<string> refs) { Text = text; _root = root; Refs = refs; }

    public sealed class Error : Exception { public Error(string m) : base(m) { } }

    private static readonly HashSet<string> Fns = new(StringComparer.Ordinal) { "MIN", "MAX", "ROUND", "FLOOR", "CEIL", "ABS", "IF" };
    public static bool IsReserved(string code) => Fns.Contains(code) || code is "GROSS" or "CTC";

    public static PayFormula Parse(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) throw new Error("Write the formula");
        if (s.Length > 300) throw new Error("The formula is too long");
        var p = new Parser(s.ToUpperInvariant());
        var refs = new HashSet<string>(StringComparer.Ordinal);
        p.Refs = refs;
        var n = p.Compare();
        p.Skip();
        if (p.Pos < p.S.Length) throw new Error($"Check the formula near \"{s[p.Pos..]}\"");
        return new PayFormula(s, n, refs);
    }

    public decimal Eval(Func<string, decimal> get) => Ev(_root, get);

    private static decimal Div(decimal a, decimal b) => b == 0 ? 0 : a / b;
    private static decimal Ev(Node n, Func<string, decimal> get) => n switch
    {
        Num x => x.V,
        Ref r => get(r.Code),
        Neg g => -Ev(g.X, get),
        Bin b => b.Op switch
        {
            '+' => Ev(b.A, get) + Ev(b.B, get),
            '-' => Ev(b.A, get) - Ev(b.B, get),
            '*' => Ev(b.A, get) * Ev(b.B, get),
            _ => Div(Ev(b.A, get), Ev(b.B, get))
        },
        Cmp c => (c.Op switch
        {
            "<" => Ev(c.A, get) < Ev(c.B, get), "<=" => Ev(c.A, get) <= Ev(c.B, get),
            ">" => Ev(c.A, get) > Ev(c.B, get), ">=" => Ev(c.A, get) >= Ev(c.B, get),
            "=" => Ev(c.A, get) == Ev(c.B, get), _ => Ev(c.A, get) != Ev(c.B, get)
        }) ? 1 : 0,
        Call f => f.Fn switch
        {
            "MIN" => f.Args.Select(a => Ev(a, get)).Min(),
            "MAX" => f.Args.Select(a => Ev(a, get)).Max(),
            "ROUND" => Math.Round(Ev(f.Args[0], get), f.Args.Count > 1 ? (int)Math.Clamp(Ev(f.Args[1], get), 0, 4) : 0, MidpointRounding.AwayFromZero),
            "FLOOR" => Math.Floor(Ev(f.Args[0], get)),
            "CEIL" => Math.Ceiling(Ev(f.Args[0], get)),
            "ABS" => Math.Abs(Ev(f.Args[0], get)),
            _ => Ev(f.Args[0], get) != 0 ? Ev(f.Args[1], get) : Ev(f.Args[2], get)
        },
        _ => 0
    };

    private sealed class Parser
    {
        public readonly string S; public int Pos; public HashSet<string> Refs = new();
        public Parser(string s) { S = s; }
        public void Skip() { while (Pos < S.Length && char.IsWhiteSpace(S[Pos])) Pos++; }
        private bool Eat(string t) { Skip(); if (string.CompareOrdinal(S, Pos, t, 0, t.Length) == 0) { Pos += t.Length; return true; } return false; }

        public Node Compare()
        {
            var a = Sum();
            foreach (var op in new[] { "<=", ">=", "<>", "<", ">", "=" })
                if (Eat(op)) return new Cmp(op, a, Sum());
            return a;
        }
        private Node Sum()
        {
            var a = Product();
            while (true)
            {
                if (Eat("+")) a = new Bin('+', a, Product());
                else if (Eat("-")) a = new Bin('-', a, Product());
                else return a;
            }
        }
        private Node Product()
        {
            var a = Unary();
            while (true)
            {
                if (Eat("*")) a = new Bin('*', a, Unary());
                else if (Eat("/")) a = new Bin('/', a, Unary());
                else return a;
            }
        }
        private Node Unary() => Eat("-") ? new Neg(Unary()) : Eat("+") ? Unary() : Postfix();
        private Node Postfix()
        {
            var a = Atom();
            while (Eat("%")) a = new Bin('/', a, new Num(100));
            return a;
        }
        private Node Atom()
        {
            Skip();
            if (Pos >= S.Length) throw new Error("The formula ends too soon");
            var ch = S[Pos];
            if (ch == '(') { Pos++; var n = Compare(); if (!Eat(")")) throw new Error("A bracket is not closed"); return n; }
            if (char.IsDigit(ch) || ch == '.')
            {
                var st = Pos; while (Pos < S.Length && (char.IsDigit(S[Pos]) || S[Pos] == '.')) Pos++;
                if (!decimal.TryParse(S[st..Pos], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)) throw new Error($"Check the number {S[st..Pos]}");
                return new Num(v);
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                var st = Pos; while (Pos < S.Length && (char.IsLetterOrDigit(S[Pos]) || S[Pos] == '_')) Pos++;
                var id = S[st..Pos];
                Skip();
                if (Pos < S.Length && S[Pos] == '(')
                {
                    if (!Fns.Contains(id)) throw new Error($"{id} is not a function (use MIN, MAX, ROUND, FLOOR, CEIL, ABS, IF)");
                    Pos++;
                    var args = new List<Node>();
                    if (!Eat(")"))
                    {
                        do args.Add(Compare()); while (Eat(","));
                        if (!Eat(")")) throw new Error($"Close the bracket of {id}");
                    }
                    var need = id switch { "IF" => (3, 3), "ROUND" => (1, 2), "MIN" or "MAX" => (1, 20), _ => (1, 1) };
                    if (args.Count < need.Item1 || args.Count > need.Item2) throw new Error($"{id} takes {(need.Item1 == need.Item2 ? need.Item1.ToString() : need.Item1 + " to " + need.Item2)} values");
                    return new Call(id, args);
                }
                if (Fns.Contains(id)) throw new Error($"{id} needs brackets");
                Refs.Add(id);
                return new Ref(id);
            }
            throw new Error($"Check the formula near \"{S[Pos..]}\"");
        }
    }
}
