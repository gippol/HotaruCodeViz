using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HotaruCodeViz;

/// <summary>
/// 計算量の測定用に、テンプレートから標準入力を作る。
///
///   {N}               … N の値（{N*2} や {N/2+1} のような計算もできる）
///   {nums C LO HI}    … LO〜HI のランダムな整数を C 個、空白区切りで
///   {seq C}           … 1 2 3 … C
///   {rows C K LO HI}  … LO〜HI のランダムな整数 K 個の行を C 行
///   {chars C SET}     … SET の文字からランダムに C 文字（例: {chars N .#}）
///   {grid H W SET}    … SET の文字からなる H 行 W 列のマス目
///
/// C / K / LO / HI / H / W には N を使った式も書ける。
/// </summary>
public static partial class InputGenerator
{
    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Placeholder();

    public static string Generate(string template, long n, Random rng)
    {
        var text = template.Replace("\r\n", "\n");
        return Placeholder().Replace(text, m => Expand(m.Groups[1].Value.Trim(), n, rng));
    }

    private static string Expand(string body, long n, Random rng)
    {
        var parts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        switch (parts[0])
        {
            case "nums" when parts.Length == 4:
            {
                long count = Eval(parts[1], n), lo = Eval(parts[2], n), hi = Eval(parts[3], n);
                return Join(' ', count, _ => NextLong(rng, lo, hi).ToString(CultureInfo.InvariantCulture));
            }
            case "seq" when parts.Length == 2:
                return Join(' ', Eval(parts[1], n), i => (i + 1).ToString(CultureInfo.InvariantCulture));
            case "rows" when parts.Length == 5:
            {
                long count = Eval(parts[1], n), k = Eval(parts[2], n), lo = Eval(parts[3], n), hi = Eval(parts[4], n);
                return Join('\n', count, _ => Join(' ', k, _ => NextLong(rng, lo, hi).ToString(CultureInfo.InvariantCulture)));
            }
            case "chars" when parts.Length == 3:
                return RandomChars(rng, parts[2], Eval(parts[1], n));
            case "grid" when parts.Length == 4:
            {
                long h = Eval(parts[1], n), w = Eval(parts[2], n);
                return Join('\n', h, _ => RandomChars(rng, parts[3], w));
            }
            default:
                return Eval(body, n).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static long NextLong(Random rng, long lo, long hi)
    {
        if (lo > hi) (lo, hi) = (hi, lo);
        if (lo == hi) return lo;
        if (hi < long.MaxValue) return rng.NextInt64(lo, hi + 1);

        ulong range = unchecked((ulong)hi - (ulong)lo);
        if (range == ulong.MaxValue)
        {
            Span<byte> buf = stackalloc byte[8];
            rng.NextBytes(buf);
            return BitConverter.ToInt64(buf);
        }
        return unchecked((long)((ulong)lo + NextULongInclusive(rng, range)));
    }

    private static ulong NextULongInclusive(Random rng, ulong maxInclusive)
    {
        ulong bound = maxInclusive + 1; // maxInclusive < ulong.MaxValue なのでオーバーフローしない
        ulong limit = ulong.MaxValue - (ulong.MaxValue % bound);
        Span<byte> buf = stackalloc byte[8];
        while (true)
        {
            rng.NextBytes(buf);
            ulong v = BitConverter.ToUInt64(buf);
            if (v < limit) return v % bound;
        }
    }

    private static string RandomChars(Random rng, string set, long count)
    {
        if (count <= 0 || set.Length == 0) return "";
        int cap = (int)Math.Min(count, int.MaxValue);
        var sb = new StringBuilder(cap);
        for (long i = 0; i < count; i++) sb.Append(set[rng.Next(set.Length)]);
        return sb.ToString();
    }

    private static string Join(char separator, long count, Func<long, string> item)
    {
        if (count <= 0) return "";
        var sb = new StringBuilder();
        for (long i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(separator);
            sb.Append(item(i));
        }
        return sb.ToString();
    }

    /// <summary>「N*2」「N/2+1」「N*N」「100」のような式を 64bit 以上の精度で計算する。</summary>
    internal static long Eval(string expr, long n)
    {
        var p = new ExprParser(expr, n);
        decimal value = p.ParseAddSub();
        p.SkipSpaces();
        if (!p.AtEnd) throw new FormatException($"式の途中で読めない文字があります: '{expr[p.Pos..]}'");
        decimal floored = decimal.Floor(value);
        if (floored < long.MinValue || floored > long.MaxValue)
            throw new OverflowException($"式の値が 64 ビット整数の範囲を超えました: {expr}");
        return (long)floored;
    }

    private ref struct ExprParser(string text, long n)
    {
        public int Pos;
        public readonly bool AtEnd => Pos >= text.Length;

        public void SkipSpaces()
        {
            while (Pos < text.Length && char.IsWhiteSpace(text[Pos])) Pos++;
        }

        public decimal ParseAddSub()
        {
            decimal left = ParseMulDiv();
            while (true)
            {
                SkipSpaces();
                if (AtEnd) break;
                char op = text[Pos];
                if (op is not ('+' or '-')) break;
                Pos++;
                decimal right = ParseMulDiv();
                left = op == '+' ? left + right : left - right;
            }
            return left;
        }

        private decimal ParseMulDiv()
        {
            decimal left = ParseUnary();
            while (true)
            {
                SkipSpaces();
                if (AtEnd) break;
                char op = text[Pos];
                if (op is not ('*' or '/' or '%')) break;
                Pos++;
                decimal right = ParseUnary();
                left = op switch
                {
                    '*' => left * right,
                    '/' => right == 0 ? throw new DivideByZeroException("0 で割ることはできません") : left / right,
                    _ => right == 0 ? throw new DivideByZeroException("0 で割ることはできません") : left % right,
                };
            }
            return left;
        }

        private decimal ParseUnary()
        {
            SkipSpaces();
            if (!AtEnd && text[Pos] is '+' or '-')
            {
                char op = text[Pos++];
                decimal v = ParseUnary();
                return op == '-' ? -v : v;
            }
            return ParsePrimary();
        }

        private decimal ParsePrimary()
        {
            SkipSpaces();
            if (AtEnd) throw new FormatException("式が途中で終わっています");
            if (text[Pos] == '(')
            {
                Pos++;
                decimal inner = ParseAddSub();
                SkipSpaces();
                if (AtEnd || text[Pos] != ')') throw new FormatException("')' が足りません");
                Pos++;
                return inner;
            }
            if (text[Pos] == 'N' && (Pos + 1 >= text.Length || !char.IsLetterOrDigit(text[Pos + 1]) && text[Pos + 1] != '_'))
            {
                Pos++;
                return n;
            }
            int start = Pos;
            bool dot = false;
            while (Pos < text.Length && (char.IsAsciiDigit(text[Pos]) || (!dot && text[Pos] == '.')))
            {
                if (text[Pos] == '.') dot = true;
                Pos++;
            }
            if (Pos > start && decimal.TryParse(text.AsSpan(start, Pos - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var num))
                return num;
            throw new FormatException($"式として読めません: '{text[start..]}'");
        }
    }
}
