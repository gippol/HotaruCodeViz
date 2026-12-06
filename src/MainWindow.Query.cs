using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HotaruCodeViz;

// 🔍 タイムトラベル・クエリ：巻き戻しの記録を条件式で検索して、当たったステップへ飛ぶ（HistoryQuery.cs）
public partial class MainWindow
{
    /// <summary>スライダーの上に描く印の数の上限（多すぎると描くのが重いので、間引く）。</summary>
    private const int MaxQueryMarks = 2000;

    private IReadOnlyList<QueryMatch> _queryMatches = [];
    private string? _queryText;                 // 結果がどの式のものか（Enter で同じ式なら、探し直さずに次へ）
    private ExecutionHistory? _queryHistory;    // 結果がどの記録のものか
    private long _queryDropped;                 // 探したときに捨てられていた古い記録の数（記録の番号のずれを直すため）
    private QueryMatch? _queryCurrent;
    private CancellationTokenSource? _queryCancel;

    private void QueryRun_Click(object sender, RoutedEventArgs e)
    {
        if (_queryCancel is not null)
        {
            _queryCancel.Cancel();
            return;
        }
        RunQuery(thenMove: +1);
    }

    private void QueryNext_Click(object sender, RoutedEventArgs e) => MoveQuery(+1);
    private void QueryPrev_Click(object sender, RoutedEventArgs e) => MoveQuery(-1);

