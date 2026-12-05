<#
HotaruCodeViz を起動して、UI Automation で操作し、スクリーンショットを撮って閉じる。

  pwsh -File drive.ps1 -Build -Dark -Do "sample:バブル; tab:ArrayTab; step:8; shot:a.png"

-Do に並べた手順を順に行う（書き方は SKILL.md）。
本物の settings.json は退避して、終わったら（失敗しても）元に戻す。
自分で起動したプロセスだけを操作する（ユーザーが開いているアプリには触らない）。
#>
param(
  [string[]]$Do = @(),
  [switch]$Build,
  [switch]$Dark,
  [switch]$Easy,
  [switch]$Retro,
  [string]$OutDir = (Join-Path $env:TEMP "HotaruCodeViz-drive\out"),
  [string]$ShotDir = (Join-Path $env:TEMP "HotaruCodeViz-drive\shots"),
  [switch]$NoMaximize
)
$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
$exe = Join-Path $OutDir "HotaruCodeViz.exe"

# ---- ビルド（ユーザーのアプリが bin をロックしていても困らないように、別のフォルダーへ） ----
if ($Build -or -not (Test-Path $exe)) {
  "build -> $OutDir"
  $log = dotnet build (Join-Path $repo "src") -p:OutDir="$OutDir\" -nologo -v:q 2>&1
  if ($LASTEXITCODE -ne 0) { $log; throw "build failed" }
}
New-Item -ItemType Directory -Force $ShotDir | Out-Null

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if (-not ("HotaruDrive.Win" -as [type])) {
  Add-Type @"
using System; using System.Runtime.InteropServices;
namespace HotaruDrive {
  public static class Win {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e);
  }
}
"@
}
$A = [System.Windows.Automation.AutomationElement]
$Scope = [System.Windows.Automation.TreeScope]
$CT = [System.Windows.Automation.ControlType]

# ---- 設定：本物を退避して、決まった状態から始める ----
$settings = Join-Path $env:APPDATA "HotaruCodeViz\settings.json"
$backup = Join-Path $env:TEMP "HotaruCodeViz-drive\settings.bak"
$hadSettings = Test-Path $settings
if ($hadSettings) { Copy-Item $settings $backup -Force }
New-Item -ItemType Directory -Force (Split-Path $settings) | Out-Null
$json = '{"Easy":' + "$($Easy.IsPresent)".ToLower() + ',"Dark":' + "$($Dark.IsPresent)".ToLower() + ',"Retro":' + "$($Retro.IsPresent)".ToLower() + '}'
[System.IO.File]::WriteAllText($settings, $json)

