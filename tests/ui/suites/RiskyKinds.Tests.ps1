# 開く前の確認と書庫の検査の文を、開くと何が起きるかで分ける (#533)。
# プログラム / ディスクイメージ (.iso .vhd .vhdx) / ヘルプ (.chm) の 3 つ。.reg .lnk などはプログラムの文のまま。
# 一時フォルダーに MotW を保存できなかったときの確認も、同じ 3 つで分ける (#534)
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

Section '一時フォルダーに MotW を保存できなかったときの確認 (#534)'
# 一時フォルダーの下のファイルの代替データストリームだけを書けなくする。exFAT などと同じく、MotW だけが付かない。
# この確認でもいつもキャンセルを押すので、開かれることはない
$me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$markZip = New-TestZip (Join-Path $script:Work 'nomark.zip') ([ordered]@{
    'run.bat' = 'exit'; 'disk.iso' = 'not a disk'; 'disk.vhdx' = 'not a disk'; 'help.chm' = 'not a help'; 'settings.reg' = 'not a setting' })
Set-Content -LiteralPath $markZip -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3"
$lost = '一時フォルダーのドライブに、インターネットから入手したことを示す情報 (Mark of the Web) を保存できませんでした。'
$noMark = [ordered]@{
    'run.bat'      = '開くと、Windows の警告が出ないままプログラムとして実行されることがあります。'
    'disk.iso'     = '開くとドライブとしてつながり、中のファイルを開くときに Windows の警告が出ないことがあります。'
    'disk.vhdx'    = '開くとドライブとしてつながり、中のファイルを開くときに Windows の警告が出ないことがあります。'
    'help.chm'     = '開くと、Windows の警告が出ないまま中のスクリプトが実行されることがあります。'
    'settings.reg' = '開くと、Windows の警告が出ないままプログラムとして実行されることがあります。'
}
$temp = Join-Path $script:Work 'nomark_temp'
New-Item -ItemType Directory -Force $temp | Out-Null
icacls $temp /deny "*${me}:(OI)(IO)(WD)" | Out-Null
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$env:TEMP = $temp
$env:TMP = $temp
try {
    $app = Start-Expzip @($markZip)
    foreach ($name in $noMark.Keys) {
        Select-Row $app $name | Out-Null
        Send-Keys $app '{ENTER}'
        # 1 つ目はふだんの開く前の確認 (上の節で確かめた)
        $box = Find-MessageBox $app 10000
        if ($box) { Close-MessageBox $box 'OK' }
        $box = Find-MessageBox $app 15000
        $want = "$name`n`n$lost$($noMark[$name])`n`n続行しますか?"
        Check "$name の MotW が無いときの確認の文" ($box -and $box.Text -eq $want) $(if ($box) { $box.Text })
        Check "$name の MotW が無いときの確認はキャンセルで閉じられる" ($box -and $box.Buttons -contains 'キャンセル') $(if ($box) { $box.Buttons -join ', ' })
        if ($box) { Close-MessageBox $box 'キャンセル' }
        Wait-Idle $app
        Check "$name はキャンセルしたら取り出したファイルを残さない" (@(Get-ChildItem $temp -Recurse -File -Filter $name).Count -eq 0)
    }
    Stop-Expzip $app
}
finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    icacls $temp /remove:d "*$me" | Out-Null
}

Complete-Suite
