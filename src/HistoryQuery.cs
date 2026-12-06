using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace HotaruCodeViz;

// =====================================================================
// タイムトラベル・クエリ：巻き戻しの記録（直近 10 万ステップ）を、条件式で検索する。
//   x > 100 && i == 3      … その文を実行する直前に、条件が成り立っていたステップ
//   changed(dp[5])         … dp[5] の値が、同じ呼び出しの 1 つ前の文から変わっていたステップ
//   @line == 12 && ans < 0 … 12 行目の文で ans が負
// 記録にあるのは、変数ウォッチの値を文字列にしたものなので、それを読み戻して評価する。
// 配列は、配列タブ用のコピー（画面に出したステップだけにある）があればそちらを使う（文字列は先頭 16 個まで）。
// 分からない値（記録されていない要素など）は「不明」で、不明のときは当たりにしない。
// =====================================================================

public enum QKind { Unknown, Null, Bool, Number, String, Char, Raw, List, Map }

/// <summary>クエリの中の値。Raw はクエリで書けない値（列挙型や ToString の結果）で、文字列として比べる。</summary>
public sealed class QValue
{
    public QKind Kind { get; private init; }
    public decimal Num { get; private init; }
    public bool Bool { get; private init; }
    public string Str { get; private init; } = "";
    public IReadOnlyList<QValue> Items { get; private init; } = [];
    public IReadOnlyList<(QValue Key, QValue Value)> Pairs { get; private init; } = [];
    /// <summary>リストの本当の要素の数（分かっていれば）。</summary>
    public int? Total { get; private init; }

    public static readonly QValue Unknown = new() { Kind = QKind.Unknown };
    public static readonly QValue Null = new() { Kind = QKind.Null };
    public static readonly QValue True = new() { Kind = QKind.Bool, Bool = true };
    public static readonly QValue False = new() { Kind = QKind.Bool, Bool = false };

    public static QValue Of(bool b) => b ? True : False;
    public static QValue Of(decimal n) => new() { Kind = QKind.Number, Num = n };
    public static QValue String(string s) => new() { Kind = QKind.String, Str = s };
    public static QValue Char(char c) => new() { Kind = QKind.Char, Str = c.ToString() };
    public static QValue Raw(string s) => new() { Kind = QKind.Raw, Str = s };
    public static QValue List(IReadOnlyList<QValue> items, int? total) => new() { Kind = QKind.List, Items = items, Total = total };
    public static QValue Map(IReadOnlyList<(QValue, QValue)> pairs, int? total) => new() { Kind = QKind.Map, Pairs = pairs, Total = total };

    public bool IsKnown => Kind != QKind.Unknown;

    /// <summary>数として使えるなら、その値（文字は文字コード）。</summary>
    public decimal? AsNumber() => Kind switch
    {
        QKind.Number => Num,
        QKind.Char => Str[0],
        _ => null,
    };

    /// <summary>表示用の文字列（変数ウォッチと同じ書き方）。changed() の比較にも使う。</summary>
    public override string ToString() => Kind switch
    {
        QKind.Unknown => "?",
        QKind.Null => "null",
        QKind.Bool => Bool ? "true" : "false",
        QKind.Number => Num.ToString(CultureInfo.InvariantCulture),
        QKind.String => "\"" + Str + "\"",
        QKind.Char => "'" + Str + "'",
        QKind.Raw => Str,
        QKind.List => "[" + string.Join(", ", Items) + (Total is { } t && t > Items.Count ? $", …(全{t}個)" : "") + "]",
        QKind.Map => "{" + string.Join(", ", Pairs.Select(p => $"{p.Key}: {p.Value}")) + (Total is { } t && t > Pairs.Count ? $", …(全{t}個)" : "") + "}",
        _ => "?",
    };

    // ---- 変数ウォッチの文字列（ValueFormatter の書き方）を読み戻す ----

    public static QValue Parse(string text)
    {
        // 120 文字で切られたもの（ValueFormatter が 120 文字＋…にする）は、最後の要素が途中で切れている
        bool cut = text.Length == 121 && text.EndsWith('…');
        var reader = new ValueReader(cut ? text[..^1] : text, cut);
        try
        {
            var v = reader.Read(topLevel: true);
            if (!reader.AtEnd) v = Raw(text);
            // 切れた値で、リストや辞書として読めなかったもの（長い文字列など）は、途中までしか分からない
            return cut && v.Kind is QKind.Raw or QKind.String ? Unknown : v;
        }
        catch (FormatException)
        {
            return cut ? Unknown : Raw(text);
        }
    }

