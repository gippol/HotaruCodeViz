using System.IO;
using System.Reflection.Metadata;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace HotaruCodeViz;

/// <summary>書き換えたコードの結果。Text が null なら Error に理由が入る。</summary>
public sealed record LoweredResult(string? Text, string? Error, IReadOnlyList<SugarItem> Sugars, TimeSpan Elapsed);

/// <summary>
/// 見つけた糖衣構文 1 種類分。Spans は元のコードの場所。Hint は書き換えたコードの中で探す文字列（null なら探さない）。
/// </summary>
public sealed record SugarItem(string Title, string Explanation, string? Hint, IReadOnlyList<TextSpan> Spans);

/// <summary>
/// 「コンパイラが書き換えたコード」：元のコードをコンパイルして、ILSpy のエンジン（ICSharpCode.Decompiler）で
/// 糖衣構文を元に戻さずに C# へ戻す（SharpLab と同じやり方）。
/// 計装は入れない（ユーザーが書いたコードそのものをコンパイルする）。
/// </summary>
public static class LoweredCode
{
    public static LoweredResult Build(SyntaxTree tree, bool release)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var compilation = CodeRunner.CreateCompilation(tree, release ? OptimizationLevel.Release : OptimizationLevel.Debug);
        var sugars = SugarFinder.Find(tree, compilation.GetSemanticModel(tree));

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        if (!emit.Success)
        {
            var first = emit.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
            return new LoweredResult(null, "コンパイルエラーがあるので、書き換えたコードを作れません。\n" + CodeRunner.Format(first), sugars, sw.Elapsed);
        }

        ms.Position = 0;
        using var pe = new PEFile("UserCode.dll", ms);
        var resolver = new UniversalAssemblyResolver(null, false, pe.DetectTargetFrameworkId());
        var decompiler = new CSharpDecompiler(pe, resolver, Settings());

        // ユーザーのコードの型だけ（コンパイラが埋め込む属性の型 Microsoft.CodeAnalysis.EmbeddedAttribute などは除く）
        var types = decompiler.TypeSystem.MainModule.TopLevelTypeDefinitions
            .Where(t => t.Name != "<Module>" && t.Namespace != "Microsoft.CodeAnalysis" &&
                        !(t.Namespace == "System.Runtime.CompilerServices" && t.Name.EndsWith("Attribute")))
            .Select(t => (TypeDefinitionHandle)t.MetadataToken)
            .ToList();
        var text = decompiler.DecompileTypesAsString(types).Replace("\t", "    ");
        return new LoweredResult(text, null, sugars, sw.Elapsed);
    }

    /// <summary>糖衣構文を元に戻さない設定（コンパイラが書き換えた形のまま見せる）。</summary>
    private static DecompilerSettings Settings() => new()
    {
        ThrowOnAssemblyResolveErrors = false,
        ShowXmlDocumentation = false,
        UseDebugSymbols = false,
        NullableReferenceTypes = false,
        AlwaysUseBraces = true,

        ForEachStatement = false,
        UsingStatement = false,
        UseEnhancedUsing = false,
        LockStatement = false,
        AnonymousMethods = false,
        UseLambdaSyntax = false,
        ExpressionTrees = false,
        LocalFunctions = false,
        StaticLocalFunctions = false,
        YieldReturn = false,
        AsyncAwait = false,
        AwaitInCatchFinally = false,
        AsyncEnumerator = false,
        AsyncUsingAndForEachStatement = false,
        StringInterpolation = false,
        StringConcat = false,
        Utf8StringLiterals = false,
        AutomaticProperties = false,
        GetterOnlyAutomaticProperties = false,
        AutomaticEvents = false,
        FieldKeyword = false,
        RecordClasses = false,
        RecordStructs = false,
        WithExpressions = false,
        UsePrimaryConstructorSyntax = false,
        UsePrimaryConstructorSyntaxForNonRecordTypes = false,
        ObjectOrCollectionInitializers = false,
        DictionaryInitializers = false,
        ExtensionMethodsInCollectionInitializers = false,
        SwitchStatementOnString = false,
        SwitchOnReadOnlySpanChar = false,
        SwitchExpressions = false,
        PatternMatching = false,
        RecursivePatternMatching = false,
        PatternCombinators = false,
        RelationalPatterns = false,
        NullPropagation = false,
        LiftNullables = false,
        ThrowExpressions = false,
        OutVariables = false,
        Discards = false,
        TupleTypes = false,
        TupleConversions = false,
        TupleComparisons = false,
        Deconstruction = false,
        ExtensionMethods = false,
        QueryExpressions = false,
        AnonymousTypes = false,
        Dynamic = false,
        Ranges = false,
        ParamsCollections = false,
        ExpandParamsArguments = false,
        OptionalArguments = false,
        NamedArguments = false,
        FileScopedNamespaces = false,
    };
}

