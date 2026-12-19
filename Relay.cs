// Relay: sends what the card shows to a small relay (Cloudflare Worker) so the phone app can show it and ring.
// Optional: nothing happens unless relay.json (url + pairing secret) sits beside Sessions.exe. Never reads or writes Claude's files.
//   Sent, encrypted with the pairing secret (the relay cannot read it): per session a key, state, title, project tag, reason (needs only),
//   time it entered the state, and a claude.ai link if Remote Control gave one. Never: folders, transcripts, .key files, tokens.
// Format of an encrypted blob (same as relay/public/crypto.js):  base64url( iv[16] | AES-256-CBC ciphertext | HMAC-SHA256(iv|ciphertext)[32] )
//   keys = HKDF-SHA256(secret, no salt, info "claude-sessions/enc" | "/mac" | "/auth"), 32 bytes each; "auth" in hex is the relay token.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

class RelayConfig
{
    public string Url, Secret;

    // relay.json: {"url":"https://claude-sessions.<you>.workers.dev","secret":"<43 characters>"}
    public static RelayConfig Load(string folder)
    {
        try
        {
            string file = Path.Combine(folder, "relay.json");
            if (!File.Exists(file)) return null;
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            object u, s;
            if (!d.TryGetValue("url", out u) || !d.TryGetValue("secret", out s)) return null;
            var c = new RelayConfig { Url = ((string)u).Trim().TrimEnd('/'), Secret = ((string)s).Trim() };
            return RelayCrypto.ValidSecret(c.Secret) && c.Url.StartsWith("http") ? c : null;
        }
        catch { return null; }
    }
}

class RelayKeys { public byte[] Enc, Mac; public string Token; }

static class RelayCrypto
{
    public static bool ValidSecret(string s) { return s != null && Regex.IsMatch(s, @"^[A-Za-z0-9_-]{43}$"); }

    public static string ToB64u(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
    public static byte[] FromB64u(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        while (s.Length % 4 != 0) s += "=";
        return Convert.FromBase64String(s);
    }

    // HKDF (RFC 5869), SHA-256, empty salt = 32 zero bytes, one 32-byte block.
    static byte[] Hkdf(byte[] ikm, string info)
    {
        byte[] prk;
        using (var h = new HMACSHA256(new byte[32])) prk = h.ComputeHash(ikm);
        var data = new List<byte>(Encoding.UTF8.GetBytes(info)); data.Add(1);
        using (var h = new HMACSHA256(prk)) return h.ComputeHash(data.ToArray());
    }

    public static RelayKeys Derive(string secret)
    {
        if (!ValidSecret(secret)) throw new ArgumentException("bad pairing secret");
        byte[] s = FromB64u(secret);
        var k = new RelayKeys { Enc = Hkdf(s, "claude-sessions/enc"), Mac = Hkdf(s, "claude-sessions/mac") };
        var sb = new StringBuilder();
        foreach (byte b in Hkdf(s, "claude-sessions/auth")) sb.Append(b.ToString("x2"));
        k.Token = sb.ToString();
        return k;
    }

    public static string Encrypt(RelayKeys k, string text, byte[] iv)
    {
        byte[] ct;
        using (var aes = Aes.Create())
        {
            aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7; aes.Key = k.Enc; aes.IV = iv;
            byte[] plain = Encoding.UTF8.GetBytes(text);
            using (var e = aes.CreateEncryptor()) ct = e.TransformFinalBlock(plain, 0, plain.Length);
        }
        var body = new byte[16 + ct.Length];
        Buffer.BlockCopy(iv, 0, body, 0, 16); Buffer.BlockCopy(ct, 0, body, 16, ct.Length);
        byte[] tag; using (var h = new HMACSHA256(k.Mac)) tag = h.ComputeHash(body);
        var all = new byte[body.Length + 32];
        Buffer.BlockCopy(body, 0, all, 0, body.Length); Buffer.BlockCopy(tag, 0, all, body.Length, 32);
        return ToB64u(all);
    }

    public static string Encrypt(RelayKeys k, string text)
    {
        var iv = new byte[16];
        using (var r = RandomNumberGenerator.Create()) r.GetBytes(iv);
        return Encrypt(k, text, iv);
    }

    public static string Decrypt(RelayKeys k, string blob)
    {
        byte[] all = FromB64u(blob);
        if (all.Length < 16 + 16 + 32) throw new CryptographicException("blob too short");
        var body = new byte[all.Length - 32]; var tag = new byte[32];
        Buffer.BlockCopy(all, 0, body, 0, body.Length); Buffer.BlockCopy(all, body.Length, tag, 0, 32);
        byte[] want; using (var h = new HMACSHA256(k.Mac)) want = h.ComputeHash(body);
        int diff = 0; for (int i = 0; i < 32; i++) diff |= want[i] ^ tag[i];
        if (diff != 0) throw new CryptographicException("bad mac");
        var iv = new byte[16]; Buffer.BlockCopy(body, 0, iv, 0, 16);
        using (var aes = Aes.Create())
        {
            aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7; aes.Key = k.Enc; aes.IV = iv;
            using (var d = aes.CreateDecryptor()) return Encoding.UTF8.GetString(d.TransformFinalBlock(body, 16, body.Length - 16));
        }
    }
}

static class RelayLinks
{
    // A live file may carry bridgeSessionId when Remote Control is on for that session. Only ids that look like
    // Claude's own session ids become links; anything else gets no link rather than a broken one.
    public static string For(string bridge)
    {
        if (string.IsNullOrEmpty(bridge)) return null;
        var m = Regex.Match(bridge, @"^(?:session|cse)_([A-Za-z0-9]{8,64})$");
        return m.Success ? "https://claude.ai/code/session_" + m.Groups[1].Value : null;
    }
}

class RelayAlert { public string Kind; public SessionInfo Session; }

class RelaySender
{
    public delegate void SetProject(string key, string project);

