using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.CodeAnalysis;

namespace HotaruCodeViz;

/// <summary>⚖ 比較タブの一覧の 1 行。Step は自分の解答でその食い違いが見えたステップ（止められないなら -1）。</summary>
public sealed record CompareRow(string Name, string Result, string Mine, string Model, string Where, long Step, string StopText)
{
    public string Label => $"{Name}: {Result}";

    public override string ToString() => Label;
}

/// <summary>
/// ⚖ 比較タブ：自分の解答と模範解答を同じ入力で全速で実行して比べ、最初に食い違ったステップで自分の解答を止める。
/// Tracer は 1 つしかないので、2つを交互に進める代わりに、模範解答 → 自分の解答の順に 1 回ずつ走らせて記録を比べる。
/// 止めるときは、比べたときと同じコンパイル結果で自分の解答をもう一度実行し、そのステップ（Tracer.PauseAtStep）で一時停止する。
/// </summary>
public partial class MainWindow
{
    private const long CompareStepLimit = 50_000_000;

    private bool _comparing;
    private volatile bool _compareCancel;
    private volatile string _comparingWhich = "";
    private readonly ObservableCollection<CompareRow> _compareRows = new();

    // 止めて実行するための、比べたときの自分の解答（構文木・ソース・コンパイル結果・入力・設定）
    private SyntaxTree? _compareTree;
    private string? _compareSource;
    private BuildResult? _compareMine;
    private string _compareInput = "";
    private bool _compareWatch;
    private bool _compareOverflow;

    /// <summary>今の実行を止める予定の、食い違ったステップ（なければ long.MaxValue）と、そこで出す説明。</summary>
    private long _compareStopStep = long.MaxValue;
    private string _compareStopText = "";

    private void InitCompare()
    {
        CompareList.ItemsSource = _compareRows;
        CompareSummaryText.Text = "模範解答を下の欄に貼って「⚖ 比べて止める」を押してください";
    }

    private void CompareCopyCode_Click(object sender, RoutedEventArgs e)
    {
        CompareModelBox.Text = SourceBox.Text;
        CompareSummaryText.Text = "今のコードを模範解答欄に写しました。左のコードを書き換えてから比べると、書き換える前との違いが分かります";
    }

