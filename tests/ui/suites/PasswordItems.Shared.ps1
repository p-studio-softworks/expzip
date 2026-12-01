# 項目ごとに別のパスワードが付いた ZIP (#438)
# a.txt と c.txt はパスワード one、sub/b.txt と sub/inner.zip はパスワード two。AES と旧方式 (ZipCrypto) の 2 つ。
# Windows PowerShell には項目ごとにパスワードを変えて ZIP を作るツールが無いので、作っておいたものを使う (tests\ui\fixtures)
# 2 つを 1 本で走らせると 1 本あたりの時間の上限 (300 秒) を超えるので、PasswordItems.Tests.ps1 (AES) と
# PasswordItemsZipCrypto.Tests.ps1 に分け、どちらもこのファイルを読む。Start-Suite のあとで読む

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
        Where-Object { $_.Current.Name -match '^(aes|zipcrypto|release)-(okiba|later|fresh)' } |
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

# マウスを直接動かす (#438)。運ぶ途中でウィンドウが出ても、運び終えるまで待たずに見張れるよう、別のスレッドで動かす
Initialize-Dropper
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ExpzipPasswordItems
{
    public static class Mouse
    {
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

        static void MoveTo(int x, int y)
        {
            SetCursorPos(x, y);
            mouse_event(0x0001 | 0x8000, x * 65536 / GetSystemMetrics(0), y * 65536 / GetSystemMetrics(1), 0, UIntPtr.Zero);
        }

        public static Thread DragAsync(int fromX, int fromY, int toX, int toY)
        {
            var thread = new Thread(() =>
            {
                SetThreadDpiAwarenessContext(new IntPtr(-4));
                MoveTo(fromX, fromY);
                Thread.Sleep(300);
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(300);
                for (var i = 1; i <= 60; i++)
                {
                    MoveTo(fromX + (toX - fromX) * i / 60, fromY + (toY - fromY) * i / 60);
                    Thread.Sleep(30);
                }
                Thread.Sleep(800);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            });
            thread.IsBackground = true;
            thread.Start();
            return thread;
        }

        // 押して、ドラッグが始まるだけ動かし、すぐ離す。取り出しの間にボタンを離す場面を作る (#438)
        public static void PressMoveRelease(int x, int y, int moveBy, int releaseAfterMs)
        {
            var thread = new Thread(() =>
            {
                SetThreadDpiAwarenessContext(new IntPtr(-4));
                MoveTo(x, y);
                Thread.Sleep(300);
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(200);
                for (var i = 1; i <= 10; i++)
                {
                    MoveTo(x + moveBy * i / 10, y);
                    Thread.Sleep(20);
                }
                Thread.Sleep(releaseAfterMs);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            });
            thread.IsBackground = true;
            thread.Start();
            thread.Join();
        }

        public static void ClickAt(int x, int y)
        {
            var thread = new Thread(() =>
            {
                SetThreadDpiAwarenessContext(new IntPtr(-4));
                MoveTo(x, y);
                Thread.Sleep(300);
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(150);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            });
            thread.Start();
            thread.Join();
        }

        // そのプロセスの見えているトップレベルのウィンドウのうち、題名が title のもの
        public static IntPtr FindWindow(int pid, string title)
        {
            var found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                uint p; GetWindowThreadProcessId(h, out p);
                var text = new StringBuilder(256); GetWindowText(h, text, 256);
                if (p == pid && IsWindowVisible(h) && text.ToString() == title) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr hwnd, int id);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

        // メッセージのウィンドウ (#32770) の本文。本文は ID 65535 の Static
        public static string DialogText(IntPtr hwnd)
        {
            var text = new StringBuilder(4096);
            GetWindowText(GetDlgItem(hwnd, 0xFFFF), text, 4096);
            return text.ToString().Replace("\r\n", "\n");
        }

        // 2 秒以内に答えるか
        public static bool Responds(IntPtr hwnd)
        {
            IntPtr r;
            return SendMessageTimeout(hwnd, 0, IntPtr.Zero, IntPtr.Zero, 0x0002, 2000, out r) != IntPtr.Zero;
        }
    }
}
'@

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
    # 見出しの名前は、作ろうとした新しい書庫 (#437)
    Check '見出しは新しい書庫の名前' ($box -and $box.Text.StartsWith("$Kind-all.zip を作成できませんでした。")) $(if ($box) { $box.Text })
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

        # 全部を選んでつかむ場面は、最後に別の写しで確かめる。ここでは b.txt と inner.zip を一時ファイルの置き場に
        # 取り出してあり、それを使い回して渡すので、知らせは出ない (#439)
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
        Check 'b.txt が読めなかった項目に検査用の理由で出る' (($rows -join ' / ') -match ('sub/b\.txt、中身を読み出せませんでした \(パスワードが違います\)')) ($rows -join ' / ')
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

    Section "$($Kind): つかんだあとにパスワードを尋ねても、勝手に落ちない"
    # パスワードのウィンドウが出ている間にボタンを離すと、前はドラッグの処理に入ったまま次のクリックを待ち、
    # クリックした所に落ちていた。マウスは別のスレッドで直接動かし、ウィンドウが出ても運び終える (UI Automation の Invoke-MouseDrag は待つ)
    $later = New-Folder "$Kind-later"
    $explorer = Open-Explorer $app $later
    Check 'エクスプローラーが開く' ($null -ne $explorer)
    if ($explorer) {
        $explorerHandle = [IntPtr]$explorer.Current.NativeWindowHandle
        Enter-Sub $app
        # one を覚えている。b.txt は two なので、つかんだ時点で尋ねる
        Focus-App $app
        $name = (ByName (Find-Row $app 'b.txt') 'b.txt').Current.BoundingRectangle
        $items = Find-One $explorer (Condition $script:Automation::ClassNameProperty 'UIItemsView')
        $target = if ($items) { $items.Current.BoundingRectangle } else { $explorer.Current.BoundingRectangle }
        $toX = [int]($target.X + $target.Width / 2)
        $toY = [int]($target.Y + $target.Height / 2)
        $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($name.X + $name.Width / 2), [int]($name.Y + $name.Height / 2), $toX, $toY)
        Check 'マウスの操作が終わる' ($thread.Join(15000))
        $dialog = [ExpzipPasswordItems.Mouse]::FindWindow($app.Process.Id, 'パスワード')
        Check 'つかんだ時点でパスワードを尋ねる' ($dialog -ne [IntPtr]::Zero)
        if ($dialog -ne [IntPtr]::Zero) {
            [ExpzipPasswordItems.Mouse]::SetForegroundWindow($dialog) | Out-Null
            Start-Sleep -Milliseconds 300
            [System.Windows.Forms.SendKeys]::SendWait('two{ENTER}')
        }
        Start-Sleep -Milliseconds 2500
        Check 'Expzip が応答する' ([ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app.Process.MainWindowHandle))
        # ドラッグの処理の中で待っていると、UI Automation に答えない。答えるまで少し待ち、答えなければ落とす
        $status = try { Get-Status $app } catch { "(UI Automation に答えない: $_)" }
        Check 'パスワードを確かめたのでドラッグを始めなかったと知らせる' ($status -eq 'パスワードを確認しました。もう一度ドラッグしてください') $status
        # 前は、ここでクリックした所に落ちた
        [ExpzipPasswordItems.Mouse]::ClickAt($toX, $toY)
        Start-Sleep -Milliseconds 2500
        Check 'クリックしても落ちない' (-not (Test-Path (Join-Path $later 'b.txt')))
        # two を覚えたので、もう一度つかめば渡る
        Invoke-DragOut $app $explorer 'b.txt'
        $arrived = Wait-Until -TimeoutMs 10000 { Test-Path (Join-Path $later 'b.txt') }
        Check 'もう一度つかむと渡る' ([bool]$arrived)
        [ExpzipUi.Native]::PostMessage($explorerHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    }

    Stop-Expzip $app -Force

    Section "$($Kind): 全部を選んでつかむと、始めずに知らせる"
    # 一時ファイルの置き場を使い回さないよう、別の名前の写しを開く
    $copy = Join-Path $script:Work "fresh-$Kind.zip"
    Copy-Item $archive $copy
    $app = Start-Expzip @($copy)
    # one を覚えさせる。つかんだあとに尋ねさせないため
    Select-Row $app 'a.txt' | Out-Null
    Push (ById $app.Window 'ExtractButton')
    Complete-FileDialog $app '選択した項目の展開先を選択' (New-Folder "$Kind-fresh-a") | Out-Null
    Enter-Password $app 'one' | Out-Null
    $box = Find-MessageBox $app 30000
    if ($box) { Close-MessageBox $box 'OK' }
    $fresh = New-Folder "$Kind-fresh"
    $explorer = Open-Explorer $app $fresh
    Check 'エクスプローラーが開く' ($null -ne $explorer)
    if ($explorer) {
        # 全部を選んでつかむと、b.txt と inner.zip は one に合わないので、始めずに知らせる。
        # つかんでいる途中で知らせのウィンドウが出るので、マウスは別のスレッドで直接動かす (Invoke-MouseDrag は運び終えるまで待つ)
        Select-Row $app 'a.txt' | Out-Null
        Send-Keys $app '^a'
        Focus-App $app
        $from = (ByName (Find-Row $app 'a.txt') 'a.txt').Current.BoundingRectangle
        $items = Find-One $explorer (Condition $script:Automation::ClassNameProperty 'UIItemsView')
        $to = if ($items) { $items.Current.BoundingRectangle } else { $explorer.Current.BoundingRectangle }
        $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
            [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
        Check 'マウスの操作が終わる' ($thread.Join(15000))
        Check 'one を覚えているのでパスワードのウィンドウが出ない' ([ExpzipPasswordItems.Mouse]::FindWindow($app.Process.Id, 'パスワード') -eq [IntPtr]::Zero)
        # 知らせが出ている間は、UI Automation で Expzip を探すと答えが返らない (#427 からの動き)。Win32 で探して閉じる
        $box = [IntPtr]::Zero
        for ($i = 0; $i -lt 30 -and $box -eq [IntPtr]::Zero; $i++) {
            Start-Sleep -Milliseconds 500
            $box = [ExpzipPasswordItems.Mouse]::FindWindow($app.Process.Id, 'Expzip')
        }
        $text = if ($box -ne [IntPtr]::Zero) { [ExpzipPasswordItems.Mouse]::DialogText($box) } else { '' }
        Check '始めずに知らせる' ($text -match 'ドラッグでは展開できません') $text
        Check '理由が出る' ($text -match [regex]::Escape('パスワードが違います。')) $text
        if ($box -ne [IntPtr]::Zero) {
            # OK (IDOK) を押す
            [ExpzipPasswordItems.Mouse]::PostMessage($box, 0x0111, [IntPtr]1, [IntPtr]::Zero) | Out-Null
            Start-Sleep -Milliseconds 1500
        }
        Check 'Expzip が応答する' ([ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app.Process.MainWindowHandle))
        $status = Get-Status $app
        Check 'ステータスバー' ($status -eq '展開できません') $status
        Check 'sub は渡らない' (-not (Test-Path (Join-Path $fresh 'sub')))
        [ExpzipUi.Native]::PostMessage([IntPtr]$explorer.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    }
    Stop-Expzip $app -Force
}

