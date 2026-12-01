# パスワード付きの RAR では、パスワードを尋ねず、展開で対応していないと知らせる (#365、#438)
# 見本は Core のテストと同じ SharpCompress の書庫 (tests\core\Expzip.Core.Tests\Samples\Rar\README.md)。中身だけ暗号化したもの
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordRar'
Set-Settings

$rar = Join-Path $script:Work 'encrypted.rar'
Copy-Item (Join-Path $PSScriptRoot '..\..\core\Expzip.Core.Tests\Samples\Rar\Rar5.encrypted_filesOnly.rar') $rar
$app = Start-Expzip @($rar)

Section '展開する'
$out = Join-Path $script:Work 'out'
New-Item -ItemType Directory -Force -Path $out | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $out)
Check 'パスワードを尋ねない' ($null -eq (Find-Window $app 'パスワード' 3000))
$box = Find-MessageBox $app 30000
Check '結果を知らせる' ($null -ne $box)
if ($box) {
    Check '対応していないと言う' ($box.Text -match [regex]::Escape('パスワードが必要です。パスワード付き書庫の展開には対応していません。')) $box.Text
    Check '書庫を読めないとは言わない' ($box.Text -notmatch 'パスワードを確かめられませんでした') $box.Text
    Close-MessageBox $box 'OK'
}
Check 'ファイルは出ない' (@(Get-ChildItem $out -Recurse -File).Count -eq 0) ((Get-ChildItem $out -Recurse | ForEach-Object { $_.Name }) -join ', ')

Section '検査する'
Push (ById $app.Window 'InspectButton')
Check 'パスワードを尋ねない' ($null -eq (Find-Window $app 'パスワード' 3000))
Wait-Idle $app 60000
$window = Find-Window $app '検査結果 - encrypted.rar' 30000
Check '検査の結果が出る' ($null -ne $window)
if ($window) { Push (ById $window 'CloseButton') }

Stop-Expzip $app
Complete-Suite
