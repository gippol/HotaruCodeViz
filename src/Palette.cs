using System.Windows.Media;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotaruCodeViz;

/// <summary>
/// アプリ全体の色と、ツリーとグラフで共通の表示名。
/// 色はここで役割ごとに 1 回だけ決めて、各ビューはその名前で使う（同じ色をあちこちに書かない）。
/// </summary>
public static class Palette
{
    // ---- 文字 ----
    /// <summary>本文の文字</summary>
    public static readonly Brush Text = Freeze(Color.FromRgb(0x33, 0x33, 0x33));
    /// <summary>補足の文字（回数・型など）</summary>
    public static readonly Brush SubText = Freeze(Color.FromRgb(0x88, 0x88, 0x88));
    /// <summary>さらに控えめな文字（行番号など）</summary>
    public static readonly Brush Muted = Freeze(Color.FromRgb(0x90, 0x90, 0x90));
    /// <summary>文・キーワード・名前</summary>
    public static readonly Brush Blue = Freeze(Color.FromRgb(0x15, 0x65, 0xC0));
    /// <summary>式・別名（同じものを指す）・くり返し</summary>
    public static readonly Brush Purple = Freeze(Color.FromRgb(0x8E, 0x24, 0xAA));
    /// <summary>宣言・結果・true・コメント・新しく作ったもの</summary>
    public static readonly Brush Green = Freeze(Color.FromRgb(0x2E, 0x7D, 0x32));
    /// <summary>値</summary>
    public static readonly Brush Orange = Freeze(Color.FromRgb(0xD8, 0x43, 0x15));

    // ---- 枠と背景 ----
    /// <summary>箱の枠・グラフの線</summary>
    public static readonly Brush Border = Freeze(Color.FromRgb(0xB0, 0xBE, 0xC5));
    /// <summary>見出しの背景・行の区切り線・たたんだノード</summary>
    public static readonly Brush HeaderBack = Freeze(Color.FromRgb(0xEC, 0xEF, 0xF1));
    /// <summary>方眼・木の枝</summary>
    public static readonly Brush GridLine = Freeze(Color.FromRgb(0xCF, 0xD8, 0xDC));
    /// <summary>軸・省略の点線</summary>
    public static readonly Brush Axis = Freeze(Color.FromRgb(0xB0, 0xB0, 0xB0));
    /// <summary>まだ通っていない・もう無いものの背景</summary>
    public static readonly Brush GhostBack = Freeze(Color.FromRgb(0xF5, 0xF5, 0xF5));
    /// <summary>その枠（点線）</summary>
    public static readonly Brush GhostStroke = Freeze(Color.FromRgb(0xBD, 0xBD, 0xBD));

    // ---- 今の場所・通った場所・変わった場所 ----
    /// <summary>今の場所の枠</summary>
    public static readonly Brush CurrentStroke = Freeze(Color.FromRgb(0xF5, 0x7C, 0x00));
    /// <summary>今の場所の見出し</summary>
    public static readonly Brush CurrentHeader = Freeze(Color.FromRgb(0xFF, 0xE0, 0x82));
    /// <summary>今の場所の背景（薄い）</summary>
    public static readonly Brush CurrentBack = Freeze(Color.FromRgb(0xFF, 0xF8, 0xE1));
    /// <summary>今の行の帯・印を付けた行</summary>
    public static readonly Brush CurrentLine = Freeze(Color.FromArgb(0x90, 0xFF, 0xD5, 0x4F));
    /// <summary>通った場所の背景</summary>
    public static readonly Brush VisitedBack = Freeze(Color.FromRgb(0xE3, 0xF2, 0xFD));
    /// <summary>通った場所の枠</summary>
    public static readonly Brush VisitedStroke = Freeze(Color.FromRgb(0x64, 0xB5, 0xF6));
    /// <summary>変わった値の背景</summary>
    public static readonly Brush ChangedBack = Freeze(Color.FromRgb(0xFF, 0xE0, 0xB2));
    /// <summary>変わった値の枠・矢印</summary>
    public static readonly Brush ChangedStroke = Freeze(Color.FromRgb(0xEF, 0x6C, 0x00));
    /// <summary>ブレークポイント・例外</summary>
    public static readonly Brush Danger = Freeze(Color.FromRgb(0xE5, 0x39, 0x35));

    // ---- 構文木のノードの種類 ----
    public static readonly Brush Statement = Blue;
    public static readonly Brush Expression = Purple;
    public static readonly Brush Declaration = Green;
    public static readonly Brush OtherNode = Freeze(Color.FromRgb(0x37, 0x47, 0x4F));
    public static readonly Brush Token = Freeze(Color.FromRgb(0x9E, 0x9E, 0x9E));
    public static readonly Brush SnippetText = Freeze(Color.FromRgb(0x61, 0x61, 0x61));
    public static readonly Brush Value = Orange;
    public static readonly Brush Edge = Border;
    public static readonly Brush CollapsedBack = HeaderBack;

    public static readonly Color Amber = Color.FromRgb(0xFF, 0xB3, 0x00);
    public static readonly Color ExprPurple = Color.FromRgb(0xCE, 0x93, 0xD8);
    public static readonly Color TrueGreen = Color.FromRgb(0x43, 0xC0, 0x4A);
    public static readonly Color FalseRed = Color.FromRgb(0xF4, 0x43, 0x36);

    public static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>凍結したペン（描くたびに作らない）。</summary>
    public static Pen Pen(Brush brush, double thickness, bool dashed = false)
    {
        var pen = new Pen(brush, thickness);
        if (dashed) pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        return pen;
    }

    public static Brush KindBrush(SyntaxNode node) => node switch
    {
        StatementSyntax => Statement,
        ExpressionSyntax => Expression,
        MemberDeclarationSyntax or VariableDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax => Declaration,
        _ => OtherNode,
    };

    /// <summary>トレイル（直前に実行したノード）の色。0 が最新。</summary>
    public static Brush TrailBrush(int index, Color latest)
    {
        var c = index == 0 ? latest : Amber;
        byte alpha = index == 0 ? (byte)255 : (byte)Math.Max(20, 110 - index * 22);
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }
}
