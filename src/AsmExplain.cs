using System.Text.RegularExpressions;

namespace HotaruCodeViz;

/// <summary>🔩 JIT タブの説明の箱：x64 の命令と、JIT ヘルパー（CORINFO_HELP_…）を日本語で説明する。</summary>
public static class AsmExplain
{
    private static readonly Dictionary<string, string> Mnemonics = new()
    {
        ["mov"] = "コピーする（右から左へ）。「mov eax, ecx」は eax ← ecx。[ ] で囲んだものはメモリ（その番地の中身）",
        ["movsxd"] = "符号を保ったまま 32 ビット → 64 ビットに広げてコピーする（int を long や配列の添字にするとき）",
        ["movsx"] = "符号を保ったまま広げてコピーする（sbyte / short → int など）",
        ["movzx"] = "上を 0 で埋めて広げてコピーする（byte / char / bool → int など）",
        ["lea"] = "アドレスの計算だけをする（メモリは読まない）。「lea r8d, [rcx+rcx]」は r8d ← rcx×2。足し算と掛け算（×2・×4・×8）を 1 命令でやる小技によく使う",
        ["add"] = "足し算（左 ← 左＋右）",
        ["sub"] = "引き算（左 ← 左－右）。関数の最初の「sub rsp, N」は、スタックに N バイトの場所を作る",
        ["inc"] = "1 足す（i++）",
        ["dec"] = "1 引く。結果が 0 になったかを次の jne などで見る（ループを 0 に向かって数える最適化）",
        ["imul"] = "符号つきの掛け算",
        ["mul"] = "符号なしの掛け算",
        ["idiv"] = "符号つきの割り算。商が eax、余りが edx に入る。とても遅い命令（数十サイクル）なので、JIT は定数での割り算を掛け算とシフトに置き換える",
        ["div"] = "符号なしの割り算（商が eax、余りが edx）",
        ["cdq"] = "eax の符号を edx に広げる（idiv の前の準備）",
        ["cdqe"] = "eax の符号を保ったまま rax に広げる",
        ["cqo"] = "rax の符号を rdx に広げる（64 ビットの idiv の前の準備）",
        ["neg"] = "符号を反転する（-x）",
        ["not"] = "ビットを全部反転する（~x）",
        ["and"] = "ビットごとの AND（&）",
        ["or"] = "ビットごとの OR（|）",
        ["xor"] = "ビットごとの XOR（^）。「xor eax, eax」は eax を 0 にする定番（mov eax, 0 より命令が短い）",
        ["shl"] = "左シフト（<<）。2 の累乗を掛けるのと同じ",
        ["sal"] = "左シフト（<<）",
        ["shr"] = "右シフト（符号なし、>>>）",
        ["sar"] = "右シフト（符号つき、>>）。2 の累乗で割るのに使う",
        ["rol"] = "左回転（あふれたビットが右から戻る）",
        ["ror"] = "右回転",
        ["shlx"] = "左シフト（BMI2 の新しい命令。フラグを変えない）",
        ["sarx"] = "符号つき右シフト（BMI2）",
        ["shrx"] = "符号なし右シフト（BMI2）",
        ["cmp"] = "比べる（引き算をして、結果は捨ててフラグだけ残す）。次の j○○ や set○○ がそのフラグを見る",
        ["test"] = "AND をして、結果は捨ててフラグだけ残す。「test rax, rax」は rax が 0（null）かを調べる定番",
        ["jmp"] = "必ず飛ぶ",
        ["je"] = "等しければ（== 0 なら）飛ぶ",
        ["jz"] = "0 なら飛ぶ",
        ["jne"] = "等しくなければ（!= 0 なら）飛ぶ",
        ["jnz"] = "0 でなければ飛ぶ",
        ["jl"] = "小さければ飛ぶ（符号つき <）",
        ["jle"] = "以下なら飛ぶ（符号つき <=）",
        ["jg"] = "大きければ飛ぶ（符号つき >）",
        ["jge"] = "以上なら飛ぶ（符号つき >=）",
        ["jb"] = "小さければ飛ぶ（符号なし <）",
        ["jbe"] = "以下なら飛ぶ（符号なし <=）",
        ["ja"] = "大きければ飛ぶ（符号なし >）",
        ["jae"] = "以上なら飛ぶ（符号なし >=）。境界チェックの定番：添字を符号なしで比べると、負の添字はとても大きな数になるので、「i < 0 または i >= Length」を 1 回の比較で調べられる",
        ["js"] = "結果が負なら飛ぶ",
        ["jns"] = "結果が負でなければ飛ぶ",
        ["jo"] = "オーバーフローしたら飛ぶ（checked の計算）",
        ["jp"] = "パリティフラグが立っていたら飛ぶ（double の比較で NaN を見分けるのに使う）",
        ["jnp"] = "パリティフラグが立っていなければ飛ぶ（double の比較で NaN でないとき）",
        ["call"] = "メソッドを呼ぶ。Windows x64 の約束では、引数は rcx, rdx, r8, r9 の順（小数は xmm0〜3）、戻り値は rax（小数は xmm0）",
        ["ret"] = "呼んだところへ戻る（戻り値は rax か xmm0）",
        ["push"] = "スタックに積む（関数の最初で、使うレジスタの元の値を取っておく）",
        ["pop"] = "スタックから降ろす（関数の最後で、取っておいた値を戻す）",
        ["nop"] = "何もしない（デバッガーや、呼び出しの後ろの位置合わせのための詰め物）",
        ["int3"] = "ここに来たら止まる印。直前の call が例外を投げて戻ってこないので、ここには来ないはず",
        ["align"] = "命令ではなく、ループの先頭を 32 バイトの境目にそろえるための詰め物（CPU が命令を読み込むのが速くなる）",
        ["cmov"] = "条件つきコピー：条件が成り立つときだけコピーする。分岐（ジャンプ）をなくして、分岐予測の外れを避ける",
        ["set"] = "条件が成り立てば 1、成り立たなければ 0 にする（bool を作る）",
        ["xchg"] = "2 つを入れ替える",
        ["cmpxchg"] = "比べて同じなら入れ替える（lock と一緒に使うと Interlocked.CompareExchange）",
        ["lock"] = "次の命令を、ほかのスレッドから割り込まれずに行う（Interlocked）",
        ["bt"] = "ビットを 1 つ調べる",
        ["popcnt"] = "1 のビットの数を数える（BitOperations.PopCount）",
        ["lzcnt"] = "上から 0 が何個続くか数える（BitOperations.LeadingZeroCount / Log2）",
        ["tzcnt"] = "下から 0 が何個続くか数える（BitOperations.TrailingZeroCount）",
        ["bsr"] = "いちばん上の 1 のビットの位置",
        ["bsf"] = "いちばん下の 1 のビットの位置",
        ["movss"] = "float をコピーする",
        ["movsd"] = "double をコピーする",
        ["addsd"] = "double の足し算",
        ["subsd"] = "double の引き算",
        ["mulsd"] = "double の掛け算",
        ["divsd"] = "double の割り算",
        ["sqrtsd"] = "double の平方根（Math.Sqrt が 1 命令になる）",
        ["ucomisd"] = "double を比べる（NaN のときはパリティフラグが立つ）",
        ["cvtsi2sd"] = "整数 → double",
        ["cvttsd2si"] = "double → 整数（小数点以下を切り捨て）",
        ["movaps"] = "xmm レジスタを丸ごとコピーする",
        ["movups"] = "16 バイトをまとめてコピーする",
        ["movdqu"] = "16 バイトをまとめてコピーする",
        ["movdqa"] = "16 バイトをまとめてコピーする（番地が 16 の倍数のとき）",
        ["xorps"] = "xmm レジスタの XOR。自分自身との XOR で 0 にする定番（ローカル変数を 0 で埋める準備）",
        ["paddd"] = "SIMD：int を 4 個（ymm なら 8 個）まとめて足す",
        ["vzeroupper"] = "AVX のレジスタの上半分を 0 にする（古い SSE 命令と混ぜたときに遅くならないように）",
    };

