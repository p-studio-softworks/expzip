# 名前まで暗号化した 7z と RAR5 は、開くときにパスワードを尋ねる (#539)
# 見本は Core のテストと同じもの。7z は 7-Zip で作った he_lzma2.7z (tests\core\Expzip.Core.Tests\Samples\SevenZip\README.md)、
# RAR5 と RAR4 は SharpCompress の書庫 (tests\core\Expzip.Core.Tests\Samples\Rar\README.md)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordHeaders'
Set-Settings

$samples = Join-Path $PSScriptRoot '..\..\core\Expzip.Core.Tests\Samples'
$sevenZip = Join-Path $samples 'SevenZip\he_lzma2.7z'
$sevenZipSecret = 'Pass123'
$rar5 = Join-Path $samples 'Rar\Rar5.encrypted_filesAndHeader.rar'
$rar5Secret = 'test'
$rar4 = Join-Path $samples 'Rar\Rar.encrypted_filesAndHeader.rar'

# 開くときにパスワードを尋ねるので、Start-Expzip のように処理が終わるのを待たずに、主窓が出たところで返す
function Start-ExpzipAsking([string]$Path) {
    $process = Start-Process $script:Exe -ArgumentList @('"' + $Path + '"') -PassThru
    $app = [pscustomobject]@{ Process = $process; Window = $null }
    $window = Wait-Until -TimeoutMs 30000 {
        if ($process.HasExited) { throw 'Expzip が起動直後に終わりました' }
        Get-AppWindows $app | Where-Object { $null -ne (ById $_ 'AboutButton') } | Select-Object -First 1
    }
    if ($null -eq $window) { throw 'Expzip の窓が出ませんでした' }
    $app.Window = $window
    return $app
}

function Enter-Password($App, [string]$Text, [int]$TimeoutMs = 15000) {
    $dialog = Find-Window $App 'パスワード' $TimeoutMs
    if ($null -eq $dialog) { return $null }
    $prompt = (ByType $dialog $script:ControlType::Text | ForEach-Object { $_.Current.Name }) -join "`n"
    Send-PasswordKeys $dialog $Text
    return $prompt.Replace("`r`n", "`n")
}

function Cancel-Password($App, [int]$TimeoutMs = 15000) {
    $dialog = Find-Window $App 'パスワード' $TimeoutMs
    if ($null -eq $dialog) { return $false }
    $dialog.SetFocus()
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    return (Test-WindowGone $App 'パスワード')
}

# ------------------------------------------------------------------ 7z (コマンドラインで開く)

$archive = Join-Path $script:Work 'he.7z'
Copy-Item $sevenZip $archive

Section '7z: 開くときにパスワードを尋ねる'
$app = Start-ExpzipAsking $archive
$prompt = Enter-Password $app 'machigai'
Check 'パスワードを尋ねる' ($prompt -match '^「he\.7z」はパスワードで保護されています。') $prompt
$prompt = Enter-Password $app $sevenZipSecret
Check '違うか壊れていると言って尋ね直す' ($prompt -match '^パスワードが違うか、書庫が壊れています。') $prompt
Check '尋ね直すときも名前を出す' ($prompt -match '「he\.7z」のパスワードを入力してください。') $prompt
Wait-Idle $app 60000
Check 'エラーを出さない' ($null -eq (Find-MessageBox $app 2000))
Check 'パスワード付きと添える' ((Texts $app.Window) -match '7z / パスワード付き') (Texts $app.Window)
$names = @(Get-RowNames $app)
Check '一覧に名前が出る' (($names -contains 'a.txt') -and ($names -contains 'rand.bin') -and ($names -contains 'sub')) ($names -join ', ')