$proc = $null
try {
  $proc = Start-Process -FilePath $exe -PassThru
  $win = $null
  for ($i = 0; $i -lt 60 -and -not $win; $i++) {
    Start-Sleep -Milliseconds 500
    $proc.Refresh()
    if ($proc.HasExited) { throw "app exited (code $($proc.ExitCode))" }
    if ($proc.MainWindowHandle -ne 0) { $win = $A::FromHandle($proc.MainWindowHandle) }
  }
  if (-not $win) { throw "window not found" }
  if (-not $NoMaximize) { [HotaruDrive.Win]::ShowWindow($proc.MainWindowHandle, 3) | Out-Null }
  [HotaruDrive.Win]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
  Start-Sleep 1

  function Prop($p, $v) { New-Object System.Windows.Automation.PropertyCondition($p, $v) }

  # ツールバーに入りきらない項目は ⌄ のポップアップの中にあり、開くまで UI Automation に出てこない。
  # ⌄ には名前が無く、ツールバーの最初の子の Button がそれ。開いて、このプロセスのポップアップの中を探す
  function Get-OverflowButton {
    $tb = $win.FindFirst($Scope::Descendants, (Prop $A::ControlTypeProperty $CT::ToolBar))
    if (-not $tb) { return $null }
    $ov = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetFirstChild($tb)
    if (-not $ov -or $ov.Current.ControlType -ne $CT::Button -or $ov.Current.AutomationId -or -not $ov.Current.IsEnabled) { return $null }
    $ov
  }
  function Close-Overflow {
    $ov = Get-OverflowButton
    $tp = $null
    if ($ov -and $ov.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tp) -and $tp.Current.ToggleState -eq "On") {
      $tp.Toggle(); Start-Sleep -Milliseconds 300
    }
  }
  function Find-InOverflow([string]$id) {
    $ov = Get-OverflowButton
    if (-not $ov) { return $null }
    $tp = $null
    if ($ov.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tp)) { if ($tp.Current.ToggleState -ne "On") { $tp.Toggle() } }
    else { Click-El $ov }
    Start-Sleep -Milliseconds 500
    $mine = $A::RootElement.FindAll($Scope::Children, (Prop $A::ProcessIdProperty $proc.Id))
    foreach ($top in $mine) {
      $el = $top.FindFirst($Scope::Descendants, (Prop $A::AutomationIdProperty $id))
      if ($el) { return $el }
    }
    $null
  }

  # 名前（x:Name = AutomationId）で探す。見つからなければツールバーの ⌄ を開いてもう一度
  function Get-El([string]$id) {
    $el = $win.FindFirst($Scope::Descendants, (Prop $A::AutomationIdProperty $id))
    if (-not $el) { $el = Find-InOverflow $id }
    if (-not $el) { throw "element '$id' not found（tree で名前を確かめる）" }
    $el
  }
  function Get-Pat($el, $pattern) { $el.GetCurrentPattern($pattern::Pattern) }
  # 押せる状態になるまで待つ（ビルド中・実行中はボタンが無効になる。無効のまま Invoke すると「Unrecognized error」）
  function Wait-Enabled($el, [int]$timeoutMs = 60000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not $el.Current.IsEnabled) {
      if ($sw.ElapsedMilliseconds -gt $timeoutMs) { throw "'$($el.Current.AutomationId)' stayed disabled for $($timeoutMs / 1000)s" }
      Start-Sleep -Milliseconds 200
    }
  }
  function Invoke-Press($el) {
    Wait-Enabled $el
    try { (Get-Pat $el ([System.Windows.Automation.InvokePattern])).Invoke() }
    catch {
      # 押した直後に UI スレッドが重い処理（コンパイル）で止まると、押せていても UI Automation が時間切れを返す
      "  (invoke returned '$($_.Exception.InnerException.Message)'; continuing)"
      Start-Sleep 1
    }
  }
  function Read-El($el) {
    $vp = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) { return $vp.Current.Value }
    $tp = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tp)) { return "$($el.Current.Name) [$($tp.Current.ToggleState)]" }
    $rv = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$rv)) { return "$($rv.Current.Value)" }
    $el.Current.Name
  }
  function Click-El($el) {
    $r = $el.Current.BoundingRectangle
    [HotaruDrive.Win]::SetCursorPos([int]($r.X + [Math]::Min(30, $r.Width / 2)), [int]($r.Y + $r.Height / 2)) | Out-Null
    Start-Sleep -Milliseconds 100
    [HotaruDrive.Win]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); [HotaruDrive.Win]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
  }
  function Save-Shot([string]$path, $el) {
    if (-not [System.IO.Path]::IsPathRooted($path)) { $path = Join-Path $ShotDir $path }
    Close-Overflow   # ⌄ のポップアップが開いたまま写らないように
    [HotaruDrive.Win]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 300
    $r = $el.Current.BoundingRectangle
    # 最大化したウィンドウは画面の外に 8px ほどはみ出すので、その分を切り落とす
    $x = [int]$r.X; $y = [int]$r.Y; $w = [int]$r.Width; $h = [int]$r.Height
    if ($el -eq $win -and $x -lt 0) { $inset = -$x; $x += $inset; $y += $inset; $w -= 2 * $inset; $h -= 2 * $inset }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($x, $y, 0, 0, $bmp.Size)
    $g.Dispose(); $bmp.Save($path); $bmp.Dispose()
    "shot: $path"
  }
  function Get-Items($el) {
    $el.FindAll($Scope::Descendants, (New-Object System.Windows.Automation.OrCondition(
      (Prop $A::ControlTypeProperty $CT::ListItem), (Prop $A::ControlTypeProperty $CT::DataItem), (Prop $A::ControlTypeProperty $CT::TreeItem))))
  }

  # pwsh -File からは配列で渡せないので「;」区切りの 1 つの文字列でも受ける
  $steps = $Do | ForEach-Object { $_ -split ";" } | ForEach-Object { $_.Trim() } | Where-Object { $_ }
  foreach ($step in $steps) {
    "> $step"
    $verb, $arg = $step -split ":", 2
    switch ($verb) {
      "press" {   # press:StepButton  /  press:StepButton*8
        $id, $n = $arg -split "\*"; $n = if ($n) { [int]$n } else { 1 }
        for ($k = 0; $k -lt $n; $k++) { Invoke-Press (Get-El $id); Start-Sleep -Milliseconds 600 }
      }
      "step" { for ($k = 0; $k -lt [int]$arg; $k++) { Invoke-Press (Get-El "StepButton"); Start-Sleep -Milliseconds 600 } }
      "toggle" { (Get-Pat (Get-El $arg) ([System.Windows.Automation.TogglePattern])).Toggle(); Start-Sleep 1 }
      "check" {   # check:WatchCheck=on / off
        $id, $want = $arg -split "="
        $tp = Get-Pat (Get-El $id) ([System.Windows.Automation.TogglePattern])
        $on = $want -eq "on"
        if (($tp.Current.ToggleState -eq "On") -ne $on) { $tp.Toggle(); Start-Sleep 1 }
      }
      "tab" { (Get-Pat (Get-El $arg) ([System.Windows.Automation.SelectionItemPattern])).Select(); Start-Sleep 2 }
      "sample" {   # 図鑑から、名前に arg を含む最初のサンプルを読み込む
        $combo = Get-El "SampleCombo"
        (Get-Pat $combo ([System.Windows.Automation.ExpandCollapsePattern])).Expand(); Start-Sleep -Milliseconds 400
        $item = $null
        foreach ($it in (Get-Items $combo)) { if ($it.Current.Name -like "*$arg*") { $item = $it; break } }
        if (-not $item) { $names = (Get-Items $combo | ForEach-Object { $_.Current.Name }) -join " / "; throw "sample '$arg' not found: $names" }
        (Get-Pat $item ([System.Windows.Automation.SelectionItemPattern])).Select()
        (Get-Pat $combo ([System.Windows.Automation.ExpandCollapsePattern])).Collapse()
        Start-Sleep 2
      }
      "code" { (Get-Pat (Get-El "SourceBox") ([System.Windows.Automation.ValuePattern])).SetValue([System.IO.File]::ReadAllText($arg)); Start-Sleep 1 }
      "input" { (Get-Pat (Get-El "InputBox") ([System.Windows.Automation.ValuePattern])).SetValue([System.IO.File]::ReadAllText($arg)); Start-Sleep -Milliseconds 300 }
      "set" {   # set:SpeedSlider=0  /  set:NsBox=10,100（入力欄やスライダーの値）
        $id, $v = $arg -split "=", 2
        $el = Get-El $id
        $rv = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$rv)) { $rv.SetValue([double]$v) }
        else { (Get-Pat $el ([System.Windows.Automation.ValuePattern])).SetValue($v) }
        Start-Sleep -Milliseconds 300
      }
      "select" {  # select:SugarList=0（一覧の n 番目を選ぶ）
        $id, $n = $arg -split "="
        $items = Get-Items (Get-El $id)
        if ($items.Count -le [int]$n) { throw "$id has only $($items.Count) items" }
        (Get-Pat $items[[int]$n] ([System.Windows.Automation.SelectionItemPattern])).Select(); Start-Sleep 1
      }
      "click" {   # click:SugarList=0 は一覧の n 番目、click:Id は要素そのものを本物のマウスでクリック
        $id, $n = $arg -split "="
        $el = Get-El $id
        if ($null -ne $n) { $el = (Get-Items $el)[[int]$n] }
        Click-El $el; Start-Sleep 1
      }
      "wait" { Start-Sleep -Milliseconds ([int]$arg) }
      "waitfor" { # waitfor:StatusText~終了（最大 30 秒。=～ ではなく ~ で「含む」）
        $id, $text = $arg -split "~", 2
        $ok = $false
        for ($k = 0; $k -lt 120 -and -not $ok; $k++) { if ((Read-El (Get-El $id)) -like "*$text*") { $ok = $true } else { Start-Sleep -Milliseconds 250 } }
        if (-not $ok) { throw "timeout: $id does not contain '$text' (now: $(Read-El (Get-El $id)))" }
      }
      "read" { "${arg}: $(Read-El (Get-El $arg))" }
      "items" {
        $el = Get-El $arg
        $ec = $null
        $isCombo = $el.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$ec) -and $el.Current.ControlType -eq $CT::ComboBox
        if ($isCombo) { $ec.Expand(); Start-Sleep -Milliseconds 400 }
        $i = 0
        foreach ($it in (Get-Items $el)) {
          $name = $it.Current.Name
          if ($name.Length -gt 100) { $name = $name.Substring(0, 100) + "…" }
          "[$i] $name"; $i++
        }
        if ($isCombo) { $ec.Collapse() }
      }
      "shot" {    # shot:a.png（ウィンドウ全体）  shot:a.png@ArrayPanel（その要素だけ）
        $path, $id = $arg -split "@", 2
        Save-Shot $path $(if ($id) { Get-El $id } else { $win })
      }
      "tree" {    # 名前の付いた要素の一覧（何を押せるか調べるとき）。tree:Button で種類を絞る
        $all = $win.FindAll($Scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($el in $all) {
          $c = $el.Current
          # コントロールのテンプレートの部品（スクロールバーのボタンなど）は飛ばす
          if (-not $c.AutomationId -or $c.AutomationId -match '^(PART_|Decrease|Increase|Page(Up|Down|Left|Right)$|Thumb|HorizontalScrollBar|VerticalScrollBar)') { continue }
          $type = $c.ControlType.ProgrammaticName -replace "ControlType\.", ""
          if ($arg -and $type -ne $arg) { continue }
          $name = if ($c.Name.Length -gt 40) { $c.Name.Substring(0, 40) + "…" } else { $c.Name }
          "{0,-22} {1,-10} {2}{3}" -f $c.AutomationId, $type, $name, $(if ($c.IsOffscreen) { "  (offscreen)" } else { "" })
        }
      }
      default { throw "unknown step '$step'" }
    }
  }
  "status: $(Read-El (Get-El 'StatusText'))"
}
finally {
  if ($proc -and -not $proc.HasExited) { $proc | Stop-Process -Force; $proc.WaitForExit(5000) | Out-Null }
  if ($hadSettings) { Copy-Item $backup $settings -Force } elseif (Test-Path $settings) { Remove-Item $settings }
}
