using System.Collections.Immutable;
using System.IO;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace HotaruCodeViz;

/// <summary>呼び出し命令（call / callvirt / newobj）の相手。</summary>
/// <param name="Type">メソッドのある型（static の呼び出しで「Console.ReadLine()」のように出すため）</param>
public sealed record IlCall(string Text, string Name, int ParameterCount, bool HasThis, bool ReturnsValue,
    string Type = "", IReadOnlyList<string>? ParameterTypes = null);

/// <summary>IL 命令 1 つ。Target は分岐先の命令のオフセット。</summary>
public sealed record IlInstruction(int Offset, OpCode Op, string OperandText, long? IntOperand = null, double? FloatOperand = null,
    int? VarIndex = null, int? Target = null, int[]? SwitchTargets = null, IlCall? Call = null, string? MemberName = null,
    string? TypeName = null, string? FieldType = null)
{
    public string Label => $"IL_{Offset:x4}";
}

/// <summary>シーケンスポイント（IL のオフセット ↔ ソースの場所）。行・列は 0 始まり。</summary>
public sealed record IlSequencePoint(int Offset, int StartLine, int StartColumn, int EndLine, int EndColumn, bool Hidden);

/// <summary>メソッド 1 つ分の IL。</summary>
public sealed class IlMethod
{
    public required string Name { get; init; }
    public required IReadOnlyList<IlInstruction> Instructions { get; init; }
    public required IReadOnlyList<IlSequencePoint> Points { get; init; }
    public required string?[] LocalNames { get; init; }
    public required string[] LocalTypes { get; init; }
    public required string[] ArgNames { get; init; }   // ldarg の番号順（インスタンスメソッドなら 0 番が this）
    public required string[] ArgTypes { get; init; }
    public required bool ReturnsValue { get; init; }
    public required int CodeSize { get; init; }

    public string LocalName(int index) =>
        index < LocalNames.Length && LocalNames[index] is { } n ? n : $"V_{index}（一時変数）";

    public string ArgName(int index) => index < ArgNames.Length ? ArgNames[index] : $"A_{index}";

    public int IndexOfOffset(int offset)
    {
        for (int i = 0; i < Instructions.Count; i++)
            if (Instructions[i].Offset >= offset) return i;
        return Instructions.Count;
    }
}

/// <summary>ソースの文（または条件式）に対応する IL 命令（メソッドの中の命令の番号）。</summary>
public sealed record IlRange(IlMethod Method, IReadOnlyList<int> Indices);

/// <summary>
/// IL ステップ実行タブ用：元のコード（計装なし）を Debug でコンパイルして、
/// メソッドごとの IL 命令と、PDB のシーケンスポイント（どの命令がソースのどこか）を取り出す。
/// </summary>
public sealed class IlProgram
{
    public required IReadOnlyList<IlMethod> Methods { get; init; }
    public required SyntaxTree Tree { get; init; }

