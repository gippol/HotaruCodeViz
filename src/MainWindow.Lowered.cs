using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;

namespace HotaruCodeViz;

// 🍬 書き換え後タブ：コンパイラが糖衣構文を書き換えたあとのコード（ICSharpCode.Decompiler で C# に戻す）
public partial class MainWindow
{
    /// <summary>一覧の 1 行分（XAML のバインド用）。</summary>
    public sealed record SugarRow(string Title, string Lines, string Explanation, SugarItem Item);

    private bool _loweredStale = true;
    private bool _loweredBuilding;              // 作り直しは 1 本ずつ（入力中に何本も重ねない）
    private SyntaxTree? _loweredTree;           // 一覧の場所（Spans）がどの構文木のものか
    private string[] _loweredLines = [];
    private readonly List<Paragraph> _loweredParagraphs = new();
    private Paragraph? _loweredMarked;

    // 同じ項目を続けてクリックしたら、次の場所へ進む
    private SugarItem? _sugarLast;
    private int _sugarSpanIndex = -1;
    private int _sugarLineIndex = -1;

    private bool LoweredTabVisible => ViewTabs.SelectedItem == LoweredTab;

    /// <summary>コードが変わった（Parse のあと）。表示しているなら作り直す。</summary>
    private void InvalidateLowered()
    {
        _loweredStale = true;
        if (LoweredTabVisible) Dispatcher.BeginInvoke(DispatcherPriority.Background, BuildLowered);
    }

    /// <summary>タブを開いたとき。</summary>
    private void ShowLoweredTab()
    {
        if (LoweredTabVisible && _loweredStale) BuildLowered();
    }

