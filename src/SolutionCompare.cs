using System.IO;
using System.Text;

namespace HotaruCodeViz;

/// <summary>変数の値が変わったときの記録 1 つ（変わったのが見えたステップと、その計装ポイント ID）。</summary>
public sealed record ValueChange(string Value, long Step, int Id);

/// <summary>
/// 2つの解答の比較で、片方の実行を記録する。
/// 変数は「名前ごとに、値が変わった順の列」だけを覚える（同じ値が続く間は覚えない）。
/// 出力は、文字を書いたときのステップを覚えておき、食い違った文字を書いたステップを後で引けるようにする。
/// </summary>
public sealed class CompareRecorder(Dictionary<int, HitInfo> map)
{
    /// <summary>変数 1 つで覚える変化の数の上限（これを超えたら、その変数のその先は比べない）。</summary>
    public const int MaxChanges = 200_000;

    /// <summary>全部の変数を合わせて覚える変化の数の上限（大きな配列が何度も変わっても、メモリを食いすぎないように）。</summary>
    public const int MaxTotalChanges = 1_000_000;

    private int _total;

    private readonly Dictionary<string, List<ValueChange>> _vars = new();
    private readonly HashSet<string> _truncated = new();
    private readonly object _lock = new();

    public IReadOnlyDictionary<string, List<ValueChange>> Vars => _vars;
    public IReadOnlySet<string> Truncated => _truncated;

    /// <summary>この実行の出力（ステップ付き）。</summary>
    public StepWriter Output { get; } = new(1_000_000);

    /// <summary>実行したステップ数。</summary>
    public long Steps { get; set; }

    /// <summary>最後まで走らなかった理由（例外・打ち切り）。最後まで走ったら null。</summary>
    public string? Failure { get; set; }

    /// <summary>Tracer.OnVars から呼ばれる。</summary>
    public void OnVars(int id, string[] values, long step)
    {
        if (!map.TryGetValue(id, out var info)) return;
        lock (_lock)
        {
            HashSet<string>? seen = null;
            for (int i = 0; i < values.Length && i < info.VarNames.Length; i++)
            {
                var name = info.VarNames[i];
                // 同名のローカル変数とフィールドが同じ文に並ぶ場合、手前の（シャドウしている）方だけを記録する
                if (info.VarNames.Length > 1)
                {
                    seen ??= new HashSet<string>();
                    if (!seen.Add(name)) continue;
                }
                if (!_vars.TryGetValue(name, out var list)) _vars[name] = list = new List<ValueChange>();
                if (list.Count > 0 && list[^1].Value == values[i]) continue;
                if (list.Count >= MaxChanges || _total >= MaxTotalChanges)
                {
                    _truncated.Add(name);
                    continue;
                }
                list.Add(new ValueChange(values[i], step, id));
                _total++;
            }
        }
    }
}

/// <summary>出力をためながら、どの文字をどのステップで書いたかを覚える TextWriter。</summary>
public sealed class StepWriter(int limit) : TextWriter
{
    private readonly StringBuilder _sb = new();
    private readonly List<(int Offset, long Step)> _marks = new();

    public override Encoding Encoding => Encoding.UTF8;

    /// <summary>上限を超えて、捨てた文字がある。</summary>
    public bool Truncated { get; private set; }

    public override void Write(char value) => Append(value.ToString());

    public override void Write(char[] buffer, int index, int count)
    {
        if (count > 0) Append(new string(buffer, index, count));
    }

    public override void Write(string? value)
    {
        if (!string.IsNullOrEmpty(value)) Append(value);
    }

    private void Append(string value)
    {
        if (value.Length == 0) return;
        lock (_sb)
        {
            int room = limit - _sb.Length;
            if (value.Length > room) Truncated = true;
            if (room <= 0) return;
            long step = Tracer.StepCount;
            if (_marks.Count == 0 || _marks[^1].Step != step) _marks.Add((_sb.Length, step));
            _sb.Append(value.AsSpan(0, Math.Min(value.Length, room)));
        }
    }

