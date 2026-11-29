# 項目ごとに別のパスワードが付いた ZIP (#438)。旧方式 (ZipCrypto) の書庫。中身は PasswordItems.Shared.ps1
. "$PSScriptRoot\..\Common.ps1"
Start-Suite 'PasswordItemsZipCrypto'
Set-Settings
. "$PSScriptRoot\PasswordItems.Shared.ps1"

Test-Kind 'zipcrypto'

Complete-Suite
