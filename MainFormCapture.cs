// "Capture this PC": the step-by-step page (TaskPages.cs style) that saves the Windows installed on the PC the rescue
// USB was started on into a .wim. Unlike "Back up a drive" (any drive or partition, any format), it finds the
// installed Windows by itself, names the image after it (edition, version, PC name: what Restore's Edition list shows),
// says whether it is generalized for other PCs, and saves where you pick: a folder on the boot USB or any drive, a new
// folder made right here, or a network share (sign-in, PC names: NetworkShareForm in Network.cs).
// What it finds and reads: CaptureThisPc.cs. The capture itself: Wim.CaptureNamed (Imaging.cs).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // A place to save to, in the drive list of step 3.
    internal sealed class SaveDrive
    {
        public string Root = "", Label = "", Format = "";
        public long Free, Total;
        public bool BootUsb, Usb, Network;

        public override string ToString()
        {
            StringBuilder s = new StringBuilder(Root.TrimEnd('\\'));
            if (Label.Length > 0) s.Append("  ").Append(Label);
            if (Total > 0) s.Append("   -   ").Append(Util.Size(Free)).Append(" free of ").Append(Util.Size(Total));
            if (BootUsb) s.Append("   -   your boot USB");
            else if (Network) s.Append("   -   network share");
            else if (Usb) s.Append("   -   USB drive");
            return s.ToString();
        }
    }

    internal sealed partial class MainForm
    {
        public const string CaptureTitle = "Capture this PC";

        private TaskPage capPage;
        private StepCard capWinCard, capNameCard, capSaveCard, capOptCard;
        private readonly List<ChoiceRadio> capTiles = new List<ChoiceRadio>();
        private readonly Label capWinNote = new Label(), capNameLbl = new Label(), capDescLbl = new Label(), capFileLbl = new Label(),
                               capExt = new Label(), capWhere = new Label();
        private readonly TextBox capName = new TextBox(), capDesc = new TextBox(), capFile = new TextBox();
        private readonly ComboBox capDrive = new FluentCombo();
        private readonly TreeView capTree = new TreeView();
        private readonly Button capNewFolder = new FluentButton(), capNet = new FluentButton(), capRefreshFolders = new FluentButton(),
                               capGo = new FluentButton(), capGeneralize = new FluentButton(), capRescan = new FluentButton();
        private readonly RadioButton capFast = new ChoiceRadio(), capSmall = new ChoiceRadio();
        private readonly CheckBox capVerify = new FluentCheck();
        private List<PcWindows> capFound = new List<PcWindows>();
        private bool capScanning, capScanAgain;
        private string capAutoName, capAutoDesc, capAutoFile;   // what was filled in for the user (replaced on a new pick)
        private bool capWhereWarns;
        private char capWant;   // pick this Windows once it is found (the "capture the generalized Windows?" offer)

        private PcWindows CapSelected
        {
            get
            {
                for (int i = 0; i < capTiles.Count && i < capFound.Count; i++) if (capTiles[i].Checked) return capFound[i];
                return null;
            }
        }

        private string CapFolder { get { return capTree.SelectedNode == null ? null : capTree.SelectedNode.Tag as string; } }

        private TabPage BuildCaptureTab()
        {
            TabPage page = TaskTab(CaptureTitle, out capPage);

            // 1. Which Windows
            capWinNote.ForeColor = Theme.Sub;
            capWinCard = new StepCard(1, "Choose the Windows to capture", "Found on this PC's drives. A Windows that is running cannot be captured.");
            capWinCard.Controls.Add(capWinNote);
            capWinCard.Arranger = delegate (StepCard c, int w, int y)
            {
                int x = c.ContentLeft, avail = w - x - S(16);
                foreach (ChoiceRadio t in capTiles)
                {
                    int th = t.Measure(avail);
                    t.SetBounds(x, y, avail, th);
                    y += th + S(8);
                }
                if (capTiles.Count > 0) y += S(2);
                return Wrap(c, capWinNote, y, w) + S(16);
            };

            // 2. Name and description
            capNameLbl.Text = "Name:";
            capDescLbl.Text = "Description:";
            capName.TextChanged += delegate { UpdateCaptureMarks(); };
            capNameCard = new StepCard(2, "Name the image", "The name is what \"Restore a backup\" shows in its Edition list.");
            capNameCard.Controls.AddRange(new Control[] { capNameLbl, capName, capDescLbl, capDesc });
            capNameCard.Arranger = delegate (StepCard c, int w, int y)
            {
                y = LabeledRow(c, capNameLbl, capName, y, w) + S(8);
                return LabeledRow(c, capDescLbl, capDesc, y, w) + S(18);
            };

            // 3. Where: a drive (or network share), a folder on it (make a new one here), a file name
            capDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            capDrive.SelectedIndexChanged += delegate { FillCaptureTree(null); };
            capTree.HideSelection = false;
            capTree.LabelEdit = true;
            capTree.ShowLines = false;
            capTree.ShowRootLines = true;
            capTree.FullRowSelect = true;
            capTree.ItemHeight = Math.Max(capTree.ItemHeight, S(24));
            capTree.DrawMode = TreeViewDrawMode.OwnerDrawText;   // the picked folder in the accent colour, in both themes and in WinPE
            capTree.DrawNode += delegate(object s, DrawTreeNodeEventArgs e) { DrawFolderNode(e); };
            capTree.ImageList = FolderImages();
            capTree.ImageKey = "folder"; capTree.SelectedImageKey = "folder";
            capTree.AfterExpand += delegate(object s, TreeViewEventArgs e) { if (e.Node.Parent != null) e.Node.ImageKey = e.Node.SelectedImageKey = "folderopen"; };
            capTree.AfterCollapse += delegate(object s, TreeViewEventArgs e) { if (e.Node.Parent != null) e.Node.ImageKey = e.Node.SelectedImageKey = "folder"; };
            capTree.BeforeExpand += delegate(object s, TreeViewCancelEventArgs e) { LoadFolders(e.Node); };
            capTree.AfterSelect += delegate { UpdateCaptureMarks(); };
            capTree.BeforeLabelEdit += delegate(object s, NodeLabelEditEventArgs e) { if (e.Node.Parent == null) e.CancelEdit = true; };
            capTree.AfterLabelEdit += delegate(object s, NodeLabelEditEventArgs e) { RenameFolder(e); };
            capNewFolder.Text = "New folder";
            capNewFolder.Click += delegate { NewCaptureFolder(); };
            capNet.Text = "Network (SMB)...";
            capNet.Click += delegate { CaptureToNetwork(); };
            capRefreshFolders.Text = "Refresh";
            capRefreshFolders.Click += delegate { FillCaptureDrives(CapFolder); };
            capFileLbl.Text = "File name:";
            capExt.Text = ".wim";
            capExt.ForeColor = Theme.Sub;
            capFile.TextChanged += delegate { UpdateCaptureMarks(); };
            capWhere.ForeColor = Theme.Sub;

            capSaveCard = new StepCard(3, "Choose where to save it", "Your boot USB, another drive, or a network share. Pick a folder or make a new one.");
            capSaveCard.Controls.AddRange(new Control[] { capDrive, capNet, capTree, capNewFolder, capRefreshFolders, capFileLbl, capFile, capExt, capWhere });
            capSaveCard.Arranger = delegate (StepCard c, int w, int y)
            {
                int x = c.ContentLeft, right = w - S(16), bw = S(140), gap = S(8), h = S(30);
                // drive list + Network button
                capNet.SetBounds(right - bw, y, bw, h);
                capDrive.SetBounds(x, y + (h - capDrive.Height) / 2, right - bw - gap - x, capDrive.Height);
                y += h + S(10);
                // folder tree with its buttons beside it
                int th = S(176);
                capTree.SetBounds(x, y, right - bw - gap - x, th);
                capNewFolder.SetBounds(right - bw, y, bw, h);
                capRefreshFolders.SetBounds(right - bw, y + h + gap, bw, h);
                y += th + S(10);
                // file name + ".wim"
                int lw = S(84), ew = TextRenderer.MeasureText(capExt.Text, capExt.Font).Width + S(6);
                capFileLbl.SetBounds(x, y + (h - capFileLbl.Font.Height) / 2, lw, capFileLbl.Font.Height + S(2));
                capFile.SetBounds(x + lw, y + (h - capFile.Height) / 2, right - bw - gap - x - lw - ew, capFile.Height);
                capExt.SetBounds(capFile.Right + S(2), y + (h - capExt.Font.Height) / 2, ew, capExt.Font.Height + S(2));
                y += h + S(8);
                return Wrap(c, capWhere, y, w) + S(16);
            };

            // 4. Options
            ChoiceRadio fast = (ChoiceRadio)capFast, small = (ChoiceRadio)capSmall;
            fast.Text = "Faster"; fast.Icon = "gauge"; fast.Description = "Quick to save, a little bigger.";
            fast.Checked = true;
            small.Text = "Smaller"; small.Icon = "archive"; small.Description = "Best compression, takes longer.";
            capVerify.Text = "Save a checksum next to it, so Restore can check the file in a second (recommended)";
            capVerify.Checked = true;
            capOptCard = new StepCard(4, "Options", null);
            capOptCard.Controls.AddRange(new Control[] { fast, small, capVerify });
            capOptCard.Arranger = delegate (StepCard c, int w, int y)
            {
                int x = c.ContentLeft, gap = S(10), avail = w - x - S(16), tw = (avail - gap) / 2;
                int th = Math.Max(fast.Measure(tw), small.Measure(tw));
                fast.SetBounds(x, y, tw, th);
                small.SetBounds(x + tw + gap, y, avail - tw - gap, th);
                y += th + S(10);
                return Row(c, capVerify, y, w, S(26)) + S(14);
            };

            capPage.Add(capWinCard); capPage.Add(capNameCard); capPage.Add(capSaveCard); capPage.Add(capOptCard);

            ((FluentButton)capGo).Primary = true;
            capGo.Text = "Capture";
            capGo.Click += delegate { StartCapturePc(); };
            capPage.Bar.AddRight(capGo, 150);
            capRescan.Text = "Look again";
            capRescan.Click += delegate { RefreshCapture(); };
            capPage.Bar.AddLeft(capRescan, 130);
            capGeneralize.Text = "Generalize first...";
            capGeneralize.Click += delegate { CaptureGeneralize(); };
            capPage.Bar.AddLeft(capGeneralize, 170);

            ShowCaptureWindows();
            return page;
        }

        private static int LabeledRow(StepCard card, Label l, Control field, int y, int width)
        {
            int x = card.ContentLeft, lw = S(96), h = S(30);
            l.SetBounds(x, y + (h - l.Font.Height) / 2, lw, l.Font.Height + S(2));
            field.SetBounds(x + lw, y + (h - field.Height) / 2, width - x - lw - S(16), field.Height);
            return y + h;
        }

        // ------------------------------------------------------------------------------- 1. the Windows on this PC

        // Looks for installed Windows on the drives (reads their registry: a second or two), off the UI thread.
        private void RefreshCapture()
        {
            if (capPage == null) return;
            if (capScanning) { capScanAgain = true; return; }
            capScanning = true;
            List<DiskInfo> disks = allDisks;
            if (capFound.Count == 0) { capWinNote.Text = "Looking for Windows on this PC's drives..."; capWinNote.ForeColor = Theme.Sub; capPage.Relayout(); }
            Thread th = new Thread(delegate()
            {
                List<PcWindows> found;
                try { found = PcCapture.Find(disks); } catch (Exception) { found = new List<PcWindows>(); }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        capScanning = false;
                        capFound = found;
                        ShowCaptureWindows();
                        FillCaptureDrives(CapFolder);
                        if (capScanAgain) { capScanAgain = false; RefreshCapture(); }
                    });
                }
                catch (Exception) { capScanning = false; }
            });
            th.IsBackground = true;
            th.Start();
        }

        private void ShowCaptureWindows()
        {
            char keep = CapSelected != null ? CapSelected.Letter : '\0';
            foreach (ChoiceRadio t in capTiles) { capWinCard.Controls.Remove(t); t.Dispose(); }
            capTiles.Clear();
            int pick = 0;
            for (int i = 0; i < capFound.Count; i++)
            {
                PcWindows w = capFound[i];
                ChoiceRadio t = new ChoiceRadio();
                t.Font = Font;
                t.Icon = "window";
                t.Text = w.Title + "  on  " + w.Letter + ":";
                t.Description = w.Details;
                t.CheckedChanged += delegate(object s, EventArgs e) { if (((RadioButton)s).Checked) CaptureWindowsPicked(); };
                capTiles.Add(t);
                capWinCard.Controls.Add(t);
                if (w.Letter == keep && capWant == '\0') pick = i;
                if (w.Letter == capWant) { pick = i; capWant = '\0'; }
            }
            if (capTiles.Count > 0) capTiles[pick].Checked = true;   // runs CaptureWindowsPicked
            else CaptureWindowsPicked();
        }

        // A Windows was picked: fill in the name, description and file name (unless the user already typed their own).
        private void CaptureWindowsPicked()
        {
            PcWindows w = CapSelected;
            if (w == null)
            {
                capWinNote.ForeColor = capScanning ? Theme.Sub : Theme.Warn;
                capWinNote.Text = capScanning ? "Looking for Windows on this PC's drives..."
                    : WinPeBuilder.IsWinPe()
                        ? "No installed Windows found. If its drive is locked by BitLocker, unlock it first (All tools > Unlock a BitLocker drive), then press Look again."
                        : "No other Windows found. To capture the Windows this PC runs, start the PC from the DriveCloner boot USB and open \"" + CaptureTitle + "\" there.";
            }
            else
            {
                capWinNote.ForeColor = w.Generalized ? Theme.Ok : Theme.Sub;
                capWinNote.Text = !w.ReadOk
                    ? "Its registry could not be read, so it is not known whether it is generalized. It captures fine either way."
                    : w.Generalized
                        ? "Generalized (sysprepped): it sets itself up for whatever PC it is restored to."
                        : "Not generalized: it restores best to this PC or the same model. For different PCs, Restore can add their drivers (driver swap), or press Generalize first.";
                if (capName.Text.Trim().Length == 0 || capName.Text == capAutoName) capName.Text = capAutoName = PcCapture.DefaultName(w);
                if (capDesc.Text.Trim().Length == 0 || capDesc.Text == capAutoDesc) capDesc.Text = capAutoDesc = PcCapture.DefaultDescription(w);
                if (capFile.Text.Trim().Length == 0 || capFile.Text == capAutoFile) capFile.Text = capAutoFile = PcCapture.DefaultFileName(w);
            }
            capGeneralize.Enabled = w != null && w.ReadOk && !w.Generalized;
            if (capDrive.Items.Count > 0) FillCaptureDrives(CapFolder);   // the picked Windows' own partition leaves the list
            UpdateCaptureMarks();
            capPage.Relayout();
        }

        private void CaptureGeneralize()
        {
            PcWindows w = CapSelected;
            if (w != null) StartNewSid(true, w.Root);
        }

        // ------------------------------------------------------------------------------- 3. where to save it

        private void FillCaptureDrives(string keepFolder)
        {
            if (capPage == null) return;
            SaveDrive was = capDrive.SelectedItem as SaveDrive;
            string keepRoot = keepFolder != null && keepFolder.Length >= 3 && keepFolder[1] == ':' ? keepFolder.Substring(0, 3) : (was != null ? was.Root : null);
            PcWindows w = CapSelected;
            char running = RunningWindowsLetter();
            bool pe = WinPeBuilder.IsWinPe();
            string images = ImagesRoot();
            List<SaveDrive> list = new List<SaveDrive>();
            foreach (SaveDrive d in CaptureDriveSource())
            {
                char l = char.ToUpperInvariant(d.Root[0]);
                if (w != null && l == w.Letter) continue;      // not onto the Windows being captured
                if (pe && l == running && !d.Network) continue;   // the rescue's RAM drive X: is gone at the next restart
                if (images != null && string.Equals(d.Root, images, StringComparison.OrdinalIgnoreCase)) d.BootUsb = true;
                list.Add(d);
            }
            // Boot USB first, then other USB drives, network shares, the PC's own drives.
            list.Sort(delegate(SaveDrive a, SaveDrive b)
            {
                int ra = a.BootUsb ? 0 : a.Usb ? 1 : a.Network ? 2 : 3, rb = b.BootUsb ? 0 : b.Usb ? 1 : b.Network ? 2 : 3;
                return ra != rb ? ra.CompareTo(rb) : string.Compare(a.Root, b.Root, StringComparison.OrdinalIgnoreCase);
            });
            capDrive.BeginUpdate();
            capDrive.Items.Clear();
            int at = -1;
            foreach (SaveDrive d in list)
            {
                int i = capDrive.Items.Add(d);
                if (keepRoot != null && string.Equals(d.Root, keepRoot, StringComparison.OrdinalIgnoreCase)) at = i;
            }
            capDrive.EndUpdate();
            if (capDrive.Items.Count == 0) { capTree.Nodes.Clear(); UpdateCaptureMarks(); return; }
            bool same = at >= 0 && capDrive.SelectedIndex == at;
            capDrive.SelectedIndex = at >= 0 ? at : 0;
            if (same || at >= 0) FillCaptureTree(keepFolder);
        }

        // The harness replaces this (no real drives there).
        internal static Func<List<SaveDrive>> CaptureDrives;

        private List<SaveDrive> CaptureDriveSource()
        {
            if (CaptureDrives != null) return CaptureDrives();
            List<SaveDrive> l = new List<SaveDrive>();
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed && di.DriveType != DriveType.Removable && di.DriveType != DriveType.Network) continue;
                    if (!di.IsReady) continue;
                    SaveDrive d = new SaveDrive();
                    d.Root = di.Name;
                    d.Label = di.VolumeLabel ?? "";
                    d.Format = di.DriveFormat ?? "";
                    d.Free = di.AvailableFreeSpace;
                    d.Total = di.TotalSize;
                    d.Network = di.DriveType == DriveType.Network;
                    char letter = char.ToUpperInvariant(di.Name[0]);
                    d.Usb = di.DriveType == DriveType.Removable;
                    if (allDisks != null)
                        foreach (DiskInfo k in allDisks)
                            if (HasLetter(k, letter) && string.Equals(k.Bus, "USB", StringComparison.OrdinalIgnoreCase)) d.Usb = true;
                    l.Add(d);
                }
                catch (Exception) { }
            }
            return l;
        }

        private void FillCaptureTree(string select)
        {
            SaveDrive d = capDrive.SelectedItem as SaveDrive;
            capTree.BeginUpdate();
            capTree.Nodes.Clear();
            if (d != null)
            {
                TreeNode root = new TreeNode(d.Root.TrimEnd('\\') + (d.Label.Length > 0 ? "  " + d.Label : ""));
                root.Tag = d.Root;
                root.ImageKey = root.SelectedImageKey = "disk";
                capTree.Nodes.Add(root);
                LoadFolders(root);
                root.Expand();
                TreeNode pick = root;
                if (select != null && select.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase))
                {
                    // walk down to the folder that was selected before (it may have just been created)
                    string[] parts = select.Substring(d.Root.Length).Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string p in parts)
                    {
                        TreeNode next = null;
                        foreach (TreeNode n in pick.Nodes) if (string.Equals(n.Text, p, StringComparison.OrdinalIgnoreCase)) { next = n; break; }
                        if (next == null) break;
                        LoadFolders(next);
                        pick.Expand();
                        pick = next;
                    }
                }
                capTree.SelectedNode = pick;
            }
            capTree.EndUpdate();
            UpdateCaptureMarks();
        }

        // Internal for the harness.
        internal static Func<string, List<string>> CaptureSubfolders;

        private static List<string> Subfolders(string path)
        {
            if (CaptureSubfolders != null) return CaptureSubfolders(path);
            List<string> l = new List<string>();
            try
            {
                foreach (DirectoryInfo di in new DirectoryInfo(path).GetDirectories())
                {
                    try { if (!PcCapture.Hidden(di)) l.Add(di.FullName); } catch (Exception) { }
                }
            }
            catch (Exception) { }
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        // Fills a folder's children (once); each child gets a placeholder so it shows an expand arrow.
        private void LoadFolders(TreeNode node)
        {
            if (node.Nodes.Count == 1 && node.Nodes[0].Tag == null) node.Nodes.Clear();
            else if (node.Nodes.Count > 0) return;
            foreach (string f in Subfolders((string)node.Tag))
            {
                string t = f.TrimEnd('\\', '/');
                TreeNode n = new TreeNode(t.Substring(t.LastIndexOfAny(new char[] { '\\', '/' }) + 1));
                n.Tag = f;
                n.Nodes.Add(new TreeNode("..."));   // placeholder: Tag null
                node.Nodes.Add(n);
            }
        }

        // Folder pictures for the tree: drawn once in a grey that reads on both themes.
        private ImageList FolderImages()
        {
            int px = S(16);
            ImageList il = new ImageList();
            il.ColorDepth = ColorDepth.Depth32Bit;
            il.ImageSize = new Size(px, px);
            Color grey = Color.FromArgb(138, 138, 138);
            foreach (string n in new string[] { "disk", "folder", "folderopen" })
            {
                Bitmap bm = new Bitmap(px, px);
                using (Graphics g = Graphics.FromImage(bm))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    Icons.Draw(g, n, new RectangleF(0, 0, px, px), grey, grey);
                }
                il.Images.Add(n, bm);
            }
            return il;
        }

        // The label of a folder: the picked one gets an accent tint instead of the system's blue/grey bar.
        private void DrawFolderNode(DrawTreeNodeEventArgs e)
        {
            Rectangle r = e.Bounds;
            if (r.Width <= 0 || r.Height <= 0) return;
            Palette t = Theme.Cur;
            bool sel = (e.State & TreeNodeStates.Selected) != 0;
            using (SolidBrush b = new SolidBrush(sel ? Blend(capTree.BackColor, t.Accent, Theme.IsDark ? 0.35f : 0.18f) : capTree.BackColor))
                e.Graphics.FillRectangle(b, Rectangle.Inflate(r, 2, 1));
            TextRenderer.DrawText(e.Graphics, e.Node.Text, capTree.Font, r, t.Text,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        private static Color Blend(Color under, Color over, float a)
        {
            return Color.FromArgb((int)(under.R + (over.R - under.R) * a), (int)(under.G + (over.G - under.G) * a), (int)(under.B + (over.B - under.B) * a));
        }

        private void NewCaptureFolder()
        {
            string parent = CapFolder;
            if (parent == null) { Info("Pick a drive first."); return; }
            string path = null;
            try
            {
                for (int i = 1; i < 100; i++)
                {
                    string p = Path.Combine(parent, i == 1 ? "New folder" : "New folder (" + i.ToString(CultureInfo.InvariantCulture) + ")");
                    if (!Directory.Exists(p) && !File.Exists(p)) { path = p; break; }
                }
                if (path == null) return;
                Directory.CreateDirectory(path);
            }
            catch (Exception ex) { Info("Could not make a folder in " + parent + ": " + ex.Message); return; }
            TreeNode node = capTree.SelectedNode;
            LoadFolders(node);
            TreeNode n = new TreeNode(Path.GetFileName(path));
            n.Tag = path;
            node.Nodes.Add(n);
            node.Expand();
            capTree.SelectedNode = n;
            n.BeginEdit();   // type its name right away, like in Explorer
        }

        private void RenameFolder(NodeLabelEditEventArgs e)
        {
            if (e.Label == null) return;   // edit cancelled
            string name = e.Label.Trim();
            string old = e.Node.Tag as string;
            if (old == null || name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                e.CancelEdit = true;
                if (name.Length > 0) Info("A folder name cannot contain \\ / : * ? \" < > |");
                return;
            }
            string now = Path.Combine(Path.GetDirectoryName(old.TrimEnd('\\')), name);
            if (string.Equals(now, old, StringComparison.Ordinal)) return;
            try
            {
                if (string.Equals(now, old, StringComparison.OrdinalIgnoreCase))
                {
                    string tmp = old + ".rename";
                    Directory.Move(old, tmp);
                    Directory.Move(tmp, now);
                }
                else Directory.Move(old, now);
                e.Node.Tag = now;
                foreach (TreeNode c in e.Node.Nodes) if (c.Tag != null) c.Tag = Path.Combine(now, c.Text);
            }
            catch (Exception ex)
            {
                e.CancelEdit = true;
                Info("Could not rename the folder: " + ex.Message);
            }
            BeginInvoke((MethodInvoker)UpdateCaptureMarks);
        }

        // Sign in to a share (\\PC-name or \\server\share, user and password), then pick or make a folder on it.
        private void CaptureToNetwork()
        {
            using (NetworkShareForm f = new NetworkShareForm(null, false))
            {
                if (f.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(f.MappedRoot)) return;
                FillCaptureDrives(f.MappedRoot);
                lblStatus.Text = "Network share connected as " + f.MappedRoot.TrimEnd('\\') + ". Pick a folder on it, or make a new one.";
            }
        }

        // Full path of the .wim as chosen now, or null.
        private string CapturePath()
        {
            string folder = CapFolder;
            if (folder == null || PcCapture.NameProblem(capFile.Text) != null) return null;
            return Path.Combine(folder, PcCapture.WithWim(capFile.Text));
        }

        // Ticks the steps that are answered, and says under step 3 what is wrong with the place (or where it goes).
        private void UpdateCaptureMarks()
        {
            if (capWinCard == null) return;
            PcWindows w = CapSelected;
            capWinCard.Done = w != null;
            capNameCard.Done = capName.Text.Trim().Length > 0;
            capOptCard.Done = true;
            string where, problem = null;
            SaveDrive d = capDrive.SelectedItem as SaveDrive;
            string path = CapturePath();
            if (d == null) problem = "No drive to save to. Plug in a USB drive (it shows up here), or use Network (SMB)... to save on another PC.";
            else if (CapFolder == null) problem = "Pick a folder.";
            else if (PcCapture.NameProblem(capFile.Text) != null) problem = PcCapture.NameProblem(capFile.Text);
            else if (w != null && w.Used > 4294967296L && string.Equals(d.Format, "FAT32", StringComparison.OrdinalIgnoreCase))
                problem = d.Root.TrimEnd('\\') + " is FAT32, which cannot hold a file over 4 GB. Pick an NTFS or exFAT drive, or a network share.";
            if (problem != null) where = problem;
            else
            {
                where = "Saves to " + path;
                bool exists = false;
                try { exists = File.Exists(path); } catch (Exception) { }
                if (exists) where += ". That file is already there: Capture asks whether to add this as a new image in it, or replace it.";
                else if (w != null && w.Used > 0 && d.Free > 0 && d.Free < w.Used / 3)
                {
                    where += ". Only " + Util.Size(d.Free) + " free there for " + Util.Size(w.Used) + " of Windows: probably not enough room.";
                    problem = "";
                }
            }
            capSaveCard.Done = problem == null;
            bool warns = problem != null;
            if (capWhere.Text != where || capWhereWarns != warns)
            {
                capWhere.Text = where;
                capWhere.ForeColor = warns ? Theme.Warn : Theme.Sub;
                capWhereWarns = warns;
                capPage.Relayout();
            }
            capGo.Enabled = w != null && path != null && d != null;
        }

        // ------------------------------------------------------------------------------- Capture

        private void StartCapturePc()
        {
            if (job != null && !job.Finished) { Info("Another operation is still running."); return; }
            PcWindows w = CapSelected;
            if (w == null) { Info("Pick the Windows to capture first (step 1)."); return; }
            string name = capName.Text.Trim();
            if (name.Length == 0) { Info("Give the image a name first (step 2)."); return; }
            string problem = PcCapture.NameProblem(capFile.Text);
            if (problem != null) { Info(problem); return; }
            string folder = CapFolder;
            if (folder == null) { Info("Pick a folder to save it in (step 3)."); return; }
            string path;
            try { path = Path.GetFullPath(Path.Combine(folder, PcCapture.WithWim(capFile.Text))); }
            catch (Exception) { Info("That file name is not valid."); return; }
            if (RootLetter(path) == w.Letter) { Info("The image cannot be saved onto the Windows being captured. Pick another drive."); return; }
            if (!Directory.Exists(folder)) { Info("The folder " + folder + " is not there any more. Pick another one."); FillCaptureDrives(null); return; }
            SaveDrive d = capDrive.SelectedItem as SaveDrive;
            if (d != null && w.Used > 4294967296L && string.Equals(d.Format, "FAT32", StringComparison.OrdinalIgnoreCase))
            {
                Info(d.Root.TrimEnd('\\') + " is formatted FAT32, which cannot hold a file bigger than 4 GB. Save to an NTFS or exFAT drive, or a network share.");
                return;
            }
            if (d != null && w.Used > 0 && d.Free > 0 && d.Free < w.Used / 3 &&
                MessageBox.Show(this, "This Windows holds " + Util.Size(w.Used) + " but there is only " + Util.Size(d.Free) + " free there. " +
                    "The .wim is compressed, but that is probably not enough room. Try anyway?", "DriveCloner",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            DiskInfo disk = null;
            if (allDisks != null) foreach (DiskInfo k in allDisks) if (k.Number == w.DiskNumber && HasLetter(k, w.Letter)) disk = k;
            if (disk != null && !HealthGate(disk, null, null)) return;   // failing drive? (DiskHealthForm.cs)

            bool append = false;
            if (File.Exists(path))
            {
                DialogResult ex = MessageBox.Show(this,
                    Path.GetFileName(path) + " is already there.\r\n\r\n" +
                    "Yes - ADD this capture to it as a new image (files already in it are stored once; every image in it stays restorable).\r\n" +
                    "No - REPLACE the file with this capture.",
                    "DriveCloner", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (ex == DialogResult.Cancel) return;
                append = ex == DialogResult.Yes;
            }

            string desc = capDesc.Text.Trim(), edition = w.Edition;
            bool smallest = capSmall.Checked, verify = capVerify.Checked, add = append;
            PcWindows src = w;
            StartOp(delegate(Job j)
            {
                j.Note("Source", src.Root + "  " + src.Title + (src.PcName.Length > 0 ? " (" + src.PcName + ")" : "") +
                                 "  (disk " + src.DiskNumber + " - " + src.DiskName + ")");
                j.Note("Target", path + (add ? "  [added as a new image]" : ""));
                j.Log((add ? "Adding " : "Capturing ") + src.Title + " on " + src.Root + (add ? " as a new image to " : " into ") + path + "...");
                bool complete = false;
                try
                {
                    if (!add && File.Exists(path)) File.Delete(path);
                    Wim.CaptureNamed(j, src.Root, path, name, desc, edition, smallest, add);
                    complete = true;
                }
                finally
                {
                    if (!complete && !add) { try { File.Delete(path); } catch (Exception) { } }
                }
                string check = null;
                if (verify)
                {
                    try { check = ImageHash.HashAndWriteSidecar(j, path); }
                    catch (Exception ex) { j.Log("The check after saving did not run: " + ex.Message); }
                }
                bool kit = false;
                try { kit = RestoreKit.Write(Path.GetDirectoryName(path)); } catch (Exception) { }
                StringBuilder sum = new StringBuilder();
                sum.Append(src.Title).Append(add ? " was added as a new image to\r\n" : " was captured to\r\n").Append(path);
                try { sum.Append("  (").Append(Util.Size(new FileInfo(path).Length)).Append(")"); } catch (Exception) { }
                sum.Append("\r\n\r\nImage name: ").Append(name);
                if (check != null) sum.Append("\r\nChecksum saved next to it (SHA-256).");
                sum.Append(src.Generalized
                    ? "\r\n\r\nIt is generalized: restore it onto any PC with \"Restore a backup\" (it checks that PC first)."
                    : "\r\n\r\nIt is not generalized: restore it onto this PC or the same model with \"Restore a backup\". For a different PC, " +
                      "tick the driver swap option there.");
                if (kit)
                    sum.Append("\r\n\r\nThe folder also has " + RestoreKit.ScriptName + " to restore it from a command window on any PC (see \"" +
                               RestoreKit.ReadmeName + "\").");
                j.Summary = sum.ToString();
            }, delegate { FillCaptureDrives(CapFolder); });
        }
    }
}
