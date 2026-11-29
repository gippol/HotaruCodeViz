using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace HotaruCodeViz;

// ツリータブ：構文木の TreeView（子ノードは開いたときに作る）と、ソースのカーソルとの同期
public partial class MainWindow
{
    private const int TrailLength = 5;
    private static readonly object Placeholder = new();

    // ---- ツリー（子ノードは開いたときに作る） ----

    private TreeViewItem CreateItem(SyntaxNodeOrToken nodeOrToken)
    {
        var item = new TreeViewItem();
        if (nodeOrToken.AsNode() is { } node)
        {
            item.Tag = node;
            _items[node] = item;
            if (node.ChildNodesAndTokens().Count > 0)
                item.Items.Add(new TreeViewItem { Header = "…", Tag = Placeholder });
        }
        else
        {
            item.Tag = nodeOrToken.AsToken();
        }
        SetTreeHeader(item);
        return item;
    }

    /// <summary>項目の見出し（種類・コード・値）を今のテーマの色で作る。</summary>
    private void SetTreeHeader(TreeViewItem item)
    {
        if (item.Tag is SyntaxNode node)
        {
            var panel = MakeHeader(node.Kind().ToString(), SyntaxHelpers.Snippet(node), Palette.KindBrush(node), bold: true);
            var valueLabel = new TextBlock { Foreground = Palette.Value, FontWeight = FontWeights.Bold };
            if (_values.TryGetValue(node, out var v)) valueLabel.Text = "  → " + v;
            panel.Children.Add(valueLabel);
            _treeValueLabels[node] = valueLabel;
            item.Header = panel;
        }
        else if (item.Tag is SyntaxToken token)
        {
            item.Header = MakeHeader(token.Kind().ToString(), $"'{token.Text}'", Palette.Token, bold: false);
        }
    }

    /// <summary>テーマを変えたとき：作ってある項目の見出しをすべて作り直す。</summary>
    private void RecolorTree(ItemCollection items)
    {
        foreach (var item in items.OfType<TreeViewItem>())
        {
            if (ReferenceEquals(item.Tag, Placeholder)) continue;
            SetTreeHeader(item);
            RecolorTree(item.Items);
        }
    }

    private void EnsureChildren(TreeViewItem item)
    {
        if (item.Items.Count != 1 || item.Items[0] is not TreeViewItem { Tag: var tag } || !ReferenceEquals(tag, Placeholder)) return;
        item.Items.Clear();
        foreach (var child in ((SyntaxNode)item.Tag).ChildNodesAndTokens())
            item.Items.Add(CreateItem(child));
    }

    private void ExpandInitially(TreeViewItem item, int depth)
    {
        if (depth >= 4 || item.Tag is not SyntaxNode) return;
        EnsureChildren(item);
        item.IsExpanded = true;
        foreach (var child in item.Items.OfType<TreeViewItem>())
            ExpandInitially(child, depth + 1);
    }

    /// <summary>そのノードのツリー項目を（必要なら親から順に作って）返す。</summary>
    private TreeViewItem? EnsureItem(SyntaxNode node)
    {
        if (_items.TryGetValue(node, out var found)) return found;
        foreach (var ancestor in node.Ancestors().Reverse())
            if (_items.TryGetValue(ancestor, out var item)) EnsureChildren(item);
        return _items.GetValueOrDefault(node);
    }

    private static StackPanel MakeHeader(string kind, string? text, Brush kindBrush, bool bold)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(1, 0, 4, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = kind,
            Foreground = kindBrush,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        });
        if (!string.IsNullOrEmpty(text))
            panel.Children.Add(new TextBlock { Text = "  " + text, Foreground = Palette.SnippetText });
        return panel;
    }

    // ツリーをクリック → ソースの該当箇所を選択
    private void AstView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_running || _syncingFromSource || e.NewValue is not TreeViewItem item) return;
        TextSpan? span = item.Tag switch
        {
            SyntaxNode n => n.Span,
            SyntaxToken t => t.Span,
            _ => null,
        };
        if (span is { } s) SelectInSource(s, Palette.Amber);
    }

    /// <summary>ソースのカーソルのところのトークン（末尾にいるときは最後のトークン）。</summary>
    private SyntaxToken TokenAtCaret(SyntaxTree tree) =>
        tree.GetRoot().FindToken(Math.Min(SourceBox.CaretIndex, Math.Max(0, SourceBox.Text.Length - 1)));

    // ソースのカーソル位置 → ツリーの該当トークンを選択
    private void SourceBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_running || _tree is null || _parseTimer.IsEnabled || !SourceBox.IsKeyboardFocused) return;
        IlAtCaret();
        var token = TokenAtCaret(_tree);
        if (token.Parent is not { } parent || EnsureItem(parent) is not { } parentItem) return;
        EnsureChildren(parentItem);

        var target = parentItem.Items.OfType<TreeViewItem>()
            .FirstOrDefault(i => i.Tag is SyntaxToken t && t == token) ?? parentItem;

        _syncingFromSource = true;
        try
        {
            ExpandAncestors(target);
            target.IsSelected = true;
            BringIntoViewLater(target);
        }
        finally
        {
            _syncingFromSource = false;
        }
    }

    // 最新のノードを強く、少し前に実行したノードを薄く光らせる
    private void UpdateTrail(TreeViewItem current, Color color)
    {
        _trail.Remove(current);
        _trail.Insert(0, current);
        while (_trail.Count > TrailLength)
        {
            _trail[^1].ClearValue(BackgroundProperty);
            _trail.RemoveAt(_trail.Count - 1);
        }
        for (int i = 0; i < _trail.Count; i++)
            _trail[i].Background = Palette.TrailBrush(i, color);
    }

    private static void ExpandAncestors(TreeViewItem item)
    {
        for (var p = item.Parent as TreeViewItem; p is not null; p = p.Parent as TreeViewItem)
            p.IsExpanded = true;
    }

    private void BringIntoViewLater(TreeViewItem item) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => item.BringIntoView());
}
