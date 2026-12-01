using System.Globalization;
using System.Text;

namespace TomYum.Server.Achievements;

/// <summary>
/// A custom medal's unlock rule: the condition language of bancho.py's achievements, so medals made
/// there keep working. It's a small part of Python's expression syntax over one play:
/// <c>score.perfect and mode_vn == 0 and not score.mods &amp; 1</c>,
/// <c>score.bmap.set_id == 292301 and 85 &lt;= score.acc</c>.
/// <list type="bullet">
/// <item>Names: <c>score</c> (the play; <c>score.bmap</c> its map) and <c>mode_vn</c> (0 osu!, 1 taiko, 2 catch, 3 mania).</item>
/// <item>Values: numbers, strings (up to 256 characters), <c>True</c>, <c>False</c>.</item>
/// <item>Operators: <c>and or not</c>, comparisons <c>== != &lt; &lt;= &gt; &gt;=</c> (chained like Python's),
/// <c>&amp; | ^</c>, <c>+ - * %</c>, unary <c>-</c>, parentheses; with Python's precedence (so
/// <c>score.mods &amp; 1 == 0</c> is <c>(score.mods &amp; 1) == 0</c>).</item>
/// </list>
/// Anything else (calls, other names, <c>None</c>, <c>in</c>, <c>**</c>, <c>/</c>) is refused when the rule
/// is read, so nothing outside the play can be reached. A rule that fails while a play is judged
/// (comparing a string with a number) is false for that play.
/// </summary>
public sealed class MedalRule
{
    /// <summary>Longest rule text.</summary>
    public const int MaxLength = 2000;

    /// <summary>
    /// Deepest nesting (brackets, <c>not</c>, unary <c>-</c>). Reading and judging recurse, and a stack
    /// overflow ends the whole server (.NET can't catch it), so a rule nested deeper is refused.
    /// </summary>
    public const int MaxDepth = 32;

    /// <summary>
    /// Most tokens (names, numbers, operators) in a rule. Long chains like <c>1 &amp; 1 &amp; 1 …</c> make a deep
    /// tree to judge; real rules have a few dozen (bancho.py's longest has about 40).
    /// </summary>
    public const int MaxTokens = 300;

    /// <summary>Longest string in a rule (bancho.py's limit).</summary>
    public const int MaxStringLength = 256;

    /// <summary>What <c>score.*</c> has (bancho.py's names).</summary>
    public static readonly IReadOnlyList<string> ScoreFields =
    [
        "id", "mods", "sr", "perfect", "max_combo", "pp", "acc", "score", "n300", "n100", "n50", "nmiss",
        "ngeki", "nkatu", "grade", "passed", "time_elapsed", "rank", "mode", "bmap",
    ];

    /// <summary>What <c>score.bmap.*</c> has.</summary>
    public static readonly IReadOnlyList<string> BeatmapFields =
    [
        "id", "set_id", "artist", "title", "version", "creator", "status", "mode", "bpm", "cs", "od", "ar", "hp",
        "diff", "total_length", "is_dan",
    ];

    private readonly Node _root;

    private MedalRule(string text, Node root)
    {
        Text = text;
        _root = root;
    }

    /// <summary>The rule as written.</summary>
    public string Text { get; }