    /// <summary>offset 文字目を書いたときのステップ（offset が最後より後なら、最後に書いたステップ）。何も書いていなければ -1。</summary>
    public long StepAt(int offset)
    {
        lock (_sb)
        {
            if (_marks.Count == 0) return -1;
            int lo = 0, hi = _marks.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (_marks[mid].Offset <= offset) lo = mid; else hi = mid - 1;
            }
            return _marks[lo].Step;
        }
    }

    public override string ToString()
    {
        lock (_sb) return _sb.ToString();
    }
}

/// <summary>変数 1 つの比べた結果。Index は最初に食い違った変化の番号（0 から）。Mine / Model はそのときの値（もう変化がなければ null）。</summary>
public sealed record VarComparison(string Name, bool Same, int Index, ValueChange? Mine, ValueChange? Model, int MineCount, int ModelCount,
    bool Truncated);

/// <summary>出力を比べた結果。Line は最初に違う行（1 から、同じなら 0）。Step は自分の解答でその違いを書いたステップ（書いていなければ -1）。</summary>
public sealed record OutputComparison(bool Same, int Line, string? Mine, string? Model, long Step, bool Truncated);

/// <summary>最初に食い違ったところ。Step は自分の解答のステップ（自分の解答で起きていない食い違いなら -1）。</summary>
public sealed record Divergence(long Step, VarComparison? Var, OutputComparison? Output);

public sealed record CompareReport(
    List<VarComparison> Vars, List<string> OnlyMine, List<string> OnlyModel, List<string> Excluded,
    OutputComparison? Output, Divergence? First);

/// <summary>
/// 2つの解答（自分の解答と模範解答）を同じ入力で実行した記録を比べる。
/// 「同じ」の決め方：
///   変数 … 両方に同じ名前の変数があれば、値が変わった順の列を先頭から比べる（どの行で変わったか・何ステップ目かは問わない）
///   出力 … 行ごとに比べる（行末の空白と最後の空行は無視。🧪 テストと同じ）
/// 最初に食い違ったところ … 自分の解答で、いちばん早いステップで起きた食い違い
/// </summary>
public static class SolutionCompare
{
    public static CompareReport Compare(CompareRecorder mine, CompareRecorder model, bool vars, bool output,
        IReadOnlyCollection<string> exclude)
    {
        var excludeSet = new HashSet<string>(exclude);
        var results = new List<VarComparison>();
        var onlyMine = new List<string>();
        var onlyModel = new List<string>();
        var excluded = new List<string>();

        if (vars)
        {
            foreach (var name in mine.Vars.Keys.Union(model.Vars.Keys).Order(StringComparer.Ordinal))
            {
                if (excludeSet.Contains(name))
                {
                    excluded.Add(name);
                    continue;
                }
                bool inMine = mine.Vars.TryGetValue(name, out var a);
                bool inModel = model.Vars.TryGetValue(name, out var b);
                if (!inModel) { onlyMine.Add(name); continue; }
                if (!inMine) { onlyModel.Add(name); continue; }
                results.Add(CompareSequence(name, a!, b!, mine.Truncated.Contains(name), model.Truncated.Contains(name)));
            }
        }

        var outputResult = output ? CompareOutput(mine.Output, model.Output) : null;

        // 自分の解答で起きた食い違いのうち、いちばん早いもの。自分の解答で起きていない（自分のほうが先に終わった）ものは最後
        Divergence? first = null;
        long Key(long step) => step < 0 ? long.MaxValue : step;
        foreach (var v in results.Where(v => !v.Same))
        {
            long step = v.Mine?.Step ?? -1;
            if (first is null || Key(step) < Key(first.Step)) first = new Divergence(step, v, null);
        }
        if (outputResult is { Same: false } o && (first is null || Key(o.Step) < Key(first.Step)))
            first = new Divergence(o.Step, null, o);

        return new CompareReport(results, onlyMine, onlyModel, excluded, outputResult, first);
    }

