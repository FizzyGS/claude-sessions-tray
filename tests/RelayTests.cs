// Test driver for Relay.cs (built with Mono's mcs on Linux, or csc on Windows). Fake data only; no Windows APIs are called.
//   RelayTests.exe encrypt <secret> <text>      prints a blob (the node tests open it)
//   RelayTests.exe decrypt <secret> <blob>      prints the text
//   RelayTests.exe link <id>                    prints the link, or "none"
//   RelayTests.exe e2e <relay-url> <secret>     plays a made-up sequence of sessions into a real RelaySender
using System;
using System.Collections.Generic;
using System.Threading;

static class RelayTests
{
    static SessionInfo S(string key, Kind kind, string raw, string title, string project, string waiting, int minutesAgo, string bridge)
    {
        return new SessionInfo { Key = key, HostId = "local_" + key, Title = title, Project = project, Raw = raw, WaitingFor = waiting, Kind = kind, Live = raw != "", Since = DateTime.Now.AddMinutes(-minutesAgo), Bridge = bridge };
    }

    static PollResult Poll(params SessionInfo[] all) { var r = new PollResult { BigOk = true }; r.All.AddRange(all); return r; }

    static int Main(string[] a)
    {
        try
        {
            if (a[0] == "encrypt") { Console.WriteLine(RelayCrypto.Encrypt(RelayCrypto.Derive(a[1]), a[2])); return 0; }
            if (a[0] == "decrypt") { Console.WriteLine(RelayCrypto.Decrypt(RelayCrypto.Derive(a[1]), a[2])); return 0; }
            if (a[0] == "token") { Console.WriteLine(RelayCrypto.Derive(a[1]).Token); return 0; }
            if (a[0] == "link") { Console.WriteLine(RelayLinks.For(a[1]) ?? "none"); return 0; }
            if (a[0] == "e2e") return E2E(a[1], a[2]);
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        return 2;
    }

    static int E2E(string url, string secret)
    {
        var projects = new Projects(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cs-test-projects-" + Guid.NewGuid() + ".json"));
        var sender = new RelaySender(new RelayConfig { Url = url, Secret = secret }, projects, x => Console.WriteLine("log: " + x)) { HeartbeatSeconds = 2 };

        // pass 1 is the baseline: nothing at launch alerts
        sender.Update(Poll(
            S("a1", Kind.Working, "busy", "Refactor billing", "Billing", null, 5, "session_01AbCdEfGh1234"),
            S("b2", Kind.Working, "busy", "Write docs", "Docs", null, 20, null),
            S("c3", Kind.Parked, "", "Old experiment", "No project", null, 3000, null)));
        Thread.Sleep(1500);
        // a1 starts waiting (needs you), b2 finishes (done)
        sender.Update(Poll(
            S("a1", Kind.Needs, "waiting", "Refactor billing", "Billing", "permission prompt", 0, "session_01AbCdEfGh1234"),
            S("b2", Kind.Done, "idle", "Write docs", "Docs", null, 0, null),
            S("c3", Kind.Parked, "", "Old experiment", "No project", null, 3000, null)));
        Thread.Sleep(2500);
        sender.Update(Poll(   // same again: no second alert for the same state
            S("a1", Kind.Needs, "waiting", "Refactor billing", "Billing", "permission prompt", 0, "session_01AbCdEfGh1234"),
            S("b2", Kind.Done, "idle", "Write docs", "Docs", null, 0, null),
            S("c3", Kind.Parked, "", "Old experiment", "No project", null, 3000, null)));
        // wait for a phone command (project change) to come back in a heartbeat
        for (int i = 0; i < 40 && projects.Explicit("local_b2") == null; i++)
        {
            Thread.Sleep(250);
            sender.Update(Poll(S("b2", Kind.Done, "idle", "Write docs", "Docs", null, 0, null)));
        }
        Console.WriteLine("project for b2: " + (projects.Explicit("local_b2") ?? "none"));
        Console.WriteLine("muted: " + sender.Muted);
        sender.Stop();
        return 0;
    }
}
