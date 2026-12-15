using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // The master console's backend: a small HTTP server the agents register and poll. It keeps a roster of PCs in memory
    // (and on disk, so the list survives a restart), hands each agent at most one job at a time, and tells an agent when
    // its screen is wanted. Everything here is plain text over HTTP on the local network; the enrolment token is the only
    // secret. The matching UI is FleetServerForm.
    internal sealed class FleetJob
    {
        public string Id = Guid.NewGuid().ToString("N").Substring(0, 8);
        public string Kind = "deploy";          // "deploy" (apply an image) today
        public string Image = "";               // UNC path or local path the agent can reach
        public string Args = "";                // e.g. "disk=0;wim=1;legacy=0;index=1"
        public string State = "queued";          // queued -> running -> done / failed
        public string Result = "";
        public DateTime Created = DateTime.UtcNow;
        public bool Dispatched;
    }

    internal sealed class FleetPc
    {
        public string Id = "", Name = "", Model = "", Os = "", Ip = "";
        public bool Pe;
        public bool VncReady;
        public int VncPort = Fleet.VncPort;
        public string VncPassword = "";
        public DateTime FirstSeen = DateTime.UtcNow;
        public DateTime Seen = DateTime.UtcNow;
        public bool ViewWanted;
        public readonly Queue<FleetJob> Jobs = new Queue<FleetJob>();
        public FleetJob Running;
        public string LastJobResult = "";

        public bool Online { get { return (DateTime.UtcNow - Seen).TotalSeconds < 35; } }
        public string Status
        {
            get
            {
                if (!Online) return "Offline";
                string s = Pe ? "Online (rescue USB)" : "Online";
                if (Running != null) s += " - deploying";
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
                return Path.Combine(Path.Combine(pd, "DriveCloner"), "fleet-server");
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
                p.Seen = DateTime.UtcNow;

                // Job result coming back from the agent.
                string done = Fleet.Get(f, "jobdone");
                if (done.Length > 0 && p.Running != null)
                {
                    string[] parts = done.Split(new char[] { '|' }, 3);
                    if (parts.Length >= 1 && parts[0] == p.Running.Id)
                    {
                        p.Running.State = parts.Length >= 2 && parts[1] == "ok" ? "done" : "failed";
                        p.Running.Result = parts.Length >= 3 ? parts[2] : "";
                        p.LastJobResult = (p.Running.State == "done" ? "Deployed OK" : "Deploy failed") +
                                          (p.Running.Result.Length > 0 ? ": " + p.Running.Result : "");
                        Say(p.Name + ": " + p.LastJobResult);
                        p.Running = null;
                    }
                }

                reply.Append("VIEW=").Append(p.ViewWanted ? "1" : "0").Append("\n");

                // Hand out one job at a time; mark it running once sent.
                if (p.Running == null && p.Jobs.Count > 0)
                {
                    FleetJob j = p.Jobs.Dequeue();
                    j.State = "running";
                    j.Dispatched = true;
                    p.Running = j;
                    reply.Append("JOB=").Append(j.Id).Append('|').Append(j.Kind).Append('|')
                         .Append(Fleet.Enc(j.Image)).Append('|').Append(Fleet.Enc(j.Args)).Append("\n");
                    Say(p.Name + ": pushing " + j.Kind + " of " + j.Image);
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
            lock (gate)
            {
                FleetPc p;
                if (!pcs.TryGetValue(pcId, out p)) return;
                p.Jobs.Enqueue(new FleetJob { Kind = "deploy", Image = image, Args = args });
            }
            Raise();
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
                          .Append(p.FirstSeen.ToString("o", CultureInfo.InvariantCulture)).Append("\n");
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
                        p.Seen = DateTime.MinValue;   // offline until it checks in again
                        pcs[p.Id] = p;
                    }
            }
            catch (Exception) { }
        }

        private string StatusPage()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("DriveCloner fleet console\n");
            foreach (FleetPc p in Roster())
                sb.Append(p.Name).Append('\t').Append(p.Status).Append('\t').Append(p.Ip).Append('\t').Append(p.Model).Append("\n");
            return sb.ToString();
        }
    }
}
