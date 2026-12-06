using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace HotaruCodeViz;

// 🔩 JIT タブ：JIT が作った x64 のアセンブリ（別のプロセスで動かして DOTNET_JitDisasm で受け取る）
public partial class MainWindow
{
    /// <summary>メソッドの一覧の 1 行分（XAML のバインド用）。</summary>
    public sealed record JitRow(string Title, string Tier, string Badges, AsmMethod Method);

    private CancellationTokenSource? _jitCancel;
    private SyntaxTree? _jitTree;                // 結果がどのコードのものか（コードが変わったら古いと知らせる）
    private string _jitSummary = "";
    private AsmMethod? _jitShown;
    private readonly List<Paragraph> _jitParagraphs = new();
    private readonly Dictionary<Paragraph, int> _jitParagraphIndex = new();
    private Paragraph? _jitMarked, _jitTargetMarked;

    private static Brush AsmMnemonicBrush => Palette.Blue;
    private static Brush AsmJumpBrush => Palette.Purple;
    private static Brush AsmLabelBrush => Palette.Pick(0xE65100, 0xFFA05A, 0xFCA044);
    private static Brush AsmCommentBrush => Palette.Green;
    private static Brush AsmCallBrush => Palette.Purple;
    private static Brush AsmTargetBrush => Palette.VisitedBack;

    private void JitRun_Click(object sender, RoutedEventArgs e)
    {
        if (_jitCancel is not null)
        {
            _jitCancel.Cancel();
            return;
        }
        RunJit();
    }

    private async void RunJit()
    {
        // 入力の途中（まだ Parse していない）かもしれないので、今の文字から作る
        var tree = CodeRunner.Parse(SourceBox.Text);
        var mode = (JitMode)Math.Max(0, JitModeCombo.SelectedIndex);
        var stdin = InputBox.Text;

        using var cancel = new CancellationTokenSource();
        _jitCancel = cancel;
        JitRunButton.Content = "⏹ 中止";
        JitModeCombo.IsEnabled = false;
        JitInfo.Text = "Release でコンパイルして、別のプロセスで動かしています…（10 秒で打ち切り）";

        JitResult result;
        try
        {
            result = await Task.Run(() => JitAsm.RunAsync(tree, stdin, mode, cancel.Token));
        }
        catch (OperationCanceledException)
        {
            JitInfo.Text = "中止しました。";
            return;
        }
        catch (Exception ex)
        {
            JitInfo.Text = $"⚠ JIT にかけられませんでした（{ex.GetType().Name}: {ex.Message}）";
            return;
        }
        finally
        {
            _jitCancel = null;
            JitRunButton.Content = "🔩 JIT にかける";
            JitModeCombo.IsEnabled = true;
        }

        if (result.Error is not null)
        {
            JitInfo.Text = "⚠ " + result.Error;
            return;
        }

        _jitTree = tree;
        _jitSummary = Summary(result, mode);
        JitInfo.Text = _jitSummary;
        InvalidateJit(); // JIT にかけているあいだにコードを書き換えていたら「コードが変わりました」にする
        var rows = result.Methods.Select(m => new JitRow(m.DisplayName, $"{JitAsm.TierLabel(m.Tier)}（{m.Bytes} バイト）", Badges(m), m)).ToList();
        JitMethodList.ItemsSource = rows;
        if (rows.Count == 0)
        {
            ShowAsm(null);
            return;
        }
        // 境界チェックが残っている、ループのあるメソッドがいちばん面白い（なければ最初の Main）
        JitMethodList.SelectedItem = rows.FirstOrDefault(r => r.Method.Loops > 0 && r.Method.BoundsChecks > 0)
                                     ?? rows.FirstOrDefault(r => r.Method.Loops > 0) ?? rows[0];
    }

