// SessionStore: reads what Claude already writes and never changes it.
//   live files   ~\.claude\sessions\<pid>.json            small, read every pass, re-parsed only when they change
//   big files    %LOCALAPPDATA%\Claude-Data\*\claude-code-sessions\**\local_*.json   read on a background thread, only when modified
// The .key files in the sessions folder are never opened.
// /data <folder> points both at <folder>\sessions and <folder>\claude-code-sessions (and projects.json goes there), for tests.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

enum Kind { Needs, Working, Done, Parked }

class SessionInfo
{
    public string Key, HostId, Title, Cwd, Raw = "", WaitingFor, Project, Bridge;
    public int Pid;
    public DateTime Since;      // when it entered its state (local time)
    public Kind Kind;
    public bool Live;

    // What "needs you" says: shared by the card, the pop-ups and the phone.
    public string ReasonText()
    {
        string w = WaitingFor;
        if (string.IsNullOrEmpty(w)) return "Needs you";
        if (w.Equals("permission prompt", StringComparison.OrdinalIgnoreCase)) return "Waiting for permission";
        return w;   // unknown reasons are shown as written
    }
}

class PollResult
{
    public List<SessionInfo> All = new List<SessionInfo>();
    public List<SessionInfo> Gone = new List<SessionInfo>();   // were live, process is gone now
    public bool BigOk;
    public string FocusedHostId;
}

class BigInfo
{
    public string HostId, Title, Cwd;
    public bool Archived;
    public long LastActivity, LastFocused;
}

// Project tags, saved in projects.json beside the program.
class Projects
{
    readonly string file;
    readonly Dictionary<string, string> tags = new Dictionary<string, string>();
    readonly List<string> names = new List<string>();
    public bool Muted;

    public Projects(string file)
    {
        this.file = file;
        try
        {
            if (!File.Exists(file)) return;
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            object o;
            if (d.TryGetValue("sessions", out o) && o is Dictionary<string, object>)
                foreach (var kv in (Dictionary<string, object>)o) if (kv.Value is string) tags[kv.Key] = (string)kv.Value;
            if (d.TryGetValue("projects", out o) && o is System.Collections.IEnumerable)
                foreach (var n in (System.Collections.IEnumerable)o) if (n is string && !names.Contains((string)n)) names.Add((string)n);
            if (d.TryGetValue("muted", out o) && o is bool) Muted = (bool)o;
        }
        catch { }
    }

    public List<string> Names
    {
        get
        {
            var all = new List<string>(names);
            foreach (var v in tags.Values) if (!all.Contains(v)) all.Add(v);
            all.Sort(StringComparer.CurrentCultureIgnoreCase);
            return all;
        }
    }

    public string Explicit(string key) { string v; return key != null && tags.TryGetValue(key, out v) ? v : null; }

    public void Set(string key, string name)
    {
        if (key == null) return;
        if (string.IsNullOrEmpty(name)) tags.Remove(key);
        else { tags[key] = name; if (!names.Contains(name)) names.Add(name); }
        Save();
    }

    public void Save()
    {
        try
        {
            var d = new Dictionary<string, object>();
            d["sessions"] = tags; d["projects"] = names; d["muted"] = Muted;
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(d));
            if (File.Exists(file)) File.Delete(file);
            File.Move(tmp, file);
        }
        catch { }
    }

    // The tag he set, else the folder name, else "No project" for the app's scratch folders.
    public string TagFor(SessionInfo s)
    {
        string set = Explicit(s.HostId ?? s.Key);
        if (set != null) return set;
        string cwd = (s.Cwd ?? "").TrimEnd('\\', '/');
        if (cwd == "" || cwd.IndexOf("scratch-workspaces", StringComparison.OrdinalIgnoreCase) >= 0 || Regex.IsMatch(cwd, @"\\scratch-\d{4}-\d\d-\d\d-", RegexOptions.IgnoreCase)) return "No project";
        string leaf = Path.GetFileName(cwd);
        return string.IsNullOrEmpty(leaf) ? cwd : leaf;
    }
}

