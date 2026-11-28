# 項目ごとに別のパスワードが付いた ZIP (#438)
# a.txt と c.txt はパスワード one、sub/b.txt と sub/inner.zip はパスワード two。AES と旧方式 (ZipCrypto) の 2 つ。
# Windows PowerShell には項目ごとにパスワードを変えて ZIP を作るツールが無いので、作っておいたものを使う (tests\ui\fixtures)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordItems'
Set-Settings

$wrong = 'パスワードが違います。もう一度操作すると、パスワードを入力し直せます。項目ごとに別のパスワードが付いた書庫では、同じパスワードの項目だけを選んでください。'

# パスワードのウィンドウに打ち込んで確定する。ウィンドウが出なければ $null。出たら、ウィンドウの文を返す
function Enter-Password($App, [string]$Text, [int]$TimeoutMs = 8000) {
    $dialog = Find-Window $App 'パスワード' $TimeoutMs
    if ($null -eq $dialog) { return $null }
    $prompt = (ByType $dialog $script:ControlType::Text | ForEach-Object { $_.Current.Name }) -join "`n"
    $box = ByType $dialog $script:ControlType::Edit | Select-Object -First 1
    $box.SetFocus()
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait($Text)
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    Start-Sleep -Milliseconds 900
    return $prompt.Replace("`r`n", "`n")
}

# パスワードのウィンドウが出ていないことを確かめる (少し待つ)
function Test-NoPasswordAsked($App) {
    return $null -eq (Find-Window $App 'パスワード' 1500)
}

function New-Folder([string]$Name) {
    $path = Join-Path $script:Work $Name
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    return $path
}

# 一時ファイルの置き場で、いちばん新しく作られた名前のファイル。
# 更新日時は書庫に記録された日時 (どれも同じ) になるので、作った日時で選ぶ
function Find-Temp([string]$Name) {
    return Get-ChildItem (Join-Path $env:TEMP 'Expzip') -Recurse -File -Filter $Name -ErrorAction SilentlyContinue |
        Sort-Object CreationTime -Descending | Select-Object -First 1
}

# ファイルを既定のアプリで開いたときのメモ帳を閉じる。今のメモ帳は 1 つのプロセスにタブで開くので、
# このスイートが開いたファイル (a.txt、b.txt) を見ているメモ帳を閉じる
function Stop-NewNotepads($Before) {
    Start-Sleep -Milliseconds 1500
    Get-Process notepad -ErrorAction SilentlyContinue |
        Where-Object { $Before -notcontains $_.Id -or $_.MainWindowTitle -match '^[ab]\.txt' } |
        ForEach-Object { $_.Kill() }
}

