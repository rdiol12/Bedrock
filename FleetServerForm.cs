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
        private readonly FleetTileView tiles = new FleetTileView();
        private readonly FleetSummary summary = new FleetSummary();
        private readonly Label lblTitle = new Label(), lblSub = new Label(), lblServer = new Label(), lblLog = new Label();
        private readonly FluentButton btnView = new FluentButton(), btnInstall = new FluentButton(), btnDeploy = new FluentButton(),
                               btnCopyWim = new FluentButton(), btnJobs = new FluentButton(), btnClass = new FluentButton(),
                               btnPe = new FluentButton(), btnWake = new FluentButton(), btnRemove = new FluentButton();
        private readonly TextBox log = new TextBox();
        private readonly FleetCardHost logCard = new FleetCardHost();
        private readonly Timer refresh = new Timer();
        private Font titleFont;

        private readonly Dictionary<string, ViewSession> views = new Dictionary<string, ViewSession>(StringComparer.OrdinalIgnoreCase);

        private sealed class ViewSession { public Process Viewer; public Timer Wait; public string Ip, Pw; }

        public FleetServerForm()
        {
            Text = "Managed PCs - Bedrock fleet console";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Theme.S(1040), Theme.S(680));
            MinimumSize = new Size(Theme.S(760), Theme.S(520));
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

            titleFont = Theme.Semibold(Font, Font.SizeInPoints + 7f);

            lblTitle.Text = "Managed PCs"; lblTitle.Font = titleFont; lblTitle.AutoSize = false;
            lblSub.Text = "Every enrolled PC by its Windows name, grouped by class. Select one, several or a whole class, then install " +
                          "software or deploy an image. Viewing a screen shows a banner on that PC.";
            lblSub.ForeColor = Theme.Sub;
            lblServer.ForeColor = Theme.Sub;

            tiles.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            tiles.SelectionChanged += delegate { UpdateButtons(); };
            tiles.ItemActivated += delegate { if (SelectedIds().Count == 1) ShowJobs(); };

            btnView.Text = "View screen"; btnView.Icon = "eye"; btnView.Primary = true;
            btnInstall.Text = "Install software"; btnInstall.Icon = "download";
            btnDeploy.Text = "Deploy image"; btnDeploy.Icon = "image";
            btnCopyWim.Text = "Copy WIM"; btnCopyWim.Icon = "copy";
            btnPe.Text = "Boot to PE"; btnPe.Icon = "usb";
            btnWake.Text = "Wake"; btnWake.Icon = "power";
            btnClass.Text = "Set class"; btnClass.Icon = "tag";
            btnJobs.Text = "Jobs"; btnJobs.Icon = "tasks";
            btnRemove.Text = "Remove"; btnRemove.Icon = "delete";
            btnView.Click += delegate { ToggleView(); };
            btnInstall.Click += delegate { PushInstall(); };
            btnDeploy.Click += delegate { PushDeploy(false); };
            btnCopyWim.Click += delegate { PushDeploy(true); };
            btnJobs.Click += delegate { ShowJobs(); };
            btnClass.Click += delegate { SetClass(); };
            btnPe.Click += delegate { PushPeBoot(); };
            btnWake.Click += delegate { WakeSelected(); };
            btnRemove.Click += delegate { RemoveSelected(); };

            lblLog.Text = "Activity"; lblLog.Font = Theme.Semibold(Font); lblLog.AutoSize = false;
            log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical;
            log.BorderStyle = BorderStyle.None;   // shown like text on the card
            logCard.Controls.Add(lblLog);
            logCard.Controls.Add(log);

            Controls.AddRange(new Control[] { lblTitle, lblSub, lblServer, summary, btnView, btnInstall, btnDeploy, btnCopyWim, btnPe, btnWake,
                                              btnClass, btnJobs, btnRemove, tiles, logCard });
            LayoutAll();
            Resize += delegate { LayoutAll(); };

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

        // Header (icon, title, explanation, console address), totals, the command bar, the tiles, and the activity card.
        private void LayoutAll()
        {
            int pad = Theme.S(24), w = ClientSize.Width - pad * 2, tx = pad + Theme.S(64);
            lblTitle.SetBounds(tx, Theme.S(16), w - Theme.S(64), titleFont.Height + Theme.S(2));
            lblSub.SetBounds(tx, lblTitle.Bottom + Theme.S(2), w - Theme.S(64), Font.Height * 2 + Theme.S(2));
            lblServer.SetBounds(tx, lblSub.Bottom + Theme.S(2), w - Theme.S(64), Font.Height + Theme.S(2));
            summary.SetBounds(pad, lblServer.Bottom + Theme.S(14), w, Theme.S(30));

            int y = summary.Bottom + Theme.S(12), h = Theme.S(32), g = Theme.S(6), x = pad;
            FluentButton[] left = { btnView, btnInstall, btnDeploy, btnCopyWim, btnPe, btnWake };
            int[] lw = { 116, 134, 120, 100, 106, 74 };
            for (int i = 0; i < left.Length; i++) { left[i].SetBounds(x, y, Theme.S(lw[i]), h); x += Theme.S(lw[i]) + g; }
            FluentButton[] right = { btnClass, btnJobs, btnRemove };
            int[] rw = { 96, 70, 90 };
            int rx = pad + w;
            for (int i = right.Length - 1; i >= 0; i--) { rx -= Theme.S(rw[i]); right[i].SetBounds(rx, y, Theme.S(rw[i]), h); rx -= g; }
            // On a narrow window the right-hand group wraps under the left one rather than overlapping it.
            if (rx < x)
            {
                rx = pad;
                y += h + g;
                for (int i = 0; i < right.Length; i++) { right[i].SetBounds(rx, y, Theme.S(rw[i]), h); rx += Theme.S(rw[i]) + g; }
            }

            int logH = Theme.S(112);
            logCard.SetBounds(pad, ClientSize.Height - pad - logH, w, logH);
            lblLog.SetBounds(Theme.S(14), Theme.S(10), w - Theme.S(28), lblLog.Font.Height + Theme.S(2));
            log.SetBounds(Theme.S(14), lblLog.Bottom + Theme.S(4), w - Theme.S(20), logH - lblLog.Bottom - Theme.S(12));
            int ty = y + h + Theme.S(16);
            tiles.SetBounds(pad, ty, w, Math.Max(Theme.S(60), logCard.Top - Theme.S(14) - ty));
            Invalidate();
        }

        private void StartServer()
        {
            FleetConsoleConfig cfg = FleetConsoleConfig.Load();
            server.Port = cfg.Port;
            server.Token = cfg.Token;
            string ips = string.Join(", ", Fleet.LocalIps().ToArray());
            lblServer.Text = "Console address for agents:  " + (ips.Length > 0 ? ips.Split(',')[0].Trim() : "this-pc") +
                             ":" + server.Port + "      \u00B7      Enrolment token:  " + server.Token;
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
            tiles.SetPcs(roster);
            summary.SetPcs(roster);
            UpdateButtons();
            PumpViews(roster);
        }

        private List<string> SelectedIds() { return tiles.SelectedIds; }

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
            Icons.Tile(e.Graphics, "desktop", Icons.Blue, new RectangleF(Theme.S(24), Theme.S(20), Theme.S(48), Theme.S(48)), Theme.S(10));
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
    internal sealed class DeployDialog : FleetDialog
    {
        private readonly TextBox txtImage = new TextBox(), txtDisk = new TextBox(), txtIndex = new TextBox();
        private readonly CheckBox chkWim = new FluentCheck(), chkLegacy = new FluentCheck();
        private readonly FleetTimingPanel timing = new FleetTimingPanel();

        public string Image { get { return txtImage.Text.Trim(); } }
        public string Disk { get { return txtDisk.Text.Trim(); } }
        public string Index { get { return txtIndex.Text.Trim(); } }
        public bool IsWim { get { return chkWim.Checked; } }
        public bool Legacy { get { return chkLegacy.Checked; } }

        public DeployDialog(string pcName, bool wim) : base(640)
        {
            Text = (wim ? "Copy WIM to " : "Deploy image to ") + pcName;
            HeadIcon = wim ? "copy" : "image";
            Heading = Text;
            Subtext = "The agent restores the image on the PC itself, so use a path that PC can reach: a network share or a " +
                      "drive on that PC.";
            BeginStack();

            FleetSection img = new FleetSection("Image");
            int lx = Theme.S(16), fx = Theme.S(130), fw = ClientSize.Width - Pad * 2 - fx - Theme.S(16), y = img.Top0;
            Label l1 = new Label(); l1.Text = "Image file"; l1.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtImage.SetBounds(fx, y, fw, Theme.S(24)); txtImage.Text = wim ? "\\\\server\\images\\windows.wim" : "\\\\server\\images\\disk.vhd";
            y += Theme.S(34);
            chkWim.Text = "This is a .wim (apply with DISM); untick for a raw .vhd or .img"; chkWim.Checked = wim;
            chkWim.SetBounds(fx, y, fw, Theme.S(22));
            y += Theme.S(30);
            Label l3 = new Label(); l3.Text = "WIM index"; l3.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtIndex.SetBounds(fx, y, Theme.S(60), Theme.S(24)); txtIndex.Text = "1";
            y += Theme.S(34);
            img.Controls.AddRange(new Control[] { l1, txtImage, chkWim, l3, txtIndex });
            StackPx(img, y + Theme.S(4));

            FleetSection tgt = new FleetSection("Target disk");
            tgt.Note = "everything on this disk is overwritten"; tgt.NoteWarns = true;
            y = tgt.Top0;
            Label l2 = new Label(); l2.Text = "Disk number"; l2.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtDisk.SetBounds(fx, y, Theme.S(60), Theme.S(24)); txtDisk.Text = "0";
            Label l2h = new Label(); l2h.Text = "Disk number on the PC (0 is usually the first)."; l2h.ForeColor = Theme.Sub;
            l2h.SetBounds(fx + Theme.S(70), y + Theme.S(3), fw - Theme.S(70), Theme.S(20));
            y += Theme.S(34);
            chkLegacy.Text = "Make it boot in Legacy/BIOS (MBR) mode, not UEFI"; chkLegacy.SetBounds(fx, y, fw, Theme.S(22));
            y += Theme.S(30);
            tgt.Controls.AddRange(new Control[] { l2, txtDisk, l2h, chkLegacy });
            StackPx(tgt, y + Theme.S(6));

            Stack(timing, FleetTimingPanel.DesignHeight);

            FooterButton(wim ? "Copy WIM" : "Deploy", true, DialogResult.OK, 110);
            FooterButton("Cancel", false, DialogResult.Cancel, 90);
            chkWim.CheckedChanged += delegate { txtIndex.Enabled = chkWim.Checked; };
            EndStack();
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
