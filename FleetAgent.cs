using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DriveCloner
{
    // The visible agent that runs on a managed PC. It registers to the console, checks in every few seconds, starts the
    // VNC screen (with the red "being viewed" banner) when the console asks, and runs the deploy / copy-WIM jobs the
    // console pushes. It is NOT hidden: it keeps a tray icon, it is a normal DriveCloner.exe process in Task Manager, and
    // it stops and tidies up the moment its config is removed ("Completely remove").
    internal static class FleetAgent
    {
        private const int PollSeconds = 8;

        // ---------- enrolment / install / remove ----------

        // Writes config, copies the exe to %ProgramData%, registers a visible logon task and starts the agent now.
        // Called when the user ticks "Add this PC to the managed fleet" and confirms.
        public static void Install(FleetSettings s, Action<string> log)
        {
            if (Fleet.IsWinPe())
            {
                // In the rescue USB there is no persistent install; the agent just runs for this session (see RunHeadless).
                log("Rescue USB: the agent will register for this session; nothing is installed to disk.");
                return;
            }
            string dir = Fleet.InstalledDir;
            Directory.CreateDirectory(dir);
            string exe = Path.Combine(dir, "DriveCloner.exe");
            try { File.Copy(Application.ExecutablePath, exe, true); }
            catch (Exception) { exe = Application.ExecutablePath; }   // fall back to running in place

            s.Enabled = true;
            s.EnsureIdentity(dir);
            s.Save(dir);
            // Keep a copy of the config next to the running exe too, so an in-place run finds it.
            try { s.Save(Fleet.AppFolder); } catch (Exception) { }

            log("Installed the fleet agent to " + dir);
            InstallTask(exe, log);
            StartNow(exe, log);
        }

        private static string Schtasks { get { return Path.Combine(Environment.SystemDirectory, "schtasks.exe"); } }

        private static void InstallTask(string exe, Action<string> log)
        {
            try
            {
                // Runs at logon, highest privileges, visible. No /IT, no hidden window: this is on purpose.
                string args = "/Create /TN \"" + Fleet.AgentTaskName + "\" /TR \"\\\"" + exe + "\\\" /fleet-agent\" " +
                              "/SC ONLOGON /RL HIGHEST /F";
                int rc = RunQuiet(Schtasks, args);
                log(rc == 0 ? "Registered the agent to start at logon (visible)." : "Could not register the logon task (code " + rc + ").");
            }
            catch (Exception ex) { log("Logon task: " + ex.Message); }
        }

        private static void StartNow(string exe, Action<string> log)
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe, "/fleet-agent") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
                log("Started the agent. Look for its tray icon; it also shows in Task Manager as DriveCloner.exe.");
            }
            catch (Exception ex) { log("Start agent: " + ex.Message); }
        }

        // Takes everything back off: the logon task, the installed files, the desktop shortcut, the config and the VNC
        // registry keys. The running tray agent sees its config vanish on its next check and exits by itself.
        public static void Uninstall(Action<string> log)
        {
            try { RunQuiet(Schtasks, "/Delete /TN \"" + Fleet.AgentTaskName + "\" /F"); log("Removed the logon task."); }
            catch (Exception) { }

            StopVnc(delegate { });
            try { ClearVncRegistry(); } catch (Exception) { }

            RemoveDesktopShortcut(log);

            foreach (string folder in new string[] { Fleet.AppFolder })   // config next to the running exe
                try { string f = Path.Combine(folder, Fleet.IniName); if (File.Exists(f)) File.Delete(f); } catch (Exception) { }

            try
            {
                if (Directory.Exists(Fleet.InstalledDir)) { Directory.Delete(Fleet.InstalledDir, true); log("Removed " + Fleet.InstalledDir); }
            }
            catch (Exception ex) { log("Could not delete " + Fleet.InstalledDir + " (it may still be running): " + ex.Message); }

            try
            {
                using (RegistryKey run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (run != null && run.GetValue("DriveClonerFleetAgent") != null) run.DeleteValue("DriveClonerFleetAgent", false);
            }
            catch (Exception) { }

            log("Done. If a tray icon is still there, it will close within a few seconds.");
        }

        // Puts DriveCloner on the Public (all-users) desktop. Run on each deploy, and optionally at install, so a freshly
        // imaged PC comes up with the app ready. Visible by design.
        public static void DropDesktopShortcut(Action<string> log)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                if (string.IsNullOrEmpty(desktop)) desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string exeSrc = Application.ExecutablePath;
                string dir = Fleet.InstalledDir;
                string exe = Path.Combine(dir, "DriveCloner.exe");
                if (!File.Exists(exe)) exe = exeSrc;
                string lnk = Path.Combine(desktop, "DriveCloner.lnk");
                Shortcut.Create(lnk, exe, "", Path.GetDirectoryName(exe), "DriveCloner - backup, restore and rescue", exe);
                if (log != null) log("Put a DriveCloner shortcut on the desktop.");
            }
            catch (Exception ex) { if (log != null) log("Desktop shortcut: " + ex.Message); }
        }

        private static void RemoveDesktopShortcut(Action<string> log)
        {
            foreach (Environment.SpecialFolder sf in new Environment.SpecialFolder[]
                     { Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory })
                try
                {
                    string lnk = Path.Combine(Environment.GetFolderPath(sf), "DriveCloner.lnk");
                    if (File.Exists(lnk)) { File.Delete(lnk); log("Removed the desktop shortcut."); }
                }
                catch (Exception) { }
        }

        // ---------- the running agent ----------

        // Entry point for "DriveCloner.exe /fleet-agent". Tray mode on a full desktop; headless in the rescue USB.
        public static int Run()
        {
            FleetSettings s = LoadConfig();
            if (s == null || !s.Enabled || string.IsNullOrEmpty(s.ServerUrl))
                return 0;   // not enrolled: nothing to do
            s.EnsureIdentity(ConfigFolder());

            if (Fleet.IsWinPe() || !HasInteractiveDesktop())
            {
                RunHeadless(s);
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (AgentTray tray = new AgentTray(s, s.ShowTrayIcon)) Application.Run(tray);
            return 0;
        }

        private static bool HasInteractiveDesktop()
        {
            try { return Environment.UserInteractive && SystemInformation.UserInteractive; }
            catch (Exception) { return true; }
        }

        // The rescue USB has no tray; just register and check in so the console sees the PC while it is in PE.
        private static void RunHeadless(FleetSettings s)
        {
            AgentLoop loop = new AgentLoop(s, null);
            loop.Register();
            while (true)
            {
                if (!StillEnrolled()) { loop.Shutdown(); return; }
                loop.Tick();
                Thread.Sleep(PollSeconds * 1000);
            }
        }

        public static string ConfigFolder()
        {
            // Prefer the installed copy; fall back to the folder next to the running exe (in-place / rescue USB).
            string inst = Path.Combine(Fleet.InstalledDir, Fleet.IniName);
            if (File.Exists(inst)) return Fleet.InstalledDir;
            return Fleet.AppFolder;
        }

        public static FleetSettings LoadConfig() { return FleetSettings.Load(ConfigFolder()); }

        private static bool StillEnrolled()
        {
            FleetSettings s = LoadConfig();
            return s != null && s.Enabled && !string.IsNullOrEmpty(s.ServerUrl);
        }

        // ---------- VNC on demand (reuses the rescue USB's proven TightVNC registry approach) ----------

        private static void EnsureVncTool(Action<string> log)
        {
            try
            {
                string folder = RemoteAccess.AppFolder;
                if (RemoteAccess.HasVnc(folder)) return;
                RemoteSettings rs = new RemoteSettings { Vnc = true, Ssh = false };
                RemoteAccess.EnsureTools(folder, rs, log);
            }
            catch (Exception ex) { log("VNC download: " + ex.Message); }
        }

        private static string TvnServer()
        {
            string f = Path.Combine(RemoteAccess.AppFolder, @"TightVNC\tvnserver.exe");
            return File.Exists(f) ? f : null;
        }

        public static void StartVnc(string password, Action<string> log)
        {
            EnsureVncTool(log);
            string tvn = TvnServer();
            if (tvn == null) { log("VNC: tvnserver.exe is not available."); return; }
            WriteVncRegistry(password);
            RunQuiet(tvn, "-install -silent");
            RunQuiet(tvn, "-start -silent");
            Thread.Sleep(2000);
            if (!IsRunning("tvnserver"))
            {
                try { Process.Start(new ProcessStartInfo(tvn, "-run") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(tvn) }); }
                catch (Exception ex) { log("VNC: " + ex.Message); }
            }
            log("VNC screen is up on port " + Fleet.VncPort + ".");
        }

        public static void StopVnc(Action<string> log)
        {
            string tvn = TvnServer();
            if (tvn != null) { RunQuiet(tvn, "-stop -silent"); RunQuiet(tvn, "-remove -silent"); }
            try { foreach (Process p in Process.GetProcessesByName("tvnserver")) try { p.Kill(); } catch (Exception) { } }
            catch (Exception) { }
            if (log != null) log("VNC screen stopped.");
        }

        private static void WriteVncRegistry(string password)
        {
            foreach (RegistryKey root in new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser })
                try
                {
                    using (RegistryKey k = root.CreateSubKey(@"SOFTWARE\TightVNC\Server"))
                    {
                        if (k == null) continue;
                        if (!string.IsNullOrEmpty(password))
                        {
                            k.SetValue("Password", Fleet.VncPasswordBlob(password), RegistryValueKind.Binary);
                            k.SetValue("UseVncAuthentication", 1, RegistryValueKind.DWord);
                        }
                        else k.SetValue("UseVncAuthentication", 0, RegistryValueKind.DWord);
                        k.SetValue("AcceptRfbConnections", 1, RegistryValueKind.DWord);
                        k.SetValue("RfbPort", Fleet.VncPort, RegistryValueKind.DWord);
                        k.SetValue("LoopbackOnly", 0, RegistryValueKind.DWord);
                        k.SetValue("RunControlInterface", 0, RegistryValueKind.DWord);
                        k.SetValue("RemoveWallpaper", 0, RegistryValueKind.DWord);
                    }
                }
                catch (Exception) { }
        }

        private static void ClearVncRegistry()
        {
            foreach (RegistryKey root in new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser })
                try { root.DeleteSubKeyTree(@"SOFTWARE\TightVNC\Server", false); } catch (Exception) { }
        }

        // ---------- helpers ----------

        private static bool IsRunning(string name)
        {
            try { return Process.GetProcessesByName(name).Length > 0; } catch (Exception) { return false; }
        }

        internal static int RunQuiet(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(60000);
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch (Exception) { return -1; }
        }
    }

    // One register-and-poll conversation with the console. Shared by the tray agent and the headless (PE) agent.
    internal sealed class AgentLoop
    {
        private readonly FleetSettings s;
        private readonly Action<string> log;
        private bool viewing;

        public AgentLoop(FleetSettings settings, Action<string> logger)
        {
            s = settings;
            log = logger ?? delegate { };
        }

        public event Action BannerShow;   // raised when a UI thread should show the banner
        public event Action BannerHide;

        private string Body(bool withState)
        {
            StringBuilder b = new StringBuilder();
            b.Append("token=").Append(Fleet.Enc(s.Token));
            b.Append("&id=").Append(Fleet.Enc(s.PcId));
            b.Append("&name=").Append(Fleet.Enc(s.PcName));
            b.Append("&ips=").Append(Fleet.Enc(string.Join(",", Fleet.LocalIps().ToArray())));
            b.Append("&pe=").Append(Fleet.IsWinPe() ? "1" : "0");
            b.Append("&vncpw=").Append(Fleet.Enc(s.VncPassword));
            if (withState)
            {
                b.Append("&vnc=").Append(viewing ? "1" : "0");
                if (pendingJobResult != null) { b.Append("&jobdone=").Append(Fleet.Enc(pendingJobResult)); pendingJobResult = null; }
            }
            return b.ToString();
        }

        public void Register()
        {
            try { Post("api/register", Body(false)); log("Registered to " + s.ServerUrl); }
            catch (Exception ex) { log("Register failed: " + ex.Message); }
        }

        private volatile string pendingJobResult;
        private volatile bool jobRunning;

        public void Tick()
        {
            string reply;
            try { reply = Post("api/poll", Body(true)); }
            catch (Exception) { return; }   // console unreachable; try again next tick
            if (reply == null) return;

            bool wantView = false;
            foreach (string line in reply.Split('\n'))
            {
                string l = line.Trim();
                if (l.StartsWith("VIEW=")) wantView = l.Substring(5) == "1";
                else if (l.StartsWith("JOB=")) StartJob(l.Substring(4));
            }
            ApplyView(wantView);
        }

        private void ApplyView(bool want)
        {
            if (want && !viewing)
            {
                FleetAgent.StartVnc(s.VncPassword, log);
                viewing = true;
                Action h = BannerShow; if (h != null) h(); else ShowBannerHere();
            }
            else if (!want && viewing)
            {
                FleetAgent.StopVnc(log);
                viewing = false;
                Action h = BannerHide; if (h != null) h(); else HideBannerHere();
            }
        }

        // Banner handling when there is no owning UI thread (headless has no banner; tray wires the events instead).
        private void ShowBannerHere() { }
        private void HideBannerHere() { }

        private void StartJob(string spec)
        {
            if (jobRunning) return;
            // id|kind|image|args  (image and args are URI-escaped)
            string[] p = spec.Split('|');
            if (p.Length < 4) return;
            string id = p[0], kind = p[1], image = Fleet.Dec(p[2]), args = Fleet.Dec(p[3]);
            if (kind != "deploy") { pendingJobResult = id + "|fail|unknown job type"; return; }
            jobRunning = true;
            log("Console pushed a deploy of " + image);
            Thread t = new Thread(delegate()
            {
                string result;
                bool ok = RunDeploy(image, args, out result);
                if (ok && s.DropDesktopIconOnDeploy) FleetAgent.DropDesktopShortcut(log);
                pendingJobResult = id + "|" + (ok ? "ok" : "fail") + "|" + result;
                jobRunning = false;
            });
            t.IsBackground = true;
            t.Start();
        }

        // Applies an image to a disk by invoking this same exe's "/deploy" verb (which drives the restore engine).
        private bool RunDeploy(string image, string args, out string result)
        {
            result = "";
            try
            {
                Dictionary<string, string> a = ParseArgs(args);
                string disk = Fleet.Get(a, "disk");
                string wim = Fleet.Get(a, "wim") == "1" ? " /wim" : "";
                string legacy = Fleet.Get(a, "legacy") == "1" ? " /legacy" : "";
                string index = Fleet.Get(a, "index"); if (index.Length > 0) index = " /index:" + index;
                string exe = Application.ExecutablePath;
                string cmd = "/deploy /image:\"" + image + "\" /disk:" + disk + wim + legacy + index;
                ProcessStartInfo psi = new ProcessStartInfo(exe, cmd)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process pr = Process.Start(psi))
                {
                    string outp = pr.StandardOutput.ReadToEnd();
                    string err = pr.StandardError.ReadToEnd();
                    pr.WaitForExit();
                    string tail = Tail(outp + "\n" + err);
                    result = tail;
                    return pr.ExitCode == 0;
                }
            }
            catch (Exception ex) { result = ex.Message; return false; }
        }

        private static string Tail(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string[] lines = s.Replace("\r", "").Split('\n');
            StringBuilder sb = new StringBuilder();
            for (int i = Math.Max(0, lines.Length - 3); i < lines.Length; i++)
                if (lines[i].Trim().Length > 0) { if (sb.Length > 0) sb.Append("  "); sb.Append(lines[i].Trim()); }
            string t = sb.ToString();
            return t.Length > 200 ? t.Substring(t.Length - 200) : t;
        }

        private static Dictionary<string, string> ParseArgs(string s)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pair in (s ?? "").Split(';'))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0) d[pair.Substring(0, eq).Trim()] = pair.Substring(eq + 1).Trim();
            }
            return d;
        }

        public void Shutdown()
        {
            if (viewing) { FleetAgent.StopVnc(log); viewing = false; }
        }

        private string Post(string path, string body)
        {
            string url = s.ServerUrl.TrimEnd('/') + "/" + path;
            using (WebClient w = new WebClient())
            {
                w.Headers[HttpRequestHeader.ContentType] = "application/x-www-form-urlencoded";
                ServicePointManager.Expect100Continue = false;
                return w.UploadString(url, "POST", body);
            }
        }
    }

    // The tray front end for the agent on a full desktop: a visible NotifyIcon, a status menu, and it owns the banner.
    internal sealed class AgentTray : Form
    {
        private readonly FleetSettings s;
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly AgentLoop loop;
        private FleetBanner banner;
        private string last = "Starting...";
        private readonly bool showTray;

        public AgentTray(FleetSettings settings, bool showTrayIcon)
        {
            s = settings;
            showTray = showTrayIcon;
            loop = new AgentLoop(s, delegate(string line) { last = line; UpdateTip(); });
            loop.BannerShow += delegate { BeginInvoke((MethodInvoker)ShowBanner); };
            loop.BannerHide += delegate { BeginInvoke((MethodInvoker)HideBanner); };

            // Hidden window; the agent lives in the tray. It is still a normal, named process in Task Manager.
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            Load += delegate { Visible = false; };

            // With no tray icon the agent still runs as a normal, named DriveCloner.exe process in Task Manager, and the
            // "being viewed" banner still shows while a screen is open. It is never hidden from the process list.
            if (showTray)
            {
                tray.Icon = SystemIcons.Application;
                tray.Visible = true;
                tray.Text = "DriveCloner fleet agent";
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Items.Add("Managed by: " + s.ServerUrl).Enabled = false;
                menu.Items.Add("-");
                menu.Items.Add("Open DriveCloner", null, delegate { OpenApp(); });
                menu.Items.Add("Remove this PC from the fleet...", null, delegate { RemoveSelf(); });
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate { OpenApp(); };
            }

            loop.Register();
            timer.Interval = 8000;
            timer.Tick += delegate { Beat(); };
            timer.Start();
            Beat();
        }

        private void Beat()
        {
            if (!StillEnrolled()) { Quit(); return; }
            ThreadPool.QueueUserWorkItem(delegate { try { loop.Tick(); } catch (Exception) { } });
        }

        private static bool StillEnrolled()
        {
            FleetSettings s = FleetAgent.LoadConfig();
            return s != null && s.Enabled && !string.IsNullOrEmpty(s.ServerUrl);
        }

        private void UpdateTip()
        {
            if (!showTray) return;
            try { tray.Text = ("DriveCloner fleet agent - " + last).Length > 63
                    ? ("DriveCloner fleet agent - " + last).Substring(0, 63) : "DriveCloner fleet agent - " + last; }
            catch (Exception) { }
        }

        private void ShowBanner()
        {
            if (banner == null || banner.IsDisposed) banner = new FleetBanner();
            banner.Begin();
            if (showTray && tray.Visible)
                tray.ShowBalloonTip(4000, "DriveCloner", "This PC's screen is being viewed remotely.", ToolTipIcon.Warning);
        }

        private void HideBanner()
        {
            if (banner != null && !banner.IsDisposed) banner.Hide();
        }

        private void OpenApp()
        {
            try { Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        private void RemoveSelf()
        {
            if (MessageBox.Show("Remove this PC from the managed fleet and stop the agent?\r\n\r\n" +
                "This deletes the agent, its logon task, the desktop shortcut and all its settings on this PC.",
                "DriveCloner fleet agent", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            FleetAgent.Uninstall(delegate { });
            Quit();
        }

        private void Quit()
        {
            timer.Stop();
            loop.Shutdown();
            HideBanner();
            tray.Visible = false;
            try { Application.Exit(); } catch (Exception) { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e) { loop.Shutdown(); tray.Visible = false; base.OnFormClosing(e); }
    }
}