    /// <summary>Enter：式が前と同じなら次へ（Shift で前へ）、変わっていれば探し直す。</summary>
    private void QueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        int direction = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1;
        if (QueryResultsValid && QueryBox.Text.Trim() == _queryText) MoveQuery(direction);
        else if (_queryCancel is null) RunQuery(thenMove: direction);
    }

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (QueryNextButton is null) return; // 初期化中
        UpdateQueryButtons();
    }

    /// <summary>結果が今の記録のものか（実行し直すと記録は別のものになる）。</summary>
    private bool QueryResultsValid => _queryMatches.Count > 0 && _queryHistory is not null && ReferenceEquals(_queryHistory, _history);

    private void UpdateQueryButtons()
    {
        if (QueryNextButton is null) return; // 初期化中（スライダーのほうが先にできて、UpdateTimeline から呼ばれる）
        bool can = QueryResultsValid && QueryBox.Text.Trim() == _queryText && CanTimeTravel;
        QueryPrevButton.IsEnabled = QueryNextButton.IsEnabled = can;
    }

    private async void RunQuery(int thenMove)
    {
        var text = QueryBox.Text.Trim();
        if (text.Length == 0)
        {
            ClearQuery("条件を書いてください（例：x > 100 && i == 3）");
            return;
        }
        if (_history is not { Count: > 0 } history)
        {
            ClearQuery(RecordCheck?.IsChecked == true
                ? "まだ記録がありません（実行すると探せます）"
                : "巻き戻しの記録がオフなので探せません（「記録」をオンにして実行してください）");
            return;
        }
        if (!CanTimeTravel)
        {
            ClearQuery("探せるのは、一時停止中か実行が終わったあとです");
            return;
        }

        QExpr expr;
        try
        {
            expr = QueryParser.Parse(text);
        }
        catch (QueryException ex)
        {
            ClearQuery("⚠ " + ex.Message);
            // 間違えたところを選ぶ
            int at = Math.Clamp(ex.Position, 0, QueryBox.Text.Length);
            int lead = QueryBox.Text.Length - QueryBox.Text.TrimStart().Length;
            QueryBox.Focus();
            QueryBox.Select(Math.Min(at + lead, QueryBox.Text.Length), at + lead < QueryBox.Text.Length ? 1 : 0);
            return;
        }

        var map = _map;
        // 番号のずれを直す基準は、探し始める前の数（探しているあいだに記録が増えることもある）
        long dropped = history.Dropped;
        using var cancel = new CancellationTokenSource();
        _queryCancel = cancel;
        QueryRunButton.Content = "⏹ 中止";
        QueryText.Text = $"記録 {history.Count:N0} ステップを探しています…";

        QueryResult result;
        try
        {
            // 記録の読み出しは ExecutionHistory の中でロックしている。呼び出しの番号は呼び出しの記録から引く
            result = await Task.Run(() => HistoryQuery.Run(expr, history, map, FrameAt, cancel.Token));
        }
        catch (OperationCanceledException)
        {
            ClearQuery("中止しました");
            return;
        }
        catch (Exception ex)
        {
            ClearQuery($"⚠ 検索中にエラーが起きました（{ex.GetType().Name}）");
            return;
        }
        finally
        {
            if (ReferenceEquals(_queryCancel, cancel)) _queryCancel = null;
            if (!_closing) QueryRunButton.Content = "探す";
        }

        if (_closing) return;
        if (!ReferenceEquals(history, _history) || history.Dropped != dropped)
        {
            ClearQuery("探しているあいだに記録が変わったため、結果を捨てました（もう一度探してください）");
            return;
        }
        _queryMatches = result.Matches;
        _queryText = text;
        _queryHistory = history;
        _queryDropped = dropped;
        _queryCurrent = null;
        DrawQueryMarks();
        UpdateQueryButtons();

        if (result.Scanned == 0)
        {
            QueryText.Text = "変数の値の記録がありません（「変数ウォッチ」をオンにして実行してください）";
            return;
        }
        var missing = result.Missing.Count > 0
            ? $"　⚠ 「{string.Join("」「", result.Missing)}」は記録のどこにもありません（変数ウォッチに出る名前で書いてください）"
            : "";
        if (result.Matches.Count == 0)
        {
            QueryText.Text = $"見つかりませんでした（{result.Scanned:N0} 個の文のステップを調べました）" + missing;
            return;
        }
        QueryText.Text = $"{result.Matches.Count:N0} 件見つかりました" +
                         (result.Matches.Count >= HistoryQuery.MaxMatches ? "（多すぎるので、ここまで）" : "") + missing;
        MoveQuery(thenMove, announceCount: true);
    }

    /// <summary>今表示しているステップから、direction の向きにいちばん近い当たりへ飛ぶ（端まで行ったら反対の端へ）。</summary>
    private void MoveQuery(int direction, bool announceCount = false)
    {
        if (!QueryResultsValid || _history is not { } history) return;
        if (!CanTimeTravel)
        {
            QueryText.Text = "当たりへ飛べるのは、一時停止中か実行が終わったあとです";
            return;
        }

        // 今のステップ番号（最新を見ているときは最新）
        int count = history.Count;
        int index = _viewingHistory ? Math.Clamp((int)TimelineSlider.Value, 0, count - 1) : count - 1;
        long now = history.Get(index).Step;

        // 記録の古い分が捨てられて、もう戻れない当たりは飛ばす
        long shift = history.Dropped - _queryDropped;
        var usable = _queryMatches.Where(m => m.Index - shift >= 0 && m.Index - shift < count).ToList();
        if (usable.Count == 0)
        {
            QueryText.Text = "当たったステップは、もう記録から消えています（もう一度探してください）";
            return;
        }

        bool wrapped = false;
        QueryMatch? target = direction > 0
            ? usable.FirstOrDefault(m => m.Step > now)
            : usable.LastOrDefault(m => m.Step < now);
        if (target is null)
        {
            target = direction > 0 ? usable[0] : usable[^1];
            wrapped = true;
        }

        int at = (int)(target.Index - shift);
        _queryCurrent = target;
        MoveTimeline(at); // ValueChanged → ShowHistory
        DrawQueryMarks();

        int number = usable.IndexOf(target) + 1;
        QueryText.Text = $"{number:N0} / {usable.Count:N0} 件目：ステップ {target.Step:N0}・行 {target.Line}（{target.Scope}）　{target.Detail}" +
                         (wrapped && !announceCount ? (direction > 0 ? "　↩ 最初に戻りました" : "　↩ 最後に戻りました") : "");
        StatusText.Text = $"🔍 「{_queryText}」に合うステップ（値はこの文を実行する直前のもの" +
                          (_queryText!.Contains("changed(") ? "。changed() は、新しい値が初めて見えた文に止まるので、変えたのは 1 つ前の文（F7 で戻れます）" : "") +
                          "）。Enter で次、Shift+Enter で前へ";
    }

    /// <summary>結果を消す（新しく実行したとき・式が間違っていたとき）。</summary>
    private void ClearQuery(string? message = null)
    {
        _queryCancel?.Cancel();
        _queryMatches = [];
        _queryText = null;
        _queryHistory = null;
        _queryCurrent = null;
        if (QueryText is null) return;
        if (message is not null) QueryText.Text = message;
        DrawQueryMarks();
        UpdateQueryButtons();
    }

    // ---- スライダーの上の印 ----

    private void TimelineSlider_SizeChanged(object sender, SizeChangedEventArgs e) => DrawQueryMarks();

    private void DrawQueryMarks()
    {
        if (QueryMarks is null) return;
        QueryMarks.Children.Clear();
        // 印は飛べるとき（一時停止中・終わったあと）だけ。実行中は毎ステップ描き直すことになって重い
        if (!QueryResultsValid || !CanTimeTravel || _history is not { Count: > 1 } history) return;
        if (TimelineSlider.Template?.FindName("PART_Track", TimelineSlider) is not Track { ActualWidth: > 0 } track) return;

        // つまみの中心が動く範囲（トラックの左右から、つまみの幅の半分ずつ内側）
        double thumb = track.Thumb?.ActualWidth ?? 0;
        var origin = track.TranslatePoint(new Point(0, 0), QueryMarks);
        double left = origin.X + thumb / 2, width = track.ActualWidth - thumb;
        if (width <= 0) return;

        int count = history.Count;
        long shift = history.Dropped - _queryDropped;
        double max = Math.Max(1, count - 1);
        double height = QueryMarks.ActualHeight;
        var brush = Palette.Pick(0xFF8F00, 0xFFB300, 0xFCA044);
        var pixels = new HashSet<int>();

        int drawn = 0;
        foreach (var m in _queryMatches)
        {
            long at = m.Index - shift;
            if (at < 0) continue;
            double x = left + at / max * width;
            if (!pixels.Add((int)x) && !ReferenceEquals(m, _queryCurrent)) continue; // 同じ点に重ねて描かない
            bool current = ReferenceEquals(m, _queryCurrent);
            // 上下の端に描く（真ん中はつまみが重なって隠れる）
            var mark = new Rectangle
            {
                Width = current ? 3 : 2,
                Height = height,
                Fill = current ? Palette.Danger : brush,
                Opacity = current ? 1 : 0.85,
            };
            Canvas.SetLeft(mark, x - mark.Width / 2);
            Canvas.SetTop(mark, 0);
            QueryMarks.Children.Add(mark);
            if (++drawn >= MaxQueryMarks) break;
        }
    }
}
