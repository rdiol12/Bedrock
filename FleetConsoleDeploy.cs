using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace Bedrock
{
    // The console side of non-disruptive deployment: the dialog that builds an "install software" job (what to run,
    // when it may start so a student is not interrupted, and how to handle a reboot), and the per-PC Jobs window that
    // shows pending / running / applied / failed jobs with their times. Both are plain, visible console UI.

    internal sealed class InstallSoftwareDialog : FleetDialog
    {
        private readonly TextBox txtTitle = new TextBox(), txtPath = new TextBox(), txtSilent = new TextBox();
        private readonly TextBox txtSuccess = new TextBox();
        private readonly FleetTimingPanel timing = new FleetTimingPanel();
        private readonly RadioButton rRebootNever = new FluentRadio(), rRebootIf = new FluentRadio(), rRebootAlways = new FluentRadio();
        private readonly Label hint = new Label();
        private bool silentTouched;

        public InstallSoftwareDialog(string pcName) : base(640)
        {
            Text = "Install software on " + pcName;
            HeadIcon = "download";
            Heading = "Install software on " + pcName;
            Subtext = "Runs the installer quietly in the background: no window and no change of focus for whoever is using " +
                      "the PC. The path must be one the PC itself can reach (a share or a local path).";
            BeginStack();

            // --- what to install ---
            FleetSection what = new FleetSection("What to install");
            int lx = Theme.S(16), fx = Theme.S(150), fw = ClientSize.Width - Pad * 2 - fx - Theme.S(16), y = what.Top0;
            Label l1 = new Label(); l1.Text = "Installer or script"; l1.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtPath.SetBounds(fx, y, fw, Theme.S(24)); txtPath.Text = "\\\\server\\software\\setup.msi";
            y += Theme.S(34);
            Label l2 = new Label(); l2.Text = "Silent switches"; l2.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtSilent.SetBounds(fx, y, fw, Theme.S(24));
            y += Theme.S(28);
            hint.ForeColor = Theme.Sub; hint.SetBounds(fx, y, fw, Theme.S(34));
            hint.Text = SilentSwitch.ExeHint();
            y += Theme.S(36);
            Label l0 = new Label(); l0.Text = "Name (optional)"; l0.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtTitle.SetBounds(fx, y, fw, Theme.S(24)); txtTitle.Text = "";
            y += Theme.S(34);
            Label l3 = new Label(); l3.Text = "OK exit codes"; l3.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            txtSuccess.SetBounds(fx, y, Theme.S(90), Theme.S(24)); txtSuccess.Text = "0";
            Label l3h = new Label(); l3h.Text = "Comma list. 0 is success; 3010 (reboot needed) is always accepted.";
            l3h.ForeColor = Theme.Sub; l3h.SetBounds(fx + Theme.S(100), y + Theme.S(3), fw - Theme.S(100), Theme.S(20));
            y += Theme.S(34);
            what.Controls.AddRange(new Control[] { l1, txtPath, l2, txtSilent, hint, l0, txtTitle, l3, txtSuccess, l3h });
            StackPx(what, y + Theme.S(6));

            // --- when may it start? (shared timing control) ---
            Stack(timing, FleetTimingPanel.DesignHeight);

            // --- reboot ---
            FleetSection reboot = new FleetSection("If a reboot is needed");
            reboot.Note = "never while the PC is in use";
            int ry = reboot.Top0, rw = ClientSize.Width - Pad * 2 - Theme.S(32);
            rRebootNever.Text = "Never reboot, just report that one is needed";
            rRebootNever.SetBounds(Theme.S(16), ry, rw, Theme.S(22)); rRebootNever.Checked = true;
            rRebootIf.Text = "Reboot only if the installer asks for it, at a quiet moment";
            rRebootIf.SetBounds(Theme.S(16), ry + Theme.S(28), rw, Theme.S(22));
            rRebootAlways.Text = "Always reboot after it, at a quiet moment";
            rRebootAlways.SetBounds(Theme.S(16), ry + Theme.S(56), rw, Theme.S(22));
            reboot.Controls.AddRange(new Control[] { rRebootNever, rRebootIf, rRebootAlways });
            Stack(reboot, 132);

            FooterButton("Push install", true, DialogResult.OK, 120);
            FooterButton("Cancel", false, DialogResult.Cancel, 90);

            txtSilent.TextChanged += delegate { silentTouched = true; };
            txtPath.TextChanged += delegate { OnPathChanged(); };
            OnPathChanged();
            EndStack();
        }

        // Fills in sensible silent switches and a type hint as the admin types the path (until they edit the box).
        private void OnPathChanged()
        {
            string path = txtPath.Text.Trim();
            string ext = "";
            try { ext = (System.IO.Path.GetExtension(path) ?? "").ToLowerInvariant(); } catch (Exception) { }
            if (!silentTouched)
            {
                string sug = SilentSwitch.Suggest(path);
                if (SilentSwitch.IsScript(path) || ext == ".cab") sug = "";   // scripts/cab need no user switch here
                txtSilent.Text = sug;
                silentTouched = false;
            }
            if (ext == ".msi" || ext == ".msp")
                hint.Text = "Windows Installer: run with msiexec " + (ext == ".msp" ? "/p" : "/i") + " and the switches above (silent by default).";
            else if (ext == ".msu") hint.Text = "Windows Update package: applied with wusa (quiet by default).";
            else if (ext == ".cab") hint.Text = "Update package: applied with DISM /add-package /quiet (no switch needed).";
            else if (ext == ".ps1") hint.Text = "PowerShell script: run hidden, non-interactive, ExecutionPolicy Bypass.";
            else if (ext == ".cmd" || ext == ".bat") hint.Text = "Batch script: run hidden with cmd /c.";
            else hint.Text = SilentSwitch.ExeHint();
        }

        public FleetJob BuildJob(out string error)
        {
            error = null;
            FleetJob j = new FleetJob();
            j.Kind = FleetJobKind.Install;
            j.Title = txtTitle.Text.Trim();
            j.Image = txtPath.Text.Trim();
            j.Silent = txtSilent.Text.Trim();
            j.SuccessCodes = txtSuccess.Text.Trim().Length > 0 ? txtSuccess.Text.Trim() : "0";
            if (j.Image.Length == 0) { error = "Enter the installer path."; return null; }

            if (!timing.Apply(j, out error)) return null;

            if (rRebootNever.Checked) j.Reboot = FleetReboot.Never;
            else if (rRebootIf.Checked) j.Reboot = FleetReboot.IfNeeded;
            else j.Reboot = FleetReboot.Always;
            return j;
        }
    }

    // Shows one PC's jobs: what is queued, what is running (and whether it is waiting for a quiet moment), and the
    // history of applied / failed jobs with their times. Refreshes itself while open.
    internal sealed class FleetJobsForm : FleetDialog
    {
        private readonly FleetServer server;
        private readonly string pcId;
        private readonly FleetJobList list = new FleetJobList();
        private readonly FleetCardHost card = new FleetCardHost();
        private readonly FluentButton btnCancel, btnClose;
        private readonly Timer refresh = new Timer();

        // Operators who may not deploy can look at the jobs but not cancel them.
        public bool ReadOnly;

        public FleetJobsForm(FleetServer server, string pcId, string pcName) : base(720)
        {
            this.server = server; this.pcId = pcId;
            Text = "Jobs on " + pcName;
            HeadIcon = "tasks";
            Heading = "Jobs on " + pcName;
            Subtext = "What is queued, what is running (and whether it is waiting for a quiet moment), and what was applied " +
                      "or failed. This list refreshes on its own.";
            BeginStack();
            list.Dock = DockStyle.Fill;
            card.Controls.Add(list);
            Stack(card, 330);

            btnCancel = FooterButton("Cancel queued job", false, DialogResult.None, 150);
            btnCancel.Icon = "delete";
            btnCancel.Click += delegate { CancelSelected(); };
            btnClose = FooterButton("Close", true, DialogResult.Cancel, 90);
            CancelButton = btnClose;
            list.SelectionChanged += delegate { UpdateButtons(); };
            EndStack();

            refresh.Interval = 1500;
            refresh.Tick += delegate { Fill(); };
            refresh.Start();
            FormClosing += delegate { refresh.Stop(); };
            Fill();
        }

        private void Fill()
        {
            list.SetJobs(server.JobsOf(pcId));
            UpdateButtons();
        }

        internal static string WhenText(FleetJob j)
        {
            if (j.Finished != null) return "Finished " + Local(j.Finished.Value);
            if (j.Started != null) return "Started " + Local(j.Started.Value);
            return "Queued " + Local(j.Created);
        }

        private static string Local(DateTime utc)
        {
            try { return utc.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture); }
            catch (Exception) { return utc.ToString("HH:mm"); }
        }

        private void UpdateButtons()
        {
            string id = list.SelectedId;
            bool canCancel = false;
            if (id != null)
                foreach (FleetJob j in server.JobsOf(pcId))
                    if (j.Id == id && j.State == FleetJobState.Queued) canCancel = true;
            btnCancel.Enabled = canCancel && !ReadOnly;
        }

        private void CancelSelected()
        {
            string id = list.SelectedId;
            if (id == null) return;
            server.CancelJob(pcId, id);
            Fill();
        }
    }

    // The shared "when may it start" control used by both the Install and Deploy dialogs. Four choices: run now
    // (realtime), at a date/time the admin picks, once the PC has been idle N minutes, or inside a maintenance window
    // (and only when the PC is not in use). It writes the choice onto a FleetJob and validates the fields.
    internal sealed class FleetTimingPanel : FleetSection
    {
        public const int DesignHeight = 172;   // unscaled card height the dialogs reserve for it
        private readonly RadioButton rNow = new FluentRadio(), rAt = new FluentRadio(), rIdle = new FluentRadio(), rWindow = new FluentRadio();
        private readonly DateTimePicker dtDate = new DateTimePicker(), dtTime = new DateTimePicker();
        private readonly TextBox txtIdle = new TextBox(), txtWinStart = new TextBox(), txtWinEnd = new TextBox();

        public FleetTimingPanel() : base("When to run it")
        {
            Note = "so a student is not interrupted";
            int x = Theme.S(16), y = Top0, row = Theme.S(30), h = Theme.S(22);
            rNow.Text = "Now, as soon as the PC checks in (installs are silent, so nobody is interrupted)";
            rNow.SetBounds(x, y, Theme.S(520), h); rNow.Checked = true;

            rAt.Text = "At a time I pick";
            rAt.SetBounds(x, y + row, Theme.S(170), h);
            dtDate.Format = DateTimePickerFormat.Short; dtDate.SetBounds(x + Theme.S(176), y + row - Theme.S(1), Theme.S(120), Theme.S(24));
            dtTime.Format = DateTimePickerFormat.Time; dtTime.ShowUpDown = true; dtTime.SetBounds(x + Theme.S(302), y + row - Theme.S(1), Theme.S(96), Theme.S(24));
            DateTime soon = DateTime.Now.AddHours(1);
            try { dtDate.Value = soon; dtTime.Value = soon; } catch (Exception) { }

            rIdle.Text = "When nobody has used it for";
            rIdle.SetBounds(x, y + row * 2, Theme.S(170), h);
            txtIdle.SetBounds(x + Theme.S(176), y + row * 2 - Theme.S(1), Theme.S(48), Theme.S(24)); txtIdle.Text = "10";
            Label lIdle = new Label(); lIdle.Text = "minutes (no keyboard or mouse)"; lIdle.ForeColor = Theme.Sub;
            lIdle.SetBounds(x + Theme.S(232), y + row * 2 + Theme.S(3), Theme.S(260), Theme.S(18));

            rWindow.Text = "In a maintenance window";
            rWindow.SetBounds(x, y + row * 3, Theme.S(170), h);
            txtWinStart.SetBounds(x + Theme.S(176), y + row * 3 - Theme.S(1), Theme.S(56), Theme.S(24)); txtWinStart.Text = "02:00";
            Label lTo = new Label(); lTo.Text = "to"; lTo.TextAlign = ContentAlignment.MiddleCenter;
            lTo.SetBounds(x + Theme.S(234), y + row * 3 + Theme.S(2), Theme.S(28), Theme.S(18));
            txtWinEnd.SetBounds(x + Theme.S(264), y + row * 3 - Theme.S(1), Theme.S(56), Theme.S(24)); txtWinEnd.Text = "05:00";
            Label lWin = new Label(); lWin.Text = "and only while the PC is not in use"; lWin.ForeColor = Theme.Sub;
            lWin.SetBounds(x + Theme.S(328), y + row * 3 + Theme.S(3), Theme.S(240), Theme.S(18));

            Controls.AddRange(new Control[] { rNow, rAt, dtDate, dtTime, rIdle, txtIdle, lIdle, rWindow, txtWinStart, lTo, txtWinEnd, lWin });
        }

        // Writes the chosen timing onto the job; returns false with a message if a field is wrong.
        public bool Apply(FleetJob j, out string error)
        {
            error = null;
            if (rNow.Checked) { j.Gate = FleetGate.Now; return true; }
            if (rAt.Checked)
            {
                j.Gate = FleetGate.At;
                DateTime picked;
                try { picked = dtDate.Value.Date + dtTime.Value.TimeOfDay; }
                catch (Exception) { error = "Pick a valid date and time."; return false; }
                j.WhenUtc = picked.ToUniversalTime();
                return true;
            }
            if (rIdle.Checked)
            {
                j.Gate = FleetGate.Idle;
                int m;
                if (!int.TryParse(txtIdle.Text.Trim(), out m) || m < 0) { error = "Enter the idle minutes as a whole number."; return false; }
                j.IdleMinutes = m;
                return true;
            }
            j.Gate = FleetGate.Window;
            int st, en;
            if (!ParseHhmm(txtWinStart.Text, out st) || !ParseHhmm(txtWinEnd.Text, out en))
            { error = "Enter the window times as HH:MM (e.g. 02:00)."; return false; }
            j.WindowStartMin = st; j.WindowEndMin = en;
            return true;
        }

        public static bool ParseHhmm(string s, out int minutes)
        {
            minutes = 0;
            s = (s ?? "").Trim();
            string[] parts = s.Split(':');
            int h, m;
            if (parts.Length != 2 || !int.TryParse(parts[0], out h) || !int.TryParse(parts[1], out m)) return false;
            if (h < 0 || h > 23 || m < 0 || m > 59) return false;
            minutes = h * 60 + m;
            return true;
        }
    }

    // A tiny dialog to set (or clear) the class/group label on the selected PC(s). Offers the classes already in use.
    internal sealed class ClassDialog : FleetDialog
    {
        // Shown in a box when the selected PCs differ, meaning "leave each PC's value as it is".
        public const string Keep = "(keep as is)";
        private readonly ComboBox combo = new FluentCombo(), site = new FluentCombo();
        public string ClassName { get { return combo.Text.Trim(); } }
        public string SiteName { get { return site.Text.Trim(); } }
        public bool KeepClass { get { return ClassName == Keep; } }
        public bool KeepSite { get { return SiteName == Keep; } }

        public ClassDialog(string target, string current, List<string> existing) : this(target, current, existing, "", new List<string>()) { }

        public ClassDialog(string target, string current, List<string> existing, string currentSite, List<string> sites) : base(540)
        {
            Text = "Set class and site for " + target;
            HeadIcon = "tag";
            Heading = "Set class and site for " + target;
            Subtext = "Group PCs by class or room (for example \"Lab 2\") and, if you have more than one building, by site " +
                      "(for example \"North campus\"). PCs show together under their site and class and can be targeted at once. " +
                      "Leave a box blank to clear it.";
            BeginStack();

            int lx = Theme.S(16), fx = Theme.S(90), fw = ClientSize.Width - Pad * 2 - fx - Theme.S(16);
            FleetSection sec = new FleetSection("Where it belongs");
            int y = sec.Top0;
            Label l1 = new Label(); l1.Text = "Class"; l1.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            combo.SetBounds(fx, y, fw, Theme.S(24));
            combo.DropDownStyle = ComboBoxStyle.DropDown;
            if (existing != null) foreach (string g in existing) combo.Items.Add(g);
            combo.Text = current ?? "";
            y += Theme.S(34);
            Label l2 = new Label(); l2.Text = "Site"; l2.SetBounds(lx, y + Theme.S(3), fx - lx, Theme.S(20));
            site.SetBounds(fx, y, fw, Theme.S(24));
            site.DropDownStyle = ComboBoxStyle.DropDown;
            if (sites != null) foreach (string g in sites) site.Items.Add(g);
            site.Text = currentSite ?? "";
            y += Theme.S(34);
            sec.Controls.AddRange(new Control[] { l1, combo, l2, site });
            StackPx(sec, y + Theme.S(4));

            FooterButton("Save", true, DialogResult.OK, 110);
            FooterButton("Cancel", false, DialogResult.Cancel, 90);
            EndStack();
        }
    }

    // Asks for the rescue-PE source and when to do it, then builds a "peboot" job. The agent on each target stages the
    // PE, pins the PC's identity so it re-registers to this console, and reboots into it - no one at the machine.
    internal sealed class PeBootDialog : FleetDialog
    {
        private readonly TextBox txtSource = new TextBox();
        private readonly FleetTimingPanel timing = new FleetTimingPanel();

        public PeBootDialog(string target) : base(640)
        {
            Text = "Boot " + target + " into the rescue PE";
            HeadIcon = "usb";
            Heading = "Boot " + target + " into the rescue PE";
            Subtext = "Reboots the PC into the Bedrock rescue PE over the network, with no one at the machine. In PE it " +
                      "re-registers here, so you keep viewing and deploying to it from this console.";
            BeginStack();

            FleetSection src = new FleetSection("Rescue PE source");
            int fw = ClientSize.Width - Pad * 2 - Theme.S(32);
            txtSource.SetBounds(Theme.S(16), src.Top0, fw, Theme.S(24)); txtSource.Text = "\\\\server\\bedrock\\pe";
            Label hint = new Label();
            hint.Text = "A folder or share the PC can reach with boot.wim and boot.sdi (an extracted Bedrock rescue ISO), or the " +
                        "BedrockPE.iso itself. Wake PCs that are off first; for a bare PC use Network boot (PXE).";
            hint.ForeColor = Theme.Sub; hint.SetBounds(Theme.S(16), src.Top0 + Theme.S(32), fw, Theme.S(36));
            src.Controls.AddRange(new Control[] { txtSource, hint });
            StackPx(src, src.Top0 + Theme.S(80));

            Stack(timing, FleetTimingPanel.DesignHeight);

            FooterButton("Boot to PE", true, DialogResult.OK, 120);
            FooterButton("Cancel", false, DialogResult.Cancel, 90);
            EndStack();
        }

        public FleetJob BuildJob(out string error)
        {
            error = null;
            string src = txtSource.Text.Trim();
            if (src.Length == 0) { error = "Enter the PE source (a folder/share with boot.wim, or the rescue ISO)."; return null; }
            FleetJob j = new FleetJob { Kind = FleetJobKind.PeBoot, Image = src, Title = "Boot to rescue PE" };
            if (!timing.Apply(j, out error)) return null;
            return j;
        }
    }
}
