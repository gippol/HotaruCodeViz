using System.Globalization;
using System.Numerics;
using System.Reflection.Emit;

namespace HotaruCodeViz;

/// <summary>評価スタックの値 1 つ。Text は「何の値か」（sum、a[i]、(sum + 1) など）、Value は予想した値（分からなければ null）。</summary>
public sealed record StackValue(string Text, string? Value, string Kind = "other")
{
    public string Display => Value is null || Value == Text ? Text : $"{Text} = {Value}";
}

/// <summary>1 命令を実行したあとの様子。</summary>
public sealed record IlStep(int Index, IReadOnlyList<StackValue> Stack, IReadOnlyList<StackValue> Popped,
    IReadOnlyList<StackValue> Pushed, string Explanation, string? Stored);

/// <summary>
/// IL 命令を 1 つずつ「頭の中で」実行して、評価スタックの動きを予想する（プログラムは実際には進めない）。
/// 値は、ローカル変数・引数・フィールドの今の値（変数ウォッチ）と定数から計算できるものだけ出す。
/// 分岐はたどらず、命令を上から順に見ていく（1 つの文の中の IL を見るためのもの）。
/// </summary>
public static class IlSimulator
{
    /// <param name="valueOf">名前 → 今の値（変数ウォッチの文字列）。分からなければ null</param>
    public static List<IlStep> Run(IlMethod method, IReadOnlyList<int> indices, Func<string, string?> valueOf)
    {
        var steps = new List<IlStep>();
        var stack = new List<StackValue>();
        var assigned = new Dictionary<string, StackValue>(); // この文の中で書き換えた変数（あとで読むときに使う）

        // key は「この文の中で書き換えた値」を覚えるための名前（ローカル変数・引数は名前、フィールドは 持ち主.名前）。
        // watchName は変数ウォッチで探す名前（ウォッチにない・別の変数と区別できないなら null）
        StackValue Load(string text, string key, string type, string? watchName)
        {
            if (assigned.TryGetValue(key, out var v)) return v with { Text = text, Kind = KindOf(type) };
            return new StackValue(text, watchName is null ? null : valueOf(watchName), KindOf(type));
        }

        // フィールドの名前がローカル変数・引数と同じなら、変数ウォッチの値がどちらのものか分からない
        bool Shadowed(string field) => method.LocalNames.Contains(field) || method.ArgNames.Contains(field);

        foreach (int index in indices)
        {
            var ins = method.Instructions[index];
            var name = ins.Op.Name!;
            var popped = new List<StackValue>();
            var pushed = new List<StackValue>();
            string? stored = null;
            string explanation;

            StackValue Pop()
            {
                if (stack.Count == 0) return new StackValue("?", null);
                var v = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                popped.Insert(0, v);
                return v;
            }
            void Push(StackValue v)
            {
                stack.Add(v);
                pushed.Add(v);
            }

            if (name == "nop")
                explanation = "何もしない（デバッグ用に、ブレークポイントを置ける場所を作っている）";
            else if (name.StartsWith("ldc."))
            {
                var kind = name.StartsWith("ldc.i4") ? "int32" : name.StartsWith("ldc.i8") ? "int64" : name == "ldc.r4" ? "float32" : "float";
                var text = ins.IntOperand?.ToString(CultureInfo.InvariantCulture)
                           ?? (name == "ldc.r4" ? ins.OperandText : ins.FloatOperand?.ToString("R", CultureInfo.InvariantCulture)) ?? "?";
                Push(new StackValue(text, text, kind));
                explanation = $"定数 {text} を積む";
            }
            else if (name == "ldnull")
            {
                Push(new StackValue("null", "null"));
                explanation = "null を積む";
            }
            else if (name == "ldstr")
            {
                Push(new StackValue(ins.OperandText, ins.OperandText));
                explanation = $"文字列 {ins.OperandText} を積む（文字列はヒープにあるので、積むのはその参照）";
            }
            else if (name.StartsWith("ldloca"))
            {
                var local = method.LocalName(ins.VarIndex ?? 0);
                Push(new StackValue("&" + local, null, "ref"));
                explanation = $"ローカル変数 {local} の「場所（アドレス）」を積む（struct のメソッドを呼ぶときや ref で渡すとき）";
            }
            else if (name.StartsWith("ldloc"))
            {
                int i = ins.VarIndex ?? 0;
                var local = method.LocalName(i);
                var v = Load(local, local, i < method.LocalTypes.Length ? method.LocalTypes[i] : "", local);
                Push(v);
                explanation = $"ローカル変数 {i} 番（{v.Text}）の値を積む";
            }
            else if (name.StartsWith("stloc"))
            {
                int i = ins.VarIndex ?? 0;
                var local = method.LocalName(i);
                var v = Pop();
                assigned[local] = v;
                stored = $"{local} ← {v.Value ?? v.Text}";
                explanation = $"いちばん上の値（{v.Display}）を降ろして、ローカル変数 {i} 番（{local}）に入れる";
            }
            else if (name.StartsWith("ldarga"))
            {
                var arg = method.ArgName(ins.VarIndex ?? 0);
                Push(new StackValue("&" + arg, null, "ref"));
                explanation = $"引数 {arg} の「場所（アドレス）」を積む";
            }
            else if (name.StartsWith("ldarg"))
            {
                int i = ins.VarIndex ?? 0;
                var argName = method.ArgName(i);
                var v = argName == "this" ? new StackValue("this", null, "ref") : Load(argName, argName, i < method.ArgTypes.Length ? method.ArgTypes[i] : "", argName);
                Push(v);
                explanation = argName == "this" ? "this（このオブジェクトの参照）を積む" : $"引数 {i} 番（{argName}）の値を積む";
            }
            else if (name.StartsWith("starg"))
            {
                var arg = method.ArgName(ins.VarIndex ?? 0);
                var v = Pop();
                assigned[arg] = v;
                stored = $"{arg} ← {v.Value ?? v.Text}";
                explanation = $"いちばん上の値（{v.Display}）を降ろして、引数 {arg} に入れる";
            }
            else if (name == "dup")
            {
                var v = Pop();
                popped.Clear();
                stack.Add(v);
                Push(v);
                explanation = $"いちばん上の値（{v.Display}）をコピーして、もう 1 つ積む";
            }
            else if (name == "pop")
            {
                var v = Pop();
                explanation = $"いちばん上の値（{v.Display}）を捨てる（使わない戻り値など）";
            }
            else if (Binary(name) is { } bin)
            {
                var b = Pop();
                var a = Pop();
                var (value, kind) = Arith(bin.Op, a, b, name);
                Push(new StackValue($"({a.Text} {bin.Symbol} {b.Text})", value, kind));
                explanation = $"上の 2 つ（{a.Display} と {b.Display}）を降ろして、{bin.Word}結果を積む" +
                              (name.Contains(".un") ? "（符号なしとして計算）" : "") +
                              (name.Contains(".ovf") ? "（あふれたら OverflowException）" : "");
            }
            else if (name is "ceq" or "cgt" or "clt" or "cgt.un" or "clt.un")
            {
                var b = Pop();
                var a = Pop();
                string symbol = name[..3] switch { "ceq" => "==", "cgt" => ">", _ => "<" };
                string? value = Compare(symbol, a, b, name.EndsWith(".un"));
                Push(new StackValue($"({a.Text} {symbol} {b.Text})", value, "int32"));
                explanation = $"上の 2 つを降ろして比べ、{symbol} が成り立てば 1、そうでなければ 0 を積む（bool は 0 / 1 の int）";
            }
            else if (name is "neg" or "not")
            {
                var a = Pop();
                string? value = TryInt(a, out var x) ? Format(Wrap(name == "neg" ? -x : -x - 1, a.Kind), a.Kind)
                    : name == "neg" && TryDouble(a, out var dx) ? FormatFloat(-dx, a.Kind) : null;
                Push(new StackValue((name == "neg" ? "-" : "~") + a.Text, value, a.Kind));
                explanation = name == "neg" ? "いちばん上の値の符号を反転して積む" : "いちばん上の値のビットを反転して積む";
            }
            else if (name.StartsWith("conv."))
            {
                var a = Pop();
                var target = ConvTarget(name);
                string? value = Convert(a, target, name.Contains(".ovf"), name.EndsWith(".un"));
                Push(new StackValue($"({target}){a.Text}", value, KindOf(target)));
                explanation = $"いちばん上の値を {target} に変換して積む" + (name.Contains(".ovf") ? "（範囲外なら OverflowException）" : "");
            }
            else if (name is "br" or "br.s" or "leave" or "leave.s")
            {
                if (name.StartsWith("leave")) stack.Clear();
                explanation = $"{ins.OperandText} へ飛ぶ" + (name.StartsWith("leave") ? "（try / catch の外へ出る。スタックは空になる）" : "");
            }
            else if (name is "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s")
            {
                var a = Pop();
                bool whenTrue = name.StartsWith("brtrue");
                string? jumps = Truth(a) is { } t ? (t == whenTrue ? "→ 飛ぶ" : "→ 飛ばずに次へ") : null;
                explanation = $"いちばん上の値（{a.Display}）を降ろして、{(whenTrue ? "true（0 以外・null 以外）" : "false（0・null）")}なら {ins.OperandText} へ飛ぶ" +
                              (jumps is null ? "" : $"　{jumps}");
            }
            else if (CompareBranch(name) is { } cb)
            {
                var b = Pop();
                var a = Pop();
                string? result = Compare(cb, a, b, name.Contains(".un"));
                explanation = $"上の 2 つ（{a.Display} と {b.Display}）を降ろして、{a.Text} {cb} {b.Text} なら {ins.OperandText} へ飛ぶ" +
                              (result is null ? "" : result == "1" ? "　→ 飛ぶ" : "　→ 飛ばずに次へ");
            }
            else if (name == "switch")
            {
                var a = Pop();
                explanation = $"いちばん上の値（{a.Display}）を降ろして、0, 1, 2 … 番目の飛び先 {ins.OperandText} へ飛ぶ（範囲外なら次へ）";
            }
            else if (name == "ret")
            {
                if (method.ReturnsValue)
                {
                    var v = Pop();
                    explanation = $"いちばん上の値（{v.Display}）を戻り値にして、メソッドから戻る";
                }
                else explanation = "メソッドから戻る";
            }
            else if (name is "call" or "callvirt" or "newobj" && ins.Call is { } call)
            {
                int argCount = call.ParameterCount + (call.HasThis && name != "newobj" ? 1 : 0);
                var args = new List<StackValue>();
                for (int k = 0; k < argCount; k++) args.Insert(0, Pop());
                var plainArgs = (call.HasThis && name != "newobj" ? args.Skip(1) : args).ToList();
                // char の引数は、ldc.i4 の数（32 など）ではなく ' ' のように見せる
                var shownArgs = plainArgs.Select((a, k) =>
                    call.ParameterTypes is { } pt && k < pt.Count && pt[k] == "char" && a.Value == a.Text && TryInt(a, out var ch) && ch >= 32 && ch < 0xD800
                        ? $"'{(char)ch}'" : a.Text);
                string receiver = call.HasThis && name != "newobj" && args.Count > 0 ? args[0].Text.TrimStart('&') + "."
                    : !call.HasThis && call.Type != "" ? call.Type + "." : "";
                string text = name == "newobj" ? $"{call.Name}({string.Join(", ", shownArgs)})" : $"{receiver}{call.Name}({string.Join(", ", shownArgs)})";
                // struct のコンストラクター：call で、積んだ場所（&p）に作る（newobj ではない）
                if (name == "call" && call.Name.StartsWith("new ") && call.HasThis && args.Count > 0)
                {
                    var target = args[0].Text.TrimStart('&');
                    var created = $"{call.Name}({string.Join(", ", shownArgs)})";
                    assigned[target] = new StackValue(target, null);
                    stored = $"{target} ← {created}";
                    explanation = $"場所（{args[0].Text}）と引数 {argCount - 1} 個を降ろして、その場所に {created} を作る（struct のコンストラクター。ヒープには確保しない）";
                    steps.Add(new IlStep(index, stack.ToList(), popped, pushed, explanation, stored));
                    continue;
                }
                if (name == "newobj" || call.ReturnsValue) Push(new StackValue(text, null));
                explanation = (argCount == 0 ? "" : $"引数 {argCount} 個（{(call.HasThis && name != "newobj" ? "相手のオブジェクト＋" : "")}引数）を降ろして、") +
                              (name == "newobj" ? $"新しいオブジェクトを作り（{call.Text}）、その参照を積む"
                                  : $"{call.Text} を{(name == "callvirt" ? "呼ぶ（callvirt：null チェック付き・仮想呼び出し）" : "呼ぶ")}" +
                                    (call.ReturnsValue ? "。戻り値を積む" : "（戻り値なし）"));
            }
            else if (name is "ldfld" or "ldflda")
            {
                var obj = Pop();
                var field = ins.MemberName ?? "?";
                var shown = ShortField(obj.Text, field);
                // this のフィールドと、ラムダがつかんだ変数（クロージャのフィールド）だけ、変数ウォッチの値を使える。
                // ほかのオブジェクトのフィールド（other.x）は、同じ名前の変数があってもその値ではない
                bool own = IsImplicitOwner(obj.Text);
                var v = name == "ldfld"
                    ? Load(shown, FieldKey(obj.Text, field), ins.FieldType ?? "", own && !Shadowed(field) ? field : null)
                    : new StackValue("&" + shown, null, "ref");
                Push(v);
                explanation = $"オブジェクトの参照（{obj.Text}）を降ろして、そのフィールド {field} の{(name == "ldflda" ? "場所" : "値")}を積む";
            }
            else if (name is "ldsfld" or "ldsflda")
            {
                var field = ins.MemberName ?? "?";
                Push(name == "ldsfld"
                    ? Load(field, ins.OperandText, ins.FieldType ?? "", Shadowed(field) ? null : field)
                    : new StackValue("&" + field, null, "ref"));
                explanation = $"static フィールド {ins.OperandText} の{(name == "ldsflda" ? "場所" : "値")}を積む";
            }
            else if (name == "stfld")
            {
                var v = Pop();
                var obj = Pop();
                var field = ins.MemberName ?? "?";
                var shown = ShortField(obj.Text, field);
                assigned[FieldKey(obj.Text, field)] = v;
                stored = $"{shown} ← {v.Value ?? v.Text}";
                explanation = $"値（{v.Display}）とオブジェクトの参照（{obj.Text}）を降ろして、フィールド {field} に入れる";
            }
            else if (name == "stsfld")
            {
                var v = Pop();
                var field = ins.MemberName ?? "?";
                assigned[ins.OperandText] = v;
                stored = $"{field} ← {v.Value ?? v.Text}";
                explanation = $"値（{v.Display}）を降ろして、static フィールド {ins.OperandText} に入れる";
            }
            else if (name.StartsWith("ldelema"))
            {
                var i = Pop();
                var arr = Pop();
                Push(new StackValue($"&{arr.Text}[{i.Text}]", null, "ref"));
                explanation = $"配列（{arr.Text}）と添字（{i.Display}）を降ろして、その要素の「場所」を積む（+= などで読み書きするため）";
            }
            else if (name.StartsWith("ldelem"))
            {
                var i = Pop();
                var arr = Pop();
                string? value = TryInt(i, out var idx) ? ArrayItem(arr.Value, (long)BigInteger.Clamp(idx, long.MinValue, long.MaxValue)) : null;
                Push(new StackValue($"{arr.Text}[{i.Text}]", value, ElemKind(name)));
                explanation = $"配列（{arr.Text}）と添字（{i.Display}）を降ろして、その要素の値を積む（添字が範囲外なら IndexOutOfRangeException）";
            }
            else if (name.StartsWith("stelem"))
            {
                var v = Pop();
                var i = Pop();
                var arr = Pop();
                stored = $"{arr.Text}[{i.Value ?? i.Text}] ← {v.Value ?? v.Text}";
                explanation = $"値（{v.Display}）・添字（{i.Display}）・配列（{arr.Text}）を降ろして、その要素に入れる";
            }
            else if (name == "ldlen")
            {
                var arr = Pop();
                Push(new StackValue(arr.Text + ".Length", ArrayLength(arr.Value), "int32"));
                explanation = $"配列（{arr.Text}）を降ろして、その長さを積む";
            }
            else if (name == "newarr")
            {
                var n = Pop();
                Push(new StackValue($"new {ins.OperandText}[{n.Text}]", null));
                explanation = $"要素数（{n.Display}）を降ろして、{ins.OperandText} の配列を作り、その参照を積む";
            }
            else if (name is "box" or "unbox.any" or "castclass" or "isinst")
            {
                var a = Pop();
                var pushedVal = name switch
                {
                    "box" => a with { Text = $"(object){a.Text}", Kind = "other" },
                    "unbox.any" => new StackValue($"({ins.OperandText}){a.Text}", a.Value == "null" ? null : a.Value, KindOf(ins.OperandText)),
                    "castclass" => new StackValue($"({ins.OperandText}){a.Text}", a.Value == "null" ? "null" : null),
                    _ => new StackValue($"({a.Text} as {ins.OperandText})", a.Value == "null" ? "null" : null),
                };
                Push(pushedVal);
                explanation = name switch
                {
                    "box" => $"値（{a.Display}）をヒープの箱に入れて（ボックス化）、その参照を積む。ここでメモリを確保する",
                    "unbox.any" => $"箱から {ins.OperandText} の値を取り出して積む",
                    "castclass" => $"{ins.OperandText} に変換して積む（変換できなければ InvalidCastException）",
                    _ => $"{ins.OperandText} なら参照を、違えば null を積む（is / as）",
                };
            }
            else if (name is "initobj")
            {
                var a = Pop();
                stored = $"{a.Text.TrimStart('&')} ← default";
                explanation = $"場所（{a.Text}）を降ろして、そこの {ins.OperandText} を 0（default）で埋める";
            }
            else if (name == "throw")
            {
                var a = Pop();
                explanation = $"例外オブジェクト（{a.Text}）を降ろして、例外を投げる";
            }
            else if (name == "ldtoken")
            {
                Push(new StackValue($"token({ins.OperandText})", null));
                explanation = $"{ins.OperandText} の型情報（トークン）を積む（typeof や配列の初期化で使う）";
            }
            else if (name is "ldftn" or "ldvirtftn")
            {
                if (name == "ldvirtftn") Pop();
                Push(new StackValue($"&{ins.MemberName}", null));
                explanation = $"メソッド {ins.OperandText} の場所（関数ポインター）を積む（デリゲートを作るため）";
            }
            else if (name == "endfinally")
                explanation = "finally ブロックの終わり";
            else if (name == "endfilter")
            {
                var v = Pop();
                explanation = $"例外フィルターの判定（{v.Display}）を降ろしてフィルターを終える";
            }
            else if (name.StartsWith("constrained") || name.StartsWith("volatile") || name.StartsWith("readonly") || name.StartsWith("tail") || name.StartsWith("unaligned"))
                explanation = $"次の命令への注意書き（{name}）";
            else
            {
                // 知らない命令：Reflection の OpCode の情報で、降ろす数・積む数だけ合わせる
                int pops = PopCount(ins.Op.StackBehaviourPop);
                int pushes = PushCount(ins.Op.StackBehaviourPush);
                for (int k = 0; k < pops; k++) Pop();
                for (int k = 0; k < pushes; k++) Push(new StackValue(name, null));
                explanation = $"{name}（{pops} 個降ろして {pushes} 個積む）";
            }

            steps.Add(new IlStep(index, stack.ToList(), popped, pushed, explanation, stored));
        }
        return steps;
    }

