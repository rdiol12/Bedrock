using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// Command-line backup (no window), for scripts, Task Scheduler set up by hand, and the rescue USB:
//
//   Bedrock.exe /backup /disk:<number or serial> /to:<folder> [/wim:<letter>] [/keep:<n>] [/noverify] [/skipbad] [/small] [/name:<name>]
//
//   CliBackup        what to back up and where (from the command line).
//   CliBackupRunner  finds the drive (by number or serial), calls the normal backup code in MainForm - exactly what the
//                    "Back up a drive" page does - then deletes the oldest backups beyond /keep.
//   Cli              parses the command line and shows progress in the console.
//
// (Bedrock used to have a "Scheduled backups" page that registered its own Windows tasks. It was removed in
// December 2026; Legacy.RemoveScheduledBackups deletes the tasks it left behind.)

namespace Bedrock
{
    internal sealed class CliBackup
    {
        public string Name = "";
        public bool Wim;                       // false = exact image (.vhd / .img), true = one partition as .wim
        public string DiskSerial = "", DiskName = "";
        public long DiskSize;
        public int DiskNumber = -1;
        public long PartOffset = -1;           // .wim: which partition (by its offset on the disk)
        public string PartLabel = "";
        public string Folder = "";
        public bool Verify = true, SkipBad, Small;
        public int Keep;                       // 0 = keep all

        public bool IsShare { get { return Folder.StartsWith("\\\\"); } }
    }

    internal static class CliBackupRunner
    {
        // File names start with this, then " yyyy-MM-dd HHmm.ext".
        private static string Stem(CliBackup p) { return SafeId(p.Name); }

        public static string SafeId(string name)
        {
            string s = Regex.Replace(name ?? "", "[^A-Za-z0-9]+", "-").Trim('-');
            if (s.Length > 40) s = s.Substring(0, 40).Trim('-');
            return s.Length > 0 ? s : "backup";
        }

        public static DiskInfo FindDisk(CliBackup p)
        {
            List<DiskInfo> disks = Inventory.List();
            string serial = (p.DiskSerial ?? "").Trim();
            DiskInfo hit = null; int count = 0;
            if (serial.Length > 0)
            {
                foreach (DiskInfo d in disks)
                    if (string.Equals(d.Serial.Trim(), serial, StringComparison.OrdinalIgnoreCase) && (p.DiskSize <= 0 || d.Size == p.DiskSize)) { hit = d; count++; }
                if (count == 1) return hit;
                if (count > 1) return null;
            }
            // No serial (some USB enclosures report none): model + size must match exactly one drive.
            count = 0;
            foreach (DiskInfo d in disks)
                if (d.Name == p.DiskName && d.Size == p.DiskSize && (serial.Length == 0 || d.Serial.Trim().Length == 0)) { hit = d; count++; }
            return count == 1 ? hit : null;
        }

        public static PartInfo FindPart(DiskInfo d, CliBackup p)
        {
            foreach (PartInfo part in d.Parts) if (part.Offset == p.PartOffset) return part;
            return null;
        }

        // The share path to use. When Windows itself can't find the PC by name (usual in the rescue USB, which has no
        // LLMNR/mDNS lookup), the PC is looked up on the network directly and its IP address is used instead.
        private static string ReachableFolder(Job job, string folder)
        {
            SmbPath sp = SmbPath.Parse(folder);
            if (sp == null || SmbFinder.IsIPv4(sp.Host)) return folder;
            SmbFinder.Resolved r = SmbFinder.Resolve(sp.Host);
            if (r.Address == null)
            {
                job.Log("Could not find the PC \"" + sp.Host + "\" on the network (tried DNS, NetBIOS, LLMNR, mDNS and a network scan) - trying the name anyway.");
                return folder;
            }
            if (r.OsCanResolve) return folder;
            job.Log("Found " + sp.Host + " at " + r.Address + " (" + r.Via + ") - connecting to it by its address.");
            return sp.Build(r.Address.ToString());
        }

