# 書庫の中を見て回る: ツリー、場所の区切り (#90)、キー操作 (#12, #46)、タブ (#22、#337)、中の書庫 (#30)、7z (#233)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'Browse'
Set-Settings

$innerPath = New-TestZip (Join-Path $script:Work 'inner-src.zip') ([ordered]@{
    '内側メモ.txt'   = 'memo'
    '資料/'          = ''
    '資料/表.csv'    = 'a,b'
})
$archive = New-TestZip (Join-Path $script:Work '外側.zip') ([ordered]@{
    '資料/'              = ''
    '資料/2024/'         = ''
    '資料/2024/報告.txt' = 'report'
    '資料/空/'           = ''
    'readme.txt'         = 'readme'
    '内側.zip'           = [System.IO.File]::ReadAllBytes($innerPath)
})

function Crumbs($App) {
    return @(ByType (ById $App.Window 'Crumbs') $script:ControlType::Button |
        ForEach-Object { $_.Current.Name } | Where-Object { $_ -notmatch ' の中$' }) -join ' > '
}

$app = Start-Expzip @($archive)

Section '開いた直後'
Check 'ルートの中身が並ぶ' (((Get-RowNames $app) -join ', ') -eq '資料, readme.txt, 内側.zip') ((Get-RowNames $app) -join ', ')
Check '場所の区切りは書庫の名前だけ' ((Crumbs $app) -eq '外側.zip') (Crumbs $app)
# 支援技術が読む行の名前。入れていないと行の型の名前が読まれる (#109)
$rowNames = @(Get-Rows $app | ForEach-Object { $_.Current.Name })
Check '行の名前は項目の名前' (($rowNames -join ', ') -eq '資料, readme.txt, 内側.zip') ($rowNames -join ', ')
Check '件数' ((Texts $app.Window) -match '3 個のファイル')

Section 'ファイルの絵'
# 絵はエクスプローラーと同じもの (#158)。以前はファイルなら種類によらず全部同じ絵だった。
# 絵そのものは支援技術の木に出さないので、省かれたものまで含む木で探し、描かれた点を比べる
function Get-IconPixels($App, [string]$Name) {
    $icon = Get-Marks (Find-Row $App $Name) 'EntryIcon' | Select-Object -First 1
    if ($null -eq $icon) { return $null }
    $r = $icon.Current.BoundingRectangle
    $bmp = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bmp.Size)
    $g.Dispose()
    $stream = New-Object System.IO.MemoryStream
    $bmp.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return [Convert]::ToBase64String($stream.ToArray())
}
Focus-App $app
$text = Get-IconPixels $app 'readme.txt'
$zip = Get-IconPixels $app '内側.zip'
$folder = Get-IconPixels $app '資料'
Check '絵が出ている' ($text -and $zip -and $folder)
Check '種類が違えば絵も違う' ($text -and $zip -and $text -ne $zip)
Check 'フォルダーとファイルの絵が違う' ($folder -and $text -and $folder -ne $text)

Section '区切りの一覧'
# 区切り (›) を押すと、その場所の中のフォルダーが並ぶ (#90)
$inside = ByType (ById $app.Window 'Crumbs') $script:ControlType::Button |
    Where-Object { $_.Current.Name -match ' の中$' } | Select-Object -First 1
Focus-App $app
Push $inside 900
$menu = Find-DropDown $app
$items = @(if ($menu) { ByType $menu $script:ControlType::MenuItem })
Check '中のフォルダーが並ぶ' ((($items | ForEach-Object { $_.Current.Name }) -join ', ') -eq '資料') (($items | ForEach-Object { $_.Current.Name }) -join ', ')
# 名前が読める字で描かれている (#144)。区切りのボタンは絵の書体なので、それを受け継ぐと
# 名前がすべて □ になる。項目の名前 (支援技術が読むもの) は正しいままなので、描かれたものを見る。
# 一覧の行に同じ名前があるので、描かれた字の幅と本来の幅の比を、行のものと比べる
if ($items.Count -gt 0) {
    $itemText = ByType $items[0] $script:ControlType::Text | Select-Object -First 1
    $itemRect = if ($itemText) { $itemText.Current.BoundingRectangle } else { $items[0].Current.BoundingRectangle }
    $rowRect = (ByName (Find-Row $app '資料') '資料').Current.BoundingRectangle
    $menuInk = Measure-InkWidth $itemRect
    $rowInk = Measure-InkWidth $rowRect
    Check '一覧の名前が読める字で描かれる' ($rowInk -gt 0 -and [Math]::Abs($menuInk / $rowInk - 1) -lt 0.15) "一覧 $menuInk px / 行 $rowInk px"
}
Close-DropDown $app

Section 'Enter でフォルダーに入る'
Select-Row $app '資料' | Out-Null
Send-Keys $app '{ENTER}'
Check '中身が並ぶ' (((Get-RowNames $app) -join ', ') -eq '2024, 空') ((Get-RowNames $app) -join ', ')
Check '区切りが伸びる' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)

Select-Row $app '空' | Out-Null
Send-Keys $app '{ENTER}'
Check '空のフォルダーはそう言う' ((Texts $app.Window) -match 'このフォルダーは空です')

