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

    Section "$($kind): b.txt を書庫の中で移す (#494、#446)"
    Enter-Sub $app
    # 書庫内の移動は一時展開せず 1 回で渡り、ドロップ完了後に書庫全体でパスワードを尋ねる。
    # #446 解消により、パスワード入力も失敗の知らせも UI Automation でそのまま扱える
    Check 'マウスの操作が終わる' (Move-RowToTreeDirect $app 'b.txt' "rewrite-$kind.zip")
    $prompt = Enter-Password $app 'one'
    Check '落としたあとにパスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app 30000
    $text = if ($box) { $box.Text } else { '' }
    Check '移動できないと知らせる' ($text -and $text.StartsWith('移動できませんでした。書庫の変更はありません。')) $text
    Check '理由は読めなかった項目と書き換えられないこと' ($text -match [regex]::Escape($reason)) $text
    Check '英語の文を出さない' ($text -notmatch 'Invalid|Exception|予期しない') $text
    if ($box) { Close-MessageBox $box 'OK' }
    Wait-Idle $app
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
Check '名前を変更できないと知らせる' ($text.StartsWith('名前を変更できませんでした。書庫の変更はありません。')) $text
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

Section '見出しが食い違う AES: big.bin だけを選んでハッシュ値を計算しても尋ね続けない (#465)'
Select-Row $app 'big.bin' | Out-Null
Check 'ハッシュ値を押せる' (Invoke-Menu $app 'ハッシュ値を計算')
$prompt = Enter-Password $app 'one'
Check 'パスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
Check '正しいパスワードで尋ね直さない' (Test-NoPasswordAsked $app)
$window = Find-Window $app 'ハッシュ値 - header-mismatch-aes.zip' 30000
Check 'ハッシュ値のウィンドウが開く' ($null -ne $window)
if ($window) {
    Wait-Until { (ById $window 'Headline').Current.Name -match '計算しました$' } 30000 | Out-Null
    $rows = @((ById $window 'HashList').FindAll($script:Scope::Children,
        (Condition $script:Automation::ControlTypeProperty $script:ControlType::DataItem)) | ForEach-Object { $_.Current.Name })
    Check 'big.bin は壊れていると出る' (($rows -join ' / ') -match ('big\.bin.*' + [regex]::Escape('書庫のデータが壊れています。'))) ($rows -join ' / ')
    Push (ById $window 'CloseButton')
}
Stop-Expzip $app -Force

Section 'タブを閉じたあとの編集ファイル書き戻しは平文で書き込まず案内する (#463)'
$closed463 = New-TestZip (Join-Path $script:Work 'closed-463.zip') ([ordered]@{
    'a.txt' = 'original A content'
    'b.txt' = 'original B content'
})
$secret463 = 'Kagi-2026'
$app = Start-Expzip @($closed463)
Push (ById $app.Window 'PasswordButton')
Enter-Password $app $secret463 | Out-Null
Wait-Idle $app
Stop-Expzip $app

$before463 = [System.IO.File]::ReadAllBytes($closed463)
$app = Start-Expzip @($closed463)
$notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
Select-Row $app 'a.txt' | Out-Null
Check 'a.txt を開く' (Invoke-Menu $app '開く')
Enter-Password $app $secret463 | Out-Null
Wait-Idle $app
Stop-NewNotepads $notepads
$temp463 = Find-Temp 'a.txt'
Check '一時ファイルがある' ($null -ne $temp463)

Send-Keys $app '^w'
Start-Sleep -Milliseconds 1000
Check 'タブが 0 個になる' ((Get-Tabs $app).Count -eq 0) ((Get-Tabs $app).Count)

if ($temp463) {
    $marker463 = 'EDITED-SECRET-463-MUST-BE-ENCRYPTED'
    Set-Content -LiteralPath $temp463.FullName -Value $marker463 -Encoding UTF8 -NoNewline
    $box = Find-MessageBox $app 10000
    Check 'タブ閉鎖の案内が出る' ($null -ne $box)
    if ($box) {
        Check 'タブが閉じられている理由と対処が出る' (
            ($box.Text -match 'closed-463\.zip のタブが閉じられているため、書庫に反映できません。') -and
            ($box.Text -match '開き直してから、もう一度保存するか')) $box.Text
        Close-MessageBox $box 'OK'
    }
    Check '書庫はバイト単位で元のまま' (Test-SameBytes $before463 $closed463)
    $rawClosed = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($closed463))
    Check '平文が書庫に入っていない' (-not $rawClosed.Contains($marker463))

    # 書庫を開き直してから再保存すると、暗号化されたまま反映される
    Push (ById $app.Window 'RecentButton') 900
    $recentMenu = Find-DropDown $app
    $reopenItem = if ($recentMenu) {
        ByType $recentMenu $script:ControlType::MenuItem | Where-Object { $_.Current.Name -match 'closed-463\.zip' } | Select-Object -First 1
    }
    Check '最近開いた書庫から開き直せる' ($null -ne $reopenItem)
    if ($reopenItem) { Push $reopenItem 1200 }
    Wait-Idle $app
    Check 'タブが 1 個に戻る' ((Get-Tabs $app).Count -eq 1) ((Get-Tabs $app).Count)
    Set-Content -LiteralPath $temp463.FullName -Value ($marker463 + '-V2') -Encoding UTF8 -NoNewline
    $box = Find-MessageBox $app 10000
    Check '開き直した後は反映確認が出る' ($box -and $box.Text -match '変更されました。書庫に反映しますか') $(if ($box) { $box.Text })
    if ($box) { Close-MessageBox $box 'はい(Y)' }
    $prompt = Enter-Password $app $secret463
    Check '書き戻しでパスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    Wait-Idle $app
    $rawAfter = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($closed463))
    Check '再保存後も平文が書庫に出ない (暗号化されている)' (-not $rawAfter.Contains($marker463))
    Check '書庫が更新されている' (-not (Test-SameBytes $before463 $closed463))
}
Stop-Expzip $app -Force

