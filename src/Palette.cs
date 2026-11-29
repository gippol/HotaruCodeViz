using System.Windows;
using System.Windows.Media;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotaruCodeViz;

/// <summary>
/// アプリ全体の色と、ツリーとグラフで共通の表示名。
/// 色はここで役割ごとに 1 回だけ決めて、各ビューはその名前で使う（同じ色をあちこちに書かない）。
/// 明るいテーマと暗いテーマの 2 組を持ち、<see cref="SetDark"/> で切り替える。
/// ビューは色をフィールドに覚えず、描くたびにここから読む（切り替えたあと描き直せば新しい色になる）。
/// </summary>
public static class Palette
{
    /// <summary>暗いテーマか</summary>
    public static bool IsDark { get; private set; }

    /// <summary>テーマが変わった（描き直しの合図）</summary>
    public static event Action? Changed;

    // ---- 地 ----
    /// <summary>図や入力欄の地</summary>
    public static Brush Background => Pick(0xFFFFFF, 0x1E1E1E);
    /// <summary>箱の中の地（地より少し浮かせる）</summary>
    public static Brush Surface => Pick(0xFFFFFF, 0x2A2D2E);
    /// <summary>色の付いた印の上に乗せる文字（白抜き）</summary>
    public static Brush OnColor => Pick(0xFFFFFF, 0xFFFFFF);

    // ---- 文字 ----
    /// <summary>本文の文字</summary>
    public static Brush Text => Pick(0x333333, 0xD4D4D4);
    /// <summary>補足の文字（回数・型など）</summary>
    public static Brush SubText => Pick(0x888888, 0x9A9A9A);
    /// <summary>さらに控えめな文字（行番号など）</summary>
    public static Brush Muted => Pick(0x909090, 0x858585);
    /// <summary>文・キーワード・名前</summary>
    public static Brush Blue => Pick(0x1565C0, 0x569CD6);
    /// <summary>式・別名（同じものを指す）・くり返し</summary>
    public static Brush Purple => Pick(0x8E24AA, 0xC586C0);
    /// <summary>宣言・結果・true・コメント・新しく作ったもの</summary>
    public static Brush Green => Pick(0x2E7D32, 0x6CC070);
    /// <summary>値</summary>
    public static Brush Orange => Pick(0xD84315, 0xF0915F);

    // ---- 枠と背景 ----
    /// <summary>箱の枠・グラフの線</summary>
    public static Brush Border => Pick(0xB0BEC5, 0x5F6B72);
    /// <summary>見出しの背景・行の区切り線・たたんだノード</summary>
    public static Brush HeaderBack => Pick(0xECEFF1, 0x353B40);
    /// <summary>方眼・木の枝</summary>
    public static Brush GridLine => Pick(0xCFD8DC, 0x454D52);
    /// <summary>軸・省略の点線</summary>
    public static Brush Axis => Pick(0xB0B0B0, 0x6E6E6E);
    /// <summary>まだ通っていない・もう無いものの背景</summary>
    public static Brush GhostBack => Pick(0xF5F5F5, 0x262626);
    /// <summary>その枠（点線）</summary>
    public static Brush GhostStroke => Pick(0xBDBDBD, 0x5A5A5A);

    // ---- 今の場所・通った場所・変わった場所 ----
    /// <summary>今の場所の枠</summary>
    public static Brush CurrentStroke => Pick(0xF57C00, 0xFFA040);
    /// <summary>今の場所の見出し</summary>
    public static Brush CurrentHeader => Pick(0xFFE082, 0x6E5A1C);
    /// <summary>今の場所の背景（薄い）</summary>
    public static Brush CurrentBack => Pick(0xFFF8E1, 0x3A3424);
    /// <summary>今の行の帯・印を付けた行</summary>
    public static Brush CurrentLine => PickArgb(0x90FFD54F, 0x60FFD54F);
    /// <summary>通った場所の背景</summary>
    public static Brush VisitedBack => Pick(0xE3F2FD, 0x1F3547);
    /// <summary>通った場所の枠</summary>
    public static Brush VisitedStroke => Pick(0x64B5F6, 0x4A8CC4);
    /// <summary>変わった値の背景</summary>
    public static Brush ChangedBack => Pick(0xFFE0B2, 0x5A3B17);
    /// <summary>変わった値の枠・矢印</summary>
    public static Brush ChangedStroke => Pick(0xEF6C00, 0xFF8F3A);
    /// <summary>ブレークポイント・例外</summary>
    public static Brush Danger => Pick(0xE53935, 0xF05545);

    // ---- 構文木のノードの種類 ----
    public static Brush Statement => Blue;
    public static Brush Expression => Purple;
    public static Brush Declaration => Green;
    public static Brush OtherNode => Pick(0x37474F, 0xB0BEC5);
    public static Brush Token => Pick(0x9E9E9E, 0x8A8A8A);
    public static Brush SnippetText => Pick(0x616161, 0xA8A8A8);
    public static Brush Value => Orange;
    public static Brush Edge => Border;
    public static Brush CollapsedBack => HeaderBack;

