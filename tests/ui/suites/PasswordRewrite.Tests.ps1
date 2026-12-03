# 項目ごとに別のパスワードが付いた ZIP の書き換えは止め、書庫を元のまま残す (#442)。
# 書庫は PasswordItems と同じもの (a.txt と c.txt はパスワード one、sub/b.txt と sub/inner.zip は two)。
# 前は、SharpZipLib の英語の例外の文で「処理中に問題が発生しました」と出ていた。
# 中身が書き換えられた AES の書庫では、Expzip はパスワードではなくデータが壊れていると知らせ、覚えたパスワードを忘れる (#452)。
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordRewrite'
Set-Settings
. "$PSScriptRoot\PasswordItems.Shared.ps1"

$reason = 'sub/b.txt は、入力したパスワードで読めません。項目ごとにパスワードが違う書庫は、書き換えられません。'

function Test-SameBytes([byte[]]$Before, [string]$Path) {
    return [System.Linq.Enumerable]::SequenceEqual($Before, [byte[]][System.IO.File]::ReadAllBytes($Path))
}

function Find-TreeItem($App, [string]$Name) {
    $tree = ById $App.Window 'FolderTree'
    return ByType $tree $script:ControlType::TreeItem | Where-Object {
        $text = ByType $_ $script:ControlType::Text | Select-Object -First 1
        $text -and $text.Current.Name -eq $Name
    } | Select-Object -First 1
}