/// <summary>元のコードの中から、コンパイラが書き換える構文（糖衣構文）を探して、何に変わるかの説明を付ける。</summary>
public static class SugarFinder
{
    private sealed class Entry(string title, string explanation, string? hint)
    {
        public string Title = title;
        public string Explanation = explanation;
        public readonly string? Hint = hint;
        public readonly List<TextSpan> Spans = new();
    }

    public static IReadOnlyList<SugarItem> Find(SyntaxTree tree, SemanticModel model)
    {
        var found = new Dictionary<string, Entry>();
        void Add(string key, string title, string explanation, string? hint, SyntaxNode node)
        {
            if (!found.TryGetValue(key, out var e)) found[key] = e = new Entry(title, explanation, hint);
            e.Spans.Add(node.Span);
        }

        var root = tree.GetRoot();
        if (root is CompilationUnitSyntax cu && cu.Members.OfType<GlobalStatementSyntax>().FirstOrDefault() is { } first)
            Add("top", "トップレベルのステートメント", "Program クラスの static な Main メソッドの中身になります（本当の名前は <Main>$）。", "Main(", first);

        foreach (var node in root.DescendantNodes())
        {
            try
            {
                Inspect(node, model, Add);
            }
            catch
            {
                // 説明を付けられないだけなので、無視して続ける
            }
        }

        return found.Values
            .OrderBy(e => e.Spans.Min(s => s.Start))
            .Select(e => new SugarItem(e.Title, e.Explanation, e.Hint, e.Spans))
            .ToList();
    }

    private delegate void AddFn(string key, string title, string explanation, string? hint, SyntaxNode node);