    private static readonly (string Prefix, string Text)[] Helpers =
    [
        ("CORINFO_HELP_RNGCHKFAIL", "境界チェックに失敗したとき（添字が配列の外）に IndexOutOfRangeException を投げるヘルパー。ここへ飛ぶジャンプの数が、残っている境界チェックの数"),
        ("CORINFO_HELP_OVERFLOW", "checked の計算がオーバーフローしたときに OverflowException を投げるヘルパー"),
        ("CORINFO_HELP_THROWDIVZERO", "0 で割ったときに DivideByZeroException を投げるヘルパー"),
        ("CORINFO_HELP_THROW", "例外を投げるヘルパー（throw）"),
        ("CORINFO_HELP_NEWARR", "配列を作る（new T[n]）。ヒープへの割り当て"),
        ("CORINFO_HELP_NEWSFAST", "オブジェクトを作る（new）。ヒープへの割り当て。速い道（ふつうはスレッドごとの割り当て領域をずらすだけ）"),
        ("CORINFO_HELP_NEW", "オブジェクトを作る（new）。ヒープへの割り当て"),
        ("CORINFO_HELP_BOX", "ボックス化：値型（int など）を object として扱うために、ヒープに箱を作ってコピーする。ループの中にあると遅くなる原因"),
        ("CORINFO_HELP_UNBOX", "ボックス化の逆：object から値型を取り出す"),
        ("CORINFO_HELP_ASSIGN_REF", "ライトバリア：参照をヒープのフィールドや配列に書き込むとき、GC に「古い世代から若い世代への参照ができたかも」と知らせる"),
        ("CORINFO_HELP_CHECKED_ASSIGN_REF", "ライトバリア（書き込み先がヒープか分からないとき）：GC に参照の書き込みを知らせる"),
        ("CORINFO_HELP_BULK_WRITEBARRIER", "ライトバリア（まとめて）：参照を含む構造体をコピーしたことを GC に知らせる"),
        ("CORINFO_HELP_ARRADDR_ST", "参照の配列への書き込み：配列の型と入れる値の型が合うか調べる（配列の共変性のため）"),
        ("CORINFO_HELP_STELEM_REF", "参照の配列への書き込み：配列の型と入れる値の型が合うか調べる（配列の共変性のため）"),
        ("CORINFO_HELP_LDELEMA_REF", "参照の配列の要素の場所を取る（ref a[i]）。型を調べる"),
        ("CORINFO_HELP_CHKCAST", "キャスト（(T)x）できるか調べる。できなければ InvalidCastException"),
        ("CORINFO_HELP_ISINSTANCEOF", "is / as：その型か調べる"),
        ("CORINFO_HELP_GETSHARED", "static フィールドの場所を取る（static コンストラクタがまだなら先に動かす）"),
        ("CORINFO_HELP_GET_GCSTATIC", "static フィールドの場所を取る"),
        ("CORINFO_HELP_GET_NONGCSTATIC", "static フィールドの場所を取る"),
        ("CORINFO_HELP_STRCNS", "文字列リテラルを取る（初めてのときに作る）"),
        ("CORINFO_HELP_POLL_GC", "GC が待っていたら、ここで止まって GC に順番を譲る"),
        ("CORINFO_HELP_PATCHPOINT", "OSR の乗り換え地点：Tier0 のループを何度も回ったら、ここから最適化した版（Tier1-OSR）に乗り換える"),
        ("CORINFO_HELP_PARTIAL_COMPILATION_PATCHPOINT", "OSR の乗り換え地点（めったに通らない道）"),
        ("CORINFO_HELP_COUNTPROFILE", "PGO の計測：ここを何回通ったか数える（あとで Tier1 の最適化に使う）"),
        ("CORINFO_HELP_CLASSPROFILE", "PGO の計測：interface や virtual の呼び出しで、実際にどの型が来たか記録する（あとで「たぶんこの型」と決め打ちして速くする）"),
        ("CORINFO_HELP_METHODPROFILE", "PGO の計測：デリゲートの呼び出しで、実際にどのメソッドが来たか記録する"),
        ("CORINFO_HELP_VIRTUAL_FUNC_PTR", "virtual メソッドの番地を探す"),
        ("CORINFO_HELP_DBLREM", "double の余り（%）。CPU に命令がないのでヘルパーで計算する"),
        ("CORINFO_HELP_DBL2", "double → 整数の変換"),
        ("CORINFO_HELP_MEMSET", "メモリを 0 などで埋める（大きな構造体や stackalloc）"),
        ("CORINFO_HELP_MEMCPY", "メモリをコピーする"),
        ("CORINFO_HELP_STACK_PROBE", "大きなスタックを使う前に、スタックが足りるか 1 ページずつ触って確かめる"),
        ("CORINFO_HELP_", "JIT ヘルパー：JIT が機械語で直接書くには長い処理を、ランタイムの関数に任せている"),
    ];

