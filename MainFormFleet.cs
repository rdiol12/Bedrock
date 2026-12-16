using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Bedrock
{
    // The managed-PC (fleet) wiring into the main window: the opt-in enrol tick on the Backup page, the "This PC:
    // managed fleet" manage/remove dialog, opening the console, and the headless deploy the agent runs for a pushed job.
    internal sealed partial class MainForm
    {
        // The enrol tick lives on the Backup page's "what kind of backup" card (added in MainFormTaskPages).
        public readonly CheckBox chkBkFleet = new FluentCheck();
        private bool fleetTickBusy;

        private void WireFleetTick()
        {
            chkBkFleet.Text = "Also add this PC to the managed fleet (lets your console see it and deploy to it)";
            chkBkFleet.Checked = FleetAgent.LoadConfig().Enabled;
            chkBkFleet.CheckedChanged += delegate { OnFleetTick(); };
        }

        private void OnFleetTick()
        {
            if (fleetTickBusy) return;
            FleetSettings cur = FleetAgent.LoadConfig();
            if (chkBkFleet.Checked && !cur.Enabled) EnrollThisPc();
            else if (!chkBkFleet.Checked && cur.Enabled) UnenrollThisPc();
        }

        private void EnrollThisPc()
        {
            using (FleetEnrollDialog d = new FleetEnrollDialog())
            {
                if (d.ShowDialog(this) != DialogResult.OK)
                {
                    fleetTickBusy = true; chkBkFleet.Checked = false; fleetTickBusy = false;
                    return;
                }
                FleetSettings s = FleetAgent.LoadConfig();
                s.Enabled = true;
                s.ServerUrl = d.ServerUrl;
                s.Token = d.Token;
                string linkUrl, linkCode;
                bool viaLink = FleetJoin.ParseLink(d.RawAddress, out linkUrl, out linkCode);
                s.DropDesktopIconOnDeploy = d.DropIcon;
                s.ShowTrayIcon = d.ShowTray;
                StartOp(delegate(Job j)
                {
                    j.Cancelable = false;
                    j.Begin("Enrolling this PC", 0);
                    if (viaLink)
                    {
                        // An install link pasted into the address box: redeem it for the token (and the link's class/site).
                        string err;
                        FleetSettings got = FleetJoin.Redeem(linkUrl, linkCode, out err);
                        if (got == null) throw new InvalidOperationException("The install link did not work: " + err);
                        s.ServerUrl = got.ServerUrl; s.Token = got.Token;
                        j.Log("Install link accepted by " + got.ServerUrl);
                    }
                    FleetAgent.Install(s, delegate(string line) { j.Log(line); });
                    j.Summary = "This PC is now managed.\r\n\r\n" +
                        "It checks in to " + s.ServerUrl + (s.ShowTrayIcon ? " and shows a tray icon." : " and runs quietly in the background.") +
                        " Either way it stays a normal Bedrock.exe process in Task Manager, and a red banner appears " +
                        "here whenever its screen is being viewed. " +
                        "To take it all off, untick this box or use \"This PC: managed fleet\" > Completely remove.";
                });
            }
        }

        private void UnenrollThisPc()
        {
            if (MessageBox.Show(this, "Completely remove this PC from the managed fleet?\r\n\r\n" +
                "This deletes the agent, its logon task, the desktop shortcut and all its fleet settings on this PC.",
                "Managed fleet", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                fleetTickBusy = true; chkBkFleet.Checked = true; fleetTickBusy = false;
                return;
            }
            StartOp(delegate(Job j)
            {
                j.Cancelable = false;
                j.Begin("Removing the fleet agent", 0);
                FleetAgent.Uninstall(delegate(string line) { j.Log(line); });
                j.Summary = "This PC was completely removed from the managed fleet.";
            });
        }

        // Launcher action "fleetserver": open the console in its own process, so it runs on independently of this window.
        private void OpenFleetConsole()
        {
            try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "/fleet-server") { UseShellExecute = false }); }
            catch (Exception ex) { Info("Could not open the fleet console: " + ex.Message); }
        }

        // Launcher action "fleetmanage": show this PC's enrolment and a Completely remove button.
        private void ManageThisPcFleet()
        {
            FleetSettings s = FleetAgent.LoadConfig();
            if (!s.Enabled)
            {
                if (MessageBox.Show(this, "This PC is not in a managed fleet.\r\n\r\nEnrol it now? You'll be asked for your " +
                    "console's address and enrolment token. Enrolment is always opt-in and fully removable.",
                    "Managed fleet", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    fleetTickBusy = true; try { chkBkFleet.Checked = true; } finally { fleetTickBusy = false; }
                    EnrollThisPc();
                }
                return;
            }
            if (MessageBox.Show(this, "This PC is managed by:\r\n    " + s.ServerUrl + "\r\n\r\n" +
                "The agent is visible (tray icon + Task Manager) and a banner shows while its screen is viewed.\r\n\r\n" +
                "Completely remove it from the fleet now?",
                "Managed fleet", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            StartOp(delegate(Job j)
            {
                j.Cancelable = false;
                j.Begin("Removing the fleet agent", 0);
                FleetAgent.Uninstall(delegate(string line) { j.Log(line); });
                j.Summary = "This PC was completely removed from the managed fleet.";
            });
            fleetTickBusy = true; try { chkBkFleet.Checked = false; } finally { fleetTickBusy = false; }
        }

        // In the rescue USB the app is launched at boot; if a fleet config is on the media, register and check in so the
        // console sees the PC while it is in PE. Runs in the background; nothing is installed to the (RAM) disk.
        private Thread fleetPeThread;
        public void StartFleetAgentInPe()
        {
            FleetSettings s = FleetAgent.LoadConfig();
            if (s == null || !s.Enabled || string.IsNullOrEmpty(s.ServerUrl)) return;
            s.EnsureIdentity(FleetAgent.ConfigFolder());
            if (fleetPeThread != null) return;
            fleetPeThread = new Thread(delegate()
            {
                AgentLoop loop = new AgentLoop(s, null);
                try { loop.Register(); } catch (Exception) { }
                loop.RunForever(null);   // held polls: the console reaches a PC in PE within a second
            });
            fleetPeThread.IsBackground = true;
            fleetPeThread.Start();
        }

        // ---- headless deploy the agent runs for a pushed job (Bedrock.exe /deploy ...) ----
        internal static int FleetDeploy(string image, int diskNum, bool wim, int index, bool legacy, Action<string> log)
        {
            DiskInfo disk = null;
            foreach (DiskInfo d in Inventory.List()) if (d.Number == diskNum) { disk = d; break; }
            if (disk == null) { log("No disk number " + diskNum + " on this PC."); return 2; }
            if (disk.HostsWindows) { log("Disk " + diskNum + " is the running Windows disk - refusing to overwrite it."); return 2; }

            Action<Job> work;
            if (wim)
            {
                List<WimEdition> eds = Wim.Editions(image);
                WimEdition ed = null;
                foreach (WimEdition e in eds) if (e.Index == index) { ed = e; break; }
                if (ed == null && eds.Count > 0) ed = eds[0];
                if (ed == null) { log("That .wim has no images inside it."); return 2; }
                WimEdition fed = ed;
                work = delegate(Job j) { ApplyWimWork(j, image, fed, disk, legacy); };
            }
            else
            {
                work = delegate(Job j) { RestoreImageWork(j, image, disk, false); };
            }
            return RunFleetWorker(work, log);
        }

        private static int RunFleetWorker(Action<Job> work, Action<string> log)
        {
            Job job = new Job();
            Thread t = new Thread(delegate()
            {
                try { work(job); }
                catch (OperationCanceledException) { job.Cancelled = true; }
                catch (Exception ex) { job.Error = ex.Message; }
                finally { job.Finished = true; }
            });
            t.IsBackground = true;
            t.Start();

            string line;
            DateTime last = DateTime.MinValue;
            while (!job.Finished)
            {
                Thread.Sleep(400);
                while (job.TryTakeLog(out line)) log(line);
                if ((DateTime.UtcNow - last).TotalSeconds >= 10 && job.Total > 0)
                {
                    last = DateTime.UtcNow;
                    log("  " + job.Phase + ": " + (100.0 * job.Done / job.Total).ToString("0.0") + "%");
                }
            }
            t.Join(2000);
            while (job.TryTakeLog(out line)) log(line);
            if (job.Summary != null) log(job.Summary);
            if (job.Error != null) { log("ERROR: " + job.Error); return 1; }
            return job.Cancelled ? 5 : 0;
        }
    }

    // Asks for the console's address and enrolment token when a PC opts in. Small, plain and honest about what enrolling
    // means. The console (FleetServerForm) shows the address and token to read off.
    internal sealed class FleetEnrollDialog : FleetDialog
    {
        private readonly TextBox txtServer = new TextBox(), txtToken = new TextBox();
        private readonly CheckBox chkIcon = new FluentCheck(), chkTray = new FluentCheck();

        public string ServerUrl { get { return Fleet.NormalizeServerUrl(txtServer.Text); } }
        public string RawAddress { get { return txtServer.Text.Trim(); } }
        public string Token { get { return txtToken.Text.Trim(); } }
        public bool DropIcon { get { return chkIcon.Checked; } }
        public bool ShowTray { get { return chkTray.Checked; } }

        public FleetEnrollDialog() : base(600)
        {
            Text = "Add this PC to the managed fleet";
            HeadIcon = "desktop";
            Heading = "Add this PC to the managed fleet";
            Subtext = "This PC will check in to your console so you can push installs and deploy / copy-WIM jobs to it, and see " +
                      "its screen when you ask (it shows a banner here while you do). The agent is visible: it runs as a normal " +
                      "Bedrock.exe process in Task Manager. You can remove it completely at any time.";
            BeginStack();

            FleetSection con = new FleetSection("Your console");
            int lx = Theme.S(16), fx = Theme.S(150), fw = ClientSize.Width - Pad * 2 - fx - Theme.S(16), y = con.Top0;
            Label l1 = new Label(); l1.Text = "Address or link"; l1.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtServer.SetBounds(fx, y, fw, Theme.S(24)); txtServer.Text = "192.168.1.10:" + Fleet.DefaultPort;
            Label l1h = new Label(); l1h.Text = "The console's address, or paste an install link (then no token is needed)."; l1h.ForeColor = Theme.Sub;
            l1h.SetBounds(fx, y + Theme.S(28), fw, Theme.S(18));
            y += Theme.S(56);
            Label l2 = new Label(); l2.Text = "Enrolment token"; l2.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtToken.SetBounds(fx, y, fw, Theme.S(24));
            Label l2h = new Label(); l2h.Text = "The token the console shows next to its address."; l2h.ForeColor = Theme.Sub;
            l2h.SetBounds(fx, y + Theme.S(28), fw, Theme.S(18));
            y += Theme.S(56);
            con.Controls.AddRange(new Control[] { l1, txtServer, l1h, l2, txtToken, l2h });
            StackPx(con, y + Theme.S(4));

            FleetSection pc = new FleetSection("On this PC");
            int cw = ClientSize.Width - Pad * 2 - Theme.S(32);
            chkIcon.Text = "Put a Bedrock shortcut on the desktop after each deploy"; chkIcon.Checked = true;
            chkIcon.SetBounds(lx, pc.Top0, cw, Theme.S(22));
            chkTray.Text = "Show a tray icon (otherwise it runs quietly in the background, still listed in Task Manager)";
            chkTray.Checked = true; chkTray.SetBounds(lx, pc.Top0 + Theme.S(28), cw, Theme.S(22));
            pc.Controls.AddRange(new Control[] { chkIcon, chkTray });
            StackPx(pc, pc.Top0 + Theme.S(64));

            FluentButton ok = FooterButton("Add this PC", true, DialogResult.OK, 120);
            FooterButton("Cancel", false, DialogResult.Cancel, 90);
            ok.Click += delegate
            {
                if (ServerUrl.Length == 0) { MessageBox.Show(this, "Enter the console's address or an install link."); DialogResult = DialogResult.None; }
            };
            EndStack();
        }
    }
}