    /// <param name="mineTruncated">自分の解答の記録を、上限で途中までしか覚えていない</param>
    /// <param name="modelTruncated">模範解答の記録を、上限で途中までしか覚えていない</param>
    public static VarComparison CompareSequence(string name, List<ValueChange> mine, List<ValueChange> model,
        bool mineTruncated = false, bool modelTruncated = false)
    {
        bool truncated = mineTruncated || modelTruncated;
        int n = Math.Min(mine.Count, model.Count);
        for (int i = 0; i < n; i++)
        {
            if (mine[i].Value != model[i].Value)
                return new VarComparison(name, false, i, mine[i], model[i], mine.Count, model.Count, truncated);
        }
        // 短いほうが上限で切った列なら、その先は分からないので食い違いにしない。
        // 切っていないほうが短いなら、本当に変化が足りない（長いほうが切った列でも、そこまでは本当にある）
        bool shorterTruncated = mine.Count < model.Count ? mineTruncated : modelTruncated;
        if (mine.Count == model.Count || shorterTruncated)
            return new VarComparison(name, true, -1, null, null, mine.Count, model.Count, truncated);
        return new VarComparison(name, false, n, n < mine.Count ? mine[n] : null, n < model.Count ? model[n] : null,
            mine.Count, model.Count, truncated);
    }

    public static OutputComparison CompareOutput(StepWriter mine, StepWriter model)
    {
        string mineText = mine.ToString(), modelText = model.ToString();
        bool truncated = mine.Truncated || model.Truncated;
        // 上限で \r\n の途中（\r の直後）で切られた場合の改行差を防ぐ
        string mineCmp = mine.Truncated ? mineText.TrimEnd('\r') : mineText;
        string modelCmp = model.Truncated ? modelText.TrimEnd('\r') : modelText;
        int line = TestJudge.FirstDifference(modelCmp, mineCmp);
        if (line == 0) return new OutputComparison(true, 0, null, null, -1, truncated);

        var a = TestJudge.Lines(mineCmp);
        var b = TestJudge.Lines(modelCmp);
        string? mineLine = line - 1 < a.Count ? a[line - 1] : null;
        string? modelLine = line - 1 < b.Count ? b[line - 1] : null;

        // 上限で切った末尾の不完全な行や、切り詰め以降の不足行は食い違いとみなさない
        if (truncated && IsTruncationDifference(line, a, b, mine.Truncated, model.Truncated, mineCmp, modelCmp))
            return new OutputComparison(true, 0, null, null, -1, true);

        // 自分の出力で、違う文字を書いたステップを探す（自分のほうの行が足りないなら、自分の解答では起きていない）
        long step = -1;
        if (mineLine is not null)
        {
            int column = 0;
            while (column < mineLine.Length && modelLine is not null && column < modelLine.Length && mineLine[column] == modelLine[column])
                column++;
            int offset = LineStart(mineText, line - 1) + column;
            step = mine.StepAt(offset);
        }
        return new OutputComparison(false, line, mineLine, modelLine, step, truncated);
    }

    private static bool IsTruncationDifference(int diffLine, List<string> a, List<string> b,
        bool mineTrunc, bool modelTrunc, string mineText, string modelText)
    {
        int idx = diffLine - 1;
        // 片方が上限で切れた結果、相手のほうが後続行を多く持っている場合
        if (idx >= a.Count && mineTrunc) return true;
        if (idx >= b.Count && modelTrunc) return true;
        if (idx >= a.Count || idx >= b.Count) return false;

        // 切り詰められた側の最終行で、途中までの文字列が一致している場合
        bool minePartial = mineTrunc && idx == a.Count - 1 && !mineText.EndsWith('\n');
        bool modelPartial = modelTrunc && idx == b.Count - 1 && !modelText.EndsWith('\n');
        if (minePartial && b[idx].StartsWith(a[idx], StringComparison.Ordinal)) return true;
        if (modelPartial && a[idx].StartsWith(b[idx], StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>生の出力の中で、index 行目（0 から）が始まる位置。</summary>
    private static int LineStart(string text, int index)
    {
        int pos = 0;
        for (int i = 0; i < index; i++)
        {
            int nl = text.IndexOf('\n', pos);
            if (nl < 0) return text.Length;
            pos = nl + 1;
        }
        return pos;
    }

    /// <summary>「比べない変数」の欄を、名前の一覧にする（カンマ・空白・読点で区切る）。</summary>
    public static List<string> ParseNames(string text) =>
        text.Split([',', ' ', '\t', '\r', '\n', '、', '，'], StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
}