    private void LoweredOptCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LoweredTab is null) return; // 初期化中
        InvalidateLowered();
    }

    private async void BuildLowered()
    {
        if (!_loweredStale || _loweredBuilding || _tree is null) return;
        _loweredStale = false;
        _loweredBuilding = true;
        var tree = _tree;
        bool release = LoweredOptCombo.SelectedIndex == 0;
        LoweredInfo.Text = "書き換えたコードを作っています…";

        LoweredResult result;
        try
        {
            result = await Task.Run(() => LoweredCode.Build(tree, release));
        }
        catch (Exception ex)
        {
            LoweredInfo.Text = $"書き換えたコードを作れませんでした（{ex.GetType().Name}: {ex.Message}）";
            return;
        }
        finally
        {
            _loweredBuilding = false;
            // 作っているあいだにコードや設定が変わったら、この結果は捨てて作り直す
            if (_loweredStale && LoweredTabVisible) _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, BuildLowered);
        }
        if (_loweredStale) return;
        _loweredTree = tree;

        SugarList.ItemsSource = result.Sugars.Select(s => new SugarRow(
            s.Title, "行 " + string.Join(", ", s.Spans.Select(sp => tree.GetLineSpan(sp).StartLinePosition.Line + 1).Distinct().Take(12))
                     + (s.Spans.Count > 12 ? " …" : "") + $"（{s.Spans.Count} 箇所）",
            s.Explanation, s)).ToList();
        _sugarLast = null;

        if (result.Text is null)
        {
            ShowLoweredText(result.Error ?? "");
            LoweredInfo.Text = "⚠ " + (result.Error?.Split('\n')[0] ?? "");
            return;
        }
        ShowLoweredText(result.Text);
        LoweredInfo.Text = $"{(release ? "Release" : "Debug")} でコンパイル → C# に戻しました（{result.Elapsed.TotalMilliseconds:N0} ms）。" +
                           (result.Sugars.Count == 0 ? "書き換えられる構文は見つかりませんでした。" : $"見つけた書き換え：{result.Sugars.Count} 種類。");
    }

    // ---- 書き換えたコードの表示（コンパイラが作った名前はオレンジ、キーワードは青、文字列は茶色） ----

    private static readonly Regex LoweredToken = new(
        """(?<str>@?"(?:\\.|""|[^"\\])*"|'(?:\\.|[^'\\])+')|(?<comment>//.*$|/\*.*?\*/)|(?<gen>(?<![\w>)\]])<[^\s;(){},\[\]=!]*>[^\s;(){},\[\]=!.]*)|(?<word>\b[A-Za-z_]\w*\b)""",
        RegexOptions.Compiled);

    private static readonly HashSet<string> Keywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "virtual", "void", "volatile", "while", "get", "set", "init", "value", "var", "record",
    ];

    private static readonly Brush GeneratedBrush = Palette.Freeze(Color.FromRgb(0xE6, 0x51, 0x00));
    private static readonly Brush KeywordBrush = Palette.Freeze(Color.FromRgb(0x15, 0x65, 0xC0));
    private static readonly Brush StringBrush = Palette.Freeze(Color.FromRgb(0xA3, 0x15, 0x15));
    private static readonly Brush CommentBrush = Palette.Freeze(Color.FromRgb(0x2E, 0x7D, 0x32));
    private static readonly Brush MarkBrush = Palette.Freeze(Color.FromArgb(0x90, 0xFF, 0xD5, 0x4F));

    private void ShowLoweredText(string text)
    {
        _loweredLines = text.Replace("\r", "").Split('\n');
        _loweredParagraphs.Clear();
        _loweredMarked = null;
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            PagePadding = new Thickness(6),
            // 折り返さない（横にスクロールする）
            PageWidth = Math.Max(400, _loweredLines.Max(l => l.Length) * 7.5 + 40),
        };
        foreach (var line in _loweredLines)
        {
            var para = new Paragraph { Margin = new Thickness(0) };
            int pos = 0;
            foreach (Match m in LoweredToken.Matches(line))
            {
                Brush? brush = m.Groups["str"].Success ? StringBrush
                    : m.Groups["comment"].Success ? CommentBrush
                    : m.Groups["gen"].Success ? GeneratedBrush
                    : Keywords.Contains(m.Value) ? KeywordBrush
                    : null;
                if (brush is null) continue;
                if (m.Index > pos) para.Inlines.Add(new Run(line[pos..m.Index]));
                var run = new Run(m.Value) { Foreground = brush };
                if (brush == GeneratedBrush) run.FontWeight = FontWeights.SemiBold;
                para.Inlines.Add(run);
                pos = m.Index + m.Length;
            }
            if (pos < line.Length) para.Inlines.Add(new Run(line[pos..]));
            if (line.Length == 0) para.Inlines.Add(new Run(" "));
            doc.Blocks.Add(para);
            _loweredParagraphs.Add(para);
        }
        LoweredBox.Document = doc;
    }

    // ---- 一覧のクリック：元のコードの場所を選び、書き換えたコードの中の対応しそうな行へ飛ぶ ----

    private void SugarList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 項目の上で離したときだけ（スクロールバーを離したときは飛ばない）
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(SugarList, source) is not ListBoxItem) return;
        // 選択はマウスを押したときに変わるので、離したときには押した項目が選ばれている
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (SugarList.SelectedItem is SugarRow row) JumpToSugar(row.Item);
        });
    }

    /// <summary>キーボード：Enter で、選んでいる項目の場所へ飛ぶ（もう一度押すと次へ）。</summary>
    private void SugarList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || SugarList.SelectedItem is not SugarRow row) return;
        JumpToSugar(row.Item);
        e.Handled = true;
    }

    private void JumpToSugar(SugarItem item)
    {
        if (!ReferenceEquals(item, _sugarLast))
        {
            _sugarLast = item;
            _sugarSpanIndex = -1;
            _sugarLineIndex = -1;
        }

        // 元のコード：次の場所（実行中は選択がハイライトと混ざるので選ばない。
        // 一覧を作ったあとにコードを書き換えていたら、場所がずれているので選ばない）
        bool sourceChanged = _loweredTree != _tree || _parseTimer.IsEnabled || _loweredStale;
        if (!_running && !sourceChanged && item.Spans.Count > 0)
        {
            _sugarSpanIndex = (_sugarSpanIndex + 1) % item.Spans.Count;
            SelectInSource(item.Spans[_sugarSpanIndex], Palette.Amber);
        }

        // 書き換えたコード：ヒントの文字列を含む次の行
        if (item.Hint is not { } hint || _loweredParagraphs.Count == 0) return;
        int n = _loweredLines.Length;
        for (int k = 1; k <= n; k++)
        {
            int i = (_sugarLineIndex + k + n) % n;
            if (!_loweredLines[i].Contains(hint, StringComparison.Ordinal)) continue;
            _sugarLineIndex = i;
            MarkLoweredLine(i);
            LoweredInfo.Text = $"🍬 {item.Title}：書き換えたコードの {i + 1} 行目（「{hint}」のところ）。もう一度クリックすると次へ進みます。";
            return;
        }
        LoweredInfo.Text = $"🍬 {item.Title}：書き換えたコードの中に「{hint}」が見つかりません" +
                           (LoweredOptCombo.SelectedIndex == 0 ? "（Release の最適化で消えたのかもしれません。Debug にすると見えることがあります）" : "");
    }

    private void MarkLoweredLine(int index)
    {
        if (_loweredMarked is not null) _loweredMarked.Background = null;
        var para = _loweredParagraphs[index];
        para.Background = MarkBrush;
        _loweredMarked = para;
        // 少し上の行から見えるようにする
        _loweredParagraphs[Math.Max(0, index - 3)].BringIntoView();
        para.BringIntoView();
    }
}