    /// <summary>Reads a rule; <see cref="FormatException"/> says what's wrong with one that isn't allowed.</summary>
    /// <param name="text">The rule.</param>
    /// <returns>The rule, ready to judge plays.</returns>
    public static MedalRule Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxLength)
            throw new FormatException($"the rule is too long (up to {MaxLength} characters)");
        var parser = new Parser(Tokenize(text));
        var root = parser.ParseAll();
        return new MedalRule(text, root);
    }

    /// <summary>Like <see cref="Parse"/>, without throwing.</summary>
    /// <param name="text">The rule.</param>
    /// <param name="rule">The rule, when it's allowed.</param>
    /// <param name="error">What's wrong, when it isn't.</param>
    /// <returns>Whether it's allowed.</returns>
    public static bool TryParse(string? text, out MedalRule? rule, out string? error)
    {
        try
        {
            rule = Parse(text ?? string.Empty);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            rule = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Whether the play meets the rule (false when the rule fails on it).</summary>
    /// <param name="play">The play.</param>
    /// <returns>True when it unlocks the medal.</returns>
    public bool Matches(MedalPlay play)
    {
        ArgumentNullException.ThrowIfNull(play);
        try
        {
            return Truthy(_root.Evaluate(play));
        }
        catch (RuleFailure)
        {
            return false;
        }
        catch (ArithmeticException)
        {
            // long.MinValue % -1 and the like: a rule that can't be worked out on this play isn't met.
            return false;
        }
    }

    // ── Values (Python's: bool and int are numbers, and the usual truthiness) ─────────────────────────

    private sealed class RuleFailure(string message) : Exception(message);

    private static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s => s.Length > 0,
        _ => true,
    };

    private static bool IsNumber(object? value) => value is bool or long or double;

    private static bool IsInteger(object? value) => value is bool or long;

    private static long AsLong(object? value) => value switch
    {
        bool b => b ? 1 : 0,
        long l => l,
        _ => throw new RuleFailure("not a whole number"),
    };

    private static double AsDouble(object? value) => value switch
    {
        bool b => b ? 1 : 0,
        long l => l,
        double d => d,
        _ => throw new RuleFailure("not a number"),
    };

    private static object Arithmetic(string op, object? left, object? right)
    {
        if (op == "+" && left is string ls && right is string rs)
            return ls + rs;
        if (!IsNumber(left) || !IsNumber(right))
            throw new RuleFailure($"{op} needs numbers");

        if (IsInteger(left) && IsInteger(right))
        {
            long a = AsLong(left), b = AsLong(right);
            return op switch
            {
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                // Anything % -1 is 0 in Python; .NET's long.MinValue % -1 can throw OverflowException instead.
                "%" => b == 0 ? throw new RuleFailure("modulo by zero") : b == -1 ? 0L : ((a % b) + b) % b,
                _ => throw new RuleFailure(op),
            };
        }

        double x = AsDouble(left), y = AsDouble(right);
        return op switch
        {
            "+" => x + y,
            "-" => x - y,
            "*" => x * y,
            "%" => y == 0 ? throw new RuleFailure("modulo by zero") : x - (y * Math.Floor(x / y)),
            _ => throw new RuleFailure(op),
        };
    }

    private static object Bitwise(string op, object? left, object? right)
    {
        if (!IsInteger(left) || !IsInteger(right))
            throw new RuleFailure($"{op} needs whole numbers");
        if (left is bool lb && right is bool rb)
        {
            return op switch
            {
                "&" => lb & rb,
                "|" => lb | rb,
                _ => lb ^ rb,
            };
        }

        long a = AsLong(left), b = AsLong(right);
        return op switch
        {
            "&" => a & b,
            "|" => a | b,
            _ => a ^ b,
        };
    }

    private static bool Compare(string op, object? left, object? right)
    {
        if (IsNumber(left) && IsNumber(right))
        {
            if (IsInteger(left) && IsInteger(right))
            {
                long a = AsLong(left), b = AsLong(right);
                return op switch { "==" => a == b, "!=" => a != b, "<" => a < b, "<=" => a <= b, ">" => a > b, _ => a >= b };
            }

            double x = AsDouble(left), y = AsDouble(right);
#pragma warning disable S1244 // Python's float equality
            return op switch { "==" => x == y, "!=" => x != y, "<" => x < y, "<=" => x <= y, ">" => x > y, _ => x >= y };
#pragma warning restore S1244
        }

        if (left is string s && right is string t)
        {
            var c = string.CompareOrdinal(s, t);
            return op switch { "==" => c == 0, "!=" => c != 0, "<" => c < 0, "<=" => c <= 0, ">" => c > 0, _ => c >= 0 };
        }

        return op switch
        {
            "==" => Equals(left, right),
            "!=" => !Equals(left, right),
            _ => throw new RuleFailure($"can't order these with {op}"),
        };
    }

    // ── Syntax tree ─────────────────────────────────────────────────────────────────────────────

    private abstract class Node
    {
        public abstract object? Evaluate(MedalPlay play);
    }

    private sealed class Constant(object value) : Node
    {
        public override object? Evaluate(MedalPlay play) => value;
    }

    private sealed class Field(string[] path) : Node
    {
        public override object? Evaluate(MedalPlay play) => play.Get(path);
    }

    private sealed class Not(Node operand) : Node
    {
        public override object? Evaluate(MedalPlay play) => !Truthy(operand.Evaluate(play));
    }

    private sealed class Negate(Node operand) : Node
    {
        public override object? Evaluate(MedalPlay play) => operand.Evaluate(play) switch
        {
            bool b => b ? -1L : 0L,
            long l => -l,
            double d => -d,
            _ => throw new RuleFailure("- needs a number"),
        };
    }

    private sealed class And(List<Node> values) : Node
    {
        public override object? Evaluate(MedalPlay play)
        {
            object? result = true;
            foreach (var value in values)
            {
                result = value.Evaluate(play);
                if (!Truthy(result))
                    return result;
            }

            return result;
        }
    }

    private sealed class Or(List<Node> values) : Node
    {
        public override object? Evaluate(MedalPlay play)
        {
            object? result = false;
            foreach (var value in values)
            {
                result = value.Evaluate(play);
                if (Truthy(result))
                    return result;
            }

            return result;
        }
    }

    private sealed class Binary(string op, Node left, Node right) : Node
    {
        public override object? Evaluate(MedalPlay play)
        {
            var a = left.Evaluate(play);
            var b = right.Evaluate(play);
            return op switch
            {
                "&" or "|" or "^" => Bitwise(op, a, b),
                _ => Arithmetic(op, a, b),
            };
        }
    }

    private sealed class Comparison(Node first, List<(string Op, Node Right)> rest) : Node
    {
        public override object? Evaluate(MedalPlay play)
        {
            var left = first.Evaluate(play);
            foreach (var (op, rightNode) in rest)
            {
                var right = rightNode.Evaluate(play);
                if (!Compare(op, left, right))
                    return false;
                left = right;
            }

            return true;
        }
    }

    // ── Reading ─────────────────────────────────────────────────────────────────────────────────

    private enum Kind
    {
        Number,
        String,
        Name,
        Operator,
        End,
    }

    private readonly record struct Token(Kind Kind, string Text, object? Value = null);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                var start = i;
                var dot = false;
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || (text[i] == '.' && !dot) || text[i] == '_'))
                {
                    if (text[i] == '.')
                    {
                        // "1.foo" isn't a number: stop before an attribute-like dot.
                        if (i + 1 < text.Length && char.IsAsciiLetter(text[i + 1]))
                            break;
                        dot = true;
                    }

                    i++;
                }

                var raw = text[start..i].Replace("_", string.Empty, StringComparison.Ordinal);
                // Each branch boxed on its own: a plain ?: would make whole numbers doubles.
                object value = dot
                    ? (object)double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture)
                    : long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var whole)
                        ? (object)whole
                        : throw new FormatException($"number too large: {raw}");
                tokens.Add(new Token(Kind.Number, raw, value));
                continue;
            }

            if (c is '"' or '\'')
            {
                var quote = c;
                var value = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= text.Length)
                        throw new FormatException("a string isn't closed");
                    var ch = text[i++];
                    if (ch == quote)
                        break;
                    if (ch == '\\' && i < text.Length)
                        ch = text[i++] switch { 'n' => '\n', 't' => '\t', var other => other };
                    value.Append(ch);
                }

                if (value.Length > MaxStringLength)
                    throw new FormatException($"string constant too long: {value.Length} chars");
                tokens.Add(new Token(Kind.String, value.ToString(), value.ToString()));
                continue;
            }

            if (char.IsAsciiLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;
                tokens.Add(new Token(Kind.Name, text[start..i]));
                continue;
            }

            var two = i + 1 < text.Length ? text.Substring(i, 2) : null;
            if (two is "==" or "!=" or "<=" or ">=")
            {
                tokens.Add(new Token(Kind.Operator, two));
                i += 2;
                continue;
            }

            if (two is "**" or "//" or "<<" or ">>")
                throw new FormatException($"disallowed operator: {two}");

            if ("<>&|^+-*%().".Contains(c, StringComparison.Ordinal))
            {
                tokens.Add(new Token(Kind.Operator, c.ToString()));
                i++;
                continue;
            }

            throw new FormatException(c == '/' ? "disallowed operator: /" : $"unexpected character: {c}");
        }

        if (tokens.Count > MaxTokens)
            throw new FormatException($"the rule is too long (up to {MaxTokens} names, numbers and operators)");
        tokens.Add(new Token(Kind.End, string.Empty));
        return tokens;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private static readonly HashSet<string> Keywords = ["and", "or", "not", "True", "False"];
        private static readonly HashSet<string> Disallowed = ["None", "in", "is", "lambda", "if", "else", "for", "import"];

        private int _position;
        private int _depth;

        private Token Current => tokens[_position];

        public Node ParseAll()
        {
            if (Current.Kind == Kind.End)
                throw new FormatException("the rule is empty");
            var node = ParseOr();
            if (Current.Kind != Kind.End)
                throw new FormatException($"unexpected '{Current.Text}'");
            return node;
        }

        private bool IsKeyword(string word) => Current.Kind == Kind.Name && Current.Text == word;

        private bool IsOperator(string op) => Current.Kind == Kind.Operator && Current.Text == op;

        private Token Take() => tokens[_position++];

        // Every step deeper (a bracket, not, unary minus) passes here.
        private void Deeper()
        {
            if (++_depth > MaxDepth)
                throw new FormatException($"the rule is nested too deeply (up to {MaxDepth} levels)");
        }

        private Node ParseOr()
        {
            var values = new List<Node> { ParseAnd() };
            while (IsKeyword("or"))
            {
                Take();
                values.Add(ParseAnd());
            }

            return values.Count == 1 ? values[0] : new Or(values);
        }

        private Node ParseAnd()
        {
            var values = new List<Node> { ParseNot() };
            while (IsKeyword("and"))
            {
                Take();
                values.Add(ParseNot());
            }

            return values.Count == 1 ? values[0] : new And(values);
        }

        private Node ParseNot()
        {
            if (IsKeyword("not"))
            {
                Take();
                Deeper();
                var operand = ParseNot();
                _depth--;
                return new Not(operand);
            }

            return ParseComparison();
        }

        private Node ParseComparison()
        {
            var first = ParseBitOr();
            List<(string, Node)>? rest = null;
            while (Current.Kind == Kind.Operator && Current.Text is "==" or "!=" or "<" or "<=" or ">" or ">=")
            {
                var op = Take().Text;
                (rest ??= []).Add((op, ParseBitOr()));
            }

            if (IsKeyword("in") || IsKeyword("is"))
                throw new FormatException($"disallowed comparison: {Current.Text}");
            return rest is null ? first : new Comparison(first, rest);
        }

        private Node ParseBitOr() => ParseLeft(ParseBitXor, "|");

        private Node ParseBitXor() => ParseLeft(ParseBitAnd, "^");

        private Node ParseBitAnd() => ParseLeft(ParseArithmetic, "&");

        private Node ParseArithmetic() => ParseLeft(ParseTerm, "+", "-");

        private Node ParseTerm() => ParseLeft(ParseUnary, "*", "%");

        private Node ParseLeft(Func<Node> next, params string[] ops)
        {
            var left = next();
            while (Current.Kind == Kind.Operator && ops.Contains(Current.Text))
            {
                var op = Take().Text;
                left = new Binary(op, left, next());
            }

            return left;
        }

        private Node ParseUnary()
        {
            if (IsOperator("-"))
            {
                Take();
                Deeper();
                var operand = ParseUnary();
                _depth--;
                return new Negate(operand);
            }

            if (IsOperator("+") || IsOperator("~"))
                throw new FormatException($"disallowed operator: {Current.Text}");
            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            var token = Take();
            switch (token.Kind)
            {
                case Kind.Number:
                case Kind.String:
                    return new Constant(token.Value!);

                case Kind.Operator when token.Text == "(":
                {
                    Deeper();
                    var inner = ParseOr();
                    _depth--;
                    if (!IsOperator(")"))
                        throw new FormatException("a bracket isn't closed");
                    Take();
                    return inner;
                }

                case Kind.Name:
                    return ParseName(token.Text);

                case Kind.End:
                    throw new FormatException("the rule ends too early");

                default:
                    throw new FormatException($"unexpected '{token.Text}'");
            }
        }

        private Node ParseName(string name)
        {
            switch (name)
            {
                case "True":
                    return new Constant(true);
                case "False":
                    return new Constant(false);
                case "mode_vn":
                    if (IsOperator("."))
                        throw new FormatException("mode_vn has no attributes");
                    return new Field(["mode_vn"]);
                case "score":
                    break;
                default:
                    throw new FormatException(Disallowed.Contains(name) || Keywords.Contains(name)
                        ? $"disallowed name: {name}"
                        : $"disallowed name: {name} (use score, score.bmap or mode_vn)");
            }

            var path = new List<string> { "score" };
            while (IsOperator("."))
            {
                Take();
                if (Current.Kind != Kind.Name)
                    throw new FormatException("a name must follow a dot");
                path.Add(Take().Text);
            }

            if (IsOperator("("))
                throw new FormatException("calls aren't allowed");

            Validate(path);
            return new Field([.. path]);
        }

        private static void Validate(List<string> path)
        {
            // score, score.<field>, score.bmap, score.bmap.<field>.
            if (path.Count >= 2 && !ScoreFields.Contains(path[1]))
                throw new FormatException($"disallowed attribute: {path[1]}");
            if (path.Count >= 3 && (path[1] != "bmap" || !BeatmapFields.Contains(path[2])))
                throw new FormatException($"disallowed attribute: {path[2]}");
            if (path.Count > 3)
                throw new FormatException($"disallowed attribute: {path[3]}");
        }
    }
}
