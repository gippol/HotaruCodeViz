using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace HotaruCodeViz;

// ソースの欄：行番号とブレークポイントの余白、実行中の場所のハイライト（TextBox の上に重ねて描く）
public partial class MainWindow
{
    // ================= ブレークポイント =================

    private void Gutter_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        double y = e.GetPosition(Gutter).Y;
        foreach (var (line, rect) in VisibleLines())
        {
            if (y >= rect.Top && y < rect.Bottom)
            {
                ToggleBreakpoint(line);
                break;
            }
        }
    }

    private void SourceBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F9) return;
        int line = SourceBox.GetLineIndexFromCharacterIndex(SourceBox.CaretIndex);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) EditBreakpointCondition(line);
        else ToggleBreakpoint(line);
        e.Handled = true;
    }

    private void ToggleBreakpoint(int line)
    {
        if (line < 0) return;
        if (!_breakpoints.Remove(line)) _breakpoints.Add(line);
        else ClearBreakpointSettings(line); // ブレークポイントを外したら条件・ヒットカウントも消す
        UpdateTracerBreakpoints();
        DrawGutter();
    }

    /// <summary>ブレークポイントの行を、計装ポイント ID ごとのフラグに変換して Tracer に渡す。</summary>
    private void UpdateTracerBreakpoints()
    {
        if (BatchRunning) return; // まとめ実行中は Tracer にブレークポイントを入れない（一時停止しても再開できない）
        if (_map.Count == 0 || _breakpoints.Count == 0)
        {
            Tracer.Breakpoints = null;
            Tracer.ConditionalBreakpoints = null;
            return;
        }
        var flags = new bool[_map.Count];
        var conditional = new bool[_map.Count];
        var lineOfId = new int[_map.Count]; // ヒットカウント用：ID → ブレークポイントの行（-1 = ブレークポイントでない）
        Array.Fill(lineOfId, -1);
        foreach (var (id, info) in _map)
        {
            if (info.Kind == HitKind.Expression) continue;
            int line = LineOf(info.Node);
            if (!_breakpoints.Contains(line)) continue;
            lineOfId[id] = line;

            if (_breakpointConditions.TryGetValue(line, out var condition))
            {
                // 条件はコンパイル済みのものしか使えない。実行中に変えた条件は、次の実行まで止まらない
                if (IsConditionCompiled(line, condition) && _compiledConditionIds.ContainsKey(id))
                {
                    flags[id] = true;
                    conditional[id] = true;
                }
            }
            else
            {
                flags[id] = true;
            }
        }
        _hitCounter?.Update(lineOfId, ActiveHitCountRules());
        // ConditionalBreakpoints を先に入れる（Breakpoints だけ新しい瞬間に条件なしで止まらないように）
        Tracer.ConditionalBreakpoints = conditional;
        Tracer.Breakpoints = flags;
    }

    private static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line;

    private IEnumerable<(int Line, Rect Rect)> VisibleLines()
    {
        int first = SourceBox.GetFirstVisibleLineIndex(), last = SourceBox.GetLastVisibleLineIndex();
        last = Math.Min(last, SourceBox.LineCount - 1); // テーマの切り替え直後などは、並べ直すまで行が 0 行になる
        if (first < 0 || last < 0) yield break;
        for (int line = first; line <= last; line++)
        {
            int index = SourceBox.GetCharacterIndexFromLineIndex(line);
            if (index < 0) continue; // レイアウトが追いついていない行
            var rect = SourceBox.GetRectFromCharacterIndex(index);
            if (!rect.IsEmpty) yield return (line, rect);
        }
    }

    private void DrawGutterLater() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, DrawGutter);

    private static Brush BreakpointBrush => Palette.Danger;
    private static Brush CurrentLineBrush => Palette.CurrentLine;
    private static Brush LineNumberBrush => Palette.Muted;

    private void DrawGutter()
    {
        if (Gutter is null) return;
        Gutter.Children.Clear();
        foreach (var (line, rect) in VisibleLines())
        {
            if (line == _currentLine)
            {
                var bar = new Rectangle { Width = Gutter.ActualWidth, Height = rect.Height, Fill = CurrentLineBrush };
                Canvas.SetTop(bar, rect.Top);
                Gutter.Children.Add(bar);
            }
            if (_breakpoints.Contains(line))
                DrawBreakpointMark(line, rect);
            var number = new TextBlock
            {
                Text = (line + 1).ToString(), Width = 30, TextAlignment = TextAlignment.Right,
                FontFamily = SourceBox.FontFamily, FontSize = 12, Foreground = LineNumberBrush,
            };
            Canvas.SetLeft(number, 18);
            Canvas.SetTop(number, rect.Top + (rect.Height - 16) / 2);
            Gutter.Children.Add(number);
        }
    }

    // ================= ソースのハイライト（TextBox の上に重ねて描く） =================

    private TextSpan? _sourceSpan;
    private Color _sourceColor;

    private void SelectInSource(TextSpan span, Color color)
    {
        if (span.End > SourceBox.Text.Length) return;
        _sourceSpan = span;
        _sourceColor = color;

        // 見えていなければスクロール（ScrollChanged で描き直される）
        int first = SourceBox.GetFirstVisibleLineIndex(), last = SourceBox.GetLastVisibleLineIndex();
        int line = SourceBox.GetLineIndexFromCharacterIndex(span.Start);
        if (first < 0 || line < first || line > last - 1) SourceBox.ScrollToLine(Math.Max(0, line - 3));
        DrawSourceHighlight();
    }

    private void ClearSourceHighlight()
    {
        _sourceSpan = null;
        SourceOverlay.Children.Clear();
    }

    private void SourceBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        DrawHeatmap();
        DrawSourceHighlight();
        DrawGutter();
    }

    private void SourceBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawHeatmap();
        DrawSourceHighlight();
        DrawGutter();
    }

    private void DrawSourceHighlight()
    {
        if (SourceOverlay is null) return;
        SourceOverlay.Children.Clear();
        if (_sourceSpan is not { } span || span.End > SourceBox.Text.Length) return;

        var text = SourceBox.Text;
        var fill = new SolidColorBrush(Color.FromArgb(110, _sourceColor.R, _sourceColor.G, _sourceColor.B));
        var stroke = new SolidColorBrush(_sourceColor);
        int startLine = SourceBox.GetLineIndexFromCharacterIndex(span.Start);
        int endLine = SourceBox.GetLineIndexFromCharacterIndex(Math.Max(span.Start, span.End - 1));
        endLine = Math.Min(endLine, SourceBox.LineCount - 1); // 並べ直す前は行が 0 行（-1 が返る）
        if (startLine < 0 || endLine < 0) return;

        for (int line = startLine; line <= endLine; line++)
        {
            // スクロールした直後はレイアウトが追いついておらず -1 が返ることがある（ScrollChanged で描き直される）
            int lineStart = SourceBox.GetCharacterIndexFromLineIndex(line);
            if (lineStart < 0) continue;
            int lineEnd = Math.Min(text.Length, lineStart + SourceBox.GetLineLength(line));
            while (lineEnd > lineStart && (text[lineEnd - 1] == '\n' || text[lineEnd - 1] == '\r')) lineEnd--;

            int s = Math.Max(span.Start, lineStart), e = Math.Min(span.End, lineEnd);
            while (s < e && char.IsWhiteSpace(text[s])) s++; // 行頭のインデントは塗らない
            if (s >= e) continue;

            var r1 = SourceBox.GetRectFromCharacterIndex(s);
            var r2 = SourceBox.GetRectFromCharacterIndex(e - 1, trailingEdge: true);
            if (r1.IsEmpty || r2.IsEmpty) continue;

            var rect = new Rectangle
            {
                Width = Math.Max(4, r2.X - r1.X + 2),
                Height = r1.Height + 2,
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = 1,
                RadiusX = 3,
                RadiusY = 3,
            };
            Canvas.SetLeft(rect, r1.X - 1);
            Canvas.SetTop(rect, r1.Y - 1);
            SourceOverlay.Children.Add(rect);
        }
    }
}