    /// <summary>
    /// 文字列から読んだリストに、配列タブ用のコピーで足りない分を足す。
    /// 文字列から読めた要素はそのまま使う（コピーは double なので、大きな long が丸められている）。
    /// </summary>
    public static QValue Merge(QValue parsed, QValue shot)
    {
        if (parsed.Kind != QKind.List || shot.Kind != QKind.List) return parsed.IsKnown ? parsed : shot;
        int n = Math.Max(parsed.Items.Count, shot.Items.Count);
        var items = new List<QValue>(n);
        for (int k = 0; k < n; k++)
        {
            var p = k < parsed.Items.Count ? parsed.Items[k] : Unknown;
            var c = k < shot.Items.Count ? shot.Items[k] : Unknown;
            items.Add(p.Kind == QKind.List || c.Kind == QKind.List ? Merge(p, c) : p.IsKnown ? p : c);
        }
        return List(items, shot.Total ?? parsed.Total);
    }

    /// <summary>配列タブ用のコピーから作る（数・bool・文字。2 次元はリストのリスト）。</summary>
    public static QValue FromShot(ArrayShot shot)
    {
        QValue Cell(double d) => double.IsNaN(d) ? Unknown : shot.Kind switch
        {
            CellKind.Bool => Of(d != 0),
            CellKind.Char => Char((char)d),
            _ => d is > (double)decimal.MinValue and < (double)decimal.MaxValue ? Of((decimal)d) : Unknown,
        };
        if (!shot.Is2D)
            return List(Enumerable.Range(0, shot.Cols).Select(c => Cell(shot[0, c])).ToList(), shot.TotalCols);
        var rows = new List<QValue>();
        for (int r = 0; r < shot.Rows; r++)
            rows.Add(List(Enumerable.Range(0, shot.Cols).Select(c => Cell(shot[r, c])).ToList(), shot.TotalCols));
        return List(rows, shot.TotalRows);
    }

    private sealed class ValueReader(string s, bool cut)
    {
        private int _pos;
        public bool AtEnd => _pos >= s.Length;

        public QValue Read(bool topLevel)
        {
            if (AtEnd) throw new FormatException();
            switch (s[_pos])
            {
                case '[': return ReadList();
                case '{': return ReadMap();
                case '"':
                    if (ClosingQuote('"') is { } end && (!topLevel || end == s.Length - 1))
                        return Unescape(s[(_pos + 1)..end], end);
                    if (cut) { _pos = s.Length; return Unknown; }
                    break;
                case '\'':
                    if (s.AsSpan(_pos).StartsWith("'''") && (!topLevel || _pos + 3 == s.Length))
                    {
                        _pos += 3;
                        return Char('\'');
                    }
                    if (ClosingQuote('\'') is { } end2 && (!topLevel || end2 == s.Length - 1))
                    {
                        var c = Unescape(s[(_pos + 1)..end2], end2);
                        return c.Kind == QKind.String && c.Str.Length == 1 ? Char(c.Str[0]) : c;
                    }
                    if (cut) { _pos = s.Length; return Unknown; }
                    break;
            }
            return Atom(topLevel);
        }

        private int? ClosingQuote(char q)
        {
            for (int k = _pos + 1; k < s.Length; k++)
            {
                if (s[k] == '\\') k++;
                else if (s[k] == q) return k;
            }
            return null;
        }

