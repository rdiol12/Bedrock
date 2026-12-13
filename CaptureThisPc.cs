// "Capture this PC": finds the Windows installed on the PC the rescue USB was started on, reads what it is (edition,
// version, PC name, 64-bit or not, generalized or not) from its own registry, and captures it into a .wim that
// "Restore a backup" (and its "will it run on this PC?" check) can put on this or another PC.
// The page itself is in MainFormCapture.cs; the capture is DISM /Capture-Image (Wim.CaptureNamed in Imaging.cs).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    // One installed Windows found on the PC's drives.
    internal sealed class PcWindows
    {
        public char Letter;
        public string Label = "";
        public long Size, Used;
        public int DiskNumber;
        public string DiskName = "", Bus = "";
        public string Product = "Windows", Version = "", Build = "", Edition = "", Arch = "", PcName = "";
        public bool Generalized, ReadOk;

        public string Root { get { return Letter + ":\\"; } }
        public bool OnUsb { get { return string.Equals(Bus, "USB", StringComparison.OrdinalIgnoreCase); } }

        // "Windows 11 Pro 24H2"
        public string Title { get { return Product + (Version.Length > 0 ? " " + Version : ""); } }

        // "RON-PC  ·  64-bit  ·  86 GB used of 476 GB  ·  disk 0, Samsung SSD 980"
        public string Details
        {
            get
            {
                List<string> p = new List<string>();
                if (PcName.Length > 0) p.Add(PcName);
                if (Arch.Length > 0) p.Add(Arch);
                if (Used > 0) p.Add(Util.Size(Used) + " used of " + Util.Size(Size));
                p.Add("disk " + DiskNumber + (DiskName.Length > 0 ? ", " + DiskName : "") + (OnUsb ? " (USB)" : ""));
                return string.Join("  ·  ", p.ToArray());
            }
        }
    }

    internal static class PcCapture
    {
        // The harness replaces this to show the page without real drives.
        public static Func<List<DiskInfo>, List<PcWindows>> Finder = FindReal;

        public static List<PcWindows> Find(List<DiskInfo> disks) { return Finder(disks ?? new List<DiskInfo>()); }

        // Every partition with a letter and a Windows folder, except the Windows that is running now (the rescue's X:,
        // or this PC's own C: in full Windows: its files are in use). Internal drives first, then USB ones.
        private static List<PcWindows> FindReal(List<DiskInfo> disks)
        {
            List<PcWindows> found = new List<PcWindows>();
            char running = '\0';
            try
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(win)) running = char.ToUpperInvariant(win[0]);
            }
            catch (Exception) { }
            foreach (DiskInfo d in disks)
                foreach (PartInfo p in d.Parts)
                {
                    if (p.Letter == '\0' || char.ToUpperInvariant(p.Letter) == running) continue;
                    try { if (!File.Exists(p.Letter + @":\Windows\System32\config\SYSTEM")) continue; }
                    catch (Exception) { continue; }
                    PcWindows w = new PcWindows();
                    w.Letter = char.ToUpperInvariant(p.Letter);
                    w.Label = p.Label;
                    w.Size = p.Size;
                    w.DiskNumber = d.Number;
                    w.DiskName = d.Name;
                    w.Bus = d.Bus;
                    try
                    {
                        DriveInfo di = new DriveInfo(w.Root);
                        w.Size = di.TotalSize;
                        w.Used = di.TotalSize - di.TotalFreeSpace;
                    }
                    catch (Exception) { }
                    Read(w);
                    found.Add(w);
                }
            found.Sort(delegate(PcWindows a, PcWindows b)
            {
                int c = a.OnUsb.CompareTo(b.OnUsb);
                return c != 0 ? c : a.Letter.CompareTo(b.Letter);
            });
            return found;
        }

        // Reads the Windows' own registry (loads its hives for a moment, then unloads them).
        private static void Read(PcWindows w)
        {
            try
            {
                using (OfflineWindows ow = OfflineWindows.Open(w.Root, null))
                {
                    w.Product = ow.ProductName;
                    w.Version = ow.DisplayVersion;
                    w.Build = ow.Build;
                    w.Edition = ow.Edition;
                    HiveInfo sy = ow.Hive(HiveKind.System), sw = ow.Hive(HiveKind.Software);
                    RegVal name = ow.Get(sy, ow.Ccs + @"\Control\ComputerName\ComputerName", "ComputerName");
                    if (name != null) w.PcName = name.AsString();
                    RegVal arch = ow.Get(sy, ow.Ccs + @"\Control\Session Manager\Environment", "PROCESSOR_ARCHITECTURE");
                    if (arch != null) w.Arch = ArchName(arch.AsString());
                    RegVal state = ow.Get(sw, @"Microsoft\Windows\CurrentVersion\Setup\State", "ImageState");
                    // Same rule as OfflineLogin.ReadSysprep: only ImageState says "generalized" reliably.
                    w.Generalized = state != null && state.AsString().ToUpperInvariant().Contains("GENERALIZE");
                    w.ReadOk = true;
                }
            }
            catch (Exception) { }
        }

        public static string ArchName(string a)
        {
            switch ((a ?? "").Trim().ToUpperInvariant())
            {
                case "AMD64": return "64-bit";
                case "ARM64": return "ARM 64-bit";
                case "X86": return "32-bit";
                default: return a ?? "";
            }
        }

        // The image's name: what "Restore a backup" lists in its Edition box.
        public static string DefaultName(PcWindows w)
        {
            return w.Title + (w.PcName.Length > 0 ? " - " + w.PcName : "");
        }

        public static string DefaultDescription(PcWindows w)
        {
            return "Captured from " + (w.PcName.Length > 0 ? w.PcName : "drive " + w.Letter + ":") +
                   (w.Build.Length > 0 ? " (build " + w.Build + ")" : "") + " on " +
                   DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " by DriveCloner" +
                   (w.Generalized ? ", generalized" : "");
        }

        // File name without .wim: "RON-PC-Windows-11-Pro-2026-12-13"
        public static string DefaultFileName(PcWindows w)
        {
            string pc = w.PcName.Length > 0 ? w.PcName : "PC";
            string prod = Regex.Replace(w.Product.Replace("Windows", "Win"), "[^A-Za-z0-9]+", "-").Trim('-');
            return Safe(pc + "-" + prod + "-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        public static string Safe(string s)
        {
            StringBuilder b = new StringBuilder();
            foreach (char c in s ?? "") b.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == ' ' ? '-' : c);
            string r = Regex.Replace(b.ToString(), "-{2,}", "-").Trim('-', '.');
            return r.Length > 0 ? r : "capture";
        }

        // Why this file name cannot be used, or null if it can.
        public static string NameProblem(string name)
        {
            string n = (name ?? "").Trim();
            if (n.Length == 0) return "Type a name for the file.";
            if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "A file name cannot contain \\ / : * ? \" < > |";
            if (n.EndsWith(".")) return "A file name cannot end with a dot.";
            return null;
        }

        // "name.wim" (adds .wim unless the name already ends with it).
        public static string WithWim(string name)
        {
            string n = (name ?? "").Trim();
            return n.EndsWith(".wim", StringComparison.OrdinalIgnoreCase) ? n : n + ".wim";
        }

        // Folders not worth showing in the folder tree.
        public static bool Hidden(DirectoryInfo d)
        {
            if ((d.Attributes & FileAttributes.System) != 0 && (d.Attributes & FileAttributes.Hidden) != 0) return true;
            string n = d.Name;
            return n.StartsWith("$") || n == "System Volume Information" || n.Equals("ventoy", StringComparison.OrdinalIgnoreCase) ||
                   n.Equals("EFI", StringComparison.OrdinalIgnoreCase) && d.Parent != null && d.Parent.Parent == null;
        }
    }
}
