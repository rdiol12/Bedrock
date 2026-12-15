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

    internal sealed class InstallSoftwareDialog : Form
    {
        private readonly TextBox txtTitle = new TextBox(), txtPath = new TextBox(), txtSilent = new TextBox();
        private readonly TextBox txtSuccess = new TextBox();
        private readonly FleetTimingPanel timing = new FleetTimingPanel();
        private readonly RadioButton rRebootNever = new RadioButton(), rRebootIf = new RadioButton(), rRebootAlways = new RadioButton();
        private readonly Label hint = new Label();
        private bool silentTouched;

        public InstallSoftwareDialog(string pcName)
        {
            Text = "Install software on " + pcName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(600, 512);

            Label sub = new Label();
            sub.Text = "Pushes an installer to this PC and runs it quietly in the background - no window and no focus change " +
                       "for whoever is using it. The path must be one the PC itself can reach (a share or a local path).";
            sub.ForeColor = Theme.Sub; sub.SetBounds(18, 12, 564, 40);

            Label l0 = new Label(); l0.Text = "Name (optional)"; l0.SetBounds(18, 60, 110, 20);
            txtTitle.SetBounds(134, 58, 448, 24); txtTitle.Text = "";

            Label l1 = new Label(); l1.Text = "Installer / script"; l1.SetBounds(18, 92, 110, 20);
            txtPath.SetBounds(134, 90, 448, 24);
            txtPath.Text = "\\\\server\\software\\setup.msi";

            Label l2 = new Label(); l2.Text = "Silent switches"; l2.SetBounds(18, 124, 110, 20);
            txtSilent.SetBounds(134, 122, 448, 24);

            hint.ForeColor = Theme.Sub; hint.SetBounds(134, 150, 448, 46);
            hint.Text = SilentSwitch.ExeHint();

            // --- when may it start? (shared timing control) ---
            timing.SetBounds(18, 204, 564, 150);

            // --- reboot ---
            GroupBox gReboot = new GroupBox();
            gReboot.Text = "If a reboot is needed (never while the PC is in use)";
            gReboot.SetBounds(18, 362, 564, 104);
            rRebootNever.Text = "Never reboot - just report that one is needed";
            rRebootNever.SetBounds(14, 22, 520, 22); rRebootNever.Checked = true;
            rRebootIf.Text = "Reboot only if the installer asks for it, at a quiet moment";
            rRebootIf.SetBounds(14, 48, 520, 22);
            rRebootAlways.Text = "Always reboot after it, at a quiet moment";
            rRebootAlways.SetBounds(14, 74, 520, 22);
            gReboot.Controls.AddRange(new Control[] { rRebootNever, rRebootIf, rRebootAlways });

            Label l3 = new Label(); l3.Text = "OK exit codes"; l3.SetBounds(18, 478, 110, 20);
            txtSuccess.SetBounds(134, 476, 90, 22); txtSuccess.Text = "0";
            Label l3h = new Label(); l3h.Text = "Comma list (0 is success; 3010 = reboot needed, always accepted).";
            l3h.ForeColor = Theme.Sub; l3h.SetBounds(232, 478, 350, 20);

            Button ok = new FluentButton(); ok.Text = "Push install"; ((FluentButton)ok).Primary = true;
            ok.SetBounds(392, 476, 110, 28); ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(508, 476, 74, 28);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] { sub, l0, txtTitle, l1, txtPath, l2, txtSilent, hint, timing, gReboot,
                                              l3, txtSuccess, l3h, ok, cancel });

            txtSilent.TextChanged += delegate { silentTouched = true; };
            txtPath.TextChanged += delegate { OnPathChanged(); };
            OnPathChanged();
            Theme.Apply(this);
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
    internal sealed class FleetJobsForm : Form
    {
        private readonly FleetServer server;
        private readonly string pcId;
        private readonly ListView list = new ListView();
        private readonly Button btnCancel = new FluentButton(), btnClose = new FluentButton();
        private readonly Timer refresh = new Timer();

        public FleetJobsForm(FleetServer server, string pcId, string pcName)
        {
            this.server = server; this.pcId = pcId;
            Text = "Jobs on " + pcName;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 420);
            MinimumSize = new Size(620, 320);

            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.SetBounds(16, 16, 728, 344);
            list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            list.Columns.Add("Job", 210);
            list.Columns.Add("State", 150);
            list.Columns.Add("When", 130);
            list.Columns.Add("Result", 230);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };

            btnCancel.Text = "Cancel queued job";
            btnCancel.Click += delegate { CancelSelected(); };
            btnClose.Text = "Close"; btnClose.DialogResult = DialogResult.Cancel;
            btnCancel.Anchor = btnClose.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            CancelButton = btnClose;

            Controls.AddRange(new Control[] { list, btnCancel, btnClose });
            Resize += delegate { Layout2(); };
            Layout2();

            refresh.Interval = 1500;
            refresh.Tick += delegate { Fill(); };
            refresh.Start();
            FormClosing += delegate { refresh.Stop(); };

            Theme.Apply(this);
            Fill();
        }

        private void Layout2()
        {
            int y = ClientSize.Height - 44;
            btnCancel.SetBounds(16, y, 150, 28);
            btnClose.SetBounds(174, y, 84, 28);
        }

        private void Fill()
        {
            List<FleetJob> jobs = server.JobsOf(pcId);
            string sel = list.SelectedItems.Count > 0 ? (string)list.SelectedItems[0].Tag : null;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (FleetJob j in jobs)
            {
                ListViewItem it = new ListViewItem(FleetServer.JobLabel(j));
                it.Tag = j.Id;
                string state = FleetServer.StateText(j.State);
                if (j.State == FleetJobState.Waiting && j.WaitReason.Length > 0) state = "waiting";
                else if (j.State == FleetJobState.Queued) state = j.TimingText();
                it.SubItems.Add(state);
                it.SubItems.Add(WhenText(j));
                string res = j.Result;
                if (j.State == FleetJobState.Waiting && j.WaitReason.Length > 0) res = j.WaitReason;
                it.SubItems.Add(res);
                if (j.State == FleetJobState.Failed) it.ForeColor = Color.FromArgb(164, 38, 44);
                else if (j.State == FleetJobState.Done) it.ForeColor = Theme.Sub;
                if (j.Id == sel) it.Selected = true;
                list.Items.Add(it);
            }
            list.EndUpdate();
            UpdateButtons();
        }

        private static string WhenText(FleetJob j)
        {
            if (j.Finished != null) return "done " + Local(j.Finished.Value);
            if (j.Started != null) return "started " + Local(j.Started.Value);
            return "queued " + Local(j.Created);
        }

        private static string Local(DateTime utc)
        {
            try { return utc.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture); }
            catch (Exception) { return utc.ToString("HH:mm"); }
        }

        private void UpdateButtons()
        {
            string id = list.SelectedItems.Count > 0 ? (string)list.SelectedItems[0].Tag : null;
            bool canCancel = false;
            if (id != null)
                foreach (FleetJob j in server.JobsOf(pcId))
                    if (j.Id == id && j.State == FleetJobState.Queued) canCancel = true;
            btnCancel.Enabled = canCancel;
        }

        private void CancelSelected()
        {
            if (list.SelectedItems.Count == 0) return;
            string id = (string)list.SelectedItems[0].Tag;
            server.CancelJob(pcId, id);
            Fill();
        }
    }

    // The shared "when may it start" control used by both the Install and Deploy dialogs. Four choices: run now
    // (realtime), at a date/time the admin picks, once the PC has been idle N minutes, or inside a maintenance window
    // (and only when the PC is not in use). It writes the choice onto a FleetJob and validates the fields.
    internal sealed class FleetTimingPanel : GroupBox
    {
        private readonly RadioButton rNow = new RadioButton(), rAt = new RadioButton(), rIdle = new RadioButton(), rWindow = new RadioButton();
        private readonly DateTimePicker dtDate = new DateTimePicker(), dtTime = new DateTimePicker();
        private readonly TextBox txtIdle = new TextBox(), txtWinStart = new TextBox(), txtWinEnd = new TextBox();

        public FleetTimingPanel()
        {
            Text = "When to run it (so a student is not interrupted)";
            rNow.Text = "Run now (push immediately; the install is silent, so it does not interrupt anyone)";
            rNow.SetBounds(14, 22, 520, 20); rNow.Checked = true;

            rAt.Text = "At a time I pick:";
            rAt.SetBounds(14, 46, 110, 20);
            dtDate.Format = DateTimePickerFormat.Short; dtDate.SetBounds(128, 45, 110, 22);
            dtTime.Format = DateTimePickerFormat.Time; dtTime.ShowUpDown = true; dtTime.SetBounds(244, 45, 80, 22);
            DateTime soon = DateTime.Now.AddHours(1);
            try { dtDate.Value = soon; dtTime.Value = soon; } catch (Exception) { }

            rIdle.Text = "Only once the PC has had no keyboard/mouse for";
            rIdle.SetBounds(14, 72, 310, 20);
            txtIdle.SetBounds(326, 71, 44, 22); txtIdle.Text = "10";
            Label lIdle = new Label(); lIdle.Text = "minutes"; lIdle.SetBounds(376, 74, 70, 18);

            rWindow.Text = "In a maintenance window (and only when the PC is not in use):";
            rWindow.SetBounds(14, 98, 400, 20);
            txtWinStart.SetBounds(326, 120, 54, 22); txtWinStart.Text = "02:00";
            Label lTo = new Label(); lTo.Text = "to"; lTo.SetBounds(386, 122, 20, 18);
            txtWinEnd.SetBounds(410, 120, 54, 22); txtWinEnd.Text = "05:00";

            Controls.AddRange(new Control[] { rNow, rAt, dtDate, dtTime, rIdle, txtIdle, lIdle, rWindow, txtWinStart, lTo, txtWinEnd });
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
    internal sealed class ClassDialog : Form
    {
        private readonly ComboBox combo = new ComboBox();
        public string ClassName { get { return combo.Text.Trim(); } }

        public ClassDialog(string target, string current, List<string> existing)
        {
            Text = "Set class for " + target;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 148);

            Label sub = new Label();
            sub.Text = "Group PCs by class or room (e.g. \"Lab 2\", \"Class 7A\"). PCs with the same class show together and can be " +
                       "deployed to at once. Leave it blank to clear the class.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(16, 12, 388, 48);

            Label l = new Label(); l.Text = "Class"; l.SetBounds(16, 70, 50, 20);
            combo.SetBounds(68, 68, 336, 24);
            combo.DropDownStyle = ComboBoxStyle.DropDown;
            if (existing != null) foreach (string g in existing) combo.Items.Add(g);
            combo.Text = current ?? "";

            Button ok = new FluentButton(); ok.Text = "Set class"; ((FluentButton)ok).Primary = true;
            ok.SetBounds(212, 108, 110, 28); ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(328, 108, 76, 28);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] { sub, l, combo, ok, cancel });
            Theme.Apply(this);
        }
    }

    // Asks for the rescue-PE source and when to do it, then builds a "peboot" job. The agent on each target stages the
    // PE, pins the PC's identity so it re-registers to this console, and reboots into it - no one at the machine.
    internal sealed class PeBootDialog : Form
    {
        private readonly TextBox txtSource = new TextBox();
        private readonly FleetTimingPanel timing = new FleetTimingPanel();

        public PeBootDialog(string target)
        {
            Text = "Boot " + target + " into the rescue PE";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(600, 360);

            Label sub = new Label();
            sub.Text = "Reboots the PC into the Bedrock rescue PE over the network, with no one at the machine. In PE it " +
                       "re-registers to this console, so you keep viewing and deploying to it from here.";
            sub.ForeColor = Theme.Sub; sub.SetBounds(18, 12, 564, 40);

            Label l1 = new Label(); l1.Text = "PE source"; l1.SetBounds(18, 60, 90, 20);
            txtSource.SetBounds(112, 58, 470, 24); txtSource.Text = "\\\\server\\bedrock\\pe";

            Label hint = new Label();
            hint.Text = "A folder or share the PC can reach that holds boot.wim and boot.sdi (an extracted Bedrock rescue ISO), " +
                        "or the BedrockPE.iso itself. For PCs that are powered OFF, wake them first (Wake), or for a bare " +
                        "PC use Network boot (PXE).";
            hint.ForeColor = Theme.Sub; hint.SetBounds(112, 86, 470, 56);

            timing.SetBounds(18, 150, 564, 150);

            Button ok = new FluentButton(); ok.Text = "Boot to PE"; ((FluentButton)ok).Primary = true;
            ok.SetBounds(392, 318, 110, 30); ok.DialogResult = DialogResult.OK;
            Button cancel = new FluentButton(); cancel.Text = "Cancel"; cancel.SetBounds(508, 318, 74, 30);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok; CancelButton = cancel;

            Controls.AddRange(new Control[] { sub, l1, txtSource, hint, timing, ok, cancel });
            Theme.Apply(this);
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