    private static void Inspect(SyntaxNode node, SemanticModel model, AddFn add)
    {
        switch (node)
        {
            case ForEachStatementSyntax or ForEachVariableStatementSyntax:
            {
                var expr = ((CommonForEachStatementSyntax)node).Expression;
                var type = model.GetTypeInfo(expr).Type;
                if (((CommonForEachStatementSyntax)node).AwaitKeyword != default)
                    add("await-foreach", "await foreach", "GetAsyncEnumerator() と await MoveNextAsync() のループと、try / finally の DisposeAsync() になります。", "GetAsyncEnumerator", node);
                else if (type is IArrayTypeSymbol or { SpecialType: SpecialType.System_String })
                    add("foreach-array", "foreach（配列・文字列）", "添字を 0 から Length まで増やすループになります（GetEnumerator は使いません）。", null, node);
                else
                    add("foreach", "foreach", "GetEnumerator() で列挙子を作り、while (MoveNext()) { var x = Current; … } と、try / finally での Dispose() になります。List<T> の列挙子は struct なので、ヒープに確保しません。", "GetEnumerator()", node);
                break;
            }
            case UsingStatementSyntax:
                add("using", "using", "try / finally になり、finally で Dispose() を呼びます（null なら呼びません）。", "Dispose()", node);
                break;
            case LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0 }:
                add("using", "using", "try / finally になり、finally で Dispose() を呼びます（null なら呼びません）。", "Dispose()", node);
                break;
            case LockStatementSyntax:
                add("lock", "lock", "Monitor.Enter(obj, ref lockTaken) と try / finally の Monitor.Exit(obj) になります（.NET 9 以降の Lock 型なら EnterScope()）。", "Monitor.Enter", node);
                break;
            case AnonymousFunctionExpressionSyntax lambda:
                InspectLambda(lambda, model, add);
                break;
            case LocalFunctionStatementSyntax lf:
            {
                SyntaxNode? body = (SyntaxNode?)lf.Body ?? lf.ExpressionBody?.Expression;
                bool usesThis = false;
                var captured = body is null ? [] : Captured(lf, body, model, out usesThis);
                string method = $"<外側のメソッド>g__名前|0_0 という名前の、ふつうの{(usesThis ? "インスタンス" : " static ")}メソッドになります。";
                if (captured.Count == 0)
                    add("localfunc", "ローカル関数", method, "g__", node);
                else if (UsedAsDelegate(lf, model))
                    // デリゲートにする・ラムダから使うと、つかんだ変数はヒープのクラスに置く必要がある
                    add("localfunc-class", "ローカル関数（変数をつかみ、デリゲートにする / ラムダから使う）",
                        $"つかんだ変数（{string.Join(", ", captured)}）は <>c__DisplayClass という class（ヒープに確保）のフィールドになり、関数はそのクラスのメソッドになります。",
                        "<>c__DisplayClass", node);
                else
                    add("localfunc-struct", "ローカル関数（変数をつかむ）",
                        method + $"つかんだ変数（{string.Join(", ", captured)}）は <>c__DisplayClass という struct にまとめて ref で渡すので、ヒープに確保しません。",
                        "g__", node);
                if (ContainsYield(lf)) add("yield", "yield return（イテレーター）", YieldText, "<>1__state", node);
                break;
            }
            case MethodDeclarationSyntax or AccessorDeclarationSyntax when ContainsYield(node):
                add("yield", "yield return（イテレーター）", YieldText, "<>1__state", node);
                break;
            case InterpolatedStringExpressionSyntax:
                if (model.GetConstantValue(node).HasValue) break;
                add("interp", "$\"…\"（文字列補間）", "DefaultInterpolatedStringHandler を作り、AppendLiteral(\"…\") と AppendFormatted(値) を並べて ToStringAndClear() する形になります（中身によっては string.Concat）。", "InterpolatedStringHandler", node);
                break;
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } b
                when b.Parent is not BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }
                     && model.GetTypeInfo(b).Type?.SpecialType == SpecialType.System_String
                     && !model.GetConstantValue(b).HasValue:
                add("concat", "文字列の +", "string.Concat(a, b, …) の 1 回の呼び出しにまとめられます。", "string.Concat", node);
                break;
            case PropertyDeclarationSyntax p when IsAutoProperty(p):
                add("autoprop", "自動実装プロパティ { get; set; }", "<名前>k__BackingField という隠しフィールドと、それを読み書きする get / set メソッドになります。", "k__BackingField", node);
                break;
            case RecordDeclarationSyntax r:
                add("record", "record", "Equals / GetHashCode / ToString / PrintMembers / == / != / <Clone>$（コピー用）" +
                    (r.ParameterList is not null ? " / Deconstruct と、引数ごとのプロパティ" : "") + " が自動で作られます。", "PrintMembers", node);
                break;
            case WithExpressionSyntax:
                add("with", "with 式", "<Clone>$() でコピーを作ってから、指定したプロパティに代入する形になります。", "<Clone>$", node);
                break;
            case BaseObjectCreationExpressionSyntax { Initializer: { } init }:
                if (init.IsKind(SyntaxKind.CollectionInitializerExpression))
                    add("collinit", "コレクション初期化子 new List<int> { … }", "new したあとに、要素ごとの .Add(…) の呼び出しが並びます。", ".Add(", node);
                else if (init.IsKind(SyntaxKind.ObjectInitializerExpression))
                    add("objinit", "オブジェクト初期化子 new P { X = … }", "一時変数に new してから、プロパティに 1 つずつ代入する形になります（代入が終わるまで変数には入りません）。", null, node);
                break;
            case CollectionExpressionSyntax:
                add("collexpr", "コレクション式 [1, 2, 3]", "代入先の型に合わせて、配列の作成と要素の設定、または List の容量を決めた作成と Add になります。", null, node);
                break;
            case SwitchStatementSyntax s when model.GetTypeInfo(s.Expression).Type?.SpecialType == SpecialType.System_String:
                add("switch-string", "文字列の switch", "case が少なければ == の if の並びに、多ければ文字列のハッシュ値（ComputeStringHash）や長さ・文字で分けてから比べる形になります。", null, node);
                break;
            case SwitchExpressionSyntax:
                add("switch-expr", "switch 式", "パターンを順に調べる if / goto の並び（判定木）になります。同じ型チェックや比較は 1 回にまとめられます。", null, node);
                break;
            case IsPatternExpressionSyntax ip when ip.Pattern is not ConstantPatternSyntax:
                add("pattern", "パターンマッチ（is …）", "型チェック（as / isinst）と比較を並べた式になり、宣言した変数は一時変数になります。", null, node);
                break;
            case ConditionalAccessExpressionSyntax:
                add("nullprop", "?.（null 条件演算子）", "一時変数に入れて、null なら null（値型なら default）、そうでなければメンバーを呼ぶ形になります。", null, node);
                break;
            case TupleExpressionSyntax t when t.Parent is not AssignmentExpressionSyntax { Left: var l } || l != t:
            case TupleTypeSyntax:
                add("tuple", "タプル (a, b)", "ValueTuple<…> という struct になり、名前は Item1 / Item2 に変わります（名前は属性に残るだけです）。", "ValueTuple", node);
                break;
            case AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax }:
                add("deconstruct", "分解 (a, b) = …", "右辺を先に一時変数へ入れてから、1 つずつ代入する形になります（(a, b) = (b, a) の入れ替えもこれで正しく動きます）。", null, node);
                break;
            case InvocationExpressionSyntax inv when model.GetSymbolInfo(inv).Symbol is IMethodSymbol { ReducedFrom: not null } ext:
                add("ext", "拡張メソッド（LINQ など）", $"a.{ext.Name}(…) が {ext.ContainingType.Name}.{ext.Name}(a, …) のような、ふつうの static メソッドの呼び出しになります。", ext.ContainingType.Name + ".", node);
                break;
            case QueryExpressionSyntax:
                add("query", "クエリ式 from … select", "Where / Select / OrderBy などの拡張メソッドの呼び出しとラムダになります。", "Enumerable.", node);
                break;
            case RangeExpressionSyntax or PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.IndexExpression }:
                add("range", "^1 / 1..3（インデックスと範囲）", "Length を使った添字の計算や、Substring / RuntimeHelpers.GetSubArray / Slice の呼び出しになります。", null, node);
                break;
            case AnonymousObjectCreationExpressionSyntax:
                add("anon", "匿名型 new { … }", "<>f__AnonymousType0 という型が自動で作られます（Equals / GetHashCode / ToString 付き）。", "<>f__AnonymousType", node);
                break;
            case ClassDeclarationSyntax { ParameterList: not null } or StructDeclarationSyntax { ParameterList: not null }:
                add("primary", "プライマリコンストラクター class C(int x)", "引数をメソッドの中で使うと、<x>P という隠しフィールドになります。", ">P", node);
                break;
        }

        if (node is ExpressionSyntax && model.GetOperation(node) is { } op)
        {
            switch (op)
            {
                case IBinaryOperation { IsLifted: true } or IUnaryOperation { IsLifted: true }:
                    add("lifted", "int? どうしの計算", "HasValue と GetValueOrDefault() を調べて、どちらかが null なら null になる形になります。", "GetValueOrDefault", node);
                    break;
                case IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation:
                    add("dynamic", "dynamic", "CallSite<…> を作って、実行時にメソッドを探して呼ぶコードになります。", "CallSite", node);
                    break;
                case IMethodReferenceOperation { Method.IsStatic: true, Parent: IDelegateCreationOperation }:
                    add("methodgroup", "メソッドグループ（Select(int.Parse) など）", "作ったデリゲートを <>O というクラスの static フィールドに覚えて、2 回目からは使い回します。", "<>O", node);
                    break;
                case IInvocationOperation inv when inv.Arguments.Any(a => a.ArgumentKind == ArgumentKind.DefaultValue):
                    add("optional", "省略した引数（既定値）", "省略した引数のところに、既定値をそのまま書いた呼び出しになります。", null, node);
                    break;
            }
        }

        bool isAsync = node switch
        {
            MethodDeclarationSyntax m => m.Modifiers.Any(SyntaxKind.AsyncKeyword),
            LocalFunctionStatementSyntax l => l.Modifiers.Any(SyntaxKind.AsyncKeyword),
            AnonymousFunctionExpressionSyntax f => f.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword),
            // トップレベルのステートメントの await（ラムダやローカル関数の中の await は、そちらの async で数える）
            AwaitExpressionSyntax => node.Ancestors()
                .TakeWhile(a => a is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<GlobalStatementSyntax>().Any(),
            _ => false,
        };
        if (isAsync) add("async", "async / await", AsyncText, "MoveNext()", node);
    }

    private const string YieldText =
        "状態（<>1__state）をもつクラス <名前>d__N になります。MoveNext() の switch で前回の yield の続きから再開し、ローカル変数はそのクラスのフィールドになります。";

    private const string AsyncText =
        "状態機械 <名前>d__N になります。await のたびに状態（<>1__state）とローカル変数をフィールドに覚えて抜け、終わったら MoveNext() が続きから再開します。";

    private static void InspectLambda(AnonymousFunctionExpressionSyntax lambda, SemanticModel model, AddFn add)
    {
        // Expression<Func<…>> に入れたラムダは、デリゲートではなく式の木になる
        if (model.GetTypeInfo(lambda).ConvertedType is INamedTypeSymbol { Name: "Expression" or "Expression`1" } t &&
            t.ContainingNamespace.ToDisplayString() == "System.Linq.Expressions")
        {
            add("exprtree", "式の木 Expression<Func<…>>", "ラムダの中身を Expression.Parameter / Expression.Multiply / Expression.Lambda などで組み立てるコードになります（実行できるコードではなく、データ）。", "Expression.Lambda", lambda);
            return;
        }

        var captured = Captured(lambda, lambda.Body, model, out bool usesThis);
        if (captured.Count > 0)
            add("closure", "変数をつかむラムダ（クロージャ）",
                $"つかんだ変数（{string.Join(", ", captured)}）は <>c__DisplayClass というクラスのフィールドに移り、ラムダはそのクラスのメソッドになります。外側のコードもその変数をフィールドとして読み書きします。",
                "<>c__DisplayClass", lambda);
        else if (usesThis)
            add("lambda-this", "this を使うラムダ", "そのクラスの隠しメソッド（<名前>b__0_0）になります。", "b__", lambda);
        else
            add("lambda", "変数をつかまないラムダ", "<>c というクラスのメソッドになります。作ったデリゲートは <>9__ という static フィールドに覚えて、2 回目からは使い回します。", "<>9__", lambda);
    }

    /// <summary>fn（ラムダ・ローカル関数）が中で読み書きしている、外側のローカル変数と引数の名前。this を使うかも返す。</summary>
    private static List<string> Captured(SyntaxNode fn, SyntaxNode body, SemanticModel model, out bool usesThis)
    {
        usesThis = false;
        var flow = body is ExpressionSyntax e ? model.AnalyzeDataFlow(e) : model.AnalyzeDataFlow((StatementSyntax)body);
        if (flow is not { Succeeded: true }) return [];
        var names = new List<string>();
        foreach (var sym in flow.ReadInside.Concat(flow.WrittenInside))
        {
            if (sym is IParameterSymbol { IsThis: true }) { usesThis = true; continue; }
            if (sym is (ILocalSymbol or IParameterSymbol) && !IsInside(sym, fn) && !names.Contains(sym.Name)) names.Add(sym.Name);
        }
        return names;
    }

    /// <summary>ローカル関数を呼び出し以外で使う（デリゲートにする）か、ラムダの中から使うか。</summary>
    private static bool UsedAsDelegate(LocalFunctionStatementSyntax lf, SemanticModel model)
    {
        var symbol = model.GetDeclaredSymbol(lf);
        // 使える範囲：ふつうは外側のブロック。トップレベルのステートメントなら、ほかのステートメントもあるファイル全体
        var scope = lf.Parent is GlobalStatementSyntax g ? g.Parent : lf.Parent;
        if (symbol is null || scope is null) return false;
        foreach (var id in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.Identifier.ValueText != lf.Identifier.ValueText) continue;
            var info = model.GetSymbolInfo(id);
            if (!SymbolEqualityComparer.Default.Equals(info.Symbol ?? info.CandidateSymbols.FirstOrDefault(), symbol)) continue;
            if (id.Parent is not InvocationExpressionSyntax inv || inv.Expression != id) return true;
            if (id.Ancestors().TakeWhile(a => a != scope).Any(a => a is AnonymousFunctionExpressionSyntax)) return true;
        }
        return false;
    }

    private static bool IsInside(ISymbol s, SyntaxNode container) =>
        s.Locations.Any(l => l.SourceTree == container.SyntaxTree && container.Span.Contains(l.SourceSpan));

    private static bool ContainsYield(SyntaxNode decl) =>
        decl.DescendantNodes(n => n == decl || n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
            .OfType<YieldStatementSyntax>().Any();

    private static bool IsAutoProperty(PropertyDeclarationSyntax p) =>
        p.AccessorList is { } list && list.Accessors.Count > 0 &&
        list.Accessors.All(a => a.Body is null && a.ExpressionBody is null) &&
        !p.Modifiers.Any(SyntaxKind.AbstractKeyword) && !p.Modifiers.Any(SyntaxKind.ExternKeyword) &&
        p.Parent is not InterfaceDeclarationSyntax;
}
