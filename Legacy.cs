// The app was called "DriveCloner" until December 2026. Everything it wrote under that name on a PC, a USB stick or
// inside a backup keeps working here:
//
//  - settings move once, at the first start of Bedrock.exe: HKCU\Software\DriveCloner -> HKCU\Software\Bedrock,
//    %LOCALAPPDATA%\DriveCloner -> %LOCALAPPDATA%\Bedrock, %ProgramData%\DriveCloner -> %ProgramData%\Bedrock;
//  - scheduled backups are re-registered as \Bedrock\Backup - <id> (running %ProgramData%\Bedrock\Bedrock.exe) and the
//    old \DriveCloner\... tasks are deleted, so they keep running on the same days;
//  - files and folders the old name left on drives (Bedrock-tools, the registry / SID / boot backups, the rescue ISO
//    name on the boot USB, saved shares, the boot-menu entry, resume files, backup checks, vault snapshots) are still
//    found: the readers try Names(...) - the new name first, then the old one.
//
// The DPAPI "entropy" strings of saved passwords (Network.cs, Schedule.cs) deliberately keep the old name: changing
// them would make every saved password unreadable.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Bedrock
{
    internal static class Legacy
    {
        public const string OldName = "DriveCloner";
        public const string NewName = "Bedrock";

        // "Bedrock-tools" -> "DriveCloner-tools". Text without the new name comes back unchanged.
        public static string Old(string s) { return s == null ? null : s.Replace(NewName, OldName); }

        // The new name first, then the old one (for readers that look for something on disk).
        public static string[] Names(string s)
        {
            string o = Old(s);
            return string.Equals(o, s, StringComparison.Ordinal) ? new string[] { s } : new string[] { s, o };
        }

        // The first of Path.Combine(root, name) / Path.Combine(root, Old(name)) that exists, else the new-name path.
        public static string Existing(string root, string name)
        {
            foreach (string n in Names(name))
            {
                string p = Path.Combine(root, n);
                if (Directory.Exists(p) || File.Exists(p)) return p;
            }
            return Path.Combine(root, name);
        }

        public static bool AnyExists(string root, string name)
        {
            foreach (string n in Names(name))
                try { if (File.Exists(Path.Combine(root, n)) || Directory.Exists(Path.Combine(root, n))) return true; } catch (Exception) { }
            return false;
        }

        // Per-user settings: no admin rights needed. Runs before anything reads them.
        public static void MigrateUser()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey old = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\" + OldName))
                {
                    if (old != null)
                    {
                        bool fresh;
                        using (Microsoft.Win32.RegistryKey probe = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\" + NewName))
                            fresh = probe == null;
                        if (fresh)
                            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Software\\" + NewName))
                                CopyKey(old, k);
                    }
                }
            }
            catch (Exception) { }
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                MoveFolder(Path.Combine(local, OldName), Path.Combine(local, NewName));
            }
            catch (Exception) { }
        }

        // %ProgramData% and the scheduled tasks: needs admin, and only in a real Windows (not the rescue USB).
        public static void MigrateMachine()
        {
            try
            {
                if (WinPeBuilder.IsWinPe()) return;
                string data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                string oldHome = Path.Combine(data, OldName);
                if (!Directory.Exists(oldHome) || Directory.Exists(BackupPlans.Home)) return;
                // Fails while an old scheduled backup is running (its exe is in there): then it is tried at the next start.
                Directory.Move(oldHome, BackupPlans.Home);
                try { File.Delete(Path.Combine(BackupPlans.Home, OldName + ".exe")); } catch (Exception) { }
                if (!TaskSched.Available) return;
                foreach (BackupPlan p in BackupPlans.LoadAll())
                {
                    if (p.Foreign || p.Id.Length == 0) continue;
                    string oldTask = "\\" + OldName + "\\Backup - " + p.Id;
                    if (!TaskSched.ExistsByName(oldTask)) continue;
                    try { TaskSched.Register(p); TaskSched.DeleteByName(oldTask); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        private static void MoveFolder(string from, string to)
        {
            if (!Directory.Exists(from) || Directory.Exists(to)) return;
            try { Directory.Move(from, to); }
            catch (Exception) { }
        }

        private static void CopyKey(Microsoft.Win32.RegistryKey from, Microsoft.Win32.RegistryKey to)
        {
            foreach (string v in from.GetValueNames())
                try { to.SetValue(v, from.GetValue(v, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames), from.GetValueKind(v)); } catch (Exception) { }
            foreach (string s in from.GetSubKeyNames())
                try
                {
                    using (Microsoft.Win32.RegistryKey a = from.OpenSubKey(s))
                    using (Microsoft.Win32.RegistryKey b = to.CreateSubKey(s))
                        if (a != null && b != null) CopyKey(a, b);
                }
                catch (Exception) { }
        }
    }
}
