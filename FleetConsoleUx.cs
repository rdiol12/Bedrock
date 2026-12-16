using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace Bedrock
{
    // The console's right-hand panel: click a PC and it shows that PC's live screen preview (with a reminder that the PC
    // is showing a "being viewed" banner while it does), its details, and the actions for it. The preview is the console's
    // "thumbnail" of a PC; it runs only while that PC is open here and stops when you click away.
    internal sealed class FleetInspector : Panel, IThemed
    {
        private FleetPc pc;
        private int count;               // how many PCs are selected (0 = none, >1 = a multi-selection summary)
        private Image frame;
        private DateTime frameAt = DateTime.MinValue;
        private Font nameFont, smallFont, headFont;
        private Rectangle previewRect;

        public readonly FluentButton BtnPreview = new FluentButton(), BtnFull = new FluentButton(), BtnJobs = new FluentButton();
        public bool CanView = true;      // the operator may view this PC (else the preview area says so)

        public FleetInspector()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BtnPreview.Text = "Pause preview"; BtnPreview.Icon = "pause";
            BtnFull.Text = "Full screen view"; BtnFull.Icon = "open"; BtnFull.Primary = true;
            BtnJobs.Text = "Jobs"; BtnJobs.Icon = "tasks";
            Controls.AddRange(new Control[] { BtnFull, BtnPreview, BtnJobs });
            BackColor = Theme.Cur.Card;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; Invalidate(); }

        protected override void OnFontChanged(EventArgs e) { nameFont = smallFont = headFont = null; base.OnFontChanged(e); }
        private Font NameFont { get { if (nameFont == null) nameFont = Theme.Semibold(Font, Font.SizeInPoints + 5f); return nameFont; } }
        private Font HeadFont { get { if (headFont == null) headFont = Theme.Semibold(Font); return headFont; } }
        private Font SmallFont { get { if (smallFont == null) smallFont = new Font(Font.FontFamily, Math.Max(7f, Font.SizeInPoints - 0.5f)); return smallFont; } }

        public FleetPc Pc { get { return pc; } }

        public void ShowPc(FleetPc p, int selectedCount, byte[] jpeg, DateTime at)
        {
            bool samePc = pc != null && p != null && pc.Id == p.Id;
            pc = p; count = selectedCount;
            if (!samePc || jpeg == null) SetFrame(null, DateTime.MinValue);
            if (jpeg != null && at != frameAt) SetFrame(jpeg, at);
            bool one = pc != null && count == 1;
            BtnPreview.Visible = BtnFull.Visible = BtnJobs.Visible = one;
            if (one)
            {
                BtnPreview.Text = pc.PreviewWanted ? "Pause preview" : "Show preview";
                BtnPreview.Icon = pc.PreviewWanted ? "pause" : "eye";
                BtnFull.Text = pc.ViewWanted ? "Stop full view" : "Full screen view";
            }
            LayoutButtons();
            Invalidate();
        }

        private void SetFrame(byte[] jpeg, DateTime at)
        {
            if (frame != null) { frame.Dispose(); frame = null; }
            frameAt = at;
            if (jpeg == null) return;
            try { using (MemoryStream ms = new MemoryStream(jpeg)) frame = new Bitmap(Image.FromStream(ms)); }
            catch (Exception) { frame = null; }
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutButtons(); }

        private int Pad { get { return Theme.S(16); } }

        private void LayoutButtons()
        {
            int w = Width - Pad * 2;
            int ph = (int)Math.Round(w * 9.0 / 16.0);
            previewRect = new Rectangle(Pad, Pad, w, ph);
            int y = previewRect.Bottom + Theme.S(12), h = Theme.S(32), g = Theme.S(6);
            int bw = (w - g * 2) / 3;
            BtnFull.SetBounds(Pad, y, bw + Theme.S(18), h);
            BtnPreview.SetBounds(BtnFull.Right + g, y, bw, h);
            BtnJobs.SetBounds(BtnPreview.Right + g, y, Width - Pad - BtnPreview.Right - g, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(t.Card)) g.FillRectangle(b, ClientRectangle);
            using (Pen p = new Pen(t.Line)) g.DrawLine(p, 0, 0, 0, Height);

            if (pc == null || count != 1) { DrawEmpty(g); return; }

            DrawPreview(g);
            int y = BtnFull.Bottom + Theme.S(18), x = Pad, w = Width - Pad * 2;
            string name = pc.Name.Length > 0 ? pc.Name : pc.Id.Substring(0, Math.Min(8, pc.Id.Length));
            TextRenderer.DrawText(g, name, NameFont, new Rectangle(x, y, w, NameFont.Height), t.Text,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            y += NameFont.Height + Theme.S(4);
            FleetPcLook look = FleetPcLook.Of(pc);
            float d = Theme.S(9);
            using (SolidBrush b = new SolidBrush(look.Color)) g.FillEllipse(b, x, y + (Font.Height - d) / 2f, d, d);
            TextRenderer.DrawText(g, look.Text, Font, new Rectangle(x + (int)d + Theme.S(7), y, w - (int)d - Theme.S(7), Font.Height), t.Text,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            y += Font.Height + Theme.S(16);

            // Details, Settings-style: a quiet label column and the value.
            string[][] rows = {
                new string[] { "Class", pc.Group.Length > 0 ? pc.Group : "None" },
                new string[] { "Site", pc.Site.Length > 0 ? pc.Site : "None" },
                new string[] { "Model", pc.Model.Length > 0 ? pc.Model : "-" },
                new string[] { "System", pc.Os.Length > 0 ? pc.Os : "-" },
                new string[] { "IP address", pc.Ip.Length > 0 ? pc.Ip : "-" },
                new string[] { "MAC", pc.Mac.Length > 0 ? pc.Mac : "-" },
                new string[] { pc.Online ? "Checked in" : "Last seen", pc.Seen == DateTime.MinValue ? "not since the console started" : FleetPcLook.Ago(pc.Seen) },
                new string[] { "Last job", pc.LastJobResult.Length > 0 ? pc.LastJobResult : "None yet" },
                new string[] { "Agent", pc.AgentVersion >= 2 ? "Up to date" : "Older agent (no previews) - re-run its install link to update" },
            };
            int lw = Theme.S(92);
            using (Pen p = new Pen(t.Line))
                foreach (string[] r in rows)
                {
                    if (y + Font.Height > Height - Pad) break;
                    TextRenderer.DrawText(g, r[0], Font, new Rectangle(x, y, lw, Font.Height), t.Sub, TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                    bool bad = r[0] == "Last job" && r[1].StartsWith("Failed", StringComparison.OrdinalIgnoreCase);
                    TextRenderer.DrawText(g, r[1], Font, new Rectangle(x + lw, y, w - lw, Font.Height), bad ? t.Bad : t.Text,
                                          TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                    y += Font.Height + Theme.S(8);
                    g.DrawLine(p, x, y - Theme.S(4), x + w, y - Theme.S(4));
                }
        }

        private void DrawEmpty(Graphics g)
        {
            Palette t = Theme.Cur;
            Rectangle r = new Rectangle(Pad, Pad, Width - Pad * 2, (int)Math.Round((Width - Pad * 2) * 9.0 / 16.0));
            using (GraphicsPath path = Theme.Round(r, Theme.S(8)))
            using (Pen p = new Pen(t.Line) { DashStyle = DashStyle.Dash })
            using (SolidBrush b = new SolidBrush(t.Win)) { g.FillPath(b, path); g.DrawPath(p, path); }
            float ic = Theme.S(36);
            Icons.Draw(g, count > 1 ? "people" : "desktop", new RectangleF(r.X + (r.Width - ic) / 2f, r.Y + r.Height / 2f - ic, ic, ic), t.Sub, t.Sub);
            string head = count > 1 ? count + " PCs selected" : "Click a PC to preview it";
            string sub = count > 1 ? "Install, deploy or set a class for all of them with the buttons above."
                                   : "Its live screen shows here. The PC shows a \"being viewed\" banner while you look.";
            TextRenderer.DrawText(g, head, HeadFont, new Rectangle(r.X, r.Y + r.Height / 2 + Theme.S(6), r.Width, HeadFont.Height), t.Text,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, sub, SmallFont, new Rectangle(r.X + Theme.S(16), r.Y + r.Height / 2 + HeadFont.Height + Theme.S(10), r.Width - Theme.S(32), SmallFont.Height * 2 + 4), t.Sub,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
        }

        private void DrawPreview(Graphics g)
        {
            Palette t = Theme.Cur;
            Rectangle r = previewRect;
            using (GraphicsPath path = Theme.Round(r, Theme.S(8)))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(24, 24, 24))) g.FillPath(b, path);
                if (frame != null)
                {
                    Region old = g.Clip;
                    g.SetClip(path);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    // Fit (letterbox) the frame into the 16:9 box.
                    float k = Math.Min(r.Width / (float)frame.Width, r.Height / (float)frame.Height);
                    float fw = frame.Width * k, fh = frame.Height * k;
                    g.DrawImage(frame, r.X + (r.Width - fw) / 2f, r.Y + (r.Height - fh) / 2f, fw, fh);
                    g.Clip = old;
                }
                using (Pen p = new Pen(t.Line)) g.DrawPath(p, path);
            }

            if (frame != null && pc.PreviewWanted)
            {
                // LIVE chip and the banner reminder, bottom-left / top-left of the picture.
                string live = "LIVE";
                Size ls = TextRenderer.MeasureText(live, SmallFont);
                Rectangle chip = new Rectangle(r.X + Theme.S(10), r.Y + Theme.S(10), ls.Width + Theme.S(18), ls.Height + Theme.S(4));
                using (GraphicsPath cp = Theme.Round(chip, Theme.S(4)))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(196, 43, 28))) g.FillPath(b, cp);
                using (SolidBrush b = new SolidBrush(Color.White)) g.FillEllipse(b, chip.X + Theme.S(6), chip.Y + (chip.Height - Theme.S(6)) / 2f, Theme.S(6), Theme.S(6));
                TextRenderer.DrawText(g, live, SmallFont, new Rectangle(chip.X + Theme.S(14), chip.Y, chip.Width - Theme.S(14), chip.Height), Color.White,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                string note = "Banner showing on " + (pc.Name.Length > 0 ? pc.Name : "the PC") + " · " + FleetPcLook.Ago(frameAt);
                Rectangle band = new Rectangle(r.X, r.Bottom - SmallFont.Height - Theme.S(10), r.Width, SmallFont.Height + Theme.S(10));
                using (GraphicsPath clip = Theme.Round(r, Theme.S(8)))
                {
                    Region old = g.Clip; g.SetClip(clip);
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.FillRectangle(b, band);
                    g.Clip = old;
                }
                TextRenderer.DrawText(g, note, SmallFont, new Rectangle(band.X + Theme.S(10), band.Y, band.Width - Theme.S(20), band.Height), Color.White,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                return;
            }

            // No picture: say why, in the middle of the dark box.
            string head, sub;
            string icon = "eye";
            if (!CanView) { head = "No preview"; sub = "Your account can't view this PC's screen."; icon = "lock"; }
            else if (!pc.Online) { head = "Offline"; sub = pc.Mac.Length > 0 ? "Use Wake to turn it on, then click it again." : "It shows here when it checks in again."; icon = "power"; }
            else if (pc.AgentVersion < 2) { head = "Update this PC's agent"; sub = "Its agent is older than live previews. Run an install link on it (or push one) to update."; icon = "update"; }
            else if (!pc.PreviewWanted) { head = "Preview paused"; sub = pc.PreviewNote.Length > 0 ? pc.PreviewNote : "Press Show preview to see the screen. The PC shows a banner while you do."; }
            else if (pc.PreviewNote.Length > 0) { head = "No preview"; sub = pc.PreviewNote; icon = "warning"; }
            else { head = "Starting preview…"; sub = "A \"being viewed\" banner is appearing on " + (pc.Name.Length > 0 ? pc.Name : "the PC") + " first."; }
            Color fg = Color.FromArgb(235, 235, 235), fs = Color.FromArgb(170, 170, 170);
            float ic = Theme.S(30);
            Icons.Draw(g, icon, new RectangleF(r.X + (r.Width - ic) / 2f, r.Y + r.Height / 2f - ic - Theme.S(6), ic, ic), fs, fs);
            TextRenderer.DrawText(g, head, HeadFont, new Rectangle(r.X, r.Y + r.Height / 2 + Theme.S(2), r.Width, HeadFont.Height), fg,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, sub, SmallFont, new Rectangle(r.X + Theme.S(18), r.Y + r.Height / 2 + HeadFont.Height + Theme.S(6), r.Width - Theme.S(36), SmallFont.Height * 3), fs,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
        }

        // A thumbnail-sized copy of the current frame, for the PC's tile.
        public Image Frame { get { return frame; } }
    }

    // "Add PCs": make an install link (with its class, site, expiry and PC limit), copy it, and see / turn off old links.
    // Also shows the console address + token for adding a PC by hand (the Backup-page tick), which still works.
    internal sealed class AddPcsDialog : FleetDialog
    {
        private readonly FleetServer server;
        private readonly FleetOperator op;
        private readonly string baseUrl;
        private readonly ComboBox cmbClass = new FluentCombo(), cmbSite = new FluentCombo(), cmbExpiry = new FluentCombo();
        private readonly NumericUpDown numMax = new NumericUpDown();
        private readonly TextBox txtLink = new TextBox(), txtCmd = new TextBox();
        private readonly FluentButton btnCreate = new FluentButton(), btnCopy = new FluentButton(), btnOff = new FluentButton();
        private readonly ListView list = new ListView();
        public string LastLink = "";

        private static readonly string[] Expiry = { "1 hour", "1 day", "7 days", "30 days", "Never" };

        public AddPcsDialog(FleetServer srv, FleetOperator who, string consoleAddress, List<string> classes, List<string> sites) : base(720)
        {
            server = srv; op = who; baseUrl = Fleet.NormalizeServerUrl(consoleAddress);
            Text = "Add PCs with an install link";
            HeadIcon = "add";
            Heading = "Add PCs with an install link";
            Subtext = "Open the link on a PC (or send it to whoever is at it) and run the installer. The PC joins this console " +
                      "in the class and site you pick here - no address or token to type. It still asks before it installs, " +
                      "and the agent stays visible.";
            BeginStack();

            FleetSection sec = new FleetSection("New link");
            int lx = Theme.S(16), fx = Theme.S(120), fw = ClientSize.Width - Pad * 2 - fx - Theme.S(16), y = sec.Top0;
            int half = (fw - Theme.S(110)) / 2;
            Label l1 = new Label { Text = "Class" }; l1.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            cmbClass.DropDownStyle = ComboBoxStyle.DropDown; cmbClass.SetBounds(fx, y, half, Theme.S(24));
            foreach (string c in classes) cmbClass.Items.Add(c);
            Label l2 = new Label { Text = "Site" }; l2.SetBounds(fx + half + Theme.S(16), y + Theme.S(3), Theme.S(40), Theme.S(20));
            cmbSite.DropDownStyle = ComboBoxStyle.DropDown; cmbSite.SetBounds(fx + half + Theme.S(60), y, fw - half - Theme.S(60), Theme.S(24));
            foreach (string s in sites) cmbSite.Items.Add(s);
            y += Theme.S(34);
            Label l3 = new Label { Text = "Expires" }; l3.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            cmbExpiry.DropDownStyle = ComboBoxStyle.DropDownList; cmbExpiry.Items.AddRange(Expiry); cmbExpiry.SelectedIndex = 2;
            cmbExpiry.SetBounds(fx, y, half, Theme.S(24));
            Label l4 = new Label { Text = "PCs" }; l4.SetBounds(fx + half + Theme.S(16), y + Theme.S(3), Theme.S(40), Theme.S(20));
            numMax.Minimum = 0; numMax.Maximum = 500; numMax.Value = 0; numMax.SetBounds(fx + half + Theme.S(60), y, Theme.S(70), Theme.S(24));
            Label l4h = new Label { Text = "0 = no limit", ForeColor = Theme.Sub }; l4h.SetBounds(numMax.Right + Theme.S(8), y + Theme.S(3), Theme.S(120), Theme.S(20));
            y += Theme.S(36);
            btnCreate.Text = "Create link"; btnCreate.Icon = "add"; btnCreate.Primary = true; btnCreate.SetBounds(fx, y, Theme.S(130), Theme.S(32));
            btnCreate.Click += delegate { Create(); };
            y += Theme.S(44);
            Label l5 = new Label { Text = "Link" }; l5.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtLink.ReadOnly = true; txtLink.SetBounds(fx, y, fw - Theme.S(96), Theme.S(24));
            btnCopy.Text = "Copy"; btnCopy.Icon = "copy"; btnCopy.SetBounds(fx + fw - Theme.S(88), y - Theme.S(4), Theme.S(88), Theme.S(32));
            btnCopy.Click += delegate { if (txtLink.Text.Length > 0) try { Clipboard.SetText(txtLink.Text); } catch (Exception) { } };
            y += Theme.S(34);
            Label l6 = new Label { Text = "Scripted" }; l6.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtCmd.ReadOnly = true; txtCmd.SetBounds(fx, y, fw, Theme.S(24));
            y += Theme.S(34);
            sec.Controls.AddRange(new Control[] { l1, cmbClass, l2, cmbSite, l3, cmbExpiry, l4, numMax, l4h, btnCreate, l5, txtLink, btnCopy, l6, txtCmd });
            StackPx(sec, y + Theme.S(2));

            FleetSection links = new FleetSection("Links you've made");
            links.Note = "turn a link off once the PCs are in";
            list.View = View.Details; list.FullRowSelect = true; list.HideSelection = false; list.MultiSelect = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable; list.BorderStyle = BorderStyle.None;
            int lw = ClientSize.Width - Pad * 2 - Theme.S(32);
            list.Columns.Add("Code", Theme.S(120)); list.Columns.Add("Class", Theme.S(110)); list.Columns.Add("Site", Theme.S(110));
            list.Columns.Add("State", lw - Theme.S(344));
            list.SetBounds(lx, links.Top0, lw, Theme.S(132));
            btnOff.Text = "Turn off link"; btnOff.Icon = "delete"; btnOff.SetBounds(lx, list.Bottom + Theme.S(10), Theme.S(140), Theme.S(32));
            btnOff.Click += delegate { TurnOff(); };
            list.SelectedIndexChanged += delegate { ShowSelected(); };
            links.Controls.AddRange(new Control[] { list, btnOff });
            StackPx(links, btnOff.Bottom + Theme.S(14));

            FleetSection hand = new FleetSection("Or add a PC by hand");
            Label h = new Label { ForeColor = Theme.Sub, AutoSize = false };
            h.Text = "On the PC: Bedrock > Backup > tick \"Also add this PC to the managed fleet\", then enter  " +
                     baseUrl.Replace("http://", "").TrimEnd('/') + "  and the token  " + server.Token + ".";
            h.SetBounds(lx, hand.Top0, lw, Theme.S(40));
            hand.Controls.Add(h);
            StackPx(hand, hand.Top0 + Theme.S(48));

            FooterButton("Done", true, DialogResult.OK, 100);
            EndStack();
            Fill();
            UpdateEnabled();
        }

        private void UpdateEnabled() { btnOff.Enabled = list.SelectedItems.Count == 1; }

        private void Create()
        {
            string cls = cmbClass.Text.Trim(), site = cmbSite.Text.Trim();
            if (!op.Owner && !op.InScope(site, cls))
            {
                MessageBox.Show(this, "You can only make links for the classes and sites you manage (" + op.ScopeText + ").",
                                "Install link", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            TimeSpan? life = null;
            switch (cmbExpiry.SelectedIndex)
            {
                case 0: life = TimeSpan.FromHours(1); break;
                case 1: life = TimeSpan.FromDays(1); break;
                case 2: life = TimeSpan.FromDays(7); break;
                case 3: life = TimeSpan.FromDays(30); break;
            }
            FleetInvite i = server.CreateInvite(cls, site, life, (int)numMax.Value, "", op.User);
            LastLink = FleetJoin.LinkFor(baseUrl, i.Code);
            Fill();
            foreach (ListViewItem it in list.Items) if ((string)it.Tag == i.Code) { it.Selected = true; it.EnsureVisible(); }
            ShowLink(i.Code);
        }

        private void ShowLink(string code)
        {
            txtLink.Text = FleetJoin.LinkFor(baseUrl, code);
            txtCmd.Text = "Bedrock.exe /join " + baseUrl + " " + code;
        }

        private void ShowSelected()
        {
            UpdateEnabled();
            if (list.SelectedItems.Count == 1) ShowLink((string)list.SelectedItems[0].Tag);
        }

        private void TurnOff()
        {
            if (list.SelectedItems.Count != 1) return;
            server.RevokeInvite((string)list.SelectedItems[0].Tag);
            Fill();
        }

        private void Fill()
        {
            list.BeginUpdate();
            list.Items.Clear();
            List<FleetInvite> all = server.Invites();
            all.Reverse();
            foreach (FleetInvite i in all)
            {
                if (!op.Owner && !op.InScope(i.Site, i.Group)) continue;
                ListViewItem it = new ListViewItem(new string[] { i.Code, i.Group.Length > 0 ? i.Group : "-", i.Site.Length > 0 ? i.Site : "-", i.StateText(DateTime.UtcNow) });
                it.Tag = i.Code;
                string why;
                if (!i.Usable(DateTime.UtcNow, out why)) it.ForeColor = Theme.Cur.Disabled;
                list.Items.Add(it);
            }
            list.EndUpdate();
            UpdateEnabled();
        }

        // Test / screenshot hook: pre-fill the class and site boxes.
        internal void Prefill(string cls, string site, int expiryIndex) { cmbClass.Text = cls; cmbSite.Text = site; cmbExpiry.SelectedIndex = expiryIndex; }
        internal void CreateForPreview() { Create(); }
    }

    // "Operators": who may use this console and what for. Owner only.
    internal sealed class OperatorsDialog : FleetDialog
    {
        private readonly FleetAccess access;
        private readonly ListView list = new ListView();
        private readonly TextBox txtUser = new TextBox();
        private readonly ComboBox cmbRole = new FluentCombo();
        private readonly RadioButton rbAll = new FluentRadio(), rbSome = new FluentRadio();
        private readonly CheckedListBox scopes = new CheckedListBox();
        private readonly FluentButton btnSave = new FluentButton(), btnRemove = new FluentButton(), btnNew = new FluentButton();

        private static readonly string[] Roles = { "View only", "View + deploy", "Full control", "Owner" };

        public OperatorsDialog(FleetAccess acc, List<string> classes, List<string> sites) : base(720)
        {
            access = acc;
            Text = "Who can use this console";
            HeadIcon = "people";
            Heading = "Who can use this console";
            Subtext = "Add the Windows accounts that may open this console and choose what each one can do, and for which sites " +
                      "or classes. PCs outside someone's sites and classes don't show on their console at all.";
            BeginStack();

            int lx = Theme.S(16), lw = ClientSize.Width - Pad * 2 - Theme.S(32);
            FleetSection people = new FleetSection("People");
            list.View = View.Details; list.FullRowSelect = true; list.HideSelection = false; list.MultiSelect = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable; list.BorderStyle = BorderStyle.None;
            list.Columns.Add("Windows account", Theme.S(210)); list.Columns.Add("Can", Theme.S(130)); list.Columns.Add("Where", lw - Theme.S(344));
            list.SetBounds(lx, people.Top0, lw, Theme.S(128));
            list.SelectedIndexChanged += delegate { Load1(); };
            people.Controls.Add(list);
            StackPx(people, list.Bottom + Theme.S(14));

            FleetSection ed = new FleetSection("Account");
            int fx = Theme.S(120), fw = lw - fx + lx, y = ed.Top0;
            Label l1 = new Label { Text = "Account" }; l1.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtUser.SetBounds(fx, y, fw - Theme.S(200), Theme.S(24));
            Label l1h = new Label { Text = "e.g. SCHOOL\\teacher7", ForeColor = Theme.Sub }; l1h.SetBounds(txtUser.Right + Theme.S(10), y + Theme.S(3), Theme.S(190), Theme.S(20));
            y += Theme.S(34);
            Label l2 = new Label { Text = "Can" }; l2.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            cmbRole.DropDownStyle = ComboBoxStyle.DropDownList; cmbRole.Items.AddRange(Roles); cmbRole.SelectedIndex = 0;
            cmbRole.SetBounds(fx, y, Theme.S(180), Theme.S(24));
            Label l2h = new Label { ForeColor = Theme.Sub, AutoSize = false }; l2h.SetBounds(cmbRole.Right + Theme.S(10), y + Theme.S(3), fw - Theme.S(190), Theme.S(20));
            cmbRole.SelectedIndexChanged += delegate { l2h.Text = RoleHint(cmbRole.SelectedIndex); rbAll.Enabled = rbSome.Enabled = scopes.Enabled = cmbRole.SelectedIndex != 3; };
            l2h.Text = RoleHint(0);
            y += Theme.S(34);
            Label l3 = new Label { Text = "Where" }; l3.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            rbAll.Text = "All PCs"; rbAll.Checked = true; rbAll.SetBounds(fx, y, Theme.S(110), Theme.S(22));
            rbSome.Text = "Only these sites and classes:"; rbSome.SetBounds(fx + Theme.S(120), y, fw - Theme.S(120), Theme.S(22));
            y += Theme.S(28);
            scopes.CheckOnClick = true; scopes.BorderStyle = BorderStyle.FixedSingle; scopes.IntegralHeight = false;
            foreach (string s in sites) scopes.Items.Add("Site: " + s);
            foreach (string c in classes) scopes.Items.Add("Class: " + c);
            scopes.SetBounds(fx, y, fw, Theme.S(96));
            scopes.ItemCheck += delegate { rbSome.Checked = true; };
            y += Theme.S(106);
            btnSave.Text = "Save account"; btnSave.Icon = "ok"; btnSave.Primary = true; btnSave.SetBounds(fx, y, Theme.S(140), Theme.S(32));
            btnNew.Text = "New"; btnNew.Icon = "add"; btnNew.SetBounds(btnSave.Right + Theme.S(8), y, Theme.S(84), Theme.S(32));
            btnRemove.Text = "Remove"; btnRemove.Icon = "delete"; btnRemove.SetBounds(btnNew.Right + Theme.S(8), y, Theme.S(100), Theme.S(32));
            btnSave.Click += delegate { SaveOne(); };
            btnNew.Click += delegate { list.SelectedItems.Clear(); Clear(); txtUser.Focus(); };
            btnRemove.Click += delegate { RemoveOne(); };
            y += Theme.S(44);
            ed.Controls.AddRange(new Control[] { l1, txtUser, l1h, l2, cmbRole, l2h, l3, rbAll, rbSome, scopes, btnSave, btnNew, btnRemove });
            StackPx(ed, y);

            FooterButton("Done", true, DialogResult.OK, 100);
            EndStack();
            Fill();
        }

        private static string RoleHint(int i)
        {
            switch (i)
            {
                case 0: return "See PCs and preview their screens.";
                case 1: return "Also install software, deploy, boot to PE, wake.";
                case 2: return "Also set classes, remove PCs, make install links.";
                default: return "Everything, everywhere, and this list.";
            }
        }

        private void Fill()
        {
            list.BeginUpdate();
            list.Items.Clear();
            foreach (FleetOperator o in access.Operators)
            {
                ListViewItem it = new ListViewItem(new string[] { o.User, o.RoleText, o.ScopeText });
                it.Tag = o.User;
                list.Items.Add(it);
            }
            list.EndUpdate();
        }

        private void Clear()
        {
            txtUser.Text = ""; cmbRole.SelectedIndex = 0; rbAll.Checked = true;
            for (int i = 0; i < scopes.Items.Count; i++) scopes.SetItemChecked(i, false);
        }

        private void Load1()
        {
            if (list.SelectedItems.Count != 1) return;
            FleetOperator o = access.Find((string)list.SelectedItems[0].Tag);
            if (o == null) return;
            Clear();
            txtUser.Text = o.User;
            cmbRole.SelectedIndex = o.Owner ? 3 : o.Can(FleetPerm.Manage) ? 2 : o.Can(FleetPerm.Deploy) ? 1 : 0;
            bool all = o.Scopes.Contains("*");
            for (int i = 0; i < scopes.Items.Count; i++)
            {
                string s = (string)scopes.Items[i];
                string key = s.StartsWith("Site: ") ? "site:" + s.Substring(6) : "class:" + s.Substring(7);
                if (o.Scopes.Exists(delegate(string x) { return string.Equals(x, key, StringComparison.OrdinalIgnoreCase); })) scopes.SetItemChecked(i, true);
            }
            rbAll.Checked = all; rbSome.Checked = !all;
        }

        private void SaveOne()
        {
            FleetOperator o = new FleetOperator { User = txtUser.Text.Trim() };
            int r = cmbRole.SelectedIndex;
            o.Owner = r == 3;
            o.Perms = r == 0 ? FleetPerm.View : r == 1 ? FleetPerm.View | FleetPerm.Deploy : FleetPerm.View | FleetPerm.Deploy | FleetPerm.Manage;
            if (o.Owner || rbAll.Checked) o.Scopes.Add("*");
            else
                foreach (object item in scopes.CheckedItems)
                {
                    string s = (string)item;
                    o.Scopes.Add(s.StartsWith("Site: ") ? "site:" + s.Substring(6) : "class:" + s.Substring(7));
                }
            if (!o.Owner && o.Scopes.Count == 0)
            {
                MessageBox.Show(this, "Pick at least one site or class, or choose All PCs.", "Operators", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string err;
            if (!access.Put(o, out err)) { MessageBox.Show(this, err, "Operators", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            Fill();
        }

        private void RemoveOne()
        {
            if (list.SelectedItems.Count != 1) return;
            string err;
            if (!access.Remove((string)list.SelectedItems[0].Tag, out err)) { MessageBox.Show(this, err, "Operators", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            Clear();
            Fill();
        }

        // Screenshot hook: select a row so the editor shows it.
        internal void SelectForPreview(int row) { if (row < list.Items.Count) list.Items[row].Selected = true; }
    }

    // What the person at a PC sees when they open an install link's installer: where it joins, what that means, and the
    // same two choices as the Backup-page tick. Nothing happens until they press "Add this PC".
    internal sealed class FleetJoinDialog : FleetDialog
    {
        private readonly CheckBox chkIcon = new FluentCheck(), chkTray = new FluentCheck();
        public bool DropIcon { get { return chkIcon.Checked; } }
        public bool ShowTray { get { return chkTray.Checked; } }

        public FleetJoinDialog(string consoleUrl, string currentConsole) : base(600)
        {
            Text = "Add this PC to the managed fleet";
            HeadIcon = "desktop";
            Heading = "Add this PC to the managed fleet?";
            Subtext = "The console at " + consoleUrl.Replace("http://", "").TrimEnd('/') + " sent this installer. " +
                      (currentConsole != null ? "This PC is managed by " + currentConsole + " now; it will move to the new console. " : "") +
                      "Once added, the console can push installs and image deploys to this PC and see its screen when it asks.";
            BeginStack();

            FleetSection what = new FleetSection("What this PC gets");
            int lx = Theme.S(16), cw = ClientSize.Width - Pad * 2 - Theme.S(32);
            string[] lines = {
                "The Bedrock agent, running as Bedrock.exe - always listed in Task Manager.",
                "A red \"being viewed\" banner on this screen whenever the console previews or views it.",
                "Installs and deploys pushed from the console run quietly in the background.",
                "You can remove it completely at any time (tray menu, or Bedrock > This PC: managed fleet).",
            };
            int y = what.Top0;
            foreach (string l in lines)
            {
                Label b = new Label { Text = "\u2022  " + l, AutoSize = false };
                b.SetBounds(lx, y, cw, Theme.S(20));
                what.Controls.Add(b);
                y += Theme.S(24);
            }
            StackPx(what, y + Theme.S(6));

            FleetSection pc = new FleetSection("On this PC");
            chkIcon.Text = "Put a Bedrock shortcut on the desktop after each deploy"; chkIcon.Checked = true;
            chkIcon.SetBounds(lx, pc.Top0, cw, Theme.S(22));
            chkTray.Text = "Show a tray icon (otherwise it runs quietly, still listed in Task Manager)"; chkTray.Checked = true;
            chkTray.SetBounds(lx, pc.Top0 + Theme.S(28), cw, Theme.S(22));
            pc.Controls.AddRange(new Control[] { chkIcon, chkTray });
            StackPx(pc, pc.Top0 + Theme.S(64));

            FooterButton("Add this PC", true, DialogResult.OK, 120);
            FooterButton("Cancel", false, DialogResult.Cancel, 90);
            EndStack();
        }
    }
}