# 閉じた直後のメモ帳がまだファイルを開いていることがあるので、書けるまで待つ
function Save-Edited([string]$Path, [string]$Text) {
    $saved = Wait-Until -TimeoutMs 10000 {
        try { [System.IO.File]::WriteAllText($Path, $Text); $true } catch [System.IO.IOException] { $false }
    }
    Check '外で書き換える' ([bool]$saved)
}

Section '外で編集したファイルの保存を尋ねる (#552)'
$watched = New-TestZip (Join-Path $script:Work 'watched.zip') ([ordered]@{ 'docs/a.txt' = 'old' })
$beforeWatched = [System.IO.File]::ReadAllBytes($watched)
$app = Start-Expzip @($watched)
Select-Row $app 'docs' | Out-Null
Send-Keys $app '{ENTER}'
Wait-Idle $app
$notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
Select-Row $app 'a.txt' | Out-Null
Check 'a.txt を開く' (Invoke-Menu $app '開く')
Wait-Idle $app
Check '見張ると知らせる' ((Get-Status $app) -eq 'a.txt を開きました。保存すると、書庫に反映するか確認します') (Get-Status $app)
Stop-NewNotepads $notepads
$tempWatched = Find-Temp 'a.txt'
Save-Edited $tempWatched.FullName 'edited'
$question = "docs/a.txt`n`n変更されました。書庫に反映しますか?`n「いいえ」を選んでも変更内容は保持しています。Expzip の終了時に再度確認します。"
$box = Find-MessageBox $app 10000
Check '反映するかを尋ねる' ($box -and $box.Text -eq $question) $(if ($box) { $box.Text })
Check '答えは はい と いいえ' ($box -and ($box.Buttons -join ',') -eq 'はい(Y),いいえ(N)') $(if ($box) { $box.Buttons -join ',' })
if ($box) { Close-MessageBox $box 'いいえ(N)' }
Check 'いいえなら書庫は元のまま' (Test-SameBytes $beforeWatched $watched)
Check '同じ変更を尋ね直さない' ($null -eq (Find-MessageBox $app 2500))
Save-Edited $tempWatched.FullName 'edited again'
$box = Find-MessageBox $app 10000
Check 'もう一度保存すると尋ねる' ($box -and $box.Text -eq $question) $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'はい(Y)' }
Wait-Idle $app
Check 'はいなら書庫に入る' (-not (Test-SameBytes $beforeWatched $watched))

# 書庫の読み取りを止めて、書き戻しの途中を作る
Section '書き戻しの途中で閉じる (#572)'
$beforeWatched = [System.IO.File]::ReadAllBytes($watched)
Save-Edited $tempWatched.FullName 'edited three times'
$box = Find-MessageBox $app 10000
Check '反映するかを尋ねる' ($box -and $box.Text -eq $question) $(if ($box) { $box.Text })
$stall = Stop-FileReads $watched
try {
    if ($box) { Close-MessageBox $box 'はい(Y)' }
    Check '書き戻しの途中' (-not (ById $app.Window 'CancelButton').Current.IsOffscreen) (Get-Status $app)
    $app.Process.CloseMainWindow() | Out-Null
    Start-Sleep -Milliseconds 800
}
finally { Resume-FileReads $stall }
$box = Find-MessageBox $app 10000
Check '残っている編集を、閉じる前に尋ねる' ($box -and $box.Text -match '反映してから終了しますか') $(if ($box) { $box.Text } else { Get-Status $app })
Check '書庫は元のまま' (Test-SameBytes $beforeWatched $watched)
if ($box) { Close-MessageBox $box 'キャンセル' }
Check 'キャンセルなら閉じない' (-not $app.Process.HasExited)
Save-Edited $tempWatched.FullName 'edited four times'
$box = Find-MessageBox $app 10000
Check '閉じるのをやめたあとの保存も尋ねる' ($box -and $box.Text -eq $question) $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'いいえ(N)' }
$app.Process.CloseMainWindow() | Out-Null
$box = Find-MessageBox $app 10000
Check 'もう一度閉じると尋ねる' ($box -and $box.Text -match '反映してから終了しますか') $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'はい(Y)' }
Check '反映してから閉じる' ($app.Process.WaitForExit(15000))
Check '編集した中身が書庫に入る' (-not (Test-SameBytes $beforeWatched $watched))
Stop-Expzip $app -Force

Section '読み取りのみの形式から開いたファイルは見張らない (#19)'
$readOnly = Join-Path $script:Work 'readonly.7z'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\ok_folder_crc.7z') $readOnly
$app = Start-Expzip @($readOnly)
$notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
Select-Row $app 'a.txt' | Out-Null
Check '開く' (Invoke-Menu $app '開く')
Wait-Idle $app
Check '書き換えても更新されないと知らせる' (
    (Get-Status $app) -eq "a.txt を開きました (7z は読み取りのみのため、書き換えても書庫は更新されません)") (Get-Status $app)
Stop-NewNotepads $notepads
Stop-Expzip $app -Force

Complete-Suite