# 一覧の行をつかんでツリーの節へ運ぶ。途中や落としたあとにウィンドウが出ても運び終えるよう、マウスは別のスレッドで直接動かす
function Move-RowToTreeDirect($App, [string]$Row, [string]$Folder) {
    Focus-App $App
    $from = (ByName (Find-Row $App $Row) $Row).Current.BoundingRectangle
    $to = (ByName (Find-TreeItem $App $Folder) $Folder).Current.BoundingRectangle
    $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
        [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    return $thread.Join(15000)
}

# Win32 でパスワードのウィンドウを探して打ち込む。ドラッグの処理の中で出たウィンドウは、UI Automation では探せないことがある (#446)
function Enter-PasswordDirect($App, [string]$Text) {
    $dialog = [IntPtr]::Zero
    for ($i = 0; $i -lt 20 -and $dialog -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 500
        $dialog = [ExpzipPasswordItems.Mouse]::FindWindow($App.Process.Id, 'パスワード')
    }
    if ($dialog -eq [IntPtr]::Zero) { return $false }
    [ExpzipPasswordItems.Mouse]::SetForegroundWindow($dialog) | Out-Null
    Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait("$Text{ENTER}")
    return $true
}

# Win32 で知らせのウィンドウを探し、本文を返して OK で閉じる
function Close-NoticeDirect($App) {
    $box = [IntPtr]::Zero
    for ($i = 0; $i -lt 40 -and $box -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 500
        $box = [ExpzipPasswordItems.Mouse]::FindWindow($App.Process.Id, 'Expzip')
    }
    if ($box -eq [IntPtr]::Zero) { return $null }
    $text = [ExpzipPasswordItems.Mouse]::DialogText($box)
    [ExpzipPasswordItems.Mouse]::PostMessage($box, 0x0111, [IntPtr]1, [IntPtr]::Zero) | Out-Null
    Start-Sleep -Milliseconds 1500
    return $text
}

foreach ($kind in 'aes', 'zipcrypto') {
    $archive = Join-Path $script:Work "rewrite-$kind.zip"
    Copy-Item (Join-Path $PSScriptRoot "..\fixtures\password_items_$kind.zip") $archive
    $before = [System.IO.File]::ReadAllBytes($archive)
    $app = Start-Expzip @($archive)

    Section "$($kind): a.txt を one で削除する"
    Select-Row $app 'a.txt' | Out-Null
    Send-Keys $app '{DEL}'
    $box = Find-MessageBox $app
    if ($box) { Close-MessageBox $box 'はい(Y)' }
    $prompt = Enter-Password $app 'one'
    Check 'パスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app 30000
    $text = if ($box) { $box.Text } else { '' }
    Check '削除できないと知らせる' ($text.StartsWith('削除できませんでした。書庫の変更はありません。')) $text
    Check '理由は読めなかった項目と書き換えられないこと' ($text -match [regex]::Escape($reason)) $text
    Check '英語の文を出さない' ($text -notmatch 'Invalid|Exception|予期しない') $text
    if ($box) { Close-MessageBox $box 'OK' }
    Wait-Idle $app
    Check '書庫は元のまま' (Test-SameBytes $before $archive)
    Check '一覧に a.txt が残る' ((Get-RowNames $app) -contains 'a.txt') ((Get-RowNames $app) -join ', ')

    Section "$($kind): b.txt を書庫の中で移す"
    Enter-Sub $app
    # 1 回目は、つかんだ時点で b.txt に合うパスワードを尋ね、ドラッグを始めない (#438)。削除で one を忘れたので尋ねる
    Check 'マウスの操作が終わる' (Move-RowToTreeDirect $app 'b.txt' "rewrite-$kind.zip")
    Check 'つかんだ時点で尋ねる' (Enter-PasswordDirect $app 'two')
    Start-Sleep -Milliseconds 2500
    $status = try { Get-Status $app } catch { "(UI Automation に答えない: $_)" }
    Check 'もう一度ドラッグするよう知らせる' ($status -eq 'パスワードを確認しました。もう一度ドラッグしてください') $status

    # 2 回目は渡る。落としたあとの書き換えは書庫全体で確かめるので、two は合わずにもう一度尋ねる
    Check 'もう一度運ぶ' (Move-RowToTreeDirect $app 'b.txt' "rewrite-$kind.zip")
    Check '落としたあとに尋ねる' (Enter-PasswordDirect $app 'one')
    $text = Close-NoticeDirect $app
    Check '移動できないと知らせる' ($text -and $text.StartsWith('移動できませんでした。書庫の変更はありません。')) $text
    Check '理由は読めなかった項目と書き換えられないこと' ($text -match [regex]::Escape($reason)) $text
    Check '英語の文を出さない' ($text -notmatch 'Invalid|Exception|予期しない') $text
    Check 'Expzip が応答する' ([ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app.Process.MainWindowHandle))
    Check '書庫は元のまま' (Test-SameBytes $before $archive)

    Stop-Expzip $app -Force
}

# 中身が書き換えられた AES の書庫 (#452)。パスワードは合っているので、パスワードではなく壊れていると言う。
# 見本は a.txt と big.bin (乱数 4091 バイト) をパスワード one の AES-256 の Deflate で入れ、big.bin の暗号化された部分
# (4096 バイト) の 1 バイトを変えたもの。暗号化された部分が 4096 バイトのちょうど倍数だと、#452 の前は気付かずに書き直した
$archive = Join-Path $script:Work 'tampered-aes.zip'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\aes_tampered_4096.zip') $archive
$before = [System.IO.File]::ReadAllBytes($archive)
$damaged = 'big.bin のデータが壊れています。'
$app = Start-Expzip @($archive)

Section '中身が書き換えられた AES: a.txt を削除する'
Select-Row $app 'a.txt' | Out-Null
Send-Keys $app '{DEL}'
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
$prompt = Enter-Password $app 'one'
Check 'パスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
$box = Find-MessageBox $app 30000
$text = if ($box) { $box.Text } else { '' }
Check '削除できないと知らせる' ($text.StartsWith('削除できませんでした。書庫の変更はありません。')) $text
Check '理由はデータが壊れていること' ($text -match [regex]::Escape($damaged)) $text
Check 'パスワードのせいにしない' ($text -notmatch 'パスワード') $text
if ($box) { Close-MessageBox $box 'OK' }
Wait-Idle $app
Check '書庫は元のまま' (Test-SameBytes $before $archive)

Section '中身が書き換えられた AES: パスワードは忘れる'
# 違うパスワードが確かめの値を偶然通ったときも同じ知らせになるので、次の操作で入力し直せるよう忘れる
Check '名前の欄を開ける' (Rename-Row $app 'a.txt' 'renamed.txt')
$prompt = Enter-Password $app 'one'
Check 'パスワードを尋ね直す' ($prompt -match 'はパスワードで保護されています。') $prompt
$box = Find-MessageBox $app 30000
$text = if ($box) { $box.Text } else { '' }
Check '名前を変更できないと知らせる' ($text.StartsWith('名前を変更できませんでした。')) $text
Check '理由はデータが壊れていること' ($text -match [regex]::Escape($damaged)) $text
if ($box) { Close-MessageBox $box 'OK' }
Wait-Idle $app
Check '書庫は元のまま' (Test-SameBytes $before $archive)
Stop-Expzip $app -Force

# 見出しの欄が食い違う AES の書庫 (#452)。パスワードは合っているので、Expzip は展開と同じく、データが壊れていると知らせる。
# 見本は a.txt と big.bin (乱数 4091 バイト) をパスワード one の AES-256 の Deflate で入れ、big.bin (2 つ目) の
# ローカルの見出しの「展開に必要なバージョン」を 3.0 にしたもの。SharpZipLib は確かめの値を比べる前に開くのをやめる。
$archive = Join-Path $script:Work 'header-mismatch-aes.zip'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\aes_header_mismatch.zip') $archive
$before = [System.IO.File]::ReadAllBytes($archive)
$app = Start-Expzip @($archive)

Section '見出しが食い違う AES: a.txt を削除する'
Select-Row $app 'a.txt' | Out-Null
Send-Keys $app '{DEL}'
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
$prompt = Enter-Password $app 'one'
Check 'パスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
$box = Find-MessageBox $app 30000
$text = if ($box) { $box.Text } else { '' }
Check '削除できないと知らせる' ($text.StartsWith('削除できませんでした。書庫の変更はありません。')) $text
Check '理由はデータが壊れていること' ($text -match [regex]::Escape($damaged)) $text
Check 'パスワードのせいにしない' ($text -notmatch 'パスワード') $text
if ($box) { Close-MessageBox $box 'OK' }
Wait-Idle $app
Check '書庫は元のまま' (Test-SameBytes $before $archive)
Stop-Expzip $app -Force

Complete-Suite
