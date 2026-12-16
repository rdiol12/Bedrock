using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Bedrock
{
    // The master console's backend: a small HTTP server the agents register and poll. It keeps a roster of PCs in memory
    // (and on disk, so the list survives a restart), hands each agent at most one job at a time, and tells an agent when
    // its screen is wanted. Everything here is plain text over HTTP on the local network; the enrolment token is the only
    // secret. The matching UI is FleetServerForm.
    // FleetJob, FleetJobKind, FleetJobState and the timing policy live in FleetJobs.cs (shared with the agent).

    internal sealed class FleetPc
    {
        public string Id = "", Name = "", Model = "", Os = "", Ip = "", Mac = "";
        public string Group = "";            // a class/group label the admin assigns (e.g. "Lab 2"); "" = unassigned
        public string Site = "";             // a site / building the admin assigns (e.g. "North campus"); "" = none
        public int AgentVersion;             // 0 = an agent from before previews (PR #56/#57); 2 = previews + install links

        // Live screen preview (the console's "thumbnail" of this PC). Only ever while the admin has the PC open in the
        // console, and the agent only sends a frame while its "being viewed" banner is up on the PC. Never stored on disk.
        public bool PreviewWanted;
        public DateTime PreviewSince = DateTime.MinValue;
        public bool Previewing;              // the agent says it is sending frames (and its banner is showing)
        public string PreviewNote = "";      // why there is no preview (old agent, no desktop to show the banner on, ...)
        public byte[] Frame;                 // the latest JPEG, in memory only; cleared when the preview stops
        public DateTime FrameAt = DateTime.MinValue;
        public bool Pe;
        public bool VncReady;
        public int VncPort = Fleet.VncPort;
        public string VncPassword = "";
        public DateTime FirstSeen = DateTime.UtcNow;
        public DateTime Seen = DateTime.UtcNow;
        public bool ViewWanted;
        // Every job this PC has been given, oldest first: queued, the one running now, and the finished ones (kept as a
        // short history so the console can show pending / applied / failed with their times).
        public readonly List<FleetJob> Jobs = new List<FleetJob>();
        public FleetJob Running;             // the job the agent currently holds (waiting or running); null when none
        public string LastJobResult = "";

        public bool Online { get { return (DateTime.UtcNow - Seen).TotalSeconds < PcTimeoutSeconds; } }

        // The agent polls every ~30 s, so give it a generous grace before we call it offline.
        public const int PcTimeoutSeconds = 80;

        public int Pending { get { return Jobs.FindAll(delegate(FleetJob j) { return j.State == FleetJobState.Queued; }).Count; } }

        public string Status
        {
            get
            {
                if (!Online) return "Offline";
                string s = Pe ? "Online (rescue USB)" : "Online";
                if (Running != null)
                {
                    if (Running.State == FleetJobState.Running) s += " - running a job";
                    else if (Running.State == FleetJobState.RebootPending) s += " - reboot pending";
                    else if (Running.State == FleetJobState.Waiting) s += " - job waiting (" + Running.TimingText() + ")";
                    else s += " - job queued";
                }
                else if (Pending > 0) s += " - " + Pending + " pending";
                else if (ViewWanted) s += " - screen open";
                else if (PreviewWanted) s += " - preview open";
                return s;
            }
        }
    }

    internal sealed class FleetServer
    {
        private HttpListener listener;
        private Thread loop;
        private volatile bool running;
        private readonly object gate = new object();
        private readonly Dictionary<string, FleetPc> pcs = new Dictionary<string, FleetPc>(StringComparer.OrdinalIgnoreCase);
        private readonly List<FleetInvite> invites = new List<FleetInvite>();

        // The program the /join download hands out (this exe, with the console address + code appended). Overridable for tests.
        public string ExeSource = null;
        // Where roster / install links are kept. Tests point it at a temp folder.
        public string DataFolder = null;
        private string Data { get { return DataFolder ?? DataDir; } }

        // How long a long-poll from an agent may be held open waiting for something to tell it (a screen request, a job).
        // Held polls are what make "View screen" / previews start in a second instead of on the next 30 s check-in.
        public int HoldSeconds = 25;
        // A preview stops by itself after this long, so a console left open on one PC does not keep a banner up all day.
        public int PreviewMaxMinutes = 5;

        public string Token = "";
        public int Port = Fleet.DefaultPort;
        public event Action Changed;          // raised (on a worker thread) when the roster changes
        public event Action<string> Log;

        public static string DataDir
        {
            get
            {
                string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                return Path.Combine(Path.Combine(pd, "Bedrock"), "fleet-server");
            }
        }

        public bool Running { get { return running; } }

        public List<FleetPc> Roster()
        {
            lock (gate)
            {
                List<FleetPc> l = new List<FleetPc>(pcs.Values);
                l.Sort(delegate(FleetPc a, FleetPc b)
                {
                    int c = (b.Online ? 1 : 0) - (a.Online ? 1 : 0);
                    return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                return l;
            }
        }

        public FleetPc Find(string id)
        {
            lock (gate) { FleetPc p; return pcs.TryGetValue(id, out p) ? p : null; }
        }

        public void Start()
        {
            if (running) return;
            LoadRoster();
            LoadInvites();
            listener = new HttpListener();
            listener.Prefixes.Add("http://+:" + Port + "/");
            try { listener.Start(); }
            catch (HttpListenerException)
            {
                // Falling back to a single-host prefix avoids needing an URL-ACL / admin reservation in some setups.
                listener = new HttpListener();
                listener.Prefixes.Add("http://localhost:" + Port + "/");
                listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
                listener.Start();
            }
            running = true;
            loop = new Thread(Serve) { IsBackground = true };
            loop.Start();
            Say("Console listening on port " + Port + ". Enrolment token: " + Token);
        }

        public void Stop()
        {
            running = false;
            lock (gate) Monitor.PulseAll(gate);   // release held polls
            try { if (listener != null) listener.Stop(); } catch (Exception) { }
            try { if (listener != null) listener.Close(); } catch (Exception) { }
            SaveRoster();
        }

        private void Serve()
        {
            while (running)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch (Exception) { if (!running) break; else continue; }
                // One short-lived thread per request: agent polls are held open for up to HoldSeconds, which would starve
                // the thread pool with a lab full of PCs. Idle threads waiting on a monitor cost next to nothing.
                Thread t = new Thread(delegate() { try { Handle(ctx); } catch (Exception) { } });
                t.IsBackground = true;
                t.Start();
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            string path = ctx.Request.Url.AbsolutePath.ToLowerInvariant();
            if (path == "/api/shot") { Respond(ctx, Shot(ctx), "text/plain"); return; }
            if (path.StartsWith("/join/")) { JoinPage(ctx); return; }
            string body = "";
            try { using (StreamReader r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = r.ReadToEnd(); }
            catch (Exception) { }
            Dictionary<string, string> f = Fleet.ParseForm(body);
            string reply;

            if (path == "/api/register") reply = Register(f, ctx);
            else if (path == "/api/poll") reply = Poll(f, ctx);
            else if (path == "/api/join") reply = Join(f, ctx);
            else if (path == "/" || path == "/status") reply = StatusPage();
            else { ctx.Response.StatusCode = 404; reply = "not found"; }

            byte[] bytes = Encoding.UTF8.GetBytes(reply);
            ctx.Response.ContentType = path == "/" || path == "/status" ? "text/plain; charset=utf-8" : "text/plain";
            ctx.Response.ContentLength64 = bytes.Length;
            try { ctx.Response.OutputStream.Write(bytes, 0, bytes.Length); } catch (Exception) { }
            try { ctx.Response.OutputStream.Close(); } catch (Exception) { }
        }

        private static void Respond(HttpListenerContext ctx, string text, string type)
        {
            Respond(ctx, Encoding.UTF8.GetBytes(text ?? ""), type, null);
        }

        private static void Respond(HttpListenerContext ctx, byte[] bytes, string type, string fileName)
        {
            try
            {
                ctx.Response.ContentType = type;
                if (fileName != null) ctx.Response.AddHeader("Content-Disposition", "attachment; filename=\"" + fileName + "\"");
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception) { }
            try { ctx.Response.OutputStream.Close(); } catch (Exception) { }
        }

        private bool BadToken(Dictionary<string, string> f)
        {
            return !string.IsNullOrEmpty(Token) && Fleet.Get(f, "token") != Token;
        }

        private string Register(Dictionary<string, string> f, HttpListenerContext ctx)
        {
            if (BadToken(f)) return "ERR bad token";
            string id = Fleet.Get(f, "id");
            if (id.Length == 0) return "ERR no id";
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(id, out p)) { p = new FleetPc { Id = id }; pcs[id] = p; }
                p.Name = Or(Fleet.Get(f, "name"), p.Name);
                p.Model = Or(Fleet.Get(f, "model"), p.Model);
                p.Os = Or(Fleet.Get(f, "os"), p.Os);
                p.Pe = Fleet.Get(f, "pe") == "1";
                p.VncPassword = Or(Fleet.Get(f, "vncpw"), p.VncPassword);
                p.Ip = ClientIp(f, ctx);
                p.Mac = Or(Fleet.Get(f, "mac"), p.Mac);
                p.AgentVersion = AgentVer(f);
                p.Seen = DateTime.UtcNow;
            }
            SaveRoster();
            Raise();
            return "OK";
        }

        private string Poll(Dictionary<string, string> f, HttpListenerContext ctx)
        {
            if (BadToken(f)) return "ERR bad token";
            string id = Fleet.Get(f, "id");
            if (id.Length == 0) return "ERR no id";
            StringBuilder reply = new StringBuilder();
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(id, out p)) { p = new FleetPc { Id = id }; pcs[id] = p; }
                p.Name = Or(Fleet.Get(f, "name"), p.Name);
                p.Pe = Fleet.Get(f, "pe") == "1";
                p.VncReady = Fleet.Get(f, "vnc") == "1";
                p.VncPassword = Or(Fleet.Get(f, "vncpw"), p.VncPassword);
                p.Ip = ClientIp(f, ctx);
                p.Mac = Or(Fleet.Get(f, "mac"), p.Mac);
                p.AgentVersion = AgentVer(f);
                p.Seen = DateTime.UtcNow;
                p.Previewing = Fleet.Get(f, "prev") == "1";
                string pn = Fleet.Get(f, "prevnote");
                if (pn.Length > 0) p.PreviewNote = pn;
                ExpirePreview(p);

                // Live state the agent reports every poll while it holds a job: "id|state|note".
                string st = Fleet.Get(f, "jobst");
                if (st.Length > 0 && p.Running != null)
                {
                    string[] sp = st.Split(new char[] { '|' }, 3);
                    if (sp.Length >= 2 && sp[0] == p.Running.Id)
                    {
                        string newState = sp[1];
                        p.Running.WaitReason = sp.Length >= 3 ? sp[2] : "";
                        if (newState == FleetJobState.Running && p.Running.Started == null) p.Running.Started = DateTime.UtcNow;
                        if (p.Running.State != newState) Say(p.Name + ": " + JobLabel(p.Running) + " - " + StateText(newState) +
                                                             (p.Running.WaitReason.Length > 0 ? " (" + p.Running.WaitReason + ")" : ""));
                        p.Running.State = newState;
                    }
                }

                // A finished job coming back from the agent: "id|ok/fail|result".
                string done = Fleet.Get(f, "jobdone");
                if (done.Length > 0 && p.Running != null)
                {
                    string[] parts = done.Split(new char[] { '|' }, 3);
                    if (parts.Length >= 1 && parts[0] == p.Running.Id)
                    {
                        p.Running.State = parts.Length >= 2 && parts[1] == "ok" ? FleetJobState.Done : FleetJobState.Failed;
                        p.Running.Result = parts.Length >= 3 ? parts[2] : "";
                        p.Running.Finished = DateTime.UtcNow;
                        p.LastJobResult = (p.Running.State == FleetJobState.Done ? "OK" : "Failed") + ": " +
                                          JobLabel(p.Running) + (p.Running.Result.Length > 0 ? " - " + p.Running.Result : "");
                        Say(p.Name + ": " + p.LastJobResult);
                        p.Running = null;
                    }
                }

                // A held poll ("wait=1", newer agents with nothing to report): sleep on the monitor until there is something
                // to say to this PC - a screen / preview request, a job - or HoldSeconds pass. Monitor.Wait releases the
                // lock while it waits, so the console and other agents carry on.
                if (Fleet.Get(f, "wait") == "1" && done.Length == 0)
                {
                    DateTime until = DateTime.UtcNow.AddSeconds(HoldSeconds);
                    bool agentView = Fleet.Get(f, "vnc") == "1", agentPrev = p.Previewing;
                    string working0 = Fleet.Get(f, "working");
                    while (running && pcs.ContainsKey(id) && !HasNews(p, agentView, agentPrev, working0))
                    {
                        TimeSpan left = until - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero) break;
                        Monitor.Wait(gate, left);
                    }
                    p.Seen = DateTime.UtcNow;
                    ExpirePreview(p);
                }

                reply.Append("LP=1\n");   // this console holds polls: the agent may poll again straight away
                reply.Append("VIEW=").Append(p.ViewWanted ? "1" : "0").Append("\n");
                reply.Append("PREVIEW=").Append(p.PreviewWanted ? "1" : "0").Append("\n");

                // Hand out one job at a time. A gated job can sit "waiting" on the agent for a long time, so the console
                // keeps it as Running until the agent reports it done.
                if (p.Running == null)
                {
                    FleetJob j = p.Jobs.Find(delegate(FleetJob x) { return x.State == FleetJobState.Queued; });
                    if (j != null)
                    {
                        j.State = FleetJobState.Waiting;
                        j.Dispatched = true;
                        p.Running = j;
                        Say(p.Name + ": pushing " + JobLabel(j) + " (" + j.TimingText() + ")");
                    }
                }

                // Send (or re-send) the current job. Re-sending covers an agent that restarted and no longer has it:
                // it reports "working=<id>" for the job it holds, so if that is not ours we hand it out again.
                if (p.Running != null)
                {
                    string working = Fleet.Get(f, "working");
                    bool agentHasIt = working == p.Running.Id;
                    bool justFinished = done.Length > 0;   // do not immediately re-send a job we just completed
                    if (!agentHasIt && !justFinished)
                        reply.Append("JOB=").Append(p.Running.Id).Append('|').Append(p.Running.Kind).Append('|')
                             .Append(Fleet.Enc(p.Running.Image)).Append('|').Append(Fleet.Enc(p.Running.ToArgs())).Append("\n");
                }
            }
            Raise();
            reply.Append("OK");
            return reply.ToString();
        }

        // Is there anything the agent does not know yet? (A changed screen / preview wish, or a job to hand it.)
        private static bool HasNews(FleetPc p, bool agentView, bool agentPrev, string working)
        {
            if (p.ViewWanted != agentView) return true;
            if (p.PreviewWanted != agentPrev) return true;
            if (p.Running == null) return p.Jobs.Exists(delegate(FleetJob x) { return x.State == FleetJobState.Queued; });
            return working != p.Running.Id;
        }

        private static int AgentVer(Dictionary<string, string> f)
        {
            int v; return int.TryParse(Fleet.Get(f, "ver"), out v) ? v : 0;
        }

        private void ExpirePreview(FleetPc p)
        {
            if (p.PreviewWanted && PreviewMaxMinutes > 0 && (DateTime.UtcNow - p.PreviewSince).TotalMinutes >= PreviewMaxMinutes)
            {
                p.PreviewWanted = false; p.Frame = null;
                p.PreviewNote = "Preview paused after " + PreviewMaxMinutes + " min - click the PC again to resume.";
                Say(p.Name + ": preview stopped after " + PreviewMaxMinutes + " minutes.");
            }
        }

        // POST /api/shot?token=..&id=..&banner=1 with a JPEG body: one preview frame. Accepted only while the console wants
        // a preview of that PC AND the agent says its banner is on screen; otherwise dropped. Reply "PREVIEW=1" / "PREVIEW=0".
        private string Shot(HttpListenerContext ctx)
        {
            System.Collections.Specialized.NameValueCollection q = ctx.Request.QueryString;
            if (!string.IsNullOrEmpty(Token) && q["token"] != Token) return "ERR bad token";
            string id = q["id"] ?? "";
            byte[] img;
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[65536];
                int n, total = 0;
                Stream s = ctx.Request.InputStream;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > 4 * 1024 * 1024) return "ERR too big";
                    ms.Write(buf, 0, n);
                }
                img = ms.ToArray();
            }
            bool keep;
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(id, out p)) return "PREVIEW=0";
                p.Seen = DateTime.UtcNow;
                ExpirePreview(p);
                keep = p.PreviewWanted;
                if (keep && q["banner"] == "1" && IsJpeg(img))
                {
                    p.Frame = img; p.FrameAt = DateTime.UtcNow; p.Previewing = true; p.PreviewNote = "";
                }
            }
            Raise();
            return "PREVIEW=" + (keep ? "1" : "0");
        }

        internal static bool IsJpeg(byte[] b) { return b != null && b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8; }

        // ---- install links ----

        // POST /api/join code=..&id=..&name=..: a PC redeeming an install link. Hands back the enrolment token and puts the
        // PC on the roster in the link's class and site.
        private string Join(Dictionary<string, string> f, HttpListenerContext ctx)
        {
            string code = Fleet.Get(f, "code"), id = Fleet.Get(f, "id");
            if (id.Length == 0) return "ERR the PC did not send an id";
            FleetInvite inv;
            lock (gate)
            {
                inv = invites.Find(delegate(FleetInvite i) { return i.Code == code; });
                string why;
                if (inv == null) return "ERR this install link is not known to the console";
                if (!inv.Usable(DateTime.UtcNow, out why)) return "ERR " + why;
                inv.Uses++;
                FleetPc p;
                if (!pcs.TryGetValue(id, out p)) { p = new FleetPc { Id = id }; pcs[id] = p; }
                p.Name = Or(Fleet.Get(f, "name"), p.Name);
                p.Model = Or(Fleet.Get(f, "model"), p.Model);
                p.Os = Or(Fleet.Get(f, "os"), p.Os);
                p.Mac = Or(Fleet.Get(f, "mac"), p.Mac);
                p.Ip = ClientIp(f, ctx);
                if (inv.Group.Length > 0) p.Group = inv.Group;
                if (inv.Site.Length > 0) p.Site = inv.Site;
                p.Seen = DateTime.UtcNow;
                Say((p.Name.Length > 0 ? p.Name : id) + " joined with install link " + code +
                    (inv.Group.Length > 0 ? " (class " + inv.Group + ")" : "") + ".");
            }
            SaveRoster(); SaveInvites(); Raise();
            return "OK\ntoken=" + Fleet.Enc(Token) + "\nid=" + Fleet.Enc(id) + "\n";
        }

        // GET /join/<code>: the page a PC opens from the link. GET /join/<code>/Bedrock-Join.exe: the program to run.
        private void JoinPage(HttpListenerContext ctx)
        {
            string[] parts = ctx.Request.Url.AbsolutePath.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            string code = parts.Length >= 2 ? Fleet.Dec(parts[1]) : "";
            FleetInvite inv;
            string why = null;
            lock (gate)
            {
                inv = invites.Find(delegate(FleetInvite i) { return i.Code == code; });
                if (inv == null) why = "This install link is not known to the console.";
                else if (!inv.Usable(DateTime.UtcNow, out why)) why = char.ToUpperInvariant(why[0]) + why.Substring(1) + ".";
            }
            string self = "http://" + ctx.Request.Url.Host + ":" + ctx.Request.Url.Port + "/";
            if (parts.Length >= 3 && why == null)
            {
                byte[] exe;
                try { exe = File.ReadAllBytes(ExeSource ?? Application.ExecutablePath); }
                catch (Exception ex) { Respond(ctx, "Could not read the program: " + ex.Message, "text/plain"); return; }
                Respond(ctx, FleetJoin.WithTrailer(exe, self, code), "application/octet-stream", "Bedrock-Join.exe");
                Say("Install link " + code + ": installer downloaded by " + SafeRemote(ctx) + ".");
                return;
            }
            Respond(ctx, JoinHtml(inv, code, self, why), "text/html; charset=utf-8");
        }

        private static string SafeRemote(HttpListenerContext ctx) { try { return ctx.Request.RemoteEndPoint.Address.ToString(); } catch (Exception) { return "a PC"; } }

        private static string H(string s) { return System.Security.SecurityElement.Escape(s ?? "") ?? ""; }

        internal static string JoinHtml(FleetInvite inv, string code, string self, string why)
        {
            StringBuilder b = new StringBuilder();
            b.Append("<!DOCTYPE html><html><head><meta charset='utf-8'><meta name='viewport' content='width=device-width'>")
             .Append("<title>Add this PC - Bedrock</title><style>")
             .Append("body{font-family:'Segoe UI',system-ui,sans-serif;background:#f3f3f3;color:#1a1a1a;margin:0;padding:40px 16px}")
             .Append(".c{max-width:560px;margin:auto;background:#fff;border:1px solid #e5e5e5;border-radius:8px;padding:28px 32px}")
             .Append("h1{font-size:22px;font-weight:600;margin:0 0 6px}p{color:#5c5c5c;line-height:1.45}")
             .Append(".b{display:inline-block;background:#005fb8;color:#fff;text-decoration:none;padding:9px 20px;border-radius:4px;font-weight:600}")
             .Append("code{background:#f3f3f3;padding:2px 6px;border-radius:4px;font-size:13px;word-break:break-all}")
             .Append(".chip{display:inline-block;background:#e8f1fa;color:#005fb8;border-radius:10px;padding:2px 10px;font-size:13px;margin-right:6px}")
             .Append("ul{color:#5c5c5c;padding-left:20px;line-height:1.5}</style></head><body><div class='c'>");
            if (why != null)
            {
                b.Append("<h1>This link can't add a PC</h1><p>").Append(H(why)).Append(" Ask whoever manages these PCs for a new install link.</p>");
            }
            else
            {
                b.Append("<h1>Add this PC to the managed fleet</h1>");
                if (inv.Group.Length > 0 || inv.Site.Length > 0)
                {
                    b.Append("<p>");
                    if (inv.Site.Length > 0) b.Append("<span class='chip'>Site: ").Append(H(inv.Site)).Append("</span>");
                    if (inv.Group.Length > 0) b.Append("<span class='chip'>Class: ").Append(H(inv.Group)).Append("</span>");
                    b.Append("</p>");
                }
                b.Append("<p>Download and run the installer on the PC you want to add. It asks before it changes anything, and ")
                 .Append("needs administrator rights.</p><p><a class='b' href='/join/").Append(H(Uri.EscapeDataString(code)))
                 .Append("/Bedrock-Join.exe'>Download the installer</a></p>")
                 .Append("<p>What the PC gets:</p><ul><li>The Bedrock agent, running as <b>Bedrock.exe</b> - always listed in Task Manager.</li>")
                 .Append("<li>A red banner on screen whenever its screen is previewed or viewed from the console.</li>")
                 .Append("<li>Installs and image deploys pushed from the console, run quietly in the background.</li>")
                 .Append("<li>A full uninstall at any time (tray menu, or Bedrock &gt; This PC: managed fleet).</li></ul>")
                 .Append("<p>Scripted install (run as administrator):<br><code>Bedrock.exe /join ").Append(H(self)).Append(' ').Append(H(code)).Append("</code></p>");
            }
            b.Append("</div></body></html>");
            return b.ToString();
        }

        public FleetInvite CreateInvite(string group, string site, TimeSpan? lifetime, int maxUses, string note, string by)
        {
            FleetInvite i = new FleetInvite { Group = (group ?? "").Trim(), Site = (site ?? "").Trim(), MaxUses = Math.Max(0, maxUses),
                                              Note = note ?? "", CreatedBy = by ?? "" };
            if (lifetime.HasValue) i.ExpiresUtc = DateTime.UtcNow + lifetime.Value;
            lock (gate) invites.Add(i);
            SaveInvites();
            Raise();
            return i;
        }

        public List<FleetInvite> Invites() { lock (gate) return new List<FleetInvite>(invites); }

        public void RevokeInvite(string code)
        {
            lock (gate) foreach (FleetInvite i in invites) if (i.Code == code) i.Revoked = true;
            SaveInvites();
            Raise();
        }

        private void SaveInvites()
        {
            try
            {
                Directory.CreateDirectory(Data);
                StringBuilder sb = new StringBuilder();
                lock (gate)
                {
                    // Keep the list tidy: drop links that are dead and more than 30 days old.
                    invites.RemoveAll(delegate(FleetInvite i) { string w; return !i.Usable(DateTime.UtcNow, out w) && (DateTime.UtcNow - i.CreatedUtc).TotalDays > 30; });
                    foreach (FleetInvite i in invites) sb.Append(i.ToLine()).Append('\n');
                }
                File.WriteAllText(Path.Combine(Data, "invites.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        private void LoadInvites()
        {
            try
            {
                string f = Path.Combine(Data, "invites.txt");
                if (!File.Exists(f)) return;
                lock (gate)
                {
                    invites.Clear();
                    foreach (string line in File.ReadAllLines(f)) { FleetInvite i = FleetInvite.FromLine(line); if (i != null) invites.Add(i); }
                }
            }
            catch (Exception) { }
        }

        private static string ClientIp(Dictionary<string, string> f, HttpListenerContext ctx)
        {
            // The agent reports the LAN IP it wants the screen opened on; fall back to the socket's remote address.
            string ips = Fleet.Get(f, "ips");
            if (ips.Length > 0) { string first = ips.Split(',')[0].Trim(); if (first.Length > 0) return first; }
            try { return ctx.Request.RemoteEndPoint.Address.ToString(); } catch (Exception) { return ""; }
        }

        private static string Or(string v, string fallback) { return string.IsNullOrEmpty(v) ? fallback : v; }

        // ---- operator actions (called from the console UI) ----
        public void QueueDeploy(string pcId, string image, string args)
        {
            FleetJob j = new FleetJob { Kind = FleetJobKind.Deploy, Image = image };
            Dictionary<string, string> a = FleetJob.ParseArgs(args);
            j.Disk = a.ContainsKey("disk") ? a["disk"] : "0";
            j.Wim = a.ContainsKey("wim") && a["wim"] == "1";
            j.Legacy = a.ContainsKey("legacy") && a["legacy"] == "1";
            j.Index = a.ContainsKey("index") ? a["index"] : "1";
            QueueJob(pcId, j);
        }

        // Queues any job (deploy / install / command, with its timing and reboot policy) to a PC.
        public void QueueJob(string pcId, FleetJob j)
        {
            if (j == null) return;
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(pcId, out p)) return;
                j.State = FleetJobState.Queued;
                p.Jobs.Add(j);
                if (p.Jobs.Count > 60) p.Jobs.RemoveRange(0, p.Jobs.Count - 60);   // keep the history bounded
                Monitor.PulseAll(gate);   // wake that PC's held poll so the job goes out now
            }
            Raise();
        }

        // A short human label for a job, for the log and the list.
        internal static string JobLabel(FleetJob j)
        {
            if (j.Title.Length > 0) return j.Title;
            string file = "";
            string img = j.Image ?? "";
            file = img.Substring(img.LastIndexOfAny(new char[] { '\\', '/' }) + 1);   // a UNC path's file name on any OS
            if (j.Kind == FleetJobKind.Deploy) return "deploy " + file;
            if (j.Kind == FleetJobKind.Install) return "install " + file;
            if (j.Kind == FleetJobKind.PeBoot) return "boot to rescue PE";
            return "run " + file;
        }

        internal static string StateText(string state)
        {
            switch (state)
            {
                case FleetJobState.Queued: return "queued";
                case FleetJobState.Waiting: return "waiting";
                case FleetJobState.Running: return "running";
                case FleetJobState.RebootPending: return "reboot pending";
                case FleetJobState.Done: return "done";
                case FleetJobState.Failed: return "failed";
                default: return state;
            }
        }

        public void SetView(string pcId, bool on)
        {
            lock (gate) { FleetPc p; if (pcs.TryGetValue(pcId, out p)) p.ViewWanted = on; Monitor.PulseAll(gate); }
            Raise();
        }

        // Starts / stops the live preview of one PC (what the console shows when you click its tile). The agent puts its
        // "being viewed" banner up before it sends a single frame; stopping clears the last frame from memory.
        public void SetPreview(string pcId, bool on)
        {
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(pcId, out p)) return;
                if (on && !p.PreviewWanted) { p.PreviewSince = DateTime.UtcNow; p.PreviewNote = ""; }
                p.PreviewWanted = on;
                if (!on) { p.Frame = null; p.FrameAt = DateTime.MinValue; }
                Monitor.PulseAll(gate);
            }
            Raise();
        }

        // The latest preview frame of a PC (JPEG bytes) and when it arrived; null when there is none.
        public byte[] FrameOf(string pcId, out DateTime at)
        {
            at = DateTime.MinValue;
            lock (gate) { FleetPc p; if (!pcs.TryGetValue(pcId, out p) || p.Frame == null) return null; at = p.FrameAt; return p.Frame; }
        }

        public void SetSite(string pcId, string site)
        {
            lock (gate) { FleetPc p; if (pcs.TryGetValue(pcId, out p)) p.Site = (site ?? "").Trim(); }
            SaveRoster();
            Raise();
        }

        public List<string> Sites()
        {
            List<string> l = new List<string>();
            lock (gate)
            {
                foreach (FleetPc p in pcs.Values) if (p.Site.Length > 0 && !l.Contains(p.Site)) l.Add(p.Site);
                foreach (FleetInvite i in invites) if (i.Site.Length > 0 && !l.Contains(i.Site)) l.Add(i.Site);
            }
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        public void Remove(string pcId)
        {
            lock (gate) { pcs.Remove(pcId); Monitor.PulseAll(gate); }
            SaveRoster();
            Raise();
        }

        // A snapshot of a PC's jobs, newest first, for the Jobs window.
        public List<FleetJob> JobsOf(string pcId)
        {
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(pcId, out p)) return new List<FleetJob>();
                List<FleetJob> l = new List<FleetJob>(p.Jobs);
                l.Reverse();
                return l;
            }
        }

        // Cancels a job that has not started yet (still queued). A running or finished job is left alone.
        public bool CancelJob(string pcId, string jobId)
        {
            bool ok = false;
            lock (gate)
            {
                FleetPc p;
                if (pcs.TryGetValue(pcId, out p))
                {
                    FleetJob j = p.Jobs.Find(delegate(FleetJob x) { return x.Id == jobId && x.State == FleetJobState.Queued; });
                    if (j != null) { p.Jobs.Remove(j); ok = true; Monitor.PulseAll(gate); }
                }
            }
            if (ok) Raise();
            return ok;
        }

        // Sends a Wake-on-LAN packet to a powered-off PC, using the MAC it reported while it was last online. The PC's
        // firmware must have Wake-on-LAN enabled. Returns a short result for the log.
        public string WakePc(string pcId)
        {
            string mac;
            lock (gate) { FleetPc p; mac = pcs.TryGetValue(pcId, out p) ? p.Mac : null; }
            if (string.IsNullOrEmpty(mac)) return "no MAC on record for this PC (it must have checked in at least once)";
            return FleetPeBoot.SendWol(mac);
        }

        // Tags a PC with a class/group label (or clears it with ""). Persisted in the roster.
        public void SetGroup(string pcId, string group)
        {
            lock (gate) { FleetPc p; if (pcs.TryGetValue(pcId, out p)) p.Group = (group ?? "").Trim(); }
            SaveRoster();
            Raise();
        }

        // The distinct class/group labels currently in use, sorted, for the console's "set class" suggestions.
        public List<string> Groups()
        {
            List<string> l = new List<string>();
            lock (gate)
                foreach (FleetPc p in pcs.Values)
                    if (p.Group.Length > 0 && !l.Contains(p.Group)) l.Add(p.Group);
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        private void Raise() { Action h = Changed; if (h != null) try { h(); } catch (Exception) { } }
        private void Say(string s) { Action<string> h = Log; if (h != null) try { h(s); } catch (Exception) { } }

        // ---- persistence (roster.txt: one PC per line, so the console remembers enrolled PCs between runs) ----
        // Self-test: read the roster and install links from DataFolder without binding a port.
        internal void LoadForTest() { LoadRoster(); LoadInvites(); }

        private void SaveRoster()
        {
            try
            {
                Directory.CreateDirectory(Data);
                StringBuilder sb = new StringBuilder();
                lock (gate)
                    foreach (FleetPc p in pcs.Values)
                        sb.Append(Fleet.Enc(p.Id)).Append('\t').Append(Fleet.Enc(p.Name)).Append('\t')
                          .Append(Fleet.Enc(p.Model)).Append('\t').Append(Fleet.Enc(p.Os)).Append('\t')
                          .Append(Fleet.Enc(p.Ip)).Append('\t').Append(Fleet.Enc(p.VncPassword)).Append('\t')
                          .Append(p.FirstSeen.ToString("o", CultureInfo.InvariantCulture)).Append('\t')
                          .Append(Fleet.Enc(p.Group)).Append('\t').Append(Fleet.Enc(p.Mac)).Append('\t')
                          .Append(Fleet.Enc(p.Site)).Append("\n");
                File.WriteAllText(Path.Combine(Data, "roster.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        private void LoadRoster()
        {
            try
            {
                string f = Path.Combine(Data, "roster.txt");
                if (!File.Exists(f)) return;
                lock (gate)
                    foreach (string line in File.ReadAllLines(f))
                    {
                        string[] c = line.Split('\t');
                        if (c.Length < 5 || c[0].Length == 0) continue;
                        FleetPc p = new FleetPc { Id = Fleet.Dec(c[0]), Name = Fleet.Dec(c[1]), Model = Fleet.Dec(c[2]),
                                                  Os = Fleet.Dec(c[3]), Ip = Fleet.Dec(c[4]) };
                        if (c.Length >= 6) p.VncPassword = Fleet.Dec(c[5]);
                        DateTime t;
                        if (c.Length >= 7 && DateTime.TryParse(c[6], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) p.FirstSeen = t;
                        if (c.Length >= 8) p.Group = Fleet.Dec(c[7]);
                        if (c.Length >= 9) p.Mac = Fleet.Dec(c[8]);
                        if (c.Length >= 10) p.Site = Fleet.Dec(c[9]);
                        p.Seen = DateTime.MinValue;   // offline until it checks in again
                        pcs[p.Id] = p;
                    }
            }
            catch (Exception) { }
        }

        private string StatusPage()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Bedrock fleet console\n");
            foreach (FleetPc p in Roster())
                sb.Append(p.Name).Append('\t').Append(p.Status).Append('\t').Append(p.Ip).Append('\t').Append(p.Model).Append("\n");
            return sb.ToString();
        }
    }
}
