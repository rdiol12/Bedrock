using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveCloner
{
    // The master console: the window ron runs to see every enrolled PC and control it. It starts the FleetServer, lists
    // the PCs with live status, opens a PC's screen (which makes the red banner appear on that PC), and pushes a
    // deploy / copy-WIM job to a PC. Plain, visible fleet management - no hidden anything.
    internal sealed class FleetServerForm : Form
    {
        public static bool Preview { get; set; }   // screenshots: don't actually bind a port

        private readonly FleetServer server = new FleetServer();
        private readonly ListView list = new ListView();
        private readonly Label lblTitle = new Label(), lblSub = new Label(), lblServer = new Label();
        private readonly Button btnView = new FluentButton(), btnInstall = new FluentButton(), btnDeploy = new FluentButton(),
                               btnCopyWim = new FluentButton(), btnJobs = new FluentButton(), btnRemove = new FluentButton();
        private readonly TextBox log = new TextBox();
        private readonly Timer refresh = new Timer();
        private Font titleFont;

        private readonly Dictionary<string, ViewSession> views = new Dictionary<string, ViewSession>(StringComparer.OrdinalIgnoreCase);

        private sealed class ViewSession { public Process Viewer; public Timer Wait; public string Ip, Pw; }

        public FleetServerForm()
        {
            Text = "Managed PCs - DriveCloner fleet console";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(820, 560);
            MinimumSize = new Size(700, 460);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);


            lblTitle.Text = "Managed PCs"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 600, 30);
            lblSub.Text = "PCs that were enrolled from the backup page. See a PC's screen (it shows a banner there), or push a deploy / copy-WIM job.";
            lblSub.ForeColor = Theme.Sub; lblSub.SetBounds(84, 50, 700, 36);
            lblServer.SetBounds(84, 86, 700, 20); lblServer.ForeColor = Theme.Sub;

            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.SetBounds(20, 120, 780, 300);
            list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            list.Columns.Add("PC", 170);
            list.Columns.Add("Status", 160);
            list.Columns.Add("Address", 130);
            list.Columns.Add("Model", 190);
            list.Columns.Add("Last job", 120);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };

            btnView.Text = "View screen"; ((FluentButton)btnView).Primary = true;
            btnInstall.Text = "Install software...";
            btnDeploy.Text = "Deploy image...";
            btnCopyWim.Text = "Copy WIM...";
            btnJobs.Text = "Jobs...";
            btnRemove.Text = "Remove";
            btnView.Click += delegate { ToggleView(); };
            btnInstall.Click += delegate { PushInstall(); };
            btnDeploy.Click += delegate { PushDeploy(false); };
            btnCopyWim.Click += delegate { PushDeploy(true); };
            btnJobs.Click += delegate { ShowJobs(); };
            btnRemove.Click += delegate { RemoveSelected(); };

            log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical;
            log.SetBounds(20, 472, 780, 76);
            log.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            log.BackColor = Theme.Cur.Card;

            foreach (Button b in new Button[] { btnView, btnInstall, btnDeploy, btnCopyWim, btnJobs, btnRemove }) b.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            LayoutButtons();
            Resize += delegate { LayoutButtons(); };

            Controls.AddRange(new Control[] { lblTitle, lblSub, lblServer, list, btnView, btnInstall, btnDeploy, btnCopyWim, btnJobs, btnRemove, log });

            server.Changed += delegate { try { BeginInvoke((MethodInvoker)RefreshList); } catch (Exception) { } };
            server.Log += delegate(string line) { try { BeginInvoke((MethodInvoker)delegate { AddLog(line); }); } catch (Exception) { } };

            Load += delegate { StartServer(); };
            FormClosing += delegate { StopAll(); };

            refresh.Interval = 2000;
            refresh.Tick += delegate { RefreshList(); };
            refresh.Start();

            Theme.Apply(this);
            UpdateButtons();
        }

        private void LayoutButtons()
        {
            int y = list.Bottom + 10, h = 30, x = 20;
            btnView.SetBounds(x, y, 112, h); x += 118;
            btnInstall.SetBounds(x, y, 132, h); x += 138;
            btnDeploy.SetBounds(x, y, 116, h); x += 122;
            btnCopyWim.SetBounds(x, y, 96, h); x += 102;
            btnJobs.SetBounds(x, y, 78, h); x += 84;
            btnRemove.SetBounds(x, y, 84, h);
        }

        private void StartServer()
        {
            FleetConsoleConfig cfg = FleetConsoleConfig.Load();
            server.Port = cfg.Port;
            server.Token = cfg.Token;
            string ips = string.Join(", ", Fleet.LocalIps().ToArray());
            lblServer.Text = "Console address for agents:  " + (ips.Length > 0 ? ips.Split(',')[0].Trim() : "this-pc") +
                             ":" + server.Port + "    -    enrolment token:  " + server.Token;
            if (Preview) { AddLog("Preview mode: the server is not bound."); RefreshList(); return; }
            try { server.Start(); AddLog("Console is listening on port " + server.Port + "."); }
            catch (Exception ex)
            {
                AddLog("Could not start the console: " + ex.Message);
                MessageBox.Show(this, "The console could not open port " + server.Port + ":\r\n\r\n" + ex.Message +
                    "\r\n\r\nTry running DriveCloner as administrator, or allow it through the firewall.",
                    "Fleet console", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            RefreshList();
        }

        private void StopAll()
        {
            refresh.Stop();
            foreach (ViewSession v in new List<ViewSession>(views.Values)) EndView(v);
            views.Clear();
            try { server.Stop(); } catch (Exception) { }
        }

        private void RefreshList()
        {
            List<FleetPc> roster = server.Roster();
            string sel = SelectedId();
            list.BeginUpdate();
            list.Items.Clear();
            foreach (FleetPc p in roster)
            {
                ListViewItem it = new ListViewItem(p.Name.Length > 0 ? p.Name : p.Id.Substring(0, 8));
                it.Tag = p.Id;
                it.SubItems.Add(p.Status);
                it.SubItems.Add(p.Ip);
                it.SubItems.Add(p.Model);
                it.SubItems.Add(p.LastJobResult);
                it.ForeColor = p.Online ? Theme.Cur.Text : Theme.Sub;
                if (p.Id == sel) it.Selected = true;
                list.Items.Add(it);
            }
            list.EndUpdate();
            UpdateButtons();
            PumpViews(roster);
        }

        private string SelectedId()
        {
            return list.SelectedItems.Count > 0 ? (string)list.SelectedItems[0].Tag : null;
        }

        private FleetPc Selected()
        {
            string id = SelectedId();
            return id == null ? null : server.Find(id);
        }

        private void UpdateButtons()
        {
            FleetPc p = Selected();
            bool online = p != null && p.Online;
            btnView.Enabled = online;
            btnInstall.Enabled = online;
            btnDeploy.Enabled = online;
            btnCopyWim.Enabled = online;
            btnJobs.Enabled = p != null;
            btnRemove.Enabled = p != null;
            if (p != null) btnView.Text = p.ViewWanted ? "Stop viewing" : "View screen";
        }

        // ---- screen view ----

        private void ToggleView()
        {
            FleetPc p = Selected();
            if (p == null) return;
            if (p.ViewWanted) { server.SetView(p.Id, false); if (views.ContainsKey(p.Id)) EndView(views[p.Id]); views.Remove(p.Id); UpdateButtons(); return; }

            server.SetView(p.Id, true);
            AddLog("Asked " + p.Name + " to start its screen. A banner will show on that PC. Opening the viewer when it is ready...");
            ViewSession vs = new ViewSession { Ip = p.Ip, Pw = p.VncPassword };
            views[p.Id] = vs;
            vs.Wait = new Timer { Interval = 1000 };
            int waited = 0;
            string id = p.Id;
            vs.Wait.Tick += delegate
            {
                waited++;
                FleetPc cur = server.Find(id);
                if (cur == null || !cur.ViewWanted) { vs.Wait.Stop(); return; }
                if (cur.VncReady && cur.Ip.Length > 0)
                {
                    vs.Wait.Stop();
                    OpenViewer(id, cur.Ip, cur.VncPassword.Length > 0 ? cur.VncPassword : vs.Pw);
                }
                else if (waited > 30)
                {
                    vs.Wait.Stop();
                    AddLog(p.Name + ": the screen did not come up in time (is the PC reachable and is TightVNC available?).");
                    server.SetView(id, false);
                    UpdateButtons();
                }
            };
            vs.Wait.Start();
            UpdateButtons();
        }

        private void OpenViewer(string id, string ip, string pw)
        {
            string err = RemoteAccess.OpenScreen(ip, pw);
            if (err != null) { AddLog(err); server.SetView(id, false); UpdateButtons(); return; }
            AddLog("Opened the screen of " + ip + ".");
            // We cannot reliably get the viewer's Process from OpenScreen; stop viewing is manual via the button.
        }

        private void PumpViews(List<FleetPc> roster) { }

        private void EndView(ViewSession v)
        {
            if (v == null) return;
            try { if (v.Wait != null) v.Wait.Stop(); } catch (Exception) { }
            try { if (v.Viewer != null && !v.Viewer.HasExited) v.Viewer.CloseMainWindow(); } catch (Exception) { }
        }

        // ---- deploy / copy WIM ----

        private void PushInstall()
        {
            FleetPc p = Selected();
            if (p == null) return;
            using (InstallSoftwareDialog d = new InstallSoftwareDialog(p.Name))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string err;
                FleetJob j = d.BuildJob(out err);
                if (j == null)
                {
                    MessageBox.Show(this, err, "Install software", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                server.QueueJob(p.Id, j);
                AddLog("Queued " + FleetServer.JobLabel(j) + " on " + p.Name + " (" + j.TimingText() +
                       "). The agent runs it quietly and reports back; see Jobs for its state.");
            }
        }

        private void ShowJobs()
        {
            FleetPc p = Selected();
            if (p == null) return;
            using (FleetJobsForm f = new FleetJobsForm(server, p.Id, p.Name.Length > 0 ? p.Name : p.Id.Substring(0, 8)))
                f.ShowDialog(this);
        }

        private void PushDeploy(bool wim)
        {
            FleetPc p = Selected();
            if (p == null) return;
            using (DeployDialog d = new DeployDialog(p.Name, wim))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string args = "disk=" + d.Disk + ";wim=" + (d.IsWim ? "1" : "0") + ";legacy=" + (d.Legacy ? "1" : "0") +
                              (d.Index.Length > 0 ? ";index=" + d.Index : "");
                server.QueueDeploy(p.Id, d.Image, args);
                AddLog("Queued " + (d.IsWim ? "copy-WIM" : "deploy") + " of " + d.Image + " to disk " + d.Disk + " on " + p.Name +
                       ". The agent will run it and report back.");
            }
        }

        private void RemoveSelected()
        {
            FleetPc p = Selected();
            if (p == null) return;
            if (MessageBox.Show(this, "Remove " + p.Name + " from the console's list?\r\n\r\n" +
                "This only forgets it here. To take the agent off that PC, use \"Completely remove\" on the PC itself " +
                "(or the tray menu there).", "Fleet console", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            server.Remove(p.Id);
            RefreshList();
        }

        private void AddLog(string line)
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss") + "  " + line + "\r\n";
            log.AppendText(stamp);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Icons.Tile(e.Graphics, "remote", Icons.Blue, new RectangleF(20, 20, 50, 50), 10);
        }
    }

    // The console's own settings (its listen port and the enrolment token it hands out). Kept with the server data.
    internal sealed class FleetConsoleConfig
    {
        public int Port = Fleet.DefaultPort;
        public string Token = "";

        public static FleetConsoleConfig Load()
        {
            FleetConsoleConfig c = new FleetConsoleConfig();
            try
            {
                string f = System.IO.Path.Combine(FleetServer.DataDir, "console.ini");
                if (System.IO.File.Exists(f))
                    foreach (string raw in System.IO.File.ReadAllLines(f))
                    {
                        int eq = raw.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = raw.Substring(0, eq).Trim().ToLowerInvariant(), v = raw.Substring(eq + 1).Trim();
                        if (k == "port") int.TryParse(v, out c.Port);
                        else if (k == "token") c.Token = v;
                    }
                if (c.Port <= 0) c.Port = Fleet.DefaultPort;
                if (string.IsNullOrEmpty(c.Token)) { c.Token = Fleet.RandomPassword(10); c.Save(); }
            }
            catch (Exception) { }
            return c;
        }

        public void Save()
        {
            try
            {
                System.IO.Directory.CreateDirectory(FleetServer.DataDir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(FleetServer.DataDir, "console.ini"),
                    "; DriveCloner fleet console settings.\r\nport=" + Port + "\r\ntoken=" + Token + "\r\n");
            }
            catch (Exception) { }
        }
    }

    // Asks for the image and the target disk when pushing a deploy / copy-WIM to a PC.
    internal sealed class DeployDialog : Form
    {
        private readonly TextBox txtImage = new TextBox(), txtDisk = new TextBox(), txtIndex = new TextBox();
        private readonly CheckBox chkWim = new FluentCheck(), chkLegacy = new FluentCheck();

        public string Image { get { return txtImage.Text.Trim(); } }
        public string Disk { get { return txtDisk.Text.Trim(); } }
        public string Index { get { return txtIndex.Text.Trim(); } }
        public bool IsWim { get { return chkWim.Checked; } }
        public bool Legacy { get { return chkLegacy.Checked; } }

        public DeployDialog(string pcName, bool wim)
        {
            Text = (wim ? "Copy WIM to " : "Deploy image to ") + pcName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 270);

            Label sub = new Label();
            sub.Text = "The path must be one the PC itself can reach: a network share (\\\\server\\share\\image." +
                       (wim ? "wim" : "vhd/.img") + ") or a local drive on that PC. The agent runs the restore there.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(18, 14, 524, 40);

            Label l1 = new Label(); l1.Text = "Image file"; l1.SetBounds(18, 64, 90, 20);
            txtImage.SetBounds(112, 62, 430, 24); txtImage.Text = wim ? "\\\\server\\images\\windows.wim" : "\\\\server\\images\\disk.vhd";

            Label l2 = new Label(); l2.Text = "Target disk #"; l2.SetBounds(18, 100, 90, 20);
            txtDisk.SetBounds(112, 98, 60, 24); txtDisk.Text = "0";
            Label l2h = new Label(); l2h.Text = "Disk number on the PC (0 is usually the first). This disk is overwritten.";
            l2h.ForeColor = Theme.Sub; l2h.SetBounds(182, 100, 360, 20);

            chkWim.Text = "This is a .wim (apply with DISM); untick for a raw .vhd / .img"; chkWim.Checked = wim;
            chkWim.SetBounds(112, 132, 430, 22);
            Label l3 = new Label(); l3.Text = "WIM index"; l3.SetBounds(18, 164, 90, 20);
            txtIndex.SetBounds(112, 162, 60, 24); txtIndex.Text = "1";
            chkLegacy.Text = "Make it boot in Legacy/BIOS (MBR) mode, not UEFI"; chkLegacy.SetBounds(112, 194, 430, 22);

            Button ok = new FluentButton(); ok.Text = wim ? "Copy WIM" : "Deploy"; ((FluentButton)ok).Primary = true;
            ok.SetBounds(350, 230, 100, 30); ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(458, 230, 84, 30);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] { sub, l1, txtImage, l2, txtDisk, l2h, chkWim, l3, txtIndex, chkLegacy, ok, cancel });
            chkWim.CheckedChanged += delegate { txtIndex.Enabled = chkWim.Checked; };
            Theme.Apply(this);
        }
    }
}
