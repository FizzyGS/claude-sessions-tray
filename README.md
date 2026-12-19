# Claude Sessions tray

A Windows tray card for people running many Claude Code sessions at once: who needs you, who is working, who is done.
Unofficial, not made or endorsed by Anthropic. Windows 10/11, nothing to install: build with `Build.ps1`.

If scripts are blocked: `powershell -ExecutionPolicy Bypass -File .\Build.ps1`

```text
Tells you when Claude needs you or is done, and keeps sessions and projects organized.
Only reads files Claude already writes. No hooks, no tokens, no internet. Never changes those files.

Run it
  Start menu > Command Center > Claude Sessions   (opens the card)
  Left click the tray icon: show or hide the card.
  Right click the tray icon: Show, Mute alerts, Start with Windows, Quit.
  Tray icon: orange ring with a count = something needs you; partial ring = something is working; faint = quiet.

The card
  Needs you (orange, with the reason), Working, Done, Parked (collapsed; click to open).
  Click a row: opens that session in Claude. Right click a row: Set project, Open folder.
  Up/Down/Enter/Esc work from the keyboard.
  Project tag = the one you set, else the folder name, else "No project" for scratch folders.
  Tags are saved in projects.json beside Sessions.exe.

Pop-ups (never take keyboard focus)
  Needs you: stays until clicked, dismissed or answered.   Done: fades after 6 seconds.
  Held back during full-screen games and videos, shown afterwards.
  Not shown when Claude is the front window and that session is the one you last focused.

Where it reads
  ~\.claude\sessions\<pid>.json                               live state, every second (the .key files are never opened)
  %LOCALAPPDATA%\Claude-Data\*\claude-code-sessions\**\local_*.json   titles and the Parked list, read on a background thread when changed
  A live file counts only if its process is running and started when the file says.
  Idle for over 12 hours moves to Parked. Archived sessions never show.

Build:  .\Build.ps1   (quit the tray icon first)      Shortcut:  .\Make-Shortcut.ps1
Tests:  Sessions.exe /data <folder> /log <file> /nosound /tray    reads <folder>\sessions and <folder>\claude-code-sessions
        /shot <prefix> writes the card, pop-ups and tray icon to PNG files.

Limits
  These are Claude's internal files. An update could change them and this would need a fix.
  "Done" means Claude stopped. A plain-text question at the end also shows as Done.
  Claude's own notifications double up until you switch them off in Claude's settings.
  Only sessions on this PC, not cloud sessions.
```
