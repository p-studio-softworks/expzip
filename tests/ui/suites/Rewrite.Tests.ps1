# 書庫の書き換えで、断るとき・尋ねるとき・結果を知らせるときの文と順 (#552)
# 移動先に同じ名前があるとき、移す項目どうしや追加する項目どうしに同じ名前があるとき (#570)、
# 同じ名前の項目がもともと 2 個ある書庫 (#570)、追加で同じ名前があるときの答え方、追加の結果のダイアログ、パスワードを尋ねる順
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'Rewrite'
Set-Settings

$secret = 'Kagi-2026'

function Hash([string]$Path) { return (Get-FileHash -Algorithm SHA256 $Path).Hash }

# 書庫の中の 1 個の中身
function Read-ZipText([string]$Path, [string]$Name) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $reader = New-Object System.IO.StreamReader ($zip.GetEntry($Name).Open())
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    }
    finally { $zip.Dispose() }
}

function New-Source([string]$Name, [string]$Text) {
    $folder = Join-Path $script:Work '足すもの'
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $path = Join-Path $folder $Name
    [System.IO.File]::WriteAllText($path, $Text)
    return $path
}

# ツリーの項目。自分の名前 (最初の字) で探す
function Find-TreeItem($App, [string]$Name) {
    $tree = ById $App.Window 'FolderTree'
    return ByType $tree $script:ControlType::TreeItem | Where-Object {
        $text = ByType $_ $script:ControlType::Text | Select-Object -First 1
        $text -and $text.Current.Name -eq $Name
    } | Select-Object -First 1
}