    private static readonly Dictionary<ushort, OpCode> OpTable = typeof(OpCodes)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => (ushort)o.Value);

    public static IlProgram Build(SyntaxTree tree, out string? error)
    {
        error = null;
        var compilation = CodeRunner.CreateCompilation(tree);
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!emit.Success)
        {
            error = "コンパイルエラーがあるので、IL を作れません。\n" +
                    CodeRunner.Format(emit.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error));
            return new IlProgram { Methods = [], Tree = tree };
        }

        using var peReader = new PEReader(ImmutableArray.Create(pe.ToArray()));
        using var pdbProvider = MetadataReaderProvider.FromPortablePdbImage(ImmutableArray.Create(pdb.ToArray()));
        var md = peReader.GetMetadataReader();
        var debug = pdbProvider.GetMetadataReader();

        var methods = new List<IlMethod>();
        foreach (var handle in md.MethodDefinitions)
        {
            var def = md.GetMethodDefinition(handle);
            if (def.RelativeVirtualAddress == 0) continue; // 本体のないメソッド
            try
            {
                methods.Add(ReadMethod(md, debug, peReader, handle, def));
            }
            catch
            {
                // 読めないメソッドは飛ばす（表示できないだけ）
            }
        }
        return new IlProgram { Methods = methods, Tree = tree };
    }

    private static IlMethod ReadMethod(MetadataReader md, MetadataReader debug, PEReader pe, MethodDefinitionHandle handle, MethodDefinition def)
    {
        var body = pe.GetMethodBody(def.RelativeVirtualAddress);
        var sig = def.DecodeSignature(TypeNames.Instance, null);

        // 引数：ldarg の番号順。インスタンスメソッドなら 0 番は this
        var paramNames = new Dictionary<int, string>();
        foreach (var ph in def.GetParameters())
        {
            var p = md.GetParameter(ph);
            if (p.SequenceNumber > 0) paramNames[p.SequenceNumber] = md.GetString(p.Name);
        }
        var argNames = new List<string>();
        var argTypes = new List<string>();
        if (sig.Header.IsInstance)
        {
            argNames.Add("this");
            argTypes.Add(TypeName(md, def.GetDeclaringType()));
        }
        for (int i = 0; i < sig.ParameterTypes.Length; i++)
        {
            argNames.Add(paramNames.TryGetValue(i + 1, out var n) ? n : $"A_{i}");
            argTypes.Add(sig.ParameterTypes[i]);
        }

        // ローカル変数：型はメソッド本体の署名から、名前は PDB から（コンパイラの一時変数は名前なし）
        var localTypes = body.LocalSignature.IsNil
            ? []
            : md.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(TypeNames.Instance, null).ToArray();
        var localNames = new string?[localTypes.Length];
        foreach (var scopeHandle in debug.GetLocalScopes(handle))
        {
            foreach (var vh in debug.GetLocalScope(scopeHandle).GetLocalVariables())
            {
                var v = debug.GetLocalVariable(vh);
                if (v.Index < localNames.Length && (v.Attributes & LocalVariableAttributes.DebuggerHidden) == 0)
                    localNames[v.Index] = debug.GetString(v.Name);
            }
        }

        var points = new List<IlSequencePoint>();
        foreach (var sp in debug.GetMethodDebugInformation(handle.ToDebugInformationHandle()).GetSequencePoints())
            points.Add(new IlSequencePoint(sp.Offset, sp.StartLine - 1, sp.StartColumn - 1, sp.EndLine - 1, sp.EndColumn - 1, sp.IsHidden));

        var declaring = TypeName(md, def.GetDeclaringType());
        return new IlMethod
        {
            Name = $"{declaring}.{md.GetString(def.Name)}",
            Instructions = Decode(md, body.GetILReader()),
            Points = points,
            LocalNames = localNames,
            LocalTypes = localTypes,
            ArgNames = argNames.ToArray(),
            ArgTypes = argTypes.ToArray(),
            ReturnsValue = sig.ReturnType != "void",
            CodeSize = body.Size,
        };
    }

    private static List<IlInstruction> Decode(MetadataReader md, BlobReader il)
    {
        var list = new List<IlInstruction>();
        while (il.RemainingBytes > 0)
        {
            int offset = il.Offset;
            ushort code = il.ReadByte();
            if (code == 0xFE) code = (ushort)(0xFE00 | il.ReadByte());
            if (!OpTable.TryGetValue(code, out var op)) break;

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                {
                    // ldloc.0 / ldarg.1 / ldc.i4.3 のように番号や値が名前に入っているもの
                    int? var = null;
                    long? value = null;
                    var name = op.Name!;
                    if ((name.StartsWith("ldloc.") || name.StartsWith("stloc.") || name.StartsWith("ldarg.")) && char.IsDigit(name[^1]))
                        var = name[^1] - '0';
                    else if (name.StartsWith("ldc.i4.") && name != "ldc.i4.s")
                        value = name == "ldc.i4.m1" ? -1 : name[^1] - '0';
                    list.Add(new IlInstruction(offset, op, "", IntOperand: value, VarIndex: var));
                    break;
                }
                case OperandType.ShortInlineVar:
                {
                    int v = il.ReadByte();
                    list.Add(new IlInstruction(offset, op, v.ToString(), VarIndex: v));
                    break;
                }
                case OperandType.InlineVar:
                {
                    int v = il.ReadUInt16();
                    list.Add(new IlInstruction(offset, op, v.ToString(), VarIndex: v));
                    break;
                }
                case OperandType.ShortInlineI:
                {
                    long v = op == OpCodes.Ldc_I4_S ? il.ReadSByte() : il.ReadByte();
                    list.Add(new IlInstruction(offset, op, v.ToString(), IntOperand: v));
                    break;
                }
                case OperandType.InlineI:
                {
                    long v = il.ReadInt32();
                    list.Add(new IlInstruction(offset, op, v.ToString(), IntOperand: v));
                    break;
                }
                case OperandType.InlineI8:
                {
                    long v = il.ReadInt64();
                    list.Add(new IlInstruction(offset, op, v.ToString(), IntOperand: v));
                    break;
                }
                case OperandType.ShortInlineR:
                {
                    float v = il.ReadSingle();
                    // float は float のまま表示する（double にすると 0.1f が 0.10000000149011612 になる）
                    list.Add(new IlInstruction(offset, op, v.ToString("R", System.Globalization.CultureInfo.InvariantCulture), FloatOperand: v));
                    break;
                }
                case OperandType.InlineR:
                {
                    double v = il.ReadDouble();
                    list.Add(new IlInstruction(offset, op, v.ToString(System.Globalization.CultureInfo.InvariantCulture), FloatOperand: v));
                    break;
                }
                case OperandType.ShortInlineBrTarget:
                {
                    int delta = il.ReadSByte();
                    int target = il.Offset + delta;
                    list.Add(new IlInstruction(offset, op, $"IL_{target:x4}", Target: target));
                    break;
                }
                case OperandType.InlineBrTarget:
                {
                    int delta = il.ReadInt32();
                    int target = il.Offset + delta;
                    list.Add(new IlInstruction(offset, op, $"IL_{target:x4}", Target: target));
                    break;
                }
                case OperandType.InlineSwitch:
                {
                    int n = il.ReadInt32();
                    var deltas = new int[n];
                    for (int i = 0; i < n; i++) deltas[i] = il.ReadInt32();
                    int baseOffset = il.Offset;
                    var targets = deltas.Select(d => baseOffset + d).ToArray();
                    list.Add(new IlInstruction(offset, op, "(" + string.Join(", ", targets.Select(t => $"IL_{t:x4}")) + ")", SwitchTargets: targets));
                    break;
                }
                case OperandType.InlineString:
                {
                    int token = il.ReadInt32();
                    var s = md.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF));
                    var text = "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";
                    list.Add(new IlInstruction(offset, op, text, MemberName: text));
                    break;
                }
                case OperandType.InlineMethod:
                {
                    var call = ResolveMethod(md, MetadataTokens.EntityHandle(il.ReadInt32()));
                    list.Add(new IlInstruction(offset, op, call.Text, Call: call, MemberName: call.Name));
                    break;
                }
                case OperandType.InlineField:
                {
                    var (text, name, type) = ResolveField(md, MetadataTokens.EntityHandle(il.ReadInt32()));
                    list.Add(new IlInstruction(offset, op, text, MemberName: name, FieldType: type));
                    break;
                }
                case OperandType.InlineType or OperandType.InlineTok:
                {
                    var h = MetadataTokens.EntityHandle(il.ReadInt32());
                    string text = h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                        ? TypeName(md, h)
                        : h.Kind is HandleKind.FieldDefinition ? ResolveField(md, h).Text
                        : h.Kind is HandleKind.MethodDefinition or HandleKind.MemberReference or HandleKind.MethodSpecification ? ResolveMethod(md, h).Text
                        : h.Kind.ToString();
                    list.Add(new IlInstruction(offset, op, text, TypeName: text));
                    break;
                }
                case OperandType.InlineSig:
                {
                    il.ReadInt32();
                    list.Add(new IlInstruction(offset, op, "(関数ポインターの署名)"));
                    break;
                }
                default:
                    return list; // 知らない形：ここで打ち切る
            }
        }
        return list;
    }

    // ---- 名前の解決 ----

    private static IlCall ResolveMethod(MetadataReader md, EntityHandle h)
    {
        switch (h.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var def = md.GetMethodDefinition((MethodDefinitionHandle)h);
                var sig = def.DecodeSignature(TypeNames.Instance, null);
                var name = md.GetString(def.Name);
                var type = TypeName(md, def.GetDeclaringType());
                return MakeCall(type, name, sig);
            }
            case HandleKind.MemberReference:
            {
                var mr = md.GetMemberReference((MemberReferenceHandle)h);
                var name = md.GetString(mr.Name);
                var type = TypeName(md, mr.Parent);
                if (mr.GetKind() != MemberReferenceKind.Method) return new IlCall($"{type}.{name}", name, 0, false, false);
                return MakeCall(type, name, mr.DecodeMethodSignature(TypeNames.Instance, null));
            }
            case HandleKind.MethodSpecification:
            {
                var spec = md.GetMethodSpecification((MethodSpecificationHandle)h);
                var inner = ResolveMethod(md, spec.Method);
                var args = spec.DecodeSignature(TypeNames.Instance, null);
                int paren = inner.Text.IndexOf('(');
                var text = paren < 0 ? inner.Text : inner.Text[..paren] + "<" + string.Join(", ", args) + ">" + inner.Text[paren..];
                return inner with { Text = text };
            }
            default:
                return new IlCall(h.Kind.ToString(), "?", 0, false, false);
        }
    }

    private static IlCall MakeCall(string type, string name, MethodSignature<string> sig)
    {
        string shown = name == ".ctor" ? $"new {type}" : $"{type}.{name}";
        return new IlCall($"{shown}({string.Join(", ", sig.ParameterTypes)})", name == ".ctor" ? "new " + type : name,
            sig.ParameterTypes.Length, sig.Header.IsInstance, sig.ReturnType != "void", type, sig.ParameterTypes);
    }

    private static (string Text, string Name, string Type) ResolveField(MetadataReader md, EntityHandle h)
    {
        switch (h.Kind)
        {
            case HandleKind.FieldDefinition:
            {
                var f = md.GetFieldDefinition((FieldDefinitionHandle)h);
                var name = md.GetString(f.Name);
                return ($"{TypeName(md, f.GetDeclaringType())}.{name}", name, f.DecodeSignature(TypeNames.Instance, null));
            }
            case HandleKind.MemberReference:
            {
                var mr = md.GetMemberReference((MemberReferenceHandle)h);
                var name = md.GetString(mr.Name);
                var type = mr.GetKind() == MemberReferenceKind.Field ? mr.DecodeFieldSignature(TypeNames.Instance, null) : "";
                return ($"{TypeName(md, mr.Parent)}.{name}", name, type);
            }
            default:
                return (h.Kind.ToString(), "?", "");
        }
    }

    private static string TypeName(MetadataReader md, EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeDefinition => TypeNames.Clean(md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)h).Name)),
        HandleKind.TypeReference => TypeNames.Clean(md.GetString(md.GetTypeReference((TypeReferenceHandle)h).Name)),
        HandleKind.TypeSpecification => md.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(TypeNames.Instance, null),
        _ => "",
    };

    // ---- ソースの場所 → IL 命令の範囲 ----

    /// <summary>
    /// ソースの文（または条件式）node に対応する IL 命令。
    /// node の範囲に入るシーケンスポイントのうち、中の別の文（ブロックの中身・埋め込み文）や
    /// ループの条件（別のステップとして光る）に入るものは除く。
    /// </summary>
    public IlRange? Find(SyntaxNode node)
    {
        var span = Tree.GetLineSpan(node.Span);
        var (start, end) = (span.StartLinePosition, span.EndLinePosition);

        var excluded = node.DescendantNodes()
            .Where(d => d != node && (d is StatementSyntax || IsLoopOrIfCondition(d)))
            .Select(d => Tree.GetLineSpan(d.Span))
            .ToList();

        IlRange? best = null;
        int bestScore = int.MaxValue;
        foreach (var m in Methods)
        {
            var mine = m.Points
                .Where(p => !p.Hidden && Inside(p, start, end) && !excluded.Any(x => Inside(p, x.StartLinePosition, x.EndLinePosition)))
                .ToList();
            if (mine.Count == 0) continue;

            // ソースでいちばん手前から始まる（node の始まりに近い）メソッドを選ぶ
            int score = mine.Min(p => (p.StartLine - start.Line) * 10000 + (p.StartColumn - start.Character));
            if (score >= bestScore) continue;

            var offsets = m.Points.Select(p => p.Offset).Append(m.CodeSize).Distinct().OrderBy(o => o).ToList();
            var indices = new SortedSet<int>();
            foreach (var p in mine)
            {
                int next = offsets.First(o => o > p.Offset);
                for (int i = m.IndexOfOffset(p.Offset); i < m.Instructions.Count && m.Instructions[i].Offset < next; i++)
                    indices.Add(i);
            }
            bestScore = score;
            best = new IlRange(m, indices.ToList());
        }
        return best ?? FindEnclosing(start, end);
    }

    /// <summary>node を含む、いちばん小さいシーケンスポイント（if の条件は「if (…)」全体で 1 つのポイントになっている）。</summary>
    private IlRange? FindEnclosing(Microsoft.CodeAnalysis.Text.LinePosition start, Microsoft.CodeAnalysis.Text.LinePosition end)
    {
        (IlMethod M, IlSequencePoint P)? best = null;
        foreach (var m in Methods)
        foreach (var p in m.Points)
        {
            if (p.Hidden || Compare(p.StartLine, p.StartColumn, start.Line, start.Character) > 0 ||
                Compare(p.EndLine, p.EndColumn, end.Line, end.Character) < 0) continue;
            if (best is { } b && Size(b.P) <= Size(p)) continue;
            best = (m, p);
        }
        if (best is not { } found) return null;
        int next = found.M.Points.Select(p => p.Offset).Append(found.M.CodeSize).Where(o => o > found.P.Offset).Min();
        var indices = new List<int>();
        for (int i = found.M.IndexOfOffset(found.P.Offset); i < found.M.Instructions.Count && found.M.Instructions[i].Offset < next; i++)
            indices.Add(i);
        return new IlRange(found.M, indices);
    }

    private static long Size(IlSequencePoint p) => (long)(p.EndLine - p.StartLine) * 100000 + (p.EndColumn - p.StartColumn);

    private static bool IsLoopOrIfCondition(SyntaxNode n) => n.Parent switch
    {
        IfStatementSyntax s => s.Condition == n,
        WhileStatementSyntax s => s.Condition == n,
        DoStatementSyntax s => s.Condition == n,
        ForStatementSyntax s => s.Condition == n,
        _ => false,
    };

    private static bool Inside(IlSequencePoint p, Microsoft.CodeAnalysis.Text.LinePosition start, Microsoft.CodeAnalysis.Text.LinePosition end) =>
        Compare(p.StartLine, p.StartColumn, start.Line, start.Character) >= 0 &&
        Compare(p.EndLine, p.EndColumn, end.Line, end.Character) <= 0;

    private static int Compare(int l1, int c1, int l2, int c2) => l1 != l2 ? l1.CompareTo(l2) : c1.CompareTo(c2);
}