    private static string Summary(JitResult r, JitMode mode)
    {
        var parts = new List<string>
        {
            $"{mode switch { JitMode.FullOpts => "最初から最適化", JitMode.Tiered => "段階的", _ => "最適化なし" }}：" +
            $"{r.Methods.Count} 個の機械語（{r.Methods.Sum(m => m.Bytes):N0} バイト）・{r.Elapsed.TotalSeconds:0.0} 秒。",
        };
        if (r.TimedOut) parts.Add($"⏱ {JitAsm.Timeout.TotalSeconds:0} 秒たっても終わらないので打ち切りました（そこまでに作った分を表示）。");
        else if (r.ExitCode is { } code && code != 0) parts.Add($"終了コード {code}。");
        var err = r.StdErr.Trim();
        if (err.Length > 0) parts.Add("⚠ " + err.Split('\n')[0].Trim());
        var output = r.Output.Trim();
        if (output.Length > 0)
        {
            var first = output.Split('\n');
            parts.Add($"出力：{first[0].Trim()}" + (first.Length > 1 ? $" …（{first.Length} 行）" : ""));
        }
        if (r.Methods.Count == 0)
            parts.Add("機械語が 1 つも出ませんでした（メソッドが呼ばれる前に例外で終わったのかもしれません）。");
        return string.Join("  ", parts);
    }

    private static string Badges(AsmMethod m)
    {
        var b = new List<string>();
        if (m.BoundsChecks > 0) b.Add($"🚧 境界チェック {m.BoundsChecks}");
        if (m.Allocations > 0) b.Add($"📦 割り当て {m.Allocations}");
        if (m.Calls > 0) b.Add($"📞 呼び出し {m.Calls}");
        if (m.Loops > 0) b.Add($"↩ ループ {m.Loops}");
        if (m.Simd) b.Add("🚀 SIMD");
        return b.Count == 0 ? "（チェックも割り当ても呼び出しもなし）" : string.Join("  ", b);
    }

