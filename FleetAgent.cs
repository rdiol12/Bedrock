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

namespace Bedrock
{
    // The visible agent that runs on a managed PC. It registers to the console, checks in every few seconds, starts the
    // VNC screen (with the red "being viewed" banner) when the console asks, and runs the deploy / copy-WIM jobs the
    // console pushes. It is NOT hidden: it keeps a tray icon, it is a normal Bedrock.exe process in Task Manager, and
    // it stops and tidies up the moment its config is removed ("Completely remove").
    internal static class FleetAgent
    {
        // A relaxed check-in: the agent sits idle between polls and uses the network only to check in or report a job,
        // so it is a feather-light background process. 30 s is responsive enough for "view screen" and job pushes.
        internal const int PollSeconds = 30;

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
            string exe = Path.Combine(dir, "Bedrock.exe");
            // Copy without an install-link trailer, so opening the installed copy never re-runs the join.
            try { FleetJoin.CopyClean(Application.ExecutablePath, exe); }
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
                log("Started the agent. Look for its tray icon; it also shows in Task Manager as Bedrock.exe.");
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
                    if (run != null && run.GetValue("BedrockFleetAgent") != null) run.DeleteValue("BedrockFleetAgent", false);
            }
            catch (Exception) { }

            log("Done. If a tray icon is still there, it will close within a few seconds.");
        }

        // Puts Bedrock on the Public (all-users) desktop. Run on each deploy, and optionally at install, so a freshly
        // imaged PC comes up with the app ready. Visible by design.
        public static void DropDesktopShortcut(Action<string> log)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                if (string.IsNullOrEmpty(desktop)) desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string exeSrc = Application.ExecutablePath;
                string dir = Fleet.InstalledDir;
                string exe = Path.Combine(dir, "Bedrock.exe");
                if (!File.Exists(exe)) exe = exeSrc;
                string lnk = Path.Combine(desktop, "Bedrock.lnk");
                Shortcut.Create(lnk, exe, "", Path.GetDirectoryName(exe), "Bedrock - backup, restore and rescue", exe);
                if (log != null) log("Put a Bedrock shortcut on the desktop.");
            }
            catch (Exception ex) { if (log != null) log("Desktop shortcut: " + ex.Message); }
        }

        private static void RemoveDesktopShortcut(Action<string> log)
        {
            foreach (Environment.SpecialFolder sf in new Environment.SpecialFolder[]
                     { Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory })
                try
                {
                    string lnk = Path.Combine(Environment.GetFolderPath(sf), "Bedrock.lnk");
                    if (File.Exists(lnk)) { File.Delete(lnk); log("Removed the desktop shortcut."); }
                }
                catch (Exception) { }
        }

        // ---------- the running agent ----------

        // Entry point for "Bedrock.exe /fleet-agent". Tray mode on a full desktop; headless in the rescue USB.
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
            loop.RunForever(StillEnrolled);
            loop.Shutdown();
        }

        public static string ConfigFolder()
        {
            // Prefer the installed copy; fall back to the folder next to the running exe (in-place / rescue USB).
            string inst = Path.Combine(Fleet.InstalledDir, Fleet.IniName);
            if (File.Exists(inst)) return Fleet.InstalledDir;
            if (File.Exists(Path.Combine(Fleet.AppFolder, Fleet.IniName))) return Fleet.AppFolder;
            // In the rescue PE after a remote "boot to PE": the Windows agent staged our identity on a fixed disk at
            // <drive>\Bedrock\pe\fleet.ini. Find it so the PE registers to the console as the same PC.
            if (Fleet.IsWinPe())
            {
                string staged = FindStagedPeConfig();
                if (staged != null) return staged;
            }
            return Fleet.AppFolder;
        }

        private static string FindStagedPeConfig()
        {
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                        string dir = Path.Combine(Path.Combine(d.RootDirectory.FullName, "Bedrock"), FleetPeBoot.StageDirName);
                        if (File.Exists(Path.Combine(dir, Fleet.IniName))) return dir;
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return null;
        }

        public static FleetSettings LoadConfig() { return FleetSettings.Load(ConfigFolder()); }

        internal static bool StillEnrolled()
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
        // 2 = understands held polls, live previews and install links. Older consoles ignore it.
        public const int Version = 2;

        private readonly FleetSettings s;
        private readonly Action<string> log;
        private bool viewing;
        private readonly BannerHost banner = new BannerHost();
        private readonly PreviewPump preview;

        public AgentLoop(FleetSettings settings, Action<string> logger)
        {
            s = settings;
            log = logger ?? delegate { };
            preview = new PreviewPump(s, banner, log);
        }

        internal BannerHost Banner { get { return banner; } }
        internal PreviewPump Preview { get { return preview; } }

        // Checks in for as long as keepGoing says so. Against a console that holds polls (LP=1 in its reply) the agent asks
        // again right away - the console answers the moment there is something to do, or after ~25 s - so a screen request
        // or a job reaches the PC within a second while the agent still sits idle on one open connection. Against an older
        // console, or when the console is unreachable, it falls back to the relaxed 30 s check-in.
        public void RunForever(Func<bool> keepGoing)
        {
            while (keepGoing == null || keepGoing())
            {
                bool held;
                DateTime t0 = DateTime.UtcNow;
                try { held = Tick(true); } catch (Exception) { held = false; }
                // A held poll that came straight back had news; ask again soon - but never spin: if replies keep
                // coming back at once, slow to one every 1.5 s.
                bool quick = (DateTime.UtcNow - t0).TotalMilliseconds < 1000;
                Thread.Sleep(!held ? FleetAgent.PollSeconds * 1000 : quick ? 1500 : 300);
            }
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
            b.Append("&mac=").Append(Fleet.Enc(Fleet.PrimaryMac()));
            b.Append("&pe=").Append(Fleet.IsWinPe() ? "1" : "0");
            b.Append("&vncpw=").Append(Fleet.Enc(s.VncPassword));
            b.Append("&ver=").Append(Version);
            if (withState)
            {
                b.Append("&vnc=").Append(viewing ? "1" : "0");
                b.Append("&prev=").Append(preview.Active ? "1" : "0");
                if (preview.Note.Length > 0) b.Append("&prevnote=").Append(Fleet.Enc(preview.Note));
                FleetJob a = active;
                if (a != null)
                {
                    // Tells the console the agent still holds this job (so it is not re-sent) and its live state, every
                    // poll - cheap and idempotent, so a lost poll never loses the job's status.
                    b.Append("&working=").Append(Fleet.Enc(a.Id));
                    b.Append("&jobst=").Append(Fleet.Enc(a.Id + "|" + (liveState ?? "") + "|" + (liveNote ?? "")));
                }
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
        private volatile FleetJob active;      // the job the agent currently holds (waiting or running); null when none
        private volatile string liveState;     // reported to the console every poll while a job is held
        private volatile string liveNote;

        // One check-in. hold = ask the console to hold the poll until it has news (only when we have nothing to report
        // ourselves). Returns true when the console supports held polls, so the caller may ask again straight away.
        public bool Tick() { return Tick(false); }

        public bool Tick(bool hold)
        {
            string body = Body(true);
            bool asked = hold && body.IndexOf("&jobdone=", StringComparison.Ordinal) < 0;
            if (asked) body += "&wait=1";
            string reply;
            try { reply = Post("api/poll", body, asked); }
            catch (Exception) { return false; }   // console unreachable; try again next tick
            if (reply == null) return false;

            bool wantView = false, wantPreview = false, lp = false;
            foreach (string line in reply.Split('\n'))
            {
                string l = line.Trim();
                if (l.StartsWith("VIEW=")) wantView = l.Substring(5) == "1";
                else if (l.StartsWith("PREVIEW=")) wantPreview = l.Substring(8) == "1";
                else if (l == "LP=1") lp = true;
                else if (l.StartsWith("JOB=")) StartJob(l.Substring(4));
            }
            ApplyView(wantView);
            if (wantPreview && !preview.Running) { preview.Note = ""; preview.Want(true); }
            else if (!wantPreview && preview.Running) preview.Want(false);
            return lp && asked;
        }

        private void ApplyView(bool want)
        {
            if (want && !viewing)
            {
                // Banner first, then the screen. The banner lives on its own UI thread (BannerHost), so it shows for the
                // tray agent, the no-tray agent and the rescue PE alike.
                banner.Acquire();
                FleetAgent.StartVnc(s.VncPassword, log);
                viewing = true;
                Action h = BannerShow; if (h != null) h();
            }
            else if (!want && viewing)
            {
                FleetAgent.StopVnc(log);
                viewing = false;
                banner.Release();
                Action h = BannerHide; if (h != null) h();
            }
        }

        private void StartJob(string spec)
        {
            if (active != null) return;   // one job at a time per PC (gated jobs can wait a while; the rest queue)
            // id|kind|image|args  (image and args are URI-escaped)
            string[] p = spec.Split('|');
            if (p.Length < 4) return;
            string id = p[0], kind = p[1], image = Fleet.Dec(p[2]), args = Fleet.Dec(p[3]);
            FleetJob job = FleetJob.FromArgs(id, kind, image, args);
            active = job;
            liveState = FleetJobState.Waiting;
            liveNote = "";
            log("Console pushed " + Describe(job));
            Thread t = new Thread(delegate() { try { RunJob(job); } catch (Exception ex) { Finish(job, false, ex.Message); } });
            t.IsBackground = true;
            // Keep the agent gentle on the PC: the whole job thread (gate waiting + launching) runs below normal
            // priority so a student's foreground work always comes first.
            try { t.Priority = ThreadPriority.BelowNormal; } catch (Exception) { }
            t.Start();
        }

        private static string Describe(FleetJob j)
        {
            if (j.Kind == FleetJobKind.Deploy) return "a deploy of " + j.Image;
            string what = j.Title.Length > 0 ? j.Title : (j.Kind == FleetJobKind.Install ? "an install of " + j.Image : "a command: " + j.Image);
            return what + " (" + j.TimingText() + ")";
        }

        // Runs one job end to end on its own low-priority thread: wait for a quiet moment if the admin asked for one,
        // do the work silently in the background, then, if a reboot is wanted, hold it until a quiet moment too.
        private void RunJob(FleetJob job)
        {
            // 1) Wait for the gate (idle / maintenance window). Between checks the thread just sleeps, so it costs
            //    nothing while it waits - no busy-looping.
            while (true)
            {
                if (!Still()) { active = null; return; }   // enrolment pulled while waiting: drop the job
                GateResult g = FleetGateLogic.MayStart(job, DateTime.Now, IdleMinutes(), SomeoneUsing());
                if (g.Start) break;
                if (liveNote != g.Reason) { liveNote = g.Reason; log(Short(job) + ": " + g.Reason); }
                liveState = FleetJobState.Waiting;
                Sleep(GateCheckSeconds);
            }

            // 2) Run it.
            liveState = FleetJobState.Running;
            liveNote = "";
            log(Short(job) + ": running now");
            string result;
            bool ok, rebootNeeded;
            if (job.Kind == FleetJobKind.PeBoot)
            {
                // Stage the rescue PE (pinning this PC's identity so it re-registers as the same PC) and reboot into it.
                // This goes down, so report the result before the reboot and stop holding the job.
                bool booted = FleetPeBoot.StageAndReboot(s, job.Image, log);
                if (booted) { pendingJobResult = job.Id + "|ok|" + Trim("booting into the rescue PE; it will re-register to the console"); active = null; return; }
                Finish(job, false, "could not set the rescue-PE boot (needs admin and the PE boot files)");
                return;
            }
            if (job.Kind == FleetJobKind.Deploy)
            {
                ok = RunDeploy(job, out result);
                rebootNeeded = false;
                if (ok && s.DropDesktopIconOnDeploy) FleetAgent.DropDesktopShortcut(log);
            }
            else
            {
                ok = RunInstall(job, out result, out rebootNeeded);
            }

            if (!ok) { Finish(job, false, result); return; }

            // 3) Reboot, if one is wanted, but never while the PC is in use - hold it for the same quiet moment.
            bool wantReboot = job.Reboot == FleetReboot.Always || (job.Reboot == FleetReboot.IfNeeded && rebootNeeded);
            if (!wantReboot)
            {
                string note = rebootNeeded && job.Reboot == FleetReboot.Never
                    ? result + " (a reboot is needed; not done - reboot is set to 'never')"
                    : result;
                Finish(job, true, note); return;
            }

            liveState = FleetJobState.RebootPending;
            liveNote = "applied; waiting for a quiet moment to reboot";
            log(Short(job) + ": applied; a reboot is pending and will run at a quiet moment");
            while (true)
            {
                if (!Still()) { Finish(job, true, result + " (applied; reboot still pending)"); return; }
                if (FleetGateLogic.MayReboot(job, DateTime.Now, IdleMinutes(), SomeoneUsing())) break;
                Sleep(GateCheckSeconds);
            }
            // Report the result BEFORE we pull the trigger, so the console records it even though we are about to go down.
            pendingJobResult = job.Id + "|ok|" + Trim(result + " - rebooting now (quiet moment)");
            active = null;
            log(Short(job) + ": rebooting now");
            Reboot();
        }

        private const int GateCheckSeconds = 30;   // how often a waiting job re-checks the gate; relaxed to stay light

        private void Finish(FleetJob job, bool ok, string result)
        {
            pendingJobResult = job.Id + "|" + (ok ? "ok" : "fail") + "|" + Trim(result);
            liveState = ok ? FleetJobState.Done : FleetJobState.Failed;
            active = null;
            log(Short(job) + (ok ? ": done - " : ": FAILED - ") + result);
        }

        private bool Still() { FleetSettings c = FleetAgent.LoadConfig(); return c != null && c.Enabled && !string.IsNullOrEmpty(c.ServerUrl); }
        private static string Short(FleetJob j) { return j.Title.Length > 0 ? j.Title : (j.Kind + " " + System.IO.Path.GetFileName(j.Image ?? "")); }
        private static string Trim(string s) { s = s ?? ""; return s.Length > 240 ? s.Substring(s.Length - 240) : s; }
        private static void Sleep(int seconds) { try { Thread.Sleep(seconds * 1000); } catch (Exception) { } }

        // Applies an image to a disk by invoking this same exe's "/deploy" verb (which drives the restore engine).
        private bool RunDeploy(FleetJob job, out string result)
        {
            result = "";
            try
            {
                string wim = job.Wim ? " /wim" : "";
                string legacy = job.Legacy ? " /legacy" : "";
                string index = job.Index.Length > 0 ? " /index:" + job.Index : "";
                string exe = Application.ExecutablePath;
                string cmd = "/deploy /image:\"" + job.Image + "\" /disk:" + job.Disk + wim + legacy + index;
                int code = RunProcess(exe, cmd, null, out result);
                return code == 0;
            }
            catch (Exception ex) { result = ex.Message; return false; }
        }

        // Runs an installer / command silently in the background: no window, no stolen focus, below-normal priority so
        // the person at the PC keeps a responsive machine. 3010 means "installed, reboot needed".
        private bool RunInstall(FleetJob job, out string result, out bool rebootNeeded)
        {
            result = "";
            rebootNeeded = false;
            try
            {
                string exe, args;
                FleetLaunch.Build(job, Environment.SystemDirectory, out exe, out args);
                int code = RunProcess(exe, args, Path.GetDirectoryName(job.Image), out result);
                rebootNeeded = FleetLaunch.IsRebootCode(code);
                bool ok = FleetLaunch.IsSuccess(job, code);
                result = (ok ? "installed OK (exit " + code + ")" : "exit code " + code) + (result.Length > 0 ? " - " + result : "");
                return ok;
            }
            catch (Exception ex) { result = ex.Message; return false; }
        }

        // Launches a process with no window and no focus change, waits for it, returns the exit code and a short tail of
        // its output. UseShellExecute is false and the window is hidden, so nothing pops up for the logged-in user.
        private static int RunProcess(string exe, string args, string workDir, out string tail)
        {
            tail = "";
            ProcessStartInfo psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (!string.IsNullOrEmpty(workDir)) try { if (Directory.Exists(workDir)) psi.WorkingDirectory = workDir; } catch (Exception) { }
            using (Process pr = Process.Start(psi))
            {
                // Run the work itself below normal priority too, so an install never makes the student's PC lag.
                try { pr.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                string outp = pr.StandardOutput.ReadToEnd();
                string err = pr.StandardError.ReadToEnd();
                pr.WaitForExit();
                tail = Tail(outp + "\n" + err);
                return pr.HasExited ? pr.ExitCode : -1;
            }
        }

        private void Reboot()
        {
            string ignore;
            try { RunProcess(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                             "/r /t 60 /c \"Bedrock: applying updates. This PC will restart in 1 minute.\"", null, out ignore); }
            catch (Exception) { }
        }

        // ---- "is the PC free right now?" (cheap, polled only when a gated job is waiting) ----

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        // Minutes since the last keyboard/mouse input. A single cheap call - no polling loop of its own.
        internal static double IdleMinutes()
        {
            try
            {
                LASTINPUTINFO lii = new LASTINPUTINFO();
                lii.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(LASTINPUTINFO));
                if (!GetLastInputInfo(ref lii)) return 0;
                uint idleMs = (uint)Environment.TickCount - lii.dwTime;
                return idleMs / 60000.0;
            }
            catch (Exception) { return 0; }
        }

        // A plain, honest heuristic for "someone is using the PC now": there is an interactive desktop and input has
        // been recent. We do not need to know who - only whether a reboot or an exclusive job would interrupt them.
        internal static bool SomeoneUsing()
        {
            try { return Environment.UserInteractive && IdleMinutes() < 2.0; }
            catch (Exception) { return true; }   // if unsure, assume in use - never the wrong way round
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

        public void Shutdown()
        {
            preview.Want(false);
            if (viewing) { FleetAgent.StopVnc(log); viewing = false; banner.Release(); }
        }

        private string Post(string path, string body) { return Post(path, body, false); }

        private string Post(string path, string body, bool held)
        {
            string url = s.ServerUrl.TrimEnd('/') + "/" + path;
            ServicePointManager.Expect100Continue = false;
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
            r.Method = "POST";
            r.ContentType = "application/x-www-form-urlencoded";
            r.Timeout = r.ReadWriteTimeout = held ? 60000 : 20000;   // a held poll can take ~25 s by design
            byte[] b = Encoding.UTF8.GetBytes(body);
            r.ContentLength = b.Length;
            using (Stream o = r.GetRequestStream()) o.Write(b, 0, b.Length);
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            using (StreamReader rd = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return rd.ReadToEnd();
        }
    }

    // The tray front end for the agent on a full desktop: a visible NotifyIcon, a status menu, and it owns the banner.
    internal sealed class AgentTray : Form
    {
        private readonly FleetSettings s;
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly AgentLoop loop;
        private Thread worker;
        private volatile bool quitting;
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

            // With no tray icon the agent still runs as a normal, named Bedrock.exe process in Task Manager, and the
            // "being viewed" banner still shows while a screen is open. It is never hidden from the process list.
            if (showTray)
            {
                tray.Icon = SystemIcons.Application;
                tray.Visible = true;
                tray.Text = "Bedrock fleet agent";
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Items.Add("Managed by: " + s.ServerUrl).Enabled = false;
                menu.Items.Add("-");
                menu.Items.Add("Open Bedrock", null, delegate { OpenApp(); });
                menu.Items.Add("Remove this PC from the fleet...", null, delegate { RemoveSelf(); });
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate { OpenApp(); };
            }

            // Check in on a background thread (held polls against a new console, 30 s otherwise). It stops by itself when
            // the enrolment is removed.
            worker = new Thread(delegate()
            {
                loop.Register();
                loop.RunForever(delegate { return !quitting && FleetAgent.StillEnrolled(); });
                if (!quitting) try { BeginInvoke((MethodInvoker)Quit); } catch (Exception) { }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        private void UpdateTip()
        {
            if (!showTray) return;
            try { tray.Text = ("Bedrock fleet agent - " + last).Length > 63
                    ? ("Bedrock fleet agent - " + last).Substring(0, 63) : "Bedrock fleet agent - " + last; }
            catch (Exception) { }
        }

        // The banner itself is owned by the loop's BannerHost; the tray only adds a balloon when a full view opens.
        private void ShowBanner()
        {
            if (showTray && tray.Visible)
                tray.ShowBalloonTip(4000, "Bedrock", "This PC's screen is being viewed remotely.", ToolTipIcon.Warning);
        }

        private void HideBanner() { }

        private void OpenApp()
        {
            try { Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        private void RemoveSelf()
        {
            if (MessageBox.Show("Remove this PC from the managed fleet and stop the agent?\r\n\r\n" +
                "This deletes the agent, its logon task, the desktop shortcut and all its settings on this PC.",
                "Bedrock fleet agent", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            FleetAgent.Uninstall(delegate { });
            Quit();
        }

        private void Quit()
        {
            quitting = true;
            loop.Shutdown();
            HideBanner();
            tray.Visible = false;
            try { Application.Exit(); } catch (Exception) { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e) { loop.Shutdown(); tray.Visible = false; base.OnFormClosing(e); }
    }
}
