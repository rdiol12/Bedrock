// "Bedrock.exe /fleet-deploy-selftest [log file]": checks the non-disruptive deployment logic end to end without a
// real PC - the quiet-moment gate (now / idle / maintenance window, including a window that wraps midnight and the
// "someone is using it" hold), the deferred-reboot rule, the job policy round trip through the text protocol, the
// silent-switch guesses, and the exact program + arguments the agent would launch for each installer type. Pure logic,
// so it runs anywhere (the CI step runs it on the normal build). Exit code 0 = everything passed.
using System;
using System.IO;
using System.Text;

namespace Bedrock
{
    internal static class FleetDeploySelfTest
    {
        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/fleet-deploy-selftest", StringComparison.OrdinalIgnoreCase); });
            string logFile = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
            StringBuilder log = new StringBuilder();
            int failed;
            try { failed = Run(delegate(string s) { log.AppendLine(s); }); }
            catch (Exception ex) { log.AppendLine("FAIL: " + ex); failed = 1; }
            log.AppendLine(failed == 0 ? "SELFTEST PASS" : "SELFTEST FAIL (" + failed + ")");
            if (logFile != null) File.WriteAllText(logFile, log.ToString());
            else Console.Write(log.ToString());
            return failed == 0 ? 0 : 1;
        }

