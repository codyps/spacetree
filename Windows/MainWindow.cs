using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceTree
{
    internal sealed class MainWindow : Form
    {
        readonly ComboBox source = new ComboBox { Width = 260 };
        readonly Button scan = ButtonFor("Scan");
        readonly Button updates = ButtonFor("Updates");
        readonly Button elevate = ButtonFor("Run as admin");
        readonly Updater updater;
        readonly Button browse = ButtonFor("Browse…");
        readonly Button up = ButtonFor("↑  Up");
        readonly Button home = ButtonFor("Root");
        readonly Button reveal = ButtonFor("Show in Explorer");
        readonly TextBox filter = new TextBox { Width = 170 };
        readonly CheckBox logical = new CheckBox { Text = "Use logical size", AutoSize = true, Margin = new Padding(12, 7, 3, 3) };
        readonly Label path = Banner();
        readonly Label status = Banner();
        readonly Treemap map = new Treemap();
        readonly FileTree list = new FileTree();
        Entry root, current;
        CancellationTokenSource cancel;
        LiveChanges live;
        readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 750 };
        bool updating, menuOpen;
        string scanMethod;
        long skipped, links;

        [STAThread]
        static void Main(string[] args)
        {
            SpaceTree.Update.LoadVerifier();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainWindow(args));
        }

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        static bool IsAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        static Button ButtonFor(string name)
        {
            return new Button { Text = name, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 0, 6, 0) };
        }

        static Label Banner()
        {
            return new Label { Dock = DockStyle.Fill, AutoEllipsis = true, Padding = new Padding(10, 0, 10, 0),
                TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.White, BackColor = Color.FromArgb(24, 35, 51), Margin = Padding.Empty };
        }

        static readonly string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };

        public static string Bytes(long bytes)
        {
            double amount = bytes;
            int i = 0;
            while (amount >= 1024) { amount /= 1024; i++; }
            return amount.ToString(i == 0 ? "N0" : "N2") + " " + units[i];
        }

        public MainWindow(params string[] args) : this(IsAdministrator(), args) { }

        internal MainWindow(bool administrator, string[] args)
        {
            Text = administrator ? "SpaceTree (Administrator)" : "SpaceTree";
            Font = new Font("Segoe UI", 10);
            MinimumSize = new Size(840, 550);
            Size = new Size(1120, 780);
            StartPosition = FormStartPosition.CenterScreen;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
            foreach (int height in new[] { 44, 36, 44, 0, 34 })
                layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
            var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill };
            toolbar.Controls.AddRange(new Control[] { source, browse, scan, logical, updates });
            if (!administrator)
            {
                elevate.FlatStyle = FlatStyle.System;
                elevate.HandleCreated += delegate {
                    const int SetShield = 0x160c; // BCM_SETSHIELD
                    SendMessage(elevate.Handle, SetShield, IntPtr.Zero, new IntPtr(1));
                };
                elevate.Click += delegate { RelaunchAsAdmin(Process.Start); };
                toolbar.Controls.Add(elevate);
                toolbar.Layout += delegate {
                    int available = toolbar.ClientSize.Width - source.Margin.Horizontal;
                    foreach (Control control in toolbar.Controls)
                        if (control != source) available -= control.Width + control.Margin.Horizontal;
                    source.Width = Math.Max(100, Math.Min(260, available));
                };
            }
            else elevate.Dispose();
            updater = new Updater(this, updates);
            var navigation = new FlowLayoutPanel { Dock = DockStyle.Fill };
            navigation.Controls.AddRange(new Control[] { home, up, reveal,
                new Label { Text = "Filter folder", AutoSize = true, Margin = new Padding(18, 7, 0, 0) }, filter });
            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
                Size = new Size(1000, 600), SplitterDistance = 285, SplitterWidth = 6 };
            split.Panel1.Controls.Add(list);
            split.Panel2.Controls.Add(map);
            layout.Controls.Add(toolbar);
            layout.Controls.Add(path);
            layout.Controls.Add(navigation);
            layout.Controls.Add(split);
            layout.Controls.Add(status);
            Controls.Add(layout);

            foreach (DriveInfo drive in DriveInfo.GetDrives()) source.Items.Add(drive.Name);
            source.Text = Path.GetPathRoot(Environment.SystemDirectory);
            if (args.Length >= 2 && args[0] == "--source")
            {
                source.Text = args[1];
                logical.Checked = args.Length == 3 && args[2] == "--logical";
            }
            path.Text = administrator
                ? "Administrator mode. Select an entire NTFS drive for fast MFT scanning."
                : "Select a drive or folder. Use Run as admin for fast NTFS MFT scans of entire drives.";
            status.Text = "Right-click an item for Explorer commands. Double-click a folder to explore it.";
            home.Enabled = up.Enabled = reveal.Enabled = false;
            browse.Click += delegate {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.ShowNewFolderButton = false;
                    if (dialog.ShowDialog(this) == DialogResult.OK) source.Text = dialog.SelectedPath;
                }
            };
            scan.Click += async delegate { await StartScan(); };
            source.KeyDown += (s, e) => {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    scan.PerformClick();
                }
            };
            FormClosing += delegate { if (cancel != null) cancel.Cancel(); };
            refresh.Tick += async delegate { await ApplyPendingChanges(); };
            home.Click += delegate { Navigate(root); };
            up.Click += delegate { Navigate(current.Parent); };
            reveal.Click += delegate { Reveal(map.Selected); };
            filter.TextChanged += delegate { RefreshRows(); };
            logical.CheckedChanged += delegate { RefreshRows(true); };
            list.SelectedIndexChanged += delegate {
                map.Selected = list.SelectedEntry;
                reveal.Enabled = map.Selected != null;
                map.Invalidate();
            };
            list.ItemActivate += delegate { Open(list.SelectedEntry); };
            list.MenuRequested = map.MenuRequested = (item, point) => {
                list.RevealEntry(item);
                list.Focus();
                ShowItemMenu(item, point);
            };
            ShowItemMenu = ShowExplorerMenu;
            map.Activate = (item, open) => {
                if (open) Open(item);
                else
                {
                    list.RevealEntry(item);
                    list.Focus();
                }
            };
        }


        internal void RelaunchAsAdmin(Func<ProcessStartInfo, Process> start)
        {
            string target = source.Text.Trim().Trim('"');
            if (target.Contains("\""))
            {
                status.Text = "Remove the quotation marks inside the folder path and try again.";
                return;
            }
            // Windows consumes backslashes before a closing quote in argv.
            // Double just the trailing ones so a drive root such as C:\ survives.
            string escaped = target + new string('\\', target.Length - target.TrimEnd('\\').Length);
            var info = new ProcessStartInfo(Application.ExecutablePath) {
                UseShellExecute = true, Verb = "runas",
                WorkingDirectory = Application.StartupPath,
                Arguments = "--source \"" + escaped + "\"" + (logical.Checked ? " --logical" : "")
            };
            try
            {
                using (var process = start(info))
                {
                    if (process == null)
                    {
                        status.Text = "Windows could not start SpaceTree as administrator.";
                        return;
                    }
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223) status.Text = "Could not restart SpaceTree — " + ex.Message;
                return;
            }
            Close();
        }

        internal Action<Entry, Point> ShowItemMenu;

        void ShowExplorerMenu(Entry item, Point location)
        {
            menuOpen = true;
            try
            {
                using (var menu = new ExplorerMenu(item.FullPath, (ModifierKeys & Keys.Shift) != 0))
                {
                    menu.Show(Handle, location);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is ExternalException || ex is IOException || ex is UnauthorizedAccessException ||
                    ex is ArgumentException || ex is InvalidCastException)) throw;
                status.Text = "Explorer — " + ex.Message;
            }
            finally { menuOpen = false; }
        }

        void Open(Entry item)
        {
            if (item == null) return;
            if (item.Children == null) Reveal(item);
            else Navigate(item);
        }

        void Reveal(Entry item)
        {
            if (item == null) return;
            try { Process.Start(Path.Combine(Environment.SystemDirectory, "explorer.exe"), "/select,\"" + item.FullPath + "\""); }
            catch (Win32Exception ex) { status.Text = ex.Message; }
        }

        async Task StartScan()
        {
            if (cancel != null)
            {
                cancel.Cancel();
                scan.Enabled = false;
                return;
            }
            string target = source.Text.Trim().Trim('"');
            if (target.Length == 0) return;
            cancel = new CancellationTokenSource();
            var scanner = new Scanner();
            scan.Text = "Stop";
            source.Enabled = browse.Enabled = false;
            status.Text = "Scanning…";
            using (var timer = new System.Windows.Forms.Timer { Interval = 180 })
            {
                timer.Tick += delegate {
                    status.Text = scanner.Method + "   •   " + String.Format("{0:N0} items   •   {1:N0} skipped   •   {2}",
                        Interlocked.Read(ref scanner.Items), Interlocked.Read(ref scanner.Skipped), scanner.Current);
                };
                timer.Start();
                try
                {
                    var token = cancel.Token;
                    Entry result = await Task.Run(() => scanner.Scan(target, token));
                    token.ThrowIfCancellationRequested();
                    if (IsDisposed) return;
                    scanner.Current = "Preparing live updates";
                    LiveChanges next = null;
                    try { next = await Task.Run(() => new LiveChanges(result, token)); }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException ||
                            ex is ArgumentException || ex is Win32Exception)) throw;
                    }
                    if (IsDisposed || token.IsCancellationRequested)
                    {
                        if (next != null) next.Dispose();
                        token.ThrowIfCancellationRequested();
                        return;
                    }
                    InstallScan(result, scanner, next);
                }
                catch (OperationCanceledException) { status.Text = "Scan stopped."; }
                catch (Exception ex) { status.Text = "Scan failed — " + ex.Message; }
                finally
                {
                    cancel.Dispose();
                    cancel = null;
                    scan.Text = "Scan";
                    scan.Enabled = source.Enabled = browse.Enabled = true;
                }
            }
        }

        internal void InstallScan(Entry result, Scanner scanner, LiveChanges next)
        {
            if (live != null) live.Dispose();
            live = next;
            refresh.Enabled = live != null;
            scanMethod = scanner.Method;
            skipped = scanner.Skipped;
            links = scanner.Links;
            Navigate(result);
            ShowTotals();
        }

        void ShowTotals()
        {
            string mode = live == null ? "Live updates unavailable" : live.Warning ?? "Live";
            status.Text = String.Format("{0}   •   {1}   •   {2:N0} files   •   {3} allocated   •   {4} logical   •   {5:N0} skipped   •   {6:N0} duplicate links",
                scanMethod, mode, root.Files, Bytes(root.Allocated), Bytes(root.Logical), skipped,
                live == null ? links : live.Links);
        }

        internal async Task ApplyPendingChanges()
        {
            if (updating || menuOpen || live == null || cancel != null) return;
            var session = live;
            var batch = session.TakeChanges();
            if (batch == null)
            {
                if (session.Warning != null) ShowTotals();
                return;
            }
            updating = true;
            try
            {
                var changes = await Task.Run(() => session.Read(batch));
                if (IsDisposed || session != live || changes.Count == 0) return;
                Entry selection = list.SelectedEntry;
                bool visible = changes.Exists(c =>
                    (c.Old != null && (c.Old.IsWithin(current) || current.IsWithin(c.Old))) ||
                    (c.Moved != null && (c.Moved.IsWithin(current) || current.IsWithin(c.Moved))) ||
                    (c.Fresh != null && c.Fresh.IsWithin(current)));
                long allocation = current.Allocated;
                var ancestors = new System.Collections.Generic.List<Entry>();
                for (Entry p = current; p != null; p = p.Parent) ancestors.Add(p);
                session.Apply(changes);
                // Stay in a moved folder. If it was removed, go to the nearest
                // surviving ancestor without clearing the filter.
                if (visible || current.Allocated != allocation)
                {
                    current = ancestors.Find(p => p.IsWithin(root));
                    UpdatePath();
                    RefreshRows(false, selection, true);
                }
                if (cancel == null) ShowTotals();
            }
            catch (OperationCanceledException) { }
            finally { updating = false; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refresh.Dispose();
                updater.Dispose();
                if (live != null) live.Dispose();
                live = null;
            }
            base.Dispose(disposing);
        }

        internal void Navigate(Entry folder)
        {
            if (folder.Parent == null) root = folder;
            current = folder;
            UpdatePath();
            if (filter.Text.Length > 0) filter.Clear();
            else RefreshRows();
        }

        void UpdatePath()
        {
            up.Enabled = home.Enabled = current.Parent != null;
            path.Text = current.FullPath + "     •     " + Bytes(current.Allocated) + " allocated     •     " + Bytes(current.Logical) + " logical";
        }

        void RefreshRows(bool sortBySize = false, Entry selection = null, bool liveUpdate = false)
        {
            if (current == null) return;
            string query = filter.Text;
            var matches = current.Children.FindAll(e => e.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            var top = liveUpdate && list.VirtualListSize > 0 ? list.TopItem : null;
            int topIndex = top == null ? -1 : top.Index;
            list.SetFolder(current, matches, sortBySize, logical.Checked, selection);
            if (topIndex >= 0 && topIndex < list.VirtualListSize)
                list.TopItem = list.Items[topIndex];
            map.SetEntries(matches, logical.Checked);
            map.Selected = list.SelectedEntry;
            reveal.Enabled = map.Selected != null;
        }
    }
}
