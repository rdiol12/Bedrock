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
                ThreadPool.QueueUserWorkItem(delegate { try { Handle(ctx); } catch (Exception) { } });
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            string path = ctx.Request.Url.AbsolutePath.ToLowerInvariant();
            string body = "";
            try { using (StreamReader r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = r.ReadToEnd(); }
            catch (Exception) { }
            Dictionary<string, string> f = Fleet.ParseForm(body);
            string reply;

            if (path == "/api/register") reply = Register(f, ctx);
            else if (path == "/api/poll") reply = Poll(f, ctx);
            else if (path == "/" || path == "/status") reply = StatusPage();
            else { ctx.Response.StatusCode = 404; reply = "not found"; }

            byte[] bytes = Encoding.UTF8.GetBytes(reply);
            ctx.Response.ContentType = path == "/" || path == "/status" ? "text/plain; charset=utf-8" : "text/plain";
            ctx.Response.ContentLength64 = bytes.Length;
            try { ctx.Response.OutputStream.Write(bytes, 0, bytes.Length); } catch (Exception) { }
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
                p.Seen = DateTime.UtcNow;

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

                reply.Append("VIEW=").Append(p.ViewWanted ? "1" : "0").Append("\n");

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
            lock (gate) { FleetPc p; if (pcs.TryGetValue(pcId, out p)) p.ViewWanted = on; }
            Raise();
        }

        public void Remove(string pcId)
        {
            lock (gate) pcs.Remove(pcId);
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
                    if (j != null) { p.Jobs.Remove(j); ok = true; }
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
        private void SaveRoster()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                StringBuilder sb = new StringBuilder();
                lock (gate)
                    foreach (FleetPc p in pcs.Values)
                        sb.Append(Fleet.Enc(p.Id)).Append('\t').Append(Fleet.Enc(p.Name)).Append('\t')
                          .Append(Fleet.Enc(p.Model)).Append('\t').Append(Fleet.Enc(p.Os)).Append('\t')
                          .Append(Fleet.Enc(p.Ip)).Append('\t').Append(Fleet.Enc(p.VncPassword)).Append('\t')
                          .Append(p.FirstSeen.ToString("o", CultureInfo.InvariantCulture)).Append('\t')
                          .Append(Fleet.Enc(p.Group)).Append('\t').Append(Fleet.Enc(p.Mac)).Append("\n");
                File.WriteAllText(Path.Combine(DataDir, "roster.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }

        private void LoadRoster()
        {
            try
            {
                string f = Path.Combine(DataDir, "roster.txt");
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
