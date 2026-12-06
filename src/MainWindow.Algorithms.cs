using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HotaruCodeViz;

/// <summary>🏁 アルゴリズム比較の 1 回分の結果。Stats は止めたときなどは null。</summary>
public sealed record AlgoResult(BatchOutcome Outcome, AlgorithmStats? Stats, string Output, bool OutputTruncated);

/// <summary>🏁 アルゴリズム比較の 1 行（名前・コード・最後に実行した結果）。</summary>
public sealed class AlgoEntry : INotifyPropertyChanged
{
    private string _name = "";
    private string _code = "";
    private AlgoResult? _result;
    private string _outputText = "";
    private string _note = "";

    public string Name { get => _name; set { if (Set(ref _name, value)) OnChanged(nameof(Label)); } }

    /// <summary>コードを書き換えたら、前の結果は当てにならないので消す。</summary>
    public string Code { get => _code; set { if (Set(ref _code, value)) Clear(); } }

    /// <summary>図鑑のサンプルの入力（テンプレートを使わないときに、左へ入れる入力の候補）。</summary>
    public string? SampleInput { get; init; }

    public AlgoResult? Result
    {
        get => _result;
        set
        {
            _result = value;
            OnChanged(string.Empty); // 結果から作る表示の文字を全部
        }
    }

    /// <summary>出力が、いちばん上のアルゴリズムと同じか（一覧全体を見て決めるので、外から入れる）。</summary>
    public string OutputText { get => _outputText; set => Set(ref _outputText, value); }

    /// <summary>右側に出す一言（打ち切った・例外・だいたいの値など）。</summary>
    public string Note { get => _note; set => Set(ref _note, value); }

    private void Clear()
    {
        Result = null;
        OutputText = Note = "";
    }

    private bool Finished => _result?.Outcome.End == BatchEnd.Finished;
    private string Approx => _result?.Stats?.Estimated == true ? "≈" : "";

    public string StepsText => _result is null || _result.Outcome.End == BatchEnd.Stopped ? ""
        : (_result.Outcome.End == BatchEnd.StepLimit ? "≥" : "") + _result.Outcome.Steps.ToString("N0");

    public string ComparisonsText => StatText(s => s.Comparisons);
    public string ReadsText => StatText(s => s.Reads);
    public string WritesText => StatText(s => s.Writes);
    public string SwapsText => StatText(s => s.Swaps);

    public string MemoryText => Finished && _result!.Outcome.AllocatedBytes >= 0 ? FormatBytes(_result.Outcome.AllocatedBytes) : "";

    public string TimeText => _result is null || _result.Outcome.End == BatchEnd.Stopped ? "" : $"{_result.Outcome.Seconds:N3} 秒";

    /// <summary>最後まで走ったときだけ、数を出す（途中で止まった数は、比べても意味がない）。</summary>
    private string StatText(Func<AlgorithmStats, long> pick) =>
        Finished && _result!.Stats is { } s ? Approx + pick(s).ToString("N0") : "";

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
        _ => $"{bytes / (1024.0 * 1024):N1} MB",
    };

    /// <summary>一覧の項目の名前（読み上げや UI Automation で使われる）。</summary>
    public string Label => StepsText == "" ? Name : $"{Name}: {StepsText} ステップ";

    public override string ToString() => Label;

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name);
        return true;
    }

    private void OnChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 🏁 アルゴリズム比較タブ：同じ入力をいくつかのコードに与えて全速で実行し、ステップ数・比較・[ ] の読み書き・交換・メモリ・時間を並べる。
/// 実行のしかたは ⚖ 比較と同じ（Tracer は 1 つなので 1 つずつ順に走らせる）。回数は AlgorithmMetrics が計装ポイントの回数から数える。
/// </summary>
public partial class MainWindow
{
    private const long AlgoStepLimit = 100_000_000;
    private const int AlgoOutputLimit = 1_000_000;

    /// <summary>準備運動の実行で走らせるステップ数の上限（0.1 秒くらい）。</summary>
    private const long AlgoWarmUpSteps = 2_000_000;

    /// <summary>「選んだコードを左へ」で、標準入力欄に入れる入力の大きさの上限（文字）。</summary>
    private const int AlgoMaxCopiedInput = 200_000;

