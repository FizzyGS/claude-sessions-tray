# Builds Sessions.exe with the compiler that ships with Windows. Quit the tray icon first.
Push-Location $PSScriptRoot
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize /codepage:65001 /r:System.Web.Extensions.dll /win32icon:icon.ico /resource:tray.png,tray.png /resource:tray-count.png,tray-count.png /out:Sessions.exe Sessions.cs SessionStore.cs SessionsWindow.cs AlertCard.cs SessionsTray.cs Relay.cs
$code = $LASTEXITCODE
Pop-Location
exit $code
