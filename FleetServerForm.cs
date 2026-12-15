using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Bedrock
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
                               btnCopyWim = new FluentButton(), btnJobs = new FluentButton(), btnClass = new FluentButton(),
                               btnPe = new FluentButton(), btnWake = new FluentButton(), btnRemove = new FluentButton();
        private readonly TextBox log = new TextBox();
        private readonly Timer refresh = new Timer();
        private Font titleFont;

        private readonly Dictionary<string, ViewSession> views = new Dictionary<string, ViewSession>(StringComparer.OrdinalIgnoreCase);

        private sealed class ViewSession { public Process Viewer; public Timer Wait; public string Ip, Pw; }

        public FleetServerForm()
        {
            Text = "Managed PCs - Bedrock fleet console";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(940, 560);
            MinimumSize = new Size(900, 460);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);


            lblTitle.Text = "Managed PCs"; lblTitle.Font = titleFont; lblTitle.SetBounds(84, 18, 600, 30);
            lblSub.Text = "Each enrolled PC by its Windows name. Pick one or several (or a whole class) and install software, deploy an image, " +
                          "or see a screen. Set a class to group them; deploys can target a whole class at once.";
            lblSub.ForeColor = Theme.Sub; lblSub.SetBounds(84, 50, 710, 36);
            lblServer.SetBounds(84, 86, 710, 20); lblServer.ForeColor = Theme.Sub;

            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = true;          // pick several PCs, or a whole class, at once
            list.ShowGroups = true;           // group rows by class
            list.SetBounds(20, 120, 780, 300);
            list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            list.Columns.Add("PC (Windows name)", 190);
            list.Columns.Add("Class", 110);
            list.Columns.Add("Status", 150);
            list.Columns.Add("Address", 120);
            list.Columns.Add("Model", 120);
            list.Columns.Add("Last job", 110);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };

            btnView.Text = "View screen"; ((FluentButton)btnView).Primary = true;
            btnInstall.Text = "Install software...";
            btnDeploy.Text = "Deploy image...";
            btnCopyWim.Text = "Copy WIM...";
            btnJobs.Text = "Jobs...";
            btnClass.Text = "Set class...";
            btnPe.Text = "Boot to PE...";
            btnWake.Text = "Wake";
            btnRemove.Text = "Remove";
            btnView.Click += delegate { ToggleView(); };
            btnInstall.Click += delegate { PushInstall(); };
            btnDeploy.Click += delegate { PushDeploy(false); };
            btnCopyWim.Click += delegate { PushDeploy(true); };
            btnJobs.Click += delegate { ShowJobs(); };
            btnClass.Click += delegate { SetClass(); };
            btnPe.Click += delegate { PushPeBoot(); };
            btnWake.Click += delegate { WakeSelected(); };
            btnRemove.Click += delegate { RemoveSelected(); };

            log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical;
            log.SetBounds(20, 472, 780, 76);
            log.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            log.BackColor = Theme.Cur.Card;

            foreach (Button b in new Button[] { btnView, btnInstall, btnDeploy, btnCopyWim, btnJobs, btnClass, btnPe, btnWake, btnRemove }) b.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            LayoutButtons();
            Resize += delegate { LayoutButtons(); };

            Controls.AddRange(new Control[] { lblTitle, lblSub, lblServer, list, btnView, btnInstall, btnDeploy, btnCopyWim, btnJobs, btnClass, btnPe, btnWake, btnRemove, log });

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
            int y = list.Bottom + 10, h = 30, x = 20, g = 5;
            btnView.SetBounds(x, y, 100, h); x += 100 + g;
            btnInstall.SetBounds(x, y, 126, h); x += 126 + g;
            btnDeploy.SetBounds(x, y, 108, h); x += 108 + g;
            btnCopyWim.SetBounds(x, y, 88, h); x += 88 + g;
            btnJobs.SetBounds(x, y, 60, h); x += 60 + g;
            btnClass.SetBounds(x, y, 84, h); x += 84 + g;
            btnPe.SetBounds(x, y, 100, h); x += 100 + g;
            btnWake.SetBounds(x, y, 60, h); x += 60 + g;
            btnRemove.SetBounds(x, y, 76, h);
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
                    "\r\n\r\nTry running Bedrock as administrator, or allow it through the firewall.",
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
            List<string> sel = SelectedIds();
            list.BeginUpdate();
            list.Items.Clear();
            list.Groups.Clear();
            Dictionary<string, ListViewGroup> groups = new Dictionary<string, ListViewGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (FleetPc p in roster)
            {
                ListViewItem it = new ListViewItem(p.Name.Length > 0 ? p.Name : p.Id.Substring(0, 8));
                it.Tag = p.Id;
                it.SubItems.Add(p.Group);
                it.SubItems.Add(p.Status);
                it.SubItems.Add(p.Ip);
                it.SubItems.Add(p.Model);
                it.SubItems.Add(p.LastJobResult);
                it.ForeColor = p.Online ? Theme.Cur.Text : Theme.Sub;
                if (sel.Contains(p.Id)) it.Selected = true;
                it.Group = GroupFor(groups, p.Group);
                list.Items.Add(it);
            }
            list.EndUpdate();
            UpdateButtons();
            PumpViews(roster);
        }

        private ListViewGroup GroupFor(Dictionary<string, ListViewGroup> groups, string cls)
        {
            string key = cls.Length > 0 ? cls : "￿Unassigned";   // unassigned sorts last
            ListViewGroup g;
            if (!groups.TryGetValue(key, out g))
            {
                g = new ListViewGroup(cls.Length > 0 ? cls : "Unassigned");
                groups[key] = g;
                list.Groups.Add(g);
            }
            return g;
        }

        private List<string> SelectedIds()
        {
            List<string> ids = new List<string>();
            foreach (ListViewItem it in list.SelectedItems) ids.Add((string)it.Tag);
            return ids;
        }

        // The selected PCs; with none selected, empty. "onlineOnly" drops offline ones (for jobs that need the agent now).
        private List<FleetPc> SelectedPcs(bool onlineOnly)
        {
            List<FleetPc> l = new List<FleetPc>();
            foreach (string id in SelectedIds())
            {
                FleetPc p = server.Find(id);
                if (p != null && (!onlineOnly || p.Online)) l.Add(p);
            }
            return l;
        }

        private FleetPc Selected()
        {
            List<string> ids = SelectedIds();
            return ids.Count > 0 ? server.Find(ids[0]) : null;
        }

        private void UpdateButtons()
        {
            List<FleetPc> sel = SelectedPcs(false);
            int online = SelectedPcs(true).Count;
            btnView.Enabled = sel.Count == 1 && online == 1;          // one screen at a time
            btnInstall.Enabled = online >= 1;
            btnDeploy.Enabled = online >= 1;
            btnCopyWim.Enabled = online >= 1;
            btnJobs.Enabled = sel.Count == 1;
            btnClass.Enabled = sel.Count >= 1;
            btnPe.Enabled = online >= 1;                                   // ask running Windows agents to boot to PE
            int wakeable = 0;
            foreach (FleetPc p in sel) if (!p.Online && p.Mac.Length > 0) wakeable++;
            btnWake.Enabled = wakeable >= 1;                               // Wake-on-LAN offline PCs we have a MAC for
            btnRemove.Enabled = sel.Count >= 1;
            FleetPc one = sel.Count == 1 ? sel[0] : null;
            btnView.Text = one != null && one.ViewWanted ? "Stop viewing" : "View screen";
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

        // A plain-English name for the current target: one PC's name, "N PCs", or "class <X> (N PCs)".
        private string TargetText(List<FleetPc> pcs)
        {
            if (pcs.Count == 1) return pcs[0].Name.Length > 0 ? pcs[0].Name : pcs[0].Id.Substring(0, 8);
            string cls = pcs[0].Group;
            bool sameClass = cls.Length > 0;
            foreach (FleetPc p in pcs) if (!string.Equals(p.Group, cls, StringComparison.OrdinalIgnoreCase)) sameClass = false;
            return (sameClass ? "class " + cls + " (" : "") + pcs.Count + " PCs" + (sameClass ? ")" : "");
        }

        private void PushInstall()
        {
            List<FleetPc> targets = SelectedPcs(true);
            if (targets.Count == 0) return;
            using (InstallSoftwareDialog d = new InstallSoftwareDialog(TargetText(targets)))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string err;
                FleetJob tpl = d.BuildJob(out err);
                if (tpl == null)
                {
                    MessageBox.Show(this, err, "Install software", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                foreach (FleetPc p in targets) server.QueueJob(p.Id, tpl.CloneForQueue());
                AddLog("Queued " + FleetServer.JobLabel(tpl) + " on " + TargetText(targets) + " (" + tpl.TimingText() +
                       "). The agent runs it quietly and reports back; see Jobs for each PC's state.");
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
            List<FleetPc> targets = SelectedPcs(true);
            if (targets.Count == 0) return;
            using (DeployDialog d = new DeployDialog(TargetText(targets), wim))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string err;
                FleetJob tpl = d.BuildJob(out err);
                if (tpl == null)
                {
                    MessageBox.Show(this, err, wim ? "Copy WIM" : "Deploy image", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                foreach (FleetPc p in targets) server.QueueJob(p.Id, tpl.CloneForQueue());
                AddLog("Queued " + (d.IsWim ? "copy-WIM" : "deploy") + " of " + tpl.Image + " to disk " + tpl.Disk + " on " +
                       TargetText(targets) + " (" + tpl.TimingText() + "). The agent will run it and report back.");
            }
        }

        // Ask the selected (running-Windows) PCs to reboot into the Bedrock rescue PE over the network. In PE they
        // re-register to this console as the same PC, so viewing and deploy keep working from afar.
        private void PushPeBoot()
        {
            List<FleetPc> targets = SelectedPcs(true);
            if (targets.Count == 0) return;
            using (PeBootDialog d = new PeBootDialog(TargetText(targets)))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string err;
                FleetJob tpl = d.BuildJob(out err);
                if (tpl == null)
                {
                    MessageBox.Show(this, err, "Boot to rescue PE", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                foreach (FleetPc p in targets) server.QueueJob(p.Id, tpl.CloneForQueue());
                AddLog("Asked " + TargetText(targets) + " to boot into the rescue PE (" + tpl.TimingText() +
                       "). Each will re-register from PE; keep viewing and deploying from here.");
            }
        }

        // Wake-on-LAN the selected offline PCs (using the MAC each reported while online). For a bare PC that was never
        // enrolled, use Network boot (PXE) instead - this only wakes PCs the console already knows.
        private void WakeSelected()
        {
            List<FleetPc> sel = SelectedPcs(false);
            int tried = 0;
            foreach (FleetPc p in sel)
            {
                if (p.Online || p.Mac.Length == 0) continue;
                string r = server.WakePc(p.Id);
                AddLog(p.Name + ": " + r + (p.Mac.Length > 0 ? " (" + p.Mac + ")" : ""));
                tried++;
            }
            if (tried == 0) AddLog("Select one or more offline PCs that have checked in before (so their MAC is known) to wake them.");
        }

        // Tag the selected PCs with a class/group label (or clear it) so they group together and can be targeted at once.
        private void SetClass()
        {
            List<FleetPc> sel = SelectedPcs(false);
            if (sel.Count == 0) return;
            string current = sel.Count == 1 ? sel[0].Group : "";
            using (ClassDialog d = new ClassDialog(TargetText(sel), current, server.Groups()))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                foreach (FleetPc p in sel) server.SetGroup(p.Id, d.ClassName);
                AddLog(d.ClassName.Length > 0 ? "Set class \"" + d.ClassName + "\" on " + sel.Count + " PC(s)."
                                              : "Cleared the class on " + sel.Count + " PC(s).");
                RefreshList();
            }
        }

        private void RemoveSelected()
        {
            List<FleetPc> sel = SelectedPcs(false);
            if (sel.Count == 0) return;
            if (MessageBox.Show(this, "Remove " + sel.Count + " PC(s) from the console's list?\r\n\r\n" +
                "This only forgets them here. To take the agent off a PC, use \"Completely remove\" on the PC itself " +
                "(or the tray menu there).", "Fleet console", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (FleetPc p in sel) server.Remove(p.Id);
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
                    "; Bedrock fleet console settings.\r\nport=" + Port + "\r\ntoken=" + Token + "\r\n");
            }
            catch (Exception) { }
        }
    }

    // Asks for the image and the target disk when pushing a deploy / copy-WIM to a PC.
    internal sealed class DeployDialog : Form
    {
        private readonly TextBox txtImage = new TextBox(), txtDisk = new TextBox(), txtIndex = new TextBox();
        private readonly CheckBox chkWim = new FluentCheck(), chkLegacy = new FluentCheck();
        private readonly FleetTimingPanel timing = new FleetTimingPanel();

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
            ClientSize = new Size(560, 440);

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

            timing.SetBounds(18, 226, 524, 150);

            Button ok = new FluentButton(); ok.Text = wim ? "Copy WIM" : "Deploy"; ((FluentButton)ok).Primary = true;
            ok.SetBounds(350, 392, 100, 30); ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(458, 392, 84, 30);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] { sub, l1, txtImage, l2, txtDisk, l2h, chkWim, l3, txtIndex, chkLegacy, timing, ok, cancel });
            chkWim.CheckedChanged += delegate { txtIndex.Enabled = chkWim.Checked; };
            Theme.Apply(this);
        }

        // Builds the deploy/copy-WIM job, including its timing. Returns null with a message if a field is wrong.
        public FleetJob BuildJob(out string error)
        {
            error = null;
            if (Image.Length == 0) { error = "Enter the image path."; return null; }
            int d;
            if (!int.TryParse(Disk, out d) || d < 0) { error = "Enter the target disk number (e.g. 0)."; return null; }
            FleetJob j = new FleetJob
            {
                Kind = FleetJobKind.Deploy, Image = Image, Disk = Disk, Wim = IsWim, Legacy = Legacy,
                Index = Index.Length > 0 ? Index : "1"
            };
            if (!timing.Apply(j, out error)) return null;
            return j;
        }
    }
}
