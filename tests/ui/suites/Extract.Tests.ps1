# 展開 (#47, #48) と、自己解凍書庫 (#29)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'Extract'
Set-Settings

$archive = New-TestZip (Join-Path $script:Work '資料.zip') ([ordered]@{
    '報告/'          = ''
    '報告/本文.txt'  = 'honbun'
    '報告/図.txt'    = 'zu'
    '報告/空/'       = ''
    '空のまま/'      = ''
    'メモ.txt'       = 'memo'
})
$destination = Join-Path $script:Work 'out'
New-Item -ItemType Directory -Force -Path $destination | Out-Null

$app = Start-Expzip @($archive)

Section '書庫全体を展開する'
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $destination)
$box = Find-MessageBox $app 30000
Check '結果を知らせる' ($null -ne $box)
if ($box) {
    Check '展開先' ($box.Text -match [regex]::Escape("展開先: $destination")) $box.Text
    Check '件数' ($box.Text -match '展開したファイル: 3 個')
    Close-MessageBox $box 'OK'
}
Check 'ステータスバー' ((Get-Status $app) -eq '3 個のファイルを展開しました') (Get-Status $app)
Check 'フォルダーの形のまま出る' ((Test-Path (Join-Path $destination '報告\本文.txt')) -and (Test-Path (Join-Path $destination 'メモ.txt')))
# 中身の無いフォルダーも作る (#397)
Check '中身の無いフォルダーも出る' ((Test-Path -PathType Container (Join-Path $destination '報告\空')) -and (Test-Path -PathType Container (Join-Path $destination '空のまま')))

Section '同じ名前があるとき'
Set-Content -Path (Join-Path $destination 'メモ.txt') -Value 'kaeta' -Encoding UTF8 -NoNewline
Push (ById $app.Window 'ExtractButton')
Complete-FileDialog $app '書庫全体の展開先を選択' $destination | Out-Null
$box = Find-MessageBox $app 30000
Check '上書きするか尋ねる' ($null -ne $box)
if ($box) {
    Check '件数' ($box.Text -match '^展開先に同じ名前のファイルが 3 個あります。上書きしますか\?') $box.Text
    Check 'いいえの意味' ($box.Text -match '「いいえ」を選ぶと、それらは展開しません。')
    Check '口は はい / いいえ / キャンセル' ($box.Buttons.Count -eq 3) ($box.Buttons -join ', ')
    Close-MessageBox $box 'いいえ(N)'
    $result = Find-MessageBox $app 30000
    if ($result) {
        Check '残したファイルの数を言う' ($result.Text -match '上書きせずそのまま残したファイル: 3 個') $result.Text
        Close-MessageBox $result 'OK'
    }
}
Check 'いいえなら書き換えない' ((Get-Content (Join-Path $destination 'メモ.txt') -Raw -Encoding UTF8) -eq 'kaeta')

Section '選択した項目を展開する'
$picked = Join-Path $script:Work 'picked'
New-Item -ItemType Directory -Force -Path $picked | Out-Null
Select-Row $app '報告' | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '選択した項目の展開先を尋ねる' (Complete-FileDialog $app '選択した項目の展開先を選択' $picked)
$box = Find-MessageBox $app 30000
if ($box) { Close-MessageBox $box 'OK' }
Check '選んだフォルダーだけが出る' ((Test-Path (Join-Path $picked '報告\図.txt')) -and -not (Test-Path (Join-Path $picked 'メモ.txt')) -and -not (Test-Path (Join-Path $picked '空のまま'))) ((Get-ChildItem $picked -Recurse | ForEach-Object { $_.Name }) -join ', ')
Check '選んだフォルダーの中の中身の無いフォルダーも出る' (Test-Path -PathType Container (Join-Path $picked '報告\空'))