        private QValue Unescape(string body, int end)
        {
            _pos = end + 1;
            // 1 文字ずつ戻す（Replace を重ねると、\\n（\ と n の 2 文字）が改行に化ける）
            var sb = new StringBuilder(body.Length);
            for (int k = 0; k < body.Length; k++)
            {
                if (body[k] != '\\' || k + 1 >= body.Length)
                {
                    sb.Append(body[k]);
                    continue;
                }
                k++;
                sb.Append(body[k] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', var x => x });
            }
            return String(sb.ToString());
        }

        private QValue ReadList()
        {
            _pos++; // [
            var items = new List<QValue>();
            int? total = null;
            while (true)
            {
                if (AtEnd) return Truncated(items);
                if (s[_pos] == ']') { _pos++; return List(items, total ?? items.Count); }
                if (s.AsSpan(_pos).StartsWith("…(全"))
                {
                    int close = s.IndexOf("個)", _pos, StringComparison.Ordinal);
                    if (close < 0) return Truncated(items);
                    total = int.Parse(s.AsSpan(_pos + 3, close - _pos - 3), CultureInfo.InvariantCulture);
                    _pos = close + 2;
                }
                else if (s.AsSpan(_pos).StartsWith("[…]"))
                {
                    items.Add(Unknown); // 深すぎて省いた中身
                    _pos += 3;
                }
                else
                {
                    var item = Read(topLevel: false);
                    if (AtEnd && cut) return Truncated(items); // 途中で切れた最後の要素は使わない
                    items.Add(item);
                }
                if (AtEnd) return Truncated(items);
                if (s.AsSpan(_pos).StartsWith(", ")) _pos += 2;
                else if (s[_pos] != ']') throw new FormatException();
            }

            QValue Truncated(List<QValue> got) => List(got, total);
        }

        private QValue ReadMap()
        {
            _pos++; // {
            var pairs = new List<(QValue, QValue)>();
            int? total = null;
            while (true)
            {
                if (AtEnd) return Map(pairs, total);
                if (s[_pos] == '}') { _pos++; return Map(pairs, total ?? pairs.Count); }
                if (s.AsSpan(_pos).StartsWith("…(全"))
                {
                    int close = s.IndexOf("個)", _pos, StringComparison.Ordinal);
                    if (close < 0) return Map(pairs, total);
                    total = int.Parse(s.AsSpan(_pos + 3, close - _pos - 3), CultureInfo.InvariantCulture);
                    _pos = close + 2;
                }
                else
                {
                    var key = Read(topLevel: false);
                    if (!s.AsSpan(_pos).StartsWith(": ")) { if (AtEnd) return Map(pairs, total); throw new FormatException(); }
                    _pos += 2;
                    var value = Read(topLevel: false);
                    if (AtEnd && cut) return Map(pairs, total);
                    pairs.Add((key, value));
                }
                if (AtEnd) return Map(pairs, total);
                if (s.AsSpan(_pos).StartsWith(", ")) _pos += 2;
                else if (s[_pos] != '}') throw new FormatException();
            }
        }

        /// <summary>数・true / false / null、それ以外は Raw。リストの中では , ] } : の手前まで（( ) の中は続ける）。</summary>
        private QValue Atom(bool topLevel)
        {
            int start = _pos, depth = 0;
            if (topLevel) _pos = s.Length;
            else
            {
                for (; _pos < s.Length; _pos++)
                {
                    char c = s[_pos];
                    // ( ) < > と、record の ToString の { } の中は区切らない
                    if (c is '(' or '<' or '{') depth++;
                    else if (c is ')' or '>' || (c == '}' && depth > 0)) depth--;
                    else if (depth <= 0 && (c is ']' or '}' || s.AsSpan(_pos).StartsWith(", ") || s.AsSpan(_pos).StartsWith(": "))) break;
                }
            }
            var text = s[start.._pos];
            return text switch
            {
                "null" => Null,
                "true" => True,
                "false" => False,
                _ => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? Of(n) : Raw(text),
            };
        }
    }
}

// ================= 式 =================

public sealed class QueryException(string message, int position) : Exception(message)
{
    public int Position => position;
}

public abstract record QExpr(int Start, int End);
public sealed record QLiteral(QValue Value, int Start, int End) : QExpr(Start, End);
public sealed record QIdent(string Name, int Start, int End) : QExpr(Start, End);
public sealed record QUnary(string Op, QExpr Operand, int Start, int End) : QExpr(Start, End);
public sealed record QBinary(string Op, QExpr Left, QExpr Right, int Start, int End) : QExpr(Start, End);
public sealed record QIndex(QExpr Target, QExpr Index, int Start, int End) : QExpr(Start, End);
public sealed record QMember(QExpr Target, string Name, int Start, int End) : QExpr(Start, End);
public sealed record QCall(string Name, IReadOnlyList<QExpr> Args, int Start, int End) : QExpr(Start, End);

/// <summary>クエリの字句解析と構文解析（C# の式の小さな部分集合）。</summary>
public static class QueryParser
{
    private enum T { Number, String, Char, Ident, Op, End }
    private sealed record Token(T Type, string Text, int Start, int End, QValue? Value = null);

    public static readonly string[] Functions = ["changed", "abs", "min", "max"];
    public static readonly string[] Specials = ["@step", "@line"];