Section 'Backspace で戻る'
# 空のフォルダーでは入力先が一覧に無い。それでも戻れる (#212)
Send-Keys $app '{BACKSPACE}'
Check '1 つ上に戻る' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
# 場所を文字として選んでいるときは戻らない (#212)
(ById $app.Window 'AddressBar').SetFocus()
Send-Keys $app '{BACKSPACE}'
Check 'アドレスバーでは戻らない' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
Send-Keys $app '{ESC}'
Select-Row $app '2024' | Out-Null
Send-Keys $app '{BACKSPACE}'
Send-Keys $app '{BACKSPACE}'
Check 'ルートまで戻る' ((Crumbs $app) -eq '外側.zip') (Crumbs $app)

Section 'Alt+↑ で戻る'
# Backspace と同じ動き (#213)
Select-Row $app '資料' | Out-Null
Send-Keys $app '{ENTER}'
Select-Row $app '2024' | Out-Null
Send-Keys $app '{ENTER}'
Send-Keys $app '%{UP}'
Check '1 つ上に戻る' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
# 文字を消すキーではないので、アドレスバーでも戻る (#213)
(ById $app.Window 'AddressBar').SetFocus()
Send-Keys $app '%{UP}'
Check 'アドレスバーでも戻る' ((Crumbs $app) -eq '外側.zip') (Crumbs $app)

Section '戻る・進む'
# タブごとに、移った場所の履歴を持つ (#309)。上の操作で 資料 → 2024 → 資料 → ルート と移っている
$back = ById $app.Window 'BackButton'
$forward = ById $app.Window 'ForwardButton'
$up = ById $app.Window 'UpButton'
Check '戻るの名前' ($back.Current.Name -eq '戻る') $back.Current.Name
Check '進むの名前' ($forward.Current.Name -eq '進む') $forward.Current.Name
Check '上への名前' ($up.Current.Name -eq '上へ') $up.Current.Name
Check 'ルートでは上へを押せない' (-not $up.Current.IsEnabled)
Check '戻るを押せる' $back.Current.IsEnabled
Check 'まだ進むは押せない' (-not $forward.Current.IsEnabled)
Push $back
Check '戻るで前の場所へ' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
Check '戻ると進むを押せる' $forward.Current.IsEnabled
Send-Keys $app '%{LEFT}'
Check 'Alt+← でもう 1 つ前へ' ((Crumbs $app) -eq '外側.zip > 資料 > 2024') (Crumbs $app)
Send-Keys $app '%{RIGHT}'
Check 'Alt+→ で進む' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
Push $forward
Check '進むで元の場所へ' ((Crumbs $app) -eq '外側.zip') (Crumbs $app)
Check '進み切ると進むは押せない' (-not $forward.Current.IsEnabled)
Select-Row $app '資料' | Out-Null
Send-Keys $app '{ENTER}'
Push $up
Check '上へで 1 つ上に' ((Crumbs $app) -eq '外側.zip') (Crumbs $app)
Send-Keys $app '%{LEFT}'
Check '上へで移った分も戻れる' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
Push $up

Section '形式と文字付きのボタン'
# 形式はステータスバーの右端に出す。タイトルバーにはタブを置いたので (#309)
$format = ById $app.Window 'FormatInfo'
Check '形式が右端に出る' ($format.Current.Name -eq '[ZIP]') $format.Current.Name
# よく使うボタンには名前を添える (#309)
foreach ($id in 'OpenButton', 'ExtractButton', 'AddButton', 'InspectButton') {
    $button = ById $app.Window $id
    Check "$id に名前が見える" (((Texts $button) -split ' \| ') -contains $button.Current.Name) (Texts $button)
}

Section 'ツリー'
$tree = ById $app.Window 'FolderTree'
$root = ByType $tree $script:ControlType::TreeItem | Select-Object -First 1
Check 'ルートは書庫の名前' ($root.Current.Name -match '外側\.zip' -or (Texts $root) -match '外側\.zip') (Texts $root)
Expand-Element $root
$folder = ByType $tree $script:ControlType::TreeItem | Where-Object { $null -ne (ByName $_ '資料') } | Select-Object -Last 1
Check 'フォルダーが並ぶ' ($null -ne $folder)
if ($folder) {
    Select-Element $folder
    Start-Sleep -Milliseconds 600
    Check '選ぶと一覧が移る' ((Crumbs $app) -eq '外側.zip > 資料') (Crumbs $app)
}
Select-Element $root
Start-Sleep -Milliseconds 600

Section '中の書庫を開く'
Select-Row $app '内側.zip' | Out-Null
Send-Keys $app '{ENTER}'
Wait-Idle $app
$tabs = Get-Tabs $app
Check '新しいタブで開く' ($tabs.Count -eq 2) (($tabs | ForEach-Object { $_.Current.Name }) -join ', ')
Check 'どこの中かを知らせる' ((Get-Status $app) -eq '2 個のファイル (外側.zip の中)') (Get-Status $app)
$save = ById $app.Window 'SaveButton'
Check '保存の口が出る' ($save -and -not $save.Current.IsOffscreen -and $save.Current.IsEnabled)
Check '保存の口の名前' ($save.Current.Name -eq '保存') $save.Current.Name
Check '中身が並ぶ' (((Get-RowNames $app) -join ', ') -eq '資料, 内側メモ.txt') ((Get-RowNames $app) -join ', ')