    // ---- 演算 ----

    private sealed record BinaryOp(string Op, string Symbol, string Word);

    private static BinaryOp? Binary(string name) => name.Split('.')[0] switch
    {
        "add" => new("add", "+", "足した"),
        "sub" => new("sub", "-", "引いた"),
        "mul" => new("mul", "*", "掛けた"),
        "div" => new("div", "/", "割った"),
        "rem" => new("rem", "%", "割った余りを"),
        "and" => new("and", "&", "ビットごとの AND の"),
        "or" => new("or", "|", "ビットごとの OR の"),
        "xor" => new("xor", "^", "ビットごとの XOR の"),
        "shl" => new("shl", "<<", "左にシフトした"),
        "shr" => new("shr", ">>", "右にシフトした"),
        _ => null,
    };

    private static (string? Value, string Kind) Arith(string op, StackValue a, StackValue b, string name)
    {
        bool un = name.Contains(".un");
        bool ovf = name.Contains(".ovf");

        // 小数
        if (a.Kind is "float" or "float32" || b.Kind is "float" or "float32")
        {
            string fk = a.Kind is "float32" or "int32" && b.Kind is "float32" or "int32" ? "float32" : "float";
            if (!TryDouble(a, out var x) || !TryDouble(b, out var y)) return (null, fk);
            double r = op switch { "add" => x + y, "sub" => x - y, "mul" => x * y, "div" => x / y, "rem" => x % y, _ => double.NaN };
            return (FormatFloat(r, fk), fk);
        }

        // 整数：幅は 64 ビットのほうに合わせる。.un の区別がある命令は命令の符号のみで判定する
        string kind = op is "shl" or "shr" ? a.Kind : Combine(a.Kind, b.Kind);
        if (!TryInt(a, out var p) || !TryInt(b, out var q)) return (null, kind);
        int width = Width(kind);
        bool explicitSignedness = op is "div" or "rem" or "shr" || ovf;
        bool unsigned = explicitSignedness ? un : (un || IsUnsigned(kind));
        string outKind = width > 0 ? (unsigned ? UnsignedKind(width) : SignedKind(width)) : kind;
        if (width > 0)
        {
            p = Wrap(p, outKind);
            q = Wrap(q, outKind);
        }

        if (op is "div" or "rem")
        {
            if (q.IsZero) return ("💥 0 で割り算（DivideByZeroException）", outKind);
            // int.MinValue / -1 は、答えが int に入らないので例外になる（% -1 も同じ）
            if (!unsigned && width > 0 && q == BigInteger.MinusOne && p == -(BigInteger.One << (width - 1)))
                return ("💥 OverflowException（答えが入らない）", outKind);
        }

        BigInteger exact = op switch
        {
            "add" => p + q,
            "sub" => p - q,
            "mul" => p * q,
            "div" => BigInteger.Divide(p, q),       // 0 のほうへ切り捨て（C# と同じ）
            "rem" => BigInteger.Remainder(p, q),
            "and" => p & q,
            "or" => p | q,
            "xor" => p ^ q,
            "shl" => p << (int)(q & (width > 0 ? width - 1 : 63)),
            "shr" => p >> (int)(q & (width > 0 ? width - 1 : 63)),
            _ => BigInteger.Zero,
        };
        if (width == 0) return (Format(exact, kind), kind); // 型が分からない：回り込ませない

        var wrapped = Wrap(exact, outKind);
        var text = Format(wrapped, outKind);
        if (op is "add" or "sub" or "mul" && wrapped != exact)
            text = ovf ? $"💥 OverflowException（{TypeWord(outKind, unsigned)} の範囲を超える）"
                       : text + $"（💥 {TypeWord(outKind, unsigned)} の範囲を超えて回り込んだ）";
        return (text, outKind);
    }

