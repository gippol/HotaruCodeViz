using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace HotaruCodeViz;

/// <summary>コードの先頭の <c>#r "C:\path\Lib.dll"</c>（1 行目なら Line = 1）。</summary>
public sealed record RefDirective(int Line, string? Path, string? Error);

/// <summary>参照する DLL を解決した結果。Files は実行時に読み込む .NET の DLL（依存するものも含む）。</summary>
public sealed record ResolvedReferences(IReadOnlyList<MetadataReference> References, IReadOnlyList<string> Files, IReadOnlyList<string> Errors)
{
    public static readonly ResolvedReferences Empty = new([], [], []);
}

/// <summary>
/// 📎 自分の DLL を読み込む：コードの先頭の <c>#r "…"</c> を、コンパイルの参照と実行時の読み込みにつなぐ。
/// ふつうの C# では #r はエラーなので、構文解析の前に同じ長さの「//」に置き換える（行・桁はずれない）。
/// </summary>
public static partial class UserReferences
{
    /// <summary>構文木 → その木の #r（CodeRunner.Parse で作った木だけが持つ）。</summary>
    private static readonly ConditionalWeakTable<SyntaxTree, IReadOnlyList<RefDirective>> Directives = new();

    [GeneratedRegex("""^(?<lead>[ \t]*)#r[ \t]*"(?<path>[^"]*)"[ \t]*(//.*)?$""")]
    private static partial Regex DirectivePattern();

    /// <summary>
    /// 先頭の #r の行（空行と // のコメントは間に挟んでよい）を見つけて、「#r」を「//」にした文字列を返す。
    /// 先頭より後ろは触らない（文字列リテラルの中を書き換えないように）。
    /// </summary>
    public static string Mask(string source, out List<RefDirective> directives)
    {
        directives = [];
        char[]? chars = null;
        int pos = 0, line = 1;
        while (pos < source.Length)
        {
            int end = source.IndexOf('\n', pos);
            int next = end < 0 ? source.Length : end + 1;
            var text = source.AsSpan(pos, (end < 0 ? source.Length : end) - pos).TrimEnd('\r');
            var trimmed = text.TrimStart();
            if (trimmed.StartsWith("#r") && (trimmed.Length == 2 || trimmed[2] is ' ' or '\t' or '"'))
            {
                var m = DirectivePattern().Match(text.ToString());
                RefDirective d;
                if (!m.Success)
                    d = new(line, null, """#r の書き方は #r "C:\フォルダ\Lib.dll" です（パスを " で囲む）""");
                else
                {
                    var rawPath = m.Groups["path"].Value.Trim();
                    var path = rawPath.IndexOf('\0') >= 0 ? "" : Environment.ExpandEnvironmentVariables(rawPath);
                    if (rawPath.IndexOf('\0') >= 0)
                        d = new(line, null, $"DLL のパスが正しくありません: {rawPath}");
                    else if (path.Length == 0)
                        d = new(line, null, "#r に DLL のパスがありません");
                    else if (!Path.IsPathFullyQualified(path))
                        d = new(line, null, $"DLL はフルパスで書いてください（C:\\ から始める）: {path}");
                    else
                    {
                        try { d = new(line, Path.GetFullPath(path), null); }
                        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                        {
                            d = new(line, null, $"DLL のパスが正しくありません: {path}");
                        }
                    }
                }
                directives.Add(d);
                chars ??= source.ToCharArray();
                int at = pos + (text.Length - trimmed.Length);
                chars[at] = chars[at + 1] = '/';
            }
            else if (!trimmed.IsEmpty && !trimmed.StartsWith("//"))
            {
                break; // コードが始まった
            }
            pos = next;
            line++;
        }
        return chars is null ? source : new string(chars);
    }

    /// <summary>CodeRunner.Parse が、木と #r を結びつける。</summary>
    internal static void Attach(SyntaxTree tree, IReadOnlyList<RefDirective> directives)
    {
        if (directives.Count > 0) Directives.AddOrUpdate(tree, directives);
    }

    public static IReadOnlyList<RefDirective> DirectivesOf(SyntaxTree tree) =>
        Directives.TryGetValue(tree, out var d) ? d : [];