# 中の書庫は一時ファイルで、終えると消えるので、最近開いた書庫には載せない (#254)
function Get-RecentNames($App) {
    Push (ById $App.Window 'RecentButton') 900
    $menu = Find-DropDown $App
    $names = @(if ($menu) { ByType $menu $script:ControlType::MenuItem | ForEach-Object { $_.Current.Name } })
    Close-DropDown $App
    return $names
}
$recent = Get-RecentNames $app
Check '最近開いた書庫に親が載る' (@($recent -match '外側\.zip').Count -eq 1) ($recent -join ', ')
Check '最近開いた書庫に中の書庫は載らない' (@($recent -match '内側\.zip').Count -eq 0) ($recent -join ', ')
# 設定ファイルの日本語は \uXXXX で書かれるので、文字のまま探さず JSON として読む
$saved = @((Read-Settings | ConvertFrom-Json).RecentArchives)
Check '設定にも中の書庫が残らない' (@($saved -match '内側\.zip').Count -eq 0) ($saved -join ', ')

Select-Row $app '内側メモ.txt' | Out-Null
Send-Keys $app '{DEL}'
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
Wait-Idle $app
Check '保存するまでは親はそのまま' ((Get-InnerZipNames $archive '内側.zip') -contains '内側メモ.txt')
# 削除のあとの読み直しでも載らない
$recent = Get-RecentNames $app
Check '読み直しても中の書庫は載らない' (@($recent -match '内側\.zip').Count -eq 0) ($recent -join ', ')

Send-Keys $app '^s'
Wait-Idle $app
Check '反映したと知らせる' ((Get-Status $app) -eq '内側.zip を 外側.zip に反映しました') (Get-Status $app)
$inner = Get-InnerZipNames $archive '内側.zip'
Check '親の書庫の中から消える' (-not ($inner -contains '内側メモ.txt')) ($inner -join ', ')
Check 'ほかの中身は残る' ($inner -contains '資料/表.csv')

Send-Keys $app '^s'
Check '変更が無ければそう言う' ((Get-Status $app) -eq '変更されていないため、反映する内容はありません') (Get-Status $app)

Section 'タブを閉じる'
Send-Keys $app '^w'
Wait-Idle $app
Check 'タブが 1 つに戻る' ((Get-Tabs $app).Count -eq 1)
$save = ById $app.Window 'SaveButton'
Check '保存の口が消える' (($null -eq $save) -or $save.Current.IsOffscreen)
Stop-Expzip $app

Section '書き換えられない書庫の中の書庫は名前を付けて保存だけ (#525)'
# 親の tar は書き換えられない。上書きの「保存」を出さず、開いた時点で「名前を付けて保存」だけにする
# tar の中の名前は ASCII にする。tar.exe が日本語の名前をどの文字コードで書くかに左右されない
$tarSource = Join-Path $script:Work 'tar-src'
New-Item -ItemType Directory -Force $tarSource | Out-Null
New-TestZip (Join-Path $tarSource 'inner.zip') ([ordered]@{ 'メモ.txt' = 'memo' }) | Out-Null
$tar = Join-Path $script:Work '読取.tar'
& "$env:SystemRoot\System32\tar.exe" -cf $tar -C $tarSource 'inner.zip'
$app = Start-Expzip @($tar)
Select-Row $app 'inner.zip' | Out-Null
Send-Keys $app '{ENTER}'
Wait-Idle $app
Check '新しいタブで開く' ((Get-Tabs $app).Count -eq 2) ((@(Get-Tabs $app | ForEach-Object { $_.Current.Name })) -join ', ')
$status = Get-Status $app
Check '名前を付けて保存だけと知らせる' ($status -eq '読取.tar は書き換えられないため、inner.zip は「名前を付けて保存」でのみ保存できます') $status
$save = ById $app.Window 'SaveButton'
Check '保存のボタンは名前を付けて保存' ($save -and $save.Current.Name -eq '名前を付けて保存') $(if ($save) { $save.Current.Name })
# Ctrl+S でも上書きへは進まず、名前を付けて保存のダイアログが開く
$savedAs = Join-Path $script:Work 'inner-保存.zip'
Send-Keys $app '^s'
Check '名前を付けて保存のダイアログで保存できる' (Complete-FileDialog $app '中の書庫に名前を付けて保存' $savedAs)
$saved = Wait-Until -TimeoutMs 8000 { Test-Path -LiteralPath $savedAs }
Check '別のファイルに保存される' ($saved -and ((Get-ZipNames $savedAs) -contains 'メモ.txt'))
# 親への反映は尋ねずにタブを閉じる
Send-Keys $app '^w'
$box = Find-MessageBox $app 3000
Check '閉じるときに反映を尋ねない' ($null -eq $box) $(if ($box) { $box.Text })
if ($box) { Close-MessageBox $box 'いいえ(N)' }
Stop-Expzip $app

Section '中の書庫のタブは親のすぐ右に開く (#206)'
$deep = New-TestZip (Join-Path $script:Work 'deep-src.zip') ([ordered]@{ '奥メモ.txt' = 'deep' })
$middle = New-TestZip (Join-Path $script:Work 'middle-src.zip') ([ordered]@{ '奥.zip' = [System.IO.File]::ReadAllBytes($deep) })
$family = New-TestZip (Join-Path $script:Work '親.zip') ([ordered]@{
    'フォルダー/' = ''
    '中.zip'      = [System.IO.File]::ReadAllBytes($middle)
    '隣.zip'      = [System.IO.File]::ReadAllBytes($deep)
    '写真.jpg'    = 'jpg'
})
function Tab-Order($App) { return (@(Get-Tabs $App | ForEach-Object { $_.Current.Name }) -join ', ') }
function Select-Tab($App, [int]$Index) {
    Select-Element (Get-Tabs $App)[$Index]
    Wait-Idle $App
}