    private static string Combine(string a, string b)
    {
        if (a is "other" or "ref" || b is "other" or "ref") return "other"; // 型が分からない
        int w = Math.Max(Width(a), Width(b));
        bool u = IsUnsigned(a) || IsUnsigned(b);
        return w == 64 ? (u ? "uint64" : "int64") : (u ? "uint32" : "int32");
    }

    private static int Width(string kind) => kind switch { "int32" or "uint32" => 32, "int64" or "uint64" => 64, _ => 0 };
    private static bool IsUnsigned(string kind) => kind is "uint32" or "uint64";
    private static string SignedKind(int width) => width == 64 ? "int64" : "int32";
    private static string UnsignedKind(int width) => width == 64 ? "uint64" : "uint32";
    private static string TypeWord(string kind, bool unsigned) => (Width(kind), unsigned) switch
    {
        (64, true) => "ulong", (64, false) => "long", (_, true) => "uint", _ => "int",
    };

    private static BigInteger ToUnsigned(BigInteger x, int width)
    {
        var mod = BigInteger.One << width;
        x %= mod;
        return x.Sign < 0 ? x + mod : x;
    }

    /// <summary>型の幅に回り込ませる（int なら -2147483648〜2147483647）。</summary>
    private static BigInteger Wrap(BigInteger x, string kind)
    {
        int width = Width(kind);
        if (width == 0) return x;
        var u = ToUnsigned(x, width);
        if (IsUnsigned(kind)) return u;
        var half = BigInteger.One << (width - 1);
        return u >= half ? u - (BigInteger.One << width) : u;
    }

