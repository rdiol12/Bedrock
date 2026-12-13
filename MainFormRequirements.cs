using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace DriveCloner
{
    // Restore: "is this PC ready for what is in the backup?" (PcRequirements.cs). Read while the sysprep check runs,
    // shown before anything is written; a red item blocks the restore.
    internal sealed partial class MainForm
    {
        private ImageOs restoreOs;
        private PcFacts restorePc;
        private readonly Button btnRsPcCheck = new FluentButton();

        // A drive on USB / SD / a virtual disk file is going into another PC: this PC's firmware, TPM and CPU don't apply.
        private static bool GoesElsewhere(DiskInfo d)
        {
            if (d == null) return false;
            switch (d.Bus)
            {
                case "USB": case "SD card": case "MMC": case "Virtual disk file": case "iSCSI": return true;
                default: return false;
            }
        }

        // Starts reading what is inside the backup (job thread). The Windows details of a whole-drive image are filled in
        // later from its registry by ReadImageSysprep (it already copies the hives out).
        private static ImageOs ImageOsOf(string path, WimEdition edition)
        {
            if (IsWimFile(path))
                return PcCheck.FromWim(path, edition != null ? edition.Index : 1, edition != null ? edition.Size : 0);
            long length = 0;
            try { length = BackupDataLength(path); } catch (Exception) { }
            return PcCheck.FromDiskImage(path, length > 0 ? length : 0);
        }

        // Used by ReadImageSysprep wherever it has the image's hives: sysprep state, plus the Windows version/CPU type.
        private OfflineLogin.SysprepInfo ReadSysprepAndOs(Job job, string sw, string sy, bool tag)
        {
            ImageOs os = restoreOs;
            if (os != null && !os.IsWim)
            {
                try { PcCheck.FillFromHives(job, os, sw, sy); } catch (Exception) { }
            }
            return OfflineLogin.ReadSysprep(job, sw, sy, tag);
        }

        private List<ReqItem> RestoreChecklist(DiskInfo disk, bool legacy)
        {
            List<ReqItem> items = PcCheck.Evaluate(restoreOs, restorePc ?? new PcFacts(), disk, legacy && IsWimFile(RestorePath()), chkRsSwap.Checked,
                                                   restoreSysprep, GoesElsewhere(disk));
            if ((restoreSysprep == null || !restoreSysprep.Read) && restoreOs != null && restoreOs.IsWindows)
                items.Add(new ReqItem(ReqState.Info, "Ready for any PC", "could not tell",
                    "Could not read whether this Windows is generalized (sysprepped). If it came from a different PC, expect driver, " +
                    "activation and duplicate identity (SID) problems."));
            return items;
        }

        // The checklist before a restore. true = go on.
        private bool ConfirmRequirements(DiskInfo disk, bool legacy)
        {
            if (restorePc == null) restorePc = new PcFacts();
            List<ReqItem> items = RestoreChecklist(disk, legacy);
            AppendLog(PcCheck.Report(restoreOs, restorePc, items).TrimEnd());
            using (PcRequirementsForm f = new PcRequirementsForm(restoreOs, restorePc, items, "Restore"))
            {
                bool ok = f.ShowDialog(this) == DialogResult.OK && !PcCheck.Blocks(items);
                if (!ok) AppendLog(PcCheck.Blocks(items) ? "Restore stopped: this PC does not meet the backup's requirements." : "Restore cancelled.");
                return ok;
            }
        }

        // Restore page > "Check this PC": the same checklist, without restoring. With no backup chosen it checks this PC
        // for Windows 11 (also Tools > "Will Windows 11 run here?").
        private void StartPcCheck()
        {
            string path = RestorePath();
            bool haveFile = path.Length > 0 && File.Exists(path) && Restic.RepoFromPick(path) == null;
            DiskInfo disk = cbRsDrive.SelectedItem as DiskInfo;
            bool legacy = chkRsOption.Checked && haveFile && IsWimFile(path);
            WimEdition edition = null;
            if (haveFile && IsWimFile(path))
            {
                if (path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) haveFile = false;
                else { LoadEditions(path, false); edition = cbRsEdition.SelectedItem as WimEdition; }
            }
            restoreSysprep = null;
            restoreOs = null; restorePc = null;
            StartOp(
                delegate(Job j)
                {
                    j.Cancelable = false; j.ShowBytes = false;
                    j.Begin("Checking this PC", 0);
                    if (haveFile)
                    {
                        restoreOs = ImageOsOf(path, edition);
                        if (!restoreOs.IsWim) restoreSysprep = ReadImageSysprep(j, path);
                    }
                    else
                    {
                        // No backup: Windows 11 (x64, or ARM64 on an ARM PC), current release.
                        restoreOs = new ImageOs();
                        restoreOs.Kind = "Windows"; restoreOs.Name = "Windows 11"; restoreOs.Major = 10; restoreOs.Build = 26100;
                        restoreOs.Arch = PcCheck.NativeArch() == "ARM64" ? "ARM64" : "x64";
                        restoreOs.IsWim = true;
                    }
                    restorePc = PcCheck.ReadPc();
                },
                delegate
                {
                    List<ReqItem> items = PcCheck.Evaluate(restoreOs, restorePc, haveFile ? disk : null, legacy, chkRsSwap.Checked, restoreSysprep,
                                                           haveFile && GoesElsewhere(disk));
                    AppendLog(PcCheck.Report(restoreOs, restorePc, items).TrimEnd());
                    using (PcRequirementsForm f = new PcRequirementsForm(restoreOs, restorePc, items, null)) f.ShowDialog(this);
                });
        }
    }
}