$app = Start-Expzip @($family)
# + の幅 24 から、表示倍率を求める
$tabScale = (ById $app.Window 'NewTabButton').Current.BoundingRectangle.Width / 24
$oneTab = (Get-Tabs $app)[0].Current.BoundingRectangle.Width
Check 'タブが 1 つなら幅は 240 (#315)' ([Math]::Abs($oneTab / $tabScale - 240) -le 1) "$($oneTab / $tabScale)"
# 親と関係のないタブを右に置いておく。右の端に足していたら、中の書庫のタブがこれより右に出る
Push (ById $app.Window 'NewTabButton')
Check '+ で別の書庫を作る' (Complete-FileDialog $app '新しい書庫を作成' (Join-Path $script:Work '別.zip'))
Wait-Idle $app
Check '別の書庫は右の端' ((Tab-Order $app) -eq '親.zip, 別.zip') (Tab-Order $app)
Select-Tab $app 0

Select-Row $app '中.zip' | Out-Null
Send-Keys $app '{ENTER}'
Wait-Idle $app
Check 'ダブルクリックでも親のすぐ右' ((Tab-Order $app) -eq '親.zip, 中.zip, 別.zip') (Tab-Order $app)
Select-Row $app '奥.zip' | Out-Null
Send-Keys $app '{ENTER}'
Wait-Idle $app
Check '入れ子でも親のすぐ右' ((Tab-Order $app) -eq '親.zip, 中.zip, 奥.zip, 別.zip') (Tab-Order $app)

# 親の右に子や孫が並んでいれば、その後ろに付ける
Select-Tab $app 0
Check '右クリックから開く' (Open-InNewTab $app '隣.zip')
Check '子たちの後ろに並ぶ' ((Tab-Order $app) -eq '親.zip, 中.zip, 奥.zip, 隣.zip, 別.zip') (Tab-Order $app)
Check '開いたタブを選ぶ' ((Get-Selected (ById $app.Window 'ArchiveTabs')) -eq '隣.zip') (Get-Selected (ById $app.Window 'ArchiveTabs'))
Check 'どこの中かを知らせる' ((Get-Status $app) -eq '1 個のファイル (親.zip の中)') (Get-Status $app)
Check '中身が並ぶ' (((Get-RowNames $app) -join ', ') -eq '奥メモ.txt') ((Get-RowNames $app) -join ', ')
$save = ById $app.Window 'SaveButton'
Check '保存の口が出る' ($save -and -not $save.Current.IsOffscreen -and $save.Current.IsEnabled)

Section '右クリックの「新しいタブで開く」(#206)'
Select-Tab $app 0
Check '開いているものは、そのタブへ移る' (Open-InNewTab $app '中.zip')
Check 'タブは増えない' ((Get-Tabs $app).Count -eq 5) (Tab-Order $app)
Check '中.zip のタブを選ぶ' ((Get-Selected (ById $app.Window 'ArchiveTabs')) -eq '中.zip') (Get-Selected (ById $app.Window 'ArchiveTabs'))

Select-Tab $app 0
# 読めないファイルは、押してから断るのではなく押せなくしておく。フォルダーはその場で中へ入る
foreach ($name in '写真.jpg', 'フォルダー') {
    $menu = Open-RowMenu $app $name
    $item = if ($menu) { ByName $menu '新しいタブで開く' }
    Check "メニューにある ($name)" ($null -ne $item)
    Check "押せない ($name)" ($item -and -not $item.Current.IsEnabled)
    Close-DropDown $app
}
$menu = Open-RowMenu $app '中.zip'
$names = @(if ($menu) { ByType $menu $script:ControlType::MenuItem | ForEach-Object { $_.Current.Name } })
Check '「開く」のすぐ下' (($names -join ', ') -match '^開く, 新しいタブで開く, ') ($names -join ', ')
Close-DropDown $app

Section 'タブの幅とスクロール (#315)'
$tabWidths = @(Get-Tabs $app | ForEach-Object { $_.Current.BoundingRectangle.Width })
$tabSpread = ($tabWidths | Measure-Object -Maximum).Maximum - ($tabWidths | Measure-Object -Minimum).Minimum
Check '名前の長さによらず幅がそろう' ($tabSpread -le 1) ($tabWidths -join ', ')
Check '入りきる間はスクロールのボタンを出さない' ($null -eq (ById $app.Window 'TabScrollBack'))