    public static QExpr Parse(string text)
    {
        var tokens = Lex(text);
        int i = 0;
        var e = Or();
        if (tokens[i].Type != T.End) throw Error($"「{tokens[i].Text}」の前で式が終わっています（&& か || でつないでください）", tokens[i]);
        return e;

        bool Is(string op) => tokens[i].Type == T.Op && tokens[i].Text == op;
        Token Next() => tokens[i++];
        Token Expect(string op, string what)
        {
            if (!Is(op)) throw Error($"{what}「{op}」がありません", tokens[i]);
            return Next();
        }

        QExpr Or() => Binary(And, "||");
        QExpr And() => Binary(Equality, "&&");
        QExpr Equality() => Binary(Relational, "==", "!=");
        QExpr Relational() => Binary(Additive, "<", "<=", ">", ">=");
        QExpr Additive() => Binary(Multiplicative, "+", "-");
        QExpr Multiplicative() => Binary(Unary, "*", "/", "%");

        QExpr Binary(Func<QExpr> operand, params string[] ops)
        {
            var left = operand();
            while (ops.Any(Is))
            {
                var op = Next().Text;
                var right = operand();
                left = new QBinary(op, left, right, left.Start, right.End);
            }
            return left;
        }

        QExpr Unary()
        {
            if (Is("!") || Is("-"))
            {
                var op = Next();
                var operand = Unary();
                return new QUnary(op.Text, operand, op.Start, operand.End);
            }
            return Postfix();
        }

        QExpr Postfix()
        {
            var e = Primary();
            while (true)
            {
                if (Is("["))
                {
                    Next();
                    var index = Or();
                    var close = Expect("]", "添字を閉じる");
                    e = new QIndex(e, index, e.Start, close.End);
                }
                else if (Is("."))
                {
                    Next();
                    var name = Next();
                    if (name.Type != T.Ident) throw Error(". の後ろには名前（Length / Count など）を書いてください", name);
                    e = new QMember(e, name.Text, e.Start, name.End);
                }
                else return e;
            }
        }

        QExpr Primary()
        {
            var t = Next();
            switch (t.Type)
            {
                case T.Number or T.String or T.Char:
                    return new QLiteral(t.Value!, t.Start, t.End);
                case T.Ident when t.Text is "true" or "false" or "null":
                    return new QLiteral(t.Text == "null" ? QValue.Null : QValue.Of(t.Text == "true"), t.Start, t.End);
                case T.Ident when Is("("):
                    if (!Functions.Contains(t.Text))
                        throw Error($"「{t.Text}」という関数はありません（使えるのは {string.Join(" / ", Functions)}）", t);
                    Next();
                    var args = new List<QExpr>();
                    if (!Is(")"))
                    {
                        args.Add(Or());
                        while (Is(",")) { Next(); args.Add(Or()); }
                    }
                    var close = Expect(")", "関数の引数を閉じる");
                    int want = t.Text is "min" or "max" ? 2 : 1;
                    if (args.Count != want) throw Error($"{t.Text}() の引数は {want} 個です", t);
                    return new QCall(t.Text, args, t.Start, close.End);
                case T.Ident:
                    if (t.Text.StartsWith('@') && !Specials.Contains(t.Text))
                        throw Error($"「{t.Text}」はありません（使えるのは {string.Join(" / ", Specials)}）", t);
                    return new QIdent(t.Text, t.Start, t.End);
                case T.Op when t.Text == "(":
                    var inner = Or();
                    Expect(")", "かっこを閉じる");
                    return inner;
                case T.End:
                    throw Error("式が途中で終わっています", t);
                default:
                    throw Error($"「{t.Text}」はここには書けません", t);
            }
        }

        QueryException Error(string message, Token at) => new(message, at.Start);
    }

    private static readonly string[] Ops = ["&&", "||", "==", "!=", "<=", ">=", "<", ">", "!", "+", "-", "*", "/", "%", "(", ")", "[", "]", ".", ","];