    private bool _algoRunning;
    private volatile bool _algoCancel;
    private volatile string _algoWhich = "";
    private readonly ObservableCollection<AlgoEntry> _algos = new();

    /// <summary>最後に実行したときの入力（「選んだコードを左へ」で一緒に入れる）。</summary>
    private string? _algoLastInput;

    /// <summary>グラフにできる指標（名前・値の取り出し・表示）。値がないものは null。</summary>
    private sealed record AlgoChartMetric(string Name, Func<AlgoEntry, double?> Value, Func<double, string> Format);

    private static readonly AlgoChartMetric[] AlgoChartMetrics =
    [
        new("ステップ数", e => e.Result is { Outcome.End: BatchEnd.Finished } r ? r.Outcome.Steps : null, v => v.ToString("N0")),
        new("比較", e => Stat(e, s => s.Comparisons), v => v.ToString("N0")),
        new("[ ] 読み", e => Stat(e, s => s.Reads), v => v.ToString("N0")),
        new("[ ] 書き", e => Stat(e, s => s.Writes), v => v.ToString("N0")),
        new("交換", e => Stat(e, s => s.Swaps), v => v.ToString("N0")),
        new("メモリ", e => e.Result is { Outcome: { End: BatchEnd.Finished, AllocatedBytes: >= 0 } o } ? o.AllocatedBytes : null,
            v => AlgoEntry.FormatBytes((long)v)),
        new("時間", e => e.Result is { Outcome.End: BatchEnd.Finished } r ? r.Outcome.Seconds : null, v => $"{v:N3} 秒"),
    ];

    private static double? Stat(AlgoEntry e, Func<AlgorithmStats, long> pick) =>
        e.Result is { Outcome.End: BatchEnd.Finished, Stats: { } s } ? pick(s) : null;

    private void InitAlgorithms()
    {
        AlgoList.ItemsSource = _algos;
        AlgoList.SelectionChanged += (_, _) => UpdateAlgoEditor();
        foreach (var sample in AlgorithmSamples.All) AlgoSampleCombo.Items.Add(sample);
        AlgoSampleCombo.SelectedIndex = 0;
        foreach (var m in AlgoChartMetrics) AlgoMetricCombo.Items.Add(m.Name);
        AlgoMetricCombo.SelectedIndex = 0;
        AlgoTemplateBox.Text = DefaultTemplate.Replace("\n", Environment.NewLine);
        AlgoSummaryText.Text = "まずアルゴリズムを足してください（例：図鑑で「ソート：バブルソート」を選んで「＋ 同じ種類を全部」）";
        UpdateAlgoEditor();
    }

    private void UpdateAlgoEditor()
    {
        bool locked = _algoRunning || _building;
        AlgoEditor.IsEnabled = AlgoList.SelectedItem is AlgoEntry;
        AlgoNameBox.IsReadOnly = AlgoCodeBox.IsReadOnly = locked;
        AlgoEditPanel.IsEnabled = !locked;
    }

