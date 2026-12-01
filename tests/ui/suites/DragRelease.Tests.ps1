# ドラッグで、展開している間にマウスのボタンを離すと、ドラッグを始めずに知らせる (#438)
# 取り出しに数秒かかる書庫 (中身がゼロの 450 MB のファイル。大きさの確認が出る 512 MB より小さい) を作り、
# 押してドラッグが始まるだけ動かし、すぐ離す。取り出しは画面のスレッドで行うので、離した知らせは取り出しのあとで届く
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'DragRelease'
Set-Settings
. "$PSScriptRoot\PasswordItems.Shared.ps1"

$big = Join-Path $script:Work 'big.zip'
Add-Type -AssemblyName System.IO.Compression
$stream = [System.IO.File]::Create($big)
$zip = New-Object System.IO.Compression.ZipArchive($stream, [System.IO.Compression.ZipArchiveMode]::Create)
$entry = $zip.CreateEntry('big.bin', [System.IO.Compression.CompressionLevel]::Fastest)
$out = $entry.Open()
$zeros = New-Object byte[] (1024 * 1024)
for ($i = 0; $i -lt 450; $i++) { $out.Write($zeros, 0, $zeros.Length) }
$out.Dispose()
$zip.Dispose()
$stream.Dispose()

$app = Start-Expzip @($big)
$folder = New-Folder 'release-okiba'
$explorer = Open-Explorer $app $folder

Section '展開している間にボタンを離す'
Check 'エクスプローラーが開く' ($null -ne $explorer)
if ($explorer) {
    Focus-App $app
    $name = (ByName (Find-Row $app 'big.bin') 'big.bin').Current.BoundingRectangle
    [ExpzipPasswordItems.Mouse]::PressMoveRelease([int]($name.X + $name.Width / 2), [int]($name.Y + $name.Height / 2), 40, 100)
    $responds = $false
    for ($i = 0; $i -lt 30 -and -not $responds; $i++) {
        Start-Sleep -Milliseconds 1000
        $responds = [ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app.Process.MainWindowHandle)
    }
    Check 'Expzip が応答する' $responds
    $status = Wait-Until -TimeoutMs 30000 { $text = Get-Status $app; if ($text -notmatch '展開しています') { $text } }
    Check 'ドラッグを始めなかったと知らせる' ($status -eq '展開中にマウスのボタンが離されました。もう一度ドラッグしてください') $status

    # 前は、ここでクリックした所に落ちた
    $items = Find-One $explorer (Condition $script:Automation::ClassNameProperty 'UIItemsView')
    $to = if ($items) { $items.Current.BoundingRectangle } else { $explorer.Current.BoundingRectangle }
    [ExpzipPasswordItems.Mouse]::ClickAt([int]($to.X + $to.Width / 2), [int]($to.Y + $to.Height / 2))
    Start-Sleep -Milliseconds 3000
    Check 'クリックしても落ちない' (-not (Test-Path (Join-Path $folder 'big.bin')))
    [ExpzipUi.Native]::PostMessage([IntPtr]$explorer.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
}
Stop-Expzip $app -Force
Remove-Item $big -Force -ErrorAction SilentlyContinue

Complete-Suite
