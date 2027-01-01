# 削除の確認の文、断ったとき、書き換えられなかったときの文と、そのあとの読み直し (#552)
# 元に戻せないときの再確認は Undo、パスワード付きの書庫での失敗は PasswordRewrite で確かめる
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'Delete'
Set-Settings

function Hash([string]$Path) { return (Get-FileHash -Algorithm SHA256 $Path).Hash }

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

$archive = New-TestZip (Join-Path $script:Work 'delete.zip') ([ordered]@{
    'docs/a.txt' = 'a'; 'docs/b.txt' = 'b'; 'docs/sub/c.txt' = 'c'
    'f1.txt' = '1'; 'f2.txt' = '2'; 'f3.txt' = '3'; 'f4.txt' = '4'; 'f5.txt' = '5'
})
$before = Hash $archive
$app = Start-Expzip @($archive)
$opened = Get-Status $app

Section '確認の文: 6 個でフォルダーを含む'
Select-Row $app 'docs' | Out-Null
Send-Keys $app '^a'
Send-Keys $app '{DEL}'
Check-Box $app '5 個まで挙げて残りは数で言い、フォルダーの中身の数を添える' (
    "選択した 6 個の項目を書庫から削除します。`n`n  docs`n  f1.txt`n  f2.txt`n  f3.txt`n  f4.txt`n  ほか 1 個" +
    "`n`nフォルダーの中身を含めて 8 個のファイルが削除されます。`n`n削除しますか?") 'はい(Y),いいえ(N)' 'いいえ(N)'
Check 'いいえなら書庫は元のまま' ((Hash $archive) -eq $before)
Check 'いいえなら読み直さない' ((Get-Status $app) -notmatch '削除') (Get-Status $app)

Section '使用中で書き換えられない'
# ほかのプログラムが、読むことだけを許して開いている。中身は読めるが、置き換えられない
$holder = [System.IO.File]::Open($archive, 'Open', 'Read', 'Read')
try {
    Select-Row $app 'f1.txt' | Out-Null
    Send-Keys $app '{DEL}'
    Check-Box $app 'ファイルだけならフォルダーのことは言わない' (
        "選択した 1 個の項目を書庫から削除します。`n`n  f1.txt`n`n削除しますか?") 'はい(Y),いいえ(N)' 'はい(Y)'
    Check-Box $app '削除できないと知らせる' (
        "削除できませんでした。書庫の変更はありません。`n`n$archive は、ほかのプログラムが使用中のためアクセスできません。") 'OK' 'OK'
}
finally { $holder.Dispose() }
Check '書庫は元のまま' ((Hash $archive) -eq $before)
Check '失敗しても読み直し、開いたときの知らせに戻る' ((Get-Status $app) -eq $opened) "$(Get-Status $app) / $opened"
Check '一覧に残る' ((Get-RowNames $app) -contains 'f1.txt') ((Get-RowNames $app) -join ', ')

Section '5 個の削除'
Select-Row $app 'docs' | Out-Null
Send-Keys $app '{DOWN}'
Send-Keys $app '+{END}'
Send-Keys $app '{DEL}'
Check-Box $app '5 個なら全部を挙げる' (
    "選択した 5 個の項目を書庫から削除します。`n`n  f1.txt`n  f2.txt`n  f3.txt`n  f4.txt`n  f5.txt`n`n削除しますか?") 'はい(Y),いいえ(N)' 'はい(Y)'
$status = Wait-Until -TimeoutMs 5000 { $s = Get-Status $app; if ($s -match '削除しました') { $s } }
Check '読み直したあとも、削除したことと戻せることを言う' ($status -eq '5 個の項目を削除しました (Ctrl+Z で元に戻せます)') (Get-Status $app)
Check 'フォルダーの中身は残る' (((Get-ZipNames $archive | Sort-Object) -join ', ') -eq 'docs/a.txt, docs/b.txt, docs/sub/c.txt') ((Get-ZipNames $archive) -join ', ')
Stop-Expzip $app

Complete-Suite
