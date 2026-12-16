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

        // Install links, operators, site picker + search, and the right-hand PC panel with the live preview.
        private readonly FluentButton btnAddPcs = new FluentButton(), btnOperators = new FluentButton();
        private readonly ComboBox cmbSite = new FluentCombo();
        private readonly TextBox txtSearch = new TextBox();
        private readonly FleetInspector inspector = new FleetInspector();
        private FleetAccess access;
        private FleetOperator op;                       // who is using this console (Windows account)
        private string previewId;                       // the PC whose live preview is open (at most one)
        private const string AllSites = "All sites";
        public static string PreviewUser { get; set; }  // screenshots: act as this operator

        private readonly Dictionary<string, ViewSession> views = new Dictionary<string, ViewSession>(StringComparer.OrdinalIgnoreCase);

        private sealed class ViewSession { public Process Viewer; public Timer Wait; public string Ip, Pw; }

        public FleetServerForm()
        {
            Text = "Managed PCs - Bedrock fleet console";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Theme.S(1240), Theme.S(760));
            MinimumSize = new Size(Theme.S(900), Theme.S(560));
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

            titleFont = Theme.Semibold(Font, Font.SizeInPoints + 7f);

            lblTitle.Text = "Managed PCs"; lblTitle.Font = titleFont; lblTitle.AutoSize = false;
            lblSub.Text = "Every enrolled PC by its Windows name, grouped by site and class. Click a PC to preview its screen (it shows " +
                          "a banner while you look); select several or a whole class to install software or deploy an image.";
            lblSub.ForeColor = Theme.Sub;
            lblServer.ForeColor = Theme.Sub;

            tiles.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            tiles.SelectionChanged += delegate { UpdateButtons(); UpdatePreviewTarget(); ShowInspector(); };
            tiles.Filter = Shows;
            tiles.ThumbOf = delegate(string id) { return id == previewId && inspector.Pc != null && inspector.Pc.Id == id ? inspector.Frame : null; };

            btnAddPcs.Text = "Add PCs"; btnAddPcs.Icon = "add";
            btnOperators.Text = "Who can use this"; btnOperators.Icon = "people";
            btnAddPcs.Click += delegate { AddPcs(); };
            btnOperators.Click += delegate { EditOperators(); };
            cmbSite.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbSite.SelectedIndexChanged += delegate { RefreshList(); };
            txtSearch.TextChanged += delegate { RefreshList(); };
            SetCue(txtSearch, "Search by PC name, IP or model");
            inspector.BtnPreview.Click += delegate { TogglePreview(); };
            inspector.BtnFull.Click += delegate { ToggleView(); };
            inspector.BtnJobs.Click += delegate { ShowJobs(); };
            tiles.ItemActivated += delegate { if (SelectedIds().Count == 1) ShowJobs(); };

            btnView.Text = "View screen"; btnView.Icon = "eye"; btnView.Primary = true;
            btnInstall.Text = "Install software"; btnInstall.Icon = "download";
            btnDeploy.Text = "Deploy image"; btnDeploy.Icon = "image";
            btnCopyWim.Text = "Copy WIM"; btnCopyWim.Icon = "copy";
            btnPe.Text = "Boot to PE"; btnPe.Icon = "usb";
            btnWake.Text = "Wake"; btnWake.Icon = "power";
            btnClass.Text = "Class / site"; btnClass.Icon = "tag";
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
                                              btnClass, btnJobs, btnRemove, tiles, logCard, btnAddPcs, btnOperators, cmbSite, txtSearch, inspector });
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
            // Header buttons (top right): Add PCs, and Who can use this (owners only).
            int hb = Theme.S(32), hx = pad + w;
            btnOperators.SetBounds(hx - Theme.S(160), Theme.S(18), Theme.S(160), hb);
            if (btnOperators.Visible) hx = btnOperators.Left - Theme.S(8);
            btnAddPcs.SetBounds(hx - Theme.S(110), Theme.S(18), Theme.S(110), hb);
            int textW = btnAddPcs.Left - Theme.S(16) - tx;
            lblTitle.SetBounds(tx, Theme.S(16), textW, titleFont.Height + Theme.S(2));
            lblSub.SetBounds(tx, lblTitle.Bottom + Theme.S(2), w - Theme.S(64), Font.Height * 2 + Theme.S(2));
            lblServer.SetBounds(tx, lblSub.Bottom + Theme.S(2), w - Theme.S(64), Font.Height + Theme.S(2));
            // Totals on the left; search and the site picker on the right of the same row.
            int fy = lblServer.Bottom + Theme.S(14);
            cmbSite.SetBounds(pad + w - Theme.S(170), fy + Theme.S(3), Theme.S(170), Theme.S(24));
            txtSearch.SetBounds(cmbSite.Left - Theme.S(10) - Theme.S(240), fy + Theme.S(3), Theme.S(240), Theme.S(24));
            summary.SetBounds(pad, fy, txtSearch.Left - Theme.S(12) - pad, Theme.S(30));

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

            int ty = y + h + Theme.S(16);
            // The PC panel on the right runs to the bottom (live preview + details); the tiles and the activity card
            // share the left.
            int iw = Math.Min(Theme.S(400), Math.Max(Theme.S(300), w / 3));
            int cw = w - iw - Theme.S(14);
            inspector.SetBounds(pad + w - iw, ty, iw, ClientSize.Height - pad - ty);
            int logH = Theme.S(112);
            logCard.SetBounds(pad, ClientSize.Height - pad - logH, cw, logH);
            lblLog.SetBounds(Theme.S(14), Theme.S(10), cw - Theme.S(28), lblLog.Font.Height + Theme.S(2));
            log.SetBounds(Theme.S(14), lblLog.Bottom + Theme.S(4), cw - Theme.S(20), logH - lblLog.Bottom - Theme.S(12));
            int th = Math.Max(Theme.S(60), logCard.Top - Theme.S(14) - ty);
            tiles.SetBounds(pad, ty, cw, th);
            Invalidate();
        }

        private void StartServer()
        {
            // Who is this? The first Windows account to open a console becomes its owner; others need to be added.
            access = new FleetAccess(FleetServer.DataDir);
            access.Load();
            string me = PreviewUser ?? FleetAccess.CurrentUser();
            op = access.SignIn(me);
            if (op == null)
            {
                MessageBox.Show(this, "Your Windows account (" + me + ") can't use this fleet console.\r\n\r\n" +
                    "Ask the console's owner to add you under \"Who can use this\".", "Fleet console",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                BeginInvoke((MethodInvoker)Close);
                return;
            }
            btnOperators.Visible = op.Owner;
            btnAddPcs.Visible = op.Can(FleetPerm.Manage);
            Text = "Managed PCs - Bedrock fleet console (" + me + ", " + op.RoleText.ToLowerInvariant() + ")";
            LayoutAll();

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
            if (previewId != null) { server.SetPreview(previewId, false); previewId = null; }
            foreach (ViewSession v in new List<ViewSession>(views.Values)) EndView(v);
            views.Clear();
            try { server.Stop(); } catch (Exception) { }
        }

        private void RefreshList()
        {
            List<FleetPc> roster = server.Roster();
            FillSites(roster);
            ShowInspector();
            tiles.SetPcs(roster);
            summary.SetPcs(roster.FindAll(Shows));
            UpdateButtons();
            PumpViews(roster);
        }

        // ---- who sees what: the operator's scope, the site picker and the search box ----

        private bool Shows(FleetPc p)
        {
            if (op == null || !op.Can(FleetPerm.View, p)) return false;
            string site = cmbSite.SelectedItem as string;
            if (site != null && site != AllSites && !string.Equals(p.Site, site, StringComparison.OrdinalIgnoreCase)) return false;
            string q = txtSearch.Text.Trim();
            if (q.Length == 0) return true;
            foreach (string f in new string[] { p.Name, p.Ip, p.Model, p.Group, p.Site })
                if (f.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // The site picker lists the sites of the PCs this operator can see.
        private void FillSites(List<FleetPc> roster)
        {
            List<string> want = new List<string> { AllSites };
            List<string> sites = new List<string>();
            foreach (FleetPc p in roster)
                if (p.Site.Length > 0 && op != null && op.Can(FleetPerm.View, p) && !sites.Contains(p.Site)) sites.Add(p.Site);
            sites.Sort(StringComparer.OrdinalIgnoreCase);
            want.AddRange(sites);
            bool same = cmbSite.Items.Count == want.Count;
            for (int i = 0; same && i < want.Count; i++) same = (string)cmbSite.Items[i] == want[i];
            if (same) return;
            string cur = cmbSite.SelectedItem as string;
            cmbSite.BeginUpdate();
            cmbSite.Items.Clear();
            foreach (string x in want) cmbSite.Items.Add(x);
            cmbSite.SelectedItem = cur != null && want.Contains(cur) ? cur : AllSites;
            cmbSite.EndUpdate();
            cmbSite.Visible = want.Count > 1;   // only worth showing once there is a site
        }

        private bool CanAll(FleetPerm perm, List<FleetPc> pcs)
        {
            if (op == null || pcs.Count == 0) return false;
            foreach (FleetPc p in pcs) if (!op.Can(perm, p)) return false;
            return true;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        private static void SetCue(TextBox t, string text)
        {
            t.HandleCreated += delegate { try { SendMessage(t.Handle, 0x1501, (IntPtr)1, text); } catch (Exception) { } };   // EM_SETCUEBANNER
        }

        // ---- the live preview of the PC you clicked ----

        // Exactly one PC selected (and you may view it) = preview it; anything else = no preview. Only one PC is ever
        // previewed, and it stops as soon as you click away. The PC shows its banner for as long as it runs.
        private bool autoPreview = true;
        private void UpdatePreviewTarget()
        {
            List<FleetPc> sel = SelectedPcs(false);
            FleetPc one = sel.Count == 1 ? sel[0] : null;
            string want = one != null && one.Online && one.AgentVersion >= 2 && op != null && op.Can(FleetPerm.View, one) && autoPreview ? one.Id : null;
            if (want == previewId) return;
            if (previewId != null) server.SetPreview(previewId, false);
            previewId = want;
            if (want != null)
            {
                server.SetPreview(want, true);
                AddLog("Previewing " + one.Name + ". A \"being viewed\" banner shows on that PC until you click away.");
            }
        }

        private void TogglePreview()
        {
            FleetPc p = Selected();
            if (p == null) return;
            if (p.PreviewWanted) { server.SetPreview(p.Id, false); if (previewId == p.Id) previewId = null; autoPreview = false; }
            else { autoPreview = true; previewId = null; UpdatePreviewTarget(); }
            RefreshList();
        }

        private void ShowInspector()
        {
            List<FleetPc> sel = SelectedPcs(false).FindAll(Shows);
            FleetPc one = sel.Count == 1 ? server.Find(sel[0].Id) : null;
            DateTime at = DateTime.MinValue;
            byte[] jpg = one != null ? server.FrameOf(one.Id, out at) : null;
            inspector.CanView = one != null && op != null && op.Can(FleetPerm.View, one);
            inspector.ShowPc(one, sel.Count, jpg, at);
            inspector.BtnFull.Enabled = one != null && one.Online && op.Can(FleetPerm.View, one);
            inspector.BtnPreview.Enabled = one != null && one.Online && one.AgentVersion >= 2 && op.Can(FleetPerm.View, one);
            inspector.BtnJobs.Enabled = one != null;
        }

        // ---- install links and operators ----

        private string ConsoleAddress()
        {
            List<string> ips = Fleet.LocalIps();
            return (ips.Count > 0 ? ips[0] : Environment.MachineName) + ":" + server.Port;
        }

        private void AddPcs()
        {
            if (op == null || !op.Can(FleetPerm.Manage)) return;
            using (AddPcsDialog d = new AddPcsDialog(server, op, ConsoleAddress(), server.Groups(), server.Sites()))
                d.ShowDialog(this);
            RefreshList();
        }

        private void EditOperators()
        {
            if (op == null || !op.Owner) return;
            using (OperatorsDialog d = new OperatorsDialog(access, server.Groups(), server.Sites())) d.ShowDialog(this);
            // The owner may have changed their own entry; re-read it so the console follows at once.
            FleetOperator me = access.Find(op.User);
            if (me != null) op = me;
            RefreshList();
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
            List<FleetPc> on = SelectedPcs(true);
            int online = on.Count;
            bool view = CanAll(FleetPerm.View, sel), deploy = CanAll(FleetPerm.Deploy, sel), manage = CanAll(FleetPerm.Manage, sel);
            btnView.Enabled = view && sel.Count == 1 && online == 1;          // one screen at a time
            btnInstall.Enabled = deploy && online >= 1;
            btnDeploy.Enabled = deploy && online >= 1;
            btnCopyWim.Enabled = deploy && online >= 1;
            btnJobs.Enabled = sel.Count == 1;
            btnClass.Enabled = manage && sel.Count >= 1;
            btnPe.Enabled = deploy && online >= 1;                             // ask running Windows agents to boot to PE
            int wakeable = 0;
            foreach (FleetPc p in sel) if (!p.Online && p.Mac.Length > 0) wakeable++;
            btnWake.Enabled = deploy && wakeable >= 1;                         // Wake-on-LAN offline PCs we have a MAC for
            btnRemove.Enabled = manage && sel.Count >= 1;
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
            {
                f.ReadOnly = op == null || !op.Can(FleetPerm.Deploy, p);
                f.ShowDialog(this);
            }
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
            if (sel.Count == 0 || !CanAll(FleetPerm.Manage, sel)) return;
            string cls = sel[0].Group, site = sel[0].Site;
            foreach (FleetPc p in sel)
            {
                if (!string.Equals(p.Group, cls, StringComparison.OrdinalIgnoreCase)) cls = ClassDialog.Keep;
                if (!string.Equals(p.Site, site, StringComparison.OrdinalIgnoreCase)) site = ClassDialog.Keep;
            }
            using (ClassDialog d = new ClassDialog(TargetText(sel), cls, server.Groups(), site, server.Sites()))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                // A non-owner may only move PCs into classes / sites they manage, or they would lose sight of them.
                string nc = d.KeepClass ? null : d.ClassName, ns = d.KeepSite ? null : d.SiteName;
                foreach (FleetPc p in sel)
                    if (!op.InScope(ns ?? p.Site, nc ?? p.Group))
                    {
                        MessageBox.Show(this, "You can only put PCs in the sites and classes you manage (" + op.ScopeText + ").",
                                        "Class & site", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                foreach (FleetPc p in sel)
                {
                    if (nc != null) server.SetGroup(p.Id, nc);
                    if (ns != null) server.SetSite(p.Id, ns);
                }
                AddLog("Updated class/site on " + sel.Count + " PC(s)" + (nc != null ? "  \u00B7  class: " + (nc.Length > 0 ? nc : "none") : "") +
                       (ns != null ? "  \u00B7  site: " + (ns.Length > 0 ? ns : "none") : "") + ".");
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
