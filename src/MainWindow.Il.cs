using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotaruCodeViz;

// 🔬 IL タブ：今の文の IL 命令を 1 つずつ進めて、評価スタックの動きを見る（タブの中だけの予想。プログラムは進めない）
public partial class MainWindow
{
    private IlProgram? _il;
    private bool _ilStale = true;
    private bool _ilBuilding;
    private string? _ilError;

    private SyntaxNode? _ilNode;            // 表示したい文（IL がまだできていなければ、できたら表示する）
    private bool _ilNodeIsStatement;        // 文のステップか（条件のステップでは、変数ウォッチの値が古いので値を予想しない）
    private int _ilVersion;                 // 表示したい内容が変わるたびに増やす（タブを開き直したとき、同じなら位置を保つ）
    private int _ilShownVersion = -1;
    private IlMethod? _ilShownMethod;       // 一覧に出しているメソッド
    private IlRange? _ilRange;
    private List<IlStep> _ilSteps = new();
    private int _ilPos = -1;                // -1 = 文の最初（まだ 1 命令も進めていない）
    private readonly Dictionary<int, ListBoxItem> _ilItems = new();
    private bool _ilSyncingList;

    private static readonly Brush IlRangeBrush = Palette.Freeze(Color.FromRgb(0xFF, 0xF8, 0xE1));
    private static readonly Brush IlDoneBrush = Palette.Freeze(Color.FromRgb(0xFF, 0xEC, 0xB3));
    private static readonly Brush IlCurrentBrush = Palette.Freeze(Color.FromRgb(0xFF, 0xCA, 0x28));
    private static readonly Brush IlHeaderBrush = Palette.Freeze(Color.FromRgb(0x2E, 0x7D, 0x32));
    private static readonly Brush IlPushBrush = Palette.Freeze(Color.FromRgb(0x43, 0xA0, 0x47));
    private static readonly Brush IlBoxBrush = Palette.Freeze(Color.FromRgb(0xE3, 0xF2, 0xFD));
    private static readonly Brush IlBoxBorderBrush = Palette.Freeze(Color.FromRgb(0x64, 0xB5, 0xF6));

    private bool IlTabVisible => ViewTabs.SelectedItem == IlTab;

    // ---- IL を作る（コードが変わったら、タブを開いているときに作り直す） ----

    private void InvalidateIl()
    {
        _ilStale = true;
        if (IlTabVisible) Dispatcher.BeginInvoke(DispatcherPriority.Background, BuildIl);
    }

    private void ShowIlTab()
    {
        if (!IlTabVisible) return;
        if (_ilStale) BuildIl();
        else if (_ilNode is { } node && _ilVersion != _ilShownVersion) ShowIlFor(node);
    }

    private async void BuildIl()
    {
        if (!_ilStale || _ilBuilding || _tree is null) return;
        _ilStale = false;
        _ilBuilding = true;
        var tree = _tree;
        IlInfo.Text = "IL を作っています…";
        IlProgram? program = null;
        string? error = null;
        try
        {
            program = await Task.Run(() => IlProgram.Build(tree, out error));
        }
        catch (Exception ex)
        {
            error = $"IL を作れませんでした（{ex.GetType().Name}: {ex.Message}）";
        }
        finally
        {
            _ilBuilding = false;
            if (_ilStale && IlTabVisible) _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, BuildIl);
        }
        if (_ilStale) return;