    private static string Format(BigInteger x, string kind) => x.ToString(CultureInfo.InvariantCulture);

    private static string FormatFloat(double x, string kind) =>
        kind == "float32" ? ((float)x).ToString("R", CultureInfo.InvariantCulture) : x.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>conv.* の結果。ovf なら範囲外で例外、un なら元の値を符号なしとして読む。</summary>
    private static string? Convert(StackValue a, string target, bool ovf, bool un)
    {
        var (bits, signed) = target switch
        {
            "sbyte" => (8, true), "byte" => (8, false), "short" => (16, true), "ushort" => (16, false),
            "int" => (32, true), "uint" => (32, false), "long" or "nint" => (64, true), "ulong" or "nuint" => (64, false),
            _ => (0, true),
        };

        if (bits == 0) // 小数へ
        {
            if (a.Kind is not ("float" or "float32") && TryInt(a, out var n))
            {
                if (Width(a.Kind) is > 0 and var w) n = Wrap(n, un ? UnsignedKind(w) : SignedKind(w));
                return FormatFloat((double)n, target == "float" ? "float32" : "float");
            }
            return TryDouble(a, out var d) ? FormatFloat(d, target == "float" ? "float32" : "float") : a.Value;
        }

        BigInteger x;
        bool fromFloat = false;
        if (a.Kind is not ("float" or "float32") && TryInt(a, out var i))
        {
            // CIL の conv.u8 / conv.u はゼロ拡張、conv.i8 や conv.ovf.*（.un なし）は符号拡張
            bool sourceUnsigned = un || (!ovf && !signed);
            x = Width(a.Kind) is > 0 and var w ? Wrap(i, sourceUnsigned ? UnsignedKind(w) : SignedKind(w)) : i;
        }
        else if (TryDouble(a, out var d))
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return ovf ? "💥 OverflowException" : null;
            x = new BigInteger(Math.Truncate(d)); // 小数 → 整数は 0 のほうへ切り捨て
            fromFloat = true;
        }
        else return null;

