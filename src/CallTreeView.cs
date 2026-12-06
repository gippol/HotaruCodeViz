using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HotaruCodeViz;

/// <summary>
/// 呼び出しの木。上が呼んだ側、下が呼ばれた側。
///   今実行中の呼び出し … 濃い黄色（その上の「今いる道筋」は薄い黄色）
///   戻った呼び出し     … 白（→ 戻り値）、例外で抜けたものは赤
///   ×N                 … 同じ引数での呼び出しが N 回目（メモ化していない再帰で増える）
/// 呼び出しが多いときは、今いる道筋とその兄弟だけを描いて、ほかは「… 他 N 回」「+N」にまとめる。
/// 箱をクリックすると CallClicked、右クリックすると CallRightClicked（どちらも CallLog.Nodes の位置）。
/// </summary>
public sealed class CallTreeView : FrameworkElement
{
    /// <summary>この数までは木を全部描く。</summary>
    public const int FullLimit = 300;
    private const int KeepFirst = 2, KeepLast = 9;
    /// <summary>呼び出しが多いとき、今いる道筋のほかに描く箱の数のめやす（上の段から）。</summary>
    private const int ExtraBudget = 120, ExtraLevels = 4;
    /// <summary>深い再帰のとき、今いる道筋の中間を省略するしきい値。</summary>
    private const int MaxPathDepth = 80, KeepTopPath = 10, KeepBottomPath = 60;

    private const double MinBoxW = 66, MaxBoxW = 150, BoxH = 40, HGap = 8, VGap = 28, Pad = 16;

    private sealed class DNode
    {
        public int Index = -1;                 // -1 = 「… 他 N 回」
        public string Label = "";
        public string Result = "";
        public bool Running, OnPath, Current, Threw;
        public int Repeat, Collapsed, Skipped;
        public List<DNode> Children = new();
        public double X, Y, Width, BoxW;       // Width = 部分木の幅、BoxW = 箱の幅
    }

    private List<DNode> _roots = new();
    private Size _size;
    private string? _message;

    /// <summary>今実行中の呼び出しの箱（スクロールして見せる用）。</summary>
    public Rect? CurrentRect { get; private set; }