# 前に途中で止まった回が残したエクスプローラーとメモ帳を閉じる。残っていると、ドラッグが古いウィンドウに落ちる
function Close-Leftovers {
    $script:Automation::RootElement.FindAll($script:Scope::Children,
        (Condition $script:Automation::ClassNameProperty 'CabinetWClass')) |
        Where-Object { $_.Current.Name -match '^(aes|zipcrypto)-okiba' } |
        ForEach-Object { [ExpzipUi.Native]::PostMessage([IntPtr]$_.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }
    Stop-NewNotepads @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    Start-Sleep -Milliseconds 800
}
Close-Leftovers

# 右クリックのメニューの項目を押す。いまの選択のままメニューを出す。押せなかったら false
function Invoke-Menu($App, [string]$Item) {
    Send-Keys $App '+{F10}'
    $menu = Find-DropDown $App
    $entry = if ($menu) { ByName $menu $Item }
    if ($null -eq $entry -or -not $entry.Current.IsEnabled) {
        Close-DropDown $App
        return $false
    }
    Push $entry
    return $true
}

# sub に入る / いちばん上へ戻る
function Enter-Sub($App) {
    Select-Row $App 'sub' | Out-Null
    Send-Keys $App '{ENTER}'
    Wait-Idle $App
    Start-Sleep -Milliseconds 400
}
function Leave-Sub($App) {
    Send-Keys $App '{BACKSPACE}'
    Wait-Idle $App
    Start-Sleep -Milliseconds 400
}

# エクスプローラーを開いて Expzip の横に並べる
function Open-Explorer($App, [string]$Folder) {
    $leaf = Split-Path $Folder -Leaf
    Start-Process explorer.exe "`"$Folder`""
    $explorer = Wait-Until -TimeoutMs 15000 {
        $script:Automation::RootElement.FindAll($script:Scope::Children,
            (Condition $script:Automation::ClassNameProperty 'CabinetWClass')) |
            Where-Object { $_.Current.Name -match ('^' + [regex]::Escape($leaf)) } | Select-Object -First 1
    }
    if ($null -eq $explorer) { return $null }
    $appRect = $App.Window.Current.BoundingRectangle
    $screen = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $width = [int]$appRect.Width
    if ($appRect.Right + 20 + $width -le $screen.Right) { $left = $appRect.Right + 20 }
    elseif ($appRect.Left - $width - 20 -ge $screen.Left) { $left = $appRect.Left - $width - 20 }
    else {
        $width = [int](($screen.Width - 20) / 2)
        [ExpzipUi.Native]::MoveWindow([IntPtr]$App.Window.Current.NativeWindowHandle, [int]$screen.Left, [int]$appRect.Top, $width, [int]$appRect.Height, $true) | Out-Null
        $left = $screen.Left + $width + 20
    }
    [ExpzipUi.Native]::MoveWindow([IntPtr]$explorer.Current.NativeWindowHandle, [int]$left, [int]$appRect.Top, $width, [int]$appRect.Height, $true) | Out-Null
    Start-Sleep -Milliseconds 800
    return $explorer
}

# 行をつかんでエクスプローラーの項目ビューへ落とす
function Invoke-DragOut($App, $Explorer, [string]$Row) {
    Focus-App $App
    $name = (ByName (Find-Row $App $Row) $Row).Current.BoundingRectangle
    $items = Find-One $Explorer (Condition $script:Automation::ClassNameProperty 'UIItemsView')
    $target = if ($items) { $items.Current.BoundingRectangle } else { $Explorer.Current.BoundingRectangle }
    Invoke-MouseDrag ([int]($name.X + $name.Width / 2)) ([int]($name.Y + $name.Height / 2)) `
        ([int]($target.X + $target.Width / 2)) ([int]($target.Y + $target.Height / 2))
}

function Test-Kind([string]$Kind) {
    $archive = Join-Path $script:Work "items-$Kind.zip"
    Copy-Item (Join-Path $PSScriptRoot "..\fixtures\password_items_$Kind.zip") $archive
    $app = Start-Expzip @($archive)

    Section "$($Kind): 全部を one で展開する"
    $all = New-Folder "$Kind-all"
    Push (ById $app.Window 'ExtractButton')
    Check '展開先を尋ねる' (Complete-FileDialog $app '書庫全体の展開先を選択' $all)
    $prompt = Enter-Password $app 'one'
    Check 'パスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app 30000
    Check '結果を知らせる' ($null -ne $box)
    if ($box) {
        Check 'b.txt は理由と一緒に出る' ($box.Text -match ('sub/b\.txt.*' + [regex]::Escape($wrong))) $box.Text
        Check 'inner.zip も出る' ($box.Text -match 'sub/inner\.zip') $box.Text
        Check '予期しないエラーではない' ($box.Text -notmatch '予期しない') $box.Text
        Close-MessageBox $box 'OK'
    }
    Check 'a.txt と c.txt ができる' ((Test-Path (Join-Path $all 'a.txt')) -and (Test-Path (Join-Path $all 'c.txt')))
    Check 'sub フォルダーはできない' (-not (Test-Path (Join-Path $all 'sub')))

    Section "$($Kind): b.txt だけを選んで two で展開する"
    Enter-Sub $app
    Select-Row $app 'b.txt' | Out-Null
    $b = New-Folder "$Kind-b"
    Push (ById $app.Window 'ExtractButton')
    Check '展開先を尋ねる' (Complete-FileDialog $app '選択した項目の展開先を選択' $b)
    $prompt = Enter-Password $app 'two'
    Check '忘れたので尋ね直す (「違います」とは言わない)' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app 30000
    if ($box) {
        Check '失敗した項目は無い' ($box.Text -notmatch 'パスワードが違います') $box.Text
        Close-MessageBox $box 'OK'
    }
    $made = @(Get-ChildItem $b -Recurse -File -Filter 'b.txt')
    Check 'b.txt ができる' ($made.Count -eq 1) ((Get-ChildItem $b -Recurse | ForEach-Object { $_.FullName }) -join ', ')
    if ($made.Count -eq 1) {
        Check 'b.txt の中身' ((Get-Content $made[0].FullName -Raw -Encoding UTF8) -match 'パスワード two') }

    Section "$($Kind): 続けて全部を選んで展開する"
    Leave-Sub $app
    Select-Row $app 'a.txt' | Out-Null
    Send-Keys $app '^a'
    $again = New-Folder "$Kind-again"
    Push (ById $app.Window 'ExtractButton')
    Check '展開先を尋ねる' (Complete-FileDialog $app '選択した項目の展開先を選択' $again)
    $prompt = Enter-Password $app 'one'
    Check 'two は a.txt に合わないので尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app 30000
    if ($box) {
        Check 'b.txt は理由と一緒に出る' ($box.Text -match [regex]::Escape($wrong)) $box.Text
        Close-MessageBox $box 'OK'
    }
    Check 'a.txt ができる' (Test-Path (Join-Path $again 'a.txt'))

    Section "$($Kind): sub だけから新しい書庫を作る"
    Select-Row $app 'sub' | Out-Null
    Check 'メニューから作る' (Invoke-Menu $app '新しい書庫を作成')
    $new = Join-Path $script:Work "$Kind-sub.zip"
    Check '保存先を決める' (Complete-FileDialog $app '新しい書庫を作成' $new)
    $prompt = Enter-Password $app 'two'
    Check '忘れたので尋ね直す' ($prompt -match 'はパスワードで保護されています。') $prompt
    Wait-Idle $app
    $box = Find-MessageBox $app 3000
    if ($box) {
        Check '知らせが出ない' $false $box.Text
        Close-MessageBox $box 'OK'
    }
    Check '書庫ができる' (Test-Path $new)
    if (Test-Path $new) {
        $names = @(Get-ZipNames $new | Sort-Object)
        Check 'b.txt と inner.zip が入る' (($names -join ', ') -match 'b\.txt' -and ($names -join ', ') -match 'inner\.zip') ($names -join ', ')
    }
    # 新しい書庫は新しいタブで開くので、元の書庫のタブに戻る
    Select-Element (Get-Tabs $app)[0]
    Wait-Idle $app

    Section "$($Kind): 全部を選ぶと新しい書庫を作らずに知らせる"
    Select-Row $app 'a.txt' | Out-Null
    Send-Keys $app '^a'
    Check 'メニューから作る' (Invoke-Menu $app '新しい書庫を作成')
    $refused = Join-Path $script:Work "$Kind-all.zip"
    Check '保存先を決める' (Complete-FileDialog $app '新しい書庫を作成' $refused)
    $prompt = Enter-Password $app 'one'
    Check 'two は a.txt に合わないので尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app 30000
    Check '作れないと知らせる' ($box -and $box.Text -match [regex]::Escape($wrong)) $(if ($box) { $box.Text })
    if ($box) { Close-MessageBox $box 'OK' }
    Check '書庫はできない' (-not (Test-Path $refused))

    Section "$($Kind): b.txt を開く"
    Enter-Sub $app
    $notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    Select-Row $app 'b.txt' | Out-Null
    Check '開く' (Invoke-Menu $app '開く')
    $prompt = Enter-Password $app 'two'
    Check '忘れたので尋ね直す' ($prompt -match 'はパスワードで保護されています。') $prompt
    Wait-Idle $app
    $status = Get-Status $app
    Check '読み取りのみと知らせる' ($status -eq 'b.txt を開きました (書庫のほかの項目と別のパスワードが付いているため、書き換えても書庫は更新されません)') $status
    Stop-NewNotepads $notepads
    $temp = Find-Temp 'b.txt'
    Check '一時ファイルがある' ($null -ne $temp)
    if ($temp) {
        Add-Content -LiteralPath $temp.FullName -Value '書き換え' -Encoding UTF8
        $box = Find-MessageBox $app 4000
        Check '書き換えても反映するかを尋ねない' ($null -eq $box) $(if ($box) { $box.Text })
        if ($box) { Close-MessageBox $box 'いいえ(N)' }
    }

    Section "$($Kind): b.txt をもう一度開く (取り出しを省く)"
    $notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    Select-Row $app 'b.txt' | Out-Null
    Invoke-Menu $app '開く' | Out-Null
    Check '覚えているので尋ねない' (Test-NoPasswordAsked $app)
    Wait-Idle $app
    $status = Get-Status $app
    Check '読み取りのみと知らせる' ($status -match '^b\.txt を開きました \(書庫のほかの項目と別のパスワードが付いているため') $status
    Stop-NewNotepads $notepads

    Section "$($Kind): inner.zip を開く"
    Select-Row $app 'inner.zip' | Out-Null
    Send-Keys $app '{ENTER}'
    Wait-Idle $app
    Check '新しいタブで開く' ((Get-Tabs $app).Count -ge 2) ((@(Get-Tabs $app | ForEach-Object { $_.Current.Name })) -join ', ')
    $status = Get-Status $app
    Check '名前を付けて保存だけと知らせる' ($status -eq "inner.zip には items-$Kind.zip のほかの項目と別のパスワードが付いているため、「名前を付けて保存」でのみ保存できます") $status
    $save = ById $app.Window 'SaveButton'
    Check '保存のボタンは名前を付けて保存' ($save -and $save.Current.Name -eq '名前を付けて保存') $(if ($save) { $save.Current.Name })
    Select-Element (Get-Tabs $app)[0]
    Wait-Idle $app

    Section "$($Kind): ドラッグ"
    $okiba = New-Folder "$Kind-okiba"
    $explorer = Open-Explorer $app $okiba
    Check 'エクスプローラーが開く' ($null -ne $explorer)
    if ($explorer) {
        # two を覚えている。b.txt だけなら渡る
        Invoke-DragOut $app $explorer 'b.txt'
        $arrived = Wait-Until -TimeoutMs 10000 { Test-Path (Join-Path $okiba 'b.txt') }
        Check 'b.txt が渡る' ([bool]$arrived)
        Wait-Idle $app

        # ドラッグで同じ場所に取り出したものを使い回して開いても、見張らない (#438 の実装の確認)
        $notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
        Select-Row $app 'b.txt' | Out-Null
        Invoke-Menu $app '開く' | Out-Null
        Wait-Idle $app
        $status = Get-Status $app
        Check 'ドラッグのあとに開いても読み取りのみ' ($status -match '^b\.txt を開きました \(書庫のほかの項目と別のパスワードが付いているため') $status
        Stop-NewNotepads $notepads

        # いちばん上で a.txt を渡す。two は a.txt に合わないので、先に a.txt を展開して one を覚えさせる。
        # つかんだあとにパスワードのウィンドウを出すと、このテストの操作が止まるため (尋ねる場面は展開で確かめている)
        Leave-Sub $app
        Select-Row $app 'a.txt' | Out-Null
        $one = New-Folder "$Kind-one"
        Push (ById $app.Window 'ExtractButton')
        Complete-FileDialog $app '選択した項目の展開先を選択' $one | Out-Null
        $prompt = Enter-Password $app 'one'
        Check 'two は a.txt に合わないので尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
        $box = Find-MessageBox $app 30000
        if ($box) { Close-MessageBox $box 'OK' }
        Select-Row $app 'a.txt' | Out-Null
        Invoke-DragOut $app $explorer 'a.txt'
        Check 'one を覚えているので尋ねない' (Test-NoPasswordAsked $app)
        $arrived = Wait-Until -TimeoutMs 10000 { Test-Path (Join-Path $okiba 'a.txt') }
        Check 'a.txt が渡る' ([bool]$arrived)
        Wait-Idle $app

        # 全部を選んでつかむと、b.txt と inner.zip は one に合わないので、始めずに知らせる。
        # つかんでいる途中で知らせのウィンドウが出ると、このテストの操作 (マウスを送る仕組み) が止まるので、ここでは試さない。
        # 知らせの中身は、選んだ項目から新しい書庫を作る場面と同じ一覧 (上で確かめた)
        Skip 'ドラッグで全部を選ぶと始めずに知らせる' 'つかんでいる途中でウィンドウが出ると、テストの操作が止まるため'
        [ExpzipUi.Native]::PostMessage([IntPtr]$explorer.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    }

    Section "$($Kind): 検査とハッシュ値"
    Push (ById $app.Window 'InspectButton')
    $prompt = Enter-Password $app 'one' 3000
    Wait-Idle $app 60000
    $window = Find-Window $app "検査結果 - items-$Kind.zip" 30000
    Check '検査のウィンドウが開く' ($null -ne $window)
    if ($window) {
        $rows = @((ById $window 'FindingList').FindAll($script:Scope::Children,
            (Condition $script:Automation::ControlTypeProperty $script:ControlType::DataItem)) | ForEach-Object { $_.Current.Name })
        Check 'b.txt が読めなかった項目に出る' (($rows -join ' / ') -match ('sub/b\.txt.*' + [regex]::Escape('パスワードが違います。'))) ($rows -join ' / ')
        Push (ById $window 'CloseButton')
    }
    Select-Row $app 'a.txt' | Out-Null
    Send-Keys $app '^a'
    Check 'ハッシュ値を押せる' (Invoke-Menu $app 'ハッシュ値を計算')
    $prompt = Enter-Password $app 'one'
    Check '検査のあとで忘れたので尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $window = Find-Window $app "ハッシュ値 - items-$Kind.zip" 30000
    Check 'ハッシュ値のウィンドウが開く' ($null -ne $window)
    if ($window) {
        Wait-Until { (ById $window 'Headline').Current.Name -match '計算しました$' } 30000 | Out-Null
        $rows = @((ById $window 'HashList').FindAll($script:Scope::Children,
            (Condition $script:Automation::ControlTypeProperty $script:ControlType::DataItem)) | ForEach-Object { $_.Current.Name })
        Check 'b.txt は読めなかったと出る' (($rows -join ' / ') -match ('sub/b\.txt.*' + [regex]::Escape('パスワードが違います。'))) ($rows -join ' / ')
        Check 'a.txt は値が出る' (($rows -join ' / ') -match 'a\.txt、SHA-256: [0-9a-f]{64}') ($rows -join ' / ')
        Push (ById $window 'CloseButton')
    }

    Section "$($Kind): a.txt を開くと見張る"
    $notepads = @(Get-Process notepad -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    Select-Row $app 'a.txt' | Out-Null
    Check '開く' (Invoke-Menu $app '開く')
    $prompt = Enter-Password $app 'one'
    Check 'ハッシュ値のあとで忘れたので尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    Wait-Idle $app
    $status = Get-Status $app
    Check '見張ると知らせる' ($status -eq 'a.txt を開きました。保存すると、書庫に反映するか確認します') $status
    Stop-NewNotepads $notepads
    $temp = Find-Temp 'a.txt'
    if ($temp) {
        Add-Content -LiteralPath $temp.FullName -Value '書き換え' -Encoding UTF8
        $box = Find-MessageBox $app 8000
        Check '書き換えると反映するかを尋ねる' ($box -and $box.Text -match '変更されました。書庫に反映しますか') $(if ($box) { $box.Text })
        if ($box) { Close-MessageBox $box 'いいえ(N)' }
    }

    Stop-Expzip $app -Force
}

Test-Kind 'aes'
Test-Kind 'zipcrypto'

Complete-Suite
