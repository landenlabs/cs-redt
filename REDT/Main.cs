using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using nsREDT.Properties;

namespace nsREDT
{
    public partial class Main : Form
    {
        #region ---- Types and data members

        private enum State { Idle, Scanning, Deleting }
        private enum EventType { Found, Deleted, Failed }

        /// <summary>Message posted from a worker thread to the UI thread.</summary>
        private struct FolderEvent
        {
            public EventType Type;
            public DirectoryInfo Dir;
            public bool HasTrash;
            public string WinReason;    // Why Windows protects the folder, or null.
        }

        /// <summary>Per tree-node state (stored in TreeNode.Tag). Only touched on the UI thread.</summary>
        private class FolderInfo
        {
            public DirectoryInfo Dir;
            public TreeNode Node;
            public bool IsRoot, IsEmpty, HasTrash, Deletable, Protected, Deleted, Failed;
            public string BaseKey = "folder";
            public string WinReason;    // Why Windows protects the folder (never deleted), or null.
            public bool WillDelete { get { return Deletable && !Protected && !Deleted; } }
        }

        private State state = State.Idle;
        private bool closeRequested;
        private bool loading = true;
        private CancellationTokenSource cancelSource;

        // Worker threads only ever write to this queue; the UI timer drains it.
        private readonly ConcurrentQueue<FolderEvent> events = new ConcurrentQueue<FolderEvent>();
        private readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer { Interval = 200 };
        private FolderScanner scanner;
        private int deleteProcessed, deleteTotal;

        private readonly Dictionary<string, TreeNode> dir2Tree = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
        private readonly List<FolderInfo> emptyFolders = new List<FolderInfo>();

        // Legend counters: number of tree nodes currently showing each image key.
        private readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        private readonly Dictionary<string, ListViewItem> legendItems = new Dictionary<string, ListViewItem>();

        private string menuName = "Folder\\shell\\{0}";
        private string command = "Folder\\shell\\{0}\\command";
        private cSettings settings;

        private readonly object logLock = new object();
        private TextWriter logWriter;

        #endregion

        public Main(string[] cmdLineArgs)
        {
            InitializeComponent();
            dirView.ListViewItemSorter = new ListViewColumnSorter();
            dirView.ContextMenuStrip = CreateDirViewMenu();
            uiTimer.Tick += (s, e) => DrainEvents();

            if (cmdLineArgs.Length != 0)
                folderTx.Text = string.Join(";", cmdLineArgs.Select(Path.GetFullPath));
        }

        private void Main_Load(object sender, EventArgs e)
        {
            Version ver = Assembly.GetExecutingAssembly().GetName().Version;
            appTitleLb.Text += ver.ToString();
            Text = string.Format("RED/T v{0}.{1} - Remove Empty Directories w/ Trash", ver.Major, ver.Minor);
            AddAdminButton();
            if (Program.IsRunningAsAdmin())
            {
                Text += " (as admin)";
                adminBtn.Enabled = false;
            }

            menuName = string.Format(menuName, Resources.registry_name);
            command = string.Format(command, Resources.registry_name);
            using (RegistryKey key = Registry.ClassesRoot.OpenSubKey(menuName))
                cbIntegrateIntoWindowsExplorer.Checked = key != null;

            statusBar.Minimum = 0;
            statusBar.Maximum = 100;
            statusBar.MarqueeAnimationSpeed = 0;

            BuildLegend();
            Main_ResziseEnd(null, EventArgs.Empty);
            ApplyMinimumSize();
            LoadSettings();
            loading = false;
        }

        #region ---- Run as admin

        private Button adminBtn;

        /// <summary>Small button at the right end of the tab strip (on the form, above the tab control).</summary>
        private void AddAdminButton()
        {
            Rectangle tab = mainTab.GetTabRect(0);
            adminBtn = new Button
            {
                Text = "As Admin",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(4, 0, 4, 0),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                UseVisualStyleBackColor = true,
            };
            new ToolTip().SetToolTip(adminBtn, "Request and run with Admin permissions");
            adminBtn.Click += AdminBtn_Click;
            Controls.Add(adminBtn);
            adminBtn.Height = Math.Min(adminBtn.PreferredSize.Height, tab.Height);
            adminBtn.Location = new Point(mainTab.Right - adminBtn.Width - 2,
                mainTab.Top + tab.Top + (tab.Height - adminBtn.Height) / 2);
            adminBtn.BringToFront();
        }

        /// <summary>Relaunch elevated with the current folders (UAC prompt), then close this window.</summary>
        private void AdminBtn_Click(object sender, EventArgs e)
        {
            if (state != State.Idle)
            {
                showMsg("Cancel or wait for the current scan/delete before restarting as admin.");
                return;
            }
            SaveSettings();     // The elevated copy reads red.config at startup.
            string[] folders = folderTx.Text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (Program.RestartAsAdmin(folders))
                Close();
        }

        #endregion

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (state != State.Idle)
            {
                // Let the background task finish cancelling, then close from FinishTask.
                closeRequested = true;
                cancelSource.Cancel();
                e.Cancel = true;
                return;
            }
            SaveSettings();
            CloseLogFile();
            base.OnFormClosing(e);
        }

        #region ---- Settings