# 一覧の行をつかんで、ツリーのフォルダーへ運ぶ。選んでいる行が全部移る。知らせやパスワードのウィンドウは待たない
function Move-RowToTree($App, [string]$Row, [string]$Folder) {
    Focus-App $App
    $target = Find-TreeItem $App $Folder
    if ($null -eq $target) { Check "ツリーに $Folder がある" $false; return }
    $from = (ByName (Find-Row $App $Row) $Row).Current.BoundingRectangle
    $to = (ByName $target $Folder).Current.BoundingRectangle
    Invoke-MouseDrag ([int]($from.X + $from.Width / 2)) ([int]($from.Y + $from.Height / 2)) `
        ([int]($to.X + $to.Width / 2)) ([int]($to.Y + $to.Height / 2))
}

# 一覧の下の空いたところへ落とす。行の上に落とさない
function Drop-OnList($App, [string[]]$Paths) {
    Focus-App $App
    $rect = (ById $App.Window 'EntryList').Current.BoundingRectangle
    Invoke-Drop $Paths ([int]($rect.X + $rect.Width / 2)) ([int]($rect.Bottom - 30)) | Out-Null
}

function Set-ZipPassword([string]$Archive) {
    $app = Start-Expzip @($Archive)
    Push (ById $app.Window 'PasswordButton')
    $dialog = Find-Window $app 'パスワード'
    if ($dialog) { Send-PasswordKeys $dialog $secret }
    Wait-Idle $app
    Check 'パスワードを設定する' ((Get-Status $app) -match 'パスワードを設定しました') (Get-Status $app)
    Stop-Expzip $app
}

function Test-MessageBoxShown($App) {
    return [bool](Get-AppWindows $App | Where-Object { $_.Current.ClassName -eq '#32770' })
}

# 知らせの文を確かめて、ボタンで閉じる
function Check-Box($App, [string]$Label, [string]$Expected, [string]$Buttons, [string]$Answer) {
    $box = Find-MessageBox $App 30000
    Check $Label ($box -and $box.Text -eq $Expected) $(if ($box) { $box.Text } else { '出ない' })
    if ($box) {
        Check "$($Label): ボタン" (($box.Buttons -join ',') -eq $Buttons) ($box.Buttons -join ',')
        Close-MessageBox $box $Answer
    }
    Wait-Idle $App
}

$moveRefused = "移動先に同じ名前の項目があります。`n`n  a.txt`n`n名前を変更してから移動してください。"
$sameNamesRefused = "移動する項目の中に、同じ名前の項目があります。`n`n  x.txt`n`n別々のフォルダーへ移動するか、名前を変更してから移動してください。"
$confirmOne = "同じ名前の項目が書庫内に 1 個あります。置き換えますか?`n`n  a.txt`n`n「いいえ」を選ぶと、それらは置き換えません。"

Section '移動先に同じ名前がある'
$archive = New-TestZip (Join-Path $script:Work 'move.zip') ([ordered]@{
    'a.txt' = 'top-a'; 'docs/A.TXT' = 'docs-a'; 'docs/b.txt' = 'docs-b'
})
$before = Hash $archive
$app = Start-Expzip @($archive)
Move-RowToTree $app 'a.txt' 'docs'
Check-Box $app '大文字と小文字だけの違いでも断る' $moveRefused 'OK' 'OK'
Check '書庫は元のまま' ((Hash $archive) -eq $before)
Check '見ている場所は変わらない' ((Get-RowNames $app) -contains 'a.txt') ((Get-RowNames $app) -join ', ')
Stop-Expzip $app

Section '移す項目どうしに同じ名前がある (#570)'
# 検索の結果で、別々のフォルダーの a/x.txt と b/x.txt を選び、ツリーの c へ運ぶ。一緒に移すと片方の中身が失われる
$archive = New-TestZip (Join-Path $script:Work 'same.zip') ([ordered]@{
    'a/x.txt' = 'a-x'; 'b/x.txt' = 'b-x'; 'c/keep.txt' = 'keep'
})
$before = Hash $archive
$app = Start-Expzip @($archive)
Send-Keys $app '^f'
Send-Keys $app 'x.txt'
Wait-Until { (Get-RowNames $app).Count -eq 2 } | Out-Null
Check '検索の結果に 2 個出る' (((Get-RowNames $app) -join ', ') -eq 'x.txt, x.txt') ((Get-RowNames $app) -join ', ')
Select-Row $app 'x.txt' | Out-Null
Send-Keys $app '^a'
Move-RowToTree $app 'x.txt' 'c'
Check-Box $app '同じ名前を 1 回だけ挙げて断る' $sameNamesRefused 'OK' 'OK'
Check '書庫は元のまま' ((Hash $archive) -eq $before)
Stop-Expzip $app

Section '追加する項目どうしに同じ名前がある (#570)'
# 別々のフォルダーの x.txt と、別々のフォルダーの docs (中身の名前は重ならない) を落とす。書庫にある項目との重なりを尋ねる前に断る
$sameFolder = Join-Path $script:Work '同じ名前'
foreach ($relative in 'A\x.txt', 'B\x.txt', 'A\docs\f.txt', 'B\docs\g.txt') {
    $path = Join-Path $sameFolder $relative
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    [System.IO.File]::WriteAllText($path, $relative)
}
$archive = New-TestZip (Join-Path $script:Work 'add-same.zip') ([ordered]@{ 'x.txt' = 'old-x'; 'keep.txt' = 'keep' })
$before = Hash $archive
$app = Start-Expzip @($archive)
Drop-OnList $app @((Join-Path $sameFolder 'A\x.txt'), (Join-Path $sameFolder 'B\x.txt'))
Check-Box $app 'ファイルどうしを断り、置き換えるかは尋ねない' (
    "追加する項目の中に、同じ名前の項目があります。`n`n  x.txt`n`n別々のフォルダーへ追加するか、名前を変更してから追加してください。") 'OK' 'OK'
Check 'ほかの知らせは出ない' (-not (Test-MessageBoxShown $app))
Drop-OnList $app @((Join-Path $sameFolder 'A\docs'), (Join-Path $sameFolder 'B\docs'))
Check-Box $app '中身の名前が重ならないフォルダーどうしも断る' (
    "追加する項目の中に、同じ名前の項目があります。`n`n  docs`n`n別々のフォルダーへ追加するか、名前を変更してから追加してください。") 'OK' 'OK'
Check '書庫は元のまま' ((Hash $archive) -eq $before)
Stop-Expzip $app

Section '同じ名前の項目がもともと 2 個ある書庫 (#570)'
# ほかのツールで作った書庫。書き換えの部品が書き換えを始められないので、理由を知らせて書庫を変えない
$duplicated = Join-Path $script:Work 'duplicated.zip'
$stream = [System.IO.File]::Open($duplicated, 'CreateNew')
$zip = New-Object System.IO.Compression.ZipArchive ($stream, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($name in 'dup.txt', 'dup.txt', 'top.txt') {
        $writer = New-Object System.IO.StreamWriter ($zip.CreateEntry($name).Open())
        try { $writer.Write($name) } finally { $writer.Dispose() }
    }
}
finally { $zip.Dispose(); $stream.Dispose() }
$before = Hash $duplicated
$app = Start-Expzip @($duplicated)
Rename-Row $app 'top.txt' 'renamed.txt' | Out-Null
Check-Box $app '名前の変更は理由を知らせて止める' (
    "名前を変更できませんでした。書庫の変更はありません。`n`nこの書庫には、同じフォルダーに同じ名前の項目が 2 個以上あるため、書き換えられません。") 'OK' 'OK'
Check '書庫は元のまま' ((Hash $duplicated) -eq $before)
Check 'Expzip は動いたまま' (-not $app.Process.HasExited)
Stop-Expzip $app

Section '名前の変更と新しいフォルダーの結果'
$archive = New-TestZip (Join-Path $script:Work 'names.zip') ([ordered]@{
    'a.txt' = 'a'; 'docs/b.txt' = 'b'; 'docs/c.txt' = 'c'; '新しいフォルダー/x.txt' = 'x'
})
$app = Start-Expzip @($archive)
Rename-Row $app 'a.txt' 'A.txt' | Out-Null
Wait-Idle $app
Check '大文字と小文字だけを変えられる' ((Get-ZipNames $archive) -ccontains 'A.txt') ((Get-ZipNames $archive) -join ', ')
Check '戻せることは添えない' ((Get-Status $app) -eq '1 個の項目の名前を変更しました') (Get-Status $app)
Rename-Row $app 'docs' 'papers' | Out-Null
Wait-Idle $app
Check 'フォルダーは中身の数を言う' ((Get-Status $app) -eq '2 個の項目の名前を変更しました') (Get-Status $app)
Rename-Row $app 'papers' 'a/b' | Out-Null
Check-Box $app '区切りの文字を断る' '名前に \ と / は使用できません。' 'OK' 'OK'
Rename-Row $app 'papers' '..' | Out-Null
Check-Box $app '.. を断る' 'その名前は使用できません。' 'OK' 'OK'
Select-Row $app 'A.txt' | Out-Null
Send-Keys $app '^+n'
Wait-Idle $app
Check '空いている番号を付ける' ((Get-ZipNames $archive) -contains '新しいフォルダー (2)/') ((Get-ZipNames $archive) -join ', ')
Check '作ったと言う' ((Get-Status $app) -eq '「新しいフォルダー (2)」を作成しました') (Get-Status $app)
Stop-Expzip $app

Section '追加で同じ名前がある'
$archive = New-TestZip (Join-Path $script:Work 'add.zip') ([ordered]@{ 'a.txt' = 'old-a' })
$newA = New-Source 'a.txt' 'new-a'
$newB = New-Source 'b.txt' 'new-b'
$before = Hash $archive
$app = Start-Expzip @($archive)

Drop-OnList $app @($newA, $newB)
Check-Box $app 'キャンセル' $confirmOne 'はい(Y),いいえ(N),キャンセル' 'キャンセル'
Check 'キャンセルなら書庫は元のまま' ((Hash $archive) -eq $before)
Check 'キャンセルなら結果を出さない' (-not (Test-MessageBoxShown $app))

Drop-OnList $app @($newA, $newB)
Check-Box $app 'いいえ' $confirmOne 'はい(Y),いいえ(N),キャンセル' 'いいえ(N)'
$box = Find-MessageBox $app 30000
Check '残したファイルがあれば結果を出す' (
    $box -and $box.Text -eq "追加したファイル: 1 個`n置き換えずそのまま残したファイル: 1 個") $(if ($box) { $box.Text } else { '出ない' })
Check '結果を出している間のステータスバー' ((Get-Status $app) -eq '1 個のファイルを追加しました') (Get-Status $app)
if ($box) { Close-MessageBox $box 'OK' }
Wait-Idle $app
Check 'いいえなら元の中身が残る' ((Read-ZipText $archive 'a.txt') -eq 'old-a') (Read-ZipText $archive 'a.txt')
Check '同じ名前の無いものは入る' ((Get-ZipNames $archive) -contains 'b.txt') ((Get-ZipNames $archive) -join ', ')

Drop-OnList $app @($newA)
Check-Box $app 'はい' $confirmOne 'はい(Y),いいえ(N),キャンセル' 'はい(Y)'
Check 'はいなら置き換わる' ((Read-ZipText $archive 'a.txt') -eq 'new-a') (Read-ZipText $archive 'a.txt')
Check 'うまくいけば結果のダイアログを出さない' (-not (Test-MessageBoxShown $app))

Section '一部を追加できない'
$busy = New-Source 'busy.txt' 'busy'
$ok = New-Source 'ok.txt' 'ok'
$holder = [System.IO.File]::Open($busy, 'Open', 'Read', 'None')
try {
    Drop-OnList $app @($busy, $ok)
    $box = Find-MessageBox $app 30000
    Check '追加できなかったものを挙げる' (
        $box -and $box.Text -eq "追加したファイル: 1 個`n`n追加できなかった項目: 1 個`n  $busy … $busy は、ほかのプログラムが使用中のためアクセスできません。") $(if ($box) { $box.Text } else { '出ない' })
    if ($box) { Close-MessageBox $box 'OK' }
    Wait-Idle $app
}
finally { $holder.Dispose() }
$names = Get-ZipNames $archive
Check 'ほかのファイルは入る' ($names -contains 'ok.txt' -and $names -notcontains 'busy.txt') ($names -join ', ')
Check '読み直したあとは、追加したことを言わない' ((Get-Status $app) -notmatch '追加') (Get-Status $app)

Section '使用中で追加できない'
# ほかのプログラムが、読むことだけを許して書庫を開いている
$before = Hash $archive
$opened = Get-Status $app
$late = New-Source 'late.txt' 'late'
$holder = [System.IO.File]::Open($archive, 'Open', 'Read', 'Read')
try {
    Drop-OnList $app @($late)
    Check-Box $app '追加できないと知らせる' (
        "書庫に追加できませんでした。書庫の変更はありません。`n`n$archive は、ほかのプログラムが使用中のためアクセスできません。") 'OK' 'OK'
}
finally { $holder.Dispose() }
Check '書庫は元のまま' ((Hash $archive) -eq $before)
Check '失敗しても読み直し、開いたときの知らせに戻る' ((Get-Status $app) -eq $opened) "$(Get-Status $app) / $opened"
Stop-Expzip $app

# どの操作でも初めにパスワードを尋ねるよう、操作ごとに起動し直す (開いている間は覚えている)
Section 'パスワード付きの書庫で尋ねる順'
$locked = New-TestZip (Join-Path $script:Work 'locked.zip') ([ordered]@{
    'a.txt' = 'top-a'; 'top.txt' = 'top'; 'docs/a.txt' = 'docs-a'
})
Set-ZipPassword $locked
$before = Hash $locked

$app = Start-Expzip @($locked)
Rename-Row $app 'a.txt' 'top.txt' | Out-Null
Check '名前の変更: 重なりを先に断り、パスワードを尋ねない' (
    (Test-MessageBoxShown $app) -and $null -eq (Find-Window $app 'パスワード' 1500))
Check-Box $app '名前の変更の断り' 'このフォルダーには既に「top.txt」が存在します。' 'OK' 'OK'
Check '断ったあともパスワードを尋ねない' ($null -eq (Find-Window $app 'パスワード' 1500))

Move-RowToTree $app 'a.txt' 'docs'
$dialog = Find-Window $app 'パスワード'
Check '移動: 先にパスワードを尋ねる' ($dialog -and -not (Test-MessageBoxShown $app))
if ($dialog) { Send-PasswordKeys $dialog $secret }
Check-Box $app '移動の断り' $moveRefused 'OK' 'OK'
Stop-Expzip $app

$app = Start-Expzip @($locked)
Drop-OnList $app @($newA)
$dialog = Find-Window $app 'パスワード'
Check '追加: 先にパスワードを尋ねる' ($dialog -and -not (Test-MessageBoxShown $app))
if ($dialog) { Send-PasswordKeys $dialog $secret }
Check-Box $app '追加の問い' $confirmOne 'はい(Y),いいえ(N),キャンセル' 'キャンセル'
Check 'どれも書庫は元のまま' ((Hash $locked) -eq $before)
Stop-Expzip $app

Complete-Suite
