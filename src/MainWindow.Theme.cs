using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HotaruCodeViz;

// 表示の切り替え：ダークモード・RPG 風・かんたんモード（設定は次に開いたときも残す）
public partial class MainWindow
{
    private sealed record ViewSettings(bool Easy = false, bool Dark = false, bool Retro = false);

    private static readonly string SettingsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HotaruCodeViz", "settings.json");

    private bool _applyingSettings;

    /// <summary>InitializeComponent の前に呼ぶ：XAML の色が最初から正しいテーマになるように。</summary>
    private static ViewSettings LoadSettings()
    {
        ViewSettings settings;
        try
        {
            settings = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<ViewSettings>(File.ReadAllText(SettingsPath)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settings = new(); // 壊れていたら初期設定で開く
        }
        SetTheme(settings.Dark, settings.Retro);
        return settings;
    }

    /// <summary>InitializeComponent のあとに呼ぶ：スイッチと画面を設定に合わせる。</summary>
    private void ApplySettings(ViewSettings settings)
    {
        _applyingSettings = true;
        DarkCheck.IsChecked = settings.Dark;
        RetroCheck.IsChecked = settings.Retro;
        EasyCheck.IsChecked = settings.Easy;
        _applyingSettings = false;
        ApplyRetroWindow(settings.Retro);
        ApplyEasyMode(settings.Easy);
        Palette.Changed += OnThemeChanged;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new ViewSettings(EasyCheck.IsChecked == true, DarkCheck.IsChecked == true, RetroCheck.IsChecked == true)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 保存できなくても、今の画面の切り替えはそのまま使える
        }
    }

    // ================= ダークモード =================

    private void DarkCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingSettings) return;
        SetTheme(DarkCheck.IsChecked == true, RetroCheck.IsChecked == true);
        SaveSettings();
    }

    // ================= RPG 風 =================

    private void RetroCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingSettings) return;
        bool retro = RetroCheck.IsChecked == true;
        SetTheme(DarkCheck.IsChecked == true, retro);
        ApplyRetroWindow(retro);
        SaveSettings();
    }

    /// <summary>RPG 風のときだけ使うコントロールの見た目（黒地に白い枠・▶ のカーソル）。</summary>
    private static readonly ResourceDictionary RetroStyles = new() { Source = new Uri("pack://application:,,,/RetroTheme.xaml") };

    /// <summary>
    /// 標準のコントロール（ボタン・入力欄・スクロールバーなど）は、暗いときは WPF の Fluent テーマの暗い版に、
    /// RPG 風のときは RetroTheme.xaml の見た目に、明るいときは今までどおりの見た目（テーマなし）にする。
    /// 自分で描く図の色と字体は Palette が切り替える。
    /// </summary>
    private static void SetTheme(bool dark, bool retro)
    {
#pragma warning disable WPF0001 // ThemeMode はまだ試験的な API
        Application.Current.ThemeMode = dark && !retro ? ThemeMode.Dark : ThemeMode.None;
#pragma warning restore WPF0001
        var merged = Application.Current.Resources.MergedDictionaries;
        if (retro && !merged.Contains(RetroStyles)) merged.Add(RetroStyles);
        if (!retro) merged.Remove(RetroStyles);
        Palette.SetTheme(dark, retro);
    }

    /// <summary>RPG 風はいつも暗いので、ダークのスイッチは使えなくする。</summary>
    private void ApplyRetroWindow(bool retro) => DarkCheck.IsEnabled = !retro;

    /// <summary>テーマが変わったら、色を覚えている表示をすべて描き直す。</summary>
    private void OnThemeChanged()
    {
        UpdateButtons(); // ソース欄の地の色
        RecolorTree(AstView.Items);
        _graph.ClearCache();
        if (_graph.Root is { } root) _graph.Show(root, _graph.Collapse, ValueOf);
        if (_lastNode is not null) _graph.Highlight(_lastNode, Palette.Amber);

        ArrayPanel.InvalidateVisual();
        FlowPanel.InvalidateVisual();
        CallTree.InvalidateVisual();
        MemoryPanel.InvalidateVisual();
        DrawChart();
        DrawAlgoChart();

        // ソース欄に重ねる表示は、ソース欄の見た目（テンプレート）が入れ替わって並べ直されたあとに描く。
        // すぐに描くと、まだ行が 0 行のソース欄に行の位置を聞くことになる
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            DrawGutter();
            DrawSourceHighlight();
            DrawHeatmap();
        });

        // 書き換え後と IL は、色を付けた文字で作ってあるので作り直す
        InvalidateLowered();
        InvalidateIl();
        ShowLoweredTab();
        ShowIlTab();
        RedrawJit();
        DrawQueryMarks();
    }

    // ================= かんたんモード =================

    private void EasyCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingSettings) return;
        ApplyEasyMode(EasyCheck.IsChecked == true);
        SaveSettings();
    }

    /// <summary>かんたんモードで隠すもの（ツールバー）。実行・一時停止・ステップ・停止・図鑑・待ち時間・音は残す。</summary>
    private UIElement[] AdvancedTools =>
    [
        FastButton, DllButton,
        WatchCheck, ExprCheck, OverflowCheck, SoundSep,
        RecordCheck, HeatmapCheck, RecordSep,
        RecordVideoButton, RecordAudioButton,
    ];

    /// <summary>
    /// かんたんモード：ソース・変数ウォッチ・配列タブだけにする。
    /// 隠したチェックボックスの設定は変えない（戻したら元どおり）。ただし変数ウォッチは必ず出す。
    /// </summary>
    private void ApplyEasyMode(bool easy)
    {
        var visibility = easy ? Visibility.Collapsed : Visibility.Visible;
        foreach (var element in AdvancedTools) element.Visibility = visibility;
        TimelineBar.Visibility = visibility;
        QueryBar.Visibility = visibility;
        HeatOverlay.Visibility = visibility; // 「未実行」の札は、はじめての人には多すぎる

        foreach (var tab in ViewTabs.Items.OfType<TabItem>())
            if (tab != ArrayTab) tab.Visibility = visibility;
        if (easy)
        {
            ViewTabs.SelectedItem = ArrayTab;
            WatchCheck.IsChecked = true;
        }
    }
}