        private void LoadSettings()
        {
            settings = new cSettings(Path.Combine(Application.StartupPath, Resources.config_file));

            if (folderTx.Text == "C:\\")
                folderTx.Text = settings.Read("folder", Resources.start_folder);

            cbKeepSystemFolders.Checked = settings.Read("keep_system_folders", bool.Parse(Resources.keep_system_folders));
            cbIgnoreHiddenFolders.Checked = settings.Read("dont_scan_hidden_folders", bool.Parse(Resources.dont_scan_hidden_folders));
            cbIgnore0kbFiles.Checked = settings.Read("ignore_0kb_files", bool.Parse(Resources.ignore_0kb_files));
            cbDeleteReadonly.Checked = settings.Read("delete_readonly", bool.Parse(Resources.delete_readonly));
            nuMaxDepth.Value = Clamp(nuMaxDepth, settings.Read("max_depth", int.Parse(Resources.max_depth)));
            nuMaxFolder.Value = Clamp(nuMaxFolder, settings.Read("max_folders", int.Parse(Resources.max_folders)));
            ignoreFilesTx.Text = FixText(settings.Read("ignore_files", Resources.ignore_files));
            ignoreFoldersTx.Text = FixText(settings.Read("ignore_folders", Resources.ignore_folders));

            logTb.Text = settings.Read("log_file", Resources.log_file);
            if (string.IsNullOrEmpty(logTb.Text))
                logTb.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "redt.log");
        }

        private void SaveSettings()
        {
            if (settings == null)
                return;
            settings.Write("folder", folderTx.Text);
            settings.Write("keep_system_folders", cbKeepSystemFolders.Checked);
            settings.Write("dont_scan_hidden_folders", cbIgnoreHiddenFolders.Checked);
            settings.Write("ignore_0kb_files", cbIgnore0kbFiles.Checked);
            settings.Write("delete_readonly", cbDeleteReadonly.Checked);
            settings.Write("max_depth", (int)nuMaxDepth.Value);
            settings.Write("max_folders", (int)nuMaxFolder.Value);
            settings.Write("ignore_files", ignoreFilesTx.Text);
            settings.Write("ignore_folders", ignoreFoldersTx.Text);
            settings.Write("log_file", logTb.Text);
            settings.Save();
        }

        private static decimal Clamp(NumericUpDown nu, int value)
        {
            return Math.Max(nu.Minimum, Math.Min(nu.Maximum, value));
        }

        public static string FixText(string str)
        {
            return str.Replace(@"\r", "")
                .Replace("\n", "\r\n")
                .Replace(@"\n", "\r\n")
                .Replace("\r\r", "\r");
        }

        private void cbKeepSystemFolders_CheckedChanged(object sender, EventArgs e)
        {
            if (!loading && !cbKeepSystemFolders.Checked &&
                MessageBox.Show(this, FixText(Resources.warning_really_delete), Resources.warning,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Asterisk) == DialogResult.Cancel)
                cbKeepSystemFolders.Checked = true;
        }

        #endregion

        #region ---- Legend and counters

        private void BuildLegend()
        {
            ImageList imageList = new ImageList();
            iconList.SmallImageList = imageList;
            iconList.StateImageList = imageList;
            iconList.MultiSelect = false;
            iconList.HideSelection = false;     // Keep the active filter row highlighted.
            iconList.MouseDown += IconList_MouseDown;
            iconList.MouseClick += IconList_MouseClick;
            tvFolders.ShowNodeToolTips = true;
            AddWindowsProtectedIcon();

            AddLegendIcon(imageList, "home", Resources.icon_root);
            AddLegendIcon(imageList, "folder", Resources.icon_default);
            AddLegendIcon(imageList, "folder_trash_files", Resources.icon_contains_trash);
            AddLegendIcon(imageList, "folder_hidden", Resources.icon_hidden_folder);
            AddLegendIcon(imageList, "folder_hidden_trash_files", Resources.icon_hidden_trash);
            AddLegendIcon(imageList, "folder_lock", Resources.icon_locked_folder);
            AddLegendIcon(imageList, "folder_lock_trash_files", Resources.icon_locked_trash);
            AddLegendIcon(imageList, "folder_readonly", Resources.icon_readonly_folder);
            AddLegendIcon(imageList, "folder_readonly_trash", Resources.icon_readonly_trash);
            AddLegendIcon(imageList, "folder_windows", "Windows protected");
            AddLegendColor(imageList, Color.Transparent, "");
            AddLegendColor(imageList, Color.Transparent, "ColorKey:");
            AddLegendIcon(imageList, "folder_warning", Resources.icon_warning);
            AddLegendIcon(imageList, "protected", Resources.icon_protected_folder);
            AddLegendIcon(imageList, "deleted", Resources.icon_deleted_folder);
            AddLegendColor(imageList, Color.Gray, "Will not touch");
            AddLegendColor(imageList, Color.Red, "Will be deleted");
            AddLegendColor(imageList, Color.Blue, "Protected");
        }

        /// <summary>"folder_windows" icon: the plain folder with the Windows security shield overlaid.</summary>
        private void AddWindowsProtectedIcon()
        {
            Size size = ilFolderIcons.ImageSize;
            Bitmap image = new Bitmap(size.Width, size.Height);
            using (Graphics g = Graphics.FromImage(image))
            {
                g.Clear(ilFolderIcons.TransparentColor);
                g.DrawImage(ilFolderIcons.Images["folder"], 0, 0, size.Width, size.Height);
                int s = size.Width * 2 / 3;
                using (Icon shield = new Icon(SystemIcons.Shield, s, s))
                    g.DrawIcon(shield, new Rectangle(size.Width - s, size.Height - s, s, s));
            }
            ilFolderIcons.Images.Add("folder_windows", image);
        }

        private void AddLegendIcon(ImageList imageList, string key, string label)
        {
            imageList.Images.Add(key, ilFolderIcons.Images[key]);
            ListViewItem item = iconList.Items.Add(label, key);
            item.SubItems.Add("0");
            legendItems[key] = item;
            counts[key] = 0;
        }

        private void AddLegendColor(ImageList imageList, Color color, string label)
        {
            Bitmap image = new Bitmap(15, 15);
            using (Graphics g = Graphics.FromImage(image))
                g.Clear(color);
            imageList.Images.Add(image);
            iconList.Items.Add(label, imageList.Images.Count - 1);
        }

        private void DisplayStats()
        {
            foreach (KeyValuePair<string, ListViewItem> kv in legendItems)
                kv.Value.SubItems[1].Text = counts[kv.Key].ToString("N0");
        }

        /// <summary>
        /// The ONLY place a node's icon changes, so the legend counters always equal
        /// the number of nodes showing each icon.
        /// </summary>
        private void SetNodeKey(TreeNode node, string key)
        {
            if (node.ImageKey == key)
                return;
            if (!string.IsNullOrEmpty(node.ImageKey) && counts.ContainsKey(node.ImageKey))
                counts[node.ImageKey]--;
            if (counts.ContainsKey(key))
                counts[key]++;
            node.ImageKey = node.SelectedImageKey = key;
        }

        /// <summary>Recompute a folder's type icon and delete eligibility from its attributes.</summary>
        private void Classify(FolderInfo info)
        {
            if (info.IsRoot)
            {
                info.BaseKey = "home";
                return;
            }

            FileAttributes attr = 0;
            try { attr = info.Dir.Attributes; } catch { /* treat as plain folder */ }

            bool trash = info.HasTrash;
            info.BaseKey = trash ? "folder_trash_files" : "folder";
            info.Deletable = info.IsEmpty;

            if ((attr & FileAttributes.Hidden) != 0)
                info.BaseKey = trash ? "folder_hidden_trash_files" : "folder_hidden";
            if ((attr & FileAttributes.System) != 0)
            {
                info.BaseKey = trash ? "folder_lock_trash_files" : "folder_lock";
                info.Deletable &= !cbKeepSystemFolders.Checked;
            }
            if ((attr & FileAttributes.ReadOnly) != 0)
            {
                info.BaseKey = trash ? "folder_readonly_trash" : "folder_readonly";
                info.Deletable &= cbDeleteReadonly.Checked;
            }
            if (info.WinReason != null)
            {
                // Desktop, Documents, OneDrive, ... are often ReadOnly too, but that is only
                // Explorer's "customized folder" flag; Windows protection overrides it.
                info.BaseKey = "folder_windows";
                info.Deletable = false;
            }
        }

        /// <summary>Apply icon and color from the folder state.</summary>
        private void ApplyVisual(FolderInfo info)
        {
            string key = info.Protected ? "protected"
                : info.Deleted ? "deleted"
                : info.Failed ? "folder_warning"
                : info.BaseKey;
            SetNodeKey(info.Node, key);
            info.Node.ForeColor = info.Protected ? Color.Blue
                : (info.IsRoot ? Color.Black : (info.WillDelete ? Color.Red : Color.Gray));

            string description;
            if (!IconDescriptions.TryGetValue(key, out description))
                description = key;
            if (info.WinReason != null)
                description += "\n" + info.WinReason;
            string action = info.IsRoot ? null
                : info.Protected ? "Protected - will not be deleted"
                : info.Deleted ? null
                : info.WillDelete ? "Will be deleted"
                : "Will not touch";
            info.Node.ToolTipText = action == null ? description : description + "\n" + action;
        }

        /// <summary>Readable meaning of each tree icon, shown as the tree node hover text.</summary>
        private static readonly Dictionary<string, string> IconDescriptions = new Dictionary<string, string>
        {
            { "home", "Root folder (scan start)" },
            { "folder", "Folder" },
            { "folder_trash_files", "Folder containing only trash files" },
            { "folder_hidden", "Hidden folder" },
            { "folder_hidden_trash_files", "Hidden folder containing only trash files" },
            { "folder_lock", "System (locked) folder" },
            { "folder_lock_trash_files", "System (locked) folder containing only trash files" },
            { "folder_readonly", "Readonly folder" },
            { "folder_readonly_trash", "Readonly folder containing only trash files" },
            { "folder_windows", "Windows protected folder" },
            { "folder_warning", "Could not delete folder (see log)" },
            { "protected", "Protected folder" },
            { "deleted", "Deleted folder" },
        };

        // Legend row that was already selected when the mouse went down; clicking it again clears the filter.
        private ListViewItem legendToggleItem;

        private void IconList_MouseDown(object sender, MouseEventArgs e)
        {
            ListViewItem hit = iconList.GetItemAt(e.X, e.Y);
            legendToggleItem = e.Button == MouseButtons.Left && hit != null && hit.Selected ? hit : null;
        }

        private void IconList_MouseClick(object sender, MouseEventArgs e)
        {
            ListViewItem item = legendToggleItem;
            legendToggleItem = null;
            if (item != null && item == iconList.GetItemAt(e.X, e.Y))
                item.Selected = false;      // Fires SelectedIndexChanged -> restores the unfiltered tree.
        }

        private void iconList_SelectedIndexChanged(object sender, EventArgs e)
        {
            string key = iconList.SelectedItems.Count == 0 ? "" : iconList.SelectedItems[0].ImageKey;
            if (string.IsNullOrEmpty(key) || key == "home")
            {
                tvFolders.ExpandAll();
                return;
            }
            tvFolders.BeginUpdate();
            tvFolders.CollapseAll();
            ExpandOnly(tvFolders.Nodes, key);
            tvFolders.EndUpdate();
        }

        private static bool ExpandOnly(TreeNodeCollection nodes, string imageKey)
        {
            bool expanded = false;
            foreach (TreeNode node in nodes)
            {
                if (ExpandOnly(node.Nodes, imageKey) || node.ImageKey == imageKey)
                {
                    node.Expand();
                    expanded = true;
                }
            }
            return expanded;
        }

        #endregion

        #region ---- Background task plumbing

        private void SetState(State newState)
        {
            state = newState;
            bool idle = newState == State.Idle;
            scanBtn.Enabled = idle;
            cancelBtn.Enabled = !idle;
            deleteBtn.Enabled = idle && emptyFolders.Any(f => f.WillDelete);
            dirViewDelBtn.Enabled = idle && dirView.SelectedItems.Count != 0;
            tvFolders.ContextMenuStrip.Enabled = idle;

            if (newState == State.Scanning)
            {
                statusBar.Style = ProgressBarStyle.Marquee;
                statusBar.MarqueeAnimationSpeed = 100;
            }
            else
            {
                statusBar.MarqueeAnimationSpeed = 0;
                statusBar.Style = ProgressBarStyle.Blocks;
                statusBar.Value = idle ? statusBar.Maximum : 0;
            }

            if (idle) uiTimer.Stop(); else uiTimer.Start();
        }

        private async Task RunInBackground(State runState, Action<CancellationToken> work, Func<string> doneMessage)
        {
            cancelSource = new CancellationTokenSource();
            SetState(runState);
            string message;
            Exception error = null;
            try
            {
                CancellationToken token = cancelSource.Token;
                await Task.Run(() => work(token));
                message = doneMessage();
            }
            catch (OperationCanceledException)
            {
                message = Resources.process_cancelled;
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException();
                message = error.Message;
            }

            // Apply the last results, go idle, THEN set the final status so nothing overwrites it.
            DrainEvents();
            cancelSource.Dispose();
            cancelSource = null;
            SetState(State.Idle);
            statusLbl.Text = message;
            LogMessage(message);

            if (error != null)
                showMsg(Resources.error + "\n\n" + error);
            if (closeRequested)
                Close();
        }

        /// <summary>
        /// Apply queued worker results to the tree in one batch (runs on the UI thread every 200ms
        /// while busy). Batching replaces one cross-thread message plus repaint per folder.
        /// </summary>
        private void DrainEvents()
        {
            if (!events.IsEmpty)
            {
                tvFolders.BeginUpdate();
                FolderEvent ev;
                while (events.TryDequeue(out ev))
                {
                    if (ev.Type == EventType.Found)
                        AddEmptyFolder(ev.Dir, ev.HasTrash, ev.WinReason);
                    else
                        MarkDeleteResult(ev.Dir, ev.Type == EventType.Deleted);
                }
                tvFolders.EndUpdate();
                DisplayStats();
            }

            if (state == State.Scanning && scanner != null)
                statusLbl.Text = string.Format("Found {0:N0} of {1:N0}, checking: {2}",
                    scanner.EmptyCount, scanner.FolderCount, scanner.CurrentFolder);
            else if (state == State.Deleting)
            {
                int done = Volatile.Read(ref deleteProcessed);
                statusBar.Value = Math.Min(done, statusBar.Maximum);
                statusLbl.Text = string.Format(Resources.removing_empty_folders, done, deleteTotal);
            }
        }

        private void CancelScanBtn_Click(object sender, EventArgs e)
        {
            if (cancelSource != null)
                cancelSource.Cancel();
            cancelBtn.Enabled = false;  // Buttons are restored when the task actually stops.
        }

        #endregion

        #region ---- Scan

        private async void ScanBtn_Click(object sender, EventArgs e)
        {
            if (state != State.Idle)
                return;

            List<DirectoryInfo> roots = new List<DirectoryInfo>();
            foreach (string path in folderTx.Text.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                DirectoryInfo dir = new DirectoryInfo(path.Trim());
                if (dir.Exists)
                    roots.Add(dir);
                else
                {
                    showMsg(Resources.error_dir_does_not_exist);
                    LogMessage("Invalid " + path);
                }
            }
            if (roots.Count == 0)
                return;

            TrashMatcher matcher = CreateMatcher();
            folderTx.Text = string.Join(";", roots.Select(d => d.FullName));
            SaveSettings();
            ResetResults();
            foreach (DirectoryInfo root in roots)
                AddRootNode(root);

            scanner = new FolderScanner(matcher,
                (dir, hasTrash, winReason) => events.Enqueue(new FolderEvent
                    { Type = EventType.Found, Dir = dir, HasTrash = hasTrash, WinReason = winReason }))
            {
                MaxDepth = (int)nuMaxDepth.Value,
                IgnoreHiddenFolders = cbIgnoreHiddenFolders.Checked,
                KeepSystemFolders = cbKeepSystemFolders.Checked,
                IgnoreFolders = TrashMatcher.SplitLines(ignoreFoldersTx.Text),
            };

            LogMessage("Find Started on " + folderTx.Text);
            statusLbl.Text = Resources.searching_empty_folders;
            FolderScanner current = scanner;
            await RunInBackground(State.Scanning,
                token => current.Scan(roots, token),
                () => string.Format(Resources.found_x_empty_folders, current.EmptyCount, current.FolderCount)
                      + string.Format(", ignored {0:N0}", current.IgnoredCount));

            if (tvFolders.Nodes.Count != 0)
                tvFolders.Nodes[0].EnsureVisible();
            scanBtn.Text = Resources.btn_scan_again;
        }

        private TrashMatcher CreateMatcher()
        {
            TrashMatcher matcher = new TrashMatcher(ignoreFilesTx.Text, cbIgnore0kbFiles.Checked);
            foreach (string warning in matcher.Warnings)
                LogMessage("Ignore files: " + warning);
            return matcher;
        }

        private void ResetResults()
        {
            tvFolders.Nodes.Clear();
            dir2Tree.Clear();
            emptyFolders.Clear();
            dirView.Items.Clear();
            foreach (string key in counts.Keys.ToList())
                counts[key] = 0;
            DisplayStats();
        }

        private static string PathKey(DirectoryInfo dir)
        {
            return dir.FullName.TrimEnd(Path.DirectorySeparatorChar);
        }

        private void AddRootNode(DirectoryInfo dir)
        {
            if (dir2Tree.ContainsKey(PathKey(dir)))
                return;
            FolderInfo info = new FolderInfo { Dir = dir, IsRoot = true, WinReason = WindowsProtection.GetReason(dir, false) };
            info.Node = new TreeNode(dir.FullName) { Tag = info };
            tvFolders.Nodes.Add(info.Node);
            dir2Tree.Add(PathKey(dir), info.Node);
            Classify(info);
            ApplyVisual(info);
        }

        /// <summary>Find the tree node for a folder, creating it (and missing parents) as non-empty.</summary>
        private TreeNode FindOrCreateNode(DirectoryInfo dir)
        {
            TreeNode node;
            if (dir2Tree.TryGetValue(PathKey(dir), out node))
                return node;

            FolderInfo info = new FolderInfo { Dir = dir, WinReason = WindowsProtection.GetReason(dir, false) };
            info.Node = new TreeNode(dir.Name) { Tag = info };
            Classify(info);
            ApplyVisual(info);

            TreeNodeCollection parentNodes = dir.Parent != null ? FindOrCreateNode(dir.Parent).Nodes : tvFolders.Nodes;
            parentNodes.Add(info.Node);
            dir2Tree.Add(PathKey(dir), info.Node);
            return info.Node;
        }

        private void AddEmptyFolder(DirectoryInfo dir, bool hasTrash, string winReason)
        {
            TreeNode node = FindOrCreateNode(dir);
            FolderInfo info = (FolderInfo)node.Tag;
            info.Dir = dir;
            info.IsEmpty = true;
            info.HasTrash = hasTrash;
            info.WinReason = winReason;
            Classify(info);
            ApplyVisual(info);
            emptyFolders.Add(info);

            for (TreeNode p = node.Parent; p != null && !p.IsExpanded; p = p.Parent)
                p.Expand();
        }

        #endregion

        #region ---- Delete

        private void DeleteBtn_Click(object sender, EventArgs e)
        {
            StartDelete(emptyFolders);
        }

        private void DeleteFoldersOnBranchMenu_Click(object sender, EventArgs e)
        {
            FolderInfo branch = SelectedFolder();
            if (branch != null)
                StartDelete(emptyFolders.Where(f => IsUnder(f.Dir, branch.Dir)));
        }

        private void dirViewDelBtn_Click(object sender, EventArgs e)
        {
            DeleteSelectedDirViewItems();
        }

        /// <summary>Same cleanup + delete as the main page, limited to the selected rows.
        /// Deleted rows drop out of the list when it reloads after the delete.</summary>
        private void DeleteSelectedDirViewItems()
        {
            StartDelete(dirView.SelectedItems.Cast<ListViewItem>().Select(item => (FolderInfo)item.Tag).ToList());
        }

        /// <summary>Right-click menu for the EmptyDirs list: Delete, plus Open when one row is selected.</summary>
        private ContextMenuStrip CreateDirViewMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem deleteItem = new ToolStripMenuItem("Delete", ilFolderIcons.Images["deleted"],
                (s, e) => DeleteSelectedDirViewItems());
            ToolStripMenuItem openItem = new ToolStripMenuItem("Open", ilFolderIcons.Images["folder"],
                (s, e) => OpenInExplorer(((FolderInfo)dirView.SelectedItems[0].Tag).Dir));
            menu.Items.AddRange(new ToolStripItem[] { deleteItem, openItem });

            menu.Opening += (s, e) =>
            {
                int selected = dirView.SelectedItems.Count;
                e.Cancel = selected == 0;
                deleteItem.Enabled = state == State.Idle;
                openItem.Visible = selected == 1;
            };
            return menu;
        }

        private static bool IsUnder(DirectoryInfo dir, DirectoryInfo baseDir)
        {
            string basePath = PathKey(baseDir);
            string path = PathKey(dir);
            return path.Equals(basePath, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private async void StartDelete(IEnumerable<FolderInfo> candidates)
        {
            if (state != State.Idle)
                return;

            TrashMatcher matcher = CreateMatcher();

            // Snapshot on the UI thread; deepest paths first so children go before parents.
            List<DirectoryInfo> targets = candidates
                .Where(f => f.WillDelete)
                .Select(f => f.Dir)
                .OrderByDescending(d => d.FullName.Length)
                .ToList();
            if (targets.Count == 0)
                return;

            bool deleteReadonly = cbDeleteReadonly.Checked;
            int deleted = 0, failed = 0;
            deleteProcessed = 0;
            deleteTotal = targets.Count;
            statusBar.Maximum = targets.Count;
            statusLbl.Text = Resources.rem_empty_folders;

            await RunInBackground(State.Deleting, token =>
            {
                foreach (DirectoryInfo dir in targets)
                {
                    token.ThrowIfCancellationRequested();
                    bool ok = FolderDeleter.TryDelete(dir, matcher, deleteReadonly, LogMessage);
                    if (ok) deleted++; else failed++;
                    events.Enqueue(new FolderEvent { Type = ok ? EventType.Deleted : EventType.Failed, Dir = dir });
                    Interlocked.Increment(ref deleteProcessed);
                }
            },
            () => string.Format(Resources.red_deleted, deleted) + string.Format(" (failed {0:N0})", failed));

            if (mainTab.SelectedTab == tabEmpDir)
                LoadDirView();
        }

        private void MarkDeleteResult(DirectoryInfo dir, bool deleted)
        {
            TreeNode node;
            if (!dir2Tree.TryGetValue(PathKey(dir), out node))
                return;
            FolderInfo info = (FolderInfo)node.Tag;
            info.Deleted = deleted;
            info.Failed = !deleted;
            ApplyVisual(info);
        }

        #endregion

        #region ---- Tree context menu

        private FolderInfo SelectedFolder()
        {
            return tvFolders.SelectedNode == null ? null : tvFolders.SelectedNode.Tag as FolderInfo;
        }

        private void FolderTree_MouseClick(object sender, MouseEventArgs e)
        {
            tvFolders.SelectedNode = tvFolders.GetNodeAt(e.X, e.Y);
        }

        private void FolderTree_DoubleClick(object sender, EventArgs e)
        {
            OpenFolder();
        }

        private void OpenFolderMenu_Click(object sender, EventArgs e)
        {
            OpenFolder();
        }

        private void OpenFolder()
        {
            FolderInfo info = SelectedFolder();
            if (info != null)
                OpenInExplorer(info.Dir);
        }

        private static void OpenInExplorer(DirectoryInfo dir)
        {
            Process.Start(Path.Combine(Environment.GetEnvironmentVariable("SystemRoot"), "explorer.exe"),
                "/e,\"" + dir.FullName + "\"");
        }

        /// <summary>Protect a folder and its ancestors for this session.</summary>
        private void ProtectFolderFromBeingDeletedMenu_Click(object sender, EventArgs e)
        {
            for (TreeNode node = tvFolders.SelectedNode; node != null; node = node.Parent)
                SetProtected(node, true, false);
            DisplayStats();
        }

        /// <summary>Remove protection from a folder and its descendants.</summary>
        private void UnProtectFolderMenu_Click(object sender, EventArgs e)
        {
            if (tvFolders.SelectedNode != null)
                SetProtected(tvFolders.SelectedNode, false, true);
            DisplayStats();
        }

        private void SetProtected(TreeNode node, bool protect, bool recurse)
        {
            FolderInfo info = (FolderInfo)node.Tag;
            info.Protected = protect;
            ApplyVisual(info);
            if (recurse)
                foreach (TreeNode child in node.Nodes)
                    SetProtected(child, protect, true);
        }

        /// <summary>Add folder to the permanent ignore list (settings tab).</summary>
        private void ProtectFolderMenu_Click(object sender, EventArgs e)
        {
            FolderInfo info = SelectedFolder();
            if (info == null)
                return;
            mainTab.SelectedIndex = 1;
            ignoreFoldersTx.Text += "\r\n" + info.Dir.FullName;
        }

        private void MakeFolderWriteableMenu_Click(object sender, EventArgs e)
        {
            MakeWriteable(tvFolders.SelectedNode, false);
        }

        private void MakeFoldersWriteableMenu_Click(object sender, EventArgs e)
        {
            MakeWriteable(tvFolders.SelectedNode, true);
        }

        private void MakeWriteable(TreeNode node, bool recurse)
        {
            if (node == null)
                return;
            FolderInfo info = (FolderInfo)node.Tag;
            try
            {
                // Skip Windows protected folders: their ReadOnly flag tells Explorer to apply desktop.ini.
                if (!info.Protected && info.WinReason == null && (info.Dir.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    info.Dir.Attributes &= ~FileAttributes.ReadOnly;
                    Classify(info);
                    ApplyVisual(info);
                }
            }
            catch (Exception ex)
            {
                statusLbl.Text = ex.Message;
                LogMessage("Make Writable " + info.Dir.FullName + " " + ex.Message);
            }

            if (recurse)
                foreach (TreeNode child in node.Nodes)
                    MakeWriteable(child, true);
            DisplayStats();
        }

        #endregion

        #region ---- Directory list view tab

        private void MainTab_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (mainTab.SelectedTab == tabEmpDir)
                LoadDirView();
        }

        private void applyFltBtn_Click(object sender, EventArgs e)
        {
            LoadDirView();
        }

        private void LoadDirView()
        {
            Regex regEx;
            try
            {
                regEx = new Regex(filterTx.Text, RegexOptions.IgnoreCase);
            }
            catch (ArgumentException ex)
            {
                MessageBox.Show("Invalid Filter, " + ex.Message + RegexHelp);
                regEx = new Regex(".*");
            }

            int max = (int)nuMaxFolder.Value;
            dirView.BeginUpdate();
            dirView.Items.Clear();
            foreach (FolderInfo info in emptyFolders.Where(f => !f.Deleted && regEx.IsMatch(f.Dir.FullName)).Take(max))
            {
                DirectoryInfo dir = info.Dir;
                ListViewItem item = new ListViewItem(dir.FullName) { Tag = info };
                item.SubItems.Add(dir.Name);
                item.SubItems.Add(new ListViewItem.ListViewSubItem(item, dir.LastAccessTime.ToString("G")) { Tag = dir.LastAccessTime });
                item.SubItems.Add(new ListViewItem.ListViewSubItem(item, dir.CreationTime.ToString("G")) { Tag = dir.CreationTime });
                item.SubItems.Add(dir.Attributes.ToString());
                if (info.Failed)
                    item.BackColor = Color.LightPink;
                dirView.Items.Add(item);
            }
            dirView.EndUpdate();
            dirViewCountTxt.Text = dirView.Items.Count.ToString("N0");
            dirViewDelBtn.Enabled = dirViewIgnoreBtn.Enabled = false;
        }

        private const string RegexHelp =
              "\n ---\n"
            + " .  Match any character except newline \n"
            + "\\w  Match any alphanumeric character \n"
            + "\\s  Match any whitespace character \n"
            + "\\d  Match any digit \n"
            + "\\b  Match the beginning or end of a word \n"
            + "^   Match the beginning of the string \n"
            + "$   Match the end of the string \n\n"
            + "*   Repeat previous any number of times \n"
            + "?   Repeat previous zero or one time \n"
            + "+   Repeat previous one or more \n";

        /// <summary>Drop selected folders from the delete list (for this session).</summary>
        private void dirViewIgnBtn_Click(object sender, EventArgs e)
        {
            foreach (ListViewItem item in dirView.SelectedItems)
            {
                emptyFolders.Remove((FolderInfo)item.Tag);
                dirView.Items.Remove(item);
            }
            deleteBtn.Enabled = state == State.Idle && emptyFolders.Any(f => f.WillDelete);
        }

        private void dirView_SelectedIndexChanged(object sender, EventArgs e)
        {
            dirViewCountTxt.Text = dirView.SelectedItems.Count.ToString("N0");
            dirViewIgnoreBtn.Enabled = dirView.SelectedItems.Count != 0;
            dirViewDelBtn.Enabled = dirViewIgnoreBtn.Enabled && state == State.Idle;
        }

        private void ColumnClick(object sender, ColumnClickEventArgs e)
        {
            ListView listView = (ListView)sender;
            ListViewColumnSorter sorter = listView.ListViewItemSorter as ListViewColumnSorter;
            if (sorter != null)
            {
                sorter.SelectColumn(e.Column);
                listView.Sort();
            }
        }

        #endregion

        #region ---- Misc UI

        private void ExitBtn_Click(object sender, EventArgs e)
        {
            Close();
        }

        private void ChooseFolderBtn_Click(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = Resources.please_select;
                dlg.ShowNewFolderButton = false;
                if (Directory.Exists(folderTx.Text))
                    dlg.SelectedPath = folderTx.Text;
                if (dlg.ShowDialog() == DialogResult.OK)
                    folderTx.Text = dlg.SelectedPath;
            }
        }

        private void Main_DragDrop(object sender, DragEventArgs e)
        {
            string[] paths = (string[])e.Data.GetData(DataFormats.FileDrop, false);
            folderTx.Text = string.Join(";", paths);
        }

        private void Main_DragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void Main_ResziseEnd(object sender, EventArgs e)
        {
            splitLeftRight.SplitterDistance = splitLeftRight.Width - 200;
            iconList.Columns[0].Width = iconList.Width * 2 / 3;
            iconList.Columns[1].Width = iconList.Width / 3;
        }

        /// <summary>
        /// Prevent the form from shrinking so far that the bottom button row overlaps
        /// (Exit is right-anchored, the rest left-anchored) or the non-scrollable icon
        /// legend clips its rows. Measured at runtime so font/DPI auto-scaling is included.
        /// </summary>
        private void ApplyMinimumSize()
        {
            // Width: left-anchored buttons through Show Log, a gap, then the right-anchored Exit button.
            int gap = deleteBtn.Left - scanBtn.Right;
            int rightMargin = tabSearch.ClientSize.Width - exitBtn.Right;
            int minTabWidth = showLogBtn.Right + gap + exitBtn.Width + rightMargin;
            int minClientWidth = minTabWidth + (ClientSize.Width - tabSearch.ClientSize.Width);

            // Height: the legend (in splitLeftRight.Panel2) must show its last row in full.
            int minClientHeight = 0;
            if (iconList.Items.Count > 0)
            {
                Rectangle lastRow = iconList.Items[iconList.Items.Count - 1].Bounds;
                int border = iconList.Height - iconList.ClientSize.Height;
                int minPanelHeight = iconList.Top + lastRow.Bottom + border;
                minClientHeight = minPanelHeight + (ClientSize.Height - splitLeftRight.Panel2.Height);
            }

            MinimumSize = SizeFromClientSize(new Size(minClientWidth, minClientHeight));
        }

        private void tbFolder_PreviewKeyDown(object sender, PreviewKeyDownEventArgs e)
        {
            if (e.KeyCode == Keys.Tab)
                e.IsInputKey = true;
        }

        private void JonasJohn_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            Process.Start("http://www.jonasjohn.de/");
        }

        private void DennisLang_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            Process.Start("https://landenlabs.com/index.html");
        }

        private void GitRepo_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            Process.Start(gitLink.Text);
        }

        private void AddToExplorer_CheckedChanged(object sender, EventArgs e)
        {
            if (loading)
                return;
            try
            {
                if (cbIntegrateIntoWindowsExplorer.Checked)
                {
                    using (RegistryKey menu = Registry.ClassesRoot.CreateSubKey(menuName))
                        menu.SetValue("", Resources.registry_name);
                    using (RegistryKey cmd = Registry.ClassesRoot.CreateSubKey(command))
                        cmd.SetValue("", Application.ExecutablePath + " \"%1\"");
                }
                else
                {
                    Registry.ClassesRoot.DeleteSubKey(command, false);
                    Registry.ClassesRoot.DeleteSubKey(menuName, false);
                }
            }
            catch (Exception ex)
            {
                showMsg(Resources.error + "\n\n" + ex.Message +
                    "\n\nAdministrator rights are required to change the Explorer menu.");
            }
        }

        /// <summary>Always shown: these come from user actions, so hiding a repeat makes the action look dead.</summary>
        private void showMsg(string msg)
        {
            LogMessage(msg);
            MessageBox.Show(this, msg, Text);
        }

        #endregion

        #region ---- Log file (thread-safe; called from delete worker)

        private void LogTb_PreviewKeyDown(object sender, PreviewKeyDownEventArgs e)
        {
            if (e.KeyCode == Keys.Tab)
                e.IsInputKey = true;
        }

        private void LogTb_TextChanged(object sender, EventArgs e)
        {
            CloseLogFile();
            showLogBtn.Enabled = logTb.Text.Length != 0;
            logTb.ForeColor = File.Exists(logTb.Text) ? Color.Black : Color.Red;
        }

        private void logBtn_Click(object sender, EventArgs e)
        {
            setLogFileDlg.FileName = logTb.Text;
            if (setLogFileDlg.ShowDialog() == DialogResult.OK)
                logTb.Text = setLogFileDlg.FileName;
        }

        private void ShowLogBtn_Click(object sender, EventArgs e)
        {
            CloseLogFile();
            try
            {
                if (File.Exists(logTb.Text))
                    Process.Start(logTb.Text);
            }
            catch
            {
                showMsg("Empty log file or invalid log file path, see settings");
            }
        }

        private void showLogBtn2_Click(object sender, EventArgs e)
        {
            ShowLogBtn_Click(sender, e);
        }

        private string logPath;   // Captured on the UI thread so workers never touch logTb.

        private void LogMessage(string msg)
        {
            string line = DateTime.Now + " " + msg;
            lock (logLock)
            {
                if (logWriter == null && !string.IsNullOrEmpty(logPath))
                {
                    try
                    {
                        logWriter = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine(ex.Message + " " + logPath);
                        logPath = null;     // Don't retry on every message.
                    }
                }
                if (logWriter != null)
                    logWriter.WriteLine(line);
                else
                    Trace.WriteLine(line);
            }
        }

        private void CloseLogFile()
        {
            lock (logLock)
            {
                if (logWriter != null)
                    logWriter.Close();
                logWriter = null;
                logPath = logTb.Text;
            }
        }

        #endregion
    }
}