    private void JitMethodList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (JitMethodList.SelectedItem is not JitRow row) return;
        ShowAsm(row.Method);
        JitExplain.Text = MethodExplain(row.Method);
        SelectJitMethodInSource(row.Method);
        ScrollToInteresting(row.Method);
    }

    /// <summary>見どころ（最初の 🚧 境界チェック、なければ最初の ↩ ループ）が見えるところまでスクロールする。</summary>
    private void ScrollToInteresting(AsmMethod m)
    {
        int index = Enumerable.Range(0, m.Lines.Count).FirstOrDefault(
            i => m.Lines[i].JumpTarget is { } t && m.RangeFailLabels.Contains(t), -1);
        if (index < 0) index = m.LoopJumps.Count > 0 ? m.LoopJumps.Min() : -1;
        if (index < 0) return;
        // 少し上の行（ループの先頭のあたり）から見えるようにする。描き終わってから
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (_jitShown != m || index >= _jitParagraphs.Count) return;
            _jitParagraphs[^1].BringIntoView();
            _jitParagraphs[Math.Max(0, index - 6)].BringIntoView();
        });
    }

    private static string MethodExplain(AsmMethod m)
    {
        var lines = new List<string> { $"{m.DisplayName}：{JitAsm.TierLabel(m.Tier)}、機械語 {m.Bytes} バイト。" };
        if (m.BoundsChecks > 0)
            lines.Add($"🚧 配列の境界チェックが {m.BoundsChecks} 箇所残っています（ループの条件を i < a.Length にすると、JIT が「範囲内だ」と分かって消せることがあります）。");
        else if (m.Loops > 0)
            lines.Add("✨ ループがありますが、境界チェックは残っていません。");
        if (m.BoundsChecks > 0 && m.Loops >= 2 && m.Tier is "FullOpts" or "Tier1" or "Tier1-OSR")
            lines.Add("🧬 ループが 2 つあります。JIT がループを複製して、「ループの前に範囲内だと確かめられたときの速い版（チェックなし）」と「そうでないときの遅い版（チェックつき）」に分けたのかもしれません（loop cloning）。");
        if (m.Allocations > 0) lines.Add($"📦 ヒープへの割り当て（new・配列・ボックス化）が {m.Allocations} 箇所。");
        if (m.Inlines is not null) lines.Add("インライン化：" + m.Inlines);
        return string.Join("\n", lines);
    }

    /// <summary>元のコードで、そのメソッドの名前のところを選ぶ（実行中や、結果のあとにコードを書き換えたときは選ばない）。</summary>
    private void SelectJitMethodInSource(AsmMethod m)
    {
        if (_running || _jitTree is null || _tree is null || _parseTimer.IsEnabled || _tree.ToString() != _jitTree.ToString()) return;
        var root = _tree.GetRoot();
        var name = JitAsm.SourceName(m);
        TextSpan? span = null;
        if (name is null)
        {
            span = root.DescendantNodes().OfType<GlobalStatementSyntax>().FirstOrDefault()?.Span;
        }
        else
        {
            var typeName = JitAsm.ShortTypeName(m.TypeName);
            // 書いた型の中のものか（ローカル関数はメソッドの中なので、型は見ない）
            bool InType(SyntaxNode n) => n.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == typeName;
            foreach (var node in root.DescendantNodes())
            {
                SyntaxToken? id = node switch
                {
                    MethodDeclarationSyntax md when md.Identifier.ValueText == name && InType(md) => md.Identifier,
                    LocalFunctionStatementSyntax lf when lf.Identifier.ValueText == name => lf.Identifier,
                    PropertyDeclarationSyntax pd when pd.Identifier.ValueText == name && InType(pd) => pd.Identifier,
                    ConstructorDeclarationSyntax cd when name is ".ctor" or ".cctor" && cd.Identifier.ValueText == typeName
                                                         && cd.Modifiers.Any(SyntaxKind.StaticKeyword) == (name == ".cctor") => cd.Identifier,
                    _ => null,
                };
                if (id is { } token)
                {
                    span = token.Span;
                    break;
                }
            }
        }
        if (span is { } s) SelectInSource(s, Palette.Amber);
    }

    // ---- アセンブリの表示 ----

    private void ShowAsm(AsmMethod? method)
    {
        _jitShown = method;
        _jitParagraphs.Clear();
        _jitParagraphIndex.Clear();
        _jitMarked = _jitTargetMarked = null;
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            PagePadding = new Thickness(6),
        };
        if (method is null)
        {
            JitAsmBox.Document = doc;
            return;
        }
        doc.PageWidth = Math.Max(400, method.Lines.Max(l => l.Text.Length) * 7.5 + 60);
        for (int i = 0; i < method.Lines.Count; i++)
        {
            var para = AsmParagraph(method.Lines[i], i, method);
            _jitParagraphIndex[para] = i;
            _jitParagraphs.Add(para);
            doc.Blocks.Add(para);
        }
        JitAsmBox.Document = doc;
        JitAsmBox.ScrollToHome();
    }

    private Paragraph AsmParagraph(AsmLine line, int index, AsmMethod method)
    {
        var para = new Paragraph { Margin = new Thickness(0) };
        // 左端の印（🚧 境界チェック・📦 割り当て・📞 呼び出し・↩ ループ）
        string mark = line switch
        {
            { JumpTarget: { } t } when method.RangeFailLabels.Contains(t) => "🚧",
            { Helper: { } h } when JitAsm.IsAllocation(h) => "📦",
            { Callee: not null } => "📞",
            _ when method.LoopJumps.Contains(index) => "↩",
            _ => "",
        };
        para.Inlines.Add(new InlineUIContainer(new TextBlock { Text = mark, Width = 22, FontSize = 11 }) { BaselineAlignment = BaselineAlignment.Center });

        switch (line.Kind)
        {
            case AsmKind.Blank:
                para.Inlines.Add(new Run(" "));
                break;
            case AsmKind.Comment:
                para.Inlines.Add(new Run(line.Text) { Foreground = AsmCommentBrush });
                break;
            case AsmKind.Label:
                para.Inlines.Add(new Run(line.Label + ":") { Foreground = AsmLabelBrush, FontWeight = FontWeights.SemiBold });
                if (method.RangeFailLabels.Contains(line.Label!))
                    para.Inlines.Add(new Run("   ← 境界チェックの失敗") { Foreground = Palette.Danger });
                if (line.Comment is { } c) para.Inlines.Add(new Run("   " + c) { Foreground = Palette.Muted });
                break;
            default:
                var mn = line.Mnemonic!;
                bool jump = mn.StartsWith('j');
                para.Inlines.Add(new Run("       " + mn.PadRight(9)) { Foreground = jump ? AsmJumpBrush : AsmMnemonicBrush, FontWeight = jump ? FontWeights.SemiBold : FontWeights.Normal });
                AddOperands(para, line);
                if (line.Comment is { } comment) para.Inlines.Add(new Run(" " + comment) { Foreground = AsmCommentBrush });
                break;
        }
        return para;
    }

    private static void AddOperands(Paragraph para, AsmLine line)
    {
        var ops = line.Operands ?? "";
        string? special = line.Helper ?? line.Callee ?? line.JumpTarget;
        int at = special is null ? -1 : ops.IndexOf(special, StringComparison.Ordinal);
        if (at < 0)
        {
            para.Inlines.Add(new Run(ops));
            return;
        }
        Brush brush = line.Helper switch
        {
            "CORINFO_HELP_RNGCHKFAIL" => Palette.Danger,
            { } h when JitAsm.IsAllocation(h) => Palette.Orange,
            not null => AsmCallBrush,
            _ => line.Callee is not null ? AsmCallBrush : AsmLabelBrush,
        };
        if (at > 0) para.Inlines.Add(new Run(ops[..at]));
        para.Inlines.Add(new Run(special) { Foreground = brush, FontWeight = FontWeights.SemiBold });
        if (at + special!.Length < ops.Length) para.Inlines.Add(new Run(ops[(at + special.Length)..]));
    }

    private void JitAsmBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_jitShown is not { } method) return;
        if (JitAsmBox.CaretPosition.Paragraph is not { } para || !_jitParagraphIndex.TryGetValue(para, out var index)) return;
        if (ReferenceEquals(para, _jitMarked)) return;

        if (_jitMarked is not null) _jitMarked.Background = null;
        if (_jitTargetMarked is not null) _jitTargetMarked.Background = null;
        _jitTargetMarked = null;
        para.Background = Palette.CurrentLine;
        _jitMarked = para;

        var line = method.Lines[index];
        if (line.JumpTarget is { } target && method.LabelLines.TryGetValue(target, out var at) && at != index)
        {
            _jitTargetMarked = _jitParagraphs[at];
            _jitTargetMarked.Background = AsmTargetBrush;
        }
        var text = AsmExplain.Explain(line, method, index);
        JitExplain.Text = text.Length > 0 ? text : MethodExplain(method);
    }

    // ---- ほかの場所から ----

    /// <summary>コードが変わった（Parse のあと）。結果は残すが、古いことを知らせる。</summary>
    private void InvalidateJit()
    {
        // _tree は入力が止まってから作り直すので、今の文字と比べる
        if (_jitTree is null || _jitCancel is not null) return;
        JitInfo.Text = UserReferences.Mask(SourceBox.Text, out _) == _jitTree.ToString()
            ? _jitSummary
            : "⚠ コードが変わりました。下は前のコードの機械語です。もう一度「🔩 JIT にかける」を押してください。";
    }

    /// <summary>色を変えた（ダーク・RPG 風）：色を付けた文字で作ってあるので作り直す。</summary>
    private void RedrawJit()
    {
        if (_jitShown is not { } method) return;
        var keep = _jitMarked is not null && _jitParagraphIndex.TryGetValue(_jitMarked, out var i) ? i : -1;
        ShowAsm(method);
        if (keep < 0 || keep >= _jitParagraphs.Count) return;
        if (_jitMarked is not null) _jitMarked.Background = null;
        if (_jitTargetMarked is not null) _jitTargetMarked.Background = null;
        _jitTargetMarked = null;
        _jitMarked = _jitParagraphs[keep];
        _jitMarked.Background = Palette.CurrentLine;
        var line = method.Lines[keep];
        if (line.JumpTarget is { } target && method.LabelLines.TryGetValue(target, out var at) && at != keep && at < _jitParagraphs.Count)
        {
            _jitTargetMarked = _jitParagraphs[at];
            _jitTargetMarked.Background = AsmTargetBrush;
        }
    }

    private void CancelJit() => _jitCancel?.Cancel();
}
