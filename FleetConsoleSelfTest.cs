// "Bedrock.exe /fleet-console-selftest [log file] [live]": checks the fleet console upgrade - operator permissions by
// site / class, install links (expiry, PC limit, turning off, the join page, the program download with the console
// address + code riding on it), sites on the roster - and, with "live", runs a real console and a real agent on this
// machine over HTTP: the PC joins with an install link and lands in the link's class and site, a held poll delivers a
// job and a preview request within seconds, preview frames arrive ONLY while the agent's "being viewed" banner is up,
// a frame sent without the banner is dropped, and stopping the preview takes the banner down. Exit code 0 = all passed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Bedrock
{
    internal static class FleetConsoleSelfTest
    {
        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/fleet-console-selftest", StringComparison.OrdinalIgnoreCase); });
            string logFile = null;
            bool live = false;
            for (int k = i + 1; k < args.Length; k++)
            {
                if (args[k].Equals("live", StringComparison.OrdinalIgnoreCase)) live = true;
                else if (logFile == null) logFile = args[k];
            }
            StringBuilder log = new StringBuilder();
            Action<string> say = delegate(string s) { lock (log) log.AppendLine(s); try { Console.WriteLine(s); } catch (Exception) { } };
            int failed;
            try
            {
                failed = Run(say);
                if (live) failed += Live(say);
            }
            catch (Exception ex) { say("FAIL: " + ex); failed = 1; }
            say(failed == 0 ? "SELFTEST PASS" : "SELFTEST FAIL (" + failed + ")");
            if (logFile != null) File.WriteAllText(logFile, log.ToString());
            return failed == 0 ? 0 : 1;
        }

        private static string Temp()
        {
            string d = Path.Combine(Path.GetTempPath(), "bedrock-fleet-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            return d;
        }

        public static int Run(Action<string> log)
        {
            int failed = 0;
            Action<bool, string> that = delegate(bool ok, string what) { log((ok ? "ok    " : "FAIL  ") + what); if (!ok) failed++; };

            // ---------- operators and permissions ----------
            FleetPc lab2n = new FleetPc { Id = "a", Name = "LAB2-01", Group = "Lab 2", Site = "North" };
            FleetPc lab3n = new FleetPc { Id = "b", Name = "LAB3-01", Group = "Lab 3", Site = "North" };
            FleetPc lab2s = new FleetPc { Id = "c", Name = "S-LAB2-01", Group = "Lab 2", Site = "South" };
            FleetPc loose = new FleetPc { Id = "d", Name = "SPARE" };

            FleetOperator viewer = new FleetOperator { User = "SCHOOL\\t7", Perms = FleetPerm.View };
            viewer.Scopes.Add("class:Lab 2");
            that(viewer.Can(FleetPerm.View, lab2n) && viewer.Can(FleetPerm.View, lab2s), "viewer: sees class Lab 2 at every site");
            that(!viewer.Can(FleetPerm.View, lab3n), "viewer: does not see Lab 3");
            that(!viewer.Can(FleetPerm.View, loose), "viewer: does not see PCs with no class");
            that(!viewer.Can(FleetPerm.Deploy, lab2n), "viewer: cannot deploy");
            that(!viewer.Can(FleetPerm.Manage, lab2n), "viewer: cannot manage");

            FleetOperator north = new FleetOperator { User = "SCHOOL\\it-north", Perms = FleetPerm.View | FleetPerm.Deploy };
            north.Scopes.Add("site:north");   // case-insensitive
            that(north.Can(FleetPerm.Deploy, lab2n) && north.Can(FleetPerm.Deploy, lab3n), "site scope: deploys to every class at its site");
            that(!north.Can(FleetPerm.View, lab2s), "site scope: other site hidden");
            that(!north.Can(FleetPerm.Manage, lab3n), "deploy role: cannot manage");

            FleetOperator all = new FleetOperator { User = "x", Perms = FleetPerm.View | FleetPerm.Deploy | FleetPerm.Manage };
            all.Scopes.Add("*");
            that(all.Can(FleetPerm.Manage, loose), "'*' scope: everything, incl. PCs with no class");
            FleetOperator none = new FleetOperator { User = "y", Perms = FleetPerm.View };
            that(!none.Can(FleetPerm.View, lab2n), "no scope: sees nothing");
            FleetOperator owner = new FleetOperator { User = "z", Owner = true, Perms = FleetPerm.None };
            that(owner.Can(FleetPerm.Manage, loose) && owner.Can(FleetPerm.Deploy, lab2s), "owner: everything regardless of flags");

            FleetOperator rt = FleetOperator.FromLine(north.ToLine());
            that(rt != null && rt.User == north.User && rt.Perms == north.Perms && rt.Scopes.Count == 1 && rt.Scopes[0] == "site:north",
                 "operator: line round trip (account with a backslash, perms, scopes)");
            that(viewer.RoleText == "View only" && north.RoleText == "View + deploy" && all.RoleText == "Full control" && owner.RoleText == "Owner",
                 "operator: role names");

            string dir = Temp();
            FleetAccess acc = new FleetAccess(dir);
            acc.Load();
            FleetOperator first = acc.SignIn("SCHOOL\\ron");
            that(first != null && first.Owner, "first account to open a fresh console becomes its owner");
            that(acc.SignIn("SCHOOL\\stranger") == null, "an account not on the list is refused");
            string err;
            that(acc.Put(viewer, out err), "owner adds a view-only teacher");
            FleetAccess acc2 = new FleetAccess(dir); acc2.Load();
            FleetOperator back = acc2.SignIn("school\\T7");
            that(back != null && !back.Owner && back.Can(FleetPerm.View, lab2n) && !back.Can(FleetPerm.Deploy, lab2n),
                 "operators persist; account match is case-insensitive");
            FleetOperator demote = new FleetOperator { User = "SCHOOL\\ron", Perms = FleetPerm.View }; demote.Scopes.Add("*");
            that(!acc2.Put(demote, out err) && err != null, "the only owner cannot be demoted");
            that(!acc2.Remove("SCHOOL\\ron", out err), "the only owner cannot be removed");
            that(acc2.Remove("SCHOOL\\t7", out err) && acc2.Find("SCHOOL\\t7") == null, "a teacher can be removed");

            // ---------- install links ----------
            DateTime now = DateTime.UtcNow;
            FleetInvite inv = new FleetInvite { Group = "Lab 2", Site = "North", MaxUses = 2, ExpiresUtc = now.AddDays(7) };
            string why;
            that(inv.Code.Length >= 12, "link code is long and random (" + inv.Code.Length + " chars)");
            that(inv.Usable(now, out why), "new link is usable");
            inv.Uses = 2;
            that(!inv.Usable(now, out why) && why.Contains("2 PC"), "link with a PC limit stops after that many PCs");
            inv.Uses = 0;
            that(!inv.Usable(now.AddDays(8), out why) && why.Contains("expired"), "link expires");
            inv.Revoked = true;
            that(!inv.Usable(now, out why) && why.Contains("turned off"), "a turned-off link is refused");
            inv.Revoked = false;
            FleetInvite irt = FleetInvite.FromLine(inv.ToLine());
            that(irt != null && irt.Code == inv.Code && irt.Group == "Lab 2" && irt.Site == "North" && irt.MaxUses == 2 &&
                 irt.ExpiresUtc == inv.ExpiresUtc, "link: line round trip");
            FleetInvite never = new FleetInvite();
            that(FleetInvite.FromLine(never.ToLine()).ExpiresUtc == DateTime.MaxValue, "link: 'never expires' survives a round trip");

            // ---------- the installer download: console address + code ride after the program ----------
            byte[] prog = new byte[50000];
            new Random(1).NextBytes(prog);
            string u, c;
            that(!FleetJoin.ReadTrailer(prog, out u, out c), "a plain program has no join info");
            byte[] joined = FleetJoin.WithTrailer(prog, "http://10.0.0.5:47600/", "AbC123xyz789");
            that(FleetJoin.ReadTrailer(joined, out u, out c) && u == "http://10.0.0.5:47600/" && c == "AbC123xyz789", "join info reads back");
            byte[] stripped = FleetJoin.StripTrailer(joined);
            that(stripped.Length == prog.Length && Same(stripped, prog), "stripping gives the exact original program back");
            byte[] rejoined = FleetJoin.WithTrailer(joined, "http://10.0.0.9:47600/", "second");
            that(FleetJoin.ReadTrailer(rejoined, out u, out c) && c == "second" && rejoined.Length == prog.Length + FleetJoin.Trailer("http://10.0.0.9:47600/", "second").Length,
                 "re-serving a joined program replaces (does not stack) the join info");
            string jf = Path.Combine(dir, "join.exe"), cf = Path.Combine(dir, "clean.exe");
            File.WriteAllBytes(jf, joined);
            that(FleetJoin.ReadTrailerFromFile(jf, out u, out c) && c == "AbC123xyz789", "join info reads from the last 2 KB of a file");
            FleetJoin.CopyClean(jf, cf);
            that(!FleetJoin.ReadTrailerFromFile(cf, out u, out c) && new FileInfo(cf).Length == prog.Length,
                 "the installed agent copy has no join info (opening it never re-runs the join)");
            that(FleetJoin.ParseLink("http://10.0.0.5:47600/join/AbC123", out u, out c) && u == "http://10.0.0.5:47600/" && c == "AbC123", "parse a pasted link");
            that(FleetJoin.ParseLink("10.0.0.5/join/AbC123/", out u, out c) && u == "http://10.0.0.5:47600/" && c == "AbC123", "parse a link without http or port");
            that(!FleetJoin.ParseLink("10.0.0.5:47600", out u, out c), "a plain address is not a link");
            FleetSettings rs = FleetJoin.ParseRedeemReply("http://h:1/", "OK\ntoken=t%3Dk\nid=pc1\n", out err);
            that(rs != null && rs.Token == "t=k" && rs.PcId == "pc1" && rs.Enabled && rs.ServerUrl == "http://h:1/", "console's join reply parsed");
            that(FleetJoin.ParseRedeemReply("http://h:1/", "ERR this install link has expired", out err) == null && err.Contains("expired"), "join refusal reason passed on");

            string html = FleetServer.JoinHtml(inv, inv.Code, "http://10.0.0.5:47600/", null);
            that(html.Contains("Task Manager") && html.Contains("banner") && html.Contains("Bedrock-Join.exe"), "join page says the agent is visible + banner, offers the download");
            FleetInvite evil = new FleetInvite { Group = "<script>x</script>" };
            that(!FleetServer.JoinHtml(evil, "c", "http://h/", null).Contains("<script>x"), "join page escapes class names");
            that(FleetServer.JoinHtml(null, "c", "http://h/", "This install link has expired.").Contains("can't add"), "dead link page explains itself");

            // ---------- sites on the roster ----------
            string rd = Temp();
            FleetServer srv = new FleetServer { DataFolder = rd };
            srv.LoadForTest();
            SetPcs(srv, new FleetPc[] { lab2n, lab3n, loose });
            srv.SetSite("a", "North"); srv.SetGroup("a", "Lab 2"); srv.SetSite("b", "South");
            FleetServer srv2 = new FleetServer { DataFolder = rd };
            srv2.LoadForTest();
            FleetPc ra = srv2.Find("a"), rb = srv2.Find("b");
            that(ra != null && ra.Site == "North" && ra.Group == "Lab 2" && rb != null && rb.Site == "South", "site + class saved with the roster");
            List<string> sites = srv2.Sites();
            that(sites.Count == 2 && sites[0] == "North" && sites[1] == "South", "site list for the picker");
            string s1, c1;
            FleetTileView.SplitKey(FleetTileView.GroupKey(lab2n), out s1, out c1);
            that(s1 == "North" && c1 == "Lab 2", "tile group key = site + class");

            log(failed == 0 ? "All fleet console checks passed." : failed + " fleet console check(s) failed.");
            return failed;
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static void SetPcs(FleetServer s, FleetPc[] list)
        {
            System.Reflection.FieldInfo f = typeof(FleetServer).GetField("pcs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Dictionary<string, FleetPc> d = (Dictionary<string, FleetPc>)f.GetValue(s);
            foreach (FleetPc p in list) d[p.Id] = new FleetPc { Id = p.Id, Name = p.Name, Group = p.Group, Site = p.Site };
        }

        private static int FreePort()
        {
            TcpListener l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private static bool WaitFor(Func<bool> cond, int ms)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(50); }
            return cond();
        }

        private static string Http(string method, string url, string body)
        {
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
            r.Method = method;
            r.Timeout = 20000;
            if (body != null)
            {
                byte[] b = Encoding.UTF8.GetBytes(body);
                r.ContentType = "application/x-www-form-urlencoded";
                r.ContentLength = b.Length;
                using (Stream o = r.GetRequestStream()) o.Write(b, 0, b.Length);
            }
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            using (StreamReader rd = new StreamReader(resp.GetResponseStream())) return rd.ReadToEnd();
        }

        private static byte[] HttpBytes(string url)
        {
            using (WebClient w = new WebClient()) return w.DownloadData(url);
        }

        // A real console and a real agent on this machine, over HTTP on 127.0.0.1.
        public static int Live(Action<string> log)
        {
            int failed = 0;
            Action<bool, string> that = delegate(bool ok, string what) { log((ok ? "ok    " : "FAIL  ") + "live: " + what); if (!ok) failed++; };

            string dir = Temp();
            string fakeExe = Path.Combine(dir, "Bedrock.exe");
            byte[] prog = Encoding.ASCII.GetBytes("MZ" + new string('x', 4096));
            File.WriteAllBytes(fakeExe, prog);
            int port = FreePort();
            FleetServer srv = new FleetServer { Port = port, Token = "selftest-token", DataFolder = dir, ExeSource = fakeExe, HoldSeconds = 4 };
            srv.Start();
            string url = "http://127.0.0.1:" + port + "/";
            AgentLoop loop = null;
            bool stop = false;
            try
            {
                // 1) install link -> page -> download -> redeem
                FleetInvite inv = srv.CreateInvite("Lab 2", "North campus", TimeSpan.FromHours(1), 1, "", "selftest");
                string page = Http("GET", url + "join/" + inv.Code, null);
                that(page.Contains("Add this PC to the managed fleet") && page.Contains("Class: Lab 2"), "join page served for a good link");
                that(Http("GET", url + "join/nope", null).Contains("not known"), "join page for an unknown code says so");
                byte[] dl = HttpBytes(url + "join/" + inv.Code + "/Bedrock-Join.exe");
                string du, dc;
                that(FleetJoin.ReadTrailer(dl, out du, out dc) && dc == inv.Code && du.StartsWith("http://127.0.0.1:" + port),
                     "downloaded installer carries this console's address and the code");
                that(Same(FleetJoin.StripTrailer(dl), prog), "downloaded installer is the console's own program underneath");

                string err;
                FleetSettings s = FleetJoin.Redeem(du, dc, out err);
                that(s != null && s.Token == "selftest-token", "PC redeems the link and receives the enrolment token" + (err != null ? " (" + err + ")" : ""));
                if (s == null) return failed;
                FleetPc joinedPc = srv.Find(s.PcId);
                that(joinedPc != null && joinedPc.Group == "Lab 2" && joinedPc.Site == "North campus", "PC lands in the link's class and site");
                FleetSettings again = FleetJoin.Redeem(du, dc, out err);
                that(again == null && err != null && err.Contains("1 PC"), "a 1-PC link refuses a second PC (" + err + ")");
                that(srv.Invites()[0].Uses == 1, "the link counts its use");

                // 2) a real agent loop with held polls
                s.PcName = "SELFTEST-PC"; s.VncPassword = "pw123456";
                loop = new AgentLoop(s, delegate(string l) { log("        agent: " + l); });
                loop.Preview.IntervalMs = 400;
                int framesWithoutBanner = 0, frames = 0;
                loop.Preview.TestGrab = delegate
                {
                    frames++;
                    if (!loop.Banner.Showing) framesWithoutBanner++;
                    using (Bitmap b = new Bitmap(320, 180))
                    {
                        using (Graphics g = Graphics.FromImage(b)) g.Clear(Color.SteelBlue);
                        return PreviewPump.Jpeg(b, 320, 60L);
                    }
                };
                // The real banner where this machine has a desktop for it; otherwise the refusal path is what we check.
                loop.Register();
                AgentLoop lp = loop;
                Thread t = new Thread(delegate() { lp.RunForever(delegate { return !stop; }); });
                t.IsBackground = true;
                t.Start();
                that(WaitFor(delegate { FleetPc p = srv.Find(s.PcId); return p != null && p.AgentVersion == AgentLoop.Version && p.Online; }, 5000),
                     "agent checks in (version " + AgentLoop.Version + ")");

                // held poll: an old-style (non-waiting) poll answers at once
                Stopwatch sw = Stopwatch.StartNew();
                string quick = Http("POST", url + "api/poll", "token=selftest-token&id=legacy-pc&name=OLD");
                that(sw.ElapsedMilliseconds < 2000 && quick.Contains("VIEW=0"), "an older agent's poll is answered at once (" + sw.ElapsedMilliseconds + " ms)");

                Thread.Sleep(600);   // let the agent park on a held poll
                FleetJob job = new FleetJob { Kind = FleetJobKind.Command, Image = "cmd.exe", Gate = FleetGate.At, WhenUtc = DateTime.UtcNow.AddDays(30) };
                sw = Stopwatch.StartNew();
                srv.QueueJob(s.PcId, job);
                bool got = WaitFor(delegate { FleetPc p = srv.Find(s.PcId); return p.Running != null && p.Running.Id == job.Id; }, 3000);
                that(got, "a queued job reaches the agent through the held poll (" + sw.ElapsedMilliseconds + " ms, not the 30 s check-in)");

                // 3) the preview
                Thread.Sleep(600);
                sw = Stopwatch.StartNew();
                srv.SetPreview(s.PcId, true);
                DateTime at;
                bool frame = WaitFor(delegate { return srv.FrameOf(s.PcId, out at) != null; }, 15000);
                long firstFrameMs = sw.ElapsedMilliseconds;
                FleetPc pc = srv.Find(s.PcId);
                if (frame)
                {
                    that(true, "first preview frame arrives " + firstFrameMs + " ms after the console asks");
                    that(framesWithoutBanner == 0, "every frame was grabbed while the banner was up (" + frames + " frames, " + framesWithoutBanner + " without)");
                    that(loop.Banner.Showing, "the 'being viewed' banner is showing on the PC during the preview");
                    byte[] f1 = srv.FrameOf(s.PcId, out at);
                    that(FleetServer.IsJpeg(f1), "the frame is a JPEG (" + f1.Length + " bytes)");
                    that(WaitFor(delegate { return srv.Find(s.PcId).Previewing; }, 3000), "console sees the PC as previewing");
                }
                else
                {
                    // No desktop for the banner on this machine: then the agent must refuse and send nothing.
                    bool refused = WaitFor(delegate { return srv.Find(s.PcId).PreviewNote.Length > 0; }, 8000);
                    that(refused && frames == 0, "no desktop for the banner here -> the agent refuses the preview and sends no frame (" +
                                                 srv.Find(s.PcId).PreviewNote + ")");
                }

                // a frame posted without the banner flag is dropped
                srv.SetPreview("legacy-pc", true);
                HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url + "api/shot?token=selftest-token&id=legacy-pc&banner=0");
                r.Method = "POST"; r.ContentType = "image/jpeg";
                byte[] jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
                r.ContentLength = jpg.Length;
                using (Stream o = r.GetRequestStream()) o.Write(jpg, 0, jpg.Length);
                using (WebResponse resp = r.GetResponse()) { }
                that(srv.FrameOf("legacy-pc", out at) == null, "a frame sent without the banner is thrown away by the console");
                srv.SetPreview("legacy-pc", false);
                HttpWebRequest r2 = (HttpWebRequest)WebRequest.Create(url + "api/shot?token=wrong&id=" + Uri.EscapeDataString(s.PcId) + "&banner=1");
                r2.Method = "POST"; r2.ContentType = "image/jpeg"; r2.ContentLength = jpg.Length;
                using (Stream o = r2.GetRequestStream()) o.Write(jpg, 0, jpg.Length);
                string bad; using (WebResponse resp = r2.GetResponse()) using (StreamReader rd = new StreamReader(resp.GetResponseStream())) bad = rd.ReadToEnd();
                that(bad.StartsWith("ERR"), "a frame with the wrong token is refused");

                // 4) stop
                if (frame)
                {
                    srv.SetPreview(s.PcId, false);
                    that(srv.FrameOf(s.PcId, out at) == null, "stopping the preview clears the last frame from the console's memory");
                    that(WaitFor(delegate { return !loop.Preview.Active && !loop.Preview.Running; }, 6000), "the agent stops sending when the console stops");
                    that(WaitFor(delegate { return !loop.Banner.Showing; }, 3000), "the banner comes down when the preview ends");
                    int before = frames;
                    Thread.Sleep(1500);
                    that(frames == before, "no frames are grabbed after the preview ends");
                }

                // 5) previews stop on their own after the time limit
                srv.PreviewMaxMinutes = 0;   // (0 = no limit) - then flip to a tiny limit via PreviewSince
                srv.SetPreview(s.PcId, true);
                srv.PreviewMaxMinutes = 5;
                FleetPc pp = srv.Find(s.PcId);
                pp.PreviewSince = DateTime.UtcNow.AddMinutes(-6);
                that(WaitFor(delegate { return !srv.Find(s.PcId).PreviewWanted; }, 8000), "a preview left open stops by itself after " + srv.PreviewMaxMinutes + " min");
                that(WaitFor(delegate { return !loop.Banner.Showing; }, 8000), "... and the banner comes down with it");
            }
            finally
            {
                stop = true;
                if (loop != null) try { loop.Shutdown(); } catch (Exception) { }
                srv.Stop();
            }
            return failed;
        }
    }
}
