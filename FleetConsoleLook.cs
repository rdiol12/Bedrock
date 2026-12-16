using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Bedrock
{
    // The look of the fleet console: each managed PC as a Windows 11-style tile grouped by class, the shared dialog frame
    // (header + cards + footer) for Install / Deploy / Boot to PE / Set class, and the Jobs list. Drawing only: every
    // action still goes through FleetServerForm. Nothing here captures a screen: the only picture a tile shows is the
    // live preview of the one PC open in the console, which the agent sends only while its "being viewed" banner is up.

    // How a PC's state reads on its tile: a short label, a colour for the status dot, and an icon for the badge.
    internal struct FleetPcLook
    {
        public string Text;
        public Color Color;
        public bool Busy;

        public static FleetPcLook Of(FleetPc p)
        {
            Palette t = Theme.Cur;
            FleetPcLook l = new FleetPcLook { Color = t.Ok, Text = "Online" };
            if (!p.Online) { l.Color = t.Disabled; l.Text = "Offline"; return l; }
            if (p.ViewWanted) { l.Color = t.Bad; l.Text = "Screen open (banner on PC)"; return l; }
            if (p.PreviewWanted && p.Previewing) { l.Color = t.Bad; l.Text = "Previewing (banner on PC)"; return l; }
            if (p.Running != null)
            {
                string what = FleetServer.JobLabel(p.Running);
                l.Busy = true;
                if (p.Running.State == FleetJobState.Running) { l.Color = t.Accent; l.Text = Cap(what) + "..."; }
                else if (p.Running.State == FleetJobState.RebootPending) { l.Color = t.Warn; l.Text = "Reboot pending"; }
                else if (p.Running.State == FleetJobState.Waiting) { l.Color = t.Warn; l.Text = "Waiting for a quiet moment"; }
                else { l.Color = t.Accent; l.Text = "Job queued"; }
                return l;
            }
            if (p.Pending > 0) { l.Color = t.Accent; l.Text = p.Pending + (p.Pending == 1 ? " job queued" : " jobs queued"); l.Busy = true; return l; }
            if (p.Pe) { l.Color = t.Accent; l.Text = "Online in rescue PE"; }
            return l;
        }

        private static string Cap(string s) { return string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1); }

        // "just now", "45 s ago", "12 min ago", "5 h ago", "3 days ago".
        public static string Ago(DateTime utc)
        {
            TimeSpan d = DateTime.UtcNow - utc;
            if (d.TotalSeconds < 5) return "just now";
            if (d.TotalSeconds < 60) return (int)d.TotalSeconds + " s ago";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " min ago";
            if (d.TotalHours < 24) return (int)d.TotalHours + " h ago";
            int days = (int)d.TotalDays;
            return days + (days == 1 ? " day ago" : " days ago");
        }
    }

    // The roster: one tile per PC, under a header per class (Unassigned last). Click selects, Ctrl+click adds,
    // Shift+click selects a range, "Select all" on a class header picks the whole class, Ctrl+A everything.
    internal sealed class FleetTileView : Panel, IThemed
    {
        private sealed class Hit { public Rectangle R; public FleetPc Pc; public string Group; }

        private List<FleetPc> pcs = new List<FleetPc>();
        private readonly List<string> sel = new List<string>();
        private readonly List<Hit> hits = new List<Hit>();
        private string hoverId, hoverGroup, anchorId;
        private Font nameFont, headFont, smallFont;

        public event EventHandler SelectionChanged;
        public event EventHandler ItemActivated;   // double-click / Enter on a tile

        // Which PCs show at all: the operator's sites/classes, the site picker and the search box. Null = every PC.
        public Predicate<FleetPc> Filter;
        // The live preview frame of a PC (only the one open in the console has one), drawn in its tile's picture square.
        public Func<string, Image> ThumbOf;
        private int total;   // PCs before filtering, for the "nothing matches" state

        public FleetTileView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            AutoScroll = true;
            BackColor = Theme.Cur.Win;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Win; Invalidate(); }

        protected override void OnFontChanged(EventArgs e) { nameFont = headFont = smallFont = null; base.OnFontChanged(e); }
        private Font NameFont { get { if (nameFont == null) nameFont = Theme.Semibold(Font, Font.SizeInPoints + 1f); return nameFont; } }
        private Font HeadFont { get { if (headFont == null) headFont = Theme.Semibold(Font, Font.SizeInPoints + 2.5f); return headFont; } }
        private Font SmallFont { get { if (smallFont == null) smallFont = new Font(Font.FontFamily, Math.Max(7f, Font.SizeInPoints - 0.5f)); return smallFont; } }

        public List<string> SelectedIds { get { return new List<string>(sel); } }

        public void SetPcs(List<FleetPc> roster)
        {
            List<FleetPc> all = roster ?? new List<FleetPc>();
            total = all.Count;
            pcs = Filter == null ? all : all.FindAll(Filter);
            int before = sel.Count;
            sel.RemoveAll(delegate(string id) { return pcs.Find(delegate(FleetPc p) { return p.Id == id; }) == null; });
            Relayout();
            if (sel.Count != before) Changed();
        }

        public void ClearSelection() { if (sel.Count == 0) return; sel.Clear(); Invalidate(); Changed(); }

        private void Changed() { EventHandler h = SelectionChanged; if (h != null) h(this, EventArgs.Empty); }

        // A group is one class at one site; its key is "site\u0001class".
        internal const char KeySep = '\u0001';
        internal static string GroupKey(FleetPc p) { return p.Site + KeySep + p.Group; }
        internal static void SplitKey(string key, out string site, out string cls)
        {
            int i = key.IndexOf(KeySep);
            site = i < 0 ? "" : key.Substring(0, i);
            cls = i < 0 ? key : key.Substring(i + 1);
        }

        // Groups in display order: sites A-Z (PCs with no site last), and inside each site its classes A-Z with the PCs
        // that have no class last.
        private List<KeyValuePair<string, List<FleetPc>>> Groups()
        {
            Dictionary<string, List<FleetPc>> by = new Dictionary<string, List<FleetPc>>(StringComparer.OrdinalIgnoreCase);
            foreach (FleetPc p in pcs)
            {
                string k = GroupKey(p);
                List<FleetPc> l;
                if (!by.TryGetValue(k, out l)) by[k] = l = new List<FleetPc>();
                l.Add(p);
            }
            List<string> keys = new List<string>(by.Keys);
            keys.Sort(delegate(string a, string b)
            {
                string sa, ca, sb, cb;
                SplitKey(a, out sa, out ca); SplitKey(b, out sb, out cb);
                if ((sa.Length == 0) != (sb.Length == 0)) return sa.Length == 0 ? 1 : -1;
                int c = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                if ((ca.Length == 0) != (cb.Length == 0)) return ca.Length == 0 ? 1 : -1;
                return string.Compare(ca, cb, StringComparison.OrdinalIgnoreCase);
            });
            List<KeyValuePair<string, List<FleetPc>>> r = new List<KeyValuePair<string, List<FleetPc>>>();
            foreach (string k in keys) r.Add(new KeyValuePair<string, List<FleetPc>>(k, by[k]));
            return r;
        }

        private int TileW { get { return Theme.S(226); } }
        private int TileH { get { return Theme.S(104); } }
        private int Gap { get { return Theme.S(10); } }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }

        // Works out where every header and tile goes (in content coordinates) and the scroll height.
        private void Relayout()
        {
            hits.Clear();
            int pad = Theme.S(2), w = Math.Max(TileW, Width - SystemInformation.VerticalScrollBarWidth - Theme.S(6) - pad * 2);   // room for the scroll bar either way
            int cols = Math.Max(1, (w + Gap) / (TileW + Gap));
            int tw = (w - (cols - 1) * Gap) / cols;   // stretch tiles to fill the row
            int y = pad;
            foreach (KeyValuePair<string, List<FleetPc>> g in Groups())
            {
                int hh = HeadFont.Height + Theme.S(14);
                hits.Add(new Hit { R = new Rectangle(pad, y, w, hh), Group = g.Key });
                y += hh + Theme.S(2);
                for (int i = 0; i < g.Value.Count; i++)
                {
                    int c = i % cols, row = i / cols;
                    hits.Add(new Hit { R = new Rectangle(pad + c * (tw + Gap), y + row * (TileH + Gap), tw, TileH), Pc = g.Value[i], Group = g.Key });
                }
                int rows = (g.Value.Count + cols - 1) / cols;
                y += rows * (TileH + Gap) + Theme.S(12);
            }
            AutoScrollMinSize = new Size(0, y);
            Invalidate();
        }

        private Hit HitAt(Point client)
        {
            Point p = new Point(client.X - AutoScrollPosition.X, client.Y - AutoScrollPosition.Y);
            foreach (Hit h in hits) if (h.R.Contains(p)) return h;
            return null;
        }

        // The "Select all" link at the right of a class header.
        private Rectangle SelectAllRect(Rectangle head)
        {
            Size s = TextRenderer.MeasureText("Select all", Font);
            return new Rectangle(head.Right - s.Width - Theme.S(8), head.Y + (head.Height - s.Height) / 2, s.Width + Theme.S(4), s.Height);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Hit h = HitAt(e.Location);
            string id = h != null && h.Pc != null ? h.Pc.Id : null;
            string grp = null;
            if (h != null && h.Pc == null)
            {
                Rectangle link = SelectAllRect(h.R);
                link.Offset(AutoScrollPosition);
                if (link.Contains(e.Location)) grp = h.Group;
            }
            Cursor = grp != null ? Cursors.Hand : Cursors.Default;
            if (id != hoverId || grp != hoverGroup) { hoverId = id; hoverGroup = grp; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hoverId = null; hoverGroup = null; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            Hit h = HitAt(e.Location);
            if (h == null) { if ((ModifierKeys & Keys.Control) == 0) ClearSelection(); return; }
            if (h.Pc == null)
            {
                if (hoverGroup == null) return;
                bool add = (ModifierKeys & Keys.Control) != 0;
                if (!add) sel.Clear();
                foreach (Hit t in hits) if (t.Pc != null && t.Group == h.Group && !sel.Contains(t.Pc.Id)) sel.Add(t.Pc.Id);
                Invalidate(); Changed();
                return;
            }
            string id = h.Pc.Id;
            if ((ModifierKeys & Keys.Shift) != 0 && anchorId != null)
            {
                List<string> order = new List<string>();
                foreach (Hit t in hits) if (t.Pc != null) order.Add(t.Pc.Id);
                int a = order.IndexOf(anchorId), b = order.IndexOf(id);
                if (a >= 0 && b >= 0)
                {
                    if ((ModifierKeys & Keys.Control) == 0) sel.Clear();
                    for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) if (!sel.Contains(order[i])) sel.Add(order[i]);
                }
            }
            else if ((ModifierKeys & Keys.Control) != 0)
            {
                if (sel.Contains(id)) sel.Remove(id); else sel.Add(id);
                anchorId = id;
            }
            else
            {
                if (e.Button == MouseButtons.Right && sel.Contains(id)) return;   // keep a multi-selection for a menu
                sel.Clear(); sel.Add(id); anchorId = id;
            }
            Invalidate(); Changed();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            Hit h = HitAt(e.Location);
            if (h != null && h.Pc != null) { EventHandler a = ItemActivated; if (a != null) a(this, EventArgs.Empty); }
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Enter || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Control && e.KeyCode == Keys.A)
            {
                sel.Clear();
                foreach (Hit t in hits) if (t.Pc != null) sel.Add(t.Pc.Id);
                Invalidate(); Changed(); e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape) ClearSelection();
            else if (e.KeyCode == Keys.Enter && sel.Count > 0) { EventHandler a = ItemActivated; if (a != null) a(this, EventArgs.Empty); }
        }

        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(BackColor)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (pcs.Count == 0 && total > 0)
            {
                Rectangle r = ClientRectangle;
                TextRenderer.DrawText(g, "No PCs match", HeadFont, new Rectangle(0, r.Height / 2 - HeadFont.Height, r.Width, HeadFont.Height), t.Text,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, "Clear the search or pick another site.", Font, new Rectangle(0, r.Height / 2 + Theme.S(4), r.Width, Font.Height), t.Sub,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                return;
            }
            if (pcs.Count == 0)
            {
                Rectangle r = ClientRectangle;
                float ic = Theme.S(40);
                Icons.Draw(g, "desktop", new RectangleF((r.Width - ic) / 2f, r.Height / 2f - ic - Theme.S(16), ic, ic), t.Sub, t.Sub);
                TextRenderer.DrawText(g, "No PCs enrolled yet", HeadFont, new Rectangle(0, r.Height / 2 - Theme.S(4), r.Width, HeadFont.Height), t.Text,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, "Use Add PCs to make an install link, or tick \"Also add this PC to the managed fleet\" when you back up a PC.",
                                      Font, new Rectangle(Theme.S(20), r.Height / 2 + HeadFont.Height + Theme.S(2), r.Width - Theme.S(40), Font.Height * 2), t.Sub,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                return;
            }

            g.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);
            Dictionary<string, List<FleetPc>> byGroup = new Dictionary<string, List<FleetPc>>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<FleetPc>> kv in Groups()) byGroup[kv.Key] = kv.Value;
            foreach (Hit h in hits)
            {
                if (h.Pc == null) DrawHeader(g, h.R, h.Group, byGroup[h.Group]);
                else DrawTile(g, h.R, h.Pc);
            }
            g.ResetTransform();
        }

        private void DrawHeader(Graphics g, Rectangle r, string key, List<FleetPc> members)
        {
            string site, group;
            SplitKey(key, out site, out group);
            Palette t = Theme.Cur;
            int online = 0, busy = 0;
            foreach (FleetPc p in members) { if (p.Online) online++; if (FleetPcLook.Of(p).Busy) busy++; }
            float ic = Theme.S(18);
            Icons.Draw(g, group.Length > 0 ? "people" : "desktop", new RectangleF(r.X + Theme.S(2), r.Y + (r.Height - ic) / 2f, ic, ic), t.Sub, t.Sub);
            string name = group.Length > 0 ? group : "No class";
            int x = r.X + Theme.S(28);
            Size ns = TextRenderer.MeasureText(g, name, HeadFont, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, name, HeadFont, new Rectangle(x, r.Y, ns.Width + 2, r.Height), t.Text,
                                  TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            x += ns.Width + Theme.S(10);
            if (site.Length > 0)
            {
                // The site as a small accent chip after the class name.
                Size cs = TextRenderer.MeasureText(g, site, SmallFont, Size.Empty, TextFormatFlags.NoPadding);
                float ci = Theme.S(12);
                RectangleF chip = new RectangleF(x, r.Y + (r.Height - cs.Height - Theme.S(6)) / 2f, cs.Width + ci + Theme.S(18), cs.Height + Theme.S(6));
                using (GraphicsPath cp = Theme.Round(chip, chip.Height / 2f))
                using (SolidBrush b = new SolidBrush(Mix(t.Card, t.Accent, Theme.IsDark ? 0.22f : 0.12f))) g.FillPath(b, cp);
                Icons.Draw(g, "globe", new RectangleF(chip.X + Theme.S(7), chip.Y + (chip.Height - ci) / 2f, ci, ci), t.Accent, t.Accent);
                TextRenderer.DrawText(g, site, SmallFont, new Rectangle((int)(chip.X + ci + Theme.S(11)), (int)chip.Y, cs.Width + 2, (int)chip.Height), t.Accent,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                x = (int)chip.Right + Theme.S(10);
            }
            string meta = members.Count + (members.Count == 1 ? " PC" : " PCs") + "  ·  " + online + " online" +
                          (busy > 0 ? "  ·  " + busy + " busy" : "");
            TextRenderer.DrawText(g, meta, Font, new Rectangle(x, r.Y, Math.Max(1, r.Right - x - Theme.S(90)), r.Height), t.Sub,
                                  TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            Rectangle link = SelectAllRect(r);
            bool hot = hoverGroup == key;
            using (Font f = hot ? new Font(Font, FontStyle.Underline) : null)
                TextRenderer.DrawText(g, "Select all", f ?? Font, link, t.Accent, TextFormatFlags.Left | TextFormatFlags.NoPadding);
            using (Pen p = new Pen(t.Line)) g.DrawLine(p, r.X, r.Bottom - 1, r.Right, r.Bottom - 1);
        }

        private void DrawTile(Graphics g, Rectangle r, FleetPc p)
        {
            Palette t = Theme.Cur;
            bool selected = sel.Contains(p.Id), hover = hoverId == p.Id;
            FleetPcLook look = FleetPcLook.Of(p);
            RectangleF rf = new RectangleF(r.X, r.Y, r.Width, r.Height);
            Color fill = selected ? Mix(t.Card, t.Accent, Theme.IsDark ? 0.16f : 0.08f) : hover ? (Theme.IsDark ? t.CtlHover : t.Ctl) : t.Card;
            Theme.Card(g, rf, Theme.S(8), fill, selected ? t.Accent : t.Line);
            if (selected)
                using (GraphicsPath path = Theme.Round(RectangleF.Inflate(rf, -1f, -1f), Theme.S(7)))
                using (Pen pen = new Pen(t.Accent, 1.5f)) g.DrawPath(pen, path);

            // Device glyph on a neutral square, with the status dot as a badge (the "presence" look of Teams/Windows).
            float box = Theme.S(44), pad = Theme.S(14);
            RectangleF ib = new RectangleF(r.X + pad, r.Y + pad, box, box);
            Image thumb = ThumbOf != null ? ThumbOf(p.Id) : null;
            if (thumb != null)
            {
                // The PC open in the console: its live preview in the picture square (cropped to fill), with a red ring.
                using (GraphicsPath tp = Theme.Round(ib, Theme.S(6)))
                {
                    Region old = g.Clip;
                    g.SetClip(tp, CombineMode.Intersect);
                    float k = Math.Max(box / thumb.Width, box / (float)thumb.Height);
                    float tw0 = thumb.Width * k, th0 = thumb.Height * k;
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(thumb, ib.X + (box - tw0) / 2f, ib.Y + (box - th0) / 2f, tw0, th0);
                    g.Clip = old;
                    using (Pen pen = new Pen(t.Bad, 2f)) g.DrawPath(pen, tp);
                }
            }
            else
            {
                Theme.Card(g, ib, Theme.S(6), p.Online ? t.Ctl : t.Win, t.Line);
                float gi = box * 0.56f;
                Icons.Draw(g, p.Pe ? "usb" : "desktop", new RectangleF(ib.X + (box - gi) / 2f, ib.Y + (box - gi) / 2f, gi, gi),
                           p.Online ? t.Accent : t.Disabled, t.Disabled);
            }
            float d = Theme.S(14);
            RectangleF dot = new RectangleF(ib.Right - d * 0.7f, ib.Bottom - d * 0.7f, d, d);
            using (SolidBrush b = new SolidBrush(fill)) g.FillEllipse(b, RectangleF.Inflate(dot, Theme.S(2), Theme.S(2)));
            using (SolidBrush b = new SolidBrush(look.Color)) g.FillEllipse(b, dot);
            if (!p.Online)
                using (SolidBrush b = new SolidBrush(fill)) g.FillEllipse(b, RectangleF.Inflate(dot, -d * 0.28f, -d * 0.28f));

            int tx = (int)(ib.Right + Theme.S(12)), tw = r.Right - tx - Theme.S(12);
            int y = r.Y + Theme.S(12);
            string name = p.Name.Length > 0 ? p.Name : p.Id.Substring(0, Math.Min(8, p.Id.Length));
            TextRenderer.DrawText(g, name, NameFont, new Rectangle(tx, y, tw, NameFont.Height), p.Online ? t.Text : t.Sub,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            y += NameFont.Height + Theme.S(1);
            string sub = p.Model.Length > 0 ? p.Model : (p.Os.Length > 0 ? p.Os : "PC");
            if (p.Ip.Length > 0) sub += "  ·  " + p.Ip;
            TextRenderer.DrawText(g, sub, SmallFont, new Rectangle(tx, y, tw, SmallFont.Height), t.Sub,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

            // Status line: a small dot + what the PC is doing; under it, when it last checked in (or a failed last job).
            int sy = r.Bottom - Theme.S(14) - SmallFont.Height * 2 - Theme.S(2);
            float sd = Theme.S(8);
            using (SolidBrush b = new SolidBrush(look.Color)) g.FillEllipse(b, r.X + pad + Theme.S(1), sy + (Font.Height - sd) / 2f, sd, sd);
            TextRenderer.DrawText(g, look.Text, Font, new Rectangle((int)(r.X + pad + sd + Theme.S(7)), sy, r.Right - (int)(r.X + pad + sd + Theme.S(7)) - Theme.S(12), Font.Height),
                                  look.Busy || p.ViewWanted ? t.Text : (p.Online ? t.Text : t.Sub),
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            int ly = sy + Font.Height + Theme.S(2);
            float ci = Theme.S(12);
            bool failed = p.LastJobResult.StartsWith("failed", StringComparison.OrdinalIgnoreCase);
            Icons.Draw(g, failed ? "error" : "clock", new RectangleF(r.X + pad, ly + (SmallFont.Height - ci) / 2f, ci, ci), failed ? t.Bad : t.Sub, t.Sub);
            string last = failed ? "Last job " + p.LastJobResult : (p.Online ? "Checked in " : "Last seen ") + FleetPcLook.Ago(p.Seen);
            TextRenderer.DrawText(g, last, SmallFont, new Rectangle((int)(r.X + pad + ci + Theme.S(6)), ly, r.Right - (int)(r.X + pad + ci + Theme.S(6)) - Theme.S(12), SmallFont.Height),
                                  failed ? t.Bad : t.Sub, TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        internal static Color Mix(Color a, Color b, float k)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * k), (int)(a.G + (b.G - a.G) * k), (int)(a.B + (b.B - a.B) * k));
        }
    }

    // A row of small "chips" with fleet totals (PCs, online, busy, in PE, offline) at the top of the console.
    internal sealed class FleetSummary : Control, IThemed
    {
        private List<FleetPc> pcs = new List<FleetPc>();

        public FleetSummary()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
        }

        public void ThemeChanged() { Invalidate(); }
        public void SetPcs(List<FleetPc> l) { pcs = l ?? new List<FleetPc>(); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int online = 0, busy = 0, pe = 0;
            foreach (FleetPc p in pcs)
            {
                if (!p.Online) continue;
                online++;
                if (FleetPcLook.Of(p).Busy) busy++;
                if (p.Pe) pe++;
            }
            object[][] chips =
            {
                new object[] { pcs.Count.ToString(), pcs.Count == 1 ? "PC" : "PCs", t.Sub },
                new object[] { online.ToString(), "online", t.Ok },
                new object[] { busy.ToString(), "busy", t.Accent },
                new object[] { pe.ToString(), "in rescue PE", t.Accent },
                new object[] { (pcs.Count - online).ToString(), "offline", t.Disabled },
            };
            int x = 0, h = Height - 1;
            using (Font big = Theme.Semibold(Font, Font.SizeInPoints + 1f))
                foreach (object[] c in chips)
                {
                    if (c[1].ToString() == "in rescue PE" && pe == 0) continue;
                    string n = (string)c[0], lbl = (string)c[1];
                    Size ns = TextRenderer.MeasureText(g, n, big, Size.Empty, TextFormatFlags.NoPadding);
                    Size ls = TextRenderer.MeasureText(g, lbl, Font, Size.Empty, TextFormatFlags.NoPadding);
                    float dd = Theme.S(8);
                    int w = Theme.S(12) + (int)dd + Theme.S(8) + ns.Width + Theme.S(5) + ls.Width + Theme.S(14);
                    Theme.Card(g, new RectangleF(x, 0, w, h), h / 2f, t.Card, t.Line);
                    using (SolidBrush b = new SolidBrush((Color)c[2])) g.FillEllipse(b, x + Theme.S(12), (h - dd) / 2f, dd, dd);
                    int tx = x + Theme.S(12) + (int)dd + Theme.S(8);
                    TextRenderer.DrawText(g, n, big, new Rectangle(tx, 0, ns.Width + 2, h), t.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    tx += ns.Width + Theme.S(5);
                    TextRenderer.DrawText(g, lbl, Font, new Rectangle(tx, 0, ls.Width + 2, h), t.Sub, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    x += w + Theme.S(8);
                }
        }
    }

    // A titled Settings-style card that holds a dialog's fields. Children are drawn on the card colour.
    internal class FleetSection : Panel, IThemed
    {
        public string Title, Note;
        public bool NoteWarns;   // the note is a caution ("this disk is overwritten")
        private Font titleFont;

        public FleetSection(string title)
        {
            Title = title;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Cur.Card;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; foreach (Control c in Controls) Recolor(c); Invalidate(); }

        protected override void OnFontChanged(EventArgs e) { titleFont = null; base.OnFontChanged(e); }
        protected Font TitleFont { get { if (titleFont == null) titleFont = Theme.Semibold(Font, Font.SizeInPoints + 0.5f); return titleFont; } }

        // Where the first control goes under the title.
        public int Top0 { get { return Theme.S(14) + TitleFont.Height + Theme.S(10); } }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            Control c = e.Control;
            if (c is TextBoxBase || c is ComboBox || c is Button || c is DateTimePicker) return;
            c.BackColorChanged += delegate { if (c.BackColor != Theme.Cur.Card) c.BackColor = Theme.Cur.Card; };
            c.BackColor = Theme.Cur.Card;
        }

        private static void Recolor(Control c)
        {
            if (c is TextBoxBase || c is ComboBox || c is Button || c is DateTimePicker) return;
            c.BackColor = Theme.Cur.Card;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(g, new RectangleF(0, 0, Width, Height), Theme.S(8), t.Card, t.Line);
            Rectangle tr = new Rectangle(Theme.S(16), Theme.S(14), Width - Theme.S(32), TitleFont.Height);
            TextRenderer.DrawText(g, Title, TitleFont, tr, t.Text, TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if (!string.IsNullOrEmpty(Note))
            {
                Size s = TextRenderer.MeasureText(g, Title, TitleFont, Size.Empty, TextFormatFlags.NoPadding);
                Rectangle nr = new Rectangle(tr.X + s.Width + Theme.S(10), tr.Y, Math.Max(1, tr.Right - tr.X - s.Width - Theme.S(10)), tr.Height);
                if (NoteWarns)
                {
                    float ic = Theme.S(14);
                    Icons.Draw(g, "warning", new RectangleF(nr.X, nr.Y + (nr.Height - ic) / 2f, ic, ic), t.Warn, t.Warn);
                    nr.X += (int)ic + Theme.S(5); nr.Width = Math.Max(1, nr.Width - (int)ic - Theme.S(5));
                }
                TextRenderer.DrawText(g, Note, Font, nr, NoteWarns ? t.Warn : t.Sub, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }

        protected override void OnPaint(PaintEventArgs e) { }
    }

    // The frame every fleet dialog shares: an icon + title + one-line explanation at the top, the dialog's cards stacked
    // under it, and a footer band with the buttons on the right (the Windows 11 content-dialog layout).
    internal class FleetDialog : Form
    {
        protected string HeadIcon = "remote", Heading = "", Subtext = "";
        protected readonly int Pad;
        private int stackY;
        private readonly List<Button> footer = new List<Button>();
        private Font headFont;
        private int headH;

        public FleetDialog(int width)
        {
            Pad = Theme.S(20);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            ClientSize = new Size(Theme.S(width), Theme.S(200));
        }

        private Font HeadFont { get { if (headFont == null) headFont = Theme.Semibold(Font, Font.SizeInPoints + 4f); return headFont; } }

        // Call once the heading and subtext are set: reserves the header and returns where the first card goes.
        protected void BeginStack()
        {
            int textW = ClientSize.Width - Pad * 2 - Theme.S(56);
            Size ss;
            using (Graphics g = CreateGraphics())
                ss = TextRenderer.MeasureText(g, Subtext, Font, new Size(textW, 1000), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            headH = Pad + Math.Max(Theme.S(40), HeadFont.Height + Theme.S(4) + ss.Height) + Theme.S(16);
            stackY = headH;
        }

        // Adds a card (full width) under the previous one.
        protected void Stack(Control card, int height) { StackPx(card, Theme.S(height)); }

        // Same, with the height already in screen pixels (for a card measured from its own contents).
        protected void StackPx(Control card, int heightPx)
        {
            card.SetBounds(Pad, stackY, ClientSize.Width - Pad * 2, heightPx);
            Controls.Add(card);
            stackY = card.Bottom + Theme.S(12);
        }

        // Adds a free control (e.g. a short hint line) at the current stack position.
        protected int StackY { get { return stackY; } set { stackY = value; } }

        protected FluentButton FooterButton(string text, bool primary, DialogResult result, int width)
        {
            FluentButton b = new FluentButton { Text = text, Primary = primary, DialogResult = result };
            b.Tag = width;
            footer.Add(b);
            Controls.Add(b);
            if (primary) AcceptButton = b;
            if (result == DialogResult.Cancel) CancelButton = b;
            return b;
        }

        // Sizes the window to the stack, and places the footer buttons right-aligned in the footer band.
        protected void EndStack()
        {
            int fh = Theme.S(68);
            ClientSize = new Size(ClientSize.Width, stackY - Theme.S(12) + Theme.S(20) + fh);
            int x = ClientSize.Width - Pad, y = ClientSize.Height - fh + (fh - Theme.S(32)) / 2;
            for (int i = footer.Count - 1; i >= 0; i--)
            {
                int w = Theme.S((int)footer[i].Tag);
                x -= w;
                footer[i].SetBounds(x, y, w, Theme.S(32));
                x -= Theme.S(8);
            }
            Theme.Apply(this);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float tile = Theme.S(40);
            Icons.Tile(g, HeadIcon, Icons.Blue, new RectangleF(Pad, Pad, tile, tile), Theme.S(8));
            int tx = Pad + Theme.S(56), tw = ClientSize.Width - tx - Pad;
            TextRenderer.DrawText(g, Heading, HeadFont, new Rectangle(tx, Pad - Theme.S(2), tw, HeadFont.Height), t.Text,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, Subtext, Font, new Rectangle(tx, Pad + HeadFont.Height + Theme.S(2), tw, Theme.S(200)), t.Sub,
                                  TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak);
            // Footer band.
            int fh = Theme.S(68);
            Rectangle band = new Rectangle(0, ClientSize.Height - fh, ClientSize.Width, fh);
            using (SolidBrush b = new SolidBrush(Theme.IsDark ? t.Page : t.Card)) g.FillRectangle(b, band);
            using (Pen p = new Pen(t.Line)) g.DrawLine(p, 0, band.Y, band.Width, band.Y);
        }
    }

    // One PC's jobs as rows: a state icon, the job and when, and a coloured state on the right. Single selection.
    internal sealed class FleetJobList : Panel, IThemed
    {
        private List<FleetJob> jobs = new List<FleetJob>();
        private string selId, hoverId;
        private Font boldFont, smallFont;
        public event EventHandler SelectionChanged;

        public FleetJobList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            AutoScroll = true; TabStop = true;
            BackColor = Theme.Cur.Card;
        }

        public void ThemeChanged() { BackColor = Theme.Cur.Card; Invalidate(); }
        protected override void OnFontChanged(EventArgs e) { boldFont = smallFont = null; base.OnFontChanged(e); }
        private Font BoldFont { get { if (boldFont == null) boldFont = Theme.Semibold(Font); return boldFont; } }
        private Font SmallFont { get { if (smallFont == null) smallFont = new Font(Font.FontFamily, Math.Max(7f, Font.SizeInPoints - 0.5f)); return smallFont; } }

        public string SelectedId { get { return selId; } }
        private int RowH { get { return Theme.S(58); } }

        public void SetJobs(List<FleetJob> l)
        {
            jobs = l ?? new List<FleetJob>();
            if (selId != null && jobs.Find(delegate(FleetJob j) { return j.Id == selId; }) == null) selId = null;
            AutoScrollMinSize = new Size(0, jobs.Count * RowH);
            Invalidate();
        }

        private int IndexAt(Point p) { int i = (p.Y - AutoScrollPosition.Y) / RowH; return i >= 0 && i < jobs.Count ? i : -1; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e); Focus();
            int i = IndexAt(e.Location);
            selId = i >= 0 ? jobs[i].Id : null;
            Invalidate();
            EventHandler h = SelectionChanged; if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = IndexAt(e.Location);
            string id = i >= 0 ? jobs[i].Id : null;
            if (id != hoverId) { hoverId = id; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hoverId = null; Invalidate(); }
        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        // Icon, colour and the word for a job's state.
        private static void Look(FleetJob j, out string icon, out Color c, out string word)
        {
            Palette t = Theme.Cur;
            switch (j.State)
            {
                case FleetJobState.Done: icon = "ok"; c = t.Ok; word = "Applied"; break;
                case FleetJobState.Failed: icon = "error"; c = t.Bad; word = "Failed"; break;
                case FleetJobState.Running: icon = "update"; c = t.Accent; word = "Running"; break;
                case FleetJobState.Waiting: icon = "clock"; c = t.Warn; word = "Waiting"; break;
                case FleetJobState.RebootPending: icon = "power"; c = t.Warn; word = "Reboot pending"; break;
                default: icon = "history"; c = t.Sub; word = "Queued"; break;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            using (SolidBrush b = new SolidBrush(BackColor)) g.FillRectangle(b, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (jobs.Count == 0)
            {
                TextRenderer.DrawText(g, "No jobs on this PC yet. Use Install software or Deploy image to send one.", Font,
                                      ClientRectangle, t.Sub, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }
            int w = ClientSize.Width;
            for (int i = 0; i < jobs.Count; i++)
            {
                FleetJob j = jobs[i];
                int y = i * RowH + AutoScrollPosition.Y;
                if (y + RowH < 0 || y > Height) continue;
                Rectangle row = new Rectangle(0, y, w, RowH);
                bool sel = j.Id == selId, hot = j.Id == hoverId;
                if (sel || hot)
                    Theme.FillRound(g, sel ? FleetTileView.Mix(t.Card, t.Accent, Theme.IsDark ? 0.18f : 0.09f) : (Theme.IsDark ? t.CtlHover : t.Ctl),
                                    new RectangleF(Theme.S(4), y + Theme.S(3), w - Theme.S(8), RowH - Theme.S(6)), Theme.S(6));
                if (sel) Theme.FillRound(g, t.Accent, new RectangleF(Theme.S(4), y + RowH / 2f - Theme.S(8), Theme.S(3), Theme.S(16)), Theme.S(1.5f));

                string icon, word; Color c;
                Look(j, out icon, out c, out word);
                float d = Theme.S(32);
                RectangleF circ = new RectangleF(Theme.S(16), y + (RowH - d) / 2f, d, d);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(Theme.IsDark ? 50 : 30, c))) g.FillEllipse(b, circ);
                float ic = Theme.S(18);
                Icons.Draw(g, icon, new RectangleF(circ.X + (d - ic) / 2f, circ.Y + (d - ic) / 2f, ic, ic), c, c);

                // State pill on the right.
                Size ws = TextRenderer.MeasureText(g, word, SmallFont, Size.Empty, TextFormatFlags.NoPadding);
                int pw = ws.Width + Theme.S(20), ph = SmallFont.Height + Theme.S(8);
                RectangleF pill = new RectangleF(w - Theme.S(16) - pw, y + (RowH - ph) / 2f, pw, ph);
                Theme.FillRound(g, Color.FromArgb(Theme.IsDark ? 46 : 26, c), pill, ph / 2f);
                TextRenderer.DrawText(g, word, SmallFont, Rectangle.Round(pill), c == t.Sub ? t.Text : c,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                int tx = (int)circ.Right + Theme.S(14), tw = (int)pill.X - tx - Theme.S(12);
                int ty = y + (RowH - BoldFont.Height - SmallFont.Height - Theme.S(3)) / 2;
                string title = FleetServer.JobLabel(j);
                if (title.Length > 0) title = char.ToUpperInvariant(title[0]) + title.Substring(1);
                TextRenderer.DrawText(g, title, BoldFont, new Rectangle(tx, ty, tw, BoldFont.Height), t.Text,
                                      TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                string detail = FleetJobsForm.WhenText(j);
                string res = j.State == FleetJobState.Waiting && j.WaitReason.Length > 0 ? j.WaitReason
                           : j.State == FleetJobState.Queued ? j.TimingText() : j.Result;
                if (!string.IsNullOrEmpty(res)) detail += "  ·  " + res;
                TextRenderer.DrawText(g, detail, SmallFont, new Rectangle(tx, ty + BoldFont.Height + Theme.S(3), tw, SmallFont.Height), t.Sub,
                                      TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                if (i < jobs.Count - 1 && !sel)
                    using (Pen p = new Pen(t.Line)) g.DrawLine(p, tx, y + RowH - 1, w - Theme.S(16), y + RowH - 1);
            }
        }
    }

    // A plain card wrapper for a control that fills it (the Jobs list, the activity log).
    internal sealed class FleetCardHost : Panel, IThemed
    {
        public FleetCardHost()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Padding = new Padding(Theme.S(6));
            BackColor = Theme.Cur.Card;
        }
        public void ThemeChanged() { BackColor = Theme.Cur.Card; foreach (Control c in Controls) if (!(c is IThemed)) c.BackColor = Theme.Cur.Card; Invalidate(); }

        // Children (a caption, a borderless log) sit on the card colour whatever the theme pass gives them.
        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            Control c = e.Control;
            if (c is IThemed) return;
            c.BackColorChanged += delegate { if (c.BackColor != Theme.Cur.Card) c.BackColor = Theme.Cur.Card; };
            c.BackColor = Theme.Cur.Card;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            using (SolidBrush b = new SolidBrush(Parent != null ? Parent.BackColor : t.Win)) e.Graphics.FillRectangle(b, ClientRectangle);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(e.Graphics, new RectangleF(0, 0, Width, Height), Theme.S(8), t.Card, t.Line);
        }
        protected override void OnPaint(PaintEventArgs e) { }
    }
}
