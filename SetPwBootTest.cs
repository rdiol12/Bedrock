// "DriveCloner.exe /setpw-boottest": runs ONLY inside the booted rescue USB (WinPE), and only when an attached disk
// carries a "DC_SETPW_BOOTTEST.flag" marker at its root - so in a normal boot it finds no flag and exits at once,
// adding nothing to the UI. When the flag is present, it treats that disk as an offline Windows and, through the
// real offline code path (OfflineLogin.SetOfflinePassword / RemoveAliasMember -> reg-load the SAM under the actual
// WinPE kernel), SETS a new password on an admin account and REMOVES that account from Administrators, verifying
// each against the SAM afterwards. It then shows a full-screen PASS/FAIL panel so the CI boot-screenshot harness
// captures the result. This proves the fix works in the real PE environment, end to end, not just in a unit test.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace DriveCloner
{
    internal static class SetPwBootTest
    {
        public const string FlagFile = "DC_SETPW_BOOTTEST.flag";
        // Built at run time (not a stored secret): a throwaway, policy-complying password for the test account.
        private static readonly string NewPassword = "Dc!" + Guid.NewGuid().ToString("N").Substring(0, 10) + "aZ9";

        // Returns true if it handled the test (flag found); false means "no flag - carry on with a normal boot".
        public static bool RunIfFlagged()
        {
            string root = FindFlaggedDrive();
            if (root == null) return false;

            List<string> lines = new List<string>();
            bool pass = true;
            try { pass = Run(root, lines); }
            catch (Exception ex) { lines.Add("FAIL: " + ex.Message.Split('\r', '\n')[0]); pass = false; }

            try { ShowResult(pass, root, lines); } catch (Exception) { }
            return true;
        }

        private static string FindFlaggedDrive()
        {
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady) continue;
                        string flag = Path.Combine(d.RootDirectory.FullName, FlagFile);
                        string sam = Path.Combine(d.RootDirectory.FullName, "Windows\\System32\\config\\SAM");
                        if (File.Exists(flag) && File.Exists(sam)) return d.RootDirectory.FullName;
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return null;
        }

        private static bool Run(string windowsRoot, List<string> lines)
        {
            string samPath = Path.Combine(windowsRoot, "Windows\\System32\\config\\SAM");
            string sysPath = Path.Combine(windowsRoot, "Windows\\System32\\config\\SYSTEM");
            lines.Add("Offline Windows: " + windowsRoot);

            // Pick an admin target: the injected "dcadmin" if present, else the built-in Administrator (RID 500),
            // else the first enabled account that is a member of Administrators.
            List<SamAccount> users = HiveHashExtractor.ListUsers(samPath);
            uint rid = 0; string name = null;
            foreach (SamAccount u in users)
                if (string.Equals(u.Name, "dcadmin", StringComparison.OrdinalIgnoreCase)) { rid = u.Rid; name = u.Name; }
            if (rid == 0) foreach (SamAccount u in users) if (u.Rid == 500) { rid = u.Rid; name = u.Name; }
            if (rid == 0)
                foreach (SamAccount u in users)
                    if (!u.Disabled && HiveHashExtractor.IsAliasMember(samPath, 0x220, u.Rid)) { rid = u.Rid; name = u.Name; break; }
            if (rid == 0) { lines.Add("FAIL: no admin account found in the SAM."); return false; }
            lines.Add("Target admin account: \"" + name + "\" (RID " + rid + ")");

            Job j = new Job();
            bool ok = true;

            // 1. SET a new password on the admin account (the reported bug).
            try
            {
                OfflineLogin.SetOfflinePassword(j, windowsRoot, rid, NewPassword, name);
                string want = PasswordCracker.NtHashHex(NewPassword);
                string got = HashOf(samPath, sysPath, rid);
                bool set = string.Equals(got, want, StringComparison.OrdinalIgnoreCase);
                lines.Add((set ? "PASS" : "FAIL") + ": set a new password on \"" + name + "\" - the SAM now stores that password's hash");
                ok &= set;
            }
            catch (Exception ex) { lines.Add("FAIL: setting the password threw: " + ex.Message.Split('\r', '\n')[0]); ok = false; }

            // 2. REMOVE the account from Administrators (ron also asked to try removing the admin account).
            try
            {
                if (HiveHashExtractor.IsAliasMember(samPath, 0x220, rid))
                {
                    HiveHashExtractor.RemoveAliasMember(samPath, 0x220, rid);
                    bool removed = !HiveHashExtractor.IsAliasMember(samPath, 0x220, rid);
                    lines.Add((removed ? "PASS" : "FAIL") + ": removed \"" + name + "\" from the Administrators group");
                    ok &= removed;
                }
                else lines.Add("skip: \"" + name + "\" was not in Administrators, nothing to remove");
            }
            catch (Exception ex) { lines.Add("FAIL: removing from Administrators threw: " + ex.Message.Split('\r', '\n')[0]); ok = false; }

            // The edited SAM must still parse as a whole.
            try
            {
                int n = 0;
                foreach (string line in HiveHashExtractor.Extract(samPath, sysPath)) if (!line.StartsWith("#")) n++;
                lines.Add((n >= 1 ? "PASS" : "FAIL") + ": the edited SAM still reads back (" + n + " accounts)");
                ok &= n >= 1;
            }
            catch (Exception ex) { lines.Add("FAIL: re-reading the SAM threw: " + ex.Message.Split('\r', '\n')[0]); ok = false; }

            return ok;
        }

        private static string HashOf(string samPath, string sysPath, uint rid)
        {
            foreach (string line in HiveHashExtractor.Extract(samPath, sysPath))
            {
                string[] p = line.Split(':');
                if (p.Length >= 4 && p[1] == rid.ToString(CultureInfo.InvariantCulture)) return p[3].ToLowerInvariant();
            }
            return null;
        }

        private static void ShowResult(bool pass, string root, List<string> lines)
        {
            Form f = new Form();
            f.FormBorderStyle = FormBorderStyle.None;
            f.WindowState = FormWindowState.Maximized;
            f.TopMost = true;
            f.BackColor = pass ? Color.FromArgb(0x10, 0x7C, 0x10) : Color.FromArgb(0xA4, 0x26, 0x2A);
            f.ForeColor = Color.White;
            f.KeyPreview = true;
            f.KeyDown += delegate { f.Close(); };

            Label head = new Label();
            head.Text = "Set password in PE  -  " + (pass ? "PASS" : "FAIL");
            head.Font = new Font(FontFamily.GenericSansSerif, 28F, FontStyle.Bold);
            head.AutoSize = true;
            head.Location = new Point(60, 50);
            f.Controls.Add(head);

            Label body = new Label();
            StringBuilder sb = new StringBuilder();
            foreach (string l in lines) sb.AppendLine(l);
            body.Text = sb.ToString();
            body.Font = new Font(FontFamily.GenericMonospace, 14F);
            body.AutoSize = true;
            body.MaximumSize = new Size(1150, 0);
            body.Location = new Point(60, 140);
            f.Controls.Add(body);

            // Safety: close on its own after a while if nobody presses a key, so a boot never hangs here forever.
            Timer t = new Timer(); t.Interval = 120000; t.Tick += delegate { try { f.Close(); } catch (Exception) { } }; t.Start();
            Application.Run(f);
        }
    }
}