/// <summary>署名の型を、C# っぽい短い名前にする。</summary>
internal sealed class TypeNames : ISignatureTypeProvider<string, object?>
{
    public static readonly TypeNames Instance = new();

    public static string Clean(string name)
    {
        int tick = name.IndexOf('`');
        if (tick >= 0) name = name[..tick];
        return name switch
        {
            "Int32" => "int", "Int64" => "long", "Int16" => "short", "Byte" => "byte", "SByte" => "sbyte",
            "UInt32" => "uint", "UInt64" => "ulong", "UInt16" => "ushort", "Char" => "char", "Boolean" => "bool",
            "Double" => "double", "Single" => "float", "String" => "string", "Object" => "object", "Decimal" => "decimal",
            _ => name,
        };
    }

    public string GetPrimitiveType(PrimitiveTypeCode t) => t switch
    {
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.Object => "object",
        PrimitiveTypeCode.Void => "void",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.UIntPtr => "nuint",
        _ => t.ToString(),
    };

    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) => Clean(r.GetString(r.GetTypeDefinition(h).Name));
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) => Clean(r.GetString(r.GetTypeReference(h).Name));
    public string GetTypeFromSpecification(MetadataReader r, object? ctx, TypeSpecificationHandle h, byte kind) =>
        r.GetTypeSpecification(h).DecodeSignature(this, ctx);
    public string GetSZArrayType(string element) => element + "[]";
    public string GetArrayType(string element, ArrayShape shape) => element + "[" + new string(',', shape.Rank - 1) + "]";
    public string GetByReferenceType(string element) => "ref " + element;
    public string GetPointerType(string element) => element + "*";
    public string GetGenericInstantiation(string generic, ImmutableArray<string> args) =>
        generic == "Nullable" && args.Length == 1 ? args[0] + "?" : generic + "<" + string.Join(", ", args) + ">";
    public string GetGenericTypeParameter(object? ctx, int index) => "!" + index;
    public string GetGenericMethodParameter(object? ctx, int index) => "!!" + index;
    public string GetFunctionPointerType(MethodSignature<string> signature) => "delegate*";
    public string GetModifiedType(string modifier, string unmodified, bool isRequired) => unmodified;
    public string GetPinnedType(string element) => element;
}
