using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotaruCodeViz;

public sealed record WatchRow(string Name, string Value, string Type, bool Changed);

public partial class MainWindow : Window
{
    private const string Sample = """
        using System;
        using System.Linq;

        class Program
        {
            static void Main()
            {
                // 1行目: 個数 N、2行目: N 個の整数
                int n = int.Parse(Console.ReadLine());
                int[] a = Console.ReadLine().Split(' ').Select(int.Parse).ToArray();

                int sum = 0;
                int max = a[0];
                for (int i = 0; i < n; i++)
                {
                    sum += a[i];
                    if (a[i] > max)
                        max = a[i];
                }
                Console.WriteLine($"合計 {sum} / 最大 {max}");
                Console.WriteLine($"{n}! = {Fact(n)}");
            }

            static int Fact(int k)
            {
                if (k <= 1) return 1;
                return k * Fact(k - 1);
            }
        }
        """;

    private const string SampleInput = "5\n3 1 4 1 5";

    /// <summary>これより大きい構文木は、待機中に「全体」グラフを自動では描かない。</summary>
    private const int LargeTreeNodes = 1500;

    private enum RunMode { Animate, Fast, Step }

    private SyntaxTree? _tree;
    private readonly Dictionary<SyntaxNode, TreeViewItem> _items = new();
    private readonly Dictionary<SyntaxNode, TextBlock> _treeValueLabels = new();
    private readonly Dictionary<SyntaxNode, string> _values = new();
    private Dictionary<int, HitInfo> _map = new();
    private readonly List<TreeViewItem> _trail = new();
    private readonly ObservableCollection<WatchRow> _watch = new();
    private readonly Dictionary<string, Dictionary<string, string>> _prevWatch = new();
    private readonly HashSet<int> _breakpoints = new();
    private readonly SyntaxGraph _graph;
    private readonly DispatcherTimer _parseTimer;
    private readonly DispatcherTimer _uiTimer;
    private UiWriter? _writer;
    private SyntaxNode? _lastNode;
    private int _currentLine = -1;
    private bool _running;
    private bool _building;
    private bool _closing;
    private bool _watchEnabled;
    private bool _syncingFromSource;
    private bool _syncingZoom;