# 最小の幅まで狭める。タブ 5 個は入りきらなくなる
$tabHandle = $app.Process.MainWindowHandle
$tabWindow = $app.Window.Current.BoundingRectangle
[ExpzipUi.Native]::MoveWindow($tabHandle, [int]$tabWindow.Left, [int]$tabWindow.Top, 10, [int]$tabWindow.Height, $true) | Out-Null
Start-Sleep -Milliseconds 500
Wait-Idle $app
$tabBack = ById $app.Window 'TabScrollBack'
$tabForward = ById $app.Window 'TabScrollForward'
Check '入りきらないとスクロールのボタンを出す' ($tabBack -and $tabForward)
Check 'ボタンに名前がある' ($tabBack.Current.Name -eq '左のタブを表示' -and $tabForward.Current.Name -eq '右のタブを表示')
$tabWidth = (Get-Tabs $app)[0].Current.BoundingRectangle.Width / $tabScale
Check '最小の幅まで縮む' ([Math]::Abs($tabWidth - 100) -le 1) "$tabWidth"
$newRect = (ById $app.Window 'NewTabButton').Current.BoundingRectangle
$grabRight = $app.Window.Current.BoundingRectangle.Right - 138 * $tabScale
Check '+ に届き、つかむ空きが残る' ($newRect.Right -le $grabRight - 47 * $tabScale) "+ の右 $($newRect.Right) / 上限 $grabRight"

function Tab-InView($App, [int]$Index) {
    $strip = (ById $App.Window 'ArchiveTabs').Current.BoundingRectangle
    $rect = (Get-Tabs $App)[$Index].Current.BoundingRectangle
    return $rect.Left -ge $strip.Left - 1 -and $rect.Right -le $strip.Right + 1
}
Select-Tab $app 4
Check '選んだ右端のタブが見える' (Tab-InView $app 4)
Check '右の端では右へ送れない' (-not $tabForward.Current.IsEnabled)
Check '左へ送れる' ($tabBack.Current.IsEnabled)
Push $tabBack
Wait-Idle $app
Check '送ると右へ送れるようになる' ($tabForward.Current.IsEnabled)
Check '送っても選んだタブは変わらない' ((Get-Selected (ById $app.Window 'ArchiveTabs')) -eq (Get-Tabs $app)[4].Current.Name)
Select-Tab $app 0
Check '選んだ左端のタブが見える' (Tab-InView $app 0)
Check '左の端では左へ送れない' (-not $tabBack.Current.IsEnabled)

[ExpzipUi.Native]::MoveWindow($tabHandle, [int]$tabWindow.Left, [int]$tabWindow.Top, [int]$tabWindow.Width, [int]$tabWindow.Height, $true) | Out-Null
Start-Sleep -Milliseconds 500
Wait-Idle $app
Check '広げるとスクロールのボタンが消える' ($null -eq (ById $app.Window 'TabScrollBack'))

Section 'タブの並べ替え (#208)'
function Selected-Tab($App) { return Get-Selected (ById $App.Window 'ArchiveTabs') }
# タブの名前の上の点。× の上で押すと閉じてしまうので、左の端寄りを押す
function Tab-Point($App, [int]$Index, [int]$Offset = 15) {
    $rect = (Get-Tabs $App)[$Index].Current.BoundingRectangle
    return [int]($rect.Left + $Offset), [int]($rect.Top + $rect.Height / 2)
}

Select-Tab $app 0
$rows = (Get-RowNames $app) -join ', '
Send-Keys $app '^+{PGDN}'
Check 'Ctrl+Shift+PageDown で右へ 1 つ' ((Tab-Order $app) -eq '中.zip, 親.zip, 奥.zip, 隣.zip, 別.zip') (Tab-Order $app)
Check '動かしたタブは選んだまま' ((Selected-Tab $app) -eq '親.zip') (Selected-Tab $app)
Check '中身はそのまま' (((Get-RowNames $app) -join ', ') -eq $rows) ((Get-RowNames $app) -join ', ')
Send-Keys $app '^+{PGUP}'
Check 'Ctrl+Shift+PageUp で左へ 1 つ' ((Tab-Order $app) -eq '親.zip, 中.zip, 奥.zip, 隣.zip, 別.zip') (Tab-Order $app)
Send-Keys $app '^+{PGUP}'
Check '左の端では回り込まない' ((Tab-Order $app) -eq '親.zip, 中.zip, 奥.zip, 隣.zip, 別.zip') (Tab-Order $app)

# 右の端の「別.zip」を、「中.zip」の左の端へ運ぶ
$from = Tab-Point $app 4
$to = Tab-Point $app 1 5
Focus-App $app
Invoke-MouseDrag $from[0] $from[1] $to[0] $to[1]
Check 'ドラッグで左へ' ((Tab-Order $app) -eq '親.zip, 別.zip, 中.zip, 奥.zip, 隣.zip') (Tab-Order $app)
Check '運んだタブを選ぶ' ((Selected-Tab $app) -eq '別.zip') (Selected-Tab $app)

# 「親.zip」を、右の端のタブの右半分へ運ぶ
$from = Tab-Point $app 0
$last = (Get-Tabs $app)[4].Current.BoundingRectangle
Focus-App $app
Invoke-MouseDrag $from[0] $from[1] ([int]($last.Right - 5)) $from[1]
Check 'ドラッグで右の端へ' ((Tab-Order $app) -eq '別.zip, 中.zip, 奥.zip, 隣.zip, 親.zip') (Tab-Order $app)
Check '運んだタブを選ぶ (右へ)' ((Selected-Tab $app) -eq '親.zip') (Selected-Tab $app)
Check '運んだタブの中身が出る' (((Get-RowNames $app) -join ', ') -eq $rows) ((Get-RowNames $app) -join ', ')