    readonly RelayConfig config; readonly RelayKeys keys; readonly Projects projects; readonly Action<string> log;
    readonly object gate = new object();
    string stateJson, sentJson;                                   // latest snapshot (without the time) and the last one uploaded
    readonly Queue<string> alertJson = new Queue<string>();       // encrypted-later alert bodies
    readonly Queue<string> commands = new Queue<string>();        // from the phone, applied on the UI thread
    Dictionary<string, string> previous;                          // raw status by session from the last pass; null until the first
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    DateTime lastUpload = DateTime.MinValue;
    public int HeartbeatSeconds = 30;
    public volatile bool Muted;                                   // phone's mute switch, as the relay last said
    public volatile string LastError;
    volatile bool stop;

    public RelaySender(RelayConfig c, Projects p, Action<string> log)
    {
        config = c; projects = p; this.log = log ?? (x => { });
        keys = RelayCrypto.Derive(c.Secret);
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768 | (SecurityProtocolType)192; } catch { }   // TLS 1.2 on the old .NET
        new Thread(Loop) { IsBackground = true, Name = "relay", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public void Stop() { stop = true; wake.Set(); }

    // Called every second on the UI thread. Cheap: builds a small string and compares it.
    public void Update(PollResult r)
    {
        string cmd;
        while ((cmd = NextCommand()) != null) ApplyCommand(cmd);

        lock (gate)
        {
            Detect(r);
            string s = Snapshot(r);
            if (s != stateJson) { stateJson = s; wake.Set(); }
        }
    }

    string NextCommand() { lock (gate) return commands.Count > 0 ? commands.Dequeue() : null; }

    void ApplyCommand(string plain)
    {
        try
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(plain);
            string k = d.ContainsKey("k") ? d["k"] as string : null, p = d.ContainsKey("project") ? d["project"] as string : "";
            if (string.IsNullOrEmpty(k) || k.Length > 100) return;
            p = Regex.Replace(p ?? "", @"[\u0000-\u001F\u007F]", "").Trim();
            if (p.Length > 40) p = p.Substring(0, 40);
            projects.Set(k, p);
            log("PHONE project " + k + " -> " + p);
        }
        catch (Exception e) { log("PHONE bad command " + e.Message); }
    }

