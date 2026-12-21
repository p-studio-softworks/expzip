# 非同期ドラッグ展開 (#494)、大文字小文字違い (#435)、書き換え後再ドラッグ (#439)、UIA 応答 (#446) の実機検証
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'AsyncDrag'
Set-Settings
. "$PSScriptRoot\PasswordItems.Shared.ps1"

Add-Type -AssemblyName System.IO.Compression

function Read-Text([string]$Path) {
    return [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
}

function New-ZipFromMap([string]$Path, [System.Collections.ArrayList]$Entries) {
    if (Test-Path $Path) { Remove-Item $Path -Force }
    $fs = [System.IO.File]::Create($Path)
    $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
    foreach ($item in $Entries) {
        $entry = $zip.CreateEntry($item.Name, [System.IO.Compression.CompressionLevel]::Fastest)
        $out = $entry.Open()
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($item.Text)
        $out.Write($bytes, 0, $bytes.Length)
        $out.Dispose()
    }
    $zip.Dispose()
    $fs.Dispose()
}

function Close-ExplorerWindow($Explorer) {
    if ($null -ne $Explorer) {
        [ExpzipUi.Native]::PostMessage([IntPtr]$Explorer.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        Start-Sleep -Milliseconds 400
    }
}

function Invoke-DragOutExact($App, $Explorer, [string]$RowName) {
    Focus-App $App
    $row = Get-Rows $App | Where-Object { (Get-RowName $_) -ceq $RowName } | Select-Object -First 1
    if ($null -eq $row) { throw "行が見つかりません: $RowName" }
    $name = (ByName $row $RowName).Current.BoundingRectangle
    $items = Find-One $Explorer (Condition $script:Automation::ClassNameProperty 'UIItemsView')
    $target = if ($items) { $items.Current.BoundingRectangle } else { $Explorer.Current.BoundingRectangle }
    Invoke-MouseDrag ([int]($name.X + $name.Width / 2)) ([int]($name.Y + $name.Height / 2)) `
        ([int]($target.X + $target.Width / 2)) ([int]($target.Y + $target.Height / 2))
}

# 前回残った async-* のエクスプローラーを閉じる
$script:Automation::RootElement.FindAll($script:Scope::Children,
    (Condition $script:Automation::ClassNameProperty 'CabinetWClass')) |
    Where-Object { $_.Current.Name -match '^async-' } |
    ForEach-Object { [ExpzipUi.Native]::PostMessage([IntPtr]$_.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null }
Start-Sleep -Milliseconds 400

function Start-SyncDropTarget([string]$LogPath, [int]$Left, [int]$Top, [int]$Width, [int]$Height) {
    $scriptPath = Join-Path $script:Work 'sync-drop-target.ps1'
    $code = @'
param([string]$LogPath, [int]$Left, [int]$Top, [int]$Width, [int]$Height)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.Text = 'ExpzipSyncDropTarget'
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point($Left, $Top)
$form.Size = New-Object System.Drawing.Size($Width, $Height)
$form.AllowDrop = $true
$form.TopMost = $true
$label = New-Object System.Windows.Forms.Label
$label.Dock = 'Fill'
$label.Text = 'Drop Here'
$label.TextAlign = 'MiddleCenter'
$form.Controls.Add($label)
$form.Add_DragEnter({
    param($s, $e)
    if ($e.Data.GetDataPresent([System.Windows.Forms.DataFormats]::FileDrop)) {
        $e.Effect = [System.Windows.Forms.DragDropEffects]::Copy
    }
})
$form.Add_DragDrop({
    param($s, $e)
    try {
        $files = $e.Data.GetData([System.Windows.Forms.DataFormats]::FileDrop)
        if ($files -and $files.Length -gt 0) {
            Add-Content -Path $LogPath -Value ("OK:" + ($files -join '|')) -Encoding UTF8
        } else {
            Add-Content -Path $LogPath -Value 'EMPTY' -Encoding UTF8
        }
    } catch {
        Add-Content -Path $LogPath -Value ("ERR:" + $_.Exception.GetType().Name) -Encoding UTF8
    }
})
[void]$form.ShowDialog()
'@
    Set-Content -Path $scriptPath -Value $code -Encoding UTF8
    $proc = Start-Process powershell.exe -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-STA',
        '-File', $scriptPath,
        '-LogPath', $LogPath,
        '-Left', $Left, '-Top', $Top, '-Width', $Width, '-Height', $Height
    ) -PassThru
    $win = Wait-Until -TimeoutMs 10000 {
        Find-One $script:Automation::RootElement (Condition $script:Automation::NameProperty 'ExpzipSyncDropTarget')
    }
    return @{ Process = $proc; Window = $win }
}

# 1. MotW 引き継ぎ + 日本語ファイル + IDragSourceHelper 有効時の非同期コピー + 一時フォルダー即回収
Section 'MotW 引き継ぎとコピー後の一時フォルダー即回収 (#494)'
$motwZip = Join-Path $script:Work 'motw-drag.zip'
$list1 = New-Object System.Collections.ArrayList
[void]$list1.Add(@{ Name = '日本語メモ.txt'; Text = 'motw-body' })
New-ZipFromMap $motwZip $list1
Set-Content -Path ($motwZip + ':Zone.Identifier') -Value "[ZoneTransfer]`r`nZoneId=3`r`n" -Encoding ASCII

$app = Start-Expzip @($motwZip)
$dest1 = New-Folder 'async-motw'
$explorer = Open-Explorer $app $dest1
Check 'エクスプローラーが開く' ($null -ne $explorer)
if ($explorer) {
    Invoke-DragOut $app $explorer '日本語メモ.txt'
    $dropped = Join-Path $dest1 '日本語メモ.txt'
    $arrived = Wait-Until -TimeoutMs 15000 { Test-Path $dropped }
    Check '日本語ファイルが届く' ([bool]$arrived)
    if ($arrived) {
        Check '中身が一致する' ((Read-Text $dropped) -eq 'motw-body')
        $zone = Get-Content -Path ($dropped + ':Zone.Identifier') -Raw -ErrorAction SilentlyContinue
        Check 'MotW (ZoneId=3) が引き継がれる' ($zone -match 'ZoneId=3') $zone
        $box = Find-MessageBox $app 3000
        Check 'MotW を保存できたときは警告を出さない (#523)' ($null -eq $box) $(if ($box) { $box.Text })
        if ($box) { Close-MessageBox $box 'OK' }
    }
    $cleaned = Wait-Until -TimeoutMs 10000 {
        $dirs = @(Get-ChildItem (Join-Path $env:TEMP 'Expzip') -Directory -ErrorAction SilentlyContinue |
            ForEach-Object { Get-ChildItem $_.FullName -Directory -Filter '*-motw-drag*' -ErrorAction SilentlyContinue })
        $dirs.Count -eq 0
    }
    Check 'コピー完了後に一時サブフォルダーが即回収される' ([bool]$cleaned)
    Close-ExplorerWindow $explorer
}
Stop-Expzip $app -Force

Section '一時フォルダーに MotW を保存できないときは落としたあとで知らせる (#523)'
# 下のファイルの代替データストリームだけを書けなくした一時フォルダー。exFAT などと同じく、MotW だけが付かない
$me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$noMarkTemp = New-Folder 'nomark-temp'
icacls $noMarkTemp /deny "*${me}:(OI)(IO)(WD)" | Out-Null
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$env:TEMP = $noMarkTemp
$env:TMP = $noMarkTemp
try {
    $app = Start-Expzip @($motwZip)
}
finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}
$destNoMark = New-Folder 'async-nomark'
$explorer = Open-Explorer $app $destNoMark
Check 'エクスプローラーが開く' ($null -ne $explorer)
if ($explorer) {
    Invoke-DragOut $app $explorer '日本語メモ.txt'
    $dropped = Join-Path $destNoMark '日本語メモ.txt'
    Check 'ファイルは届く' ([bool](Wait-Until -TimeoutMs 15000 { Test-Path $dropped }))
    $box = Find-MessageBox $app 15000
    $dragWarning = '一時フォルダーのドライブに、インターネットから入手したことを示す情報 \(Mark of the Web\) を保存できませんでした。ドラッグで取り出したファイルを開くときに'
    Check '落としたあとで警告を出す' ($box -and $box.Text -match $dragWarning) $(if ($box) { $box.Text })
    if ($box) { Close-MessageBox $box 'OK' }
    Close-ExplorerWindow $explorer
}
Stop-Expzip $app -Force
icacls $noMarkTemp /remove:d "*$me" | Out-Null

# 2. #435 大文字と小文字だけ違うファイルの順ドラッグと同時ドラッグ衝突
Section '大文字小文字違いの順ドラッグと同時ドラッグ衝突 (#435)'
$caseZip = Join-Path $script:Work 'case-drag.zip'
$list2 = New-Object System.Collections.ArrayList
[void]$list2.Add(@{ Name = 'A.txt'; Text = 'UPPER-VALUE' })
[void]$list2.Add(@{ Name = 'a.txt'; Text = 'lower-value' })
New-ZipFromMap $caseZip $list2

$app = Start-Expzip @($caseZip)
$destA = New-Folder 'async-case-upper'
$explorerA = Open-Explorer $app $destA
if ($explorerA) {
    Invoke-DragOutExact $app $explorerA 'A.txt'
    $arrivedA = Wait-Until -TimeoutMs 15000 { Test-Path (Join-Path $destA 'A.txt') }
    Check '先に A.txt が届く' ([bool]$arrivedA)
    if ($arrivedA) { Check 'A.txt の中身が正しい' ((Read-Text (Join-Path $destA 'A.txt')) -eq 'UPPER-VALUE') }
    Close-ExplorerWindow $explorerA
}

$destLower = New-Folder 'async-case-lower'
$explorerLower = Open-Explorer $app $destLower
if ($explorerLower) {
    Invoke-DragOutExact $app $explorerLower 'a.txt'
    $arrivedLower = Wait-Until -TimeoutMs 15000 { Test-Path (Join-Path $destLower 'a.txt') }
    Check '続けて a.txt が届く' ([bool]$arrivedLower)
    if ($arrivedLower) { Check 'a.txt の中身が混ざらない' ((Read-Text (Join-Path $destLower 'a.txt')) -eq 'lower-value') }
    Close-ExplorerWindow $explorerLower
}

$destBoth = New-Folder 'async-case-both'
$explorerBoth = Open-Explorer $app $destBoth
if ($explorerBoth) {
    Select-Row $app 'A.txt' | Out-Null
    Send-Keys $app '^a'
    Focus-App $app
    $from = (ByName (Find-Row $app 'A.txt') 'A.txt').Current.BoundingRectangle
    $items = Find-One $explorerBoth (Condition $script:Automation::ClassNameProperty 'UIItemsView')
    $to = if ($items) { $items.Current.BoundingRectangle } else { $explorerBoth.Current.BoundingRectangle }
    $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
        [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    Check '同時ドラッグのマウス操作が終わる' ($thread.Join(15000))
    $box = Find-MessageBox $app 15000
    $text = if ($box) { $box.Text } else { '' }
    Check '同時ドラッグは同名衝突の警告が出る' ($text -match 'ほかの項目と同じ名前になる項目があるため') $text
    if ($box) { Close-MessageBox $box 'OK' }
    Check '同時ドラッグでは受け側に何も落ちない' (@(Get-ChildItem $destBoth).Count -eq 0)
    Close-ExplorerWindow $explorerBoth
}
Stop-Expzip $app -Force

# 3. #439 書庫書き換え後の再ドラッグ
Section '書庫書き換え後の再ドラッグ (#439)'
$rwZip = Join-Path $script:Work 'rewrite-drag.zip'
$list3a = New-Object System.Collections.ArrayList
[void]$list3a.Add(@{ Name = 'doc.txt'; Text = 'VERSION-1' })
New-ZipFromMap $rwZip $list3a

$app = Start-Expzip @($rwZip)
$destV1 = New-Folder 'async-v1'
$explorer1 = Open-Explorer $app $destV1
if ($explorer1) {
    Invoke-DragOut $app $explorer1 'doc.txt'
    $ok1 = Wait-Until -TimeoutMs 15000 { Test-Path (Join-Path $destV1 'doc.txt') }
    Check '1 回目のドラッグで v1 が届く' ($ok1 -and (Read-Text (Join-Path $destV1 'doc.txt')) -eq 'VERSION-1')
    Close-ExplorerWindow $explorer1
}

$list3b = New-Object System.Collections.ArrayList
[void]$list3b.Add(@{ Name = 'doc.txt'; Text = 'VERSION-2-UPDATED' })
New-ZipFromMap $rwZip $list3b
Send-Keys $app '{F5}'
Wait-Idle $app
Start-Sleep -Milliseconds 600

$destV2 = New-Folder 'async-v2'
$explorer2 = Open-Explorer $app $destV2
if ($explorer2) {
    Invoke-DragOut $app $explorer2 'doc.txt'
    $ok2 = Wait-Until -TimeoutMs 15000 { Test-Path (Join-Path $destV2 'doc.txt') }
    Check '書き換え後の再ドラッグで新しい v2 が届く' ($ok2 -and (Read-Text (Join-Path $destV2 'doc.txt')) -eq 'VERSION-2-UPDATED')
    Close-ExplorerWindow $explorer2
}
Stop-Expzip $app -Force

# 4. 3,500 個超の書庫: エクスプローラーでは上限なし、非対応受け側では上限で安全停止
Section '3,500 個超の書庫: エクスプローラーでは通過し、非対応受け側では安全停止 (#494)'
$manyZip = Join-Path $script:Work 'many-3500.zip'
$fsMany = [System.IO.File]::Create($manyZip)
$zipMany = New-Object System.IO.Compression.ZipArchive($fsMany, [System.IO.Compression.ZipArchiveMode]::Create)
$tiny = [System.Text.Encoding]::ASCII.GetBytes('x')
for ($i = 1; $i -le 3500; $i++) {
    $e = $zipMany.CreateEntry(('many/f{0:D4}.txt' -f $i), [System.IO.Compression.CompressionLevel]::NoCompression)
    $s = $e.Open()
    $s.Write($tiny, 0, $tiny.Length)
    $s.Dispose()
}
$zipMany.Dispose()
$fsMany.Dispose()

$app = Start-Expzip @($manyZip)
$destMany = New-Folder 'async-many'
$explorerMany = Open-Explorer $app $destMany
if ($explorerMany) {
    Invoke-DragOut $app $explorerMany 'many'
    $doneMany = Wait-Until -TimeoutMs 60000 {
        $dir = Join-Path $destMany 'many'
        (Test-Path $dir) -and (@(Get-ChildItem $dir -File -ErrorAction SilentlyContinue).Count -eq 3500)
    }
    Check '3,500 個のフォルダーがエクスプローラーへ展開されて届く' ([bool]$doneMany)
    Close-ExplorerWindow $explorerMany
}

# 非対応受け側（WinForms 同期ドロップ）へ 3,500 個を落とす → 上限で安全停止
$appRect = $app.Window.Current.BoundingRectangle
$syncLog = Join-Path $script:Work 'sync-many.log'
$syncTarget = Start-SyncDropTarget $syncLog ([int]($appRect.Right + 20)) ([int]$appRect.Top) 320 260
Check '同期受け側ウィンドウが開く' ($null -ne $syncTarget.Window)
if ($syncTarget.Window) {
    Focus-App $app
    $from = (ByName (Find-Row $app 'many') 'many').Current.BoundingRectangle
    $to = $syncTarget.Window.Current.BoundingRectangle
    $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
        [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    Check '非対応受け側への 3,500 個ドラッグが終わる' ($thread.Join(15000))
    $box = Find-MessageBox $app 10000
    $text = if ($box) { $box.Text } else { '' }
    Check '非対応受け側では上限の案内が出る' ($text -match 'このドロップ先へドラッグで展開できるのは') $text
    if ($box) { Close-MessageBox $box 'OK' }
    $logContent = if (Test-Path $syncLog) { Get-Content $syncLog -Raw } else { '' }
    Check '非対応受け側へファイルは渡らない' ($logContent -notmatch '^OK:') $logContent
    try { $syncTarget.Process.Kill() } catch {}
}
Stop-Expzip $app -Force

# 5. 非対応受け側（WinForms 同期ドロップ）での未記憶パスワード安全停止と再ドラッグ
Section '非対応受け側での未記憶パスワード安全停止と再ドラッグ (#494)'
$pwZip = Join-Path $script:Work 'sync-pw.zip'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\password_items_aes.zip') $pwZip
$app = Start-Expzip @($pwZip)
$appRect = $app.Window.Current.BoundingRectangle
$syncPwLog = Join-Path $script:Work 'sync-pw.log'
$syncPw = Start-SyncDropTarget $syncPwLog ([int]($appRect.Right + 20)) ([int]$appRect.Top) 320 260
if ($syncPw.Window) {
    Focus-App $app
    $from = (ByName (Find-Row $app 'a.txt') 'a.txt').Current.BoundingRectangle
    $to = $syncPw.Window.Current.BoundingRectangle
    $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
        [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    Check '1 回目のドラッグが終わる' ($thread.Join(15000))
    $prompt = Enter-Password $app 'one'
    Check 'ドロップ後にパスワードを尋ねる' ($prompt -match 'はパスワードで保護されています。') $prompt
    $status = Wait-Until -TimeoutMs 10000 { $s = Get-Status $app; if ($s -eq 'パスワードを確認しました。もう一度ドラッグしてください') { $s } }
    Check '再ドラッグの案内が出る' ($status -eq 'パスワードを確認しました。もう一度ドラッグしてください') (Get-Status $app)

    # 2 回目はパスワード記憶済みなので同期受け側へそのまま届く
    Focus-App $app
    $from = (ByName (Find-Row $app 'a.txt') 'a.txt').Current.BoundingRectangle
    Invoke-MouseDrag ([int]($from.X + $from.Width / 2)) ([int]($from.Y + $from.Height / 2)) `
        ([int]($to.X + $to.Width / 2)) ([int]($to.Y + $to.Height / 2))
    $received = Wait-Until -TimeoutMs 10000 {
        (Test-Path $syncPwLog) -and ((Get-Content $syncPwLog -Raw) -match 'OK:.*a\.txt')
    }
    Check '2 回目のドラッグで非対応受け側へ届く' ([bool]$received)
    try { $syncPw.Process.Kill() } catch {}
}
Stop-Expzip $app -Force

# 6. 破損書庫（CRC 破損）のエラー処理 + 別プロセス Expzip への失敗ドロップ耐性
Section '破損書庫のエラー処理と別プロセス Expzip への失敗ドロップ耐性 (#494)'
$badZip = Join-Path $script:Work 'bad-crc.zip'
Copy-Item (Join-Path $PSScriptRoot '..\fixtures\aes_tampered_4096.zip') $badZip
$app1 = Start-Expzip @($badZip)
$destBad = New-Folder 'async-bad'
$explorerBad = Open-Explorer $app1 $destBad
if ($explorerBad) {
    Focus-App $app1
    $from = (ByName (Find-Row $app1 'big.bin') 'big.bin').Current.BoundingRectangle
    $items = Find-One $explorerBad (Condition $script:Automation::ClassNameProperty 'UIItemsView')
    $to = if ($items) { $items.Current.BoundingRectangle } else { $explorerBad.Current.BoundingRectangle }
    $thread = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2),
        [int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    Check '破損書庫のドラッグが終わる' ($thread.Join(15000))
    $prompt = Enter-Password $app1 'one'
    Check 'パスワード入力が出る' ($prompt -match 'はパスワードで保護されています。') $prompt
    $box = Find-MessageBox $app1 15000
    $text = if ($box) { $box.Text } else { '' }
    Check '展開できない警告が出る' ($text -match 'ドラッグでは展開できません') $text
    if ($box) { Close-MessageBox $box 'OK' }
    Check '破損ファイルはエクスプローラーへ渡らない' (@(Get-ChildItem $destBad).Count -eq 0)
    Close-ExplorerWindow $explorerBad
}

# 別プロセス Expzip を隣に開いて、同じ破損項目（パスワード記憶済み）を落としてもクラッシュしない
$app2 = Start-Expzip
$r1 = $app1.Window.Current.BoundingRectangle
[ExpzipUi.Native]::MoveWindow([IntPtr]$app2.Window.Current.NativeWindowHandle, [int]($r1.Right + 20), [int]$r1.Top, 500, 420, $true) | Out-Null
Start-Sleep -Milliseconds 500
Focus-App $app1
$from = (ByName (Find-Row $app1 'big.bin') 'big.bin').Current.BoundingRectangle
$c2 = Get-WindowCenter $app2
$thread2 = [ExpzipPasswordItems.Mouse]::DragAsync([int]($from.X + $from.Width / 2), [int]($from.Y + $from.Height / 2), $c2.X, $c2.Y)
Check '別プロセス Expzip への失敗ドロップ操作が終わる' ($thread2.Join(15000))
$box2 = Find-MessageBox $app1 10000
if ($box2) { Close-MessageBox $box2 'OK' }
Check '送り側 Expzip が生きている' (-not $app1.Process.HasExited -and [ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app1.Process.MainWindowHandle))
Check '受け側 Expzip がクラッシュせず応答する' (-not $app2.Process.HasExited -and [ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app2.Process.MainWindowHandle))
Stop-Expzip $app2 -Force
Stop-Expzip $app1 -Force

Complete-Suite
