# 開く前の確認と書庫の検査の文を、開くと何が起きるかで分ける (#533)。
# プログラム / ディスクイメージ (.iso .vhd .vhdx) / ヘルプ (.chm) の 3 つ。.reg .lnk などはプログラムの文のまま
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'RiskyKinds'
Set-Settings

# 中身は動かない文字だけ。確認ではいつもキャンセルを押すので、開かれることはない
$entries = [ordered]@{
    'tool.exe'     = 'not a program'
    'disk.iso'     = 'not a disk'
    'disk.vhd'     = 'not a disk'
    'disk.vhdx'    = 'not a disk'
    'help.chm'     = 'not a help'
    'settings.reg' = 'not a setting'
    'link.lnk'     = 'not a link'
}
$zip = New-TestZip (Join-Path $script:Work 'shurui.zip') $entries

$program = 'このファイルを開くとプログラムとして実行されます。入手元が不明な書庫の場合は、開かないでください。'
$disk = 'このファイルを開くとドライブとしてつながり、中のファイルを開くときに Windows の警告が出ないことがあります。入手元が不明な書庫の場合は、開かないでください。'
$help = 'このファイルを開くと、中のスクリプトが実行されることがあります。入手元が不明な書庫の場合は、開かないでください。'
$expected = [ordered]@{
    'tool.exe'     = $program
    'disk.iso'     = $disk
    'disk.vhd'     = $disk
    'disk.vhdx'    = $disk
    'help.chm'     = $help
    'settings.reg' = $program
    'link.lnk'     = $program
}

$app = Start-Expzip @($zip)

Section '開く前の確認'
foreach ($name in $expected.Keys) {
    Select-Row $app $name | Out-Null
    Send-Keys $app '{ENTER}'
    $box = Find-MessageBox $app 10000
    $want = "$name`n`n$($expected[$name])`n`n続行しますか?"
    Check "$name の確認の文" ($box -and $box.Text -eq $want) $(if ($box) { $box.Text })
    # 危ないほうをデフォルトにしない。キャンセルで閉じれば何も開かない
    Check "$name はキャンセルで閉じられる" ($box -and $box.Buttons -contains 'キャンセル') $(if ($box) { $box.Buttons -join ', ' })
    if ($box) { Close-MessageBox $box 'キャンセル' }
    Wait-Idle $app
}

Section '書庫の検査'
Push (ById $app.Window 'InspectButton')
Wait-Idle $app 60000
$window = Find-Window $app '検査結果 - shurui.zip' 30000
Check 'ウィンドウが開く' ($null -ne $window)
if ($window) {
    $findings = Texts (ById $window 'FindingList')
    Check 'exe はプログラムの文' ($findings -match 'tool\.exe \| 開くとプログラムとして実行される種類のファイルです \(\.exe\)') $findings
    foreach ($ext in 'iso', 'vhd', 'vhdx') {
        Check ".$ext はディスクイメージの文" (
            $findings -match "disk\.$ext \| 開くとドライブとしてつながる種類のファイルです \(\.$ext\)。中のファイルを開くときに Windows の警告が出ないことがあります") $findings
    }
    Check 'chm はヘルプの文' ($findings -match 'help\.chm \| 開くと中のスクリプトが実行されることがある種類のファイルです \(\.chm\)') $findings
    Check 'reg はプログラムの文のまま' ($findings -match 'settings\.reg \| 開くとプログラムとして実行される種類のファイルです \(\.reg\)') $findings
    Check 'lnk はプログラムの文のまま' ($findings -match 'link\.lnk \| 開くとプログラムとして実行される種類のファイルです \(\.lnk\)') $findings
    Check 'ディスクイメージとヘルプをプログラムと言わない' (
        -not ($findings -match '(disk\.(iso|vhdx?)|help\.chm) \| 開くとプログラムとして')) $findings
    Check '内部の名前が出ていない' ($findings -notmatch 'ExecutableExtension|DiskImageExtension|HelpExtension') $findings
    Push (ById $window 'CloseButton')
}
Stop-Expzip $app

Complete-Suite
