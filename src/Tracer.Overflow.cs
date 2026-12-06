using System.Globalization;

namespace HotaruCodeViz;

/// <summary>見つけたオーバーフロー 1 つ分（場所ごとに最初の 1 回）。</summary>
/// <param name="Detail">例：「100,000 × 100,000 = 10,000,000,000 は int に入りません（int は ±2,147,483,647 まで）→ 1,410,065,408 になりました」</param>
/// <param name="Wrapped">実際に入った（あふれて回り込んだ）値</param>
public sealed record OverflowReport(int Id, string Detail, string Wrapped);

/// <summary>
/// オーバーフロー探知機：計装した int / long の + - * と += -= *= から呼ばれる。
/// unchecked のときと同じ値（あふれたら回り込んだ値）を返すので、プログラムの動きは変わらない。
/// あふれたら、場所ごとに最初の 1 回だけ知らせて（StopOnOverflow なら）止まる。
/// </summary>
public static partial class Tracer
{
    /// <summary>オーバーフローを見つけたとき。場所（ID）ごとに最初の 1 回だけ呼ぶ。ユーザーコードのスレッドから呼ばれる。</summary>
    public static Action<OverflowReport>? OnOverflow;

    /// <summary>true なら、場所ごとに最初のオーバーフローで一時停止する。</summary>
    public static volatile bool StopOnOverflow;

    /// <summary>
    /// true なら、止まらずに「止まったときと同じだけ」ステップを数える
    /// （2つの解答の比較で、全速で走らせたときのステップ番号を、探知機をオンにして実行したときとそろえるため）。
    /// </summary>
    public static volatile bool CountOverflowSteps;

    private static readonly Dictionary<int, long> _overflowCounts = new();

    /// <summary>場所（ID）ごとのオーバーフローの回数。</summary>
    public static Dictionary<int, long> OverflowCounts()
    {
        lock (_overflowCounts) return new Dictionary<int, long>(_overflowCounts);
    }

    private static void ResetOverflow()
    {
        OnOverflow = null;
        StopOnOverflow = false;
        CountOverflowSteps = false;
        lock (_overflowCounts) _overflowCounts.Clear();
    }

    // ---- int ----

    public static int OvAdd(int id, int a, int b)
    {
        int r = unchecked(a + b);
        if (((a ^ r) & (b ^ r)) < 0) Overflowed(id, a, "+", b, (long)a + b, r, "int");
        return r;
    }

    public static int OvSub(int id, int a, int b)
    {
        int r = unchecked(a - b);
        if (((a ^ b) & (a ^ r)) < 0) Overflowed(id, a, "-", b, (long)a - b, r, "int");
        return r;
    }

    public static int OvMul(int id, int a, int b)
    {
        long exact = (long)a * b;
        int r = unchecked((int)exact);
        if (exact != r) Overflowed(id, a, "×", b, exact, r, "int");
        return r;
    }

    public static int OvAddTo(int id, ref int x, int y) => x = OvAdd(id, x, y);
    public static int OvSubTo(int id, ref int x, int y) => x = OvSub(id, x, y);
    public static int OvMulTo(int id, ref int x, int y) => x = OvMul(id, x, y);

    // ---- long ----

    public static long OvAdd(int id, long a, long b)
    {
        long r = unchecked(a + b);
        if (((a ^ r) & (b ^ r)) < 0) Overflowed(id, a, "+", b, (Int128)a + b, r, "long");
        return r;
    }

    public static long OvSub(int id, long a, long b)
    {
        long r = unchecked(a - b);
        if (((a ^ b) & (a ^ r)) < 0) Overflowed(id, a, "-", b, (Int128)a - b, r, "long");
        return r;
    }

    public static long OvMul(int id, long a, long b)
    {
        long high = Math.BigMul(a, b, out long r);
        if (high != r >> 63) Overflowed(id, a, "×", b, (Int128)a * b, r, "long");
        return r;
    }

    public static long OvAddTo(int id, ref long x, long y) => x = OvAdd(id, x, y);
    public static long OvSubTo(int id, ref long x, long y) => x = OvSub(id, x, y);
    public static long OvMulTo(int id, ref long x, long y) => x = OvMul(id, x, y);

    // ---- 内部 ----

    private static void Overflowed(int id, long a, string op, long b, Int128 exact, long wrapped, string type)
    {
        // 値の文字列化（ユーザーの ToString など）の中では数えない・止まらない
        if (_busy) return;

        bool first;
        lock (_overflowCounts)
        {
            _overflowCounts.TryGetValue(id, out long n);
            _overflowCounts[id] = n + 1;
            first = n == 0;
        }
        if (!first) return;

        string max = type == "int" ? int.MaxValue.ToString("N0", CultureInfo.InvariantCulture) : long.MaxValue.ToString("N0", CultureInfo.InvariantCulture);
        string detail = $"{N(a)} {op} {N(b)} = {exact.ToString("N0", CultureInfo.InvariantCulture)} は {type} に入りません" +
                        $"（{type} は ±{max} まで）→ {N(wrapped)} になりました";
        var report = new OverflowReport(id, detail, N(wrapped));
        OnOverflow?.Invoke(report);

        if (!StopOnOverflow)
        {
            if (CountOverflowSteps) Interlocked.Increment(ref _steps);
            return;
        }
        if (_stop) throw new ExecutionStoppedException();
        long step = Interlocked.Increment(ref _steps);
        _fast = false;
        _paused = true;
        string value = "💥 " + report.Wrapped;
        History?.Add(id, value, null, step);
        Notify(new HitEvent(id, value, null, step), 1.0);
    }

    private static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
}
