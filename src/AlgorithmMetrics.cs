using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HotaruCodeViz;

/// <summary>🏁 アルゴリズム比較で数えるもの。</summary>
public enum AlgoMetric { Comparisons, Reads, Writes, Swaps }

/// <param name="Estimated">実行回数がぴったり分からず、まわりの文の回数で数えたものがある（だいたいの値）</param>
public sealed record AlgorithmStats(long Comparisons, long Reads, long Writes, long Swaps, bool Estimated);

/// <summary>
/// 比較・添字での読み書き・交換の回数を、計装ポイントの実行回数（Tracer.Counts）から数える。
///
/// 先に構文木を見て、数えたい式（a[j] &gt; a[j + 1] など）ごとに「どの計装ポイントの回数を使うか」を決めておく。
/// 式そのものが計装ポイント（式の値・条件）ならその回数はぴったり。
/// 包めなかった式は、いちばん近い外側の計装ポイント（たいていは文）の回数を使う。
/// その間に &amp;&amp; や ?: などがあると、実際には評価されなかったことがあるので「だいたい」にする。
///
/// 何を数えるか：
///   比較 … [ ] を含む比較（&lt; &gt; &lt;= &gt;= == !=）と、CompareTo / Compare の呼び出し。i &lt; n のようなループの見張りは数えない
///   読み … [ ] で読む（a[i] += 1 や a[i]++ は読みと書きの両方）
///   書き … [ ] に代入する
///   交換 … (a[i], a[j]) = (a[j], a[i])、t = X; X = Y; Y = t; の 3 行、Swap という名前のメソッドの呼び出し
/// </summary>
public sealed class AlgorithmMetrics
{
    private readonly record struct Term(AlgoMetric Metric, int Id, bool Exact);

    private readonly List<Term> _terms = new();

    /// <summary>計装ポイントが見つからず、数えられなかったものがある。</summary>
    private bool _missing;

