# Creates a "Claude Sessions" Start menu shortcut, in the Command Center folder next to Buds
$programs = [Environment]::GetFolderPath('Programs')
$center = Join-Path $programs 'Command Center'
New-Item -ItemType Directory -Force $center | Out-Null
$lnk = Join-Path $center 'Claude Sessions.lnk'
$sh = New-Object -ComObject WScript.Shell
$s = $sh.CreateShortcut($lnk)
$s.TargetPath = Join-Path $PSScriptRoot 'Sessions.exe'
$s.Arguments = ''
$s.WorkingDirectory = $PSScriptRoot
$s.IconLocation = "$env:WINDIR\System32\shell32.dll,15"
$s.WindowStyle = 1
$s.Description = 'Claude Sessions: who needs you, who is done'
$s.Save()
Write-Host "Shortcut created: $lnk"