        var min = signed ? -(BigInteger.One << (bits - 1)) : BigInteger.Zero;
        var max = signed ? (BigInteger.One << (bits - 1)) - 1 : (BigInteger.One << bits) - 1;
        if (x < min || x > max)
        {
            if (ovf) return $"💥 OverflowException（{target} に入らない）";
            if (fromFloat) x = x < min ? min : max; // 範囲外の小数は端の値になる（.NET 9 以降）
            else
            {
                x = ToUnsigned(x, bits);
                if (signed && x >= (BigInteger.One << (bits - 1))) x -= BigInteger.One << bits;
            }
        }
        return x.ToString(CultureInfo.InvariantCulture);
    }

    private static string? Compare(string symbol, StackValue a, StackValue b, bool un)
    {
        bool? r = null;
        if (a.Kind is not ("float" or "float32") && b.Kind is not ("float" or "float32") && TryInt(a, out var x) && TryInt(b, out var y))
        {
            int width = Math.Max(Width(a.Kind), Width(b.Kind));
            if (width > 0)
            {
                string cmpKind = un ? UnsignedKind(width) : SignedKind(width);
                x = Wrap(x, cmpKind);
                y = Wrap(y, cmpKind);
            }
            r = symbol switch { "==" => x == y, "!=" => x != y, ">" => x > y, "<" => x < y, ">=" => x >= y, "<=" => x <= y, _ => null };
        }
        else if (TryDouble(a, out var dx) && TryDouble(b, out var dy))
        {
            // 浮動小数点の .un（unordered）は NaN を含む比較で true になる
            r = double.IsNaN(dx) || double.IsNaN(dy)
                ? un
                : symbol switch { "==" => dx == dy, "!=" => dx != dy, ">" => dx > dy, "<" => dx < dy, ">=" => dx >= dy, "<=" => dx <= dy, _ => null };
        }
        else if (symbol is "==" or "!=" && a.Value is { } av && b.Value is { } bv && (av == "null" || bv == "null"))
            r = symbol == "==" ? av == bv : av != bv;
        return r is null ? null : r.Value ? "1" : "0";
    }

    private static string? CompareBranch(string name) => name.Split('.')[0] switch
    {
        "beq" => "==",
        "bne" => "!=",
        "bgt" => ">",
        "bge" => ">=",
        "blt" => "<",
        "ble" => "<=",
        _ => null,
    };

    private static bool? Truth(StackValue v)
    {
        if (v.Value is null) return null;
        if (v.Value == "null") return false;
        if (TryInt(v, out var x)) return !x.IsZero;
        return v.Kind is "other" or "ref" ? true : null; // オブジェクトの参照（null 以外）
    }

    /// <summary>整数として読む（true / false は 1 / 0、'a' は文字コード）。「（💥 …）」の注記は外して読む。</summary>
    private static bool TryInt(StackValue v, out BigInteger x)
    {
        x = BigInteger.Zero;
        var s = v.Value;
        if (s is null || s.StartsWith("💥")) return false;
        if (s == "true") { x = BigInteger.One; return true; }
        if (s == "false") return true;
        if (s.Length == 3 && s[0] == '\'' && s[2] == '\'') { x = s[1]; return true; }
        int cut = s.IndexOf('（');
        if (cut > 0) s = s[..cut];
        return BigInteger.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out x);
    }

    private static bool TryDouble(StackValue v, out double x)
    {
        x = 0;
        if (v.Value is not { } s || s.StartsWith("💥")) return false;
        int cut = s.IndexOf('（');
        if (cut > 0) s = s[..cut];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out x);
    }

    private static string KindOf(string type) => type switch
    {
        "int" or "short" or "byte" or "sbyte" or "ushort" or "char" or "bool" => "int32",
        "uint" => "uint32",
        "long" or "nint" => "int64",
        "ulong" or "nuint" => "uint64",
        "double" => "float",
        "float" => "float32",
        _ => "other",
    };

    private static string ElemKind(string name) => name switch
    {
        "ldelem.i8" => "int64",
        "ldelem.u8" => "uint64",
        "ldelem.u4" => "uint32",
        "ldelem.r4" => "float32",
        "ldelem.r8" => "float",
        "ldelem.ref" or "ldelem" => "other",
        _ => "int32",
    };

    private static string ConvTarget(string name)
    {
        var t = name.Replace("conv.ovf.", "").Replace("conv.", "").Replace(".un", "");
        return t switch
        {
            "i1" => "sbyte", "u1" => "byte", "i2" => "short", "u2" => "ushort", "i4" => "int", "u4" => "uint",
            "i8" => "long", "u8" => "ulong", "r4" => "float", "r8" => "double", "i" => "nint", "u" => "nuint", "r" => "double",
            _ => t,
        };
    }

    private static string ShortField(string owner, string field) =>
        // this のフィールドや、ラムダがつかんだ変数（クロージャのオブジェクト CS$<>8__locals0 のフィールド）は名前だけにする
        IsImplicitOwner(owner) || owner is "?" || owner.StartsWith("V_") ? field : $"{owner.TrimStart('&')}.{field}";

    /// <summary>書き換えた値を覚えるキー：クロージャのフィールドは変数名そのもの、this のフィールドは this.名前、ほかは 持ち主.名前。</summary>
    private static string FieldKey(string owner, string field)
    {
        var o = owner.TrimStart('&');
        return o.StartsWith("CS$<>") ? field : $"{o}.{field}";
    }

    private static bool IsImplicitOwner(string owner) => owner is "this" or "&this" || owner.TrimStart('&').StartsWith("CS$<>");

    // ---- 配列の値（変数ウォッチの "[1, 2, 3]" から） ----

    private static List<string>? Items(string? value, out int? total)
    {
        total = null;
        if (value is null || value.Length < 2 || value[0] != '[' || value[^1] != ']') return null;
        var items = new List<string>();
        int depth = 0, start = 1;
        for (int i = 1; i < value.Length - 1; i++)
        {
            char c = value[i];
            if (c is '"' or '\'')
            {
                // リテラルの終わりまで飛ばす（\ の次の 1 文字はエスケープされている）
                for (i++; i < value.Length - 1 && value[i] != c; i++)
                    if (value[i] == '\\') i++;
                continue;
            }
            if (c is '[' or '{' or '(') depth++;
            else if (c is ']' or '}' or ')') depth--;
            else if (c == ',' && depth == 0)
            {
                items.Add(value[start..i].Trim());
                start = i + 1;
            }
        }
        if (value.Length > 2) items.Add(value[start..^1].Trim());
        // 長い配列は "…(全100個)" で終わっている
        if (items.Count > 0 && items[^1].StartsWith("…(全"))
        {
            var digits = new string(items[^1].Where(char.IsDigit).ToArray());
            total = int.TryParse(digits, out var n) ? n : null;
            items.RemoveAt(items.Count - 1);
        }
        else total = items.Count;
        return items;
    }

    private static string? ArrayItem(string? array, long index)
    {
        var items = Items(array, out var total);
        if (items is null) return null;
        if (index < 0 || (total is { } t && index >= t)) return $"💥 添字 {index} は範囲外（長さ {total}）";
        return index < items.Count ? items[(int)index] : null;
    }

    private static string? ArrayLength(string? array) => Items(array, out var total) is null ? null : total?.ToString(CultureInfo.InvariantCulture);

    // ---- 降ろす数・積む数（知らない命令用） ----

    private static int PopCount(StackBehaviour b) => b switch
    {
        StackBehaviour.Pop0 or StackBehaviour.Varpop => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or
            StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        _ => 3,
    };

    private static int PushCount(StackBehaviour b) => b switch
    {
        StackBehaviour.Push0 or StackBehaviour.Varpush => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    };
}