    private static List<Token> Lex(string s)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            int start = i;
            if (char.IsDigit(c))
            {
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] is '_' or '.' ||
                                        (s[i] is 'e' or 'E' && i + 1 < s.Length && (char.IsDigit(s[i + 1]) || s[i + 1] is '+' or '-')) ||
                                        (s[i] is '+' or '-' && s[i - 1] is 'e' or 'E')))
                    i++;
                var digits = s[start..i].Replace("_", "");
                while (i < s.Length && char.ToLowerInvariant(s[i]) is 'l' or 'u' or 'f' or 'd' or 'm') i++; // 10L などの後ろの文字
                if (!decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                    throw new QueryException($"「{s[start..i]}」は数として読めません", start);
                tokens.Add(new Token(T.Number, s[start..i], start, i, QValue.Of(n)));
            }
            else if (c is '"' or '\'')
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && s[i] != c)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        i++;
                        sb.Append(s[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', var x => x });
                    }
                    else sb.Append(s[i]);
                    i++;
                }
                if (i >= s.Length) throw new QueryException("文字列の終わりの引用符がありません", start);
                i++;
                var str = sb.ToString();
                if (c == '\'' && str.Length != 1) throw new QueryException("'…' の中は 1 文字にしてください（文字列は \"…\"）", start);
                tokens.Add(c == '\''
                    ? new Token(T.Char, s[start..i], start, i, QValue.Char(str[0]))
                    : new Token(T.String, s[start..i], start, i, QValue.String(str)));
            }
            else if (char.IsLetter(c) || c is '_' or '@')
            {
                i++;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                tokens.Add(new Token(T.Ident, s[start..i], start, i));
            }
            else if (Ops.FirstOrDefault(op => string.CompareOrdinal(s, i, op, 0, op.Length) == 0) is { } op)
            {
                i += op.Length;
                tokens.Add(new Token(T.Op, op, start, i));
            }
            else if (c == '=')
            {
                throw new QueryException("比べるときは = ではなく == です", start);
            }
            else if (c == '&' || c == '|')
            {
                throw new QueryException($"「かつ」は &&、「または」は || です", start);
            }
            else
            {
                throw new QueryException($"「{c}」は使えません", start);
            }
        }
        tokens.Add(new Token(T.End, "（式の終わり）", s.Length, s.Length));
        return tokens;
    }

    /// <summary>式の中の変数の名前（@step などは除く）。</summary>
    public static IEnumerable<QIdent> Identifiers(QExpr e) => e switch
    {
        QIdent id when !id.Name.StartsWith('@') => [id],
        QUnary u => Identifiers(u.Operand),
        QBinary b => Identifiers(b.Left).Concat(Identifiers(b.Right)),
        QIndex x => Identifiers(x.Target).Concat(Identifiers(x.Index)),
        QMember m => m.Target is QIdent { Name: "int" or "long" } ? [] : Identifiers(m.Target),
        QCall c => c.Args.SelectMany(Identifiers),
        _ => [],
    };

    /// <summary>
    /// 当たったステップで値を見せる部分式：比較や論理演算の両側のうち、定数でないいちばん大きな式
    /// （x > 100 && i == 3 なら x と i。changed(dp[5]) なら dp[5]）。
    /// </summary>
    public static IEnumerable<QExpr> Terms(QExpr e) => e switch
    {
        QLiteral => [],
        QBinary { Op: "&&" or "||" or "==" or "!=" or "<" or "<=" or ">" or ">=" } b => Terms(b.Left).Concat(Terms(b.Right)),
        QUnary { Op: "!" } u => Terms(u.Operand),
        QCall { Name: "changed" } c => Terms(c.Args[0]),
        QIdent { Name: "@step" or "@line" } => [],
        QMember { Target: QIdent { Name: "int" or "long" } } => [],
        _ => [e],
    };
}

// ================= 評価 =================

/// <summary>1 つのステップでの評価に使うもの。</summary>
public interface IQueryScope
{
    QValue Lookup(string name);
    QValue Special(string name);
    QValue Changed(QCall call, QValue current);
}

public static class QueryEvaluator
{
    public static QValue Eval(QExpr e, IQueryScope scope)
    {
        try
        {
            return EvalCore(e, scope);
        }
        catch (OverflowException)
        {
            return QValue.Unknown;
        }
        catch (DivideByZeroException)
        {
            return QValue.Unknown;
        }
    }

    private static QValue EvalCore(QExpr e, IQueryScope scope)
    {
        switch (e)
        {
            case QLiteral l:
                return l.Value;
            case QIdent id:
                return id.Name.StartsWith('@') ? scope.Special(id.Name) : scope.Lookup(id.Name);
            case QUnary { Op: "!" } u:
                return EvalCore(u.Operand, scope) is { Kind: QKind.Bool } operand ? QValue.Of(!operand.Bool) : QValue.Unknown;
            case QUnary { Op: "-" } u:
                return EvalCore(u.Operand, scope).AsNumber() is { } n ? QValue.Of(-n) : QValue.Unknown;
            case QBinary { Op: "&&" } b:
            {
                // 片方が false なら、もう片方が不明でも false
                var left = EvalCore(b.Left, scope);
                if (left is { Kind: QKind.Bool, Bool: false }) return QValue.False;
                var right = EvalCore(b.Right, scope);
                if (right is { Kind: QKind.Bool, Bool: false }) return QValue.False;
                return left.Kind == QKind.Bool && right.Kind == QKind.Bool ? QValue.True : QValue.Unknown;
            }
            case QBinary { Op: "||" } b:
            {
                var left = EvalCore(b.Left, scope);
                if (left is { Kind: QKind.Bool, Bool: true }) return QValue.True;
                var right = EvalCore(b.Right, scope);
                if (right is { Kind: QKind.Bool, Bool: true }) return QValue.True;
                return left.Kind == QKind.Bool && right.Kind == QKind.Bool ? QValue.False : QValue.Unknown;
            }
            case QBinary b:
                return Binary(b.Op, EvalCore(b.Left, scope), EvalCore(b.Right, scope));
            case QIndex x:
                return Index(EvalCore(x.Target, scope), EvalCore(x.Index, scope));
            case QMember { Target: QIdent { Name: "int" or "long" } t } m when !scope.Lookup(t.Name).IsKnown:
                return (t.Name, m.Name) switch
                {
                    ("int", "MaxValue") => QValue.Of(int.MaxValue),
                    ("int", "MinValue") => QValue.Of(int.MinValue),
                    ("long", "MaxValue") => QValue.Of(long.MaxValue),
                    ("long", "MinValue") => QValue.Of(long.MinValue),
                    _ => QValue.Unknown,
                };
            case QMember m:
                return Member(EvalCore(m.Target, scope), m.Name);
            case QCall { Name: "changed" } c:
                return scope.Changed(c, EvalCore(c.Args[0], scope));
            case QCall { Name: "abs" } c:
                return EvalCore(c.Args[0], scope).AsNumber() is { } absolute ? QValue.Of(Math.Abs(absolute)) : QValue.Unknown;
            case QCall { Name: "min" or "max" } c:
            {
                var first = EvalCore(c.Args[0], scope).AsNumber();
                var second = EvalCore(c.Args[1], scope).AsNumber();
                if (first is null || second is null) return QValue.Unknown;
                return QValue.Of(c.Name == "min" ? Math.Min(first.Value, second.Value) : Math.Max(first.Value, second.Value));
            }
            default:
                return QValue.Unknown;
        }
    }