    // rsp / rbp からの距離はスタック（ローカル変数）なので、配列とは見なさない
    private static readonly Regex ArrayLength = new(@"\[(?!rsp|rbp)\w+\+0x0?8\]", RegexOptions.Compiled);
    private static readonly Regex ArrayElement = new(@"\[(?!rsp|rbp)\w+\+(?:\d\*)?\w+\+0x10\]", RegexOptions.Compiled);
    private static readonly Regex Register = new(@"\b(?:r(?:[abcd]x|[sd]i|[sb]p|8|9|1[0-5])[dwb]?|e(?:[abcd]x|[sd]i|[sb]p)|[abcd][lh]|[xyz]mm\d+)\b", RegexOptions.Compiled);

    /// <summary>1 行の説明。method は境界チェックの場所などを知るため。</summary>
    public static string Explain(AsmLine line, AsmMethod method, int index)
    {
        switch (line.Kind)
        {
            case AsmKind.Blank:
                return "";
            case AsmKind.Label:
                var from = method.Lines.Select((l, i) => (l, i)).Where(x => x.l.JumpTarget == line.Label).ToList();
                var text = $"ラベル {line.Label}：ここから「ブロック」（IG = instruction group）。途中で分かれず、上から下へまとめて実行する命令の並び。";
                if (method.RangeFailLabels.Contains(line.Label!))
                    text += "\nこのブロックは境界チェックに失敗したとき（IndexOutOfRangeException）の行き先です。ふつうは通らないので、JIT は最後のほうに置きます。";
                if (from.Count > 0)
                    text += $"\nここへ飛んでくるジャンプ：{from.Count} 箇所" + (from.Any(x => x.i > index) ? "（下から戻ってくるものがある＝ループの先頭）" : "");
                return text;
            case AsmKind.Comment:
                return ExplainComment(line.Text);
        }

        var mn = line.Mnemonic!;
        var parts = new List<string>();
        var name = mn;
        if (!Mnemonics.TryGetValue(name, out var desc) && name.Length > 1 && name[0] == 'v' && Mnemonics.TryGetValue(name[1..], out desc))
            desc = "（AVX 版）" + desc;
        if (desc is null && mn.StartsWith("cmov")) desc = Mnemonics["cmov"];
        if (desc is null && mn.StartsWith("set")) desc = Mnemonics["set"];
        if (desc is null && mn.StartsWith('v')) desc = "SIMD（AVX）の命令：xmm（16 バイト）・ymm（32 バイト）・zmm（64 バイト）のレジスタで、複数の値をまとめて計算する";
        if (desc is null && mn.StartsWith('j')) desc = "条件つきジャンプ：直前の cmp / test のフラグを見て飛ぶ";
        parts.Add($"{mn}：{desc ?? "（説明はまだありません）"}");

        if (line.JumpTarget is { } target && method.LabelLines.TryGetValue(target, out var at))
        {
            if (method.RangeFailLabels.Contains(target))
                parts.Add($"🚧 飛び先 {target} は境界チェックの失敗（IndexOutOfRangeException）。つまりこの行が配列の境界チェックです。");
            else if (method.LoopJumps.Contains(index))
                parts.Add($"↩ 上の {target} へ戻るジャンプ＝ループ。");
            else if (at < index)
                parts.Add($"→ 上の {target} へ（ループの出口のブロックが途中に置かれている）。");
            else
                parts.Add($"→ {target} へ。");
        }
        if (line.Helper is { } helper)
            parts.Add("🛠 " + Helpers.First(h => helper.StartsWith(h.Prefix)).Text);
        if (line.Callee is { } callee)
        {
            bool self = callee.StartsWith($"{method.TypeName}:{method.MethodName}(", StringComparison.Ordinal);
            parts.Add(line.Indirect
                ? $"📞 {callee} を、番地を読んでから呼ぶ（virtual / interface / デリゲートの呼び出し。実行するまでどのメソッドか決まらないので、インライン化できない）。"
                : $"📞 {callee} を呼ぶ" + (self ? "（自分自身＝再帰）" : "") + "。ここで呼んでいる＝インライン化されなかった（呼び出しの手間が残る）。");
        }

        var ops = line.Operands ?? "";
        if (ArrayLength.IsMatch(ops) && mn is "cmp" or "mov")
            parts.Add("💡 [配列+0x08] は、たぶん配列や文字列の長さ（Length）。64 ビットでは、オブジェクトの先頭 8 バイトが型の情報（MethodTable）で、その次に長さがある。");
        if (ArrayElement.IsMatch(ops))
            parts.Add("💡 [配列+添字×サイズ+0x10] は、たぶん配列の要素 a[i]。要素は先頭から 16 バイト目（型の情報 8 バイト＋長さ 8 バイトの後ろ）から並ぶ。");
        if (mn == "lea" && ops.Contains("+0x10]"))
            parts.Add("💡 +0x10 は配列の最初の要素の場所。ループの前に先頭の番地を計算して、ポインターをずらしながら回す形にしたのかもしれません。");
        if (mn == "xor" && ops.Split(',') is [var a, var b] && a.Trim() == b.Trim())
            parts.Add($"💡 {a.Trim()} を 0 にしています。");
        if (line.Callee is null && Register.Matches(ops).Select(m => m.Value).Distinct().ToList() is { Count: > 0 } regs)
            parts.Add("レジスタ：" + string.Join("、", regs.Select(RegisterNote)));
        return string.Join("\n", parts);
    }

