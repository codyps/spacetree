using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Threading;
using System.Runtime.InteropServices;
using SpaceTree;

class Tests
{
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    static void RequestMenu(Control control, Point location)
    {
        var screen = control.PointToScreen(location);
        SendMessage(control.Handle, ExplorerMenu.ContextMessage, control.Handle,
            new IntPtr((screen.Y << 16) | (screen.X & 0xffff)));
    }

    static void ClickArrow(FileTree tree, int index, int depth)
    {
        Rectangle row = tree.Items[index].Bounds;
        tree.ToggleAt(new Point(10 + depth * 16, row.Top + row.Height / 2));
    }

    internal static T FindControl<T>(Control parent) where T : Control
    {
        if (parent is T) return (T)parent;
        return parent.Controls.Cast<Control>().Select(FindControl<T>).FirstOrDefault(c => c != null);
    }

    static void TestElevation()
    {
        using (var window = new MainWindow(false, new[] { "--source", @"D:\", "--logical" }))
        {
            var source = FindControl<ComboBox>(window);
            var toolbar = source.Parent;
            var button = toolbar.Controls.OfType<Button>().Single(b => b.Text == "Run as admin");
            window.Size = window.MinimumSize;
            window.PerformLayout();
            toolbar.PerformLayout();
            Check(button.Right <= toolbar.Width && button.Bottom <= toolbar.Height, "Admin button fits toolbar");
            window.RelaunchAsAdmin(info => {
                Check(info.UseShellExecute && info.Verb == "runas" &&
                    info.FileName == Application.ExecutablePath, "Use Windows elevation for this executable");
                Check(info.Arguments == "--source \"D:\\\\\" --logical", "Preserve drive root and logical mode");
                throw new System.ComponentModel.Win32Exception(1223);
            });
            Check(!window.IsDisposed && source.Text == @"D:\", "Cancelled UAC keeps window");
            source.Text = @"D:\My Files\資料";
            window.RelaunchAsAdmin(info => {
                Check(info.Arguments == "--source \"D:\\My Files\\資料\" --logical", "Quote folder paths");
                return null;
            });
            Check(!window.IsDisposed, "Failed launch keeps window");
            window.RelaunchAsAdmin(info => System.Diagnostics.Process.GetCurrentProcess());
            Check(window.IsDisposed, "Successful launch closes old window");
        }
        using (var window = new MainWindow(true, new[] { "--source", @"D:\My Files\資料", "--logical" }))
        {
            var source = FindControl<ComboBox>(window);
            Check(source.Text == @"D:\My Files\資料" && FindControl<CheckBox>(window).Checked, "Restore settings");
            Check(window.Text.Contains("Administrator") &&
                !source.Parent.Controls.OfType<Button>().Any(b => b.Text == "Run as admin"), "Already elevated");
        }
    }

    static void TestWindow(Entry root)
    {
        using (var window = new MainWindow())
        {
            window.CreateControl();
            window.Navigate(root);
            var list = FindControl<ListView>(window);
            Check(list.Handle != IntPtr.Zero, "Native list handle");
            var map = FindControl<Treemap>(window);
            Check(list.VirtualListSize == 2 && list.Items[0].Text == "alias", "Sorted list");
            using (var bitmap = new Bitmap(map.Width, map.Height))
            {
                map.DrawToBitmap(bitmap, map.ClientRectangle);
                Check(bitmap.GetPixel(20, 100).ToArgb() != map.BackColor.ToArgb(), "Treemap rendering");
            }
            map.Activate(root.Children.Find(e => e.Name == "alias"), false);
            Check(list.SelectedIndices.Count == 1, "Linked selection");
            var folder = root.Children.Find(e => e.Name == "資料");
            var last = folder.Children.Find(e => e.Name == "699");
            map.Activate(last, false);
            Check(((FileTree)list).SelectedEntry == last && list.SelectedIndices[0] > 100 &&
                list.ClientRectangle.Contains(list.Items[list.SelectedIndices[0]].Bounds.Location),
                "Scroll to selected descendant");
            map.Activate(root.Children.Find(e => e.Name == "資料"), true);
            Check(list.VirtualListSize == 701, "Drill down");
            FindControl<TextBox>(window).Text = "DATA";
            Check(list.VirtualListSize == 1 && list.Items[0].Text == "data.bin", "Filter");
        }
    }

    static Entry Add(Entry parent, string name, long allocated, long logical, bool directory = false)
    {
        var item = new Entry(name, parent, directory) { Allocated = allocated, Logical = logical };
        parent.Children.Add(item);
        return item;
    }

    static void TestRecursiveMap()
    {
        var root = new Entry("Root", null, true);
        var folder = Add(root, "Projects", 100, 100, true);
        var nested = Add(folder, "Archive", 80, 80, true);
        var file = Add(nested, "video.mov", 60, 0);
        var other = Add(nested, "photos.zip", 20, 80);
        Add(folder, "notes.pdf", 20, 20);
        using (var window = new MainWindow())
        {
            window.CreateControl();
            window.Navigate(root);
            var list = FindControl<ListView>(window);
            Check(list.Handle != IntPtr.Zero, "List handle");
            var map = FindControl<Treemap>(window);
            using (var bitmap = new Bitmap(map.Width, map.Height))
            {
                map.DrawToBitmap(bitmap, map.ClientRectangle);
                var point = new Point(map.Width / 4, map.Height / 2);
                Check(map.Hit(new Point(12, 5)) == folder, "Top-level header");
                Check(map.Hit(new Point(12, map.Font.Height + 6)) == nested, "Nested header");
                Check(map.Hit(point) == file, "Grandchild file tile");
                Check(map.Hit(new Point(map.Width * 9 / 10, point.Y)) == folder.Children[1], "Sibling file");
                Entry target = null;
                window.ShowItemMenu = (item, screen) => target = item;
                RequestMenu(map, point);
                Check(target == file && map.Selected == file, "Grid menu targets nested file");
                RequestMenu(map, new Point(12, map.Font.Height + 6));
                Check(target == nested && map.Selected == nested, "Grid menu targets folder header");
                RequestMenu(list, new Point(50, list.Items[0].Bounds.Top + 5));
                Check(target == folder && map.Selected == folder, "Tree menu targets clicked folder");
                RequestMenu(list, new Point(400, list.Items[2].Bounds.Top + 5));
                Check(target == file && map.Selected == file, "Tree menu targets file from size column");
                target = null;
                RequestMenu(list, new Point(50, list.Height - 3));
                Check(target == null, "Blank space has no item menu");
                map.Activate(map.Hit(point), false);
                var tree = (FileTree)list;
                Check(map.Selected == file && tree.SelectedEntry == file && tree.VirtualListSize == 5 &&
                    tree.Items[tree.SelectedIndices[0]].Text == file.Name, "Expand ancestors and select exact file");
                Check(tree.Items[0].Text == folder.Name && tree.Items[1].Text == nested.Name &&
                    tree.Items[4].Text == "notes.pdf", "Keep sibling groups together");
                ClickArrow(tree, 1, 1);
                Check(tree.VirtualListSize == 3 && tree.SelectedEntry == nested && map.Selected == nested,
                    "Collapse selects folder");
                ClickArrow(tree, 0, 0);
                Check(tree.VirtualListSize == 1, "Collapse top level");
                ClickArrow(tree, 0, 0);
                Check(tree.VirtualListSize == 3, "Expand top level");
                map.Activate(other, false);
                Check(tree.SelectedEntry == other && tree.VirtualListSize == 5, "Reopen collapsed path");
                Check(map.Hit(point) == file, "Grid stays zoomed out");
                FindControl<CheckBox>(window).Checked = true;
                map.DrawToBitmap(bitmap, map.ClientRectangle);
                Check(map.Hit(point) == other && map.Selected == null, "Logical weights at every level");
                map.Activate(nested, true);
                Check(list.VirtualListSize == 2 && list.Items[0].Text == other.Name, "Nested drill down");
            }
        }
    }

    static void TestDenseMap()
    {
        var root = new Entry("Root", null, true);
        var folder = Add(root, "Folder", 20000, 20000, true);
        var large = Add(folder, "Large", 10000, 10000);
        for (int i = 0; i < 10000; i++) Add(folder, i.ToString(), 1, 1);
        using (var map = new Treemap())
        using (var bitmap = new Bitmap(600, 400))
        {
            map.Size = new Size(200, 100);
            map.SetEntries(root.Children, false);
            map.DrawToBitmap(bitmap, map.ClientRectangle);
            Check(map.Hit(new Point(50, 60)) == large, "Large nested file");
            Check(map.Hit(new Point(150, 60)) == folder, "Aggregate belongs to folder");
            map.Size = bitmap.Size;
            map.DrawToBitmap(bitmap, map.ClientRectangle);
            Check(map.Hit(new Point(150, 60)) == large, "Resize rebuilds tile bounds");
        }
    }

    static void TestLabelRendering()
    {
        var root = new Entry("Root", null, true);
        Add(root, "Projects & Works.pdf", 123456789, 123456789);
        using (var map = new Treemap())
        using (var bitmap = new Bitmap(260, 100))
        {
            map.Size = bitmap.Size;
            map.SetEntries(root.Children, false);
            map.DrawToBitmap(bitmap, map.ClientRectangle);
            Color fill = bitmap.GetPixel(2, 2);
            int bright = 0;
            for (int y = 3; y < 85; y++)
            for (int x = 4; x < 250; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                // White glyphs blended over a solid tile should only lighten it.
                Check(pixel.R >= fill.R && pixel.G >= fill.G && pixel.B >= fill.B, "Dark text fringe");
                if (pixel.R > 200) bright++;
            }
            Check(bright > 10, "Name and size rendered");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool CreateHardLink(string link, string target, IntPtr reserved);

    internal static bool CreateHardLink(string link, string target)
    {
        return CreateHardLink(link, target, IntPtr.Zero);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    [STAThread]
    static void Main(string[] args)
    {
        Update.LoadVerifier();
        UpdateTests.Run();
        TestElevation();
        MftTests.Run();
        TestRecursiveMap();
        TestDenseMap();
        TestLabelRendering();
        if (args.Contains("--live")) MftTests.Live();
        string path = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
        try
        {
            string sub = Directory.CreateDirectory(Path.Combine(path, "資料")).FullName;
            string file = Path.Combine(sub, "data.bin");
            File.WriteAllBytes(file, new byte[65536]);
            using (var menu = new ExplorerMenu(file, false))
                Check(menu.Count > 0, "Shell supplies native file commands");
            using (var menu = new ExplorerMenu(sub, true))
                Check(menu.Count > 0, "Shell supplies native folder commands");
            Check(CreateHardLink(Path.Combine(path, "alias"), file, IntPtr.Zero), "Create hard link");
            for (int i = 0; i < 700; i++)
                File.WriteAllText(Path.Combine(sub, i.ToString()), "");
            var scanner = new Scanner();
            Entry root = scanner.Scan(path, CancellationToken.None);
            Check(root.Files == 702 && scanner.Items == 703 && scanner.Skipped == 0, "Directory batches");
            Check(root.Logical == 131072 && root.Allocated == 65536 && scanner.Links == 1, "Hard link totals");
            Check(root.Children.Find(e => e.Name == "資料").Files == 701, "Unicode path");
            try
            {
                new Scanner().Scan(path, new CancellationToken(true));
                throw new Exception("Cancellation ignored");
            }
            catch (OperationCanceledException) { }
            TestWindow(root);
            string deep = @"\\?\" + path;
            for (int i = 0; i < 6; i++)
                deep = Directory.CreateDirectory(Path.Combine(deep, new string('a', 50))).FullName;
            File.WriteAllText(Path.Combine(deep, "test.txt"), "hello");
            Entry nested = scanner.Scan(path, CancellationToken.None);
            Check(nested.Logical == 131077 && scanner.Skipped == 0, "Long paths and nested totals");
            Check(scanner.Scan(deep.Substring(4), CancellationToken.None).Logical == 5, "Long scan root");
            try
            {
                scanner.Scan(Path.Combine(path, "missing"), CancellationToken.None);
                throw new Exception("Missing root silently accepted");
            }
            catch (IOException) { }
            LiveTests.Run(path);
            Console.WriteLine("SpaceTree tests passed");
        }
        finally { Directory.Delete(@"\\?\" + path, true); }
    }
}
