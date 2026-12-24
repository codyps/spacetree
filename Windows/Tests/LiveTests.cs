using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using SpaceTree;

static class LiveTests
{
    static void WaitFor(MainWindow window, Func<bool> ready, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            if (elapsed.ElapsedMilliseconds > 8000) throw new Exception("Live update timeout: " + description);
            Application.DoEvents();
            if (window.IsDisposed) throw new Exception("Window closed during live update");
            Thread.Sleep(25);
        }
    }

    public static void Run(string temp)
    {
        string path = Directory.CreateDirectory(Path.Combine(temp, "Watched")).FullName;
        string a = Directory.CreateDirectory(Path.Combine(path, "A")).FullName;
        string b = Directory.CreateDirectory(Path.Combine(path, "B")).FullName;
        string sub = Directory.CreateDirectory(Path.Combine(a, "Sub")).FullName;
        string file = Path.Combine(sub, "File.bin");
        File.WriteAllBytes(file, new byte[8192]);
        string alias = Path.Combine(b, "Link.bin");
        if (!Tests.CreateHardLink(alias, file)) throw new Exception("Create watched hard link");
        var scanner = new Scanner();
        Entry root = scanner.Scan(path, CancellationToken.None);
        Entry left = root.Children.Single(e => e.Name == "A");
        Entry right = root.Children.Single(e => e.Name == "B");
        Entry branch = left.Children.Single();
        using (var window = new MainWindow())
        {
            if (window.Handle == IntPtr.Zero) throw new Exception("Window creation");
            var tree = Tests.FindControl<FileTree>(window);
            var map = Tests.FindControl<Treemap>(window);
            if (tree.Handle == IntPtr.Zero) throw new Exception("Tree creation");
            var live = new LiveChanges(root, CancellationToken.None);
            window.InstallScan(root, scanner, live);
            string owner = left.Allocated == 0 ? alias : file;
            string remaining = owner == alias ? file : alias;
            File.Delete(owner);
            WaitFor(window, () => root.Files == 1 && root.Allocated == 8192 && live.Links == 0, "link accounting");

            string destination = Path.Combine(a, "Moved.bin");
            File.Move(remaining, destination);
            WaitFor(window, () => left.Children.Any(e => e.Name == "Moved.bin") &&
                right.Files == 0 && root.Files == 1 && left.Allocated == 8192, "file move");
            var selected = left.Children.Single(e => e.Name == "Moved.bin");
            tree.RevealEntry(selected);
            File.Move(destination, file);
            WaitFor(window, () => branch.Files == 1 && left.Children.Count == 1, "file moved into subfolder");
            if (tree.SelectedEntry != selected || map.Selected != selected || selected.Parent != branch)
                throw new Exception("Selection did not follow move");
            window.Navigate(branch);
            string moved = Path.Combine(b, "Renamed");
            Directory.Move(sub, moved);
            WaitFor(window, () => branch.Parent == right && branch.Name == "Renamed" &&
                left.Files == 0 && right.Files == 1 && tree.VirtualListSize == 1, "folder move preserves view");
            File.Delete(Path.Combine(moved, "File.bin"));
            WaitFor(window, () => root.Files == 0 && root.Allocated == 0 && tree.VirtualListSize == 0, "delete file");
            Directory.Delete(moved);
            WaitFor(window, () => right.Children.Count == 0, "remove open directory");
            string outside = Directory.CreateDirectory(Path.Combine(temp, "Outside")).FullName;
            File.WriteAllBytes(Path.Combine(outside, "New.bin"), new byte[12345]);
            Directory.Move(outside, moved);
            WaitFor(window, () => root.Logical == 12345 && tree.VirtualListSize == 1 &&
                tree.Items[0].Text == "Renamed", "incoming folder and surviving parent");
            using (var bitmap = new System.Drawing.Bitmap(map.Width, map.Height))
            {
                map.DrawToBitmap(bitmap, map.ClientRectangle);
                var hit = map.Hit(new System.Drawing.Point(map.Width / 2, map.Height / 2));
                if (hit == null || hit.Name != "New.bin") throw new Exception("Stale treemap");
            }
            Directory.Move(moved, outside);
            WaitFor(window, () => tree.VirtualListSize == 0 && root.Files == 0 && root.Logical == 0, "outgoing folder");
            for (int i = 0; i < 100; i++)
                File.WriteAllBytes(Path.Combine(outside, i.ToString()), new byte[100]);
            Directory.Move(outside, moved);
            WaitFor(window, () => root.Files == 101 && root.Logical == 22345, "incoming populated directory");
            Directory.Delete(moved, true);
            WaitFor(window, () => tree.VirtualListSize == 0 && root.Files == 0 && root.Allocated == 0,
                "recursive removal");
            if (live.Warning != null) throw new Exception(live.Warning);
        }
    }
}