    // Same rules as the PC pop-ups: anything -> waiting = needs you; busy -> idle = done. Nothing for states that existed at launch.
    void Detect(PollResult r)
    {
        var current = new Dictionary<string, string>();
        foreach (var s in r.All) if (s.Live) current[s.Key] = s.Raw;
        if (previous == null) { previous = current; return; }
        foreach (var s in r.All)
        {
            if (!s.Live) continue;
            string was; bool had = previous.TryGetValue(s.Key, out was);
            string kind = null;
            if (s.Raw == "waiting" && (!had || was != "waiting")) kind = "needs";
            else if (had && was == "busy" && s.Raw == "idle") kind = "done";
            if (kind == null) continue;
            var d = new Dictionary<string, object>();
            d["k"] = kind; d["key"] = s.HostId ?? s.Key; d["title"] = Cut(s.Title, 120); d["project"] = Cut(s.Project, 40);
            d["reason"] = kind == "needs" ? Cut(s.ReasonText(), 80) : ""; d["t"] = ToMs(DateTime.Now);
            alertJson.Enqueue(new JavaScriptSerializer().Serialize(d));
        }
        previous = current;
        if (alertJson.Count > 0) wake.Set();
    }

    static string Cut(string s, int n) { s = s ?? ""; return s.Length <= n ? s : s.Substring(0, n); }
    public static long ToMs(DateTime local) { return local == DateTime.MinValue ? 0 : (long)(local.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

    string Snapshot(PollResult r)
    {
        var list = new List<object>(); int parked = 0;
        foreach (var s in r.All)
        {
            if (s.Kind == Kind.Parked && ++parked > 40) continue;
            var d = new Dictionary<string, object>();
            d["k"] = s.HostId ?? s.Key; d["kind"] = s.Kind.ToString().ToLowerInvariant(); d["title"] = Cut(s.Title, 120); d["project"] = Cut(s.Project, 40);
            d["reason"] = s.Kind == Kind.Needs ? Cut(s.ReasonText(), 80) : ""; d["since"] = ToMs(s.Since);
            string link = RelayLinks.For(s.Bridge); if (link != null) d["link"] = link;
            list.Add(d);
        }
        var all = new Dictionary<string, object>();
        all["v"] = 1; all["bigOk"] = r.BigOk; all["projects"] = projects.Names; all["sessions"] = list;
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(all);
    }

    // ---- background thread ----

    void Loop()
    {
        while (!stop)
        {
            wake.WaitOne(HeartbeatSeconds * 1000);
            if (stop) return;
            try { Pump(); LastError = null; }
            catch (Exception e) { LastError = e.Message; log("RELAY error " + e.Message); Thread.Sleep(5000); }
        }
    }

    void Pump()
    {
        string alert;
        while (true)
        {
            lock (gate) alert = alertJson.Count > 0 ? alertJson.Dequeue() : null;
            if (alert == null) break;
            Call("POST", "/api/alert", "{\"blob\":\"" + RelayCrypto.Encrypt(keys, alert) + "\"}");
            log("RELAY alert sent");
        }
        string json;
        lock (gate) json = stateJson;
        if (json == null) return;
        bool changed = json != sentJson, due = (DateTime.Now - lastUpload).TotalSeconds >= HeartbeatSeconds - 1;
        if (!changed && !due) return;
        var wrapper = new Dictionary<string, object>();
        wrapper["at"] = ToMs(DateTime.Now);
        string body = "{\"blob\":\"" + RelayCrypto.Encrypt(keys, "{\"at\":" + wrapper["at"] + "," + json.Substring(1)) + "\"}";
        string reply = Call("PUT", "/api/state", body);
        sentJson = json; lastUpload = DateTime.Now;
        var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(reply);
        object m; if (d.TryGetValue("muted", out m) && m is bool) Muted = (bool)m;
        object c;
        if (d.TryGetValue("cmds", out c) && c is System.Collections.IEnumerable && !(c is string))
            foreach (var b in (System.Collections.IEnumerable)c)
            {
                try { string plain = RelayCrypto.Decrypt(keys, (string)b); lock (gate) commands.Enqueue(plain); }
                catch { log("RELAY ignored a command that did not verify"); }
            }
    }

    string Call(string method, string path, string body)
    {
        var req = (HttpWebRequest)WebRequest.Create(config.Url + path);
        req.Method = method; req.Timeout = 15000; req.ReadWriteTimeout = 15000; req.ContentType = "application/json";
        req.Headers["Authorization"] = "Bearer " + keys.Token;
        req.UserAgent = "claude-sessions-tray";
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        req.ContentLength = bytes.Length;
        using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
        using (var res = (HttpWebResponse)req.GetResponse())
        using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) return r.ReadToEnd();
    }
}