    private static QValue Binary(string op, QValue l, QValue r)
    {
        if (!l.IsKnown || !r.IsKnown) return QValue.Unknown;
        switch (op)
        {
            case "==": return Equal(l, r) is { } eq ? QValue.Of(eq) : QValue.Unknown;
            case "!=": return Equal(l, r) is { } ne ? QValue.Of(!ne) : QValue.Unknown;
            case "<" or "<=" or ">" or ">=":
                int? cmp = (l.AsNumber(), r.AsNumber()) is ({ } a, { } b) ? a.CompareTo(b)
                    : l.Kind is QKind.String or QKind.Raw && r.Kind is QKind.String or QKind.Raw ? Math.Sign(string.CompareOrdinal(l.Str, r.Str))
                    : null;
                if (cmp is not { } c) return QValue.Unknown;
                return QValue.Of(op switch { "<" => c < 0, "<=" => c <= 0, ">" => c > 0, _ => c >= 0 });
            case "+" when l.Kind is QKind.String || r.Kind is QKind.String:
                return QValue.String(Text(l) + Text(r));
        }
        if (l.AsNumber() is not { } x || r.AsNumber() is not { } y) return QValue.Unknown;
        return op switch
        {
            "+" => QValue.Of(x + y),
            "-" => QValue.Of(x - y),
            "*" => QValue.Of(x * y),
            // 整数どうしの割り算は C# と同じく切り捨て
            "/" => QValue.Of(IsInteger(x) && IsInteger(y) ? decimal.Truncate(x / y) : x / y),
            "%" => QValue.Of(x % y),
            _ => QValue.Unknown,
        };

        static string Text(QValue v) => v.Kind is QKind.String or QKind.Char or QKind.Raw ? v.Str : v.ToString();
        static bool IsInteger(decimal d) => d == decimal.Truncate(d);
    }

    /// <summary>同じ値か。比べられない組み合わせ（リストどうしで中身が分からないなど）は null。</summary>
    public static bool? Equal(QValue l, QValue r)
    {
        if (!l.IsKnown || !r.IsKnown) return null;
        if (l.AsNumber() is { } a && r.AsNumber() is { } b) return a == b;
        if (l.Kind is QKind.String or QKind.Char or QKind.Raw && r.Kind is QKind.String or QKind.Char or QKind.Raw) return l.Str == r.Str;
        if (l.Kind == QKind.Bool && r.Kind == QKind.Bool) return l.Bool == r.Bool;
        if (l.Kind == QKind.Null || r.Kind == QKind.Null) return l.Kind == r.Kind;
        if (l.Kind is QKind.List or QKind.Map && l.Kind == r.Kind) return l.ToString() == r.ToString();
        return false;
    }

    private static QValue Index(QValue target, QValue index)
    {
        if (!target.IsKnown || !index.IsKnown) return QValue.Unknown;
        switch (target.Kind)
        {
            case QKind.List when index.AsNumber() is { } n && n == decimal.Truncate(n):
                return n >= 0 && n < target.Items.Count ? target.Items[(int)n] : QValue.Unknown;
            case QKind.String when index.AsNumber() is { } n && n == decimal.Truncate(n):
                return n >= 0 && n < target.Str.Length ? QValue.Char(target.Str[(int)n]) : QValue.Unknown;
            case QKind.Map:
                foreach (var (key, value) in target.Pairs)
                    if (Equal(key, index) == true) return value;
                return QValue.Unknown; // 記録した分に見つからない（省かれた分にあるかもしれない）
            default:
                return QValue.Unknown;
        }
    }

