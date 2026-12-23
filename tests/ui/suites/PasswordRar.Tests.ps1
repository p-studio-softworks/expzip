# パスワード付きの RAR では、中身を読む前にパスワードを尋ねて確かめる (#365)
# 見本は Core のテストと同じ SharpCompress の書庫 (tests\core\Expzip.Core.Tests\Samples\Rar\README.md)。中身だけ暗号化した RAR5
# RAR5 は確かめの値を持つので、違うパスワードは「パスワードが違います」と言い切る
# 最後の節の RAR4 の見本は tests\ui\fixtures にある (Core のテストの Rar4Sample で作ったもの)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordRar'
Set-Settings

$sample = Join-Path $PSScriptRoot '..\..\core\Expzip.Core.Tests\Samples\Rar\Rar5.encrypted_filesOnly.rar'
$secret = 'test'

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

$archive = Join-Path $script:Work 'encrypted.rar'
Copy-Item $sample $archive
$app = Start-Expzip @($archive)

Section '一覧'
Check 'パスワード付きと添える' ((Texts $app.Window) -match 'RAR / パスワード付き') (Texts $app.Window)
Check '一覧は尋ねずに出る' ((Get-Rows $app).Count -gt 0)

Section '違うパスワードで尋ね直す'
$out = Join-Path $script:Work 'out'
New-Item -ItemType Directory -Force -Path $out | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out)
$prompt = Enter-Password $app 'machigai'
Check 'パスワードを尋ねる' ($prompt -match '^「encrypted\.rar」はパスワードで保護されています。') $prompt
$prompt = Enter-Password $app $secret
Check '違うと言い切って尋ね直す' ($prompt -match '^パスワードが違います。') $prompt
Check '壊れているとは言わない' ($prompt -notmatch '壊れて') $prompt
Check '尋ね直すときも名前を出す' ($prompt -match '「encrypted\.rar」のパスワードを入力してください。') $prompt
Wait-Idle $app 60000
$text = Close-Result $app
Check '失敗した項目は無い' ($text -notmatch 'パスワードが違う|壊れています') $text
$made = @(Get-ChildItem $out -Recurse -File | ForEach-Object { $_.Name } | Sort-Object)
Check '全部のファイルができる' (($made -join ',') -eq (@('test.exe', 'test.jpg', 'тест.txt') | Sort-Object) -join ',') ($made -join ', ')
Check '一時ファイルが残らない' (@(Get-ChildItem $out -Recurse -File -Filter '~*.tmp').Count -eq 0)

Section '覚えたパスワードで検査する'
Push (ById $app.Window 'InspectButton')
Check '合っていたので尋ねない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$window = Find-Window $app '検査結果 - encrypted.rar' 30000
Check '検査の結果が出る' ($null -ne $window)
if ($window) {
    Check 'パスワードが違うとは言わない' ((Texts $window) -notmatch 'パスワードが違う') (Texts $window)
    Check '確かめられないとは言わない' ((Texts $window) -notmatch '無事かどうか確かめられません') (Texts $window)
    Push (ById $window 'CloseButton')
}
Stop-Expzip $app