        // Runs the backup once. Returns the backup file.
        public static string Run(Job job, CliBackup p)
        {
            job.Begin("Backup: " + p.Name, 0);
            DiskInfo disk = FindDisk(p);
            if (disk == null)
                throw new IOException("The drive to back up (" + p.DiskName + ", " + Util.Size(p.DiskSize) +
                    (p.DiskSerial.Length > 0 ? ", serial " + p.DiskSerial : "") + ") is not connected, or more than one drive matches it.");
            job.Log("Drive to back up: " + disk + "");

            // A share must already be reachable (signed in, or "net use" first).
            {
                string folder = p.IsShare ? ReachableFolder(job, p.Folder) : p.Folder;
                Directory.CreateDirectory(folder);
                char letter = RootLetter(folder);
                foreach (PartInfo part in disk.Parts)
                    if (letter != '\0' && part.Letter == letter)
                        throw new IOException("The backup folder " + folder + " is on the drive being backed up. Pick a folder on another drive.");

                string stem = Stem(p) + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
                string path;
                if (!p.Wim)
                {
                    string ext = Vhd.CanHold(disk) ? Vhd.ExtensionFor(disk) : ".img";
                    path = Path.Combine(folder, stem + ext);
                    CheckRoom(job, folder, disk.Size, true);
                    job.Note("Source", "disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial);
                    job.Note("Target", path);
                    MainForm.RunImageBackup(job, disk, path, p.Verify, p.SkipBad);
                }
                else
                {
                    PartInfo part = FindPart(disk, p);
                    if (part == null) throw new IOException("The partition to back up (" + p.PartLabel + ") is no longer on " + disk.Name + ".");
                    if (part.Letter == '\0') throw new IOException("The partition to back up (" + p.PartLabel + ") has no drive letter right now, so it cannot be read.");
                    string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    if (!string.IsNullOrEmpty(windowsDir) && char.ToUpperInvariant(windowsDir[0]) == part.Letter)
                        throw new IOException("The running Windows (" + part.Letter + ":) cannot be saved as a .wim while it runs. Back it up as an exact copy instead (leave out /wim).");
                    path = Path.Combine(folder, stem + ".wim");
                    long used = -1;
                    try { DriveInfo s = new DriveInfo(part.Letter + ":\\"); used = s.TotalSize - s.TotalFreeSpace; } catch (Exception) { }
                    if (used > 0) CheckRoom(job, folder, used / 2, false);
                    VolumeItem v = new VolumeItem();
                    v.Letter = part.Letter; v.Label = part.Label; v.Size = part.Size; v.DiskNumber = disk.Number; v.DiskName = disk.Name;
                    v.HasWindows = Directory.Exists(part.Letter + ":\\Windows\\System32");
                    string name = (v.HasWindows ? "Windows" : (v.Label.Length > 0 ? v.Label : "Drive " + v.Letter)) + " from " +
                                  (disk.Name.Length > 0 ? disk.Name : "disk " + disk.Number) + ", " + DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
                    bool verify = p.Verify;
                    job.AskYesNo = delegate(string t, string m) { return verify; };   // the .sha256 check file = "check afterwards"
                    job.Note("Source", v.Root + "  (disk " + disk.Number + " - " + disk.Name + " - SN " + disk.Serial + ")");
                    job.Note("Target", path);
                    MainForm.RunWimBackup(job, v, path, name, p.Small);
                }
                Prune(job, folder, p, path);
                return path;
            }
        }

        private static char RootLetter(string path)
        {
            string root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':' ? '\0' : char.ToUpperInvariant(root[0]);
        }

        private static void CheckRoom(Job job, string folder, long need, bool fat32Matters)
        {
            try
            {
                if (folder.StartsWith("\\\\")) return;
                DriveInfo di = new DriveInfo(Path.GetPathRoot(folder));
                if (fat32Matters && string.Equals(di.DriveFormat, "FAT32", StringComparison.OrdinalIgnoreCase) && need > 4294967296L)
                    throw new IOException("The backup drive " + di.Name + " is FAT32, which cannot hold a file bigger than 4 GB. Use an NTFS or exFAT drive.");
                if (di.AvailableFreeSpace < need)
                    job.Log("Note: " + di.Name + " has " + Util.Size(di.AvailableFreeSpace) + " free, less than " + Util.Size(need) +
                            ". Empty space is not written, so it may still fit. Older backups are deleted only after this one succeeds.");
            }
            catch (IOException) { throw; }
            catch (Exception) { }
        }

        // Keeps the newest `Keep` backups with this name (same name prefix + date stamp) and deletes the rest.
        private static void Prune(Job job, string folder, CliBackup p, string justMade)
        {
            if (p.Keep <= 0) return;
            Regex mineRx = new Regex("^" + Regex.Escape(Stem(p)) + @" \d{4}-\d{2}-\d{2} \d{4}\.(vhd|vhdx|img|wim)$", RegexOptions.IgnoreCase);
            List<string> mine = new List<string>();
            foreach (string f in Directory.GetFiles(folder))
                if (mineRx.IsMatch(Path.GetFileName(f))) mine.Add(f);
            mine.Sort(StringComparer.OrdinalIgnoreCase);
            mine.Reverse();   // newest first (the stamp sorts by date)
            for (int i = p.Keep; i < mine.Count; i++)
            {
                if (string.Equals(mine[i], justMade, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(mine[i]);
                    BackupCheck.Delete(mine[i]);
                    try { File.Delete(ImageHash.SidecarPath(mine[i])); } catch (Exception) { }
                    job.Log("Deleted an older backup (keeping the newest " + p.Keep + "): " + Path.GetFileName(mine[i]));
                }
                catch (Exception ex) { job.Log("Could not delete the older backup " + Path.GetFileName(mine[i]) + ": " + ex.Message); }
            }
        }
    }

    // Command line (no window):
    //   Bedrock.exe /backup /disk:<number or serial> /to:<folder> [/wim:<letter>] [/keep:<n>] [/noverify] [/skipbad] [/small] [/name:<name>]
    internal static class Cli
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int pid);