        public static int Run(Action<string> log)
        {
            int failed = 0;
            Action<bool, string> that = delegate(bool ok, string what) { log((ok ? "ok    " : "FAIL  ") + what); if (!ok) failed++; };

            // ---------- "now" gate: always starts ----------
            FleetJob now = new FleetJob { Gate = FleetGate.Now };
            that(FleetGateLogic.MayStart(now, D(14,0), 0, true).Start, "now: starts even while in use (install is silent)");

            // ---------- idle gate ----------
            FleetJob idle = new FleetJob { Gate = FleetGate.Idle, IdleMinutes = 10 };
            that(!FleetGateLogic.MayStart(idle, D(14,0), 3, true).Start, "idle 10: waits at 3 min idle");
            that(!FleetGateLogic.MayStart(idle, D(14,0), 9.9, false).Start, "idle 10: waits at 9.9 min idle");
            that(FleetGateLogic.MayStart(idle, D(14,0), 10, false).Start, "idle 10: starts at exactly 10 min idle");
            that(FleetGateLogic.MayStart(idle, D(14,0), 42, false).Start, "idle 10: starts at 42 min idle");
            that(FleetGateLogic.MayStart(idle, D(3,0), 5, true).Reason.Length > 0, "idle: a waiting result carries a reason");

            // ---------- maintenance window (02:00-05:00) ----------
            FleetJob win = new FleetJob { Gate = FleetGate.Window, WindowStartMin = 120, WindowEndMin = 300 };
            that(!FleetGateLogic.MayStart(win, D(14,0), 99, false).Start, "window 02-05: waits at 14:00 (outside)");
            that(!FleetGateLogic.MayStart(win, D(1,59), 99, false).Start, "window 02-05: waits at 01:59 (just before)");
            that(FleetGateLogic.MayStart(win, D(2,0), 99, false).Start, "window 02-05: starts at 02:00 when idle");
            that(FleetGateLogic.MayStart(win, D(4,59), 99, false).Start, "window 02-05: starts at 04:59 when idle");
            that(!FleetGateLogic.MayStart(win, D(5,0), 99, false).Start, "window 02-05: waits at 05:00 (window ended)");
            that(!FleetGateLogic.MayStart(win, D(3,0), 0, true).Start, "window 02-05: in window but someone using -> waits");

            // ---------- window that wraps midnight (23:00-02:00) ----------
            FleetJob wrap = new FleetJob { Gate = FleetGate.Window, WindowStartMin = 23 * 60, WindowEndMin = 2 * 60 };
            that(FleetGateLogic.MayStart(wrap, D(23,30), 99, false).Start, "window 23-02: starts at 23:30");
            that(FleetGateLogic.MayStart(wrap, D(0,30), 99, false).Start, "window 23-02: starts at 00:30 (after midnight)");
            that(FleetGateLogic.MayStart(wrap, D(1,59), 99, false).Start, "window 23-02: starts at 01:59");
            that(!FleetGateLogic.MayStart(wrap, D(2,1), 99, false).Start, "window 23-02: waits at 02:01");
            that(!FleetGateLogic.MayStart(wrap, D(12,0), 99, false).Start, "window 23-02: waits at noon");

            // a zero-length window never traps a job
            FleetJob zero = new FleetJob { Gate = FleetGate.Window, WindowStartMin = 180, WindowEndMin = 180 };
            that(FleetGateLogic.MayStart(zero, D(12,0), 0, false).Start, "window start==end: treated as always");

            // ---------- "at a time I pick" gate ----------
            FleetJob at = new FleetJob { Gate = FleetGate.At, WhenUtc = D(3, 0).ToUniversalTime() };
            that(!FleetGateLogic.MayStart(at, D(2, 59), 0, true).Start, "at 03:00: waits at 02:59 (even if idle)");
            that(FleetGateLogic.MayStart(at, D(3, 0), 0, true).Start, "at 03:00: starts at 03:00 even while in use (admin chose it)");
            that(FleetGateLogic.MayStart(at, D(9, 0), 0, true).Start, "at 03:00: starts later too (catch-up if PC was off)");
            that(FleetGateLogic.MayStart(at, D(2, 0), 0, false).Reason.Length > 0, "at: a waiting result carries a reason");

            // ---------- deferred reboot ----------
            FleetJob rbNever = new FleetJob { Gate = FleetGate.Now, Reboot = FleetReboot.Never };
            that(!FleetGateLogic.MayReboot(rbNever, D(3,0), 99, false), "reboot 'never': never reboots");

            FleetJob rbNow = new FleetJob { Gate = FleetGate.Now, Reboot = FleetReboot.Always };
            that(!FleetGateLogic.MayReboot(rbNow, D(14,0), 0, true), "reboot after 'now' job: NOT while in use");
            that(!FleetGateLogic.MayReboot(rbNow, D(14,0), 1, false), "reboot after 'now' job: NOT after only 1 min idle");
            that(FleetGateLogic.MayReboot(rbNow, D(14,0), 5, false), "reboot after 'now' job: ok when idle 5 min and free");

            FleetJob rbWin = new FleetJob { Gate = FleetGate.Window, WindowStartMin = 120, WindowEndMin = 300, Reboot = FleetReboot.IfNeeded };
            that(!FleetGateLogic.MayReboot(rbWin, D(14,0), 99, false), "reboot on window job: waits until the window");
            that(FleetGateLogic.MayReboot(rbWin, D(3,0), 99, false), "reboot on window job: ok inside the window, free");
            that(!FleetGateLogic.MayReboot(rbWin, D(3,0), 0, true), "reboot on window job: not even in-window if in use");

            // ---------- InWindow directly ----------
            that(FleetGateLogic.InWindow(D(0,0), 0, 0), "InWindow: full-day window always true");
            that(!FleetGateLogic.InWindow(D(6,0), 120, 300), "InWindow: 06:00 not in 02-05");

            // ---------- job policy round trip through the text protocol ----------
            FleetJob src = new FleetJob
            {
                Kind = FleetJobKind.Install, Title = "Install 7-Zip; the archiver", Image = @"\\srv\sw\7z.exe",
                Gate = FleetGate.Window, WindowStartMin = 135, WindowEndMin = 290, IdleMinutes = 15,
                Silent = "/S /D=C:\\Program Files\\7-Zip", SuccessCodes = "0,3010,1603", Reboot = FleetReboot.IfNeeded
            };
            FleetJob back = FleetJob.FromArgs(src.Id, src.Kind, src.Image, src.ToArgs());
            that(back.Title == src.Title, "round trip: title (with ';' and spaces) survives");
            that(back.Silent == src.Silent, "round trip: silent switches (with spaces and '=') survive");
            that(back.Gate == FleetGate.Window && back.WindowStartMin == 135 && back.WindowEndMin == 290, "round trip: window");
            that(back.IdleMinutes == 15, "round trip: idle minutes");
            that(back.SuccessCodes == "0,3010,1603", "round trip: success codes");
            that(back.Reboot == FleetReboot.IfNeeded, "round trip: reboot policy");

            FleetJob sched = new FleetJob { Gate = FleetGate.At, WhenUtc = new DateTime(2027, 1, 2, 3, 4, 0, DateTimeKind.Utc) };
            FleetJob schedBack = FleetJob.FromArgs(sched.Id, sched.Kind, sched.Image, sched.ToArgs());
            that(schedBack.Gate == FleetGate.At && schedBack.WhenUtc == sched.WhenUtc, "round trip: scheduled time (UTC ticks)");

            FleetJob dep = new FleetJob { Kind = FleetJobKind.Deploy, Image = @"\\srv\img\win.wim", Disk = "1", Wim = true, Legacy = true, Index = "2" };
            FleetJob depBack = FleetJob.FromArgs(dep.Id, dep.Kind, dep.Image, dep.ToArgs());
            that(depBack.Disk == "1" && depBack.Wim && depBack.Legacy && depBack.Index == "2", "round trip: deploy args");

            // ---------- silent-switch guesses ----------
            that(SilentSwitch.Suggest("setup.msi") == "/qn /norestart", "suggest: .msi -> /qn /norestart");
            that(SilentSwitch.Suggest("patch.msu") == "/quiet /norestart", "suggest: .msu -> /quiet /norestart");
            that(SilentSwitch.IsMsi("x.MSI") && SilentSwitch.IsMsu("x.MSU") && SilentSwitch.IsScript("x.CMD"), "type checks are case-insensitive");
            that(SilentSwitch.Suggest("vendor.exe") == "", "suggest: unknown .exe -> none (admin fills in)");

            // ---------- the exact launch command for each type ----------
            string sys = @"C:\Windows\System32";
            string exe, a;

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\app.msi", Silent = "/qn /norestart" }, sys, out exe, out a);
            that(exe == @"C:\Windows\System32\msiexec.exe" && a == "/i \"C:\\sw\\app.msi\" /qn /norestart", "launch: .msi via msiexec /i");

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\p.msp", Silent = "" }, sys, out exe, out a);
            that(exe.EndsWith("msiexec.exe") && a.StartsWith("/p \"C:\\sw\\p.msp\" /qn"), "launch: .msp via msiexec /p, default /qn");

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\kb.msu", Silent = "" }, sys, out exe, out a);
            that(exe.EndsWith("wusa.exe") && a == "\"C:\\sw\\kb.msu\" /quiet /norestart", "launch: .msu via wusa");

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\pkg.cab" }, sys, out exe, out a);
            that(exe.EndsWith("dism.exe") && a.Contains("/add-package") && a.Contains("/quiet /norestart"), "launch: .cab via DISM");

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\go.ps1", Silent = "-Arg 1" }, sys, out exe, out a);
            that(exe.EndsWith("powershell.exe") && a.Contains("-NonInteractive") && a.Contains("-WindowStyle Hidden") &&
                 a.Contains("-File \"C:\\sw\\go.ps1\"") && a.EndsWith("-Arg 1"), "launch: .ps1 hidden/non-interactive");

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\run.cmd" }, sys, out exe, out a);
            that(exe.EndsWith("cmd.exe") && a == "/c \"C:\\sw\\run.cmd\"", "launch: .cmd via cmd /c");

            FleetLaunch.Build(new FleetJob { Image = @"C:\sw\inst.exe", Silent = "/VERYSILENT /NORESTART" }, sys, out exe, out a);
            that(exe == @"C:\sw\inst.exe" && a == "/VERYSILENT /NORESTART", "launch: .exe runs directly with its switch");

            // ---------- success / reboot exit codes ----------
            FleetJob codes = new FleetJob { SuccessCodes = "0,1" };
            that(FleetLaunch.IsSuccess(codes, 0) && FleetLaunch.IsSuccess(codes, 1), "exit: listed codes are success");
            that(FleetLaunch.IsSuccess(codes, 3010) && FleetLaunch.IsSuccess(codes, 1641), "exit: reboot codes are always success");
            that(!FleetLaunch.IsSuccess(codes, 1603), "exit: an unlisted non-reboot code is a failure");
            that(FleetLaunch.IsRebootCode(3010) && FleetLaunch.IsRebootCode(1641) && !FleetLaunch.IsRebootCode(0), "exit: reboot-code detection");

            // ---------- remote rescue-PE boot + Wake-on-LAN ----------
            byte[] wol = FleetPeBoot.WolPacket("AA-BB-CC-DD-EE-FF");
            that(wol != null && wol.Length == 102, "WoL: magic packet is 102 bytes");
            if (wol != null)
            {
                bool sync = wol[0] == 0xFF && wol[1] == 0xFF && wol[2] == 0xFF && wol[3] == 0xFF && wol[4] == 0xFF && wol[5] == 0xFF;
                that(sync, "WoL: starts with 6 x 0xFF");
                that(wol[6] == 0xAA && wol[7] == 0xBB && wol[11] == 0xFF, "WoL: MAC follows (first repetition)");
                that(wol[96] == 0xAA && wol[101] == 0xFF, "WoL: MAC repeated to the 16th (last) time");
            }
            that(FleetPeBoot.WolPacket("AABBCCDDEEFF") != null, "WoL: accepts a MAC with no separators");
            that(FleetPeBoot.WolPacket("00:11:22:33:44:55") != null, "WoL: accepts colon separators");
            that(FleetPeBoot.WolPacket("nope") == null, "WoL: rejects a bad MAC");

            string[] ram = FleetPeBoot.RamdiskSetup("C:", "pe");
            that(ram.Length == 3 && ram[0].Contains("{ramdiskoptions}"), "PE boot: ramdisk options created");
            that(ram[1].Contains("ramdisksdidevice partition=C:") && ram[2].EndsWith("\\pe\\boot.sdi"), "PE boot: sdi device + path");

            string[] uefi = FleetPeBoot.LoaderSetup("{abc}", "C:", "pe", true);
            that(uefi[0] == "/set {abc} device ramdisk=[C:]\\pe\\boot.wim,{ramdiskoptions}", "PE boot: ramdisk device points at boot.wim");
            that(Array.IndexOf(uefi, "/set {abc} path \\windows\\system32\\boot\\winload.efi") >= 0, "PE boot: UEFI uses winload.efi");
            that(Array.IndexOf(uefi, "/set {abc} winpe yes") >= 0 && uefi[uefi.Length - 1] == "/bootsequence {abc}", "PE boot: winpe + one-time bootsequence");
            string[] bios = FleetPeBoot.LoaderSetup("{abc}", "C:", "pe", false);
            that(Array.IndexOf(bios, "/set {abc} path \\windows\\system32\\boot\\winload.exe") >= 0, "PE boot: BIOS uses winload.exe");

            FleetSettings fs = new FleetSettings { ServerUrl = "http://10.0.0.5:47600/", Token = "tok", PcId = "pcid-123", PcName = "LAB2-07" };
            string ini = FleetPeBoot.PeIni(fs);
            that(ini.Contains("enabled=1") && ini.Contains("server=http://10.0.0.5:47600/") && ini.Contains("token=tok"), "PE ini: server + token + enabled");
            that(ini.Contains("id=pcid-123") && ini.Contains("name=LAB2-07"), "PE ini: pins the PC's identity so it re-registers as itself");
            that(ini.Contains("tray=0"), "PE ini: tray off in PE");

            log(failed == 0 ? "All non-disruptive-deployment checks passed." : (failed + " check(s) failed."));
            return failed;
        }

        // A fixed local date at HH:MM for the gate tests.
        private static DateTime D(int h, int m) { return new DateTime(2026, 12, 15, h, m, 0, DateTimeKind.Local); }
    }
}