Section '7z: 覚えたパスワードで展開と検査をする'
$out = Join-Path $script:Work 'out7z'
New-Item -ItemType Directory -Force -Path $out | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out)
Check '展開で尋ね直さない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$box = Find-MessageBox $app 3000
if ($box) { $text = $box.Text; Close-MessageBox $box 'OK' } else { $text = '' }
Check '失敗した項目は無い' ($text -notmatch 'パスワードが違う|壊れています') $text
Check 'ファイルができる' ((Test-Path (Join-Path $out 'a.txt')) -and ((Get-Item (Join-Path $out 'rand.bin')).Length -eq 5000)) ((Get-ChildItem $out -Recurse | ForEach-Object { $_.Name }) -join ', ')
Check '一時ファイルが残らない' (@(Get-ChildItem $out -Recurse -File -Filter '~*.tmp').Count -eq 0)

Push (ById $app.Window 'InspectButton')
Check '検査で尋ね直さない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$window = Find-Window $app '検査結果 - he.7z' 30000
Check '検査の結果が出る' ($null -ne $window)
if ($window) {
    Check 'パスワードが違うとは言わない' ((Texts $window) -notmatch 'パスワードが違うか') (Texts $window)
    Push (ById $window 'CloseButton')
}
Stop-Expzip $app

Section '7z: 取り消したら開かない'
$app = Start-ExpzipAsking $archive
Check 'パスワードの窓を取り消せる' (Cancel-Password $app)
Wait-Idle $app 10000
Check 'エラーを出さない' ($null -eq (Find-MessageBox $app 2000))
Check '書庫を開かない' (@(Get-Rows $app).Count -eq 0) ((Get-RowNames $app) -join ', ')
Check '書庫が開かれていないと出す' ((Get-Status $app) -match '書庫が開かれていません') (Get-Status $app)
Stop-Expzip $app

Section '7z: 最近開いた書庫から開くときも尋ねる'
$app = Start-Expzip
Push (ById $app.Window 'RecentButton') 900
$recentMenu = Find-DropDown $app
$recentItem = if ($recentMenu) {
    ByType $recentMenu $script:ControlType::MenuItem | Where-Object { $_.Current.Name -match 'he\.7z' } | Select-Object -First 1
}
Check '最近開いた書庫に載っている' ($null -ne $recentItem)
if ($recentItem) { Push $recentItem 300 }
$prompt = Enter-Password $app $sevenZipSecret
Check 'パスワードを尋ねる' ($prompt -match '^「he\.7z」はパスワードで保護されています。') $prompt
Wait-Idle $app 60000
Check 'エラーを出さない' ($null -eq (Find-MessageBox $app 2000))
$names = @(Get-RowNames $app)
Check '一覧に名前が出る' ($names -contains 'a.txt') ($names -join ', ')

Section '7z: 外で書き換えられたら覚えたパスワードで読み直す'
# 同じパスワードの別の書庫に置き換える。尋ねずに読み直す
[System.IO.File]::WriteAllBytes($archive, [System.IO.File]::ReadAllBytes((Join-Path $samples 'SevenZip\he_emptyonly.7z')))
$reloaded = Wait-Until -TimeoutMs 20000 { $n = @(Get-RowNames $app); ($n.Count -eq 1) -and ($n[0] -eq 'empty.txt') }
Check '覚えたパスワードで読み直す' ($null -ne $reloaded) ((Get-RowNames $app) -join ', ')
Check '読み直しで尋ねない' ($null -eq (Find-Window $app 'パスワード' 1000))
Check '更新したと出す' ((Get-Status $app) -match 'ほかのプログラムで変更されたため、表示を更新しました') (Get-Status $app)

