# ドラッグで取り出した結果の知らせの文、優先順、ステータスバー (#552)
# 同じ名前になる項目と壊れた項目が両方あるとき、壊れた項目だけのとき、取り出さないリンクだけのとき、リンクとファイルを一緒に渡すとき
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'DragResult'
Set-Settings
. "$PSScriptRoot\PasswordItems.Shared.ps1"
Add-Type -AssemblyName System.IO.Compression

function Close-ExplorerWindow($Explorer) {
    [ExpzipUi.Native]::PostMessage([IntPtr]$Explorer.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Start-Sleep -Milliseconds 400
}

# 途中で止まった回が残したエクスプローラーを閉じる
$script:Automation::RootElement.FindAll($script:Scope::Children,
    (Condition $script:Automation::ClassNameProperty 'CabinetWClass')) |
    Where-Object { $_.Current.Name -match '^dragresult-' } |
    ForEach-Object { Close-ExplorerWindow $_ }

# 中身の目印を 1 文字変える。CRC が合わなくなる (圧縮せずに入れておく)
function Break-Content([string]$Path, [string]$Marker) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    $at = [Text.Encoding]::GetEncoding(28591).GetString($bytes).IndexOf($Marker, [StringComparison]::Ordinal)
    if ($at -lt 0) { throw "見つかりません: $Marker" }
    $bytes[$at] = $bytes[$at] -bxor 1
    [IO.File]::WriteAllBytes($Path, $bytes)
}

# 中央ディレクトリの項目を、Unix のシンボリックリンクにする。中身が指す先になる
function Set-UnixLink([string]$Path, [string]$Prefix) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    for ($i = 0; $i -le $bytes.Length - 46; $i++) {
        if ([BitConverter]::ToUInt32($bytes, $i) -ne 0x02014b50) { continue }
        $length = [BitConverter]::ToUInt16($bytes, $i + 28)
        if (-not [Text.Encoding]::UTF8.GetString($bytes, $i + 46, $length).StartsWith($Prefix)) { continue }
        $bytes[$i + 5] = 3                                                     # 作った環境: Unix
        [BitConverter]::GetBytes([uint32]2717843456).CopyTo($bytes, $i + 38)   # 0xA1FF0000: リンク、0777
    }
    [IO.File]::WriteAllBytes($Path, $bytes)
}

# 選んでいる行を全部つかんで運ぶ。知らせが出ても止まらないよう、マウスは別のスレッドで動かす
function Invoke-DragSelected($App, $Explorer, [string]$Row) {
    Focus-App $App
    $from = (ByName (Find-Row $App $Row) $Row).Current.BoundingRectangle
    $items = Find-One $Explorer (Condition $script:Automation::ClassNameProperty 'UIItemsView')
    $to = if ($items) { $items.Current.BoundingRectangle } else { $Explorer.Current.BoundingRectangle }
    $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
        [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    Check 'マウスの操作が終わる' ($thread.Join(15000))
}

# 知らせの文と、知らせを出している間のステータスバー
function Check-Notice($App, [string]$Label, [string]$Expected, [string]$Status) {
    $box = Find-MessageBox $App 15000
    Check $Label ($box -and $box.Text -eq $Expected) $(if ($box) { $box.Text } else { '出ない' })
    Check "$($Label): ステータスバー" ((Get-Status $App) -eq $Status) (Get-Status $App)
    if ($box) { Close-MessageBox $box 'OK' }
    Check "$($Label): 知らせは 1 回だけ" ($null -eq (Find-MessageBox $App 1500))
}

Section '同じ名前になる項目と壊れた項目が両方ある'
# [ordered]@{} は大文字と小文字を区別しないので、区別する辞書で渡す
$entries = New-Object System.Collections.Specialized.OrderedDictionary
$entries.Add('A.txt', 'upper')
$entries.Add('a.txt', 'lower')
$entries.Add('bad.txt', 'KOWARERU-NAKAMI')
$entries.Add('good.txt', 'good')
$archive = New-TestZip (Join-Path $script:Work 'both.zip') $entries @('bad.txt')
Break-Content $archive 'KOWARERU'
$app = Start-Expzip @($archive)
$folder = New-Folder 'dragresult-both'
$explorer = Open-Explorer $app $folder
Check 'エクスプローラーが開く' ($null -ne $explorer)
if ($explorer) {
    Select-Row $app 'good.txt' | Out-Null
    Send-Keys $app '^a'
    Invoke-DragSelected $app $explorer 'good.txt'
    Check-Notice $app '同じ名前のほうだけを知らせる' (
        "ほかの項目と同じ名前になる項目があるため、選んだ項目をドラッグでは展開できません。次の項目が入りません。`n  a.txt (ファイル)" +
        "`n`nツールバーの「展開」を使用してください。") '展開できません'
    Check '何も渡らない' (@(Get-ChildItem $folder).Count -eq 0)

    Section '壊れた項目だけ'
    Select-Row $app 'bad.txt' | Out-Null
    Invoke-DragSelected $app $explorer 'bad.txt'
    Check-Notice $app '展開できない項目を挙げる' (
        "展開できない項目があるため、選んだ項目をドラッグでは展開できません。`n`n書き込めなかったファイル: 1 個`n  bad.txt … 書庫のデータが壊れています。" +
        "`n`nツールバーの「展開」では、ほかの項目を展開して、展開できなかった項目を結果で確かめられます。") '展開できません'
    Check '何も渡らない' (@(Get-ChildItem $folder).Count -eq 0)
    Close-ExplorerWindow $explorer
}
Stop-Expzip $app -Force

# 書庫の外を指すリンクは取り出さない
$outside = 'このリンクは書庫の外を指しているため、展開しませんでした。'
$entries = [ordered]@{ 'memo.txt' = 'memo' }
foreach ($i in 1..6) { $entries["link$i"] = '../../outside' }
$archive = New-TestZip (Join-Path $script:Work 'links.zip') $entries
Set-UnixLink $archive 'link'
$app = Start-Expzip @($archive)
$folder = New-Folder 'dragresult-links'
$explorer = Open-Explorer $app $folder
Check 'エクスプローラーが開く' ($null -ne $explorer)
if ($explorer) {
    Section '取り出さないリンクだけ'
    Select-Row $app 'link1' | Out-Null
    Invoke-DragSelected $app $explorer 'link1'
    Check-Notice $app '取り出さなかったリンクを挙げる' (
        "次のリンクは取り出しませんでした。`n`n  link1: $outside`n`nリンクをリンクのまま取り出すには、「展開」を使用してください。") '展開できません'
    Check '何も渡らない' (@(Get-ChildItem $folder).Count -eq 0)

    Section 'リンクとファイルを一緒に'
    Select-Row $app 'memo.txt' | Out-Null
    Send-Keys $app '^a'
    Invoke-DragSelected $app $explorer 'memo.txt'
    $listed = (1..5 | ForEach-Object { "  link$($_): $outside" }) -join "`n"
    Check-Notice $app 'ファイルは渡し、取り出さなかったリンクを 5 個まで挙げる' (
        "次のリンクは取り出しませんでした。`n`n$listed`n`n  ほか 1 個`n`nリンクをリンクのまま取り出すには、「展開」を使用してください。") '1 個の項目を展開しました'
    Check 'ファイルだけが渡る' ((@(Get-ChildItem $folder | ForEach-Object { $_.Name }) -join ', ') -eq 'memo.txt') (@(Get-ChildItem $folder | ForEach-Object { $_.Name }) -join ', ')
    Close-ExplorerWindow $explorer
}
Stop-Expzip $app -Force

Complete-Suite