    private void CompareSwap_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _building) return;
        (SourceBox.Text, CompareModelBox.Text) = (CompareModelBox.Text, SourceBox.Text);
        CompareSummaryText.Text = "左のコードと模範解答を入れ替えました";
    }

    /// <summary>止めて実行するときのステータスの頭（Highlight から呼ばれる）。止まったら 1 回だけ出す。</summary>
    private string CompareStopStatus()
    {
        _compareStopStep = long.MaxValue;
        return $"⚖ {_compareStopText}　";
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _building) return;
        string modelText = CompareModelBox.Text;
        if (modelText.Trim() == "")
        {
            CompareSummaryText.Text = "模範解答の欄が空です（比べる相手のコードを貼ってください）";
            return;
        }
        bool vars = CompareVarsCheck.IsChecked == true;
        bool output = CompareOutputCheck.IsChecked == true;
        if (!vars && !output)
        {
            CompareSummaryText.Text = "「変数」か「出力」の少なくとも一方をオンにしてください";
            return;
        }
        var exclude = SolutionCompare.ParseNames(CompareExcludeBox.Text);

        _compareRows.Clear();
        _compareMine = null;
        _compareStopStep = long.MaxValue;
        _parseTimer.Stop();
        Parse();
        OutputBox.Clear();
        var tree = _tree!;
        string source = SourceBox.Text;
        string input = InputBox.Text;
        // 止めて実行するときと同じコンパイル結果を使う（ステップの番号をそろえるため）ので、ふだんの実行と同じ設定で作る。
        // 変数を比べるなら、ウォッチはオンにする
        bool watch = vars || WatchCheck.IsChecked == true;
        bool exprs = ExprCheck.IsChecked == true;
        bool overflow = OverflowCheck.IsChecked == true;
        var conditions = ActiveBreakConditions();

        _building = true;
        UpdateButtons();
        StatusText.Text = "コンパイル中…（自分の解答と模範解答）";
        CompareSummaryText.Text = "コンパイル中…";
        BuildResult mine, model;
        try
        {
            (mine, model) = await Task.Run(() => (
                CodeRunner.Build(tree, watch, exprs, conditions, calls: watch, overflow: overflow),
                CodeRunner.Build(CodeRunner.Parse(modelText), watch: vars, expressions: false)));
        }
        catch (Exception ex)
        {
            AppendOutput($"💥 コンパイル処理で例外: {ex}\n");
            StatusText.Text = CompareSummaryText.Text = "コンパイル処理で例外が出ました（出力欄を見てください）";
            return;
        }
        finally
        {
            _building = false;
            UpdateButtons();
        }

        foreach (var note in mine.Notes) AppendOutput("ℹ 自分の解答: " + note + "\n");
        foreach (var note in model.Notes) AppendOutput("ℹ 模範解答: " + note + "\n");
        if (mine.Bytes is null || model.Bytes is null)
        {
            if (mine.Bytes is null) AppendOutput("❌ 自分の解答（左のコード）のコンパイルエラー\n" + string.Join("\n", mine.Errors) + "\n");
            if (model.Bytes is null) AppendOutput("❌ 模範解答のコンパイルエラー\n" + string.Join("\n", model.Errors) + "\n");
            string which = mine.Bytes is null && model.Bytes is null ? "両方" : mine.Bytes is null ? "自分の解答" : "模範解答";
            StatusText.Text = CompareSummaryText.Text = $"{which}がコンパイルできません（出力欄を見てください）";
            return;
        }

        _map = mine.Map;
        StartCalls(mine, false);
        ClearHistory();
        ClearHeatmap();
        _comparing = true;
        _compareCancel = false;
        _running = true;
        UpdateButtons();
        CompareSummaryText.Text = "⚖ 比較中…";
        AppendOutput("⚖ 比較開始（模範解答 → 自分の解答の順に、全速で実行します）\n");

        var mineRec = new CompareRecorder(mine.Map);
        var modelRec = new CompareRecorder(model.Map);
        var thread = new Thread(() =>
        {
            bool finished = RunForCompare("模範解答", model, modelRec, input, false)
                            && RunForCompare("自分の解答", mine, mineRec, input, overflow);
            CompareReport? report = null;
            string? error = null;
            try
            {
                if (finished) report = SolutionCompare.Compare(mineRec, modelRec, vars, output, exclude);
            }
            catch (Exception ex) // 背景のスレッドの例外はアプリごと落とすので、ここで捕まえる
            {
                error = ex.ToString();
            }
            Dispatcher.BeginInvoke(() =>
            {
                _comparing = false;
                _running = false;
                UpdateButtons();
                if (error is not null)
                {
                    AppendOutput($"💥 比べる処理で例外: {error}\n");
                    StatusText.Text = CompareSummaryText.Text = "比べる処理で例外が出ました（出力欄を見てください）";
                    return;
                }
                if (report is null)
                {
                    StatusText.Text = CompareSummaryText.Text = "⏹ 比較を止めました";
                    AppendOutput("⏹ 比較を止めました\n");
                    return;
                }
                _compareTree = tree;
                _compareSource = source;
                _compareMine = mine;
                _compareInput = input;
                _compareWatch = watch;
                _compareOverflow = overflow;
                FinishCompare(report, mineRec, modelRec, mine.Map, model.Map);
            });
        })
        { IsBackground = true, Name = "Compare" };
        thread.Start();
    }

    /// <summary>1 つを全速で実行して記録する（ユーザーコードのスレッドで呼ぶ）。停止ボタンで止めたら false。</summary>
    private bool RunForCompare(string which, BuildResult build, CompareRecorder rec, string input, bool overflow)
    {
        _comparingWhich = which;
        Tracer.Reset();
        // Reset は停止の合図も消すので、ここでもう一度見る
        if (_compareCancel) return false;
        Tracer.FastForward = true;
        Tracer.MaxSteps = CompareStepLimit;
        // 探知機をオンにして実行すると、あふれたところで 1 歩増えるので、それに合わせる
        Tracer.CountOverflowSteps = overflow;
        Tracer.OnVars = rec.OnVars;
        Console.SetIn(new StringReader(input));
        Console.SetOut(rec.Output);
        try
        {
            CodeRunner.Execute(build.Bytes!, build.ReferenceFiles);
        }
        catch (StepLimitExceededException)
        {
            rec.Failure = $"⏱ {CompareStepLimit:N0} ステップで打ち切り";
        }
        catch (ExecutionStoppedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            rec.Failure = $"💥 例外 {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            Tracer.OnVars = null;
        }
        rec.Steps = Math.Min(Tracer.StepCount, CompareStepLimit);
        return true;
    }

    private void FinishCompare(CompareReport report, CompareRecorder mineRec, CompareRecorder modelRec,
        Dictionary<int, HitInfo> mineMap, Dictionary<int, HitInfo> modelMap)
    {
        string Line(Dictionary<int, HitInfo> map, ValueChange? c) =>
            c is not null && map.TryGetValue(c.Id, out var info) ? $"行 {LineOf(info.Node) + 1}" : "";

        // 一覧：食い違ったもの（自分の解答で早く起きた順。自分の解答で起きていないものはその後）→ 同じだったもの
        var rows = new List<(long Key, CompareRow Row)>();
        foreach (var v in report.Vars)
        {
            if (v.Same)
            {
                rows.Add((long.MaxValue, new CompareRow(v.Name, $"✅ 同じ（{v.MineCount:N0} 回変化）" + (v.Truncated ? " ※途中まで" : ""),
                    "", "", "", -1, "")));
                continue;
            }
            string result = v.Mine is null ? $"❌ 自分は {v.Index + 1} 回目の変化がない"
                : v.Model is null ? $"❌ 模範は {v.Index + 1} 回目の変化がない"
                : $"❌ {v.Index + 1} 回目の変化で違う";
            string where = string.Join("　", new[]
            {
                v.Mine is null ? "" : $"自分 {Line(mineMap, v.Mine)}（ステップ {v.Mine.Step:N0}）",
                v.Model is null ? "" : $"模範 {Line(modelMap, v.Model)}",
            }.Where(s => s != ""));
            long step = v.Mine?.Step ?? -1;
            string stop = $"ここで {v.Name} が模範解答と食い違いました（自分 {v.Mine?.Value ?? "変化なし"} / 模範 {v.Model?.Value ?? "変化なし"}、直前の文で変わりました）";
            rows.Add((step < 0 ? long.MaxValue - 1 : step,
                new CompareRow(v.Name, result, v.Mine?.Value ?? "（変化なし）", v.Model?.Value ?? "（変化なし）", where, step, stop)));
        }
        if (report.Output is { } o)
        {
            if (o.Same)
            {
                rows.Add((long.MaxValue, new CompareRow("（出力）", "✅ 同じ" + (o.Truncated ? " ※途中まで" : ""), "", "", "", -1, "")));
            }
            else
            {
                string stop = $"次で、模範解答と違う出力（{o.Line} 行目）を書きます（自分「{o.Mine}」/ 模範「{o.Model}」）";
                rows.Add((o.Step < 0 ? long.MaxValue - 1 : o.Step, new CompareRow("（出力）", $"❌ {o.Line} 行目が違う",
                    o.Mine ?? "（行がない）", o.Model ?? "（行がない）", o.Step < 0 ? "" : $"自分（ステップ {o.Step:N0}）", o.Step, stop)));
            }
        }
        foreach (var (_, row) in rows.OrderBy(r => r.Key)) _compareRows.Add(row);

        // 上の 1 行のまとめ
        var notes = new List<string>();
        if (modelRec.Failure is { } mf) notes.Add($"模範解答: {mf}");
        if (mineRec.Failure is { } f) notes.Add($"自分の解答: {f}");
        if (report.OnlyMine.Count > 0) notes.Add($"自分にしかない変数（比べていない）: {Names(report.OnlyMine)}");
        if (report.OnlyModel.Count > 0) notes.Add($"模範にしかない変数（比べていない）: {Names(report.OnlyModel)}");
        if (report.Excluded.Count > 0) notes.Add($"比べなかった変数: {Names(report.Excluded)}");
        string tail = notes.Count > 0 ? "\n" + string.Join("\n", notes) : "";
        string steps = $"（自分 {mineRec.Steps:N0} / 模範 {modelRec.Steps:N0} ステップ）";

        var firstRow = _compareRows.FirstOrDefault(r => !r.Result.StartsWith("✅"));
        if (report.First is null || firstRow is null)
        {
            bool compared = report.Vars.Count > 0 || report.Output is not null;
            CompareSummaryText.Text = (compared ? "🎉 食い違いは見つかりませんでした" : "比べられるもの（同じ名前の変数・出力）がありませんでした") + steps + tail;
            StatusText.Text = "⚖ 比較終了：" + (compared ? "食い違いなし" : "比べられるものなし");
            AppendOutput("⚖ " + CompareSummaryText.Text + "\n");
            return;
        }

        CompareList.SelectedItem = firstRow;
        CompareList.ScrollIntoView(firstRow);
        string what = $"{firstRow.Name}（自分 {firstRow.Mine} / 模範 {firstRow.Model}）";
        if (firstRow.Step > 0)
        {
            CompareSummaryText.Text = $"❌ 最初の食い違い：ステップ {firstRow.Step:N0} の {what} → 自分の解答をそこで止めます" + steps + tail;
            AppendOutput("⚖ " + CompareSummaryText.Text + "\n");
            StartComparedRun(firstRow);
        }
        else
        {
            CompareSummaryText.Text = $"❌ {what}：自分の解答が先に終わりました（止めるところがありません）" + steps + tail;
            StatusText.Text = "⚖ 比較終了：自分の解答が先に終わりました";
            AppendOutput("⚖ " + CompareSummaryText.Text + "\n");
        }
    }

    private static string Names(List<string> names) =>
        names.Count <= 8 ? string.Join(", ", names) : string.Join(", ", names.Take(8)) + $" ほか {names.Count - 8} 個";

    private void CompareStopHere_Click(object sender, RoutedEventArgs e)
    {
        if (CompareList.SelectedItem is CompareRow row) StartComparedRun(row);
    }

    private void CompareList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(CompareList, source) is ListViewItem { Content: CompareRow row })
            StartComparedRun(row);
    }

    /// <summary>比べたときの自分の解答をもう一度実行して、その行の食い違いのステップで止める。</summary>
    private void StartComparedRun(CompareRow row)
    {
        if (_building || BatchRunning) return;
        if (_running)
        {
            StatusText.Text = "自分の解答を実行中です。⏹ 停止してから、もう一度押してください";
            return;
        }
        if (row.Step <= 0)
        {
            StatusText.Text = row.Result.StartsWith("✅") ? "食い違っていないので、止めるところはありません" : "自分の解答では起きていない食い違いなので、止められません";
            return;
        }
        if (_compareMine is not { Bytes: { } bytes } mine || _tree != _compareTree || SourceBox.Text != _compareSource)
        {
            StatusText.Text = "比べたあとにコードが変わったので、もう一度「⚖ 比べて止める」を押してください";
            return;
        }

        OutputBox.Clear();
        _watch.Clear();
        _prevWatch.Clear();
        WatchTitle.Text = "変数ウォッチ";
        _compareStopStep = row.Step;
        _compareStopText = row.StopText;
        AppendOutput($"⚖ 自分の解答を、食い違ったステップ {row.Step:N0} まで早送りして止めます：{row.Name}\n");
        BeginRun(mine, bytes, RunMode.Fast, _compareInput, _compareWatch, _compareOverflow, pauseAtStep: row.Step);
    }
}