Section '中身の無いフォルダーだけを展開する (#397)'
$emptyOnly = Join-Path $script:Work 'emptyonly'
New-Item -ItemType Directory -Force -Path $emptyOnly | Out-Null
Select-Row $app '空のまま' | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '選択した項目の展開先を尋ねる' (Complete-FileDialog $app '選択した項目の展開先を選択' $emptyOnly)
$box = Find-MessageBox $app 30000
if ($box) {
    Check '作成したフォルダーの数を言う' ($box.Text -match '作成したフォルダー: 1 個') $box.Text
    Close-MessageBox $box 'OK'
}
Check 'ステータスバーもフォルダーの数' ((Get-Status $app) -eq '1 個のフォルダーを作成しました') (Get-Status $app)
Check 'そのフォルダーだけが出る' ((Test-Path -PathType Container (Join-Path $emptyOnly '空のまま')) -and @(Get-ChildItem $emptyOnly).Count -eq 1) ((Get-ChildItem $emptyOnly | ForEach-Object { $_.Name }) -join ', ')

Section '自己解凍書庫'
$sfx = Join-Path $script:Work 'sfx\資料.exe'
New-Item -ItemType Directory -Force -Path (Split-Path $sfx) | Out-Null
Push (ById $app.Window 'SfxButton')
Check '保存先を尋ねる' (Complete-FileDialog $app '自己解凍書庫として保存' $sfx)
Wait-Idle $app
Check '作ったと知らせる' ((Get-Status $app) -match ('^' + [regex]::Escape($sfx) + ' を作成しました \([\d,]+ バイト\)$')) (Get-Status $app)
Check 'ファイルができる' (Test-Path $sfx)
Stop-Expzip $app

$run = Start-Process $sfx -WorkingDirectory (Split-Path $sfx) -PassThru
$message = Read-NativeMessage $run
Check '展開したと知らせる' ($message -and $message.Title -eq '自己解凍書庫') $(if ($message) { $message.Title })
if ($message) {
    Check '文言' ($message.Text -match '^展開しました。\n\n3 個のファイル\n') $message.Text
}
$run.WaitForExit(10000) | Out-Null
if (-not $run.HasExited) { $run.Kill() }
$unpacked = Join-Path (Split-Path $sfx) '資料'
Check '自分の名前のフォルダーに出る' ((Get-Content (Join-Path $unpacked '報告\本文.txt') -Raw -Encoding UTF8) -eq 'honbun')

# 開くと、中の形式まで分かる (#188)
$app = Start-Expzip @($sfx)
Check '中の形式と読み取りのみを添える' ((Texts $app.Window) -match '\(ZIP の自己解凍書庫 / 読み取りのみ\)')
$outside = (Get-RowNames $app) -join ', '
Stop-Expzip $app

Section '書庫の中の自己解凍書庫を新しいタブで開く (#206)'
$zip = New-TestZip (Join-Path $script:Work 'sfx.zip') ([ordered]@{ '資料.exe' = [System.IO.File]::ReadAllBytes($sfx) })
$app = Start-Expzip @($zip)
Check '右クリックから開ける' (Open-InNewTab $app '資料.exe')
$box = Find-MessageBox $app 3000
Check '実行するかを尋ねない' ($null -eq $box) $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'キャンセル' }
Check '外から開いたときと同じに並ぶ' ($outside -and ((Get-RowNames $app) -join ', ') -eq $outside) ((Get-RowNames $app) -join ', ')
Stop-Expzip $app

Section '7z で、フォルダーを選んでも同じ名前のファイルは展開しない (#401)'
# ファイル a、フォルダーの項目 a、中身の無いフォルダー e。7z のフォルダーの名前は末尾に / が無く、ファイルと同じ名前になる。
# Windows には 7z を作る標準のツールが無いので、作っておいたものを使う (tests\ui\fixtures)
$same = Join-Path $script:Work 'same_name.7z'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\same_name.7z') $same
$app = Start-Expzip @($same)
$folderOnly = Join-Path $script:Work 'folderonly'
New-Item -ItemType Directory -Force -Path $folderOnly | Out-Null
# フォルダーはファイルより先に並ぶので、先に見つかる a はフォルダー
Select-Row $app 'a' | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '選択した項目の展開先を尋ねる' (Complete-FileDialog $app '選択した項目の展開先を選択' $folderOnly)
$box = Find-MessageBox $app 10000
if ($box) { Close-MessageBox $box 'OK' }
Wait-Idle $app
Check '同じ名前のファイルは出ない' (@(Get-ChildItem $folderOnly).Count -eq 0) ((Get-ChildItem $folderOnly | ForEach-Object { $_.Name }) -join ', ')

