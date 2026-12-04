# Prints a new pairing code: 20 random bytes as 32 base32 characters. Used by the installer's pairing page.
$bytes = New-Object byte[] 20
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
$bits = ($bytes | ForEach-Object { [Convert]::ToString($_, 2).PadLeft(8, '0') }) -join ''
-join (0..31 | ForEach-Object { $alphabet[[Convert]::ToInt32($bits.Substring($_ * 5, 5), 2)] })
