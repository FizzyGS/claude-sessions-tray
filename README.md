# Claude Sessions tray

A Windows tray card for people running many Claude Code sessions at once: who needs you, who is working, who is done.
Unofficial, not made or endorsed by Anthropic. Windows 10/11, nothing to install: build with `Build.ps1`.

If scripts are blocked: `powershell -ExecutionPolicy Bypass -File .\Build.ps1`

```text
Tells you when Claude needs you or is done, and keeps sessions and projects organized.
Only reads files Claude already writes. No hooks, no tokens. No internet unless you turn on the phone app (below). Never changes those files.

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

## On your iPhone (optional)

The same card as a Home Screen app, with a push alert when a session needs you or is done, and a mute switch.
Needs iOS 16.4 or newer. Free: it runs on your own Cloudflare account (Workers free plan).

```text
How it works
  Sessions.exe (PC)  --encrypted-->  your Worker (relay)  --push-->  iPhone app
  The PC encrypts the list with a secret only your PC and phone know. The relay stores and forwards sealed data; it cannot read titles, projects or reasons.
  Sent (encrypted): per session a state, title, project tag, the reason (needs you only), the time it entered that state, and a claude.ai link when there is one.
  Never sent: folders, transcripts, the .key files, tokens. relay.json holds the secret: never share or commit it (it is in .gitignore).
  The relay can see: that your PC is connected, when it last reported, the size of the data, whether alerts are muted, and your phone's push address.
  The PC must be on and Sessions.exe running. If it stops reporting, the app says so after 90 seconds.
```

### Set up (once, about 20 minutes)

On the PC:

1. Install Node.js (the LTS download from nodejs.org). Open PowerShell in this folder, then in the `relay` folder:
   ```powershell
   cd relay
   npm install
   npx wrangler login
   npx wrangler deploy
   ```
   `login` opens a browser: sign in to Cloudflare. `deploy` prints an address like `https://claude-sessions.YOURNAME.workers.dev`. Copy it.
2. Make the alert key and give it to the Worker (the key is secret; do not paste it anywhere else):
   ```powershell
   npm run keys
   npx wrangler secret put VAPID_JWK
   ```
   `npm run keys` prints one line. Copy that whole line, paste it when `secret put` asks, press Enter.
3. Back in the main folder, rebuild and pair (quit the tray icon first):
   ```powershell
   cd ..
   .\Build.ps1
   .\Pair-Phone.ps1
   ```
   Paste your address when asked. It shows a 43-character pairing code and copies it. Then start Sessions.exe.

On the iPhone:

4. Open the address from step 1 in **Safari** (not Chrome). Tap Share, **Add to Home Screen**, Add.
5. Open **Sessions** from the Home Screen (not from Safari). Send yourself the pairing code (Notes, Messages or email), copy it on the phone, tap **Paste**, **Connect**. Then delete the message.
6. Tap the gear, **Turn on**, Allow notifications, then **Send** under test alert. You should get "Test alert: this phone is set up."

Tap a row to set its project (the PC card changes too within seconds) or, when available, open it in Claude. If `Pair-Phone.ps1` is blocked: `powershell -ExecutionPolicy Bypass -File .\Pair-Phone.ps1`.

Alerts follow the PC card's rules: needs you (it started waiting) and done (it finished). There is no "stopped unexpectedly" alert. The phone's mute switch is separate from the tray's Mute: muting the tray does not silence the phone, and the other way round.

### How this differs from Claude's own phone notifications

Claude's iPhone app can already push "needs a decision" and "task finished" for sessions running with Remote Control (turn on in `/config`). This adds: every session on the PC, including ones that are not in Remote Control, in one list (Needs you, Working, Done, Parked); your project tags; time in each state; and a mute switch. The two can double up; switch one off.

### Opening a session from the phone

A session shows "Open in Claude" only when its live file carries a `bridgeSessionId` that looks like `session_…` or `cse_…` (Remote Control on). The link is `https://claude.ai/code/session_…`. **Not verified on a real account:** whether that id always gives a working link. If it does not, nothing breaks; the button simply opens a page that does not match. Sessions without Remote Control have no link (the phone cannot open a local session).

### Tests (made-up data only)

```text
cd relay ; npm install ; npm test
```
Checks the push encryption against the published RFC 8291 example, the relay, the phone app in a headless browser, and (needs Mono) the PC sender end to end. The Windows build and the real push to an iPhone cannot be tested without Windows and a phone.