Section 'ツリーで中身の無いフォルダーを開いて展開する (#401)'
# ファイルが 0 個でも、書庫全体の展開にはしない
$treeOnly = Join-Path $script:Work 'treeonly'
New-Item -ItemType Directory -Force -Path $treeOnly | Out-Null
Select-Row $app 'e' | Out-Null
Send-Keys $app '{ENTER}'
Start-Sleep -Milliseconds 500
Push (ById $app.Window 'ExtractButton')
Check 'そのフォルダーの展開先を尋ねる' (Complete-FileDialog $app '「e」の展開先を選択' $treeOnly)
$box = Find-MessageBox $app 30000
if ($box) {
    Check '作成したフォルダーの数を言う' ($box.Text -match '作成したフォルダー: 1 個') $box.Text
    Close-MessageBox $box 'OK'
}
Check 'そのフォルダーだけが出る' ((Test-Path -PathType Container (Join-Path $treeOnly 'e')) -and @(Get-ChildItem $treeOnly).Count -eq 1) ((Get-ChildItem $treeOnly | ForEach-Object { $_.Name }) -join ', ')
Stop-Expzip $app

Section '展開先の中のリンクが展開先の外へつながるとき (#529)'
# 展開先の「報告」を、展開先の外のフォルダーを指すジャンクションにしておく
$linked = Join-Path $script:Work 'linked'
$away = Join-Path $script:Work 'away'
New-Item -ItemType Directory -Force -Path $linked, $away | Out-Null
cmd /c mklink /J "$(Join-Path $linked '報告')" "$away" | Out-Null
$app = Start-Expzip @($archive)
Push (ById $app.Window 'ExtractButton')
Complete-FileDialog $app '書庫全体の展開先を選択' $linked | Out-Null
$box = Find-MessageBox $app 30000
Check '外へつながると知らせる' ($box -and $box.Text -match '展開先の外のフォルダーにつながっています') $(if ($box) { $box.Text })
if ($box) {
    # つながる先は実際の場所で出す。一時フォルダーのパスの書き方 (短い名前など) によらないよう、末尾だけを見る
    Check 'リンクとつながる先を挙げる' ($box.Text -match '(?m)^\s*報告 → .*\\away\r?$') $box.Text
    Check '口は はい / いいえ' ($box.Buttons.Count -eq 2) ($box.Buttons -join ', ')
    Close-MessageBox $box 'いいえ(N)'
}
Wait-Idle $app
Check 'いいえなら何も展開しない' ((@(Get-ChildItem $away).Count -eq 0) -and -not (Test-Path (Join-Path $linked 'メモ.txt'))) ((Get-ChildItem $linked, $away -Recurse | ForEach-Object { $_.FullName }) -join ', ')

Push (ById $app.Window 'ExtractButton')
Complete-FileDialog $app '書庫全体の展開先を選択' $linked | Out-Null
$box = Find-MessageBox $app 30000
if ($box) { Close-MessageBox $box 'はい(Y)' }
$result = Find-MessageBox $app 30000
if ($result) { Close-MessageBox $result 'OK' }
Check 'はいならリンクの先に書く (#329)' ((Get-Content (Join-Path $away '本文.txt') -Raw -Encoding UTF8) -eq 'honbun' -and (Test-Path (Join-Path $linked 'メモ.txt'))) ((Get-ChildItem $linked, $away -Recurse | ForEach-Object { $_.FullName }) -join ', ')
Stop-Expzip $app

Complete-Suite