    /// <param name="root">元の構文木の根（Map の Node と同じ木）</param>
    public static AlgorithmMetrics Analyze(SyntaxNode root, IReadOnlyDictionary<int, HitInfo> map)
    {
        var points = new Dictionary<SyntaxNode, int>();
        foreach (var (id, info) in map) points.TryAdd(info.Node, id);

        var m = new AlgorithmMetrics();
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BinaryExpressionSyntax b when IsComparison(b) && b.DescendantNodes().Any(n => n is ElementAccessExpressionSyntax)
                                                  && !b.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(IsCompareCall):
                    m.Add(AlgoMetric.Comparisons, b, points);
                    break;
                case InvocationExpressionSyntax inv when IsCompareCall(inv):
                    m.Add(AlgoMetric.Comparisons, inv, points);
                    break;
                case InvocationExpressionSyntax inv when IsSwapCall(inv) && !InsideSwapMethod(inv):
                    m.Add(AlgoMetric.Swaps, inv, points);
                    break;
                case ElementAccessExpressionSyntax e:
                    var (read, write) = ReadWrite(e);
                    if (read) m.Add(AlgoMetric.Reads, e, points);
                    if (write) m.Add(AlgoMetric.Writes, e, points);
                    break;
                case AssignmentExpressionSyntax a when IsTupleSwap(a) && !InsideSwapMethod(a):
                    m.Add(AlgoMetric.Swaps, a, points);
                    break;
            }
        }

        foreach (var middle in TempSwaps(root)) m.Add(AlgoMetric.Swaps, middle, points);
        return m;
    }

    /// <summary>計装ポイント ID ごとの実行回数から、それぞれの回数を出す。</summary>
    public AlgorithmStats Count(long[] counts)
    {
        var sums = new long[4];
        bool estimated = _missing;
        foreach (var t in _terms)
        {
            if ((uint)t.Id < (uint)counts.Length) sums[(int)t.Metric] += counts[t.Id];
            // 1 回も通っていない場所は、だいたいかどうかに関係ない
            if (!t.Exact && (uint)t.Id < (uint)counts.Length && counts[t.Id] > 0) estimated = true;
        }
        return new AlgorithmStats(sums[0], sums[1], sums[2], sums[3], estimated);
    }

    private void Add(AlgoMetric metric, SyntaxNode node, Dictionary<SyntaxNode, int> points)
    {
        if (Resolve(node, points) is { } r) _terms.Add(new Term(metric, r.Id, r.Exact));
        else _missing = true;
    }

    /// <summary>node の実行回数として使う計装ポイントを探す。</summary>
    private static (int Id, bool Exact)? Resolve(SyntaxNode node, Dictionary<SyntaxNode, int> points)
    {
        bool exact = true;
        for (var n = node; n is not null; n = n.Parent)
        {
            if (points.TryGetValue(n, out int id))
            {
                // ループ文自体のポイントはループの前に 1 回だけ通る（条件・更新・本体は複数回評価されうる）
                if (n != node && (
                    (n is ForStatementSyntax f && !IsIn(node, f.Declaration) && !f.Initializers.Any(i => IsIn(node, i))) ||
                    n is WhileStatementSyntax or DoStatementSyntax ||
                    (n is CommonForEachStatementSyntax fe && !IsIn(node, fe.Expression))))
                    exact = false;
                return (id, exact);
            }
            if (n != node && MayBeSkipped(n)) exact = false;
            // ラムダやローカル関数の中の式は、外側の文とは別の回数で評価される
            if (n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax and not GlobalStatementSyntax) return null;
        }
        return null;
    }

    private static bool IsIn(SyntaxNode node, SyntaxNode? container) => container is not null && container.Span.Contains(node.Span);

    /// <summary>この式の中の一部は、評価されないことがある（&amp;&amp; の右・?: の片側・?. の後ろなど）。</summary>
    private static bool MayBeSkipped(SyntaxNode n) => n switch
    {
        BinaryExpressionSyntax b => b.Kind() is SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression or SyntaxKind.CoalesceExpression,
        ConditionalExpressionSyntax or ConditionalAccessExpressionSyntax or SwitchExpressionSyntax => true,
        AssignmentExpressionSyntax a => a.IsKind(SyntaxKind.CoalesceAssignmentExpression),
        _ => false,
    };

    private static bool IsComparison(BinaryExpressionSyntax b) => b.Kind() is
        SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
        SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanOrEqualExpression or
        SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression;

    private static string? CalleeName(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        GenericNameSyntax g => g.Identifier.ValueText,
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool IsCompareCall(InvocationExpressionSyntax inv) => CalleeName(inv) is "CompareTo" or "Compare";

    private static bool IsSwapCall(InvocationExpressionSyntax inv) =>
        CalleeName(inv) is { } name && name.Contains("Swap", StringComparison.OrdinalIgnoreCase);

    /// <summary>[ ] が読まれるか・書かれるか。</summary>
    private static (bool Read, bool Write) ReadWrite(ElementAccessExpressionSyntax e)
    {
        SyntaxNode child = e;
        var parent = e.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            child = parent;
            parent = parent.Parent;
        }
        switch (parent)
        {
            case AssignmentExpressionSyntax a when a.Left == child:
                // a[i] = x は書くだけ、a[i] += x は読んで書く
                return (!a.IsKind(SyntaxKind.SimpleAssignmentExpression), true);
            case PrefixUnaryExpressionSyntax u when u.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression:
            case PostfixUnaryExpressionSyntax p when p.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression:
                return (true, true);
            case ArgumentSyntax arg when arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword):
                return (false, true);
            case ArgumentSyntax arg when arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword):
                return (true, true);
            case ArgumentSyntax { Parent: TupleExpressionSyntax t } when IsDeconstructionTarget(t):
                return (false, true);
            // a[i].x = 1 や a[i][j] = 1 の a[i] は、中身を書き換えるために読んでいるだけ
            default:
                return (true, false);
        }
    }

    private static bool IsDeconstructionTarget(TupleExpressionSyntax t) =>
        t.Parent is AssignmentExpressionSyntax a && a.Left == t
        || t.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax outer } && IsDeconstructionTarget(outer);

    /// <summary>(X, Y) = (Y, X)</summary>
    private static bool IsTupleSwap(AssignmentExpressionSyntax a) =>
        a.IsKind(SyntaxKind.SimpleAssignmentExpression)
        && a.Left is TupleExpressionSyntax { Arguments.Count: 2 } l
        && a.Right is TupleExpressionSyntax { Arguments.Count: 2 } r
        && Same(l.Arguments[0].Expression, r.Arguments[1].Expression)
        && Same(l.Arguments[1].Expression, r.Arguments[0].Expression)
        && !Same(l.Arguments[0].Expression, l.Arguments[1].Expression);

    /// <summary>
    /// t = X; X = Y; Y = t; の 3 行を探して、真ん中の文を返す（真ん中の文の回数 = 交換の回数）。
    /// Swap という名前のメソッドの中は、呼び出しのほうで数えるので探さない。
    /// </summary>
    private static IEnumerable<StatementSyntax> TempSwaps(SyntaxNode root)
    {
        var lists = root.DescendantNodesAndSelf().Select(n => n switch
        {
            BlockSyntax b => b.Statements.ToList(),
            SwitchSectionSyntax s => s.Statements.ToList(),
            CompilationUnitSyntax c => c.Members.OfType<GlobalStatementSyntax>().Select(g => g.Statement).ToList(),
            _ => null,
        }).OfType<List<StatementSyntax>>();

        foreach (var list in lists)
        {
            for (int i = 0; i + 2 < list.Count; i++)
            {
                if (InsideSwapMethod(list[i])) break;
                if (TempOf(list[i]) is not var (temp, x)) continue;
                if (!IsAssign(list[i + 1], out var x2, out var y) || !Same(x, x2) || Same(x, y)) continue;
                if (!IsAssign(list[i + 2], out var y2, out var t2) || !Same(y, y2) || t2 is not IdentifierNameSyntax tn
                    || tn.Identifier.ValueText != temp) continue;
                yield return list[i + 1];
            }
        }
    }

    private static bool InsideSwapMethod(SyntaxNode node) => node.Ancestors().Any(a =>
        a is MethodDeclarationSyntax m && m.Identifier.ValueText.Contains("Swap", StringComparison.OrdinalIgnoreCase)
        || a is LocalFunctionStatementSyntax f && f.Identifier.ValueText.Contains("Swap", StringComparison.OrdinalIgnoreCase));

    /// <summary>int t = X; か t = X; なら (t, X)。</summary>
    private static (string Temp, ExpressionSyntax Value)? TempOf(StatementSyntax s)
    {
        if (s is LocalDeclarationStatementSyntax { Declaration.Variables: [{ Initializer.Value: { } v } variable] })
            return (variable.Identifier.ValueText, v);
        if (IsAssign(s, out var left, out var right) && left is IdentifierNameSyntax id)
            return (id.Identifier.ValueText, right);
        return null;
    }

    private static bool IsAssign(StatementSyntax s, out ExpressionSyntax left, out ExpressionSyntax right)
    {
        if (s is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax a } && a.IsKind(SyntaxKind.SimpleAssignmentExpression))
        {
            left = a.Left;
            right = a.Right;
            return true;
        }
        left = right = null!;
        return false;
    }

    /// <summary>空白を無視して、同じ式の書き方か。</summary>
    private static bool Same(ExpressionSyntax a, ExpressionSyntax b) =>
        Normalize(a) == Normalize(b);

    private static string Normalize(SyntaxNode n) =>
        string.Concat(n.DescendantTokens().Select(t => t.ValueText));
}