Section '暗号文が壊れた書庫'
# test.exe の暗号文 (121 バイト目から) の途中を書き換える。見出しは壊さないので一覧は開け、確かめの値も合う。
# SharpCompress は暗号化された項目の CRC を確かめないので、Expzip が照合して、壊れた中身を書き出さないことを確かめる
$damaged = Join-Path $script:Work 'damaged.rar'
$bytes = [System.IO.File]::ReadAllBytes($archive)
for ($i = 200; $i -lt 232; $i++) { $bytes[$i] = $bytes[$i] -bxor 0x5A }
[System.IO.File]::WriteAllBytes($damaged, $bytes)
$app = Start-Expzip @($damaged)
$out2 = Join-Path $script:Work 'out2'
New-Item -ItemType Directory -Force -Path $out2 | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out2)
$prompt = Enter-Password $app $secret
Check 'パスワードを尋ねる' ($prompt -match '^「damaged\.rar」はパスワードで保護されています。') $prompt
Check '確かめの値が合うので尋ね直さない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$box = Find-MessageBox $app 30000
Check '結果を知らせる' ($null -ne $box)
if ($box) {
    $reason = [regex]::Escape('パスワードが違うか、書庫が壊れています。もう一度操作すると、パスワードを入力し直せます。')
    Check '壊れた項目は、違うか壊れていると言う' ($box.Text -match ('test\.exe.*' + $reason)) $box.Text
    Check '予期しないエラーではない' ($box.Text -notmatch '予期しない') $box.Text
    Close-MessageBox $box 'OK'
}
$made = @(Get-ChildItem $out2 -Recurse -File | ForEach-Object { $_.Name })
Check '壊れた項目は書き出さない' ($made -notcontains 'test.exe') ($made -join ', ')
Check '壊れていない項目はできる' (($made -contains 'test.jpg') -and ($made -contains 'тест.txt')) ($made -join ', ')
Check '一時ファイルが残らない' (@(Get-ChildItem $out2 -Recurse -File -Filter '~*.tmp').Count -eq 0)

Section '壊れた書庫を検査する'
Push (ById $app.Window 'InspectButton')
$prompt = Enter-Password $app $secret
Check '覚えたパスワードを忘れたので尋ね直す' ($null -ne $prompt) $prompt
Wait-Idle $app 60000
$window = Find-Window $app '検査結果 - damaged.rar' 30000
Check '検査の結果が出る' ($null -ne $window)
if ($window) {
    Check '壊れた項目を違うか壊れていると報告する' ((Texts $window) -match 'パスワードが違うか、書庫が壊れています') (Texts $window)
    Push (ById $window 'CloseButton')
}
Stop-Expzip $app

Section 'RAR4 で日本語のパスワード'
# 見本は Core のテストの Rar4Sample で作った RAR4 (a.txt を、パスワード「パスワード」の AES-128 で格納したもの)。
# SharpCompress は RAR4 のパスワードを UTF-8 で扱うので、正しくても合わない。違うとは言わず、対応していないと言う
# (29 文字以上のパスワードも同じ文になる。#547。見分けはコアのテストで確かめる)
$rar4 = Join-Path $script:Work 'japanese.rar'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\rar4_japanese_password.rar') $rar4
$app = Start-Expzip @($rar4)
$out4 = Join-Path $script:Work 'out4'
New-Item -ItemType Directory -Force -Path $out4 | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out4)
$prompt = Enter-Password $app 'パスワード'
Check 'パスワードを尋ねる' ($prompt -match '^「japanese\.rar」はパスワードで保護されています。') $prompt
$dialog = Find-Window $app 'パスワード'
Check '合わないので尋ね直す' ($null -ne $dialog)
if ($dialog) {
    $prompt = ((ByType $dialog $script:ControlType::Text | ForEach-Object { $_.Current.Name }) -join "`n").Replace("`r`n", "`n")
    Check '対応していないと言う' ($prompt -match [regex]::Escape('この書庫は古い形式 (RAR4) のため、半角の英数字と記号以外の文字を含むパスワードと、29 文字以上のパスワードには対応していません。')) $prompt
    Check '違うか壊れているとは言わない' ($prompt -notmatch 'パスワードが違う') $prompt
    Check '尋ね直すときも名前を出す' ($prompt -match '「japanese\.rar」のパスワードを入力してください。') $prompt
    $dialog.SetFocus()
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Check 'キャンセルで閉じる' (Test-WindowGone $app 'パスワード')
}
Wait-Idle $app
Check 'ファイルは出ない' (@(Get-ChildItem $out4 -Recurse -File).Count -eq 0) ((Get-ChildItem $out4 -Recurse | ForEach-Object { $_.Name }) -join ', ')
Stop-Expzip $app

Complete-Suite
