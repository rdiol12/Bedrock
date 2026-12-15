using System;
using System.Drawing;
using System.Windows.Forms;

namespace DriveCloner
{
    // The honest part of remote screen view: a small red banner, always on top, pinned to the top-centre of the screen,
    // that appears on the PC WHENEVER its screen is being viewed from the console and disappears the moment it stops.
    // It is deliberately hard to miss and cannot be turned off from the console - it is the signal a RAT would remove.
    internal sealed class FleetBanner : Form
    {
        private readonly Timer blink = new Timer();
        private bool on = true;

        public FleetBanner()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(164, 38, 44);   // same red the app uses for warnings
            Width = 430;
            Height = 34;
            Padding = new Padding(0);

            Label l = new Label();
            l.Dock = DockStyle.Fill;
            l.ForeColor = Color.White;
            l.TextAlign = ContentAlignment.MiddleCenter;
            l.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            l.Text = "●  This PC's screen is being viewed remotely";
            Controls.Add(l);

            blink.Interval = 850;
            blink.Tick += delegate { on = !on; l.ForeColor = on ? Color.White : Color.FromArgb(255, 210, 210); };

            Load += delegate { Reposition(); };
        }

        private void Reposition()
        {
            try
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Left = wa.Left + (wa.Width - Width) / 2;
                Top = wa.Top + 6;
            }
            catch (Exception) { }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW - keep it out of Alt+Tab
                return cp;
            }
        }

        public void Begin() { blink.Start(); Show(); Reposition(); }

        protected override void OnFormClosing(FormClosingEventArgs e) { blink.Stop(); base.OnFormClosing(e); }
    }
}