# 同じタブの上で離したら動かさない。選ぶだけ
$from = Tab-Point $app 2
Focus-App $app
Invoke-MouseDrag $from[0] $from[1] ($from[0] + 2) $from[1]
Check '同じタブの上で離すと並びは変わらない' ((Tab-Order $app) -eq '別.zip, 中.zip, 奥.zip, 隣.zip, 親.zip') (Tab-Order $app)
Check '押したタブを選ぶ' ((Selected-Tab $app) -eq '奥.zip') (Selected-Tab $app)

# 並べ替えても、中の書庫は親へ書き戻せる。親子の関係は並びに頼っていない
Select-Tab $app 1
$save = ById $app.Window 'SaveButton'
Check '並べ替えても保存の口が出る' ($save -and -not $save.Current.IsOffscreen -and $save.Current.IsEnabled)

Section 'タブの右クリック (#337)'
function Tab-MenuNames($Menu) { return (@(ByType $Menu $script:ControlType::MenuItem | ForEach-Object { $_.Current.Name }) -join ', ') }
function Tab-MenuEnabled($Menu, [string]$Name) { $item = ByName $Menu $Name; return $null -ne $item -and $item.Current.IsEnabled }
# キーボードで出す。対象は選んでいるタブ
function Open-TabMenu($App, [int]$Index) {
    Select-Tab $App $Index
    (Get-Tabs $App)[$Index].SetFocus()
    Start-Sleep -Milliseconds 300
    Send-Keys $App '+{F10}'
    return Find-DropDown $App
}

# マウスで、選んでいない右の端のタブを右クリックする
Initialize-Dropper
$point = Tab-Point $app 4
Focus-App $app
[ExpzipUi.Dropper]::RightClick($point[0], $point[1])
$menu = Find-DropDown $app
Check 'タブを右クリックするとメニューが出る' ($null -ne $menu)
Check 'エクスプローラーと同じ並び' ((Tab-MenuNames $menu) -eq '閉じる, 他のタブをすべて閉じる, 右側のタブを閉じる') (Tab-MenuNames $menu)
Check '右の端では「右側のタブを閉じる」を押せない' ($menu -and -not (Tab-MenuEnabled $menu '右側のタブを閉じる'))
Check '右クリックしても選んでいるタブは変わらない' ((Selected-Tab $app) -eq '中.zip') (Selected-Tab $app)
Close-DropDown $app

# 中の書庫に、親へまだ反映していない変更を作る。先に孫のタブを閉じてから、孫の書庫を消す
Select-Tab $app 2
Send-Keys $app '^w'
Wait-Idle $app
Select-Tab $app 1
Select-Row $app '奥.zip' | Out-Null
Send-Keys $app '{DEL}'
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
Wait-Idle $app
Check '反映していない変更がある' ((Tab-Order $app) -eq '別.zip, 中.zip, 隣.zip, 親.zip') (Tab-Order $app)

$menu = Open-TabMenu $app 0
Check 'Shift+F10 でもメニューが出る' ($null -ne $menu)
Check '左の端なら「右側のタブを閉じる」を押せる' (Tab-MenuEnabled $menu '右側のタブを閉じる')
$item = if ($menu) { ByName $menu '他のタブをすべて閉じる' }
if ($item) { Push $item }
# 中の書庫を親より先に閉じるので、親が開いているうちに反映を尋ねる
$box = Find-MessageBox $app
Check '反映していない変更を尋ねる' ($null -ne $box)
if ($box) { Close-MessageBox $box 'キャンセル' }
Wait-Idle $app
Check 'キャンセルすると、そこで止まる' ((Tab-Order $app) -eq '別.zip, 中.zip, 隣.zip, 親.zip') (Tab-Order $app)

$menu = Open-TabMenu $app 0
Check '尋ねたあとに開いても、左の端のタブが対象' (Tab-MenuEnabled $menu '右側のタブを閉じる')
$item = if ($menu) { ByName $menu '他のタブをすべて閉じる' }
if ($item) { Push $item }
$box = Find-MessageBox $app
if ($box) { Close-MessageBox $box 'はい(Y)' }
Wait-Idle $app
Check '他のタブがすべて閉じる' ((Tab-Order $app) -eq '別.zip') (Tab-Order $app)
Check '選んでいるタブは変わらない' ((Selected-Tab $app) -eq '別.zip') (Selected-Tab $app)
$inner = Get-InnerZipNames $family '中.zip'
Check '親を閉じる前に反映した' (-not ($inner -contains '奥.zip')) ($inner -join ', ')
Stop-Expzip $app