    private AlgoEntry AddAlgo(string name, string code, string? input = null)
    {
        // 同じ名前があったら、見分けられるように番号を付ける
        string unique = name;
        for (int i = 2; _algos.Any(a => a.Name == unique); i++) unique = $"{name} ({i})";
        var entry = new AlgoEntry { Name = unique, Code = code, SampleInput = input };
        // 名前を変えた・コードを書き換えて結果が消えた（PropertyName が空）ら、グラフと「出力」の欄を作り直す
        entry.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AlgoEntry.Name) or "" or null)
            {
                UpdateAlgoOutputs();
                DrawAlgoChart();
                // 実行し直す前のまとめは当てにならないので、書き換えたことを知らせる
                if (!_algoRunning && entry.Result is null && e.PropertyName is "" or null)
                    AlgoSummaryText.Text = $"「{entry.Name}」のコードを書き換えました。🏁 全部実行 で比べ直してください";
            }
        };
        _algos.Add(entry);
        AlgoList.SelectedItem = entry;
        AlgoList.ScrollIntoView(entry);
        DrawAlgoChart();
        return entry;
    }

    private void AlgoAddCurrent_Click(object sender, RoutedEventArgs e)
    {
        AddAlgo("今のコード", SourceBox.Text, InputBox.Text);
        AlgoSummaryText.Text = "左のコードを足しました（ここで書き換えても、左のコードは変わりません）";
    }

    private void AlgoAddSample_Click(object sender, RoutedEventArgs e)
    {
        if (AlgoSampleCombo.SelectedItem is AlgorithmSample s) AddAlgo(s.Name, s.Code, s.Input);
    }

    private void AlgoAddCategory_Click(object sender, RoutedEventArgs e)
    {
        if (AlgoSampleCombo.SelectedItem is not AlgorithmSample selected) return;
        var samples = AlgorithmSamples.All.Where(s => s.Category == selected.Category).ToList();
        foreach (var s in samples) AddAlgo(s.Name, s.Code, s.Input);
        AlgoSummaryText.Text = $"📚 「{selected.Category}」のサンプルを {samples.Count} 個足しました。🏁 全部実行で比べられます";
    }

    private void AlgoRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_algoRunning || _building || AlgoList.SelectedItem is not AlgoEntry entry) return;
        int index = _algos.IndexOf(entry);
        _algos.Remove(entry);
        if (_algos.Count > 0) AlgoList.SelectedIndex = Math.Min(index, _algos.Count - 1);
        UpdateAlgoOutputs();
        DrawAlgoChart();
    }

    private void AlgoToSource_Click(object sender, RoutedEventArgs e) => CopyAlgoToSource();

    /// <summary>見出しやスクロールバーのダブルクリックでは、左のコードを書き換えない。</summary>
    private void AlgoList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(AlgoList, source) is ListViewItem)
            CopyAlgoToSource();
    }

    /// <summary>選んだアルゴリズムのコードと入力を左に入れる（そのまま ▶ 実行 で動きを追える）。</summary>
    private void CopyAlgoToSource()
    {
        if (_running || _building || AlgoList.SelectedItem is not AlgoEntry entry) return;
        bool edited = SourceBox.Text != Sample && SourceBox.Text != _loadedSampleSource && SourceBox.Text != entry.Code;
        if (edited && MessageBox.Show(this, $"今のコードを「{entry.Name}」に置き換えます。よろしいですか？",
                "🏁 アルゴリズム比較", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        SourceBox.Text = entry.Code;
        _loadedSampleSource = entry.Code; // 置き換えたばかりのコードは「書き換えた」に数えない
        var input = _algoLastInput ?? entry.SampleInput;
        if (input is not null && input.Length > AlgoMaxCopiedInput)
        {
            // 何 MB もある入力を入れると、標準入力欄が固まってしまう
            StatusText.Text = $"🏁 「{entry.Name}」のコードを左に入れました。入力は {input.Length:N0} 文字と大きいので入れていません（N を小さくして実行し直すと入ります）";
            return;
        }
        if (input is not null) InputBox.Text = input.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        StatusText.Text = $"🏁 「{entry.Name}」のコードと入力を左に入れました（N が大きいと ▶ 実行 では時間がかかります。⏩ 早送り も使えます）";
    }

    private async void AlgoRun_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _building) return;
        var entries = _algos.ToList();
        if (entries.Count == 0)
        {
            AlgoSummaryText.Text = "アルゴリズムがありません（＋ 今のコード か ＋ 図鑑から で足してください）";
            return;
        }

        // 入力：どのアルゴリズムにも同じものを入れる
        string input;
        if (AlgoTemplateRadio.IsChecked == true)
        {
            if (!long.TryParse(AlgoNBox.Text.Trim().Replace(",", ""), out long n) || n < 0)
            {
                AlgoSummaryText.Text = "N には 0 以上の整数を書いてください";
                return;
            }
            try
            {
                input = InputGenerator.Generate(AlgoTemplateBox.Text, n, new Random(12345));
            }
            catch (Exception ex)
            {
                AlgoSummaryText.Text = $"テンプレートから入力を作れませんでした: {ex.Message}";
                return;
            }
        }
        else
        {
            input = InputBox.Text;
        }

        foreach (var a in entries)
        {
            a.Result = null;
            a.OutputText = a.Note = "";
        }
        DrawAlgoChart();
        OutputBox.Clear();
        _building = true;
        UpdateButtons();
        StatusText.Text = AlgoSummaryText.Text = $"コンパイル中…（{entries.Count} 個）";

        // 比較などを数えるので「式の値」の計装は必ず入れる。変数ウォッチ・呼び出しの木・探知機は使わない（速さとメモリの測定を乱さないように）
        var codes = entries.Select(a => a.Code).ToList();
        List<(BuildResult Build, AlgorithmMetrics? Metrics)> builds;
        try
        {
            builds = await Task.Run(() => codes.Select(code =>
            {
                var tree = CodeRunner.Parse(code);
                var build = CodeRunner.Build(tree, watch: false, expressions: true);
                return (build, build.Bytes is null ? null : AlgorithmMetrics.Analyze(tree.GetRoot(), build.Map));
            }).ToList());
        }
        catch (Exception ex)
        {
            AppendOutput($"💥 コンパイル処理で例外: {ex}\n");
            StatusText.Text = AlgoSummaryText.Text = "コンパイル処理で例外が出ました（出力欄を見てください）";
            return;
        }
        finally
        {
            _building = false;
            if (!_closing) UpdateButtons();
        }
        if (_closing) return;

        var failed = new List<string>();
        for (int i = 0; i < entries.Count; i++)
        {
            foreach (var note in builds[i].Build.Notes) AppendOutput($"ℹ {entries[i].Name}: {note}\n");
            if (builds[i].Build.Bytes is not null) continue;
            AppendOutput($"❌ {entries[i].Name} のコンパイルエラー\n" + string.Join("\n", builds[i].Build.Errors) + "\n");
            entries[i].Note = "❌ コンパイルエラー（出力欄を見てください）";
            failed.Add(entries[i].Name);
        }
        if (failed.Count == entries.Count)
        {
            StatusText.Text = AlgoSummaryText.Text = "どれもコンパイルできませんでした（出力欄を見てください）";
            return;
        }

        StartCalls(builds.First(b => b.Build.Bytes is not null).Build, false);
        ClearHistory();
        ClearHeatmap();
        _algoLastInput = input;
        _algoRunning = true;
        _algoCancel = false;
        _running = true;
        UpdateButtons();
        AppendOutput($"🏁 アルゴリズム比較開始（{entries.Count - failed.Count} 個、入力 {input.Length:N0} 文字）\n");

        var jobs = entries.Zip(builds).Where(j => j.Second.Build.Bytes is not null).ToList();
        var thread = new Thread(() =>
        {
            // 準備運動：そのスレッドで最初の 1 回だけ、.NET の準備（入出力の初期化・使い回しのバッファーなど）で
            // 数 KB のメモリと時間が多めにかかる。そのままだと 1 番目のアルゴリズムだけ損をするので、
            // 同じ入力で先に走らせて捨てる。長くかかるときは途中まで（そのときは数 KB の差は気にならない大きさになっている）
            _algoWhich = "準備運動";
            BatchRunner.Run(jobs[0].Second.Build, input, new LimitedWriter(AlgoOutputLimit), AlgoWarmUpSteps, () => _algoCancel);

            foreach (var (entry, (build, metrics)) in jobs)
            {
                if (_algoCancel) break;
                _algoWhich = entry.Name;
                var counts = new long[build.Map.Count];
                var output = new LimitedWriter(AlgoOutputLimit);
                var outcome = BatchRunner.Run(build, input, output, AlgoStepLimit, () => _algoCancel, () => Tracer.Counts = counts);
                if (outcome.End == BatchEnd.Cancelled) break; // まだ走らせていないものには、結果を付けない
                var stats = outcome.End == BatchEnd.Stopped ? null : metrics?.Count(counts);
                var result = new AlgoResult(outcome, stats, output.ToString(), output.Truncated);
                InvokeOnUi(() => FinishAlgo(entry, result));
                if (outcome.End == BatchEnd.Stopped) break;
            }
            Dispatcher.BeginInvoke(() =>
            {
                _algoRunning = false;
                _running = false;
                UpdateButtons();
                SummarizeAlgos();
            });
        })
        { IsBackground = true, Name = "Algorithms" };
        thread.Start();
    }

    private void FinishAlgo(AlgoEntry entry, AlgoResult result)
    {
        if (!_algos.Contains(entry)) return;
        entry.Result = result;
        var o = result.Outcome;
        entry.Note = o.End switch
        {
            BatchEnd.Stopped => "⏹ 停止しました",
            BatchEnd.StepLimit => $"⏱ {AlgoStepLimit:N0} ステップで打ち切りました（N を小さくしてみてください）",
            BatchEnd.Failed => $"💥 例外 {o.ErrorText}",
            _ when result.Stats?.Estimated == true => "≈ の数は、計装できなかった式をまわりの文の回数で数えた「だいたい」の値です",
            _ => "",
        };
        AppendOutput($"  {entry.Name}: " + (o.End == BatchEnd.Finished
            ? $"{o.Steps:N0} ステップ　比較 {entry.ComparisonsText}　交換 {entry.SwapsText}　{entry.TimeText}"
            : entry.Note) + "\n");
        UpdateAlgoOutputs();
        DrawAlgoChart();
    }

    /// <summary>出力の欄：最後まで走ったもののうち、いちばん上のものを基準にして、同じ出力かを出す。</summary>
    private void UpdateAlgoOutputs()
    {
        var done = _algos.Where(a => a.Result is { Outcome.End: BatchEnd.Finished }).ToList();
        foreach (var a in _algos.Except(done)) a.OutputText = "";
        if (done.Count == 0) return;
        var basis = done[0];
        foreach (var a in done)
        {
            if (a == basis)
                a.OutputText = done.Count == 1 ? "（基準）" : "基準";
            else if (a.Result!.OutputTruncated || basis.Result!.OutputTruncated)
                a.OutputText = "？ 長すぎ";
            else if (TestJudge.FirstDifference(basis.Result.Output, a.Result.Output) is var line and > 0)
                a.OutputText = $"❌ {line} 行目が違う";
            else
                a.OutputText = "✅ 同じ";
        }
    }

    private void SummarizeAlgos()
    {
        var done = _algos.Where(a => a.Result is { Outcome.End: BatchEnd.Finished }).ToList();
        if (_algos.Any(a => a.Result is { Outcome.End: BatchEnd.Stopped }) || _algoCancel)
        {
            StatusText.Text = AlgoSummaryText.Text = "⏹ 止めました";
            AppendOutput("⏹ アルゴリズム比較を止めました\n");
            return;
        }
        if (done.Count == 0)
        {
            StatusText.Text = AlgoSummaryText.Text = "最後まで走ったものがありません（右の欄と出力欄を見てください）";
            return;
        }

        string text;
        if (done.Count == 1)
        {
            text = $"🏁 {done[0].Name}：{done[0].StepsText} ステップ（ほかと比べるには、アルゴリズムを足してください）";
        }
        else
        {
            var fastest = done.MinBy(a => a.Result!.Outcome.Steps)!;
            var slowest = done.MaxBy(a => a.Result!.Outcome.Steps)!;
            double ratio = (double)slowest.Result!.Outcome.Steps / Math.Max(1, fastest.Result!.Outcome.Steps);
            text = $"🏁 ステップ数がいちばん少ないのは {fastest.Name}（{fastest.StepsText}）。いちばん多い {slowest.Name} は その {ratio:N1} 倍";
        }
        int differ = done.Count(a => a.OutputText.StartsWith("❌"));
        if (differ > 0) text += $"\n❌ 出力がいちばん上の「{done[0].Name}」と違うものが {differ} 個あります（同じ問題を解いているか確かめてください）";
        int notDone = _algos.Count - done.Count;
        if (notDone > 0) text += $"\n最後まで走らなかったものが {notDone} 個あります（選ぶと右に理由が出ます）";
        AlgoSummaryText.Text = text;
        StatusText.Text = "🏁 アルゴリズム比較終了";
        AppendOutput("🏁 " + text.Replace("\n", "\n   ") + "\n");
    }

    private void AlgoMetric_Changed(object sender, SelectionChangedEventArgs e) => DrawAlgoChart();

    private void AlgoChart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawAlgoChart();

    /// <summary>
    /// 選んだ指標の横棒グラフ。1 つの指標だけなので色は 1 色（凡例なし、題はコンボボックス）。
    /// 棒の右に値と「いちばん少ないものの何倍か」を文字の色で書く。棒にマウスを乗せると、全部の指標を出す。
    /// </summary>
    private void DrawAlgoChart()
    {
        if (AlgoChart is null || AlgoMetricCombo.SelectedIndex < 0) return;
        AlgoChart.Children.Clear();
        var metric = AlgoChartMetrics[AlgoMetricCombo.SelectedIndex];
        double width = AlgoChart.ActualWidth, height = AlgoChart.ActualHeight;
        if (width < 50 || height < 30) return;

        var rows = _algos.Select(a => (Entry: a, Value: metric.Value(a))).ToList();
        var values = rows.Where(r => r.Value is not null).Select(r => r.Value!.Value).ToList();
        if (values.Count == 0)
        {
            AddAlgoText(_algos.Count == 0 ? "アルゴリズムを足して 🏁 全部実行 すると、ここに棒グラフが出ます" : "🏁 全部実行 すると、ここに棒グラフが出ます",
                12, 12, Palette.SubText, width - 24);
            return;
        }

        const double top = 10, labelWidth = 120, rightRoom = 150;
        // 行の高さには下限を付ける（多すぎるときは、下がはみ出して見えなくなるほうが、文字が重なるよりよい）
        double rowHeight = Math.Clamp((height - top * 2) / rows.Count, 18, 34);
        double barHeight = Math.Max(6, Math.Min(16, rowHeight - 10));
        double plotWidth = Math.Max(20, width - labelWidth - rightRoom - 16);
        double max = values.Max();
        double minPositive = values.Where(v => v > 0).DefaultIfEmpty(0).Min();

        // 0 の基準線（棒はここから右へ伸びる）
        double x0 = labelWidth + 8;
        AlgoChart.Children.Add(new Line
        {
            X1 = x0, X2 = x0, Y1 = top - 4, Y2 = top + rowHeight * rows.Count,
            Stroke = Palette.Axis, StrokeThickness = 1,
        });

        for (int i = 0; i < rows.Count; i++)
        {
            var (entry, value) = rows[i];
            double y = top + rowHeight * i;
            double mid = y + rowHeight / 2;
            AddAlgoText(entry.Name, 4, mid - 9, Palette.Text, labelWidth - 4, right: true);
            if (value is not { } v)
            {
                AddAlgoText(entry.Result is null ? "（まだ）" : "—", x0 + 6, mid - 9, Palette.SubText, rightRoom);
                continue;
            }

            double w = max <= 0 ? 0 : Math.Max(2, v / max * plotWidth);
            var bar = new Border
            {
                Width = w, Height = barHeight,
                Background = Palette.Statement,
                CornerRadius = new CornerRadius(0, 4, 4, 0), // 基準線の側は角を丸めない
                ToolTip = AlgoTooltip(entry),
            };
            Canvas.SetLeft(bar, x0);
            Canvas.SetTop(bar, mid - barHeight / 2);
            AlgoChart.Children.Add(bar);

            string ratio = minPositive > 0 && values.Count > 1 && v > 0 ? $"　×{v / minPositive:N1}" : "";
            string approx = metric.Name is "比較" or "[ ] 読み" or "[ ] 書き" or "交換" && entry.Result?.Stats?.Estimated == true ? "≈" : "";
            AddAlgoText(approx + metric.Format(v) + ratio, x0 + w + 6, mid - 9, Palette.Text, rightRoom + plotWidth - w);
        }
    }

    private static string AlgoTooltip(AlgoEntry e) =>
        $"{e.Name}\nステップ数 {e.StepsText}\n比較 {e.ComparisonsText}\n[ ] 読み {e.ReadsText}\n[ ] 書き {e.WritesText}\n交換 {e.SwapsText}\n" +
        $"メモリ {e.MemoryText}\n時間 {e.TimeText}";

    private void AddAlgoText(string text, double x, double y, Brush brush, double maxWidth, bool right = false)
    {
        var tb = new TextBlock
        {
            Text = text, FontSize = 12, Foreground = brush, TextTrimming = TextTrimming.CharacterEllipsis,
            Width = Math.Max(10, maxWidth), TextAlignment = right ? TextAlignment.Right : TextAlignment.Left,
        };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        AlgoChart.Children.Add(tb);
    }
}
