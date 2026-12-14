using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace DriveCloner
{
    // The Home page: four big task tiles, the drives drawn as partition maps, and a network card.
    internal sealed class HomeView : Control, IThemed
    {
        private sealed class Tile { public string Icon, Title, Sub, Page; public Color Color; public Rectangle Bounds; }
        private sealed class Seg
        {
            public double Share; public int Index = -2; public double UsedShare = -1;   // Index: -2 unallocated, -1 system
            public PartInfo Part;                     // null for unallocated space
            public long FreeBytes = -1, Size;
            public bool Protected; public string Why = "";
            public RectangleF Bounds;                 // where it was last drawn
        }
        private sealed class DiskRow
        {
            public string Title = "", Legend = ""; public List<Seg> Segs = new List<Seg>();
            public DiskInfo Disk; public bool Protected; public string Why = "";
            public long Unallocated;
            public Rectangle Bounds;                  // the whole row, as last drawn
        }

        // The flyout that opens on a drive or a partition: Windows 11 context-menu look, painted on top of the page.
        private sealed class MenuItem
        {
            public string Icon, Text, Action, Note = "";
            public bool Enabled = true, Danger, Header, Separator;
            public Rectangle Bounds;
        }

        private readonly List<Tile> tiles = new List<Tile>();
        private List<DiskRow> disks = new List<DiskRow>();
        private int moreDisks;
        private int hover = -1;
        private Font bold, big;
        public event Action<string> Navigate;   // argument: the page's title
        public Action OpenNetwork;
        // A drive action picked on Home: action, disk, partition (null = the whole disk or its free space).
        public event Action<string, DiskInfo, PartInfo> DriveAction;

        private DiskRow selRow; private Seg selSeg;              // what the open menu is about
        private readonly List<MenuItem> menu = new List<MenuItem>();
        private Rectangle menuRect;
        private int menuHover = -1, rowHover = -1;
        private Seg segHover;

        // Partitions in shades of the accent colour (like Settings > Storage), system partitions in grey.
        private static Color PartColor(int n)
        {
            Color a = Theme.Cur.Accent, w = Theme.IsDark ? Color.Black : Color.White;
            float k = (n % 3) * 0.28f;
            return Color.FromArgb(255, (int)(a.R + (w.R - a.R) * k), (int)(a.G + (w.G - a.G) * k), (int)(a.B + (w.B - a.B) * k));
        }
        private static Color SystemPart { get { return Theme.IsDark ? Color.FromArgb(120, 120, 120) : Color.FromArgb(150, 150, 150); } }

        public HomeView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            tiles.Add(new Tile { Icon = "backup", Title = "Back up", Sub = "Save a drive into one file", Page = "Back up a drive", Color = Icons.Green });
            tiles.Add(new Tile { Icon = "restore", Title = "Restore", Sub = "Put a backup back onto a drive", Page = "Restore a backup", Color = Icons.Orange });
            tiles.Add(new Tile { Icon = "clone", Title = "Copy drive", Sub = "Sector by sector, drive to drive", Page = "Copy drive to drive", Color = Icons.Purple });
            tiles.Add(new Tile { Icon = "usb", Title = "Boot USB", Sub = "Make a multi-boot rescue stick", Page = "Boot USB (multi-boot)", Color = Icons.Pink });
            NetMonitor.Changed += OnNetChanged;
        }

        private void OnNetChanged(object sender, EventArgs e) { Invalidate(); }
        public void ThemeChanged() { Invalidate(); }

        private Font Bold { get { if (bold == null) bold = Theme.Semibold(Font); return bold; } }
        private Font Big { get { if (big == null) big = Theme.Semibold(Font, Font.SizeInPoints + 2f); return big; } }
        protected override void OnFontChanged(EventArgs e)
        {
            if (bold != null) { bold.Dispose(); bold = null; }
            if (big != null) { big.Dispose(); big = null; }
            base.OnFontChanged(e);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { NetMonitor.Changed -= OnNetChanged; if (bold != null) bold.Dispose(); if (big != null) big.Dispose(); }
            base.Dispose(disposing);
        }

        // Called with the fresh drive list whenever it changes. Free space is read here (once), not while painting.
        public void SetDisks(List<DiskInfo> list)
        {
            bool pe = WinPeBuilder.IsWinPe();
            char appLetter = '\0';
            try { string a = Path.GetPathRoot(Application.ExecutablePath); if (a != null && a.Length >= 2 && a[1] == ':') appLetter = char.ToUpperInvariant(a[0]); } catch (Exception) { }
            List<DiskRow> rows = new List<DiskRow>();
            foreach (DiskInfo d in list ?? new List<DiskInfo>())
            {
                DiskRow r = new DiskRow();
                r.Disk = d;
                if (d.HostsWindows && !pe) { r.Protected = true; r.Why = "This PC's running Windows is here"; }
                r.Title = "Disk " + d.Number + "  -  " + (d.Name.Length > 0 ? d.Name : "Unknown drive") + "  -  " + Util.Size(d.Size);
                double total = Math.Max(1, d.Size), covered = 0;
                List<string> legend = new List<string>();
                int n = 0;
                foreach (PartInfo p in d.Parts)
                {
                    Seg s = new Seg();
                    s.Part = p; s.Size = p.Size;
                    s.Share = Math.Max(0, p.Size) / total; covered += s.Share;
                    if (!pe && p.Letter != '\0' && p.Letter == RunningLetter()) { s.Protected = true; s.Why = "It is this PC's running Windows"; }
                    else if (p.Letter != '\0' && p.Letter == appLetter && !pe) { s.Protected = true; s.Why = "DriveCloner is running from it"; }
                    else if (pe && p.Letter != '\0' && PartitionTable.IsRescueStick(p.Letter)) { s.Protected = true; s.Why = "It is the rescue USB this PC started from"; }
                    if (s.Protected && !r.Protected) { r.Protected = true; r.Why = p.Letter + ": - " + s.Why.Substring(0, 1).ToLowerInvariant() + s.Why.Substring(1); }
                    s.Index = p.Letter == '\0' ? -1 : n++;
                    if (p.Letter != '\0')
                    {
                        string text = p.Letter + ":" + (p.Label.Length > 0 ? " " + p.Label : "");
                        long[] sp = SpaceOf(p.Letter);
                        if (sp != null && sp[0] > 0)
                        {
                            s.UsedShare = 1.0 - (double)sp[1] / sp[0];
                            s.FreeBytes = sp[1];
                            text += " (" + Util.Size(sp[1]) + " free)";
                        }
                        legend.Add(text);
                    }
                    r.Segs.Add(s);
                }
                if (covered < 0.995) { r.Segs.Add(new Seg { Share = 1.0 - covered, Size = (long)((1.0 - covered) * total) }); r.Unallocated = (long)((1.0 - covered) * total); }   // unallocated
                r.Legend = legend.Count > 0 ? string.Join("     ", legend.ToArray())
                         : d.Parts.Count == 0 ? "Blank - no partitions" : d.Parts.Count + " partition(s), none with a drive letter";
                if (d.HostsWindows) r.Legend += "     (this Windows)";
                rows.Add(r);
            }
            moreDisks = Math.Max(0, rows.Count - 8);
            if (rows.Count > 8) rows.RemoveRange(8, rows.Count - 8);
            disks = rows;
            CloseMenu();
            Invalidate();
        }

        // { total, free } bytes of a drive letter, or null. Screenshots swap in made-up numbers.
        internal static Func<char, long[]> SpaceOf = delegate(char letter)
        {
            try
            {
                DriveInfo di = new DriveInfo(letter + ":\\");
                if (di.IsReady && di.TotalSize > 0) return new long[] { di.TotalSize, di.TotalFreeSpace };
            }
            catch (Exception) { }
            return null;
        };

        internal static Func<char> RunningLetter = RunningWindowsLetter;   // screenshots: a made-up "C"
        private static char RunningWindowsLetter()
        {
            try { string w = Environment.GetFolderPath(Environment.SpecialFolder.Windows); return string.IsNullOrEmpty(w) ? '\0' : char.ToUpperInvariant(w[0]); }
            catch (Exception) { return '\0'; }
        }

        // ---- layout ----
        private int Pad { get { return Theme.S(12); } }
        private int TileH { get { return Theme.S(88); } }
        private Rectangle DrivesCard { get { int y = Theme.S(6) + TileH + Theme.S(10); int w = (int)((Width - 2 * Pad - Theme.S(10)) * 0.62f); return new Rectangle(Pad, y, w, Height - y - Theme.S(8)); } }
        private Rectangle NetCard { get { Rectangle d = DrivesCard; int x = d.Right + Theme.S(10); return new Rectangle(x, d.Y, Width - Pad - x, d.Height); } }

        private void LayoutTiles()
        {
            int gap = Theme.S(10), w = (Width - 2 * Pad - 3 * gap) / 4;
            for (int i = 0; i < tiles.Count; i++) tiles[i].Bounds = new Rectangle(Pad + i * (w + gap), Theme.S(6), w, TileH);
        }

        // 0-3 = tiles, 4 = network card, -1 = nothing.
        private int Hit(Point p)
        {
            LayoutTiles();
            for (int i = 0; i < tiles.Count; i++) if (tiles[i].Bounds.Contains(p)) return i;
            return NetCard.Contains(p) ? 4 : -1;
        }

        private int RowAt(Point p) { for (int i = 0; i < disks.Count; i++) if (disks[i].Bounds.Contains(p)) return i; return -1; }
        private static Seg SegAt(DiskRow r, Point p)
        {
            if (r == null) return null;
            foreach (Seg s in r.Segs) { RectangleF b = s.Bounds; b.Inflate(0, Theme.S(4)); if (b.Contains(p)) return s; }
            return null;
        }
        private int MenuAt(Point p)
        {
            if (!menuRect.Contains(p)) return -1;
            for (int i = 0; i < menu.Count; i++) if (!menu[i].Header && !menu[i].Separator && menu[i].Bounds.Contains(p)) return i;
            return -1;
        }
        private bool MenuOpen { get { return menu.Count > 0; } }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (MenuOpen && menuRect.Contains(e.Location))
            {
                int m = MenuAt(e.Location);
                if (m != menuHover) { menuHover = m; Invalidate(); }
                Cursor = m >= 0 && menu[m].Enabled ? Cursors.Hand : Cursors.Default;
                base.OnMouseMove(e); return;
            }
            if (menuHover != -1) { menuHover = -1; Invalidate(); }
            int h = Hit(e.Location), r = h < 0 ? RowAt(e.Location) : -1;
            Seg sg = r >= 0 ? SegAt(disks[r], e.Location) : null;
            if (h != hover || r != rowHover || sg != segHover) { hover = h; rowHover = r; segHover = sg; Invalidate(); }
            Cursor = h >= 0 || r >= 0 ? Cursors.Hand : Cursors.Default;
            base.OnMouseMove(e);
        }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; rowHover = -1; segHover = null; menuHover = -1; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            Focus();
            if (MenuOpen)
            {
                if (menuRect.Contains(e.Location))
                {
                    int m = MenuAt(e.Location);
                    if (m >= 0 && menu[m].Enabled) Pick(menu[m]);
                    base.OnMouseClick(e); return;
                }
                bool sameSpot = false;
                int rr = RowAt(e.Location);
                if (rr >= 0 && disks[rr] == selRow && SegAt(selRow, e.Location) == selSeg) sameSpot = true;
                CloseMenu();
                if (sameSpot) { base.OnMouseClick(e); return; }   // a second click on the same drive just closes the menu
            }
            int h = Hit(e.Location);
            if (h >= 0 && h < tiles.Count) { if (Navigate != null) Navigate(tiles[h].Page); }
            else if (h == 4 && OpenNetwork != null) OpenNetwork();
            else
            {
                int r = RowAt(e.Location);
                if (r >= 0) OpenMenu(disks[r], SegAt(disks[r], e.Location), e.Location);
            }
            base.OnMouseClick(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            return MenuOpen && (k == Keys.Up || k == Keys.Down || k == Keys.Enter || k == Keys.Escape) || base.IsInputKey(keyData);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (MenuOpen)
            {
                if (e.KeyCode == Keys.Escape) { CloseMenu(); e.Handled = true; }
                else if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
                {
                    int step = e.KeyCode == Keys.Down ? 1 : -1, i = menuHover;
                    for (int n = 0; n < menu.Count; n++)
                    {
                        i = (i + step + menu.Count) % menu.Count;
                        if (!menu[i].Header && !menu[i].Separator && menu[i].Enabled) { menuHover = i; break; }
                    }
                    Invalidate(); e.Handled = true;
                }
                else if (e.KeyCode == Keys.Enter && menuHover >= 0 && menu[menuHover].Enabled) { Pick(menu[menuHover]); e.Handled = true; }
            }
            base.OnKeyDown(e);
        }
        protected override void OnVisibleChanged(EventArgs e) { if (!Visible) CloseMenu(); base.OnVisibleChanged(e); }

        private void Pick(MenuItem m)
        {
            DiskInfo d = selRow != null ? selRow.Disk : null;
            PartInfo p = selSeg != null ? selSeg.Part : null;
            CloseMenu();
            if (DriveAction != null && d != null) DriveAction(m.Action, d, p);
        }

        public void CloseMenu()
        {
            if (!MenuOpen && selRow == null) return;
            menu.Clear(); selRow = null; selSeg = null; menuHover = -1; menuRect = Rectangle.Empty;
            Invalidate();
        }

        private MenuItem Item(string icon, string text, string action) { MenuItem m = new MenuItem { Icon = icon, Text = text, Action = action }; menu.Add(m); return m; }
        private void Head(string text, string note) { menu.Add(new MenuItem { Header = true, Text = text, Note = note ?? "" }); }
        private void Sep() { menu.Add(new MenuItem { Separator = true }); }

        // What can be done to this disk / partition. Locked items stay in the list, greyed, so the reason is visible.
        private void BuildMenu(DiskRow r, Seg s)
        {
            menu.Clear();
            DiskInfo d = r.Disk;
            bool pe = WinPeBuilder.IsWinPe(), mbr = (d.Style ?? "").ToUpperInvariant().Contains("MBR");
            bool blank = (d.Style ?? "").ToLowerInvariant() == "blank" || (d.Style ?? "").ToUpperInvariant() == "RAW";
            bool usable = !d.IsOffline && !d.IsReadOnly && !blank;
            if (s != null && s.Part != null)
            {
                PartInfo p = s.Part;
                string name = p.Letter != '\0' ? p.Letter + ":" + (p.Label.Length > 0 ? "  " + p.Label : "") : (p.Label.Length > 0 ? p.Label : "Partition " + p.Number);
                string facts = s.FreeBytes >= 0 ? Util.Size(s.FreeBytes) + " free of " + Util.Size(p.Size) : Util.Size(p.Size) + (p.Letter == '\0' ? "  -  no drive letter" : "");
                Head(name, s.Protected ? s.Why + " - locked" : facts);
                MenuItem browse = Item("folderopen", p.Letter != '\0' ? "Browse and copy files..." : "Browse files (needs a drive letter)", "browse");
                browse.Enabled = p.Letter != '\0';
                if (p.Letter != '\0' && !pe) Item("open", "Open in File Explorer", "open");
                MenuItem f = Item("eraser", "Format...", "format");
                f.Enabled = usable && !s.Protected;
                Item("tag", "Change drive letter...", "letter").Enabled = usable && !(s.Protected && p.Letter != '\0');
                Item("resize", "Resize (shrink / extend)...", "resize").Enabled = usable;
                if (mbr) Item("flag", "Set active (Legacy boot)...", "active").Enabled = usable;
                MenuItem del = Item("delete", "Delete partition...", "delete");
                del.Enabled = usable && !s.Protected; del.Danger = true;
                Sep();
            }
            else if (s != null)
            {
                Head("Unallocated space", Util.Size(s.Size) + " not used by any partition");
                Item("add", "Create a partition here...", "create").Enabled = usable;
                Sep();
            }
            Head("Disk " + d.Number + "  -  " + (d.Name.Length > 0 ? d.Name : "Unknown drive"),
                 r.Protected ? r.Why + " - locked" : Util.Size(d.Size) + "  -  " + (blank ? "not initialized" : d.Style) + (d.Bus.Length > 0 ? "  -  " + d.Bus : ""));
            if (d.IsOffline || d.IsReadOnly) Item("ok", "Bring online / make writable", "online");
            if (s == null && r.Unallocated >= 8L * 1024 * 1024 && usable) Item("add", "Create a partition in the free space...", "create");
            if (s == null) Item("folderopen", "Browse and copy files...", "browse").Enabled = d.Parts.Exists(delegate(PartInfo q) { return q.Letter != '\0'; });
            Item("backup", "Back up this drive", "backup").Enabled = !blank && d.Parts.Count > 0;
            Item("clone", "Copy to another drive", "copy").Enabled = !blank && d.Parts.Count > 0;
            Item("gauge", "Check health", "health");
            Item("tools", "Open in partition manager", "manager");
            Sep();
            if (!blank) Item("swap", mbr ? "Convert to GPT..." : "Convert to MBR...", "convert").Enabled = !r.Protected && !d.IsReadOnly;
            MenuItem er = Item("eraser", blank ? "Initialize disk..." : "Reset disk (erase everything)...", "erase");
            er.Enabled = !r.Protected && !d.IsReadOnly; er.Danger = !blank;
            if (!blank)
            {
                MenuItem wipe = Item("delete", "Wipe disk securely (write zeros)...", "wipe");
                wipe.Enabled = !r.Protected && !d.IsReadOnly; wipe.Danger = true;
            }
        }

        private int ItemH { get { return Theme.S(30); } }
        private int HeadH(MenuItem m) { return m.Note.Length > 0 ? Theme.S(44) : Theme.S(28); }

        private void OpenMenu(DiskRow r, Seg s, Point at)
        {
            selRow = r; selSeg = s;
            BuildMenu(r, s);
            int w = Theme.S(300), h = Theme.S(8);
            foreach (MenuItem m in menu) h += m.Separator ? Theme.S(9) : m.Header ? HeadH(m) : ItemH;
            h += Theme.S(4);
            // beside the click, level with the drive's row; moved up as far as it needs to fit
            int x = at.X + Theme.S(14), y = r.Bounds.Y;
            if (x + w > Width - Theme.S(6)) x = Width - Theme.S(6) - w;
            if (y + h > Height - Theme.S(6)) y = Math.Max(Theme.S(6), Height - Theme.S(6) - h);
            menuRect = new Rectangle(Math.Max(Theme.S(6), x), y, w, h);
            int iy = menuRect.Y + Theme.S(4);
            foreach (MenuItem m in menu)
            {
                int ih = m.Separator ? Theme.S(9) : m.Header ? HeadH(m) : ItemH;
                m.Bounds = new Rectangle(menuRect.X + Theme.S(4), iy, menuRect.Width - Theme.S(8), ih);
                iy += ih;
            }
            menuHover = -1;
            Invalidate();
        }

        // Test hook (screenshots): open the menu of disk row `row`, on partition `seg` (-1 = the disk itself).
        internal void OpenMenuForTest(int row, int seg)
        {
            if (row < 0 || row >= disks.Count) return;
            using (Bitmap b = new Bitmap(Math.Max(1, Width), Math.Max(1, Height))) DrawToBitmap(b, ClientRectangle);   // lays out the rows
            DiskRow r = disks[row];
            Seg s = seg >= 0 && seg < r.Segs.Count ? r.Segs[seg] : null;
            Point at = s != null ? new Point((int)(s.Bounds.X + s.Bounds.Width / 2), (int)s.Bounds.Bottom) : new Point(r.Bounds.X + Theme.S(120), r.Bounds.Bottom);
            OpenMenu(r, s, at);
        }
        internal void HoverMenuForTest(int index) { menuHover = index; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Page);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            LayoutTiles();
            int rad = Theme.S(6);

            for (int i = 0; i < tiles.Count; i++)
            {
                Tile tl = tiles[i];
                Theme.Card(g, tl.Bounds, rad, hover == i ? t.CtlHover : t.Card, t.Line);
                int ic = Theme.S(40);
                RectangleF box = new RectangleF(tl.Bounds.X + Theme.S(12), tl.Bounds.Y + Theme.S(12), ic, ic);
                Icons.Tile(g, tl.Icon, tl.Color, box, Theme.S(6));
                int tx = (int)box.Right + Theme.S(10), tw = tl.Bounds.Right - tx - Theme.S(8);
                Theme.Write(g, tl.Title, Big, t.Text, new Rectangle(tx, tl.Bounds.Y + Theme.S(10), tw, Theme.S(24)), false);
                Theme.Write(g, tl.Sub, Font, t.Sub, new Rectangle(tx, tl.Bounds.Y + Theme.S(36), tw, Theme.S(44)), true);
            }

            // ---- drives ----
            Rectangle dc = DrivesCard;
            Theme.Card(g, dc, rad, t.Card, t.Line);
            int ix = dc.X + Theme.S(14), iw = dc.Width - Theme.S(28);
            Theme.Write(g, "Drives", Bold, t.Text, new Rectangle(ix, dc.Y + Theme.S(8), iw, Theme.S(20)), false);
            foreach (DiskRow r0 in disks) r0.Bounds = Rectangle.Empty;
            int rowH = Theme.S(58), y = dc.Y + Theme.S(32);
            int fits = Math.Max(1, (dc.Bottom - y) / rowH), hidden = moreDisks + Math.Max(0, disks.Count - fits);
            if (hidden > 0 || disks.Count > 0)
                TextRenderer.DrawText(g, hidden > 0 ? "+" + hidden + " more on the task pages" : "Click a drive for options", Font, new Rectangle(ix, dc.Y + Theme.S(8), iw, Theme.S(20)), t.Sub,
                                      TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int drawn = 0;
            if (disks.Count == 0)
                Theme.Write(g, "No drives found yet. Plug one in and it shows up here.", Font, t.Sub, new Rectangle(ix, y, iw, Theme.S(20)), false);
            foreach (DiskRow r in disks)
            {
                if (drawn++ >= fits) break;
                r.Bounds = new Rectangle(ix - Theme.S(8), y - Theme.S(4), iw + Theme.S(16), rowH - Theme.S(2));
                int rowIndex = disks.IndexOf(r);
                if (r == selRow || rowIndex == rowHover)
                    Theme.FillRound(g, r == selRow ? t.NavSel : t.NavHover, r.Bounds, Theme.S(4));
                if (r == selRow)
                    Theme.FillRound(g, t.Accent, new RectangleF(r.Bounds.X, r.Bounds.Y + Theme.S(8), Theme.S(3), r.Bounds.Height - Theme.S(16)), Theme.S(2));
                Theme.Write(g, r.Title, Font, t.Text, new Rectangle(ix, y, iw, Theme.S(18)), false);
                if (r.Protected)
                    TextRenderer.DrawText(g, "Protected", Font, new Rectangle(ix, y, iw, Theme.S(18)), t.Sub,
                                          TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                RectangleF bar = new RectangleF(ix, y + Theme.S(20), iw, Theme.S(12));
                Region old = g.Clip;
                using (GraphicsPath clip = Theme.Round(bar, Theme.S(4)))
                {
                    g.SetClip(clip, CombineMode.Intersect);
                    using (SolidBrush free = new SolidBrush(t.Free)) g.FillRectangle(free, bar);
                    // Every partition gets at least a sliver so small EFI / recovery partitions stay visible.
                    float minW = Theme.S(5), gapW = Math.Max(1, Theme.S(2)), x = bar.X;
                    double shareSum = 0; int small = 0;
                    foreach (Seg s in r.Segs) { if (s.Share * bar.Width < minW) small++; else shareSum += s.Share; }
                    float room = bar.Width - small * minW;
                    foreach (Seg s in r.Segs)
                    {
                        float w = s.Share * bar.Width < minW ? minW : (float)(s.Share / Math.Max(1e-9, shareSum) * room);
                        RectangleF sr = new RectangleF(x, bar.Y, Math.Max(1, w - gapW), bar.Height);
                        s.Bounds = sr;
                        if (s.Index > -2)
                        {
                            Color sc = s.Index == -1 ? SystemPart : PartColor(s.Index);
                            if (s.UsedShare >= 0)
                            {
                                using (SolidBrush b = new SolidBrush(Color.FromArgb(Theme.IsDark ? 90 : 60, sc))) g.FillRectangle(b, sr);
                                using (SolidBrush b = new SolidBrush(sc)) g.FillRectangle(b, sr.X, sr.Y, (float)(sr.Width * Math.Min(1.0, s.UsedShare)), sr.Height);
                            }
                            else using (SolidBrush b = new SolidBrush(sc)) g.FillRectangle(b, sr);
                        }
                        x += w;
                    }
                    g.Clip = old;
                }
                // the partition under the mouse / the one the menu is about: an outline around its slice
                foreach (Seg s in r.Segs)
                    if (s == selSeg && r == selRow || s == segHover && rowIndex == rowHover)
                        using (Pen pen = new Pen(s == selSeg && r == selRow ? t.Accent : t.Text, Math.Max(1.5f, Theme.S(2))))
                        using (GraphicsPath gp = Theme.Round(RectangleF.Inflate(s.Bounds, Theme.S(1), Theme.S(1)), Theme.S(3)))
                            g.DrawPath(pen, gp);
                Theme.Write(g, r.Legend, Font, t.Sub, new Rectangle(ix, y + Theme.S(34), iw, Theme.S(16)), false);
                y += rowH;
            }

            // ---- network ----
            Rectangle nc = NetCard;
            NetSnapshot net = NetMonitor.Current;
            Theme.Card(g, nc, rad, hover == 4 ? t.CtlHover : t.Card, t.Line);
            int nx = nc.X + Theme.S(14), nw = nc.Width - Theme.S(28);
            Theme.Write(g, "Network", Bold, t.Text, new Rectangle(nx, nc.Y + Theme.S(8), nw, Theme.S(20)), false);
            bool ok = net.State == NetState.Wired || net.State == NetState.Wifi;
            int cs = Theme.S(40);
            RectangleF circle = new RectangleF(nx, nc.Y + Theme.S(34), cs, cs);
            Color cfill = ok ? Icons.Blue : Icons.Slate;
            Theme.FillRound(g, Color.FromArgb(Theme.IsDark ? 46 : 28, cfill), circle, Theme.S(6));
            RectangleF glyph = RectangleF.Inflate(circle, -cs * 0.24f, -cs * 0.24f);
            Icons.Draw(g, net.Icon, glyph, Icons.Ink(cfill), Color.FromArgb(70, Icons.Ink(cfill)));
            if (net.Badge != '\0') Icons.Badge(g, new RectangleF(circle.Right - cs * 0.6f, circle.Bottom - cs * 0.6f, cs * 0.6f, cs * 0.6f), net.Badge, net.Badge == '!' ? t.Warn : t.Bad, hover == 4 ? t.CtlHover : t.Card);
            int tx2 = (int)circle.Right + Theme.S(10), tw2 = nc.Right - tx2 - Theme.S(10);
            Theme.Write(g, net.Title, Big, t.Text, new Rectangle(tx2, nc.Y + Theme.S(33), tw2, Theme.S(22)), false);
            string stateLine = net.State == NetState.Wired ? "Connected by cable" : net.State == NetState.Wifi ? "Connected by Wi-Fi"
                             : net.Primary != null ? net.Primary.StateText : "Driver missing";
            Theme.Write(g, stateLine, Font, ok ? t.Sub : net.Badge == '!' ? t.Warn : t.Bad, new Rectangle(tx2, nc.Y + Theme.S(55), tw2, Theme.S(18)), false);

            int ry = nc.Y + Theme.S(84), rh = Theme.S(20);
            if (ok)
            {
                NetAdapter a = net.Primary;
                if (a.Wifi && a.Signal >= 0)
                {
                    Row(g, "Signal", a.SignalText, nx, ry, nw, rh); ry += rh;
                    RectangleF track = new RectangleF(nx, ry + Theme.S(1), nw, Theme.S(4));
                    Theme.FillRound(g, t.Track, track, Theme.S(2));
                    Theme.FillRound(g, t.Accent, new RectangleF(track.X, track.Y, Math.Max(track.Height, track.Width * a.Signal / 100f), track.Height), Theme.S(2));
                    ry += Theme.S(10);
                }
                Row(g, "IP address", a.Ip, nx, ry, nw, rh); ry += rh;
                if (!a.Wifi && a.SpeedText.Length > 0) { Row(g, "Link speed", a.SpeedText, nx, ry, nw, rh); ry += rh; }
                foreach (NetAdapter other in net.Adapters)
                    if (other != a && ry + rh < nc.Bottom - Theme.S(4)) { Row(g, other.Wifi ? "Wi-Fi" : "Ethernet", other.StateText, nx, ry, nw, rh); ry += rh; }
            }
            else
                Theme.Write(g, net.Explain + " Click for options.", Font, t.Sub, new Rectangle(nx, ry, nw, Math.Max(rh, nc.Bottom - ry - Theme.S(6))), true);

            if (MenuOpen) PaintMenu(g);
        }

        // Windows 11 context menu: rounded card with a soft shadow, icon + text rows, a pill on hover, red for erasing actions.
        private void PaintMenu(Graphics g)
        {
            Palette t = Theme.Cur;
            Rectangle mr = menuRect;
            for (int i = 1; i <= 6; i++)
                using (GraphicsPath sh = Theme.Round(new RectangleF(mr.X - i + Theme.S(1), mr.Y - i + Theme.S(4), mr.Width + 2 * i - Theme.S(2), mr.Height + 2 * i - Theme.S(2)), Theme.S(8) + i))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(Theme.IsDark ? 16 : 7, 0, 0, 0))) g.FillPath(b, sh);
            Color bg = Theme.IsDark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249);
            Theme.Card(g, mr, Theme.S(8), bg, Theme.IsDark ? Color.FromArgb(70, 70, 70) : Color.FromArgb(220, 220, 220));
            Color danger = Theme.IsDark ? Color.FromArgb(255, 153, 164) : Color.FromArgb(196, 43, 28);
            for (int i = 0; i < menu.Count; i++)
            {
                MenuItem m = menu[i];
                Rectangle b = m.Bounds;
                if (m.Separator)
                {
                    using (Pen p = new Pen(t.Line)) g.DrawLine(p, mr.X + 1, b.Y + b.Height / 2, mr.Right - 2, b.Y + b.Height / 2);
                    continue;
                }
                if (m.Header)
                {
                    Theme.Write(g, m.Text, Bold, t.Text, new Rectangle(b.X + Theme.S(10), b.Y + Theme.S(5), b.Width - Theme.S(16), Theme.S(18)), false);
                    if (m.Note.Length > 0)
                    {
                        bool locked = m.Note.IndexOf("locked") >= 0;
                        int nx = b.X + Theme.S(10);
                        if (locked) { Icons.Draw(g, "lock", new RectangleF(nx, b.Y + Theme.S(25), Theme.S(13), Theme.S(13)), t.Warn, t.Warn); nx += Theme.S(17); }
                        Theme.Write(g, m.Note, Font, locked ? t.Warn : t.Sub, new Rectangle(nx, b.Y + Theme.S(23), b.Right - nx - Theme.S(6), Theme.S(17)), false);
                    }
                    continue;
                }
                if (i == menuHover && m.Enabled) Theme.FillRound(g, Theme.IsDark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(234, 234, 234), b, Theme.S(4));
                Color c = !m.Enabled ? t.Disabled : m.Danger ? danger : t.Text;
                int ic = Theme.S(16);
                Icons.Draw(g, m.Icon, new RectangleF(b.X + Theme.S(10), b.Y + (b.Height - ic) / 2f, ic, ic), c, c);
                Theme.Write(g, m.Text, Font, c, new Rectangle(b.X + Theme.S(36), b.Y, b.Width - Theme.S(40), b.Height), false);
            }
        }

        private void Row(Graphics g, string label, string value, int x, int y, int w, int h)
        {
            Palette t = Theme.Cur;
            Theme.Write(g, label, Font, t.Sub, new Rectangle(x, y, w / 2, h), false);
            TextRenderer.DrawText(g, value, Font, new Rectangle(x + w / 3, y, w - w / 3, h), t.Text,
                                  TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}
