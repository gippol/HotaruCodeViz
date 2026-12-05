---
name: drive-app
description: HotaruCodeViz を実際に起動して UI Automation で操作し、スクリーンショットを撮る。画面での動作確認・見た目の確認（ダーク / RPG 風 / かんたんモード・タブ・図）、「画面を見せて」「スクショ」と言われたときに使う。
---

# HotaruCodeViz を画面で動かす

`scripts/drive.ps1` が 1 回の実行で **ビルド → 起動 → 操作 → 撮影 → 終了 → 設定を戻す** まで行う。
手順は `-Do` に「;」区切りで並べる。

```powershell
pwsh -NoProfile -File .claude\skills\drive-app\scripts\drive.ps1 -Build -Dark -ShotDir <scratchpad>\shots `
  -Do "sample:バブル; tab:ArrayTab; step:8; read:WatchTitle; shot:array.png"
```

## 進め方

1. コードを変えたあとの最初の 1 回は `-Build` を付ける。出力は `%TEMP%\HotaruCodeViz-drive\out`（ユーザーが開いているアプリが `src\bin` をロックしていても困らない）。`-ShotDir` は scratchpad にする。
2. 何を押せるか分からなければ、まず `tree`（`tree:Button` などで種類を絞れる）と `items:<一覧>` で名前を調べる。名前は XAML の `x:Name`。
3. 確かめたい画面まで操作して `shot:`。**撮った PNG は必ず Read で見る**。図が空・崩れ・文字が読めない、は失敗。
4. 文字で分かることは `read:` で出して確かめる（ステータス・出力・変数ウォッチの見出しなど）。最後に `status:` が必ず出る。

終了時には（途中で失敗しても）プロセスを止め、`%APPDATA%\HotaruCodeViz\settings.json` を元に戻す。
起動時の設定は `-Dark` / `-Retro`（RPG 風）/ `-Easy` で決まる（付けなければ明るい・ふつうのモード）。

## 手順の書き方

| 手順 | 意味 |
|---|---|
| `sample:バブル` | 📚 図鑑から、名前にこの文字を含む最初のサンプルを読み込む（コード・入力・待ち時間も入る） |
| `code:<path>` / `input:<path>` | ソース欄 / 標準入力欄をファイルの中身にする |
| `press:RunButton` / `press:StepButton*5` | ボタンを押す（押せる状態になるまで最大 60 秒待つ） |
| `step:8` | ⏭ ステップを 8 回（1 回目はコンパイルから始まる） |
| `tab:IlTab` | 右側のタブを選ぶ |
| `toggle:X` / `check:WatchCheck=on` | チェックボックスを切り替える / オンかオフにそろえる |
| `set:SpeedSlider=0` / `set:NsBox=10,100` | スライダーや入力欄の値 |
| `select:SugarList=0` / `click:SugarList=0` | 一覧の n 番目を選ぶ / 本物のマウスでクリック（クリックで動く処理を確かめるときは click） |
| `waitfor:StatusText~実行終了` | その要素の文字がこれを含むまで待つ（最大 30 秒） |
| `read:X` / `items:X` | 要素の文字・値・オンオフ / 一覧の中身を出す |
| `shot:a.png` / `shot:a.png@ViewTabs` | ウィンドウ全体 / その要素だけを撮る |
| `wait:500` / `tree` | 待つ（ミリ秒） / 名前の付いた要素の一覧 |

よく使う流れ：

- 最後まで実行：`set:SpeedSlider=0; press:FastButton; waitfor:StatusText~実行終了`
- 実行が終わったときのステータスは `✅ 実行終了` / `⏹ 停止しました` / `💥 例外:`、コンパイルできなければ `コンパイルエラー`。

## はまりどころ

- **自分で描いているビュー**（`ArrayPanel`・`FlowPanel`・`CallTree`・`MemoryPanel`・構文グラフ・`ChartCanvas`）は UI Automation に出てこない。中身は `shot:x.png@ViewTabs`（右側のタブ全体）で撮って画像で確かめる。
- ダークモードでは Fluent のコントロールが大きく、ツールバーの右端（記録・ヒートマップ・🎬🎙 など）が ⌄ の中に隠れる。スクリプトは見つからない名前を ⌄ を開いて探し直すので、そのまま名前で指定してよい（撮影の前に ⌄ は閉じる）。
- `RecordVideoButton` / `RecordAudioButton` は本当に録画・録音を始めて、保存のダイアログを出す。確かめる必要があるときだけ押す。
- `code:` で自分のコードを入れたあとに `sample:` を選ぶと「置き換えますか？」のダイアログが出て止まる。サンプルを先に、自分のコードはあとに。
- かんたんモード（`-Easy`）では配列タブ以外のタブとツールバーの一部が隠れて、名前で探しても見つからない。
- 撮影は画面のコピーなので、撮る瞬間にウィンドウが前に出ている必要がある（スクリプトが前に出す）。ほかのウィンドウを操作中だと写り込むことがある。
