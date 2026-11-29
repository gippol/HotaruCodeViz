using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace HotaruCodeViz;

// 表示の切り替え：ダークモードとかんたんモード（設定は次に開いたときも残す）
public partial class MainWindow
{
    private sealed record ViewSettings(bool Easy = false, bool Dark = false);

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
        SetTheme(settings.Dark);
        return settings;
    }

    /// <summary>InitializeComponent のあとに呼ぶ：スイッチと画面を設定に合わせる。</summary>
    private void ApplySettings(ViewSettings settings)
    {
        _applyingSettings = true;
        DarkCheck.IsChecked = settings.Dark;
        EasyCheck.IsChecked = settings.Easy;
        _applyingSettings = false;
        ApplyEasyMode(settings.Easy);
        Palette.Changed += OnThemeChanged;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new ViewSettings(EasyCheck.IsChecked == true, DarkCheck.IsChecked == true)));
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
        SetTheme(DarkCheck.IsChecked == true);
        SaveSettings();
    }

    /// <summary>
    /// 標準のコントロール（ボタン・入力欄・スクロールバーなど）は WPF の Fluent テーマの暗い版に、
    /// 明るいときは今までどおりの見た目（テーマなし）にする。自分で描く図の色は Palette が切り替える。
    /// </summary>
    private static void SetTheme(bool dark)
    {
#pragma warning disable WPF0001 // ThemeMode はまだ試験的な API
        Application.Current.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.None;
#pragma warning restore WPF0001
        Palette.SetDark(dark);
    }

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
        DrawGutter();
        DrawSourceHighlight();
        DrawHeatmap();
        DrawChart();

        // 書き換え後と IL は、色を付けた文字で作ってあるので作り直す
        InvalidateLowered();
        InvalidateIl();
        ShowLoweredTab();
        ShowIlTab();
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
        FastButton,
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