Section 'タブの右クリック: 右側のタブを閉じる (#337)'
$app = Start-Expzip @($family)
Push (ById $app.Window 'NewTabButton')
Check '+ でもう 1 つ書庫を作る' (Complete-FileDialog $app '新しい書庫を作成' (Join-Path $script:Work '別2.zip'))
Wait-Idle $app
Select-Tab $app 0
Check '右クリックから開く (右側)' (Open-InNewTab $app '隣.zip')
Check '3 個並ぶ' ((Tab-Order $app) -eq '親.zip, 隣.zip, 別2.zip') (Tab-Order $app)
# 選んでいる右の端のタブを残したまま、選んでいない左の端のタブを右クリックする
Select-Tab $app 2
Initialize-Dropper
$point = Tab-Point $app 0
Focus-App $app
[ExpzipUi.Dropper]::RightClick($point[0], $point[1])
$menu = Find-DropDown $app
Check '1 個目では押せる' (Tab-MenuEnabled $menu '右側のタブを閉じる')
$item = if ($menu) { ByName $menu '右側のタブを閉じる' }
if ($item) { Push $item }
Wait-Idle $app
Check '右側のタブが閉じる' ((Tab-Order $app) -eq '親.zip') (Tab-Order $app)
Check '選んでいたタブが閉じたら、右クリックしたタブを選ぶ' ((Selected-Tab $app) -eq '親.zip') (Selected-Tab $app)
Check '中身も右クリックしたタブのもの' ((Get-RowNames $app) -contains '隣.zip') ((Get-RowNames $app) -join ', ')
$menu = Open-TabMenu $app 0
Check '1 個だけなら「他のタブをすべて閉じる」を押せない' ($menu -and -not (Tab-MenuEnabled $menu '他のタブをすべて閉じる'))
Check '1 個だけでも「閉じる」は押せる' (Tab-MenuEnabled $menu '閉じる')
$item = if ($menu) { ByName $menu '閉じる' }
if ($item) { Push $item }
Wait-Idle $app
Check '「閉じる」でタブが無くなる' ((Get-Tabs $app).Count -eq 0) (Tab-Order $app)
Stop-Expzip $app

Section '開けなかったとき'
$broken = New-TestZip (Join-Path $script:Work '壊れ.zip') ([ordered]@{
    'memo.txt'    = ('hello ' * 2000)
    'wavpack.txt' = 'wavpack'
    'stored.txt'  = ('stored ' * 200)
}) @('stored.txt')
# 先頭の項目の中身を壊す。中身はヘッダー (30 バイト) と名前、拡張フィールドの後ろから始まる
$bytes = [System.IO.File]::ReadAllBytes($broken)
$start = 30 + [BitConverter]::ToUInt16($bytes, 26) + [BitConverter]::ToUInt16($bytes, 28)
foreach ($i in ($start + 3)..($start + 23)) { $bytes[$i] = $bytes[$i] -bxor 0x5A }
# 2 つ目の項目は、圧縮方式をどのライブラリも知らない番号 (97 = WavPack) にする。
# 各項目の見出し (PK 3 4) と一覧 (PK 1 2) の両方に方式が書いてある
for ($i = 0; $i -lt $bytes.Length - 46; $i++) {
    if ($bytes[$i] -ne 0x50 -or $bytes[$i + 1] -ne 0x4B) { continue }
    if ($bytes[$i + 2] -eq 3 -and $bytes[$i + 3] -eq 4) { $method, $nameAt, $lengthAt = 8, 30, 26 }
    elseif ($bytes[$i + 2] -eq 1 -and $bytes[$i + 3] -eq 2) { $method, $nameAt, $lengthAt = 10, 46, 28 }
    else { continue }
    $name = [System.Text.Encoding]::UTF8.GetString($bytes, $i + $nameAt, [BitConverter]::ToUInt16($bytes, $i + $lengthAt))
    if ($name -eq 'wavpack.txt') { $bytes[$i + $method] = 97; $bytes[$i + $method + 1] = 0 }
    # 3 つ目の項目は格納 (圧縮しない)。中身を 1 バイト変えても最後まで読めてしまい、
    # CRC を照合しないと気づけない (#168)
    if ($name -eq 'stored.txt' -and $nameAt -eq 30) {
        $data = $i + 30 + [BitConverter]::ToUInt16($bytes, $i + 26) + [BitConverter]::ToUInt16($bytes, $i + 28)
        $bytes[$data + 100] = $bytes[$data + 100] -bxor 0x01
    }
}
[System.IO.File]::WriteAllBytes($broken, $bytes)

$app = Start-Expzip @($broken)
$idle = Get-Status $app
Select-Row $app 'memo.txt' | Out-Null
Send-Keys $app '{ENTER}'
$box = Find-MessageBox $app
Check '知らせが出る' ($null -ne $box)
if ($box) {
    Check '文言' ($box.Text -match '^memo\.txt を開けませんでした。') $box.Text
    # 圧縮方式は対応しているもの。「対応していない圧縮方式」と取り違えない (#167)
    Check '理由はデータが壊れていること' ($box.Text -match '書庫のデータが壊れています。$') $box.Text
    Close-MessageBox $box 'OK'
}
# 「展開しています…」を残すと、まだ作業中に見える (#157)
Check 'ステータスバーは書庫の説明に戻る' ((Get-Status $app) -eq $idle) (Get-Status $app)

# 本当に知らない方式なら、今どおり方式のせいだと言う (#66)
Select-Row $app 'wavpack.txt' | Out-Null
Send-Keys $app '{ENTER}'
$box = Find-MessageBox $app
Check '知らない方式でも知らせが出る' ($null -ne $box)
if ($box) {
    Check '理由は圧縮方式' ($box.Text -match 'この圧縮方式には対応していません$') $box.Text
    Close-MessageBox $box 'OK'
}

