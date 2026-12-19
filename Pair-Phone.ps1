# Connects Sessions.exe to your phone relay. Writes relay.json beside Sessions.exe and shows the pairing code for the phone.
# Run again any time to see the same code again. Delete relay.json to turn the phone feature off.
param([string]$Url)
$file = Join-Path $PSScriptRoot 'relay.json'
$secret = $null
if (Test-Path $file) {
    try { $old = Get-Content -Raw $file | ConvertFrom-Json; $secret = $old.secret; if (-not $Url) { $Url = $old.url } } catch { }
}
if (-not $Url) { $Url = Read-Host 'Paste your relay address (it looks like https://claude-sessions.something.workers.dev)' }
$Url = $Url.Trim().TrimEnd('/')
if ($Url -notmatch '^https://[A-Za-z0-9.-]+$') { Write-Host 'That does not look like an address (it must start with https://).'; exit 1 }
if (-not $secret -or $secret -notmatch '^[A-Za-z0-9_-]{43}$') {
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($bytes)
    $secret = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}
@{ url = $Url; secret = $secret } | ConvertTo-Json | Set-Content -Encoding UTF8 $file
try { Set-Clipboard -Value $secret } catch { }
Write-Host ''
Write-Host 'Your pairing code (also copied to the clipboard):'
Write-Host ''
Write-Host "    $secret"
Write-Host ''
Write-Host 'Send it to yourself (Notes, Messages or email), copy it on the phone, paste it into the app, then delete the message.'
Write-Host 'Anyone with this code can read your session list, so do not share it.'
Write-Host 'Now quit the tray icon and start Sessions.exe again.'
