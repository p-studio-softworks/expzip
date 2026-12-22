# パスワードの設定・入力・削除 (#20, #63)
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'Password'
Set-Settings
$archive = New-TestZip (Join-Path $script:Work '資料.zip') ([ordered]@{
    'report.txt' = 'report'
    'notes.txt'  = 'notes'
    'extra.txt'  = 'extra'
})
$secret = 'Kagi-2026'

# 先頭のエントリの暗号化の印と圧縮方式 (AES なら 99) を読む
function Get-FirstEntryFlags([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    return [pscustomobject]@{
        Encrypted = ($bytes[6] -band 1) -eq 1
        Method    = [BitConverter]::ToUInt16($bytes, 8)
    }
}

# パスワードの窓に打ち込んで確定する。付けるパスワードを尋ねるときは、確認の欄にも打つ (#527)
function Enter-Password($App, [string]$Text) {
    $dialog = Find-Window $App 'パスワード'
    if ($null -eq $dialog) { return $null }
    $prompt = (ByType $dialog $script:ControlType::Text | ForEach-Object { $_.Current.Name }) -join "`n"
    $box = ByType $dialog $script:ControlType::Edit | Select-Object -First 1
    # ボタンの高さを決め打ちしていないか。26 に固定していて、字の下が切れていた。
    # Fluent のボタンと入力欄は、決め打ちしなければ同じ高さになる。画面の倍率によらず比べられる
    $script:ShortButtons = @(ByType $dialog $script:ControlType::Button |
        Where-Object { $_.Current.BoundingRectangle.Height -lt $box.Current.BoundingRectangle.Height - 2 } |
        ForEach-Object { '{0} {1:0} / 入力欄 {2:0}' -f $_.Current.Name, $_.Current.BoundingRectangle.Height, $box.Current.BoundingRectangle.Height })
    $script:PasswordBoxes = @(ByType $dialog $script:ControlType::Edit).Count
    Send-PasswordKeys $dialog $Text
    return $prompt.Replace("`r`n", "`n")
}

# 知らせの文字が見えているか (#527)。隠しているときは UI オートメーションに出ないか、画面の外になる
function Test-NoteShown($Dialog, [string]$Id) {
    $note = ById $Dialog $Id
    return ($null -ne $note -and -not $note.Current.IsOffscreen)
}

# 見えている錠前の印 (#128)
function Get-LockMarks($Scope) { return Get-Marks $Scope 'LockMark' }

Section 'パスワードを設定する'
$app = Start-Expzip @($archive)
Check '保護されていなければ錠前は無い' ((Get-LockMarks (Find-Row $app 'report.txt')).Count -eq 0)
$plainLeft = Get-NameLeft $app 'report.txt'
# 平文のうちに書き換えておく。パスワードを設定したら、この書き換えも戻せない (#509)
Rename-Row $app 'extra.txt' 'extra2.txt' | Out-Null
Wait-Idle $app

# 打ち間違えたまま付けると展開できなくなる。確認の欄が一致するまで閉じない (#527)
Push (ById $app.Window 'PasswordButton')
$dialog = Find-Window $app 'パスワード'
$boxes = @(if ($dialog) { ByType $dialog $script:ControlType::Edit })
Check '確認の欄がある' ($boxes.Count -eq 2) $boxes.Count
Check '確認の欄の見出し' ($dialog -and ((Texts $dialog) -match '確認のため、もう一度入力してください。')) $(if ($dialog) { Texts $dialog })
Check '初めは短いと知らせない' ($dialog -and -not (Test-NoteShown $dialog 'PasswordShortNote'))
if ($boxes.Count -eq 2) {
    $boxes[0].SetFocus()
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('Kagi-20')
    Start-Sleep -Milliseconds 400
    Check '7 文字なら短いと知らせる' (Test-NoteShown $dialog 'PasswordShortNote')
    $note = ById $dialog 'PasswordShortNote'
    Check '短いときの知らせの文' ($note -and $note.Current.Name -eq '8 文字より短いパスワードは、推測されやすくなります。') $(if ($note) { $note.Current.Name })
    [System.Windows.Forms.SendKeys]::SendWait('2')
    Start-Sleep -Milliseconds 400
    Check '8 文字になると知らせが消える' (-not (Test-NoteShown $dialog 'PasswordShortNote'))
    # 1 つ目の欄の Enter では閉じずに、確認の欄へ移る
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    Start-Sleep -Milliseconds 400
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
    Check 'Enter で確認の欄へ移る' ($focused -eq 'PasswordConfirm') $focused
    [System.Windows.Forms.SendKeys]::SendWait('Kagi-203{ENTER}')
    Start-Sleep -Milliseconds 600
    Check '一致しなければ閉じない' ($null -ne (Find-Window $app 'パスワード' 1000))
    Check '一致しないと知らせる' (Test-NoteShown $dialog 'PasswordMismatchNote')
    $note = ById $dialog 'PasswordMismatchNote'
    Check '一致しないときの知らせの文' ($note -and $note.Current.Name -eq '2 つの欄のパスワードが一致しません。確認の欄にもう一度入力してください。') $(if ($note) { $note.Current.Name })
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
    Check '確認の欄から打ち直せる' ($focused -eq 'PasswordConfirm') $focused
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Check 'キャンセルで閉じる' (Test-WindowGone $app 'パスワード')
}
Wait-Idle $app
$flags = Get-FirstEntryFlags $archive
Check '一致しないままでは設定しない' (-not $flags.Encrypted) "印 $($flags.Encrypted) / 方式 $($flags.Method)"

Push (ById $app.Window 'PasswordButton')
$prompt = Enter-Password $app $secret
Check '設定するときは欄が 2 つ' ($script:PasswordBoxes -eq 2) $script:PasswordBoxes
Check '窓が開く' ($null -ne $prompt)
Check 'ボタンの字が切れない高さ' ($script:ShortButtons.Count -eq 0) ($script:ShortButtons -join ', ')
Check '尋ね方' ($prompt -match '^「資料\.zip」に設定するパスワードを入力してください。') $prompt
# 忘れたときに何が起きるかは、消さずに伝える
Check '忘れたときの注意' ($prompt -match 'パスワードを忘れると、中身を展開できなくなります。')
Check '元に戻せないと伝える' ($prompt -match 'パスワードの設定は、元に戻せません。') $prompt
Wait-Idle $app
Check 'ステータスバーに結果' ((Get-Status $app) -eq 'パスワードを設定しました (AES-256)') (Get-Status $app)
$flags = Get-FirstEntryFlags $archive
Check '中身が暗号化される' ($flags.Encrypted -and $flags.Method -eq 99) "印 $($flags.Encrypted) / 方式 $($flags.Method)"

# 戻すと、パスワードを設定する前の平文の書庫が残っていたことになる (#509)
Focus-App $app
(ById $app.Window 'EntryList').SetFocus()
Send-Keys $app '^z'
Wait-Idle $app
Check '設定のあとは戻せるものが無い' ((Get-Status $app) -eq '元に戻せる操作がありません') (Get-Status $app)
$names = Get-ZipNames $archive
Check '前の名前の変更も戻らない' ($names -contains 'extra2.txt') ($names -join ', ')
$flags = Get-FirstEntryFlags $archive
Check '暗号化されたまま' ($flags.Encrypted -and $flags.Method -eq 99) "印 $($flags.Encrypted) / 方式 $($flags.Method)"
Stop-Expzip $app

Section '開き直して書き換えるとき'
$app = Start-Expzip @($archive)
# 保護されていることは緑の文字と錠前の絵で出している。読み上げには
# どちらも届かないので、行の名前にも入れる (#119)
$rowNames = @(Get-Rows $app | ForEach-Object { $_.Current.Name })
Check '保護された項目は行の名前にも出る' (
    ($rowNames -match '^report\.txt、パスワードで保護されています$') -and
    ($rowNames -match '^notes\.txt、パスワードで保護されています$')) ($rowNames -join ' / ')
# 色だけでなく錠前の印でも示す (#128)
Check '保護された行に錠前が付く' (
    (Get-LockMarks (Find-Row $app 'report.txt')).Count -eq 1 -and
    (Get-LockMarks (Find-Row $app 'notes.txt')).Count -eq 1)
Check 'ツリーにも錠前が付く' ((Get-LockMarks (ById $app.Window 'FolderTree')).Count -ge 1)
# 印を名前の前に並べると、名前が右へずれる (#88)。絵に重ねるので、ずれない
$lockedLeft = Get-NameLeft $app 'report.txt'
Check '錠前が付いても名前の位置は変わらない' ([Math]::Abs($lockedLeft - $plainLeft) -lt 1) "$plainLeft → $lockedLeft"
Rename-Row $app 'notes.txt' 'memo.txt' | Out-Null
$prompt = Enter-Password $app 'machigai'
Check '尋ねる' ($prompt -match '^「資料\.zip」はパスワードで保護されています。') $prompt
Check '尋ねるだけのときは確認の欄が無い' ($script:PasswordBoxes -eq 1) $script:PasswordBoxes
$prompt = Enter-Password $app $secret
Check '違えば尋ね直す' ($prompt -match '^パスワードが違います。') $prompt
Wait-Idle $app
$names = Get-ZipNames $archive
Check '合えば書き換わる' ($names -contains 'memo.txt') ($names -join ', ')
$flags = Get-FirstEntryFlags $archive
Check '書き換えた後も暗号化されている' ($flags.Encrypted)

Section 'パスワードを削除する'
Push (ById $app.Window 'PasswordButton')
$prompt = Enter-Password $app ''
Check '尋ね方' ($prompt -match '^「資料\.zip」の新しいパスワードを入力してください。') $prompt
Check '空欄の意味を伝える' ($prompt -match '空欄のままにすると、パスワードを削除します。')
Check '変更も元に戻せないと伝える' ($prompt -match 'パスワードの変更は、元に戻せません。') $prompt
Wait-Idle $app
Check 'ステータスバーに結果' ((Get-Status $app) -eq 'パスワードを削除しました') (Get-Status $app)
$flags = Get-FirstEntryFlags $archive
Check '暗号化が外れる' (-not $flags.Encrypted) "印 $($flags.Encrypted) / 方式 $($flags.Method)"

# 127 文字の上限は 7z だけのもの。ZIP は付けるときも尋ねるときも長さを限らない (#365)
Section '長いパスワードを付けて使う'
$long = 'Long-' + ('x' * 145)
Push (ById $app.Window 'PasswordButton')
$prompt = Enter-Password $app $long
Check '付けるパスワードを尋ねる' ($prompt -match '^「資料\.zip」に設定するパスワードを入力してください。') $prompt
Check '確認の欄が一致して閉じる' (Test-WindowGone $app 'パスワード')
Wait-Idle $app
Check '150 文字のパスワードを設定できる' ((Get-Status $app) -eq 'パスワードを設定しました (AES-256)') (Get-Status $app)
Stop-Expzip $app

$app = Start-Expzip @($archive)
Rename-Row $app 'report.txt' 'report2.txt' | Out-Null
# 頭の 127 文字では合わない。欄が 127 文字で切っていたら、付けたものも尋ねたものも切られて合ってしまう
$prompt = Enter-Password $app $long.Substring(0, 127)
Check '尋ねる' ($prompt -match '^「資料\.zip」はパスワードで保護されています。') $prompt
$prompt = Enter-Password $app $long
Check '頭の 127 文字では違うと言う' ($prompt -match '^パスワードが違います。') $prompt
Check '150 文字のパスワードで合う' ($null -eq (Find-Window $app 'パスワード' 1500))
Wait-Idle $app
$names = Get-ZipNames $archive
Check '長いパスワードで書き換わる' ($names -contains 'report2.txt') ($names -join ', ')

Stop-Expzip $app
Complete-Suite
