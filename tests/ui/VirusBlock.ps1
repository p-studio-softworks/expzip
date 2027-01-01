# テストがウイルス対策ソフトに止められて落ちたかを見分けて、記録に残す (#571)。
# Common.ps1 と Run-UiTests.ps1 の両方から読み込む。
# 見分けても扱いは失敗のまま。ここでは「  !!   」で始まる行を作るだけで、OK と NG の数には触らない

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

# Windows のエラー 225 (ERROR_VIRUS_INFECTED) の文と、Expzip が書き換えを止められたときに出す文。
# 標準エラーに出た文は途中で折り返されるので、空白と改行を除いて比べる
$script:VirusTexts = @(
    (New-Object System.ComponentModel.Win32Exception 225).Message
    'Operation did not complete successfully because the file contains a virus or potentially unwanted software'
    'ウイルス対策ソフトに止められた'
    'antivirus software blocked it'
) | ForEach-Object { $_ -replace '\s', '' }

function Test-VirusText([string]$Text) {
    $packed = $Text -replace '\s', ''
    foreach ($known in $script:VirusTexts) {
        if ($packed.IndexOf($known, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

# エラーの原因がウイルス対策か。Windows のエラーの番号で見て、番号が残っていなければ文で見る
function Test-VirusBlock($ErrorRecord) {
    $ex = if ($ErrorRecord -is [System.Exception]) { $ErrorRecord } else { $ErrorRecord.Exception }
    while ($null -ne $ex) {
        if ($ex -is [System.ComponentModel.Win32Exception] -and $ex.NativeErrorCode -eq 225) { return $true }
        if ($ex.HResult -eq 0x800700E1) { return $true }
        $ex = $ex.InnerException
    }
    return (Test-VirusText "$ErrorRecord")
}

function Format-VirusBlock([string]$What, [string]$Text) {
    return '  !!   ウイルス対策ソフトに止められました: ' + $What + ' ... ' + ($Text -replace '\s+', ' ').Trim()
}

# その場所の Expzip が出しているメッセージボックスのうち、ウイルス対策に止められたと言っているものの文。無ければ $null
function Find-VirusMessage([string]$AppDir) {
    $automation = [System.Windows.Automation.AutomationElement]
    $scope = [System.Windows.Automation.TreeScope]
    $running = @(Get-Process Expzip -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($AppDir, [StringComparison]::OrdinalIgnoreCase) })
    foreach ($process in $running) {
        try {
            $condition = New-Object System.Windows.Automation.AndCondition(
                (New-Object System.Windows.Automation.PropertyCondition($automation::ProcessIdProperty, $process.Id)),
                (New-Object System.Windows.Automation.PropertyCondition($automation::ClassNameProperty, '#32770')))
            foreach ($box in $automation::RootElement.FindAll($scope::Descendants, $condition)) {
                $text = @($box.FindAll($scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
                    ForEach-Object { $_.Current.Name }) -join ' '
                if (Test-VirusText $text) { return $text }
            }
        }
        catch { }   # 調べている間に閉じた。記録を足せないだけで、テストの結果は変えない
    }
    return $null
}