    private static string RegisterNote(string reg)
    {
        string size = reg switch
        {
            ['x', 'm', 'm', ..] => "16 バイト",
            ['y', 'm', 'm', ..] => "32 バイト",
            ['z', 'm', 'm', ..] => "64 バイト",
            ['r', ..] when reg.EndsWith('d') => "32 ビット",
            ['r', ..] when reg.EndsWith('w') => "16 ビット",
            ['r', ..] when reg.EndsWith('b') => "8 ビット",
            ['r', ..] => "64 ビット",
            ['e', ..] => "32 ビット",
            _ => "8 ビット",
        };
        var role = reg switch
        {
            "rcx" or "ecx" => "・1 番目の引数",
            "rdx" or "edx" => "・2 番目の引数",
            "r8" or "r8d" => "・3 番目の引数",
            "r9" or "r9d" => "・4 番目の引数",
            "rax" or "eax" => "・戻り値",
            "xmm0" => "・小数の引数や戻り値",
            "rsp" => "・スタックの先頭",
            "rbp" => "・フレームの基準",
            _ => "",
        };
        return $"{reg}（{size}{role}）";
    }

    private static string ExplainComment(string text)
    {
        var t = text.TrimStart(';', ' ');
        if (t.StartsWith("Assembly listing")) return "このメソッドの機械語の始まり。かっこの中は、どの段階の JIT で作ったか。";
        if (t.StartsWith("Emitting")) return "どの CPU 向けに作ったか。VEX / EVEX は AVX / AVX-512 の命令が使えるということ（あなたの CPU に合わせて作る）。";
        if (t.Contains("inlinees")) return "インライン化：小さなメソッドの中身を、呼ぶ側に直接埋め込んだ数。呼び出しの手間がなくなり、その先の最適化（境界チェックの削除など）もしやすくなる。";
        if (t.StartsWith("Total bytes")) return "このメソッドの機械語の大きさ。最適化ありとなしで比べてみてください。";
        if (t.Contains("PGO")) return "PGO（プロファイルに基づく最適化）：Tier0 で「よく通る道」や「実際に来た型」を数えておいて、Tier1 で使う。";
        if (t.Contains("rsp based frame") || t.Contains("rbp based frame")) return "ローカル変数を、rsp（スタックの先頭）か rbp（フレームの基準）からの距離で指す。";
        if (t.Contains("interruptible")) return "GC がこのメソッドを途中で止められる場所の決め方。";
        if (t.StartsWith("Tier") || t.Contains("optimized") || t.Contains("MinOpts") || t.Contains("FullOpts")) return "どの段階・どの最適化で作ったか。";
        return "JIT が付けたコメント。";
    }
}
