# 書庫の書き換えを元に戻す (#260)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'Undo'
Set-Settings

function New-Sample([string]$Name) {
    return New-TestZip (Join-Path $script:Work $Name) ([ordered]@{
        'docs/a.txt'  = 'a'
        'docs/b.txt'  = 'b'
        'other/c.txt' = 'c'
        'top.txt'     = 'top'
    })
}

function Sorted([string]$Archive) { return ((Get-ZipNames $Archive | Sort-Object) -join ', ') }

function Hash([string]$Path) { return (Get-FileHash -Algorithm SHA256 $Path).Hash }

# ツリーの項目。自分の名前 (最初の字) で探す
function Find-TreeItem($App, [string]$Name) {
    $tree = ById $App.Window 'FolderTree'
    return ByType $tree $script:ControlType::TreeItem | Where-Object {
        $text = ByType $_ $script:ControlType::Text | Select-Object -First 1
        $text -and $text.Current.Name -eq $Name
    } | Select-Object -First 1
}

# 一覧の行を掴んで、ツリーのフォルダーへ落とす。利用者がうっかりやってしまう操作
function Move-RowToTree($App, [string]$Row, [string]$Folder) {
    Focus-App $App
    $target = Find-TreeItem $App $Folder
    if ($null -eq $target) { Check "ツリーに $Folder がある" $false; return }
    $from = (ByName (Find-Row $App $Row) $Row).Current.BoundingRectangle
    $to = (ByName $target $Folder).Current.BoundingRectangle
    Invoke-MouseDrag ([int]($from.X + $from.Width / 2)) ([int]($from.Y + $from.Height / 2)) `
        ([int]($to.X + $to.Width / 2)) ([int]($to.Y + $to.Height / 2))
    Wait-Idle $App
}

function Remove-Row($App, [string]$Name) {
    Select-Row $App $Name | Out-Null
    Send-Keys $App '{DEL}'
    $box = Find-MessageBox $App
    if ($box) { Close-MessageBox $box 'はい(Y)' }
    Wait-Idle $App
}

function Undo($App) {
    Focus-App $App
    (ById $App.Window 'EntryList').SetFocus()
    Send-Keys $App '^z'
    Wait-Idle $App
}

# 右クリックのメニューの「元に戻す」の名前と、押せるか。何もない所で出す (#289)
function Get-UndoItem($App) {
    $menu = Open-BlankMenu $App
    $item = if ($menu) { ByType $menu $script:ControlType::MenuItem | Where-Object { $_.Current.Name -like '元に戻す*' } | Select-Object -First 1 }
    $result = if ($item) { [pscustomobject]@{ Name = $item.Current.Name; Enabled = $item.Current.IsEnabled } }
    Close-DropDown $App
    return $result
}

Section 'うっかり動かしたフォルダーを戻す'
$archive = New-Sample 'sample.zip'
$original = Hash $archive
$app = Start-Expzip @($archive)
$item = Get-UndoItem $app
Check '書き換える前は戻せない' ($item -and $item.Name -eq '元に戻す' -and -not $item.Enabled) "$($item.Name) / $($item.Enabled)"
Undo $app
Check '戻せるものが無いと言う' ((Get-Status $app) -eq '元に戻せる操作がありません') (Get-Status $app)

Move-RowToTree $app 'docs' 'other'
Check 'docs が other の中へ移る' ((Sorted $archive) -match 'other/docs/a\.txt') (Sorted $archive)
Check '戻せることを知らせる' ((Get-Status $app) -eq '1 個の項目を移動しました (Ctrl+Z で元に戻せます)') (Get-Status $app)
# 移した先のフォルダーが開いている
$item = Get-UndoItem $app
Check 'メニューに何を戻すかが出る' ($item -and $item.Name -eq '元に戻す - 移動' -and $item.Enabled) "$($item.Name) / $($item.Enabled)"

Undo $app
Check '元の場所に戻る' ((Sorted $archive) -eq 'docs/a.txt, docs/b.txt, other/c.txt, top.txt') (Sorted $archive)
Check '書庫がバイト単位で元どおり' ((Hash $archive) -eq $original)
Check '戻したと言う' ((Get-Status $app) -eq '元に戻しました: 移動') (Get-Status $app)
Check '開いていた other から docs が消える' (((Get-RowNames $app) -join ', ') -eq 'c.txt') ((Get-RowNames $app) -join ', ')
Send-Keys $app '{BACKSPACE}'
Wait-Idle $app
Check 'いちばん上に docs が戻る' ((((Get-RowNames $app) | Sort-Object) -join ', ') -eq 'docs, other, top.txt') ((Get-RowNames $app) -join ', ')

Section '何回分も、新しいものから戻す'
Remove-Row $app 'top.txt'
Check '削除のあとも戻せると知らせる' ((Get-Status $app) -eq '1 個の項目を削除しました (Ctrl+Z で元に戻せます)') (Get-Status $app)
Rename-Row $app 'other' 'other2' | Out-Null
Wait-Idle $app
Check '消して、名前を変えた' ((Sorted $archive) -eq 'docs/a.txt, docs/b.txt, other2/c.txt') (Sorted $archive)
$item = Get-UndoItem $app
Check '次に戻すのは名前の変更' ($item -and $item.Name -eq '元に戻す - 名前の変更') $item.Name
Undo $app
Check '名前の変更が戻る' ((Sorted $archive) -eq 'docs/a.txt, docs/b.txt, other/c.txt') (Sorted $archive)
Undo $app
Check '削除が戻る' ((Sorted $archive) -eq 'docs/a.txt, docs/b.txt, other/c.txt, top.txt') (Sorted $archive)
Check 'ここでも元どおり' ((Hash $archive) -eq $original)
Undo $app
Check 'もう戻せない' ((Get-Status $app) -eq '元に戻せる操作がありません') (Get-Status $app)

Section 'コメントの変更を戻す'
$menu = Open-BlankMenu $app
Push (ByName $menu '書庫のコメント')
$window = Find-Window $app '書庫のコメント - sample.zip' 10000
if ($window) {
    Set-Text (ById $window 'CommentBox') 'あとで消すコメント'
    Push (ById $window 'SaveButton')
}
Wait-Idle $app
Check 'コメントが付く' ((Hash $archive) -ne $original)
Undo $app
Check 'コメントを付ける前に戻る' ((Hash $archive) -eq $original)
$notice = ById $app.Window 'CommentButton'
Check 'コメントの知らせも消える' (-not ($notice -and -not $notice.Current.IsOffscreen))

Section 'コメントを戻したあとに、その前の削除も戻す'
# コメントは書庫をその場で書き戻す。更新日時まで戻さないと、ほかのソフトが書き換えたと取り違える (#261)
Remove-Row $app 'top.txt'
$menu = Open-BlankMenu $app
Push (ByName $menu '書庫のコメント')
$window = Find-Window $app '書庫のコメント - sample.zip' 10000
if ($window) {
    Set-Text (ById $window 'CommentBox') '削除のあとのコメント'
    Push (ById $window 'SaveButton')
}
Wait-Idle $app
Start-Sleep -Milliseconds 1500
Undo $app
Check 'コメントが戻る' ((Get-Status $app) -eq '元に戻しました: コメントの変更') (Get-Status $app)
Start-Sleep -Milliseconds 1500
Undo $app
$box = Find-MessageBox $app 2000
Check 'ほかのソフトのせいにしない' ($null -eq $box) $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'OK' }
Check '削除も戻る' ((Sorted $archive) -eq 'docs/a.txt, docs/b.txt, other/c.txt, top.txt') (Sorted $archive)
Check 'ここでも元どおり' ((Hash $archive) -eq $original)

Section 'ほかのソフトが書き換えたあとは戻さない'
Remove-Row $app 'top.txt'
# 外で 1 個足す。戻すとこれが消えるので、戻してはいけない
$zip = [System.IO.Compression.ZipFile]::Open($archive, [System.IO.Compression.ZipArchiveMode]::Update)
try { $entry = $zip.CreateEntry('outside.txt'); $w = New-Object System.IO.StreamWriter($entry.Open()); $w.Write('x'); $w.Dispose() }
finally { $zip.Dispose() }
Start-Sleep -Milliseconds 1500
$box = $null
Focus-App $app
(ById $app.Window 'EntryList').SetFocus()
Send-Keys $app '^z'
$box = Find-MessageBox $app 10000
Check '戻せない理由を言う' ($box -and $box.Text -match 'ほかのソフトで書き換えられたため、元に戻せません') $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'OK' }
Wait-Idle $app
Check '外で足したものは残る' ((Sorted $archive) -match 'outside\.txt') (Sorted $archive)
Stop-Expzip $app

Section '書庫を取っておけないときは、削除の前にもう一度尋ねる'
# 取っておけないと戻せないので、戻せる前提の最初の確認だけでは足りない (#565)。
# 一時フォルダーをこの節だけのものにし、置き場の中の「undo」をファイルにして、取っておく先を作れなくする
$temp = Join-Path $script:Work 'noundo_temp'
New-Item -ItemType Directory -Force $temp | Out-Null
$archive = New-Sample 'noundo.zip'
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$env:TEMP = $temp
$env:TMP = $temp
try {
    $app = Start-Expzip @($archive)
}
finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}

# 1 回消して、置き場を作らせる
Remove-Row $app 'top.txt'
Check '取っておけるうちは戻せると知らせる' ((Get-Status $app) -eq '1 個の項目を削除しました (Ctrl+Z で元に戻せます)') (Get-Status $app)
$session = @(Get-ChildItem (Join-Path $temp 'Expzip') -Directory -Filter 'session-*' -ErrorAction SilentlyContinue)
Check '置き場が 1 つできる' ($session.Count -eq 1) ($session.FullName -join ', ')
if ($session.Count -eq 1) {
    $store = Join-Path $session[0].FullName 'undo'
    Remove-Item -LiteralPath $store -Recurse -Force
    Set-Content -LiteralPath $store -Value 'not a folder'
}

$before = Hash $archive
$want = 'この書庫は元に戻すための控えを残せないため、削除すると元に戻せません。削除しますか?'
Select-Row $app 'docs' | Out-Null
Send-Keys $app '{DEL}'
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
$box = Find-MessageBox $app
Check 'もう一度尋ねる' ($box -and $box.Text -eq $want) $(if ($box) { $box.Text })
Check '口は はい / いいえ' ($box -and ($box.Buttons -contains 'はい(Y)') -and ($box.Buttons -contains 'いいえ(N)')) $(if ($box) { $box.Buttons -join ', ' })
if ($box) { Close-MessageBox $box 'いいえ(N)' }
Wait-Idle $app
Check 'いいえなら書庫は 1 バイトも変わらない' ((Hash $archive) -eq $before)
Check 'いいえならやめたと言う' ((Get-Status $app) -eq '削除を中断しました') (Get-Status $app)

Select-Row $app 'docs' | Out-Null
Send-Keys $app '{DEL}'
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
$box = Find-MessageBox $app
Check '2 回目も尋ねる' ($box -and $box.Text -eq $want) $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'はい(Y)' }
Wait-Idle $app
Check 'はいなら消える' ((Sorted $archive) -eq 'other/c.txt') (Sorted $archive)
# 数は、フォルダーの中で消えたファイル (docs/a.txt と docs/b.txt) の数
Check '戻せるとは言わない' ((Get-Status $app) -eq '2 個の項目を削除しました') (Get-Status $app)
Stop-Expzip $app

Complete-Suite
