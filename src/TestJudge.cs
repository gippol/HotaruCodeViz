namespace HotaruCodeViz;

/// <summary>テストケースの出力を、期待する出力と比べる。</summary>
public static class TestJudge
{
    /// <summary>
    /// 行ごとに比べる。行末の空白（と \r）と、最後の空行は無視する（競技プログラミングのジャッジと同じくらいのゆるさ）。
    /// 違ったときは、最初に違う行の番号（1 から）を返す。同じなら 0。
    /// </summary>
    public static int FirstDifference(string expected, string actual)
    {
        var e = Lines(expected);
        var a = Lines(actual);
        int n = Math.Max(e.Count, a.Count);
        for (int i = 0; i < n; i++)
        {
            string? x = i < e.Count ? e[i] : null;
            string? y = i < a.Count ? a[i] : null;
            if (x != y) return i + 1;
        }
        return 0;
    }

    public static List<string> Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd(' ', '\t', '\r')).ToList();
        while (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>違った行の説明（「3 行目　期待: 5　実際: 4」のような 1 行）。</summary>
    public static string DescribeDifference(string expected, string actual, int line)
    {
        var e = Lines(expected);
        var a = Lines(actual);
        string Show(List<string> lines) => line - 1 < lines.Count ? $"「{Shorten(lines[line - 1])}」" : "（行がない）";
        return $"{line} 行目が違います　期待: {Show(e)}　実際: {Show(a)}";
    }

    private static string Shorten(string s) => s.Length <= 60 ? s : s[..60] + "…";
}