    public static ResolvedReferences Resolve(SyntaxTree tree) => Resolve(DirectivesOf(tree));

    // ---- 解決 ----

    /// <summary>参照に必ず入っているもの（同じフォルダにあっても、二重に参照しない）。</summary>
    private static bool IsBuiltIn(string name) => CodeRunner.BuiltInAssemblyNames.Contains(name);

    /// <param name="Bytes">読んだときの中身。実行時もこれを読み込む（コンパイルしたあとで DLL が作り直されても、食い違わないように）</param>
    private sealed record Entry(DateTime Written, long Length, byte[] Bytes, MetadataReference Reference, string Name, string[] Dependencies);

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ResolvedReferences Resolve(IReadOnlyList<RefDirective> directives)
    {
        if (directives.Count == 0) return ResolvedReferences.Empty;
        var refs = new List<MetadataReference>();
        var files = new List<string>();
        var errors = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var explicitEntries = new List<(string Path, Entry Entry)>();
        foreach (var d in directives)
        {
            if (d.Path is not { } path)
            {
                errors.Add($"  ({d.Line},1) {d.Error}");
                continue;
            }
            if (!File.Exists(path))
            {
                errors.Add($"  ({d.Line},1) DLL が見つかりません: {path}");
                continue;
            }
            if (!TryLoad(path, out var entry, out var error))
            {
                errors.Add($"  ({d.Line},1) {error}: {path}");
                continue;
            }
            if (IsBuiltIn(entry.Name))
            {
                errors.Add($"  ({d.Line},1) {entry.Name} は最初から使えるので、#r はいりません");
                continue;
            }
            if (!names.Add(entry.Name)) continue; // 同じ DLL を 2 回書いた
            refs.Add(entry.Reference);
            files.Add(path);
            explicitEntries.Add((path, entry));
        }

        // 同じフォルダにある依存 DLL も参照に入れる（明示された #r を先に確定させて上書きを防ぐ）
        foreach (var (basePath, rootEntry) in explicitEntries)
        {
            var dir = Path.GetDirectoryName(basePath);
            if (string.IsNullOrEmpty(dir)) continue;
            var queue = new Queue<Entry>([rootEntry]);
            while (queue.TryDequeue(out var e))
            {
                foreach (var dep in e.Dependencies)
                {
                    if (IsBuiltIn(dep) || names.Contains(dep)) continue;
                    var depPath = Path.Combine(dir, dep + ".dll");
                    if (!File.Exists(depPath) || !TryLoad(depPath, out var depEntry, out _)) continue;
                    if (!names.Add(depEntry.Name)) continue;
                    refs.Add(depEntry.Reference);
                    files.Add(depPath);
                    queue.Enqueue(depEntry);
                }
            }
        }
        return new ResolvedReferences(refs, files, errors);
    }

    /// <summary>DLL を読む（ファイルをロックしないように、中身をメモリに写す。変わっていなければ前のものを使う）。</summary>
    private static bool TryLoad(string path, out Entry entry, out string error)
    {
        entry = null!;
        error = "";
        try
        {
            var info = new FileInfo(path);
            lock (Cache)
            {
                if (Cache.TryGetValue(path, out var cached) && cached.Written == info.LastWriteTimeUtc && cached.Length == info.Length)
                {
                    entry = cached;
                    return true;
                }
            }

            var bytes = File.ReadAllBytes(path);
            string name;
            string[] deps;
            using (var pe = new PEReader(new MemoryStream(bytes)))
            {
                if (!pe.HasMetadata)
                {
                    error = "これは .NET の DLL ではありません（C や C++ のネイティブ DLL は #r できません。.NET の DLL から DllImport で使ってください）";
                    return false;
                }
                var md = pe.GetMetadataReader();
                if (!md.IsAssembly)
                {
                    error = "これはアセンブリではありません（.netmodule は使えません）";
                    return false;
                }
                name = md.GetString(md.GetAssemblyDefinition().Name);
                deps = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToArray();
            }
            entry = new Entry(info.LastWriteTimeUtc, info.Length, bytes,
                MetadataReference.CreateFromImage(bytes, filePath: path), name, deps);
            lock (Cache) Cache[path] = entry;
            return true;
        }
        catch (BadImageFormatException)
        {
            error = "これは .NET の DLL ではありません（壊れているか、ネイティブ DLL です）";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "DLL を読めません（" + ex.Message + "）";
            return false;
        }
    }