        _il = program;
        _ilError = error;
        _ilShownMethod = null;
        if (error is not null)
        {
            ClearIlView("⚠ " + error);
            return;
        }
        if (_ilNode is { } node && node.SyntaxTree == tree) ShowIlFor(node);
        else ClearIlView("実行して止まると（またはソースの文にカーソルを置くと）、その文の IL を表示します。");
    }

    // ---- どの文を表示するか ----

    private bool _ilScheduled;

    /// <summary>
    /// 実行中・巻き戻しで文や条件を表示したとき。巻き戻しでは過去のステップをまとめて再生するので、
    /// 表示は手が空いたときに 1 回だけ（最後の文で）作る。
    /// </summary>
    private void IlOnHighlight(HitInfo info)
    {
        if (info.Kind == HitKind.Expression) return;
        _ilNode = info.Node;
        _ilNodeIsStatement = info.Kind == HitKind.Statement;
        _ilVersion++;
        if (!IlTabVisible || _ilScheduled) return;
        _ilScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _ilScheduled = false;
            if (IlTabVisible && _ilNode is { } node) ShowIlFor(node);
        });
    }

    /// <summary>実行していないときに、ソースのカーソルが動いたとき。</summary>
    private void IlAtCaret()
    {
        if (!IlTabVisible || _running || _tree is null) return;
        var token = _tree.GetRoot().FindToken(Math.Min(SourceBox.CaretIndex, Math.Max(0, SourceBox.Text.Length - 1)));
        var node = token.Parent?.AncestorsAndSelf().FirstOrDefault(n =>
            n is StatementSyntax and not BlockSyntax ||
            n.Parent is IfStatementSyntax { Condition: var c1 } && c1 == n ||
            n.Parent is WhileStatementSyntax { Condition: var c2 } && c2 == n ||
            n.Parent is ForStatementSyntax { Condition: var c3 } && c3 == n ||
            n.Parent is DoStatementSyntax { Condition: var c4 } && c4 == n);
        if (node is null || node == _ilNode) return;
        _ilNode = node;
        _ilNodeIsStatement = false; // 実行していないので値は出さない
        _ilVersion++;
        ShowIlFor(node);
    }

    private void ShowIlFor(SyntaxNode node)
    {
        if (_il is null || _ilStale || _ilBuilding)
        {
            if (IlTabVisible && _ilStale) BuildIl();
            return;
        }
        if (_ilError is not null || node.SyntaxTree != _il.Tree) return;

        var range = _il.Find(node);
        if (range is null)
        {
            ClearIlView($"行 {LineOf(node) + 1} の「{Palette.Snippet(node)}」に対応する IL が見つかりません（コンパイラが消した・別のメソッドに移したなど）。");
            return;
        }

        if (range.Method != _ilShownMethod) FillIlList(range.Method);
        _ilRange = range;
        bool values = (_running || _viewingHistory) && _ilNodeIsStatement;
        _ilSteps = IlSimulator.Run(range.Method, range.Indices, values ? IlValueOf : _ => null);
        _ilPos = -1;
        _ilShownVersion = _ilVersion;
        IlInfo.Text = $"{range.Method.Name}　行 {LineOf(node) + 1}：{Palette.Snippet(node, 60)}　→ IL 命令 {range.Indices.Count} 個" +
                      (values ? "　（値は変数ウォッチから予想しています）"
                          : _running || _viewingHistory ? "　（条件のステップでは値を予想しません：変数ウォッチは、前の文を実行する直前の値なので）"
                          : "　（実行して止まると、値も予想します）");
        RenderIlStep();
    }

    /// <summary>名前 → 今の値（変数ウォッチ）。実行中か巻き戻し中だけ（終わったあとの値は、カーソルの文の時点の値ではないので使わない）。</summary>
    private string? IlValueOf(string name) => _watch.FirstOrDefault(r => r.Name == name)?.Value;

    // ---- 表示 ----

    private void ClearIlView(string message)
    {
        IlInfo.Text = message;
        IlList.Items.Clear();
        _ilItems.Clear();
        _ilShownMethod = null;
        _ilRange = null;
        _ilSteps = new();
        _ilPos = -1;
        RenderIlStep();
    }

    private void FillIlList(IlMethod method)
    {
        _ilShownMethod = method;
        _ilItems.Clear();
        IlList.Items.Clear();
        var lines = SourceBox.Text.Replace("\r", "").Split('\n');
        var points = method.Points.Where(p => !p.Hidden).GroupBy(p => p.Offset).ToDictionary(g => g.Key, g => g.First());

        for (int i = 0; i < method.Instructions.Count; i++)
        {
            var ins = method.Instructions[i];
            // シーケンスポイントの始まりに、ソースの行を見出しとして入れる
            if (points.TryGetValue(ins.Offset, out var p) && p.StartLine < lines.Length)
            {
                var src = lines[p.StartLine];
                int from = Math.Min(p.StartColumn, src.Length);
                int to = p.EndLine == p.StartLine ? Math.Min(p.EndColumn, src.Length) : src.Length;
                IlList.Items.Add(new ListBoxItem
                {
                    Content = new TextBlock { Text = $"// 行 {p.StartLine + 1}: {src[from..Math.Max(from, to)].Trim()}", Foreground = IlHeaderBrush, FontStyle = FontStyles.Italic },
                    IsHitTestVisible = false,
                    Focusable = false,
                    Margin = new Thickness(0, 4, 0, 0),
                });
            }
            var operand = ins.OperandText.Length > 70 ? ins.OperandText[..70] + "…" : ins.OperandText;
            var item = new ListBoxItem
            {
                Content = new TextBlock { Text = $"{ins.Label}:  {ins.Op.Name,-11}{operand}{OperandNote(method, ins)}" },
                Tag = i,
                Padding = new Thickness(6, 0, 4, 0),
            };
            _ilItems[i] = item;
            IlList.Items.Add(item);
        }
    }

    /// <summary>ldloc.1 → 「// sum」のように、番号の変数の名前を添える。</summary>
    private static string OperandNote(IlMethod m, IlInstruction ins)
    {
        if (ins.VarIndex is not { } v) return "";
        var name = ins.Op.Name!;
        if (name.StartsWith("ldloc") || name.StartsWith("stloc")) return "   // " + m.LocalName(v);
        if (name.StartsWith("ldarg") || name.StartsWith("starg")) return "   // " + m.ArgName(v);
        return "";
    }

    private void RenderIlStep()
    {
        int count = _ilSteps.Count;
        IlPrevButton.IsEnabled = IlFirstButton.IsEnabled = _ilPos >= 0;
        IlNextButton.IsEnabled = IlLastButton.IsEnabled = _ilPos < count - 1;
        IlPosText.Text = count == 0 ? "" : $"命令 {_ilPos + 1} / {count}";

        // 一覧の色：今の文の命令は薄い黄色、実行済みは少し濃く、今の命令はいちばん濃く
        var inRange = _ilRange?.Indices.ToHashSet() ?? new HashSet<int>();
        var done = _ilSteps.Take(_ilPos + 1).Select(s => s.Index).ToHashSet();
        int current = _ilPos >= 0 ? _ilSteps[_ilPos].Index : -1;
        foreach (var (index, item) in _ilItems)
        {
            item.Background = index == current ? IlCurrentBrush : done.Contains(index) ? IlDoneBrush : inRange.Contains(index) ? IlRangeBrush : Brushes.Transparent;
            item.FontWeight = index == current ? FontWeights.Bold : FontWeights.Normal;
        }
        int scrollTo = current >= 0 ? current : _ilRange is { Indices.Count: > 0 } r ? r.Indices[0] : -1;
        if (_ilItems.TryGetValue(scrollTo, out var target)) IlList.ScrollIntoView(target);

        // 説明
        if (count == 0)
            IlExplain.Text = _ilRange is null ? "" : "この文には IL 命令がありません。";
        else if (_ilPos < 0)
            IlExplain.Text = $"この文は IL 命令 {count} 個になりました。▶（1 命令進む）で、評価スタックに値が積まれたり降ろされたりする様子を見られます。";
        else
        {
            var ins = _ilShownMethod!.Instructions[_ilSteps[_ilPos].Index];
            IlExplain.Text = $"{ins.Label}  {ins.Op.Name}：{_ilSteps[_ilPos].Explanation}";
        }

        // 評価スタック（上がいちばん上）
        IlStackPanel.Children.Clear();
        var step = _ilPos >= 0 ? _ilSteps[_ilPos] : null;
        var stack = step?.Stack ?? [];
        if (stack.Count == 0)
            IlStackPanel.Children.Add(new TextBlock { Text = "（空）", Foreground = Brushes.Gray, Margin = new Thickness(4) });
        for (int k = stack.Count - 1; k >= 0; k--)
        {
            var v = stack[k];
            bool pushed = step is not null && k >= stack.Count - step.Pushed.Count;
            var box = new Border
            {
                Background = pushed ? Palette.Freeze(Color.FromRgb(0xE8, 0xF5, 0xE9)) : IlBoxBrush,
                BorderBrush = pushed ? IlPushBrush : IlBoxBorderBrush,
                BorderThickness = new Thickness(pushed ? 2 : 1),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(2, 2, 2, 2),
                Padding = new Thickness(8, 4, 8, 4),
                Child = new TextBlock
                {
                    Text = (k == stack.Count - 1 ? "▲ " : "") + v.Display,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 13,
                },
            };
            if (pushed)
            {
                // 積んだ値は上から落ちてくるように
                box.RenderTransform = new TranslateTransform();
                box.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));
                box.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(250)));
            }
            IlStackPanel.Children.Add(box);
        }
        IlPoppedText.Text = step is { Popped.Count: > 0 } ? "降ろした値：" + string.Join("、", step.Popped.Select(p => p.Display)) : "";
        IlStoredText.Text = step?.Stored is { } stored ? "📝 " + stored : "";
    }

    // ---- 操作 ----

    private void IlFirst_Click(object sender, RoutedEventArgs e) { _ilPos = -1; RenderIlStep(); }
    private void IlPrev_Click(object sender, RoutedEventArgs e) { if (_ilPos >= 0) _ilPos--; RenderIlStep(); }
    private void IlNext_Click(object sender, RoutedEventArgs e) { if (_ilPos < _ilSteps.Count - 1) _ilPos++; RenderIlStep(); }
    private void IlLast_Click(object sender, RoutedEventArgs e) { _ilPos = _ilSteps.Count - 1; RenderIlStep(); }

    /// <summary>今の文の命令をクリックしたら、そこまで進める。</summary>
    private void IlList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ilSyncingList || IlList.SelectedItem is not ListBoxItem { Tag: int index }) return;
        int pos = _ilSteps.FindIndex(s => s.Index == index);
        if (pos >= 0)
        {
            _ilPos = pos;
            RenderIlStep();
        }
        _ilSyncingList = true;
        IlList.SelectedItem = null; // 選択の色で、今の命令の色が見えなくならないように
        _ilSyncingList = false;
    }
}