        private static void Say(string s) { try { Console.WriteLine(s); } catch (Exception) { } }

        public static bool Wants(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            string a = args[0].ToLowerInvariant().TrimStart('-', '/');
            return a == "backup" || a == "help" || a == "?";
        }

        public static int Run(string[] args, bool isAdmin)
        {
            try { AttachConsole(-1); Say(""); } catch (Exception) { }
            string verb = args[0].ToLowerInvariant().TrimStart('-', '/');
            if (verb == "help" || verb == "?") { Usage(); return 0; }
            if (!isAdmin) { Say("Bedrock: run this from an administrator command prompt (it reads drives directly)."); return 3; }
            string err;
            CliBackup p = FromArgs(args, out err);
            if (p == null) { Say(err); Say(""); Usage(); return 2; }

            bool created;
            using (Mutex m = new Mutex(false, "Global\\Bedrock.CommandLineBackup", out created))
            {
                bool mine = false;
                try { mine = m.WaitOne(0); } catch (AbandonedMutexException) { mine = true; }
                if (!mine) { Say("Another command-line backup is still running. Not starting a second one."); return 4; }
                try { return RunJob(p); }
                finally { m.ReleaseMutex(); }
            }
        }

        private static int RunJob(CliBackup p)
        {
            Job job = new Job();
            string file = null;
            Thread t = new Thread(delegate()
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
                try { file = CliBackupRunner.Run(job, p); }
                catch (OperationCanceledException) { job.Cancelled = true; job.Log("Cancelled."); }
                catch (Exception ex) { job.Error = ex.Message; job.Log("ERROR: " + ex.Message); }
                finally { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); job.Finished = true; }
            });
            t.IsBackground = true;
            t.Start();
            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; job.CancelRequested = true; };

            DateTime lastShown = DateTime.MinValue;
            string line;
            while (!job.Finished)
            {
                Thread.Sleep(500);
                while (job.TryTakeLog(out line)) Say(line);
                if ((DateTime.UtcNow - lastShown).TotalSeconds >= 10 && job.Total > 0)
                {
                    lastShown = DateTime.UtcNow;
                    Say("  " + job.Phase + ": " + (100.0 * job.Done / job.Total).ToString("0.0", CultureInfo.InvariantCulture) + "%  (" + Util.Size(job.Done) + " of " + Util.Size(job.Total) + ")");
                }
            }
            t.Join(2000);
            while (job.TryTakeLog(out line)) Say(line);

            string report = JobReport.Write(job, delegate(string s) { return s; });
            // In the rescue USB the report folder is on the RAM drive - keep a copy next to the backup too.
            if (report != null && file != null)
                try { File.Copy(report, Path.ChangeExtension(file, null) + ".report.txt", true); } catch (Exception) { }
            if (job.Summary != null) { Say(""); Say(job.Summary); }
            if (report != null) Say("Report: " + report);
            if (job.Error != null) { Say(""); Say("FAILED: " + job.Error); return 1; }
            return job.Cancelled ? 5 : 0;
        }

        private static CliBackup FromArgs(string[] args, out string err)
        {
            err = null;
            CliBackup p = new CliBackup();
            p.Keep = 0;
            string disk = null, wim = null;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i], k = a, v = "";
                int c = a.IndexOf(':');
                if (c > 0) { k = a.Substring(0, c); v = a.Substring(c + 1).Trim('"'); }
                k = k.ToLowerInvariant().TrimStart('-', '/');
                int n;
                switch (k)
                {
                    case "disk": disk = v; break;
                    case "to": p.Folder = v; break;
                    case "wim": wim = v.TrimEnd(':', '\\'); break;
                    case "keep": if (int.TryParse(v, out n)) p.Keep = Math.Max(0, n); break;
                    case "noverify": p.Verify = false; break;
                    case "skipbad": p.SkipBad = true; break;
                    case "small": p.Small = true; break;
                    case "name": p.Name = v; break;
                    default: err = "Unknown option: " + a; return null;
                }
            }
            if (string.IsNullOrEmpty(disk) || p.Folder.Length == 0) { err = "/disk: and /to: are both needed."; return null; }
            DiskInfo d = null;
            int num;
            foreach (DiskInfo x in Inventory.List())
                if ((int.TryParse(disk, out num) && x.Number == num) || string.Equals(x.Serial.Trim(), disk.Trim(), StringComparison.OrdinalIgnoreCase)) { d = x; break; }
            if (d == null) { err = "No drive matches /disk:" + disk + ". Drives found:\r\n" + DiskList(); return null; }
            p.DiskSerial = d.Serial.Trim(); p.DiskName = d.Name; p.DiskSize = d.Size; p.DiskNumber = d.Number;
            if (wim != null)
            {
                p.Wim = true;
                char L = wim.Length > 0 ? char.ToUpperInvariant(wim[0]) : '\0';
                foreach (PartInfo part in d.Parts) if (part.Letter == L) { p.PartOffset = part.Offset; p.PartLabel = L + ": " + part.Label; }
                if (p.PartOffset < 0) { err = "Disk " + d.Number + " has no partition " + L + ":."; return null; }
            }
            if (p.Name.Length == 0) p.Name = CliBackupRunner.SafeId(d.Name);
            p.Folder = Path.GetFullPath(p.Folder);
            return p;
        }

        private static string DiskList()
        {
            StringBuilder sb = new StringBuilder();
            foreach (DiskInfo x in Inventory.List()) sb.Append("  ").Append(x).Append("  SN ").Append(x.Serial.Trim()).Append("\r\n");
            return sb.ToString();
        }

        private static void Usage()
        {
            Say("Bedrock command line (run as administrator; works in Windows and in the rescue USB):");
            Say("  Bedrock.exe /backup /disk:<number or serial> /to:<folder> [options]");
            Say("      /wim:<letter>   save one partition as .wim instead of an exact copy of the whole drive");
            Say("      /keep:<n>       keep the newest n backups of this name in the folder, delete older ones");
            Say("      /name:<name>    file name start (default: the drive's model)");
            Say("      /noverify  /skipbad  /small");
            Say("Example:  Bedrock.exe /backup /disk:0 /to:E:\\Backups /keep:3");
            Say("In a batch file:  start /wait \"\" Bedrock.exe /backup ...   (waits, and sets %ERRORLEVEL%)");
            Say("Exit code: 0 OK, 1 failed, 2 bad command, 3 not administrator, 4 another backup running, 5 cancelled.");
        }
    }
}
