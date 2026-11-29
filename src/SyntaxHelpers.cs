using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotaruCodeViz;

/// <summary>構文木についての小さな判定（計装・IL・書き換え後のタブで共通）。</summary>
public static class SyntaxHelpers
{
    /// <summary>if / while / do / for の条件の式そのものか。</summary>
    public static bool IsLoopOrIfCondition(SyntaxNode n) => n.Parent switch
    {
        IfStatementSyntax s => s.Condition == n,
        WhileStatementSyntax s => s.Condition == n,
        DoStatementSyntax s => s.Condition == n,
        ForStatementSyntax s => s.Condition == n,
        _ => false,
    };

    /// <summary>そのメソッド（ローカル関数・ラムダの中は除く）に yield があるか＝イテレーターか。</summary>
    public static bool ContainsYield(SyntaxNode decl) =>
        decl.DescendantNodes(n => n == decl || n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
            .OfType<YieldStatementSyntax>().Any();

    /// <summary>ノードの種類の短い名前（グラフの箱に書く）。</summary>
    public static string ShortKind(SyntaxNode node) => node.Kind().ToString()
        .Replace("Expression", "Expr").Replace("Statement", "Stmt").Replace("Declaration", "Decl");

    /// <summary>ノードのコードの最初の行（長ければ … で切る）。</summary>
    public static string Snippet(SyntaxNode node, int max = 40)
    {
        var text = node.ToString();
        var firstLine = text.Split('\n')[0].Trim();
        if (firstLine.Length > max) return firstLine[..max] + "…";
        return text.Contains('\n') ? firstLine + " …" : firstLine;
    }
}
