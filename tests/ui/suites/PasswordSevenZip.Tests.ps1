# パスワード付きの 7z では、中身を読む前にパスワードを尋ねて確かめる (#365)
# 見本は Core のテストと同じ SharpCompress の書庫 (tests\core\Expzip.Core.Tests\Samples\SevenZip\README.md)。中身だけ暗号化したもの
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordSevenZip'
Set-Settings

$sample = Join-Path $PSScriptRoot '..\..\core\Expzip.Core.Tests\Samples\SevenZip\7Zip.LZMA2.Aes.7z'
$secret = 'testpassword'

function Enter-Password($App, [string]$Text, [int]$TimeoutMs = 8000) {
    $dialog = Find-Window $App 'パスワード' $TimeoutMs
    if ($null -eq $dialog) { return $null }
    $prompt = (ByType $dialog $script:ControlType::Text | ForEach-Object { $_.Current.Name }) -join "`n"
    Send-PasswordKeys $dialog $Text
    return $prompt.Replace("`r`n", "`n")
}

# 結果の知らせが出ていれば、文を返して閉じる
function Close-Result($App, [int]$TimeoutMs = 3000) {
    $box = Find-MessageBox $App $TimeoutMs
    if ($null -eq $box) { return '' }
    $text = $box.Text
    Close-MessageBox $box 'OK'
    return $text
}

$archive = Join-Path $script:Work 'encrypted.7z'
Copy-Item $sample $archive
$app = Start-Expzip @($archive)

Section '一覧'
Check 'パスワード付きと添える' ((Texts $app.Window) -match '7z / パスワード付き') (Texts $app.Window)
Check '一覧は尋ねずに出る' ((Get-Rows $app).Count -gt 0)

Section '違うパスワードで尋ね直す'
$out = Join-Path $script:Work 'out'
New-Item -ItemType Directory -Force -Path $out | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out)
$prompt = Enter-Password $app 'machigai'
Check 'パスワードを尋ねる' ($prompt -match '^「encrypted\.7z」はパスワードで保護されています。') $prompt
$prompt = Enter-Password $app $secret
Check '違うか壊れていると言って尋ね直す' ($prompt -match '^パスワードが違うか、書庫が壊れています。') $prompt
Check '尋ね直すときも名前を出す' ($prompt -match '「encrypted\.7z」のパスワードを入力してください。') $prompt
Wait-Idle $app 60000
$text = Close-Result $app
Check '失敗した項目は無い' ($text -notmatch 'パスワードが違う|壊れています') $text
$files = @(Get-ChildItem $out -Recurse -File)
Check 'ファイルができる' ($files.Count -gt 0) ((Get-ChildItem $out -Recurse | ForEach-Object { $_.Name }) -join ', ')
Check '一時ファイルが残らない' (@(Get-ChildItem $out -Recurse -File -Filter '~*.tmp').Count -eq 0)

Section '覚えたパスワードで検査する'
Push (ById $app.Window 'InspectButton')
Check '合っていたので尋ねない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$window = Find-Window $app '検査結果 - encrypted.7z' 30000
Check '検査の結果が出る' ($null -ne $window)
if ($window) {
    Check 'パスワードが違うとは言わない' ((Texts $window) -notmatch 'パスワードが違うか') (Texts $window)
    Push (ById $window 'CloseButton')
}
Stop-Expzip $app

Section '暗号文が壊れた書庫'
# 見出しは後ろにあるので、圧縮データの頭を書き換えても一覧は開ける。見本は暗号化されたフォルダーが 2 つで、
# 頭にあるのは test.jpg と тест.txt のフォルダー。パスワードは小さいほう (test.exe) で確かめるので通る
$damaged = Join-Path $script:Work 'damaged.7z'
$bytes = [System.IO.File]::ReadAllBytes($archive)
for ($i = 40; $i -lt 72; $i++) { $bytes[$i] = $bytes[$i] -bxor 0x5A }
[System.IO.File]::WriteAllBytes($damaged, $bytes)
$app = Start-Expzip @($damaged)
$out2 = Join-Path $script:Work 'out2'
New-Item -ItemType Directory -Force -Path $out2 | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out2)
$prompt = Enter-Password $app $secret
Check 'パスワードを尋ねる' ($prompt -match '^「damaged\.7z」はパスワードで保護されています。') $prompt
Wait-Idle $app 60000
$box = Find-MessageBox $app 30000
Check '結果を知らせる' ($null -ne $box)
if ($box) {
    $reason = [regex]::Escape('パスワードが違うか、書庫が壊れています。もう一度操作すると、パスワードを入力し直せます。')
    Check '壊れたフォルダーの項目は、違うか壊れていると言う' (($box.Text -match ('test\.jpg.*' + $reason)) -and ($box.Text -match ('тест\.txt.*' + $reason))) $box.Text
    Check '予期しないエラーではない' ($box.Text -notmatch '予期しない') $box.Text
    Close-MessageBox $box 'OK'
}
$made = @(Get-ChildItem $out2 -Recurse -File | ForEach-Object { $_.Name })
Check '壊れていないフォルダーのファイルだけができる' (($made -join ',') -eq 'test.exe') ($made -join ', ')
Check '一時ファイルが残らない' (@(Get-ChildItem $out2 -Recurse -File -Filter '~*.tmp').Count -eq 0)

# 覚えたパスワードは忘れたので、次の操作で尋ね直す
$out3 = Join-Path $script:Work 'out3'
New-Item -ItemType Directory -Force -Path $out3 | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out3)
$dialog = Find-Window $app 'パスワード'
Check '次の操作で尋ね直す' ($null -ne $dialog)
if ($dialog) {
    $dialog.SetFocus()
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Check 'キャンセルで閉じる' (Test-WindowGone $app 'パスワード')
}
Wait-Idle $app
Check 'キャンセルするとファイルは出ない' (@(Get-ChildItem $out3 -Recurse -File).Count -eq 0) ((Get-ChildItem $out3 -Recurse | ForEach-Object { $_.Name }) -join ', ')
Stop-Expzip $app

Complete-Suite
