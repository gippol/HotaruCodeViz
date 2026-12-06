namespace HotaruCodeViz;

// 💥 オーバーフロー探知機：int / long の + - * と += -= *= が範囲を超えたら知らせて止まる
public partial class MainWindow
{
    private HashSet<int> _overflowIds = new();

    /// <summary>オーバーフローした場所（ID）→ 最初の 1 回の説明。</summary>
    private readonly Dictionary<int, string> _overflowDetails = new();

    /// <summary>実行の開始時（Tracer.Reset のあと）。</summary>
    private void StartOverflow(BuildResult result, bool enabled)
    {
        _overflowIds = enabled ? result.OverflowIds ?? new() : new();
        _overflowDetails.Clear();
        if (!enabled) return;

        int gen = _runGeneration;
        Tracer.StopOnOverflow = true;
        Tracer.OnOverflow = report => Dispatcher.BeginInvoke(() =>
        {
            if (_closing || gen != _runGeneration) return;
            _overflowDetails[report.Id] = report.Detail;
            if (!_map.TryGetValue(report.Id, out var info)) return;
            FlushOutput(); // それまでの Console 出力のあとに出す
            AppendOutput($"💥 オーバーフロー　行 {LineOf(info.Node) + 1}　{SyntaxHelpers.Snippet(info.Node)}\n   {report.Detail}\n");
        });
    }

    private bool IsOverflow(int id) => _overflowIds.Contains(id);

    /// <summary>オーバーフローで止まったステップのステータス。</summary>
    private string OverflowStatus(HitInfo info, int id) =>
        $"💥 オーバーフロー　行 {LineOf(info.Node) + 1}　{SyntaxHelpers.Snippet(info.Node)}　" +
        (_overflowDetails.TryGetValue(id, out var detail) ? detail : "") +
        "（▶ 再開で続ける。同じ場所では二度は止まりません）";

    /// <summary>実行の終わりに、オーバーフローした場所と回数をまとめて出す。</summary>
    private void FinishOverflow()
    {
        if (_overflowIds.Count == 0) return;
        var counts = Tracer.OverflowCounts();
        if (counts.Count == 0) return;

        var lines = counts
            .Where(kv => _map.ContainsKey(kv.Key))
            .Select(kv => (Info: _map[kv.Key], Count: kv.Value))
            .OrderBy(x => x.Info.Node.SpanStart)
            .Select(x => $"   行 {LineOf(x.Info.Node) + 1}　{SyntaxHelpers.Snippet(x.Info.Node)}　{x.Count:N0} 回");
        AppendOutput($"💥 オーバーフローした場所：{counts.Count} 箇所（long にする・掛ける前に割る・mod を取る、などを検討してください）\n" +
                     string.Join("\n", lines) + "\n");
    }
}