    private static readonly Typeface Face = new(new FontFamily("Consolas, Meiryo UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldFace = new(new FontFamily("Consolas, Meiryo UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static Brush CurrentFill => Palette.Pick(0xFFD54F, 0x8A6D1A);
    private static Brush PathFill => Palette.Pick(0xFFF3C4, 0x3D3620);
    private static Brush ThrewFill => Palette.Pick(0xFFEBEE, 0x4A2626);
    private static Brush TextBrush => Palette.Pick(0x263238, 0xD4D4D4);
    private static Brush SubBrush => Palette.Muted;
    private static Brush ResultBrush => Palette.Green;
    private static Brush RepeatBrush => Palette.Purple;
    private static Pen CurrentPen => Palette.Pen(Palette.CurrentStroke, 2.5);
    private static Pen PathPen => Palette.Pen(Palette.Pick(0xF9A825, 0xC9A227), 1.5);
    private static Pen DonePen => Palette.Pen(Palette.Border, 1);
    private static Pen ThrewPen => Palette.Pen(Palette.Danger, 1.5);
    private static Pen EdgePen => Palette.Pen(Palette.GridLine, 1);
    private static Pen PathEdgePen => Palette.Pen(Palette.Pick(0xF9A825, 0xC9A227), 2.5);
    private static Pen EllipsisPen => Palette.Pen(Palette.Axis, 1, dashed: true);

    public void ShowMessage(string? message)
    {
        _roots = new();
        _message = message;
        CurrentRect = null;
        _size = new Size(0, 0);
        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>
    /// ステップ step を表示しているときの木を作り直す。
    /// names は Tracer.Enter の ID → メソッド名。戻り値は（今の呼び出し, 呼ばれた回数, 今の深さ）。
    /// </summary>
    public (int Current, int Visible, int Depth) Update(CallLog log, long step, IReadOnlyDictionary<int, string> names)
    {
        _message = null;
        int current, visible, depth = 0;
        lock (log.Lock)
        {
            var nodes = log.Nodes;
            current = log.CurrentAt(step, out visible);

            var pathList = new List<int>();
            var path = new HashSet<int>();
            for (int c = current; c >= 0; c = nodes[c].Parent)
            {
                path.Add(c);
                pathList.Add(c);
                depth++;
            }
            pathList.Reverse();
            int skipFrom = -1, skipTo = -1, skipCount = 0;
            if (pathList.Count > MaxPathDepth)
            {
                skipFrom = pathList[KeepTopPath - 1];
                skipTo = pathList[^KeepBottomPath];
                skipCount = pathList.Count - KeepTopPath - KeepBottomPath;
            }
            bool full = visible <= FullLimit && skipCount == 0;
            int budget = ExtraBudget;

            DNode CreateNode(int index)
            {
                var n = nodes[index];
                bool finished = n.FinishedAt(step);
                var d = new DNode
                {
                    Index = index,
                    Label = Shorten($"{(names.TryGetValue(n.MethodId, out var name) ? name : "?")}({string.Join(", ", n.Args ?? [])})", 19),
                    Running = !finished,
                    OnPath = path.Contains(index),
                    Current = index == current,
                    Threw = finished && n.State == CallState.Threw,
                    Repeat = n.Repeat,
                };
                d.Result = !finished ? "実行中…" : d.Threw ? "💥 例外" : n.Result is null ? "✓" : "→ " + Shorten(n.Result, 15);
                return d;
            }

            List<DNode> SelectDirect(List<int> kids, int level, Stack<(DNode Node, int Level)> work)
            {
                var result = new List<DNode>();
                void AddKids(IEnumerable<int> indices)
                {
                    int start = result.Count;
                    foreach (var k in indices) result.Add(CreateNode(k));
                    for (int i = result.Count - 1; i >= start; i--) work.Push((result[i], level));
                }

                if (full || kids.Count <= KeepFirst + KeepLast + 1)
                {
                    AddKids(kids);
                    return result;
                }
                AddKids(kids.Take(KeepFirst));
                int skipped = kids.Count - KeepFirst - KeepLast;
                result.Add(new DNode { Skipped = skipped, Label = $"… 他 {skipped:N0} 回" });
                AddKids(kids.Skip(kids.Count - KeepLast));
                return result;
            }

            var roots = new List<int>();
            for (int i = 0; i < visible; i++)
                if (nodes[i].Parent < 0) roots.Add(i);

            var work = new Stack<(DNode Node, int Level)>();
            _roots = SelectDirect(roots, 0, work);
            while (work.Count > 0)
            {
                var (d, level) = work.Pop();
                if (d.Index < 0) continue;
                if (skipCount > 0 && d.Index == skipFrom)
                {
                    var ellipsis = new DNode { Skipped = skipCount, Label = $"… {skipCount:N0} 段省略", OnPath = true };
                    var resumed = CreateNode(skipTo);
                    ellipsis.Children.Add(resumed);
                    d.Children.Add(ellipsis);
                    work.Push((resumed, level + 2));
                    continue;
                }
                var kids = VisibleChildren(nodes[d.Index].Children, visible);
                // 多いときは、今いる道筋と、上のほうの段（箱の数の上限まで）だけ広げる
                bool expand = full || d.OnPath || (level < ExtraLevels && budget > 0 && kids.Count > 0);
                if (expand)
                {
                    if (!full && !d.OnPath) budget -= Math.Min(kids.Count, KeepFirst + KeepLast + 1);
                    d.Children = SelectDirect(kids, level + 1, work);
                }
                else d.Collapsed = kids.Count;
            }
        }

        Layout();
        InvalidateMeasure();
        InvalidateVisual();
        return (current, visible, depth);
    }

    private static List<int> VisibleChildren(List<int>? children, int visible)
    {
        var list = new List<int>();
        if (children is null) return list;
        foreach (var c in children)
        {
            if (c >= visible) break; // 子は呼ばれた順に並んでいる
            list.Add(c);
        }
        return list;
    }

    private static int Columns(string s) => s.Sum(c => c < 0x2E80 ? 1 : 2);

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ======================= レイアウト =======================

    private void Layout()
    {
        CurrentRect = null;
        double x = Pad, maxDepth = 0;
        foreach (var r in _roots)
        {
            Measure(r);
            Place(r, x, 0, ref maxDepth);
            x += r.Width;
        }
        _size = new Size(x + Pad, Pad * 2 + (maxDepth + 1) * (BoxH + VGap));
    }

    private static void Measure(DNode root)
    {
        var order = new List<DNode>();
        var stack = new Stack<DNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            order.Add(n);
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
        for (int i = order.Count - 1; i >= 0; i--)
        {
            var n = order[i];
            double sum = 0;
            foreach (var c in n.Children) sum += c.Width;
            // 箱の幅は文字の長さに合わせる（Consolas 12px ≒ 1文字 7px、日本語は 2文字分）
            int chars = Math.Max(Columns(n.Label), Columns(n.Result));
            n.BoxW = Math.Clamp(chars * 7 + 16, MinBoxW, MaxBoxW);
            n.Width = Math.Max(n.BoxW + HGap, sum);
        }
    }

    private void Place(DNode root, double rootLeft, int rootDepth, ref double maxDepth)
    {
        var stack = new Stack<(DNode Node, double Left, int Depth)>();
        stack.Push((root, rootLeft, rootDepth));
        while (stack.Count > 0)
        {
            var (n, left, depth) = stack.Pop();
            n.X = left + n.Width / 2;
            n.Y = Pad + depth * (BoxH + VGap);
            maxDepth = Math.Max(maxDepth, depth);
            if (n.Current) CurrentRect = new Rect(n.X - n.BoxW / 2 - 40, n.Y - 20, n.BoxW + 80, BoxH + 60);

            if (n.Children.Count == 0) continue;
            double childSum = 0;
            foreach (var c in n.Children) childSum += c.Width;
            double x = left + (n.Width - childSum) / 2;
            var xs = new double[n.Children.Count];
            for (int i = 0; i < n.Children.Count; i++) { xs[i] = x; x += n.Children[i].Width; }
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push((n.Children[i], xs[i], depth + 1));
        }
    }

    protected override Size MeasureOverride(Size available) => _size;

    // ======================= 描画 =======================

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Palette.Background, null, new Rect(0, 0, Math.Max(ActualWidth, _size.Width), Math.Max(ActualHeight, _size.Height)));
        if (_roots.Count == 0)
        {
            Text(dc, _message ?? "メソッドの呼び出しがあると、ここに呼び出しの木を描きます（「変数ウォッチ」をオンにして実行）。",
                Pad, Pad, 13, SubBrush);
            return;
        }
        foreach (var r in _roots) DrawEdges(dc, r);
        foreach (var r in _roots) DrawNodes(dc, r);
    }

    private static void DrawEdges(DrawingContext dc, DNode root)
    {
        var stack = new Stack<DNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
            foreach (var c in n.Children)
            {
                var pen = n.OnPath && c.OnPath ? PathEdgePen : EdgePen;
                dc.DrawLine(pen, new Point(n.X, n.Y + BoxH), new Point(c.X, c.Y));
            }
        }
    }

