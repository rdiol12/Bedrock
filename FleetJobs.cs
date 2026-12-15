using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Bedrock
{
    // Non-disruptive software deployment for the managed fleet. The console pushes a job to a PC; the agent runs it in
    // the background with no popup and no stolen focus, and - when the admin asks for it - waits for a quiet moment
    // before it starts (the PC has been idle for a while, or an overnight maintenance window) and defers any reboot to
    // that same quiet moment. Nothing here is hidden: the agent is the same visible, Task-Manager-listed process, and
    // every job's state and times show in the console. This file holds the parts the console and the agent share: the
    // job policy, how it travels in the existing text protocol, the (pure, unit-tested) "may it start now?" gate, and
    // the silent-install switch helper.

    // What kind of work a job is.
    internal static class FleetJobKind
    {
        public const string Deploy = "deploy";   // apply a whole-disk image (the original PR #56 job)
        public const string Install = "install"; // run an installer (.msi/.exe/.msu/...) with its silent switches
        public const string Command = "command"; // run a program / script quietly (e.g. a .cmd/.ps1 update step)
        public const string PeBoot = "peboot";   // reboot this PC into the Bedrock rescue PE over the network
    }

    // When the agent is allowed to START a job. The point is to not interrupt someone studying on the PC.
    internal static class FleetGate
    {
        public const string Now = "now";         // start straight away (realtime - still silent / background)
        public const string At = "at";           // start at a date/time the admin picks (WhenUtc)
        public const string Idle = "idle";       // start once there has been no keyboard/mouse for IdleMinutes
        public const string Window = "window";    // start only inside the maintenance window (e.g. 02:00-05:00)
    }

    // What to do if a job needs a reboot. A reboot is disruptive by nature, so we never do it while the PC is in use.
    internal static class FleetReboot
    {
        public const string Never = "never";     // never reboot; just report that one is needed
        public const string IfNeeded = "ifneeded";// reboot only if the installer says so (exit 3010), at a quiet moment
        public const string Always = "always";    // always reboot after the job, at a quiet moment
    }

    // The states a job moves through, shown in the console.
    internal static class FleetJobState
    {
        public const string Queued = "queued";          // on the console, not yet handed to the agent
        public const string Waiting = "waiting";         // the agent has it but is waiting for a quiet moment
        public const string Running = "running";         // the agent is running it now
        public const string RebootPending = "reboot-pending"; // applied; a deferred reboot is waiting for a quiet moment
        public const string Done = "done";
        public const string Failed = "failed";
    }

    // Everything about one job. The console creates it; the agent reads the policy and reports the state/result/times
    // back. Image is the installer / image / program path the PC itself can reach (a share or a local path).
    internal sealed class FleetJob
    {
        public string Id = Guid.NewGuid().ToString("N").Substring(0, 8);
        public string Kind = FleetJobKind.Deploy;
        public string Title = "";
        public string Image = "";
        public string Args = "";                 // kind-specific extras serialised as key=value; see ToArgs/FromArgs

        // --- timing policy ---
        public string Gate = FleetGate.Now;
        public DateTime WhenUtc = DateTime.MinValue;   // for the "at" gate: the UTC instant the admin picked
        public int IdleMinutes = 10;             // for the "idle" gate
        public int WindowStartMin = 2 * 60;       // for the "window" gate: minutes past local midnight (default 02:00)
        public int WindowEndMin = 5 * 60;         //                                                     (default 05:00)

        // --- install / command policy ---
        public string Silent = "";               // silent switches (installer) or the command line (command)
        public string SuccessCodes = "0";         // comma list of exit codes that count as success (3010 = reboot needed)
        public string Reboot = FleetReboot.Never;

        // --- deploy policy (unchanged from PR #56) ---
        public string Disk = "0";
        public bool Wim;
        public bool Legacy;
        public string Index = "1";

        // --- state (filled in as it runs) ---
        public string State = FleetJobState.Queued;
        public string Result = "";
        public DateTime Created = DateTime.UtcNow;
        public DateTime? Started;
        public DateTime? Finished;
        public string WaitReason = "";
        public bool Dispatched;                  // handed to the agent at least once

        // Serialises the kind-specific policy into the ";"-separated Args string the existing JOB= line already carries.
        // Values that may contain ";" or spaces are URL-escaped so a round trip is exact.
        public string ToArgs()
        {
            StringBuilder b = new StringBuilder();
            Action<string, string> put = delegate(string k, string v) { if (b.Length > 0) b.Append(';'); b.Append(k).Append('=').Append(v); };
            put("gate", Gate);
            if (Gate == FleetGate.At) put("when", WhenUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
            put("idlemin", IdleMinutes.ToString(CultureInfo.InvariantCulture));
            put("winstart", WindowStartMin.ToString(CultureInfo.InvariantCulture));
            put("winend", WindowEndMin.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(Title)) put("title", Fleet.Enc(Title));
            if (Kind == FleetJobKind.Install || Kind == FleetJobKind.Command)
            {
                if (!string.IsNullOrEmpty(Silent)) put("silent", Fleet.Enc(Silent));
                put("success", Fleet.Enc(SuccessCodes));
                put("reboot", Reboot);
            }
            if (Kind == FleetJobKind.Deploy)
            {
                put("disk", Disk);
                put("wim", Wim ? "1" : "0");
                put("legacy", Legacy ? "1" : "0");
                if (!string.IsNullOrEmpty(Index)) put("index", Index);
            }
            return b.ToString();
        }

        // Rebuilds a job's policy on the agent from "kind", "image" and the Args string the console sent.
        public static FleetJob FromArgs(string id, string kind, string image, string args)
        {
            FleetJob j = new FleetJob { Id = id, Kind = kind, Image = image, Args = args };
            Dictionary<string, string> a = ParseArgs(args);
            j.Gate = Def(a, "gate", FleetGate.Now);
            string when = Def(a, "when", "");
            long ticks;
            if (when.Length > 0 && long.TryParse(when, NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                try { j.WhenUtc = new DateTime(ticks, DateTimeKind.Utc); } catch (Exception) { }
            j.IdleMinutes = Int(a, "idlemin", 10);
            j.WindowStartMin = Int(a, "winstart", 2 * 60);
            j.WindowEndMin = Int(a, "winend", 5 * 60);
            j.Title = Fleet.Dec(Def(a, "title", ""));
            j.Silent = Fleet.Dec(Def(a, "silent", ""));
            j.SuccessCodes = Fleet.Dec(Def(a, "success", "0"));
            j.Reboot = Def(a, "reboot", FleetReboot.Never);
            j.Disk = Def(a, "disk", "0");
            j.Wim = Def(a, "wim", "0") == "1";
            j.Legacy = Def(a, "legacy", "0") == "1";
            j.Index = Def(a, "index", "1");
            return j;
        }

        public static Dictionary<string, string> ParseArgs(string s)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pair in (s ?? "").Split(';'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                if (eq > 0) d[pair.Substring(0, eq).Trim()] = pair.Substring(eq + 1).Trim();
            }
            return d;
        }

        private static string Def(Dictionary<string, string> d, string k, string fallback)
        {
            string v; return d.TryGetValue(k, out v) && v.Length > 0 ? v : fallback;
        }

        private static int Int(Dictionary<string, string> d, string k, int fallback)
        {
            string v; int n;
            return d.TryGetValue(k, out v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : fallback;
        }

        // A fresh copy with a new id and clean state but the same policy - used to push one job to several PCs at once.
        public FleetJob CloneForQueue()
        {
            return FromArgs(Guid.NewGuid().ToString("N").Substring(0, 8), Kind, Image, ToArgs());
        }

        // A short, plain "when will it run" line for the console.
        public string TimingText()
        {
            if (Gate == FleetGate.At) return "at " + WhenUtc.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture);
            if (Gate == FleetGate.Idle) return "when idle " + IdleMinutes + " min";
            if (Gate == FleetGate.Window) return "window " + Hhmm(WindowStartMin) + "-" + Hhmm(WindowEndMin);
            return "now (quiet)";
        }

        public static string Hhmm(int minutes)
        {
            minutes = ((minutes % 1440) + 1440) % 1440;
            return (minutes / 60).ToString("00") + ":" + (minutes % 60).ToString("00");
        }
    }

    // The quiet-moment gate: given the current conditions on the PC, may the agent start this job now, and if not, why
    // not? This is deliberately a pure function of its inputs so the self-test can drive every branch with no real PC.
    //
    //   localNow          - the PC's local time
    //   idleMinutes       - how long there has been no keyboard/mouse (double, so tests can use fractions)
    //   someoneUsing      - is a person actively using the PC right now (interactive session, not locked/idle-long)
    //
    // "now" starts regardless (the install is silent, so it does not disturb anyone). "idle" waits until the input has
    // been quiet for long enough. "window" waits for the overnight window AND for the PC not to be in active use.
    internal struct GateResult
    {
        public bool Start;
        public string Reason;   // why it is waiting (empty when Start is true)
        public GateResult(bool start, string reason) { Start = start; Reason = reason; }
    }

    internal static class FleetGateLogic
    {
        public static GateResult MayStart(FleetJob j, DateTime localNow, double idleMinutes, bool someoneUsing)
        {
            if (j.Gate == FleetGate.Now)
                return new GateResult(true, "");

            if (j.Gate == FleetGate.At)
            {
                // The admin picked the moment, so run at/after it - no idle or in-use hold.
                DateTime due = j.WhenUtc.Kind == DateTimeKind.Utc ? j.WhenUtc.ToLocalTime() : j.WhenUtc;
                if (localNow >= due) return new GateResult(true, "");
                return new GateResult(false, "scheduled for " + due.ToString("MMM d HH:mm", CultureInfo.InvariantCulture));
            }

            if (j.Gate == FleetGate.Idle)
            {
                if (idleMinutes >= j.IdleMinutes) return new GateResult(true, "");
                return new GateResult(false, "waiting for the PC to be idle " + j.IdleMinutes + " min (idle " +
                                             Math.Floor(idleMinutes) + " min so far)");
            }

            if (j.Gate == FleetGate.Window)
            {
                bool inWin = InWindow(localNow, j.WindowStartMin, j.WindowEndMin);
                if (!inWin) return new GateResult(false, "waiting for the " + FleetJob.Hhmm(j.WindowStartMin) + "-" +
                                                         FleetJob.Hhmm(j.WindowEndMin) + " window");
                if (someoneUsing) return new GateResult(false, "in the window but someone is using the PC - waiting");
                return new GateResult(true, "");
            }

            return new GateResult(true, "");   // unknown gate: fail open to "now" so a job is never stuck forever
        }

        // True when localNow is inside [startMin, endMin) minutes-past-midnight, handling a window that wraps midnight
        // (e.g. 23:00-02:00). A zero-length window (start == end) is treated as "always", so it never traps a job.
        public static bool InWindow(DateTime localNow, int startMin, int endMin)
        {
            int now = localNow.Hour * 60 + localNow.Minute;
            startMin = ((startMin % 1440) + 1440) % 1440;
            endMin = ((endMin % 1440) + 1440) % 1440;
            if (startMin == endMin) return true;
            if (startMin < endMin) return now >= startMin && now < endMin;
            return now >= startMin || now < endMin;   // wraps midnight
        }

        // Whether a reboot (if the job wants one) should happen now. A reboot is always gated the same way as the job's
        // start, because a reboot is the most disruptive thing of all - we only ever do it at a quiet moment.
        public static bool MayReboot(FleetJob j, DateTime localNow, double idleMinutes, bool someoneUsing)
        {
            if (j.Reboot == FleetReboot.Never) return false;
            // A "now" job with a reboot still should not kick someone off mid-sentence: hold the reboot until the PC
            // looks unused (idle a few minutes and nobody actively on it). Idle/window jobs use their own condition.
            if (j.Gate == FleetGate.Now)
                return !someoneUsing && idleMinutes >= 3;
            return MayStart(j, localNow, idleMinutes, someoneUsing).Start;
        }
    }

    // Works out sensible silent-install switches from an installer's file name, so the admin usually does not have to
    // type them. Returns the switches to append after the installer path (for .msi it returns the full msiexec line's
    // argument part). Known families: Windows Installer (.msi/.msp), Windows Update standalone (.msu), driver/update
    // packages (.cab), and the common .exe installer toolkits by their usual switch. Falls back to "" (none) for an
    // unknown .exe, where the admin fills in the switch.
    internal static class SilentSwitch
    {
        // For an .msi we actually launch msiexec, so this is the msiexec argument; IsMsi tells the runner to do that.
        public static bool IsMsi(string path) { return Ext(path) == ".msi" || Ext(path) == ".msp"; }
        public static bool IsMsu(string path) { return Ext(path) == ".msu"; }
        public static bool IsCab(string path) { return Ext(path) == ".cab"; }
        public static bool IsScript(string path) { string e = Ext(path); return e == ".cmd" || e == ".bat" || e == ".ps1"; }

        public static string Suggest(string path)
        {
            string e = Ext(path);
            switch (e)
            {
                case ".msi": return "/qn /norestart";                        // passed to msiexec /i
                case ".msp": return "/qn /norestart";                        // passed to msiexec /p
                case ".msu": return "/quiet /norestart";                      // passed to wusa
                case ".cab": return "";                                       // applied with DISM; no user switch needed
                case ".ps1": return "-ExecutionPolicy Bypass -NonInteractive -File";
                case ".cmd":
                case ".bat": return "/c";                                     // run via cmd.exe /c
                case ".exe": return "";                                       // unknown toolkit: admin supplies it
                default: return "";
            }
        }

        // A human hint shown under the silent-switches box for the common .exe toolkits, since we cannot know which one.
        public static string ExeHint()
        {
            return "For an .exe, type its silent switch:  Inno Setup  /VERYSILENT /SUPPRESSMSGBOXES /NORESTART   -   " +
                   "NSIS  /S   -   InstallShield  /s /v\"/qn\"   -   or the vendor's own quiet switch.";
        }

        private static string Ext(string path)
        {
            try { return (Path.GetExtension(path ?? "") ?? "").ToLowerInvariant(); } catch (Exception) { return ""; }
        }
    }

    // Turns an install / command job into the exact program + arguments the agent should launch, picking msiexec, wusa,
    // DISM, cmd or powershell by the file type. Pure string building, so the self-test checks every branch without
    // launching anything. The runner always adds the switches that keep it silent (no UI, no auto-reboot); a reboot, if
    // one is wanted, is done separately at a quiet moment.
    internal static class FleetLaunch
    {
        public static void Build(FleetJob j, string systemDir, out string exe, out string args)
        {
            string image = j.Image ?? "";
            string q = "\"" + image + "\"";
            string sysexe = string.IsNullOrEmpty(systemDir) ? "" : systemDir.TrimEnd('\\') + "\\";
            string silent = (j.Silent ?? "").Trim();

            if (SilentSwitch.IsMsi(image))
            {
                exe = sysexe + "msiexec.exe";
                if (string.IsNullOrEmpty(silent)) silent = "/qn /norestart";
                string verb = (Path.GetExtension(image) ?? "").ToLowerInvariant() == ".msp" ? "/p " : "/i ";
                args = verb + q + " " + silent;
            }
            else if (SilentSwitch.IsMsu(image))
            {
                exe = sysexe + "wusa.exe";
                if (string.IsNullOrEmpty(silent)) silent = "/quiet /norestart";
                args = q + " " + silent;
            }
            else if (SilentSwitch.IsCab(image))
            {
                exe = sysexe + "dism.exe";
                args = "/online /add-package /packagepath:" + q + " /quiet /norestart";
            }
            else if ((Path.GetExtension(image) ?? "").ToLowerInvariant() == ".ps1")
            {
                exe = sysexe + "WindowsPowerShell\\v1.0\\powershell.exe";
                args = "-ExecutionPolicy Bypass -NonInteractive -WindowStyle Hidden -File " + q +
                       (silent.Length > 0 ? " " + silent : "");
            }
            else if (SilentSwitch.IsScript(image))   // .cmd / .bat
            {
                exe = sysexe + "cmd.exe";
                args = "/c " + q + (silent.Length > 0 ? " " + silent : "");
            }
            else   // .exe or anything else: run it directly with the admin-supplied silent switch
            {
                exe = image;
                args = silent;
            }
        }

        // True if an exit code means "worked, but a reboot is needed" (Windows Installer / wusa / DISM all use 3010).
        public static bool IsRebootCode(int code) { return code == 3010 || code == 1641; }

        // Does this exit code count as success, given the job's SuccessCodes list (plus the reboot codes, always ok)?
        public static bool IsSuccess(FleetJob j, int code)
        {
            if (IsRebootCode(code)) return true;
            foreach (string part in (j.SuccessCodes ?? "0").Split(','))
            {
                int n;
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n == code) return true;
            }
            return false;
        }
    }
}
