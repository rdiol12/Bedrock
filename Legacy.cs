// The app was called "DriveCloner" until December 2026. Everything it wrote under that name on a PC, a USB stick or
// inside a backup keeps working here:
//
//  - settings move once, at the first start of Bedrock.exe: HKCU\Software\DriveCloner -> HKCU\Software\Bedrock,
//    %LOCALAPPDATA%\DriveCloner -> %LOCALAPPDATA%\Bedrock, %ProgramData%\DriveCloner -> %ProgramData%\Bedrock;
//  - the scheduled-backup tasks the old "Scheduled backups" page left (under either name) are deleted, since that page
//    is gone (see RemoveScheduledBackups);
//  - files and folders the old name left on drives (Bedrock-tools, the registry / SID / boot backups, the rescue ISO
//    name on the boot USB, saved shares, the boot-menu entry, resume files, backup checks, vault snapshots) are still
//    found: the readers try Names(...) - the new name first, then the old one.
//
// The DPAPI "entropy" string of saved share passwords (Network.cs) deliberately keeps the old name: changing
// it would make every saved password unreadable.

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

        // %ProgramData%: needs admin, and only in a real Windows (not the rescue USB).
        public static void MigrateMachine()
        {
            try
            {
                if (WinPeBuilder.IsWinPe()) return;
                string data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                RemoveScheduledBackups(data);
                MoveFolder(Path.Combine(data, OldName), Path.Combine(data, NewName));
            }
            catch (Exception) { }
        }

        // Bedrock (and DriveCloner before it) had a "Scheduled backups" page until December 2026. It saved each schedule
        // as %ProgramData%\<name>\Schedules\<id>.plan and registered the Windows task \<name>\Backup - <id>, which ran
        // a private copy of the exe in %ProgramData%\<name>. The page is gone, so those tasks would keep running an old
        // copy forever with nothing left to change or stop them: delete the tasks, the plans and the copy.
        // (Backups they already made are not touched.)
        private static void RemoveScheduledBackups(string data)
        {
            string schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            foreach (string name in new string[] { NewName, OldName })
            {
                string home = Path.Combine(data, name), plans = Path.Combine(home, "Schedules");
                if (!Directory.Exists(plans)) continue;
                bool allGone = true;
                foreach (string plan in Directory.GetFiles(plans, "*.plan"))
                {
                    string id = Path.GetFileNameWithoutExtension(plan);
                    foreach (string folder in new string[] { NewName, OldName })
                    {
                        string task = "\\" + folder + "\\Backup - " + id;
                        try
                        {
                            if (!File.Exists(schtasks) || Proc.Run(schtasks, "/Query /TN \"" + task + "\"", null, null, new StringBuilder()) != 0) continue;
                            if (Proc.Run(schtasks, "/Delete /TN \"" + task + "\" /F", null, null, new StringBuilder()) != 0) allGone = false;
                        }
                        catch (Exception) { allGone = false; }
                    }
                }
                if (!allGone) continue;   // try again at the next start rather than leave a task without its plan
                try { Directory.Delete(plans, true); } catch (Exception) { }
                foreach (string exe in new string[] { NewName + ".exe", OldName + ".exe" })
                    try { File.Delete(Path.Combine(home, exe)); } catch (Exception) { }   // in use while a backup runs: next start
            }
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