    public MainWindow()
    {
        var settings = LoadSettings();
        InitializeComponent();
        InitRecording();
        InitFlow();
        InitCalls();
        InitSamples();

        _graph = new SyntaxGraph(GraphScroll);
        _graph.NodeClicked += node => { if (!_running) SelectInSource(node.Span, Palette.Amber); };
        _graph.ZoomChanged += () =>
        {
            _syncingZoom = true;
            ZoomSlider.Value = _graph.Zoom * 100;
            ZoomText.Text = $"{(int)(_graph.Zoom * 100)}%";
            _syncingZoom = false;
        };

        _parseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _parseTimer.Tick += (_, _) => { _parseTimer.Stop(); Parse(); };

        // 出力のまとめ書きと、早送り中のステップ数表示
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _uiTimer.Tick += (_, _) =>
        {
            FlushOutput();
            if (!_running) return;
            if (_measuring)
                StatusText.Text = $"📏 測定中… N = {_measuringN:N0}　{Tracer.StepCount:N0} ステップ";
            else if (_testing)
                StatusText.Text = $"🧪 テスト中… ケース {_testingNumber}　{Tracer.StepCount:N0} ステップ";
            else if (_comparing)
                StatusText.Text = $"⚖ 比較中… {_comparingWhich}　{Tracer.StepCount:N0} ステップ";
            else if (_algoRunning)
                StatusText.Text = $"🏁 アルゴリズム比較中… {_algoWhich}　{Tracer.StepCount:N0} ステップ";
            else if (Tracer.FastForward && !Tracer.Paused)
                StatusText.Text = $"⏩ 早送り中… {Tracer.StepCount:N0} ステップ";
            if (!BatchRunning) DrawHeatmap();
            if (!BatchRunning && FlowTabVisible && !Tracer.Paused) RefreshFlow();
            UpdateTimeline();
        };
        _uiTimer.Start();

        AstView.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is TreeViewItem item) EnsureChildren(item);
        }));

        WatchList.ItemsSource = _watch;
        InitComplexity();
        InitTests();
        InitCompare();
        InitAlgorithms();
        Tracer.OnHit = OnHit;
        SourceBox.Text = Sample;
        InputBox.Text = SampleInput.Replace("\n", Environment.NewLine);
        _parseTimer.Stop();
        Parse();
        UpdateSpeedText();
        StatusText.Text = "▶ 実行 で開始、⏭ ステップ で1つずつ、⏩ 早送り でブレークポイントまで飛ばします";
        ApplySettings(settings);
    }

    // ================= 構文解析と表示 =================

    private void Parse()
    {
        _tree = CodeRunner.Parse(SourceBox.Text);
        _items.Clear();
        _treeValueLabels.Clear();
        _values.Clear();
        _trail.Clear();
        _lastNode = null;
        _currentLine = -1;

        AstView.Items.Clear();
        var rootItem = CreateItem(_tree.GetRoot());
        AstView.Items.Add(rootItem);
        ExpandInitially(rootItem, 0);

        _graph.ClearCache();
        ShowIdleGraph();
        DrawGutterLater();
        InvalidateFlow();
        InvalidateLowered();
        InvalidateIl();
        InvalidateJit();
    }

    private void ShowIdleGraph()
    {
        if (_tree is null) return;
        var root = _tree.GetRoot();
        if (FocusRadio.IsChecked == true && root.DescendantNodes().Count() > LargeTreeNodes)
            _graph.ShowMessage("コードが大きいので、全体のグラフは自動では描きません。\n実行すると、実行中の文のグラフが表示されます（「全体」を選ぶと全体を描きます）。");
        else
            _graph.Show(root, false, ValueOf);
    }

    private string? ValueOf(SyntaxNode node) => _values.TryGetValue(node, out var v) ? v : null;

    private void SourceBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        DrawGutterLater();
        if (_running || _building) return;
        ClearSourceHighlight();
        ClearHeatmap();
        ClearHistory(); // 記録は前のコードの構文木に結びついているので捨てる
        _parseTimer.Stop();
        _parseTimer.Start();
    }

    private void GraphMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_graph is null || _tree is null) return;
        if (_lastNode is not null) ShowGraphFor(_lastNode);
        else ShowIdleGraph();
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_graph is null || _syncingZoom) return;
        _graph.Zoom = e.NewValue / 100;
        ZoomText.Text = $"{(int)e.NewValue}%";
    }

    // ================= 実行 =================

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        if (!_running)
        {
            StartRun(RunMode.Animate);
            return;
        }
        _viewingHistory = false;
        _queryCancel?.Cancel();
        Tracer.FastForward = false;
        Tracer.Paused = false;
        UpdateButtons();
        UpdateTimeline();
    }

    private void Fast_Click(object sender, RoutedEventArgs e)
    {
        if (!_running)
        {
            StartRun(RunMode.Fast);
            return;
        }
        _viewingHistory = false;
        _queryCancel?.Cancel();
        Tracer.FastForward = true;
        Tracer.Paused = false;
        UpdateButtons();
        UpdateTimeline();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        Tracer.FastForward = false;
        Tracer.Paused = true;
        UpdateButtons();
    }

    private void Step_Click(object sender, RoutedEventArgs e)
    {
        if (!_running)
        {
            StartRun(RunMode.Step);
        }
        else if (!Tracer.Paused)
        {
            Tracer.FastForward = false;
            Tracer.Paused = true;
        }
        else
        {
            _viewingHistory = false;
            _queryCancel?.Cancel();
            Tracer.Step();
        }
        UpdateButtons();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _measureCancel = true;
        _testCancel = true;
        _compareCancel = true;
        _algoCancel = true;
        Tracer.RequestStop();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        _measureCancel = true;
        _testCancel = true;
        _compareCancel = true;
        _algoCancel = true;
        _uiTimer.Stop();
        _parseTimer.Stop();
        Tracer.OnHit = null;
        Tracer.OnOverflow = null;
        Tracer.OnConditionError = null;
        Tracer.RequestStop();
        AbortRecordings();
        DisposeSound();
        CancelJit();
        Palette.Changed -= OnThemeChanged;
    }

    /// <summary>バックグラウンドスレッドから安全に UI スレッドを呼ぶ（ウィンドウ終了時は無視）。</summary>
    private void InvokeOnUi(Action action)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        try
        {
            Dispatcher.Invoke(action);
        }
        catch (TaskCanceledException)
        {
            // ウィンドウを閉じている最中
        }
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        Tracer.DelayMs = (int)e.NewValue;
        UpdateSpeedText();
    }

    private void UpdateSpeedText()
    {
        if (SpeedText is null) return;
        int ms = (int)SpeedSlider.Value;
        SpeedText.Text = ms < Tracer.ThrottleBelowMs ? $"{ms} ms（間引き）" : $"{ms} ms";
    }

    private async void StartRun(RunMode mode)
    {
        if (_running || _building) return;
        _parseTimer.Stop();
        Parse();
        OutputBox.Clear();
        _watch.Clear();
        _prevWatch.Clear();
        WatchTitle.Text = "変数ウォッチ";
        _compareStopStep = long.MaxValue;

        var tree = _tree!;
        bool watch = WatchCheck.IsChecked == true;
        bool exprs = ExprCheck.IsChecked == true;
        bool overflow = OverflowCheck.IsChecked == true;
        string input = InputBox.Text;

        _building = true;
        UpdateButtons();
        StatusText.Text = "コンパイル中…";
        BuildResult result;
        try
        {
            var conditions = ActiveBreakConditions();
            result = await Task.Run(() => CodeRunner.Build(tree, watch, exprs, conditions, calls: watch, overflow: overflow));
        }
        catch (Exception ex)
        {
            AppendOutput($"💥 コンパイル処理で例外: {ex}\n");
            return;
        }
        finally
        {
            _building = false;
            if (!_closing) UpdateButtons();
        }
        if (_closing) return;

        foreach (var note in result.Notes) AppendOutput("ℹ " + note + "\n");
        if (result.Bytes is not { } bytes)
        {
            AppendOutput("❌ コンパイルエラー\n" + string.Join("\n", result.Errors) + "\n");
            StatusText.Text = "コンパイルエラー";
            return;
        }

        BeginRun(result, bytes, mode, input, watch, overflow);
    }

    private int _runGeneration;

    /// <summary>
    /// コンパイルできたコードの実行を始める。result の構文木は今の _tree であること。
    /// </summary>
    /// <param name="pauseAtStep">このステップに来たら一時停止する（2つの解答の比較で、食い違ったところで止める）</param>
    private void BeginRun(BuildResult result, byte[] bytes, RunMode mode, string input, bool watch, bool overflow,
        long pauseAtStep = long.MaxValue)
    {
        _runGeneration++;
        _map = result.Map;
        _watchEnabled = watch;
        ArrayPanel.Clear(watch ? null : "「変数ウォッチ」がオフなので、配列の絵は出ません。");
        _uiErrorReported = false;
        Tracer.Reset();
        StartCalls(result, watch);
        StartMemory(result, watch);
        StartFlow(result);
        StartOverflow(result, overflow);
        AcceptCompiledConditions(result);
        _hitCounter = new HitCounter();
        Tracer.HitCounts = _hitCounter;
        Tracer.Paused = mode == RunMode.Step;
        Tracer.FastForward = mode == RunMode.Fast;
        Tracer.DelayMs = (int)SpeedSlider.Value;
        Tracer.PauseAtStep = pauseAtStep;
        UpdateTracerBreakpoints();
        StartHistory(RecordCheck.IsChecked == true);
        BuildHeatIndex();
        _heatCounts = new long[_map.Count];
        Tracer.Counts = _heatCounts;
        _running = true;
        UpdateButtons();
        AppendOutput($"▶ 実行開始（計装ポイント {_map.Count} 個）\n");
        if (mode == RunMode.Fast)
            StatusText.Text = _breakpoints.Count == 0 ? "⏩ 早送り中…（ブレークポイントなし：最後まで走ります）" : "⏩ 早送り中…";

        var writer = new UiWriter();
        _writer = writer;
        Console.SetOut(writer);
        Console.SetIn(new StringReader(input));

        var thread = new Thread(() =>
        {
            string message;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                CodeRunner.Execute(bytes, result.ReferenceFiles);
                Tracer.Flow?.Finish(); // 最後のブロックから「終了」までの道筋を数える
                message = "✅ 実行終了";
            }
            catch (ExecutionStoppedException)
            {
                message = "⏹ 停止しました";
            }
            catch (Exception ex)
            {
                message = $"💥 例外: {ex.GetType().Name}: {ex.Message}";
            }
            var elapsed = sw.Elapsed;
            Dispatcher.BeginInvoke(() =>
            {
                FlushOutput();
                AppendOutput("\n" + message + "\n");
                StatusText.Text = $"{message}（{Tracer.StepCount:N0} ステップ / {elapsed.TotalSeconds:N1} 秒）";
                _running = false;
                UpdateButtons();
                DrawHeatmap();
                UpdateTimeline();
                FinishCalls();
                ShowFlowTab();
                FinishOverflow();
            });
        })
        { IsBackground = true, Name = "UserCode", };
        thread.Start();
    }

    private static Brush ReadOnlySourceBrush => Palette.Pick(0xFAFAF5, 0x252522); // 実行中は書き換えられない

    private void UpdateButtons()
    {
        bool busy = _running || _building;
        bool paused = _running && Tracer.Paused;
        bool fast = _running && Tracer.FastForward && !Tracer.Paused;
        bool controllable = !_building && !BatchRunning; // 測定中・テスト中は再生の操作をさせない

        RunButton.Content = _running && !BatchRunning ? "▶ 再開" : "▶ 実行";
        RunButton.IsEnabled = controllable && (!_running || paused || fast);
        FastButton.IsEnabled = controllable && (!_running || !fast);
        PauseButton.IsEnabled = controllable && _running && !paused;
        StepButton.IsEnabled = controllable;
        StopButton.IsEnabled = _running;
        MeasureButton.IsEnabled = !busy;
        TestRunButton.IsEnabled = !busy;
        CompareRunButton.IsEnabled = !busy;
        AlgoRunButton.IsEnabled = !busy;
        UpdateAlgoEditor();
        TestEditPanel.IsEnabled = !_testing && !_building;
        UpdateTestEditor();
        UpdateTimeline();
        SourceBox.IsReadOnly = busy;
        SourceBox.Background = busy ? ReadOnlySourceBrush : Palette.Background;
    }

    // ================= 右側のタブ =================

    /// <summary>タブを開いたとき：開いているタブだけ、作り直しや描き直しをする。</summary>
    private void ViewTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != ViewTabs) return; // 中の ListView などの SelectionChanged も上がってくる
        if (CallTabVisible) RefreshCallTree();
        ShowFlowTab();
        ShowLoweredTab();
        ShowIlTab();
    }

    // ================= ハイライト =================

    // ユーザーコードのスレッドから呼ばれる
    private void OnHit(HitEvent ev)
    {
        try
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    Highlight(ev);
                }
                catch (Exception ex)
                {
                    // 表示側のバグで、ユーザーのプログラムを止めない（例外として報告もしない）
                    if (!_uiErrorReported)
                    {
                        _uiErrorReported = true;
                        AppendOutput($"⚠ 表示の処理でエラーが出ました（実行は続けます）: {ex}\n");
                    }
                }
            });
        }
        catch (TaskCanceledException)
        {
            // ウィンドウを閉じている最中
        }
    }

    private bool _uiErrorReported;

    /// <param name="live">false なら巻き戻しの再生（記録から過去の状態を組み立てている）</param>
    private void Highlight(HitEvent ev, bool live = true)
    {
        if (!_map.TryGetValue(ev.Id, out var info)) return;
        var node = info.Node;
        _lastNode = node;
        if (live)
        {
            _viewingHistory = false;
            UpdateButtons();
            PlaySound(info, ev);
        }

        bool overflowed = IsOverflow(ev.Id);
        var color = overflowed ? Palette.FalseRed : info.Kind switch
        {
            HitKind.Condition => ev.Value == "true" ? Palette.TrueGreen : Palette.FalseRed,
            HitKind.Expression => Palette.ExprPurple,
            _ => Palette.Amber,
        };

        if (info.Kind == HitKind.Statement)
        {
            ClearValuesUnder(node); // この文を新しく実行するので、前回の式の値を消す
            UpdateWatch(info, ev.Vars);
            if (_watchEnabled) ArrayPanel.Update(info.VarNames, info.VarTypes, ev.Vars, info.VarNames.Length == 0 ? [] : ev.Shots);
            UpdateMemory(ev);
        }
        else
        {
            SetValue(node, ev.Value);
        }
        if (info.Kind != HitKind.Expression) UpdateFlow(ev, live);
        IlOnHighlight(info);
        UpdateCalls(ev.Step);

        int line = LineOf(node);
        bool atBreakpoint = live && Tracer.Paused && info.Kind != HitKind.Expression && _breakpoints.Contains(line);
        string prefix = !live ? "🕰 過去　"
            : Tracer.Paused && ev.Step >= _compareStopStep ? CompareStopStatus()
            : atBreakpoint ? BreakpointStatus(ev.Step, line)
            : "";
        string steps = $"ステップ {ev.Step:N0}　行 {line + 1}　" + (live && Tracer.MeasureDepth && ev.Depth > 0 ? $"深さ {ev.Depth}　" : "");
        StatusText.Text = prefix + steps + info.Kind switch
        {
            HitKind.Statement => $"{node.Kind()}　[{info.Scope}]",
            HitKind.Condition => $"条件 {SyntaxHelpers.Snippet(node)} → {ev.Value}",
            _ => $"式 {SyntaxHelpers.Snippet(node)} → {ev.Value}",
        };
        if (overflowed) StatusText.Text = prefix + $"ステップ {ev.Step:N0}　" + OverflowStatus(info, ev.Id);

        // ツリー（表示しているときだけ）
        if (ViewTabs.SelectedItem == TreeTab && EnsureItem(node) is { } item)
        {
            UpdateTrail(item, color);
            ExpandAncestors(item);
            BringIntoViewLater(item);
        }

        // グラフ
        ShowGraphFor(node);
        _graph.Highlight(node, color);

        // ソース
        _currentLine = line;
        SelectInSource(node.Span, color);
        DrawGutter();
    }

    private void ShowGraphFor(SyntaxNode node)
    {
        bool focus = FocusRadio.IsChecked == true;
        var root = focus ? FocusRoot(node) : _tree!.GetRoot();
        if (_graph.Root != root || _graph.Collapse != focus)
            _graph.Show(root, focus, ValueOf);
    }

    // 「実行中の文だけ」モードで表示する部分木の根
    private SyntaxNode FocusRoot(SyntaxNode node) =>
        node.AncestorsAndSelf().FirstOrDefault(a => a is StatementSyntax and not BlockSyntax)
        ?? node.AncestorsAndSelf().FirstOrDefault(a => a is MemberDeclarationSyntax)
        ?? _tree!.GetRoot();

    private void SetValue(SyntaxNode node, string? value)
    {
        if (value is null) _values.Remove(node);
        else _values[node] = value;
        _graph.SetValue(node, value);
        if (_treeValueLabels.TryGetValue(node, out var label)) label.Text = value is null ? "" : "  → " + value;
    }

    private void ClearValuesUnder(SyntaxNode statement)
    {
        if (_values.Count == 0) return;
        foreach (var d in statement.DescendantNodes())
            if (_values.ContainsKey(d)) SetValue(d, null);
    }

    private void UpdateWatch(HitInfo info, string[]? values)
    {
        WatchTitle.Text = (string.IsNullOrEmpty(info.Scope) ? "変数ウォッチ" : $"変数ウォッチ — {info.Scope}")
                          + (_viewingHistory ? "　🕰 過去の値" : "");
        _watch.Clear();
        if (values is null) return;

        _prevWatch.TryGetValue(info.Scope, out var prev);
        var now = new Dictionary<string, string>();
        for (int i = 0; i < values.Length && i < info.VarNames.Length; i++)
        {
            var name = info.VarNames[i];
            bool changed = prev is not null && (!prev.TryGetValue(name, out var old) || old != values[i]);
            _watch.Add(new WatchRow(name, values[i], info.VarTypes[i], changed));
            now[name] = values[i];
        }
        _prevWatch[info.Scope] = now;
    }
}