# 格納の項目は、読めても中身が違う。黙って開かない (#168)
Select-Row $app 'stored.txt' | Out-Null
Send-Keys $app '{ENTER}'
$box = Find-MessageBox $app
Check '格納の項目が壊れていても知らせが出る' ($null -ne $box)
if ($box) {
    Check '理由は格納でもデータが壊れていること' ($box.Text -match '^stored\.txt を開けませんでした。' -and $box.Text -match '書庫のデータが壊れています。$') $box.Text
    Close-MessageBox $box 'OK'
}
$leftover = Join-Path $env:TEMP 'Expzip' | Get-ChildItem -Recurse -Filter 'stored.txt' -ErrorAction SilentlyContinue
Check '壊れた中身を一時フォルダーに残さない' (@($leftover).Count -eq 0) (($leftover | ForEach-Object FullName) -join ', ')

# ZIP 以外は別のライブラリで読む。壊れたときの例外もそちらのものになる (#167)。
# 圧縮された tar は一覧を作るのにも中身を読み進めるので、書庫を開く時点で分かる
$source = Join-Path $script:Work 'tgz'
New-Item -ItemType Directory -Force -Path $source | Out-Null
[System.IO.File]::WriteAllText((Join-Path $source 'memo.txt'), ('hello ' * 2000))
$tgz = Join-Path $script:Work '壊れ.tar.gz'
& "$env:SystemRoot\System32\tar.exe" -czf $tgz -C $source memo.txt
# 先頭の 10 バイトは gzip のヘッダー。その後ろの圧縮したデータを壊す
$bytes = [System.IO.File]::ReadAllBytes($tgz)
foreach ($i in 40..60) { $bytes[$i] = $bytes[$i] -bxor 0x5A }
[System.IO.File]::WriteAllBytes($tgz, $bytes)

# 起動時に渡すと、知らせが出ている間は窓を掴めずに待たされる。開いている窓へ落として開く
$center = Get-WindowCenter $app
Invoke-Drop @($tgz) $center.X $center.Y | Out-Null
$box = Find-MessageBox $app
Check 'tar.gz でも知らせが出る' ($null -ne $box)
if ($box) {
    # 以前は「処理中に問題が発生しました」とライブラリの英語の文が出ていた
    Check 'tar.gz でも理由はデータが壊れていること' ($box.Text -match '壊れ\.tar\.gz を開けませんでした。' -and $box.Text -match '書庫のデータが壊れています。$') $box.Text
    Close-MessageBox $box 'OK'
}

Section '7z を開く (#233)'
# Windows には 7z を作る標準のツールが無いので、作っておいたものを使う (tests\ui\fixtures)。
# どちらも d フォルダーに a.txt (hello) と sub\b.txt (world) を入れたもの。
# bad_size.7z は末尾の見出しの大きさを 2 GB に書き換え、見出しの CRC を合わせてある。
# SharpCompress 0.50.4 までは、大きさを確かめる前にメモリを取ろうとして、受け止めない例外で止まっていた
$fixtures = Join-Path $PSScriptRoot '..\fixtures'
$badSize = Join-Path $script:Work 'bad_size.7z'
Copy-Item (Join-Path $fixtures 'bad_size.7z') $badSize
$center = Get-WindowCenter $app
Invoke-Drop @($badSize) $center.X $center.Y | Out-Null
$box = Find-MessageBox $app
Check '見出しが壊れた 7z は知らせが出る' ($null -ne $box)
if ($box) {
    Check '理由はデータが壊れていること' ($box.Text -match 'bad_size\.7z を開けませんでした。' -and $box.Text -match '書庫のデータが壊れています。$') $box.Text
    Close-MessageBox $box 'OK'
}
$app.Process.Refresh()
Check '落ちない' (-not $app.Process.HasExited)

$ok7z = Join-Path $script:Work 'ok.7z'
Copy-Item (Join-Path $fixtures 'ok.7z') $ok7z
$center = Get-WindowCenter $app
Invoke-Drop @($ok7z) $center.X $center.Y | Out-Null
Wait-Idle $app
Check '新しいタブで開く' (((Get-Tabs $app).Count -eq 2) -and (Get-Tabs $app)[1].Current.Name -match 'ok\.7z') ((Get-Tabs $app | ForEach-Object { $_.Current.Name }) -join ', ')
Check 'ルートにフォルダーが出る' (((Get-RowNames $app) -join ', ') -eq 'd') ((Get-RowNames $app) -join ', ')
Select-Row $app 'd' | Out-Null
Send-Keys $app '{ENTER}'
Check 'フォルダーの中が並ぶ' ((((Get-RowNames $app) | Sort-Object) -join ', ') -eq 'a.txt, sub') ((Get-RowNames $app) -join ', ')
Send-Keys $app '{BACKSPACE}'

$destination = Join-Path $script:Work '7z'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
Push (ById $app.Window 'ExtractButton')
Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $destination)
$box = Find-MessageBox $app 30000
if ($box) { Close-MessageBox $box 'OK' }
$a = Join-Path $destination 'd\a.txt'
$b = Join-Path $destination 'd\sub\b.txt'
Check '中身が元と同じ' ((Test-Path $a) -and (Test-Path $b) -and [IO.File]::ReadAllText($a) -eq "hello`n" -and [IO.File]::ReadAllText($b) -eq "world`n") ((Get-ChildItem $destination -Recurse -File | ForEach-Object { $_.FullName.Substring($destination.Length + 1) }) -join ', ')

Stop-Expzip $app
Complete-Suite