    // ---- 実行中の場所を光らせる色（どちらのテーマでも同じ。半透明で重ねる） ----
    public static readonly Color Amber = Color.FromRgb(0xFF, 0xB3, 0x00);
    public static readonly Color ExprPurple = Color.FromRgb(0xCE, 0x93, 0xD8);
    public static readonly Color TrueGreen = Color.FromRgb(0x43, 0xC0, 0x4A);
    public static readonly Color FalseRed = Color.FromRgb(0xF4, 0x43, 0x36);

    // ---- XAML から {DynamicResource} で使う色 ----
    private static readonly (string Key, uint Light, uint Dark)[] ResourceColors =
    {
        ("WindowBack", 0xFFFFFFFF, 0xFF202020),
        ("PanelBack", 0xFFF4F6FB, 0xFF262A30),   // 巻き戻しの帯
        ("GutterBack", 0xFFF3F3F3, 0xFF252526),  // 行番号の欄
        ("CanvasBack", 0xFFFAFAFA, 0xFF1E1E1E),  // 構文グラフの地
        ("DiagramBack", 0xFFFFFFFF, 0xFF1E1E1E), // 図・書き換え後のコードの地
        ("SplitterBack", 0xFFDDDDDD, 0xFF3A3A3A),
        ("LabelText", 0xFF555555, 0xFFB8B8B8),   // 欄の見出し・説明
        ("HintText", 0xFF888888, 0xFF8C8C8C),    // 小さな注意書き
        ("BodyText", 0xFF37474F, 0xFFC8D0D4),    // 説明文
        ("AlertText", 0xFFC62828, 0xFFFF6B6B),   // 録画中・ブレークポイントの案内
        ("GeneratedText", 0xFFE65100, 0xFFFFA05A), // コンパイラが作った名前・書き込んだ値
        ("CallStackText", 0xFFB26A00, 0xFFE0A040),
        ("NoteBack", 0xFFFFF8E1, 0xFF3A3424),    // IL の説明の箱
        ("NoteBorder", 0xFFFFCA28, 0xFF8A6D1A),
        ("ChangedRow", 0xFFFFF3C4, 0xFF4A4020),  // 変数ウォッチの変わった行
        ("OutputBack", 0xFF1E1E1E, 0xFF141414),
        ("OutputText", 0xFFE0E0E0, 0xFFE0E0E0),
        ("StatementText", 0xFF1565C0, 0xFF569CD6),
        ("ExpressionText", 0xFF8E24AA, 0xFFC586C0),
        ("DeclarationText", 0xFF2E7D32, 0xFF6CC070),
        ("TokenText", 0xFF9E9E9E, 0xFF8A8A8A),
    };

    private static readonly Dictionary<uint, Brush> BrushCache = new();
    private static readonly Dictionary<(Brush, double, bool), Pen> PenCache = new();

    /// <summary>テーマを切り替える。XAML の色を差し替えて、<see cref="Changed"/> で描き直しを頼む。</summary>
    public static void SetDark(bool dark)
    {
        if (dark == IsDark && Application.Current.Resources.Contains("WindowBack")) return;
        IsDark = dark;
        BrushCache.Clear();
        PenCache.Clear();
        var resources = Application.Current.Resources;
        foreach (var (key, light, darkColor) in ResourceColors) resources[key] = Pick(dark ? darkColor : light);
        Changed?.Invoke();
    }

    /// <summary>今のテーマの色（0xRRGGBB）。同じ色は同じ凍結ブラシを返す。</summary>
    public static Brush Pick(uint light, uint dark) => Pick(0xFF000000 | (IsDark ? dark : light));

    /// <summary>半透明の色（0xAARRGGBB）。</summary>
    public static Brush PickArgb(uint light, uint dark) => Pick(IsDark ? dark : light);

    /// <summary>今のテーマの色（0xRRGGBB）を <see cref="Color"/> で。</summary>
    public static Color PickColor(uint light, uint dark) => ToColor(0xFF000000 | (IsDark ? dark : light));

    private static Brush Pick(uint argb)
    {
        if (!BrushCache.TryGetValue(argb, out var brush)) BrushCache[argb] = brush = Freeze(ToColor(argb));
        return brush;
    }

    private static Color ToColor(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    public static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>凍結したペン（描くたびに作らない。テーマを切り替えると作り直す）。</summary>
    public static Pen Pen(Brush brush, double thickness, bool dashed = false)
    {
        if (PenCache.TryGetValue((brush, thickness, dashed), out var cached)) return cached;
        var pen = new Pen(brush, thickness);
        if (dashed) pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        return PenCache[(brush, thickness, dashed)] = pen;
    }

    public static Brush KindBrush(SyntaxNode node) => node switch
    {
        StatementSyntax => Statement,
        ExpressionSyntax => Expression,
        MemberDeclarationSyntax or VariableDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax => Declaration,
        _ => OtherNode,
    };

    /// <summary>トレイル（直前に実行したノード）の色。0 が最新。暗いテーマでは明るい文字が読めるように薄く重ねる。</summary>
    public static Brush TrailBrush(int index, Color latest)
    {
        var c = index == 0 ? latest : Amber;
        byte alpha = IsDark
            ? index == 0 ? (byte)120 : (byte)Math.Max(12, 60 - index * 12)
            : index == 0 ? (byte)255 : (byte)Math.Max(20, 110 - index * 22);
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }
}
