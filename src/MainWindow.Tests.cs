using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HotaruCodeViz;

/// <summary>テストケース 1 つ（入力と期待する出力、最後に実行した結果）。</summary>
public sealed class TestCase : INotifyPropertyChanged
{
    private int _number;
    private string _input = "";
    private string _expected = "";
    private string _verdict = "";
    private string _time = "";
    private string _steps = "";
    private string _actual = "";
    private string _detail = "";

    public int Number { get => _number; set { if (Set(ref _number, value)) OnChanged(nameof(Label)); } }
    public string Input { get => _input; set { if (Set(ref _input, value)) ClearResult(); } }
    public string Expected { get => _expected; set { if (Set(ref _expected, value)) ClearResult(); } }
    public string Verdict { get => _verdict; set { if (Set(ref _verdict, value)) OnChanged(nameof(Label)); } }
    public string Time { get => _time; set => Set(ref _time, value); }
    public string Steps { get => _steps; set => Set(ref _steps, value); }
    public string Actual { get => _actual; set => Set(ref _actual, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }

    /// <summary>入力か期待する出力を書き換えたら、前の結果は当てにならないので消す。</summary>
    private void ClearResult()
    {
        Verdict = Time = Steps = Actual = Detail = "";
    }

    /// <summary>一覧の項目の名前（読み上げや UI Automation で使われる）。</summary>
    public string Label => Verdict == "" ? $"テスト {Number}" : $"テスト {Number}: {Verdict}";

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

/// <summary>テストタブ：複数のテストケースをまとめて全速で実行し、期待する出力と比べる。</summary>
public partial class MainWindow
{
    private const long TestStepLimit = 300_000_000;
    private const int TestOutputLimit = 1_000_000;

    private bool _testing;
    private volatile bool _testCancel;
    private int _testingNumber;
    private readonly ObservableCollection<TestCase> _tests = new();

    /// <summary>測定かテストか比較で、全速のまとめ実行をしている（再生の操作はさせない）。</summary>
    private bool BatchRunning => _measuring || _testing || _comparing;

    private void InitTests()
    {
        TestList.ItemsSource = _tests;
        _tests.CollectionChanged += (_, _) => UpdateTestSummary();
        TestList.SelectionChanged += (_, _) => UpdateTestEditor();
        AddTest("", "");
        TestList.SelectedIndex = 0;
        UpdateTestSummary();
    }

    private TestCase AddTest(string input, string expected)
    {
        var test = new TestCase { Number = _tests.Count + 1, Input = input, Expected = expected };
        // 結果が付いた・消えた（入力や期待する出力を書き換えた）ら、上の集計を作り直す
        test.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TestCase.Verdict)) UpdateTestSummary();
        };
        _tests.Add(test);
        return test;
    }

    private void Renumber()
    {
        for (int i = 0; i < _tests.Count; i++) _tests[i].Number = i + 1;
    }

    private void AddTest_Click(object sender, RoutedEventArgs e)
    {
        TestList.SelectedItem = AddTest("", "");
        TestInputBox.Focus();
    }

    /// <summary>今の標準入力欄の中身から、テストケースを作る（期待する出力はあとで書く）。</summary>
    private void AddTestFromInput_Click(object sender, RoutedEventArgs e)
    {
        var test = AddTest(InputBox.Text, "");
        TestList.SelectedItem = test;
        TestExpectedBox.Focus();
    }

    /// <summary>AtCoder の問題ページをコピーしたものから、入力例と出力例の組をケースとして取り込む。</summary>
    private void PasteAtCoder_Click(object sender, RoutedEventArgs e)
    {
        string? html = null, text = null;
        try
        {
            if (Clipboard.ContainsData(DataFormats.Html)) html = ClipboardHtml();
            if (Clipboard.ContainsText()) text = Clipboard.GetText();
        }
        catch (Exception ex) // ほかのアプリがクリップボードを使っている最中など
        {
            TestSummaryText.Text = $"クリップボードを読めませんでした（{ex.Message}）";
            return;
        }

        var samples = AtCoderSamples.Parse(html, text);
        if (samples.Count == 0)
        {
            TestSummaryText.Text = "クリップボードに入力例が見つかりませんでした。AtCoder の問題ページで「入力例 1」から最後の出力例までを選んでコピーしてから押してください（Ctrl+A で全部でも OK）";
            return;
        }

        // 最初からある空のケースだけなら、置き換える
        if (_tests.All(t => t.Input.Trim() == "" && t.Expected.Trim() == "")) _tests.Clear();
        TestCase? first = null;
        foreach (var s in samples)
        {
            var test = AddTest(s.Input, s.Output);
            first ??= test;
        }
        TestList.SelectedItem = first;
        TestList.ScrollIntoView(first);
        StatusText.Text = $"📋 AtCoder の例を {samples.Count} 組取り込みました（例 {string.Join(", ", samples.Select(s => s.Number))}）";
    }

    /// <summary>
    /// クリップボードの HTML（CF_HTML）は UTF-8 のバイト列なので、文字列としてではなくバイトで読んで UTF-8 として読み直す
    /// （文字列で受け取ると、日本語が文字化けすることがある）。
    /// </summary>
    private static string? ClipboardHtml()
    {
        return Clipboard.GetData(DataFormats.Html) switch
        {
            MemoryStream ms => System.Text.Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\0'),
            string s => s,
            _ => null,
        };
    }

    private void RemoveTest_Click(object sender, RoutedEventArgs e)
    {
        if (_testing || TestList.SelectedItem is not TestCase test) return;
        int index = _tests.IndexOf(test);
        _tests.Remove(test);
        Renumber();
        if (_tests.Count > 0) TestList.SelectedIndex = Math.Min(index, _tests.Count - 1);
    }

    /// <summary>
    /// 右側の欄：ケースを選んでいないときは書けないようにする（書いても行き先がない）。
    /// テスト中は、結果と入力が食い違わないように書き換えさせない。
    /// </summary>
    private void UpdateTestEditor()
    {
        TestEditor.IsEnabled = TestList.SelectedItem is TestCase;
        TestInputBox.IsReadOnly = TestExpectedBox.IsReadOnly = _testing;
    }

    private void TestToInput_Click(object sender, RoutedEventArgs e) => CopyTestToInput();

    /// <summary>見出しやスクロールバーのダブルクリックでは、標準入力欄を書き換えない。</summary>
    private void TestList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(TestList, source) is ListViewItem)
            CopyTestToInput();
    }

    /// <summary>選んだケースの入力を標準入力欄へ入れる（そのまま ▶ 実行 や ⏭ ステップ で追える）。</summary>
    private void CopyTestToInput()
    {
        if (_running || TestList.SelectedItem is not TestCase test) return;
        InputBox.Text = test.Input.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        StatusText.Text = $"テスト {test.Number} の入力を標準入力欄に入れました";
    }

    private void UpdateTestSummary()
    {
        var judged = _tests.Where(t => t.Verdict != "").ToList();
        if (judged.Count == 0)
        {
            TestSummaryText.Text = $"{_tests.Count} ケース（まだ実行していません）";
            return;
        }
        int ac = judged.Count(t => t.Verdict.EndsWith("AC"));
        int checkedCount = judged.Count(t => t.Expected.Trim() != "");
        string head = checkedCount > 0 && ac == checkedCount && judged.Count == _tests.Count
            ? "🎉 全部正解！"
            : "";
        var notes = new List<string>();
        if (judged.Count > checkedCount) notes.Add($"期待する出力が空の {judged.Count - checkedCount} ケースは判定なし");
        if (judged.Count < _tests.Count) notes.Add($"まだ実行していない {_tests.Count - judged.Count} ケースあり");
        TestSummaryText.Text = $"{head}{ac} / {checkedCount} ケース正解" +
                               (notes.Count > 0 ? "（" + string.Join("、", notes) + "）" : "");
    }

    private async void RunTests_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _building) return;
        var tests = _tests.ToList();
        if (tests.Count == 0)
        {
            TestSummaryText.Text = "テストケースがありません（＋ 追加 で作れます）";
            return;
        }
        foreach (var t in tests) t.Verdict = t.Time = t.Steps = t.Actual = t.Detail = "";
        UpdateTestSummary();

        _parseTimer.Stop();
        Parse();
        OutputBox.Clear();
        var tree = _tree!;

        _building = true;
        UpdateButtons();
        StatusText.Text = "コンパイル中…";
        BuildResult result;
        try
        {
            // まとめ実行ではウォッチと式の値は使わない（文と条件だけを数える）
            result = await Task.Run(() => CodeRunner.Build(tree, watch: false, expressions: false));
        }
        catch (Exception ex)
        {
            AppendOutput($"💥 コンパイル処理で例外: {ex}\n");
            StatusText.Text = "コンパイル処理で例外";
            TestSummaryText.Text = "コンパイル処理で例外が出ました（出力欄を見てください）";
            return;
        }
        finally
        {
            _building = false;
            UpdateButtons();
        }
        foreach (var note in result.Notes) AppendOutput("ℹ " + note + "\n");
        if (result.Bytes is not { } bytes)
        {
            AppendOutput("❌ コンパイルエラー\n" + string.Join("\n", result.Errors) + "\n");
            StatusText.Text = "コンパイルエラー";
            TestSummaryText.Text = "コンパイルエラーです（出力欄を見てください）";
            return;
        }

        _map = result.Map;
        StartCalls(result, false);
        ClearHistory();
        BuildHeatIndex();
        int pointCount = result.Map.Count;
        var total = new long[pointCount]; // ヒートマップは全ケースの合計
        _testing = true;
        _testCancel = false;
        _running = true;
        UpdateButtons();
        AppendOutput($"🧪 テスト開始（{tests.Count} ケース）\n");

        var cases = tests.Select(t => (Test: t, t.Input, t.Expected)).ToList();
        var thread = new Thread(() =>
        {
            foreach (var (test, input, expected) in cases)
            {
                if (_testCancel) break;
                var counts = new long[pointCount];
                Tracer.Reset();
                // Reset は停止の合図も消すので、ここでもう一度見る（これより後に押された停止は合図が残る）
                if (_testCancel) break;
                Tracer.FastForward = true;
                Tracer.Counts = counts;
                Tracer.MaxSteps = TestStepLimit;
                _testingNumber = test.Number;
                var output = new LimitedWriter(TestOutputLimit);
                Console.SetIn(new StringReader(input));
                Console.SetOut(output);

                string? error = null;
                bool tle = false, stopped = false;
                var sw = Stopwatch.StartNew();
                try
                {
                    CodeRunner.Execute(bytes, result.ReferenceFiles);
                }
                catch (StepLimitExceededException)
                {
                    tle = true;
                }
                catch (ExecutionStoppedException)
                {
                    stopped = true;
                }
                catch (Exception ex)
                {
                    error = $"{ex.GetType().Name}: {ex.Message}";
                }
                var seconds = sw.Elapsed.TotalSeconds;
                long steps = Tracer.StepCount;
                for (int i = 0; i < pointCount; i++) total[i] += counts[i];
                if (tle) steps = Math.Min(steps, TestStepLimit); // 上限を超えた 1 歩目で止まるので
                string actual = output.ToString();
                bool truncated = output.Truncated;
                var heat = (long[])total.Clone(); // 画面が読んでいる間に、次のケースで書き換えないように
                Dispatcher.Invoke(() => FinishTest(test, expected, actual, truncated, steps, seconds, error, tle, stopped, heat));
                if (stopped) break;
            }
            Dispatcher.BeginInvoke(() =>
            {
                _testing = false;
                _running = false;
                UpdateButtons();
                UpdateTestSummary();
                AppendOutput("🧪 テスト終了　" + TestSummaryText.Text + "\n");
                StatusText.Text = "🧪 テスト終了（ヒートマップは全ケースの合計です。灰色の行はどのケースでも通っていません）";
            });
        })
        { IsBackground = true, Name = "Tests" };
        thread.Start();
    }

    private void FinishTest(TestCase test, string expected, string actual, bool truncated, long steps, double seconds,
        string? error, bool tle, bool stopped, long[] heat)
    {
        // テスト中はケースを編集・削除できないが、念のため消えたケースには結果を付けない
        if (!_tests.Contains(test)) return;

        test.Actual = actual;
        test.Steps = steps.ToString("N0");
        test.Time = $"{seconds:N2} 秒";
        if (stopped)
        {
            test.Verdict = "⏹ 停止";
            test.Detail = "停止しました";
        }
        else if (tle)
        {
            test.Verdict = "⏱ TLE";
            test.Detail = $"{TestStepLimit:N0} ステップで打ち切りました（無限ループか、計算量が大きすぎるかも）";
        }
        else if (error is not null)
        {
            test.Verdict = "💥 RE";
            test.Detail = "例外: " + error;
        }
        else if (truncated)
        {
            // 切った残りに余計な出力があるかもしれないので、AC にはしない
            test.Verdict = "❌ WA";
            test.Detail = $"出力が {TestOutputLimit:N0} 文字を超えたので打ち切りました（出しすぎかも）";
        }
        else if (expected.Trim() == "")
        {
            test.Verdict = "▶ 実行済み";
            test.Detail = "期待する出力が空なので判定していません";
        }
        else if (TestJudge.FirstDifference(expected, actual) is var line and > 0)
        {
            test.Verdict = "❌ WA";
            test.Detail = TestJudge.DescribeDifference(expected, actual, line);
        }
        else
        {
            test.Verdict = "✅ AC";
            test.Detail = "期待する出力と一致しました";
        }

        _heatCounts = heat;
        DrawHeatmap();
        AppendOutput($"  テスト {test.Number}: {test.Verdict}　{steps:N0} ステップ / {seconds:N2} 秒" +
                     (test.Verdict.EndsWith("AC") ? "" : "　" + test.Detail) + "\n");
    }
}
