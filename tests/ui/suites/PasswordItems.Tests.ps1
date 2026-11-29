# 項目ごとに別のパスワードが付いた ZIP (#438)。AES の書庫。中身は PasswordItems.Shared.ps1
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordItems'
Set-Settings
. "$PSScriptRoot\PasswordItems.Shared.ps1"

Test-Kind 'aes'

Complete-Suite