    // ---- 実行時 ----

    /// <summary>ユーザーのコードを読み込む AssemblyLoadContext（実行ごとに作って、終わったら捨てる）。</summary>
    public static AssemblyLoadContext CreateLoadContext(IReadOnlyList<string> files) =>
        files.Count == 0 ? new AssemblyLoadContext("UserCode", isCollectible: true) : new UserCodeLoadContext(files);

    /// <summary>
    /// #r の DLL の探し方を知っている AssemblyLoadContext。
    /// ・#r の DLL は、アプリが同じ名前の DLL を持っていても（NAudio など）、こちらを使う
    /// ・依存する DLL は、アプリにも .NET にもなければ、#r の DLL と同じフォルダから探す
    /// ・.NET の DLL はメモリから読み込む（ファイルをロックしないので、ライブラリを作り直しながら試せる）
    /// ・ネイティブ DLL（DllImport）は、#r の DLL と同じフォルダから探す
    /// </summary>
    private sealed class UserCodeLoadContext : AssemblyLoadContext
    {
        private readonly IReadOnlyList<string> _files;
        private readonly List<string> _dirs;

        public UserCodeLoadContext(IReadOnlyList<string> files) : base("UserCode", isCollectible: true)
        {
            _files = files;
            _dirs = files.Select(f => Path.GetDirectoryName(f)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Load で見つからず、アプリにも .NET にもなかったとき
            Resolving += (_, name) =>
                name.Name is { } simple && _dirs.Select(d => Path.Combine(d, simple + ".dll")).FirstOrDefault(File.Exists) is { } path
                    ? FromFile(path)
                    : null;
        }

        protected override Assembly? Load(AssemblyName name) =>
            name.Name is { } simple && _files.FirstOrDefault(f => NameOf(f).Equals(simple, StringComparison.OrdinalIgnoreCase)) is { } path
                ? FromFile(path)
                : null; // アプリ・.NET のものを使う（なければ Resolving で同じフォルダを探す）

        protected override IntPtr LoadUnmanagedDll(string name)
        {
            foreach (var dir in _dirs)
                foreach (var candidate in new[] { name, name + ".dll" })
                {
                    var path = Path.Combine(dir, candidate);
                    if (File.Exists(path)) return LoadUnmanagedDllFromPath(path);
                }
            return IntPtr.Zero;
        }

        private Assembly FromFile(string path)
        {
            byte[]? bytes;
            lock (Cache) bytes = Cache.TryGetValue(path, out var e) ? e.Bytes : null; // コンパイルに使ったのと同じ中身
            bytes ??= File.ReadAllBytes(path);
            var pdb = Path.ChangeExtension(path, ".pdb");
            if (File.Exists(pdb))
            {
                try
                {
                    var pdbBytes = File.ReadAllBytes(pdb);
                    // LoadFromStream は Portable PDB（先頭 "BSJB"）のみ対応。Windows PDB や壊れた PDB ならシンボルなしで読む
                    if (pdbBytes.Length >= 4 && pdbBytes[0] == 'B' && pdbBytes[1] == 'S' && pdbBytes[2] == 'J' && pdbBytes[3] == 'B')
                    {
                        using var dll = new MemoryStream(bytes);
                        using var symbols = new MemoryStream(pdbBytes);
                        return LoadFromStream(dll, symbols);
                    }
                }
                catch
                {
                    // PDB が壊れている・ロックされている・不一致でも、DLL 本体は読み込める
                }
            }
            using var dllOnly = new MemoryStream(bytes);
            return LoadFromStream(dllOnly);
        }

        private static string NameOf(string file)
        {
            lock (Cache) return Cache.TryGetValue(file, out var e) ? e.Name : Path.GetFileNameWithoutExtension(file);
        }
    }
}