    private void DrawNodes(DrawingContext dc, DNode root)
    {
        var stack = new Stack<DNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);

            var rect = new Rect(n.X - n.BoxW / 2, n.Y, n.BoxW, BoxH);
            if (n.Index < 0)
            {
                dc.DrawRoundedRectangle(Palette.Surface, EllipsisPen, rect, 6, 6);
                Text(dc, n.Label, rect.X, rect.Y + 12, 12, SubBrush, center: rect.Width);
                continue;
            }

            var (fill, pen) = n.Current ? (CurrentFill, CurrentPen)
                : n.OnPath ? (PathFill, PathPen)
                : n.Threw ? (ThrewFill, ThrewPen)
                : (Palette.Surface, DonePen);
            dc.DrawRoundedRectangle(fill, pen, rect, 6, 6);
            Text(dc, n.Label, rect.X, rect.Y + 4, 12, TextBrush, bold: n.OnPath, center: rect.Width);
            Text(dc, n.Result, rect.X, rect.Y + 21, 11, n.Running ? SubBrush : n.Threw ? ThrewPen.Brush : ResultBrush, center: rect.Width);

            if (n.Repeat > 1)
            {
                var badge = new Rect(rect.Right - 14, rect.Y - 9, 30, 16);
                dc.DrawRoundedRectangle(RepeatBrush, null, badge, 8, 8);
                Text(dc, $"×{n.Repeat}", badge.X, badge.Y + 1, 10, Palette.OnColor, bold: true, center: badge.Width);
            }
            if (n.Collapsed > 0)
                Text(dc, $"+{n.Collapsed:N0}", rect.X, rect.Bottom + 2, 10, SubBrush, center: rect.Width);
        }
    }

    // ======================= クリック =======================

    /// <summary>呼び出しの箱を左クリックした（CallLog.Nodes の位置）。</summary>
    public event Action<int>? CallClicked;

    /// <summary>呼び出しの箱を右クリックした（CallLog.Nodes の位置）。</summary>
    public event Action<int>? CallRightClicked;

    /// <summary>点 p にある呼び出しの箱（CallLog.Nodes の位置）。なければ -1（「… 他 N 回」も -1）。</summary>
    public int CallAt(Point p)
    {
        var stack = new Stack<DNode>();
        for (int i = _roots.Count - 1; i >= 0; i--) stack.Push(_roots[i]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n.Index >= 0 && new Rect(n.X - n.BoxW / 2, n.Y, n.BoxW, BoxH).Contains(p)) return n.Index;
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = CallAt(e.GetPosition(this)) >= 0 ? Cursors.Hand : null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        int index = CallAt(e.GetPosition(this));
        if (index < 0) return;
        e.Handled = true;
        CallClicked?.Invoke(index);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        int index = CallAt(e.GetPosition(this));
        if (index < 0) return;
        e.Handled = true;
        CallRightClicked?.Invoke(index);
    }

    private void Text(DrawingContext dc, string text, double x, double y, double size, Brush brush, bool bold = false, double center = 0)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            bold ? BoldFace : Face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (center > 0) x += (center - ft.Width) / 2;
        dc.DrawText(ft, new Point(x, y));
    }
}