    private static QValue Member(QValue target, string name)
    {
        if (name is not ("Length" or "Count")) return QValue.Unknown;
        return target.Kind switch
        {
            QKind.String => QValue.Of(target.Str.Length),
            QKind.List or QKind.Map when target.Total is { } t => QValue.Of(t),
            _ => QValue.Unknown,
        };
    }
}

// ================= 記録を検索する =================

/// <summary>当たった 1 ステップ。Index は記録の番号（巻き戻しのスライダーの位置）、Detail は「x = 105, i = 3」。</summary>
public sealed record QueryMatch(int Index, long Step, int Line, string Scope, string Detail);

/// <summary>Missing は、記録のどこにも出てこなかった変数の名前。</summary>
public sealed record QueryResult(IReadOnlyList<QueryMatch> Matches, int Scanned, IReadOnlyList<string> Missing);

public static class HistoryQuery
{
    public const int MaxMatches = 100_000;

    /// <param name="frameAt">ステップ → 実行中だった呼び出しの番号（分からなければ同じ値）。changed() で、再帰の別の呼び出しの変数と混ぜないため</param>
    public static QueryResult Run(QExpr expr, ExecutionHistory history, IReadOnlyDictionary<int, HitInfo> map,
        Func<long, int> frameAt, CancellationToken cancel)
    {
        var names = QueryParser.Identifiers(expr).Select(i => i.Name).ToHashSet();
        var seen = new HashSet<string>();
        var terms = QueryParser.Terms(expr).DistinctBy(t => (t.Start, t.End)).Take(4).ToList();
        var matches = new List<QueryMatch>();
        var changedCalls = ChangedCalls(expr).ToList();
        var scope = new StepScope();
        var lines = new Dictionary<int, int>();
        int count = history.Count, scanned = 0;

        for (int index = 0; index < count; index++)
        {
            if ((index & 0xFFF) == 0) cancel.ThrowIfCancellationRequested();
            var ev = history.Get(index);
            if (ev.Vars is null || !map.TryGetValue(ev.Id, out var info) || info.Kind != HitKind.Statement) continue;
            scanned++;
            foreach (var n in info.VarNames) if (names.Contains(n)) seen.Add(n);

            if (!lines.TryGetValue(ev.Id, out var line))
                lines[ev.Id] = line = info.Node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            scope.Reset(ev, info, line, frameAt);
            // changed() は、ほかの条件で評価が飛ばされても「前の値」がずれないように、毎ステップ先に計算しておく
            foreach (var call in changedCalls) scope.UpdateChanged(call, QueryEvaluator.Eval(call.Args[0], scope));
            if (QueryEvaluator.Eval(expr, scope) is not { Kind: QKind.Bool, Bool: true }) continue;

            var detail = string.Join(", ", terms.Select(t => $"{Source(expr, t)} = {Short(QueryEvaluator.Eval(t, scope).ToString())}"));
            matches.Add(new QueryMatch(index, ev.Step, line, info.Scope, detail));
            if (matches.Count >= MaxMatches) break;
        }
        return new QueryResult(matches, scanned, names.Where(n => !seen.Contains(n)).OrderBy(n => n).ToList());
    }

    private static IEnumerable<QCall> ChangedCalls(QExpr e) => e switch
    {
        QCall { Name: "changed" } c => [c],
        QCall c => c.Args.SelectMany(ChangedCalls),
        QUnary u => ChangedCalls(u.Operand),
        QBinary b => ChangedCalls(b.Left).Concat(ChangedCalls(b.Right)),
        QIndex x => ChangedCalls(x.Target).Concat(ChangedCalls(x.Index)),
        QMember m => ChangedCalls(m.Target),
        _ => [],
    };

    private static string Short(string s) => s.Length <= 30 ? s : s[..30] + "…";

    /// <summary>部分式を、式の書き方に近い文字列にする（表示用）。</summary>
    private static string Source(QExpr root, QExpr e) => e switch
    {
        QIdent id => id.Name,
        QLiteral l => l.Value.ToString(),
        QMember m => $"{Source(root, m.Target)}.{m.Name}",
        QIndex x => $"{Source(root, x.Target)}[{Source(root, x.Index)}]",
        QUnary u => u.Op + Source(root, u.Operand),
        QBinary b => $"{Source(root, b.Left)} {b.Op} {Source(root, b.Right)}",
        QCall c => $"{c.Name}({string.Join(", ", c.Args.Select(a => Source(root, a)))})",
        _ => "?",
    };

