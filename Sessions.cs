// Sessions: a tray card that tells you when Claude needs you or is done, and keeps sessions and projects organized.
// Entry point, single instance, the 1-second timer and the alert rules. It only reads files Claude already writes.
//   Sessions.exe              open the card
//   Sessions.exe /tray        start hidden (Start with Windows)
//   Sessions.exe /data <dir>  read <dir>\sessions and <dir>\claude-code-sessions instead of the real folders (tests)
//   Sessions.exe /log <file>  write every alert decision to a file, and the list to <file>.state (tests)
//   Sessions.exe /nosound     no sounds (tests)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

class Options
{
    public string Data, Log, Shot;
    public bool Tray, NoSound;
    public Options(string[] a)
    {
        for (int i = 0; i < a.Length; i++)
        {
            string x = a[i].ToLowerInvariant();
            if (x == "/data" && i + 1 < a.Length) Data = a[++i];
            else if (x == "/log" && i + 1 < a.Length) Log = a[++i];
            else if (x == "/shot" && i + 1 < a.Length) Shot = a[++i];
            else if (x == "/tray") Tray = true;
            else if (x == "/nosound") NoSound = true;
        }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] args)
    {
        try { SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try { return SessionsApp.Run(new Options(args)); }
        catch (Exception e)
        {
            try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sessions-error.log"), DateTime.Now + "\r\n" + e); } catch { }
            return 1;
        }
    }
}

class SessionsApp : ApplicationContext
{
    class Pending { public AlertKind Kind; public SessionInfo Session; public bool Logged; }

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    public static int Run(Options o)
    {
        bool created;
        string tag = o.Data == null ? "" : "." + Math.Abs(o.Data.ToLowerInvariant().GetHashCode());   // a test copy never collides with the real one
        using (var mutex = new Mutex(true, "Fizzy.ClaudeSessions" + tag, out created))
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Fizzy.ClaudeSessions.Show" + tag))
        {
            if (!created) { show.Set(); return 0; }   // already running: just bring the card up
            var app = new SessionsApp(o);
            var watcher = new Thread(() => { while (show.WaitOne()) { try { app.window.BeginInvoke((Action)app.window.Raise); } catch { return; } } }) { IsBackground = true };
            watcher.Start();
            Application.Run(app);
            return 0;
        }
    }

    readonly Options options;
    readonly SessionStore store;
    readonly SessionsWindow window;
    readonly SessionsTray tray;
    readonly RelaySender relay;   // null unless relay.json is beside the program
    readonly AlertStack alerts = new AlertStack();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
    readonly System.Windows.Forms.Timer fast = new System.Windows.Forms.Timer { Interval = 100 };
    readonly List<Pending> pending = new List<Pending>();
    Dictionary<string, string> previous;   // raw status by session, from the last pass; null until the first pass
    PollResult last = new PollResult();
    bool parkedOpen;
    string lastState = "";
    int ticks; double spent, pollMs;

    SessionsApp(Options o)
    {
        options = o;
        store = new SessionStore(o.Data);
        window = new SessionsWindow(store.Projects);
        var rc = RelayConfig.Load(o.Data ?? AppDomain.CurrentDomain.BaseDirectory);
        if (rc != null) { try { relay = new RelaySender(rc, store.Projects, Log); Log("RELAY on " + rc.Url); } catch (Exception e) { Log("RELAY off " + e.Message); } }
        tray = new SessionsTray(() => store.Projects.Muted);
        alerts.BottomLimit = () => window.Visible ? window.Top - 10 : Screen.PrimaryScreen.WorkingArea.Bottom - 20;
        alerts.Opened += Launcher.Open;
        window.OpenRequested += Launcher.Open;
        window.ProjectChosen += (s, name) => { store.Projects.Set(s.HostId ?? s.Key, name); Refresh(); };
        window.ParkedToggled += () => { parkedOpen = !parkedOpen; Refresh(); };
        tray.Clicked += () => { if (window.Visible) window.Hide(); else window.Raise(); };
        tray.MuteToggled += () => { store.Projects.Muted = !store.Projects.Muted; store.Projects.Save(); };
        tray.QuitClicked += Quit;
        timer.Tick += (s, e) => Tick();
        fast.Tick += (s, e) => alerts.Tick();
        Application.ApplicationExit += (s, e) => tray.Dispose();
        Tick();
        timer.Start(); fast.Start();
        if (!o.Tray) window.Raise();
        if (o.Shot != null)   // tests: draw the card and the pop-ups to PNG files after a few seconds
        {
            var shot = new System.Windows.Forms.Timer { Interval = 3500 };
            shot.Tick += (s, e) => { shot.Stop(); Snapshots(o.Shot); };
            shot.Start();
        }
    }

    void Snapshots(string prefix)
    {
        try
        {
            Save(window, prefix + "-card.png");
            alerts.SaveAll(prefix);
            SessionsTray.SavePreview(prefix + "-tray.png");
        }
        catch (Exception e) { Log("ERROR shot " + e.Message); }
    }

