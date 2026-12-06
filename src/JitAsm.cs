using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HotaruCodeViz;

/// <summary>JIT のかけ方。</summary>
public enum JitMode
{
    /// <summary>最初から最適化する（DOTNET_TieredCompilation=0）。境界チェックやインライン化を見るとき。</summary>
    FullOpts,
    /// <summary>ふつうの動き方：まず Tier0 で手早く作り、よく呼ばれたら Tier1 で作り直す（ループの途中なら OSR）。</summary>
    Tiered,
    /// <summary>最適化しない（DOTNET_JITMinOpts=1）。FullOpts と比べるとき。</summary>
    MinOpts,
}

public enum AsmKind { Comment, Label, Instruction, Blank }

/// <summary>
/// アセンブリの 1 行。Mnemonic は命令の名前、Operands はその後ろ（行末のコメントは Comment）。
/// JumpTarget はジャンプ先のラベル、Helper は呼んでいる JIT ヘルパー（CORINFO_HELP_…）、Callee は呼んでいるメソッド。
/// Indirect は、番地をレジスタやメモリから読んで呼ぶ（virtual / interface / デリゲート）呼び出し。
/// </summary>
public sealed record AsmLine(string Text, AsmKind Kind, string? Label = null, string? Mnemonic = null, string? Operands = null,
    string? Comment = null, string? JumpTarget = null, string? Helper = null, string? Callee = null, bool Indirect = false);

/// <summary>
/// JIT が作ったメソッド 1 つ分。Tier は "FullOpts" / "Tier0" / "Tier1-OSR" など。
/// TypeName / MethodName は JIT の表記（Program / &lt;&lt;Main&gt;$&gt;g__Sum|0_0）、DisplayName は人向けの名前。
/// </summary>
public sealed record AsmMethod(
    string FullName, string TypeName, string MethodName, string DisplayName, string Tier, int Bytes,
    IReadOnlyList<AsmLine> Lines, int BoundsChecks, int Allocations, int Calls, int Loops, bool Simd, string? Inlines)
{
    /// <summary>ジャンプ先が境界チェックの失敗（IndexOutOfRangeException）の場所になっているラベル。</summary>
    public HashSet<string> RangeFailLabels { get; init; } = new();
    /// <summary>ループの先頭へ戻るジャンプの行の番号。</summary>
    public HashSet<int> LoopJumps { get; init; } = new();
    /// <summary>ラベル → 行の番号。</summary>
    public Dictionary<string, int> LabelLines { get; init; } = new();
}

/// <summary>Output はプログラムの標準出力（長すぎれば先頭だけ）、Error は JIT にかけられなかった理由。</summary>
public sealed record JitResult(
    IReadOnlyList<AsmMethod> Methods, string Output, string StdErr, string? Error, int? ExitCode, bool TimedOut, TimeSpan Elapsed);