    /// <summary>1 ステップ分の変数。値の文字列は、使うときに初めて読み戻す。</summary>
    private sealed class StepScope : IQueryScope
    {
        private HitEvent _ev = null!;
        private HitInfo _info = null!;
        private int _line;
        private Func<long, int> _frameAt = null!;
        private readonly Dictionary<string, QValue> _cache = new();
        // changed()：(どの changed か, 変数の置き場所) → 前に見た値
        private readonly Dictionary<(QCall, string), QValue> _previous = new();
        // このステップでの changed() の答え
        private readonly Dictionary<QCall, QValue> _changed = new(ReferenceEqualityComparer.Instance);

        public void Reset(HitEvent ev, HitInfo info, int line, Func<long, int> frameAt)
        {
            _ev = ev;
            _info = info;
            _line = line;
            _frameAt = frameAt;
            _cache.Clear();
            _changed.Clear();
        }

        public QValue Lookup(string name)
        {
            if (_cache.TryGetValue(name, out var cached)) return cached;
            int i = Array.IndexOf(_info.VarNames, name);
            var value = i < 0 || _ev.Vars is not { } vars || i >= vars.Length ? QValue.Unknown : QValue.Parse(vars[i]);
            // 配列は、配列タブ用のコピーがあればそちらのほうが多く入っている（文字列は先頭 16 個まで）
            if (value.Kind == QKind.List && _ev.Shots is { } shots && i < shots.Length && shots[i] is { } shot)
                value = QValue.Merge(value, QValue.FromShot(shot));
            _cache[name] = value;
            return value;
        }

        public QValue Special(string name) => name switch
        {
            "@step" => QValue.Of(_ev.Step),
            "@line" => QValue.Of(_line),
            _ => QValue.Unknown,
        };

        public QValue Changed(QCall call, QValue current) => _changed.GetValueOrDefault(call) ?? QValue.Unknown;

        public void UpdateChanged(QCall call, QValue current)
        {
            if (!current.IsKnown)
            {
                _changed[call] = QValue.Unknown;
                return;
            }
            // ローカル変数・引数は、同じメソッドの同じ呼び出しの中で比べる。フィールドだけなら、どこで見ても同じ変数
            bool fieldsOnly = QueryParser.Identifiers(call.Args[0]).All(id =>
            {
                int i = Array.IndexOf(_info.VarNames, id.Name);
                return i >= 0 && _info.VarKinds is { } kinds && i < kinds.Length && kinds[i] is VarKind.StaticField or VarKind.InstanceField;
            });
            var place = fieldsOnly ? "*" : $"{_info.Scope}#{_frameAt(_ev.Step)}";
            bool changed = _previous.TryGetValue((call, place), out var before) && ValuesDiffer(before, current);
            _previous[(call, place)] = current;
            _changed[call] = QValue.Of(changed);
        }

        /// <summary>
        /// 配列コピー（ArrayShot）の有無で要素数が 16 と 300 に揺れても誤検知しないように比較する。
        /// 両方で分かっている範囲に違いがあるときだけ true。
        /// </summary>
        private static bool ValuesDiffer(QValue a, QValue b)
        {
            if (!a.IsKnown || !b.IsKnown) return false;
            if (a.Kind != b.Kind) return true;
            switch (a.Kind)
            {
                case QKind.Null: return false;
                case QKind.Bool: return a.Bool != b.Bool;
                case QKind.Number: return a.Num != b.Num;
                case QKind.String:
                case QKind.Char:
                case QKind.Raw:
                    return a.Str != b.Str;
                case QKind.List:
                    if (a.Total is { } ta && b.Total is { } tb && ta != tb) return true;
                    int min = Math.Min(a.Items.Count, b.Items.Count);
                    for (int i = 0; i < min; i++)
                        if (ValuesDiffer(a.Items[i], b.Items[i])) return true;
                    return false;
                case QKind.Map:
                    if (a.Total is { } ma && b.Total is { } mb && ma != mb) return true;
                    var mapA = new Dictionary<string, QValue>();
                    foreach (var (k, v) in a.Pairs) mapA[k.ToString()] = v;
                    var mapB = new Dictionary<string, QValue>();
                    foreach (var (k, v) in b.Pairs) mapB[k.ToString()] = v;
                    foreach (var (k, va) in mapA)
                        if (mapB.TryGetValue(k, out var vb) && ValuesDiffer(va, vb)) return true;
                    bool completeA = a.Total is { } ca && a.Pairs.Count == ca;
                    bool completeB = b.Total is { } cb && b.Pairs.Count == cb;
                    if (completeA && completeB && (mapA.Count != mapB.Count || mapA.Keys.Any(k => !mapB.ContainsKey(k))))
                        return true;
                    return false;
                default:
                    return a.ToString() != b.ToString();
            }
        }
    }
}