class SessionStore
{
    class LiveFile { public int Pid; public long ProcStart; public string SessionId, HostId, Name, Cwd, Status, WaitingFor, Bridge; public DateTime Since; }
    class Cached { public DateTime Stamp; public long Length; public LiveFile Data; }

    public readonly Projects Projects;
    readonly string liveDir, bigRoot;
    readonly bool custom;
    readonly Dictionary<string, Cached> cache = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, SessionInfo> known = new Dictionary<string, SessionInfo>(StringComparer.OrdinalIgnoreCase);   // live last pass, by file

    // big files, written by the reader thread
    readonly object bigLock = new object();
    readonly Dictionary<string, BigInfo> bigByPath = new Dictionary<string, BigInfo>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, KeyValuePair<DateTime, long>> bigStamp = new Dictionary<string, KeyValuePair<DateTime, long>>(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, BigInfo> bigByHost = new Dictionary<string, BigInfo>();
    bool bigOk = true;   // until the first pass says otherwise

    public SessionStore(string dataFolder)
    {
        custom = !string.IsNullOrEmpty(dataFolder);
        if (custom)
        {
            liveDir = Path.Combine(dataFolder, "sessions");
            bigRoot = Path.Combine(dataFolder, "claude-code-sessions");
            Projects = new Projects(Path.Combine(dataFolder, "projects.json"));
        }
        else
        {
            liveDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".claude\sessions");
            bigRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
            Projects = new Projects(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "projects.json"));
        }
        var reader = new Thread(BigLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "big files" };
        reader.Start();
    }

    static DateTime FromMs(long ms) { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime(); }

    static string Str(Dictionary<string, object> d, string key) { object o; return d.TryGetValue(key, out o) && o != null ? Convert.ToString(o) : null; }
    static long Num(Dictionary<string, object> d, string key) { object o; try { return d.TryGetValue(key, out o) && o != null ? Convert.ToInt64(o) : 0; } catch { return 0; } }

    static string ReadShared(string path)
    {
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var r = new StreamReader(fs, System.Text.Encoding.UTF8)) return r.ReadToEnd();
    }

    static LiveFile ParseLive(string path)
    {
        string text = ReadShared(path);
        var js = new JavaScriptSerializer();
        var d = js.Deserialize<Dictionary<string, object>>(text);
        var f = new LiveFile();
        f.Pid = (int)Num(d, "pid");
        f.ProcStart = long.Parse(Str(d, "procStart") ?? "0");
        if (f.Pid <= 0) throw new FormatException("no pid");
        f.SessionId = Str(d, "sessionId"); f.HostId = Str(d, "hostSessionId"); f.Name = Str(d, "name"); f.Cwd = Str(d, "cwd");
        f.Status = (Str(d, "status") ?? "").ToLowerInvariant(); f.WaitingFor = Str(d, "waitingFor"); f.Bridge = Str(d, "bridgeSessionId");
        long at = Num(d, "statusUpdatedAt"); if (at == 0) at = Num(d, "updatedAt"); if (at == 0) at = Num(d, "startedAt");
        f.Since = at > 0 ? FromMs(at) : DateTime.Now;
        return f;
    }

    // The process must be running and have started when the file says (a reused pid does not count).
    // One open handle per process is kept, so each pass is a single "has it exited" check.
    class Running { public IntPtr Handle; public long Start; }
    readonly Dictionary<int, Running> running = new Dictionary<int, Running>();

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr handle, out long creation, out long exit, out long kernel, out long user);

    bool Alive(int pid, long procStart)
    {
        Running r;
        if (running.TryGetValue(pid, out r) && WaitForSingleObject(r.Handle, 0) == 0)   // signalled = exited
        {
            CloseHandle(r.Handle); running.Remove(pid); r = null;
        }
        if (r == null)
        {
            IntPtr h = OpenProcess(0x00100000 | 0x1000, false, pid);   // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero)
            {
                try { using (Process.GetProcessById(pid)) return true; } catch { return false; }   // exists but is not ours to open: trust the file
            }
            long created, x, y, z;
            if (WaitForSingleObject(h, 0) == 0) { CloseHandle(h); return false; }
            if (!GetProcessTimes(h, out created, out x, out y, out z)) created = 0;
            r = new Running { Handle = h, Start = created };
            running[pid] = r;
        }
        if (procStart <= 0 || r.Start == 0) return true;
        return Math.Abs(r.Start - procStart) < 30000000L;   // 3 seconds
    }

    public PollResult Poll()
    {
        var res = new PollResult();
        Dictionary<string, BigInfo> hosts; bool ok;
        lock (bigLock) { hosts = bigByHost; ok = bigOk; }
        res.BigOk = ok;
        long best = 0;
        foreach (var b in hosts.Values) if (!b.Archived && b.LastFocused > best) { best = b.LastFocused; res.FocusedHostId = b.HostId; }

        string[] files;
        try { files = Directory.GetFiles(liveDir, "*.json"); } catch { files = new string[0]; }
        var seen = new Dictionary<string, SessionInfo>(StringComparer.OrdinalIgnoreCase);
        var liveHosts = new Dictionary<string, bool>();
        DateTime now = DateTime.Now;

        foreach (var path in files)
        {
            if (!Regex.IsMatch(Path.GetFileName(path), @"^\d+\.json$")) continue;
            LiveFile f = null; Cached c;
            cache.TryGetValue(path, out c);
            try
            {
                var fi = new FileInfo(path);
                if (c != null && c.Stamp == fi.LastWriteTimeUtc && c.Length == fi.Length) f = c.Data;
                else
                {
                    f = ParseLive(path);   // half-written or unreadable: throws, and the old copy stays until the next pass
                    cache[path] = new Cached { Stamp = fi.LastWriteTimeUtc, Length = fi.Length, Data = f };
                }
            }
            catch { if (c != null) f = c.Data; }
            if (f == null || !Alive(f.Pid, f.ProcStart)) continue;

            BigInfo big = null;
            if (f.HostId != null) hosts.TryGetValue(f.HostId, out big);
            if (big != null && big.Archived) continue;   // archived sessions never show

            var s = new SessionInfo { Key = f.Pid + "/" + f.ProcStart, HostId = f.HostId, Pid = f.Pid, Cwd = f.Cwd ?? (big != null ? big.Cwd : null), Raw = f.Status, WaitingFor = f.WaitingFor, Bridge = f.Bridge, Since = f.Since, Live = true };
            s.Title = !string.IsNullOrEmpty(f.Name) ? f.Name : big != null && !string.IsNullOrEmpty(big.Title) ? big.Title : FolderName(s.Cwd);
            if (f.Status == "waiting") s.Kind = Kind.Needs;
            else if (f.Status == "idle") s.Kind = (now - f.Since).TotalHours > 12 ? Kind.Parked : Kind.Done;
            else s.Kind = Kind.Working;   // busy, and any status we do not know
            s.Project = Projects.TagFor(s);
            seen[path] = s;
            if (f.HostId != null) liveHosts[f.HostId] = true;
            res.All.Add(s);
        }

        // live last pass, gone now: the process died (or its file was removed)
        var gone = new List<string>();
        foreach (var kv in known) if (!seen.ContainsKey(kv.Key)) { res.Gone.Add(kv.Value); gone.Add(kv.Key); }
        foreach (var k in gone) known.Remove(k);
        foreach (var kv in seen) known[kv.Key] = kv.Value;
        // forget cache of files that are gone
        var stale = new List<string>();
        var present = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) present[f] = true;
        foreach (var k in cache.Keys) if (!present.ContainsKey(k)) stale.Add(k);
        foreach (var k in stale) cache.Remove(k);

        // parked: sessions that are not running and not archived
        foreach (var b in hosts.Values)
        {
            if (b.Archived || liveHosts.ContainsKey(b.HostId)) continue;
            var s = new SessionInfo { Key = b.HostId, HostId = b.HostId, Title = !string.IsNullOrEmpty(b.Title) ? b.Title : FolderName(b.Cwd), Cwd = b.Cwd, Since = b.LastActivity > 0 ? FromMs(b.LastActivity) : DateTime.MinValue, Kind = Kind.Parked };
            s.Project = Projects.TagFor(s);
            res.All.Add(s);
        }

        res.All.Sort((a, b) =>
        {
            int k = a.Kind.CompareTo(b.Kind);
            if (k != 0) return k;
            // longest waiting / working first; done and parked: newest first
            return a.Kind == Kind.Needs || a.Kind == Kind.Working ? a.Since.CompareTo(b.Since) : b.Since.CompareTo(a.Since);
        });
        return res;
    }

    public static string FolderName(string cwd)
    {
        if (string.IsNullOrEmpty(cwd)) return "Session";
        string leaf = Path.GetFileName(cwd.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(leaf) ? cwd : leaf;
    }

    // ---- the big files, on their own thread ----

    void BigLoop()
    {
        while (true)
        {
            try { BigPass(); }
            catch { lock (bigLock) bigOk = false; }
            Thread.Sleep(4000);
        }
    }

    List<string> BigFiles()
    {
        var list = new List<string>();
        if (custom) { if (Directory.Exists(bigRoot)) list.AddRange(Directory.GetFiles(bigRoot, "local_*.json", SearchOption.AllDirectories)); return list; }
        foreach (var dir in Directory.GetDirectories(bigRoot))
        {
            string sessions = Path.Combine(dir, "claude-code-sessions");
            if (Directory.Exists(sessions)) list.AddRange(Directory.GetFiles(sessions, "local_*.json", SearchOption.AllDirectories));
        }
        return list;
    }

    void BigPass()
    {
        var files = BigFiles();   // throws when the folder cannot be listed
        bool parsedAny = false, changed = false;
        var present = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        int failed = 0;
        foreach (var path in files)
        {
            present[path] = true;
            try
            {
                var fi = new FileInfo(path);
                KeyValuePair<DateTime, long> stamp;
                if (bigStamp.TryGetValue(path, out stamp) && stamp.Key == fi.LastWriteTimeUtc && stamp.Value == fi.Length) { parsedAny = true; continue; }
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 2000 };
                var d = js.Deserialize<Dictionary<string, object>>(ReadShared(path));
                var b = new BigInfo { HostId = Str(d, "sessionId"), Title = Str(d, "title"), Cwd = Str(d, "cwd"), LastActivity = Num(d, "lastActivityAt"), LastFocused = Num(d, "lastFocusedAt") };
                object arch; b.Archived = d.TryGetValue("isArchived", out arch) && arch is bool && (bool)arch;
                if (b.HostId == null) b.HostId = Path.GetFileNameWithoutExtension(path);
                lock (bigLock) bigByPath[path] = b;
                bigStamp[path] = new KeyValuePair<DateTime, long>(fi.LastWriteTimeUtc, fi.Length);
                parsedAny = true; changed = true;
            }
            catch { failed++; }   // retried on the next pass
        }
        var removed = new List<string>();
        foreach (var k in bigStamp.Keys) if (!present.ContainsKey(k)) removed.Add(k);
        foreach (var k in removed) { bigStamp.Remove(k); lock (bigLock) bigByPath.Remove(k); changed = true; }
        lock (bigLock)
        {
            bigOk = files.Count == 0 || parsedAny;
            if (changed)
            {
                var map = new Dictionary<string, BigInfo>();
                foreach (var b in bigByPath.Values) map[b.HostId] = b;
                bigByHost = map;
            }
        }
        if (changed) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); }   // the first pass parses ~17 MB of text; do not keep it
    }
}
