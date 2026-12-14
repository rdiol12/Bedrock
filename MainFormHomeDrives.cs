using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace DriveCloner
{
    // Home > click a drive or a partition: the actions in its menu. Every change to a disk goes through the partition manager
    // (same dialogs, typed confirmations and protection of this Windows / the rescue USB); the rest opens the matching page.
    internal sealed partial class MainForm
    {
        private void OnHomeDriveAction(string action, DiskInfo d, PartInfo p)
        {
            switch (action)
            {
                case "browse": BrowseDriveFiles(d, p); return;
                case "open":
                    try { Process.Start("explorer.exe", "\"" + p.Letter + ":\\\""); }
                    catch (Exception ex) { Info("Could not open File Explorer: " + ex.Message); }
                    return;
                case "backup": GoToPage("Back up a drive", cbBkDrive, d); return;
                case "copy": GoToPage("Copy drive to drive", cbSrc, d); return;
                case "health": OpenDiskHealth(d.Number); return;
                case "manager": OpenPartitionManager(d.Number, p != null ? p.Offset : -1, ""); return;
                default: OpenPartitionManager(d.Number, p != null ? p.Offset : -1, action); return;   // format, delete, erase, ...
            }
        }

        private void GoToPage(string title, ComboBox drive, DiskInfo d)
        {
            foreach (TabPage page in tabs.TabPages) if (page.Text == title) { tabs.SelectedTab = page; break; }
            Reselect(drive, d.Identity);
        }

        // The in-app file browser (the rescue USB has no Explorer): tick files, copy them to another drive. Comes back after
        // each copy until the user closes it, like "Restore files" does for a backup.
        private void BrowseDriveFiles(DiskInfo d, PartInfo only)
        {
            if (job != null && !job.Finished) { Info("Wait for the running operation to finish first."); return; }
            List<KeyValuePair<string, string>> roots = new List<KeyValuePair<string, string>>();
            foreach (PartInfo p in d.Parts)
            {
                if (p.Letter == '\0' || (only != null && p.Number != only.Number)) continue;
                string root = p.Letter + ":\\", label = p.Label;
                try { if (label.Length == 0) label = new DriveInfo(root).VolumeLabel; } catch (Exception) { }
                roots.Add(new KeyValuePair<string, string>(root, p.Letter + ":  " + (label.Length > 0 ? label : "Partition " + p.Number) +
                                                                 (HasWindowsFolder(p.Letter) ? " (Windows)" : "")));
            }
            if (roots.Count == 0) { Info("Nothing on disk " + d.Number + " has a drive letter, so its files cannot be shown. Give a partition a letter first (click it > Change drive letter)."); return; }
            string title = only != null ? roots[0].Value.Replace("  ", " ") : "Disk " + d.Number + " " + d.Name;
            List<string> items; string dest; bool skip;
            using (FileRestoreForm f = new FileRestoreForm(title, roots, true))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                items = new List<string>(f.Picked); dest = f.Destination; skip = f.SkipExisting;
            }
            string from = only != null && only.Letter != '\0' ? only.Letter + ":" : "disk " + d.Number;
            AppendLog("Copying " + items.Count + " item(s) from " + from + " to " + dest + "...");
            StartOp(delegate(Job j) { FileRestore.CopyOut(j, items, dest, skip, from); }, delegate { BeginInvoke(new Action(delegate { BrowseDriveFiles(d, only); })); });
        }
    }
}
