// "DriveCloner.exe /setpw-selftest <work folder> <log file>": proves the offline "Set password" path end to end on
// a REAL SAM, on the build machine (CI, elevated). It creates two throwaway local accounts - one WITH a password,
// one WITHOUT - "reg save"s this machine's SAM and SYSTEM into <work>\Windows\System32\config, then uses the exact
// offline code path (OfflineLogin.SetOfflinePassword -> reg-load the hive -> grow/write the V record) to:
//   A. set a new password on the account that already had one,
//   B. set a password on the account that had NONE (the case that used to silently fail - the regression this guards),
//   C. blank a password.
// After each, it re-reads the SAM and checks the stored NT hash decrypts back to exactly the password it set. The
// throwaway accounts are always deleted again. Exit code 0 = everything passed.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal static class SetPwSelfTest
    {
        public static int RunCli(string[] args)
        {
            int i = Array.FindIndex(args, delegate(string a) { return a.Equals("/setpw-selftest", StringComparison.OrdinalIgnoreCase); });
            string work = i + 1 < args.Length ? args[i + 1] : null;
            string logFile = i + 2 < args.Length ? args[i + 2] : null;
            StringBuilder log = new StringBuilder();
            bool ok;
            try { ok = Run(work, delegate(string s) { log.AppendLine(s); }); }
            catch (Exception ex) { log.AppendLine("FAIL: " + ex); ok = false; }
            log.AppendLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
            if (logFile != null) File.WriteAllText(logFile, log.ToString());
            else Console.Write(log.ToString());
            return ok ? 0 : 1;
        }

        private sealed class Check
        {
            public int Failed;
            public Action<string> Log;
            public void That(bool cond, string what) { Log((cond ? "ok    " : "FAIL  ") + what); if (!cond) Failed++; }
        }

        // Unique throwaway account names so a re-run never collides with a leftover.
        private static readonly string Tag = DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        private static readonly string UserWithPw = "dcpw_" + Tag + "_a";
        private static readonly string UserNoPw = "dcpw_" + Tag + "_b";

        public static bool Run(string work, Action<string> log)
        {
            if (string.IsNullOrEmpty(work)) throw new ArgumentException("A work folder is required.");
            Check c = new Check { Log = log };
            string cfg = Path.Combine(work, "Windows", "System32", "config");
            Directory.CreateDirectory(cfg);
            string samPath = Path.Combine(cfg, "SAM");
            string sysPath = Path.Combine(cfg, "SYSTEM");

            // Built at run time (not stored secrets): throwaway, policy-complying passwords for the test accounts.
            string seed = Guid.NewGuid().ToString("N").Substring(0, 8);
            string origPw = "Og!" + seed + "aZ1";   // the account that starts with a password
            string newPw = "Nw!" + seed + "aZ2";     // set onto that account
            string freshPw = "Fr!" + seed + "aZ3";   // set onto the account that had NO password (the regression case)

            try
            {
                // 1. Two throwaway local accounts on this machine: one with a password, one with none.
                Net("user " + UserWithPw + " " + origPw + " /add", log);
                Net("user " + UserNoPw + " /add", log);                // no password -> blank account, no AES hash slot

                // 2. Snapshot this machine's live SAM + SYSTEM into the offline layout (needs elevation; CI runs elevated).
                RegSave("HKLM\\SAM", samPath, log);
                RegSave("HKLM\\SYSTEM", sysPath, log);
                c.That(File.Exists(samPath) && new FileInfo(samPath).Length > 0, "SAM snapshot saved");
                c.That(File.Exists(sysPath) && new FileInfo(sysPath).Length > 0, "SYSTEM snapshot saved");

                uint ridWith = HiveHashExtractor.FindRidByName(samPath, UserWithPw);
                uint ridNo = HiveHashExtractor.FindRidByName(samPath, UserNoPw);
                c.That(ridWith != 0, "found RID for the account with a password (" + ridWith + ")");
                c.That(ridNo != 0, "found RID for the account with no password (" + ridNo + ")");

                // Baseline: the with-password account's stored hash is origPw's; the no-password account's is blank.
                c.That(string.Equals(HashOf(samPath, sysPath, ridWith), PasswordCracker.NtHashHex(origPw), StringComparison.OrdinalIgnoreCase),
                       "baseline: account's stored hash matches its real password");
                c.That(string.Equals(HashOf(samPath, sysPath, ridNo), PasswordCracker.BlankNt, StringComparison.OrdinalIgnoreCase),
                       "baseline: passwordless account has the blank NT hash");

                Job j = new Job();

                // A. Overwrite an EXISTING hash slot.
                OfflineLogin.SetOfflinePassword(j, work, ridWith, newPw, UserWithPw);
                c.That(string.Equals(HashOf(samPath, sysPath, ridWith), PasswordCracker.NtHashHex(newPw), StringComparison.OrdinalIgnoreCase),
                       "A: set a new password on an account that already had one");

                // B. The regression: SET a password on an account that had NONE (grows the V record to add a slot).
                OfflineLogin.SetOfflinePassword(j, work, ridNo, freshPw, UserNoPw);
                c.That(string.Equals(HashOf(samPath, sysPath, ridNo), PasswordCracker.NtHashHex(freshPw), StringComparison.OrdinalIgnoreCase),
                       "B: set a password on a PASSWORDLESS account (used to silently do nothing)");

                // C. Blank it again.
                OfflineLogin.SetOfflinePassword(j, work, ridWith, "", UserWithPw);
                c.That(string.Equals(HashOf(samPath, sysPath, ridWith), PasswordCracker.BlankNt, StringComparison.OrdinalIgnoreCase),
                       "C: blank a password");

                // The edited SAM must still parse as a whole (all accounts still enumerable with their hashes).
                int accounts = 0;
                foreach (string line in HiveHashExtractor.Extract(samPath, sysPath))
                    if (!line.StartsWith("#")) accounts++;
                c.That(accounts >= 2, "the edited SAM still parses (" + accounts + " accounts read back)");
            }
            finally
            {
                Net("user " + UserWithPw + " /delete", log);
                Net("user " + UserNoPw + " /delete", log);
            }

            return c.Failed == 0;
        }

        // The stored NT hash (lower-case hex) for one RID, read straight back out of the offline SAM.
        private static string HashOf(string samPath, string sysPath, uint rid)
        {
            foreach (string line in HiveHashExtractor.Extract(samPath, sysPath))
            {
                string[] p = line.Split(':');
                if (p.Length >= 4 && p[1] == rid.ToString(CultureInfo.InvariantCulture)) return p[3].ToLowerInvariant();
            }
            return null;
        }

        private static void Net(string a, Action<string> log) { Run(Path.Combine(Environment.SystemDirectory, "net.exe"), a, log, false); }

        private static void RegSave(string hive, string file, Action<string> log)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
            Run(Path.Combine(Environment.SystemDirectory, "reg.exe"), "save " + hive + " \"" + file + "\" /y", log, true);
        }

        private static void Run(string exe, string a, Action<string> log, bool mustSucceed)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, a);
            psi.UseShellExecute = false; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                string so = p.StandardOutput.ReadToEnd();
                string se = p.StandardError.ReadToEnd();
                p.WaitForExit();
                string tail = (so + se).Replace("\r", " ").Replace("\n", " ").Trim();
                if (tail.Length > 160) tail = tail.Substring(0, 160);
                log("  $ " + Path.GetFileName(exe) + " " + a + "  -> exit " + p.ExitCode + (tail.Length > 0 ? "  [" + tail + "]" : ""));
                if (mustSucceed && p.ExitCode != 0) throw new IOException(Path.GetFileName(exe) + " " + a + " failed (exit " + p.ExitCode + ").");
            }
        }
    }
}
