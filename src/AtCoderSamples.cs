using System.Net;
using System.Text.RegularExpressions;

namespace HotaruCodeViz;

/// <summary>
/// AtCoder の問題ページをコピーしたものから、入力例と出力例の組を取り出す。
/// ブラウザでコピーするとクリップボードに HTML も入るので、まず HTML から読み（確実）、なければ文字から読む。
/// </summary>
public static partial class AtCoderSamples
{
    public sealed record Sample(int Number, string Input, string Output);

    /// <summary>「入力例 1」「Sample Output 2」などの見出し。kind: 入力 / 出力 / Input / Output</summary>
    [GeneratedRegex(@"^\s*(?:(?<kind>入力|出力)例|Sample\s+(?<kind>Input|Output))\s*(?<n>\d+)(?:\s*Copy)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingRegex();

    /// <summary>HTML の見出し（h1〜h6）と &lt;pre&gt; を、出てくる順に拾う。</summary>
    [GeneratedRegex(@"<h[1-6][^>]*>(?<h>.*?)</h[1-6]>|<pre[^>]*>(?<pre>.*?)</pre>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    /// <summary>次の見出し（問題文・制約などの節や、AtCoder のページの区切り）。文字から読むときに、例の終わりに使う。</summary>
    [GeneratedRegex(@"^\s*(問題文|制約|入力|出力|Problem Statement|Constraints|Input|Output|Score)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SectionRegex();

    public static List<Sample> Parse(string? html, string? text)
    {
        var samples = html is { Length: > 0 } ? FromHtml(html) : new();
        if (samples.Count == 0 && text is { Length: > 0 }) samples = FromText(text);
        return samples;
    }

    /// <summary>「入力例 N」の見出しの次の &lt;pre&gt; を入力、「出力例 N」の次を出力にする。</summary>
    public static List<Sample> FromHtml(string html)
    {
        var inputs = new Dictionary<int, string>();
        var outputs = new Dictionary<int, string>();
        Match? heading = null;
        foreach (Match m in HtmlBlockRegex().Matches(html))
        {
            if (m.Groups["h"].Success)
            {
                heading = HeadingRegex().Match(PlainText(m.Groups["h"].Value));
                continue;
            }
            if (heading is not { Success: true }) continue;
            // 日本語版と英語版の両方が入っていても、同じ番号は最初のものだけ使う
            Add(heading, PlainText(m.Groups["pre"].Value), inputs, outputs);
            heading = null; // 見出しのすぐ後ろの pre だけ
        }
        return Pair(inputs, outputs);
    }

    /// <summary>
    /// 文字だけのとき：見出しの次の行から、空行・次の見出し・節の見出しの手前までを中身にする。
    /// （コピーボタンの「Copy」の行は飛ばす。例のあとの説明の文は、ふつう空行のあとに来る）
    /// </summary>
    public static List<Sample> FromText(string text)
    {
        var inputs = new Dictionary<int, string>();
        var outputs = new Dictionary<int, string>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var heading = HeadingRegex().Match(lines[i]);
            if (!heading.Success) continue;

            int j = i + 1;
            while (j < lines.Length && (lines[j].Trim() == "" || lines[j].Trim().Equals("Copy", StringComparison.OrdinalIgnoreCase))) j++;
            var body = new List<string>();
            for (; j < lines.Length; j++)
            {
                var line = lines[j];
                if (line.Trim() == "" || line.Trim().Equals("Copy", StringComparison.OrdinalIgnoreCase)
                    || HeadingRegex().IsMatch(line) || SectionRegex().IsMatch(line)) break;
                body.Add(line.TrimEnd());
            }
            Add(heading, string.Join("\n", body), inputs, outputs);
            i = j - 1;
        }
        return Pair(inputs, outputs);
    }

    private static void Add(Match heading, string body, Dictionary<int, string> inputs, Dictionary<int, string> outputs)
    {
        if (!int.TryParse(heading.Groups["n"].Value, out int n)) return;
        bool isInput = heading.Groups["kind"].Value is "入力" || heading.Groups["kind"].Value.Equals("Input", StringComparison.OrdinalIgnoreCase);
        (isInput ? inputs : outputs).TryAdd(n, Normalize(body));
    }

    /// <summary>入力例がある番号ごとに組にする（出力例がなければ空）。</summary>
    private static List<Sample> Pair(Dictionary<int, string> inputs, Dictionary<int, string> outputs) =>
        inputs.OrderBy(kv => kv.Key)
            .Select(kv => new Sample(kv.Key, kv.Value, outputs.GetValueOrDefault(kv.Key, "")))
            .ToList();

    private static string PlainText(string html) => WebUtility.HtmlDecode(TagRegex().Replace(html, ""));

    /// <summary>改行を \n にそろえ、最後に改行を 1 つ付ける（標準入力として読むときに最後の行も ReadLine で読める）。</summary>
    private static string Normalize(string s)
    {
        s = s.Replace("\r\n", "\n").Trim('\n');
        return s == "" ? "" : s + "\n";
    }
}
