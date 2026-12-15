# ドラッグで、大きな書庫をつかんで動かしてすぐ離しても画面が固まらず中止され、あとでクリックしても落ちない (#438、#494)
# 非同期ドラッグ方式ではドラッグ開始時に事前展開しないため、450 MB の書庫でも即座に始まり、
# どこにも落とさず離せばそのまま「展開を中止しました」になる。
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

Section '大きな書庫をドラッグしてすぐ離す'
Check 'エクスプローラーが開く' ($null -ne $explorer)
if ($explorer) {
    Focus-App $app
    $name = (ByName (Find-Row $app 'big.bin') 'big.bin').Current.BoundingRectangle
    [ExpzipPasswordItems.Mouse]::PressMoveRelease([int]($name.X + $name.Width / 2), [int]($name.Y + $name.Height / 2), 40, 100)
    $responds = $false
    for ($i = 0; $i -lt 30 -and -not $responds; $i++) {
        Start-Sleep -Milliseconds 500
        $responds = [ExpzipPasswordItems.Mouse]::Responds([IntPtr]$app.Process.MainWindowHandle)
    }
    Check 'Expzip が応答する' $responds
    $status = Wait-Until -TimeoutMs 15000 { $text = Get-Status $app; if ($text -eq '展開を中止しました') { $text } }
    Check 'ドロップせずに離すと中止と知らせる' ($status -eq '展開を中止しました') (Get-Status $app)

    # クリックしても勝手に落ちない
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