/// <summary>
/// 🔩 JIT タブ：元のコードを Release でコンパイルして別のプロセスで動かし、
/// .NET の JIT が作った x64 のアセンブリ（DOTNET_JitDisasm）を受け取る。
/// JIT は実際に呼ばれたメソッドしかコンパイルしないので、プログラムを最後まで動かす（標準入力も渡す）。
/// 計装は入れない（ユーザーが書いたコードそのものの機械語を見る）。
/// </summary>
public static class JitAsm
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const int MaxOutputChars = 20_000;

    /// <summary>
    /// 子プロセスの Console は、そのままだと Shift_JIS（コードページ 932）で読み書きする。
    /// 標準入力・出力を UTF-8 にそろえるため、モジュール初期化子を足す（JIT の表示には出さない型にする）。
    /// </summary>
    private const string Utf8Init =
        "static class __HotaruJitConsole { [global::System.Runtime.CompilerServices.ModuleInitializer] internal static void Init() { " +
        "try { global::System.Console.InputEncoding = new global::System.Text.UTF8Encoding(false); " +
        "global::System.Console.OutputEncoding = new global::System.Text.UTF8Encoding(false); } catch { } } }";

    public static async Task<JitResult> RunAsync(SyntaxTree tree, string stdin, JitMode mode, CancellationToken cancel)
    {
        var sw = Stopwatch.StartNew();
        var userRefs = UserReferences.Resolve(tree);
        if (userRefs.Errors.Count > 0)
            return Fail("#r で書いた DLL を読み込めません：\n" + string.Join("\n", userRefs.Errors), sw);
        var compilation = CodeRunner.CreateCompilation(tree, OptimizationLevel.Release);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
            return Fail("コンパイルエラーがあります：\n" + string.Join("\n", errors.Take(10).Select(CodeRunner.Format)), sw);

        // 型の一覧は、ユーザーが書いた型だけ（UTF-8 にする型は入れない）
        var types = UserTypeNames(compilation);
        if (types.Count == 0) return Fail("型が見つかりません。", sw);
        compilation = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(Utf8Init, CodeRunner.ParseOptions));

        var root = Path.Combine(Path.GetTempPath(), "HotaruCodeViz", "jit");
        DeleteOldDirectories(root);
        var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dll = Path.Combine(dir, compilation.AssemblyName + ".dll");
            using (var fs = File.Create(dll))
            {
                var emit = compilation.Emit(fs);
                if (!emit.Success)
                    return Fail("コンパイルできませんでした：\n" + string.Join("\n",
                        emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(10).Select(CodeRunner.Format)), sw);
            }
            // #r の DLL は、子プロセスが見つけられるように同じフォルダへ置く（deps.json がなければ、アプリのフォルダから探す）
            foreach (var file in userRefs.Files)
            {
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
                var pdb = Path.ChangeExtension(file, ".pdb");
                if (File.Exists(pdb)) File.Copy(pdb, Path.Combine(dir, Path.GetFileName(pdb)), overwrite: true);
            }
            File.WriteAllText(Path.Combine(dir, compilation.AssemblyName + ".runtimeconfig.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    runtimeOptions = new
                    {
                        tfm = $"net{Environment.Version.Major}.{Environment.Version.Minor}",
                        framework = new { name = "Microsoft.NETCore.App", version = Environment.Version.ToString() },
                    },
                }));

            var asmFile = Path.Combine(dir, "asm.txt");
            var psi = new ProcessStartInfo(DotnetPath(), $"\"{dll}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(false),
                WorkingDirectory = dir,
            };
            // 親から引き継いだ JIT の設定が混ざらないようにする
            foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
                                                             || k.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase)).ToList())
                psi.Environment.Remove(key);
            psi.Environment["DOTNET_JitDisasm"] = string.Join(" ", types.Select(t => t + "*:*"));
            psi.Environment["DOTNET_JitStdOutFile"] = asmFile;
            switch (mode)
            {
                case JitMode.FullOpts:
                    psi.Environment["DOTNET_TieredCompilation"] = "0";
                    break;
                case JitMode.Tiered:
                    // よく呼ばれるメソッドがすぐ Tier1 になるように、待ち時間（ふつうは 100ms）をなくす
                    psi.Environment["DOTNET_TC_CallCountingDelayMs"] = "0";
                    break;
                case JitMode.MinOpts:
                    psi.Environment["DOTNET_JITMinOpts"] = "1";
                    break;
            }

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("dotnet を起動できませんでした");
            // 中止されたら（ウィンドウを閉じたときも）すぐに止める。待っている側が続きを動かせなくても止まるように、その場で kill する
            using var killOnCancel = cancel.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            });
            var stdout = ReadCappedAsync(process.StandardOutput);
            var stderr = ReadCappedAsync(process.StandardError);
            _ = Task.Run(async () =>
            {
                // 入力を読まないプログラムだと、大きな入力の書き込みが詰まることがある（終わったら書けなくなるだけ）
                try
                {
                    await process.StandardInput.WriteAsync(stdin.Replace("\r\n", "\n"));
                    process.StandardInput.Close();
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            });

            bool timedOut = false;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                wait.CancelAfter(Timeout);
                try
                {
                    await process.WaitForExitAsync(wait.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                    await process.WaitForExitAsync(CancellationToken.None);
                    cancel.ThrowIfCancellationRequested();
                    timedOut = true;
                }
            }

            var text = File.Exists(asmFile) ? await File.ReadAllTextAsync(asmFile, CancellationToken.None) : "";
            var methods = Parse(text).Where(m => types.Any(t => IsOfType(m.TypeName, t))).ToList();
            return new JitResult(methods, await stdout, await stderr, null, timedOut ? null : process.ExitCode, timedOut, sw.Elapsed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 前に使った作業フォルダーのうち、1 時間より古いものを消す
    /// （打ち切ったプロセスが DLL をつかんでいて、そのときに消せなかったもの）。
    /// </summary>
    private static void DeleteOldDirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var old in Directory.EnumerateDirectories(root))
        {
            try
            {
                if (DateTime.UtcNow - Directory.GetCreationTimeUtc(old) > TimeSpan.FromHours(1)) Directory.Delete(old, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static JitResult Fail(string error, Stopwatch sw) => new([], "", "", error, null, false, sw.Elapsed);

    /// <summary>このアプリが動いている .NET の dotnet.exe（…\dotnet\shared\Microsoft.NETCore.App\10.0.x\ の 3 つ上）。</summary>
    private static string DotnetPath()
    {
        var runtime = RuntimeEnvironment.GetRuntimeDirectory();
        var exe = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet.exe"));
        return File.Exists(exe) ? exe : "dotnet";
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        int n;
        while ((n = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            if (sb.Length < MaxOutputChars) sb.Append(buffer, 0, Math.Min(n, MaxOutputChars - sb.Length));
        return sb.ToString();
    }

    /// <summary>ユーザーが書いたいちばん外側の型の名前（名前空間つき。JIT の表記と同じ "Ns.Foo"）。</summary>
    private static List<string> UserTypeNames(CSharpCompilation compilation)
    {
        var names = new List<string>();
        void Walk(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
            {
                if (type.Locations.All(l => !l.IsInSource) && type.Name != "Program") continue;
                var prefix = ns.IsGlobalNamespace ? "" : ns.ToDisplayString() + ".";
                names.Add(prefix + type.MetadataName);
            }
            foreach (var child in ns.GetNamespaceMembers()) Walk(child);
        }
        Walk(compilation.Assembly.GlobalNamespace);
        // 型の名前にスペースは入らないが、JitDisasm の区切りなので念のため
        return names.Where(n => !n.Contains(' ')).Distinct().ToList();
    }

    /// <summary>JIT の型の名前（Foo`1[int]、Foo+Inner、Foo+&lt;Bar&gt;d__1 など）が、書いた型 t のものか。</summary>
    private static bool IsOfType(string jitType, string t) =>
        jitType == t || (jitType.StartsWith(t, StringComparison.Ordinal) && jitType[t.Length] is '+' or '[' or '`');

    // ================= 出力を読む =================

    private const string ListingPrefix = "; Assembly listing for method ";
    private static readonly Regex LabelLine = new(@"^(?<label>[A-Za-z_][\w]*):\s*(?:;;\s*(?<rest>.*))?$", RegexOptions.Compiled);
    private static readonly Regex InstructionLine = new(@"^\s+(?<mn>[a-z][a-z0-9]*)(?:\s+(?<ops>.*?))?\s*$", RegexOptions.Compiled);
    private static readonly Regex HelperName = new(@"CORINFO_HELP_\w+", RegexOptions.Compiled);
    private static readonly Regex JumpLabel = new(@"(?:SHORT\s+)?(?<label>G_M\w+)$", RegexOptions.Compiled);
    private static readonly Regex TotalBytes = new(@"^; Total bytes of code (?<n>\d+)", RegexOptions.Compiled);
    private static readonly Regex SimdMath = new(
        @"^v?(?:padd|psub|pmul|pcmp|pmax|pmin|pand|por|pshuf|pbroadcast|broadcast|perm|ptest|pmovmsk|movmsk|(?:add|sub|mul|div|max|min|sqrt)p[sd])",
        RegexOptions.Compiled);

    public static List<AsmMethod> Parse(string text)
    {
        var result = new List<AsmMethod>();
        var lines = text.Replace("\r", "").Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            if (!lines[i].StartsWith(ListingPrefix)) { i++; continue; }
            int start = i++;
            while (i < lines.Length && !lines[i].StartsWith(ListingPrefix)) i++;
            result.Add(ParseMethod(lines[start..i]));
        }
        return result;
    }

    private static AsmMethod ParseMethod(string[] raw)
    {
        // 見出し： "Program:<<Main>$>g__Sum|0_0(int[],int):long (FullOpts)"
        var head = raw[0][ListingPrefix.Length..].Trim();
        string tier = "";
        if (head.EndsWith(')'))
        {
            int open = head.LastIndexOf(" (", StringComparison.Ordinal);
            if (open > 0)
            {
                tier = head[(open + 2)..^1];
                head = head[..open];
            }
        }
        int paren = head.IndexOf('(');
        var namepart = paren >= 0 ? head[..paren] : head;
        int colon = TypeMethodColon(namepart);
        string typeName = colon >= 0 ? namepart[..colon] : "";
        string methodName = colon >= 0 ? namepart[(colon + 1)..] : namepart;

        var lines = new List<AsmLine>();
        int bytes = 0;
        string? inlines = null;
        var labelLines = new Dictionary<string, int>();
        foreach (var r in raw.Reverse().SkipWhile(string.IsNullOrWhiteSpace).Reverse())
        {
            var line = r.TrimEnd();
            if (line.Length == 0)
            {
                lines.Add(new AsmLine("", AsmKind.Blank));
                continue;
            }
            if (line.StartsWith(';'))
            {
                if (TotalBytes.Match(line) is { Success: true } tb) bytes = int.Parse(tb.Groups["n"].Value);
                if (line.Contains("inlinees")) inlines = line.TrimStart(';', ' ');
                lines.Add(new AsmLine(line, AsmKind.Comment, Comment: line));
                continue;
            }
            if (LabelLine.Match(line) is { Success: true } lm)
            {
                labelLines[lm.Groups["label"].Value] = lines.Count;
                lines.Add(new AsmLine(line, AsmKind.Label, Label: lm.Groups["label"].Value,
                    Comment: lm.Groups["rest"].Success ? ";; " + lm.Groups["rest"].Value : null));
                continue;
            }
            if (InstructionLine.Match(line) is { Success: true } im)
            {
                var mn = im.Groups["mn"].Value;
                var ops = im.Groups["ops"].Success ? im.Groups["ops"].Value : "";
                string? comment = null;
                int semi = ops.IndexOf(';');
                if (semi >= 0)
                {
                    comment = ops[semi..];
                    ops = ops[..semi].TrimEnd();
                }
                string? jump = mn.StartsWith('j') && JumpLabel.Match(ops) is { Success: true } jl ? jl.Groups["label"].Value : null;
                string? helper = HelperName.Match(ops) is { Success: true } hm ? hm.Value : null;
                var (callee, indirect) = mn == "call" && helper is null ? ParseCallee(ops) : (null, false);
                lines.Add(new AsmLine(line, AsmKind.Instruction, Mnemonic: mn, Operands: ops, Comment: comment,
                    JumpTarget: jump, Helper: helper, Callee: callee, Indirect: indirect));
                continue;
            }
            lines.Add(new AsmLine(line, AsmKind.Comment, Comment: line));
        }

        // 境界チェック：IndexOutOfRangeException を投げるヘルパーを呼ぶブロックへ飛ぶ箇所を数える
        var rangeFail = new HashSet<string>();
        string? currentLabel = null;
        foreach (var l in lines)
        {
            if (l.Kind == AsmKind.Label) currentLabel = l.Label;
            else if (l.Helper == "CORINFO_HELP_RNGCHKFAIL" && currentLabel is not null) rangeFail.Add(currentLabel);
        }
        int bounds = lines.Count(l => l.JumpTarget is { } t && rangeFail.Contains(t));
        if (bounds == 0) bounds = lines.Count(l => l.Helper == "CORINFO_HELP_RNGCHKFAIL");

        // ループ：前（上）のラベルへ戻るジャンプ。ただし、戻った先からこのジャンプまでのあいだに ret や int3（例外で抜ける）が
        // あるものは、ループの出口のブロックへ飛んでいるだけ（JIT は出口を途中に置くことがある）なので数えない
        var loopJumps = new HashSet<int>();
        for (int k = 0; k < lines.Count; k++)
        {
            if (lines[k].JumpTarget is not { } t || !labelLines.TryGetValue(t, out var at) || at > k) continue;
            if (lines.Skip(at).Take(k - at).Any(l => l.Mnemonic is "ret" or "int3")) continue;
            loopJumps.Add(k);
        }

        return new AsmMethod(
            head, typeName, methodName, DisplayName(typeName, methodName), tier, bytes, lines,
            BoundsChecks: bounds,
            Allocations: lines.Count(l => l.Helper is { } h && IsAllocation(h)),
            Calls: lines.Count(l => l.Callee is not null),
            Loops: loopJumps.Count,
            // まとめて計算する命令だけを数える（関数の最初でローカル変数を 0 で埋める vmovdqu や vxorps は数えない）
            Simd: lines.Any(l => l.Mnemonic is { } m && SimdMath.IsMatch(m)),
            Inlines: inlines)
        {
            LoopJumps = loopJumps,
            RangeFailLabels = rangeFail,
            LabelLines = labelLines,
        };

        // 型の名前と、メソッドの名前の区切りの ':'（型の名前の中の [] や <> の中は飛ばす）
        static int TypeMethodColon(string s)
        {
            int depth = 0;
            for (int k = 0; k < s.Length; k++)
            {
                switch (s[k])
                {
                    case '[' or '<': depth++; break;
                    case ']' or '>': depth--; break;
                    case ':' when depth == 0: return k;
                }
            }
            return -1;
        }
    }

    /// <summary>
    /// call の後ろから、呼び先のメソッドを読む。形は 3 通り：
    /// "[Ns.Box`1[int]:Get():int:this]"（直接。名前の中にも [] がある）、
    /// "[rax+0x20]Animal:Speak():System.String:this"（virtual：番地をメモリから読む。後ろに呼び先の名前）、"rax"（番地だけ）。
    /// </summary>
    private static (string? Callee, bool Indirect) ParseCallee(string ops)
    {
        var text = ops.Replace("qword ptr ", "").Trim();
        if (text.Length == 0) return (null, false);
        if (text[0] != '[') return (text, true);
        // 最初の [ に対応する ] を探す（名前の中の Box`1[int] や String[] を飛ばす）
        int depth = 0, close = -1;
        for (int k = 0; k < text.Length && close < 0; k++)
        {
            if (text[k] == '[') depth++;
            else if (text[k] == ']' && --depth == 0) close = k;
        }
        if (close < 0) return (text, false);
        var inside = text[1..close];
        var after = text[(close + 1)..].Trim();
        if (after.Length > 0) return (after, true);
        return inside.Contains(':') ? (inside, false) : (text, true);
    }

    public static bool IsAllocation(string helper) =>
        helper.StartsWith("CORINFO_HELP_NEW") || helper == "CORINFO_HELP_BOX" || helper.StartsWith("CORINFO_HELP_BOX_");

    // ================= 人向けの名前 =================

    private static readonly Regex LocalFunction = new(@"g__(?<name>[^|]+)\|", RegexOptions.Compiled);
    private static readonly Regex Lambda = new(@"^<(?<outer><Main>\$|[^>]*)>b__", RegexOptions.Compiled);
    private static readonly Regex StateMachine = new(@"<(?<name><Main>\$|[^>]+)>d__\d+", RegexOptions.Compiled);

    /// <summary>"Program" + "&lt;&lt;Main&gt;$&gt;g__Sum|0_0" → "Sum（ローカル関数）" のような、人が読める名前。</summary>
    public static string DisplayName(string typeName, string methodName)
    {
        var outer = ShortTypeName(typeName);

        if (StateMachine.Match(typeName) is { Success: true } sm)
        {
            var smName = sm.Groups["name"].Value;
            var owner = smName == "<Main>$" ? "トップレベル" : $"{outer}.{smName}";
            return $"{owner}（yield / async の中身：{methodName}）";
        }
        if (LocalFunction.Match(methodName) is { Success: true } lf)
            return $"{lf.Groups["name"].Value}（ローカル関数）";
        if (Lambda.Match(methodName) is { Success: true } la)
            return $"ラムダ（{(la.Groups["outer"].Value == "<Main>$" ? "トップレベル" : la.Groups["outer"].Value)} の中）";
        if (methodName == "<Main>$") return "トップレベルのコード（Main）";
        if (methodName == ".ctor") return $"{outer} のコンストラクタ";
        if (methodName == ".cctor") return $"{outer} の static コンストラクタ";
        if (methodName.StartsWith("get_")) return $"{outer}.{methodName[4..]}（プロパティの get）";
        if (methodName.StartsWith("set_")) return $"{outer}.{methodName[4..]}（プロパティの set）";
        return $"{outer}.{methodName}";
    }

    /// <summary>
    /// JIT の型の名前から、コードに書いた型の名前を取り出す：
    /// "Ns.Box`1[int]" → "Box"、"Outer+Inner" → "Inner"、"Program+&lt;&gt;c" → "Program"（コンパイラが作った型は外の型）。
    /// </summary>
    public static string ShortTypeName(string typeName)
    {
        int bracket = typeName.IndexOf('[');
        var name = bracket >= 0 ? typeName[..bracket] : typeName;
        var outer = name.Split('.', '+').LastOrDefault(p => p.Length > 0 && !p.StartsWith('<')) ?? name;
        int tick = outer.IndexOf('`');
        return tick >= 0 ? outer[..tick] : outer;
    }

    /// <summary>元のコードで探すときの名前（null ならトップレベルのコード）。</summary>
    public static string? SourceName(AsmMethod m)
    {
        if (StateMachine.Match(m.TypeName) is { Success: true } sm)
            return sm.Groups["name"].Value == "<Main>$" ? null : sm.Groups["name"].Value;
        if (LocalFunction.Match(m.MethodName) is { Success: true } lf) return lf.Groups["name"].Value;
        if (Lambda.Match(m.MethodName) is { Success: true } la) return la.Groups["outer"].Value == "<Main>$" ? null : la.Groups["outer"].Value;
        if (m.MethodName == "<Main>$") return null;
        if (m.MethodName.StartsWith("get_") || m.MethodName.StartsWith("set_")) return m.MethodName[4..];
        return m.MethodName;
    }

    /// <summary>Tier の説明。</summary>
    public static string TierLabel(string tier) => tier switch
    {
        "FullOpts" => "最適化あり",
        "MinOpts" => "最適化なし",
        "Tier0" => "Tier0：手早く作った版",
        "Instrumented Tier0" => "Tier0＋計測：よく通る道を数える版",
        "Tier1" => "Tier1：よく呼ばれたので最適化した版",
        "Tier1-OSR" => "Tier1-OSR：ループの途中で最適化した版に乗り換え",
        "Instrumented Tier1" => "Tier1＋計測",
        _ => tier,
    };
}
