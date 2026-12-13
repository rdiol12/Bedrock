using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DriveCloner
{
    // The checklist rows: a status icon, the requirement, what this PC has, and a line on what to do about it.
    internal sealed class ReqList : Control, IThemed
    {
        private List<ReqItem> items = new List<ReqItem>();
        private Font bold;

        public ReqList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void ThemeChanged() { Invalidate(); }
        public void SetItems(List<ReqItem> l) { items = l ?? new List<ReqItem>(); Invalidate(); }

        private Font Bold { get { if (bold == null) bold = Theme.Semibold(Font); return bold; } }
        protected override void OnFontChanged(EventArgs e) { if (bold != null) { bold.Dispose(); bold = null; } base.OnFontChanged(e); }
        protected override void Dispose(bool disposing) { if (disposing && bold != null) bold.Dispose(); base.Dispose(disposing); }

        private int Pad { get { return Theme.S(16); } }
        private int TextLeft { get { return Pad + Theme.S(32); } }

        private int RowHeight(ReqItem it, int width)
        {
            int h = Theme.S(12) + Math.Max(Bold.Height, Theme.S(20));
            if (it.Detail.Length > 0)
                h += Theme.S(2) + TextRenderer.MeasureText(it.Detail, Font, new Size(Math.Max(10, width - TextLeft - Pad), 0),
                         TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Height;
            return h + Theme.S(12);
        }

        // The height that shows every row at this width.
        public int Measure(int width)
        {
            int h = Theme.S(4);
            foreach (ReqItem it in items) h += RowHeight(it, width);
            return h + Theme.S(4);
        }

        public static string Glyph(ReqState s) { return s == ReqState.Pass ? "ok" : s == ReqState.Warn ? "warning" : s == ReqState.Fail ? "error" : "info"; }

        public static Color Tint(ReqState s)
        {
            Palette t = Theme.Cur;
            return s == ReqState.Pass ? t.Ok : s == ReqState.Warn ? t.Warn : s == ReqState.Fail ? t.Bad : t.Sub;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Palette t = Theme.Cur;
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : t.Win);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Card(g, new Rectangle(0, 0, Width - 1, Height - 1), Theme.S(8), t.Card, t.Line);
            int y = Theme.S(4), w = Width;
            for (int i = 0; i < items.Count; i++)
            {
                ReqItem it = items[i];
                int rh = RowHeight(it, w);
                int line = Math.Max(Bold.Height, Theme.S(20));
                int ty = y + Theme.S(12);
                Icons.Draw(g, Glyph(it.State), new RectangleF(Pad, ty + (line - Theme.S(20)) / 2f, Theme.S(20), Theme.S(20)), Tint(it.State), Tint(it.State));
                int tw = TextRenderer.MeasureText(it.Title, Bold).Width + Theme.S(4);
                int maxTitle = (w - TextLeft - Pad) * 55 / 100;
                if (tw > maxTitle) tw = maxTitle;
                TextRenderer.DrawText(g, it.Title, Bold, new Rectangle(TextLeft, ty, tw, line), t.Text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                Color vc = it.State == ReqState.Fail ? t.Bad : it.State == ReqState.Warn ? t.Warn : t.Sub;
                TextRenderer.DrawText(g, it.Value, Font, new Rectangle(TextLeft + tw + Theme.S(12), ty, w - Pad - (TextLeft + tw + Theme.S(12)), line), vc,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                if (it.Detail.Length > 0)
                    TextRenderer.DrawText(g, it.Detail, Font, new Rectangle(TextLeft, ty + line + Theme.S(2), w - TextLeft - Pad, rh - line - Theme.S(26)), t.Sub,
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                y += rh;
                if (i < items.Count - 1)
                    using (Pen p = new Pen(t.Line)) g.DrawLine(p, TextLeft, y, w - Pad, y);
            }
        }
    }

    // "Is this PC ready?" - shown before a Restore writes anything (and from Restore > "Check this PC").
    // OK = go on. A red (Fail) item disables the go button; yellow items only change its text to "... anyway".
    internal sealed class PcRequirementsForm : Form
    {
        private readonly ReqList list = new ReqList();
        private readonly Panel scroller = new Panel();
        private readonly Label title = new Label(), sub1 = new Label(), sub2 = new Label(), note = new Label();
        private readonly FluentButton go = new FluentButton(), cancel = new FluentButton();
        private readonly ReqState overall;
        private readonly Font titleFont;
        private bool showGo = true;   // (Visible reads false until the form is shown)

        // goText: the action ("Restore"); null = only look (a Close button).
        public PcRequirementsForm(ImageOs img, PcFacts pc, List<ReqItem> items, string goText)
        {
            Text = "DriveCloner - is this PC ready?";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints + 5f, FontStyle.Bold);

            int fails = PcCheck.Count(items, ReqState.Fail), warns = PcCheck.Count(items, ReqState.Warn);
            overall = fails > 0 ? ReqState.Fail : warns > 0 ? ReqState.Warn : ReqState.Pass;
            string what = img == null ? "this backup" : img.Title;
            title.Text = fails > 0 ? "This PC can't take " + what
                       : warns > 0 ? "Ready for " + what + ", with " + warns + " warning" + (warns == 1 ? "" : "s")
                       : "Ready for " + what;
            title.Font = titleFont;
            title.AutoEllipsis = true;

            List<string> a = new List<string>();
            if (img != null)
            {
                if (img.IsWindows && img.Release.Length > 0) a.Add(img.Family + " " + img.Release);
                if (img.Arch.Length > 0) a.Add(img.Arch);
                if (img.Edition.Length > 0 && img.Name.IndexOf(img.Edition, StringComparison.OrdinalIgnoreCase) < 0) a.Add(img.Edition);
                if (img.NeedBytes > 0) a.Add("needs " + Util.Size(img.NeedBytes));
                if (!img.IsWim && img.PartStyle.Length > 0) a.Add(img.PartStyle + (img.HasEsp ? " / UEFI" : " / BIOS") + " drive");
            }
            sub1.Text = a.Count > 0 ? "Backup:  " + string.Join("  ·  ", a.ToArray()) : "Backup:  details could not be read";
            List<string> b = new List<string>();
            b.Add(pc.Model.Length > 0 ? pc.Model : "This PC");
            if (pc.Firmware.Length > 0) b.Add(pc.Firmware == "BIOS" ? "legacy BIOS" : "UEFI");
            if (pc.Arch.Length > 0) b.Add(pc.Arch);
            if (pc.Ram > 0) b.Add(Util.Size(pc.Ram) + " RAM");
            sub2.Text = "This PC:  " + string.Join("  ·  ", b.ToArray());
            sub1.ForeColor = Theme.Sub; sub2.ForeColor = Theme.Sub;
            sub1.AutoEllipsis = true; sub2.AutoEllipsis = true;

            // Worst first: what blocks, then what to read, then what is fine.
            List<ReqItem> sorted = new List<ReqItem>();
            foreach (ReqState st in new ReqState[] { ReqState.Fail, ReqState.Warn, ReqState.Info, ReqState.Pass })
                foreach (ReqItem it in items) if (it.State == st) sorted.Add(it);
            list.SetItems(sorted);
            scroller.AutoScroll = true;
            scroller.Controls.Add(list);

            if (goText == null)
            {
                cancel.Text = "Close";
                cancel.DialogResult = DialogResult.Cancel;
                go.Visible = false; showGo = false;
            }
            else
            {
                cancel.Text = "Cancel";
                cancel.DialogResult = DialogResult.Cancel;
                go.Primary = true;
                go.Text = overall == ReqState.Warn ? goText + " anyway" : goText;
                go.DialogResult = DialogResult.OK;
                AcceptButton = go;
                if (fails > 0) { go.Visible = false; showGo = false; cancel.Text = "Close"; }   // blocked: nothing to press but Close
            }
            CancelButton = cancel;
            note.Text = fails > 0 ? (goText == null ? "A restore of this backup onto this PC is blocked until the red items are fixed."
                                                    : "Fix the red item" + (fails == 1 ? "" : "s") + " first - " + (goText ?? "it").ToLowerInvariant() + " is blocked.")
                      : warns > 0 ? "Yellow items won't stop the restore, but read them first." : "Everything this backup needs is here.";
            note.ForeColor = fails > 0 ? Theme.Bad : Theme.Sub;
            note.AutoEllipsis = true;

            Controls.AddRange(new Control[] { title, sub1, sub2, scroller, note, go, cancel });
            Ui.Fit(this);
            Arrange();
        }

        private int S(float v) { return Theme.S(v); }

        private void Arrange()
        {
            int w = S(660), x = S(88);
            title.SetBounds(x, S(18), w - x - S(20), titleFont.Height + S(4));
            sub1.SetBounds(x, title.Bottom + S(2), w - x - S(20), Font.Height + S(2));
            sub2.SetBounds(x, sub1.Bottom + S(2), w - x - S(20), Font.Height + S(2));
            int top = Math.Max(sub2.Bottom, S(84)) + S(16);
            int lw = w - S(40);
            int need = list.Measure(lw);
            int maxH = Screen.FromPoint(Cursor.Position).WorkingArea.Height - top - S(140);
            if (maxH < S(200)) maxH = S(200);
            int ph = Math.Min(need, maxH);
            scroller.SetBounds(S(20), top, lw, ph);
            if (need > ph)
            {
                int inner = lw - SystemInformation.VerticalScrollBarWidth - S(4);
                list.SetBounds(0, 0, inner, list.Measure(inner));
            }
            else list.SetBounds(0, 0, lw, need);
            int by = scroller.Bottom + S(18), bh = S(32);
            cancel.SetBounds(w - S(20) - S(100), by, S(100), bh);
            go.SetBounds(cancel.Left - S(8) - S(170), by, S(170), bh);
            int noteRight = (showGo ? go.Left : cancel.Left) - S(12);
            note.SetBounds(S(20), by + (bh - Font.Height) / 2, noteRight - S(20), Font.Height + S(2));
            ClientSize = new Size(w, by + bh + S(18));
        }

        protected override void Dispose(bool disposing) { if (disposing) titleFont.Dispose(); base.Dispose(disposing); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(S(20), S(20), S(52), S(52));
            Color fill = overall == ReqState.Pass ? Icons.Green : overall == ReqState.Warn ? Color.FromArgb(202, 128, 0) : Icons.Red;
            Theme.FillRound(g, fill, r, S(10));
            Icons.Draw(g, ReqList.Glyph(overall), RectangleF.Inflate(r, -S(12), -S(12)), Color.White, Color.White);
        }
    }
}