# 別のパスワードの書庫に置き換える。覚えたものが合わないので、「違います」とは言わずに尋ねる。取り消したら今の中身を残す
[System.IO.File]::WriteAllBytes($archive, [System.IO.File]::ReadAllBytes((Join-Path $samples 'SevenZip\he_japanese.7z')))
$dialog = Find-Window $app 'パスワード' 20000
Check '合わなければ尋ね直す' ($null -ne $dialog)
if ($dialog) {
    $prompt = ((ByType $dialog $script:ControlType::Text | ForEach-Object { $_.Current.Name }) -join "`n").Replace("`r`n", "`n")
    Check '打ったのは今ではないので違うとは言わない' ($prompt -match '^「he\.7z」はパスワードで保護されています。') $prompt
}
Check 'パスワードの窓を取り消せる' (Cancel-Password $app)
Wait-Idle $app 10000
Check 'エラーを出さない' ($null -eq (Find-MessageBox $app 2000))
$names = @(Get-RowNames $app)
Check '取り消したら今の中身を残す' (($names.Count -eq 1) -and ($names[0] -eq 'empty.txt')) ($names -join ', ')

# 元の書庫に戻す。覚えたものは捨てたので、もう一度尋ねる
[System.IO.File]::WriteAllBytes($archive, [System.IO.File]::ReadAllBytes($sevenZip))
$prompt = Enter-Password $app $sevenZipSecret 20000
Check '捨てたあとはもう一度尋ねる' ($prompt -match '^「he\.7z」はパスワードで保護されています。') $prompt
$reloaded = Wait-Until -TimeoutMs 20000 { @(Get-RowNames $app) -contains 'a.txt' }
Check '入力したパスワードで読み直す' ($null -ne $reloaded) ((Get-RowNames $app) -join ', ')
Stop-Expzip $app

# ------------------------------------------------------------------ RAR5 (ドラッグで開く)

Section 'RAR5: ドラッグで開くときにパスワードを尋ねる'
$rarArchive = Join-Path $script:Work 'he.rar'
Copy-Item $rar5 $rarArchive
$app = Start-Expzip
$center = Get-WindowCenter $app
Invoke-Drop @($rarArchive) $center.X $center.Y | Out-Null
$prompt = Enter-Password $app 'wrong'
Check 'パスワードを尋ねる' ($prompt -match '^「he\.rar」はパスワードで保護されています。') $prompt
$prompt = Enter-Password $app $rar5Secret
Check '確かめの値で違うと言い切って尋ね直す' ($prompt -match '^パスワードが違います。') $prompt
Wait-Idle $app 60000
Check 'エラーを出さない' ($null -eq (Find-MessageBox $app 2000))
Check 'パスワード付きと添える' ((Texts $app.Window) -match 'RAR / パスワード付き') (Texts $app.Window)
Check '一覧が出る' (@(Get-Rows $app).Count -gt 0)

$outRar = Join-Path $script:Work 'outRar'
New-Item -ItemType Directory -Force -Path $outRar | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $outRar)
Check '展開で尋ね直さない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$box = Find-MessageBox $app 3000
if ($box) { $text = $box.Text; Close-MessageBox $box 'OK' } else { $text = '' }
Check '失敗した項目は無い' ($text -notmatch 'パスワードが違う|壊れています') $text
Check 'ファイルができる' (@(Get-ChildItem $outRar -Recurse -File).Count -gt 0) ((Get-ChildItem $outRar -Recurse | ForEach-Object { $_.Name }) -join ', ')
Stop-Expzip $app

# ------------------------------------------------------------------ RAR4 は今までどおり開かない

Section 'RAR4: 名前まで暗号化した書庫は尋ねずに断る'
$rar4Archive = Join-Path $script:Work 'he4.rar'
Copy-Item $rar4 $rar4Archive
$app = Start-ExpzipAsking $rar4Archive
Check 'パスワードを尋ねない' ($null -eq (Find-Window $app 'パスワード' 3000))
$box = Find-MessageBox $app 15000
Check '開けないと知らせる' ($null -ne $box)
if ($box) {
    Check '古い形式 (RAR4) だと言う' ($box.Text -match [regex]::Escape('この書庫は古い形式 (RAR4) で、ファイル名まで暗号化されているため開けません。')) $box.Text
    Close-MessageBox $box 'OK'
}
Stop-Expzip $app

Complete-Suite