    static void Save(Form f, string file)
    {
        using (var bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png); }
    }

    void Log(string line)
    {
        if (options.Log == null) return;
        try { File.AppendAllText(options.Log, DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + "\r\n"); } catch { }
    }

    void Tick()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            last = store.Poll();
            pollMs += sw.Elapsed.TotalMilliseconds;
            Evaluate(last);
            if (relay != null) relay.Update(last);
            Flush();
            Refresh();
            window.Tick();
            if (options.Log != null && options.Data != null) { ticks++; spent += sw.Elapsed.TotalMilliseconds; if (ticks % 10 == 0) Log("TICK avg " + (spent / ticks).ToString("0.00") + " ms, poll " + (pollMs / ticks).ToString("0.00")); }
        }
        catch (Exception e) { Log("ERROR " + e.Message); }
    }

    // ---- alert rules ----
    //   anything -> waiting   needs you
    //   busy -> idle          done
    // Nothing for states that existed at launch.

    void Evaluate(PollResult r)
    {
        var current = new Dictionary<string, string>();
        foreach (var s in r.All) if (s.Live) current[s.Key] = s.Raw;
        if (previous == null) { previous = current; return; }

        foreach (var s in r.All)
        {
            if (!s.Live) continue;
            string was; bool had = previous.TryGetValue(s.Key, out was);
            if (s.Raw == "waiting" && (!had || was != "waiting")) Raise(AlertKind.Needs, s);
            else if (had && was == "busy" && s.Raw == "idle") Raise(AlertKind.Done, s);
            if (s.Raw != "waiting") { alerts.Remove(s.Key, AlertKind.Needs); pending.RemoveAll(p => p.Kind == AlertKind.Needs && p.Session.Key == s.Key); }   // answered
        }
        foreach (var g in r.Gone)
        {
            alerts.RemoveAllFor(g.Key);
            pending.RemoveAll(p => p.Session.Key == g.Key);
        }
        previous = current;
    }

    void Raise(AlertKind kind, SessionInfo s)
    {
        string name = kind.ToString().ToLowerInvariant();
        if (store.Projects.Muted) { Log("SKIP " + name + " muted " + s.Title); return; }
        if (ClaudeInFront() && s.HostId != null && s.HostId == last.FocusedHostId) { Log("SKIP " + name + " in front " + s.Title); return; }
        pending.Add(new Pending { Kind = kind, Session = s });
    }

    // Shows what is waiting, unless a full-screen game or video is up; then it waits until it is gone.
    void Flush()
    {
        if (pending.Count == 0) return;
        if (FullScreen()) { foreach (var p in pending) if (!p.Logged) { p.Logged = true; Log("HELD " + p.Kind.ToString().ToLowerInvariant() + " " + p.Session.Title); } return; }
        var list = pending.ToArray(); pending.Clear();
        foreach (var p in list)
        {
            Log("ALERT " + p.Kind.ToString().ToLowerInvariant() + " " + p.Session.Title);
            alerts.Show(p.Kind, p.Session);
            if (!options.NoSound) Chime.Play(p.Kind);
        }
    }

    static bool FullScreen()
    {
        try { int state; return SHQueryUserNotificationState(out state) == 0 && (state == 2 || state == 3 || state == 4); }   // busy, full-screen Direct3D, presentation
        catch { return false; }
    }

    static bool ClaudeInFront()
    {
        try
        {
            uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            if (pid == 0) return false;
            using (var p = Process.GetProcessById((int)pid)) return p.ProcessName.Equals("Claude", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ---- what the card and the icon show ----

    void Refresh()
    {
        var needs = new List<SessionInfo>(); var working = new List<SessionInfo>(); var done = new List<SessionInfo>(); var parked = new List<SessionInfo>();
        foreach (var s in last.All)
            (s.Kind == Kind.Needs ? needs : s.Kind == Kind.Working ? working : s.Kind == Kind.Done ? done : parked).Add(s);

        var items = new List<ListItem>();
        Section(items, "Needs you", CardForm.Low, needs);
        Section(items, "Working", CardForm.Quiet, working);
        Section(items, "Done", CardForm.Quiet, done);
        if (parked.Count > 0 || !last.BigOk)
        {
            items.Add(new ListItem { Header = true, Text = "Parked", Count = parked.Count, Color = CardForm.Quiet, Collapsible = true, Collapsed = !parkedOpen, Note = last.BigOk ? null : "unavailable" });
            if (parkedOpen && !last.BigOk) items.Add(new ListItem { Header = true, Text = "Could not read Claude's session files", Color = CardForm.Faint });
            if (parkedOpen) foreach (var s in parked) items.Add(new ListItem { Session = s });
        }

        var parts = new List<string>();
        if (needs.Count > 0) parts.Add(needs.Count + (needs.Count == 1 ? " needs you" : " need you"));
        if (working.Count > 0) parts.Add(working.Count + " working");
        string summary = parts.Count == 0 ? "All quiet" : string.Join("  ·  ", parts.ToArray());
        window.SetData(summary, items);
        tray.Update(needs.Count, working.Count, "Claude Sessions\n" + summary);

        if (options.Log != null)
        {
            var sb = new StringBuilder();
            foreach (var s in last.All) sb.Append(s.Kind + "\t" + s.Title + "\t" + s.Project + "\t" + s.Raw + "\t" + s.WaitingFor + "\r\n");
            string text = sb.ToString() + "bigOk=" + last.BigOk;
            if (text != lastState) { lastState = text; try { File.WriteAllText(options.Log + ".state", text); } catch { } }
        }
    }

    static void Section(List<ListItem> items, string name, Color color, List<SessionInfo> list)
    {
        if (list.Count == 0) return;
        items.Add(new ListItem { Header = true, Text = name, Count = list.Count, Color = color });
        foreach (var s in list) items.Add(new ListItem { Session = s });
    }

    void Quit()
    {
        timer.Stop(); fast.Stop();
        if (relay != null) relay.Stop();
        window.Quitting = true;
        tray.Dispose();
        ExitThread();
    }
}
