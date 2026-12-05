using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace HotaruCodeViz;

// 📎 自分の DLL を読み込む：選んだ DLL を、コードの先頭に #r "…" として書き足す（解決と読み込みは UserReferences.cs）
public partial class MainWindow
{
    private void DllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _building)
        {
            StatusText.Text = "📎 DLL は、実行を止めてから足してください";
            return;
        }
        var text = SourceBox.Text;
        UserReferences.Mask(text, out var existing);
        var dialog = new OpenFileDialog
        {
            Title = "読み込む DLL を選ぶ（.NET の DLL。複数選べます）",
            Filter = ".NET の DLL (*.dll)|*.dll|すべてのファイル (*.*)|*.*",
            Multiselect = true,
            // すでに #r があれば、その DLL のフォルダから選び始める
            InitialDirectory = existing.Select(d => Path.GetDirectoryName(d.Path)).LastOrDefault(Directory.Exists) ?? "",
        };
        if (dialog.ShowDialog(this) != true) return;

        var known = existing.Where(d => d.Path is not null).Select(d => d.Path!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = dialog.FileNames.Where(f => known.Add(Path.GetFullPath(f))).ToList();
        if (added.Count == 0)
        {
            StatusText.Text = "📎 その DLL は、もう #r で書いてあります";
            return;
        }

        // 今ある #r の続きに書き足す（なければ 1 行目に）
        var newline = text.Contains("\r\n") || text.Length == 0 ? "\r\n" : "\n";
        int insertAt = existing.Count == 0 ? 0 : IndexAfterLine(text, existing.Max(d => d.Line));
        var lines = string.Concat(added.Select(f => $"#r \"{f}\"{newline}"));
        if (existing.Count == 0 && text.Length > 0) lines += newline; // コードとのあいだを 1 行あける
        if (insertAt == text.Length && insertAt > 0 && !text.EndsWith('\n')) lines = newline + lines;

        int caret = SourceBox.CaretIndex;
        SourceBox.Text = text.Insert(insertAt, lines);
        SourceBox.CaretIndex = caret >= insertAt ? caret + lines.Length : caret;
        SourceBox.ScrollToHome();

        // ブレークポイントは行番号（0 から）で覚えているので、書き足した行のぶん下へずらす
        bool atLineStart = insertAt == 0 || text[insertAt - 1] == '\n';
        int from = text.AsSpan(0, insertAt).Count('\n') + (atLineStart ? 0 : 1);
        ShiftBreakpoints(from, lines.Count(c => c == '\n'));

        var names = string.Join("、", added.Select(Path.GetFileName));
        StatusText.Text = $"📎 {names} を #r で書き足しました。中のクラスやメソッドが使えます（DLL の中は光りません）";
    }

    /// <summary>from 行目（0 から）より後ろのブレークポイントと、その条件・ヒットカウントを delta 行ずらす。</summary>
    private void ShiftBreakpoints(int from, int delta)
    {
        if (delta == 0 || _breakpoints.Count == 0) return;
        static int Move(int line, int from, int delta) => line >= from ? line + delta : line;

        var lines = _breakpoints.ToList();
        _breakpoints.Clear();
        foreach (var line in lines) _breakpoints.Add(Move(line, from, delta));

        // 全部取り出してから入れ直す（1 つずつ動かすと、動かした先の行のものを上書きしてしまう）
        var conditions = _breakpointConditions.ToList();
        _breakpointConditions.Clear();
        foreach (var (line, condition) in conditions) _breakpointConditions[Move(line, from, delta)] = condition;
        var rules = _hitCountRules.ToList();
        _hitCountRules.Clear();
        foreach (var (line, rule) in rules) _hitCountRules[Move(line, from, delta)] = rule;
        UpdateTracerBreakpoints();
        DrawGutter();
    }

    /// <summary>line 行目（1 から）の次の行の始まり。</summary>
    private static int IndexAfterLine(string text, int line)
    {
        int pos = 0;
        for (int i = 0; i < line; i++)
        {
            int nl = text.IndexOf('\n', pos);
            if (nl < 0) return text.Length;
            pos = nl + 1;
        }
        return pos;
    }
}
