using System;
using System.IO;
using System.Text;
using System.Threading;
using SpaceTree;

static class MftTests
{
    const long Sequence = 1L << 48;
    const int Cluster = 4096;
    static readonly byte[] volume = new byte[16 * Cluster];
    static readonly byte[] info = new byte[96];

    static void Set(byte[] b, int i, long value, int width = 4)
    {
        Array.Copy(BitConverter.GetBytes(value), 0, b, i, width);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static int Position(int index)
    {
        // Records 0-15 occupy clusters 9-12; records 16-23 precede
        // them on disk, exercising a negative runlist displacement.
        return index < 16 ? 9 * Cluster + index * 1024 : Cluster + (index - 16) * 1024;
    }

    static void Record(int index, int flags, Action<byte[], int> attributes, int owner = 0)
    {
        byte[] b = new byte[1024];
        Set(b, 0, 0x454c4946);
        Set(b, 4, 48, 2);
        Set(b, 6, 3, 2);
        Set(b, 16, 1, 2);
        Set(b, 20, 56, 2);
        Set(b, 22, flags, 2);
        Set(b, 24, 1024);
        if (owner != 0) Set(b, 32, Sequence + owner, 8);
        attributes(b, 56);
        Set(b, 48, 1234, 2);
        for (int i = 1; i <= 2; i++)
        {
            int tail = i * 512 - 2;
            Array.Copy(b, tail, b, 48 + 2 * i, 2);
            Set(b, tail, 1234, 2);
        }
        Array.Copy(b, 0, volume, Position(index), b.Length);
    }

    static int Name(byte[] b, int a, long parent, string name, int kind = 1)
    {
        int len = 66 + name.Length * 2;
        int size = (24 + len + 7) & ~7;
        Set(b, a, 0x30);
        Set(b, a + 4, size);
        Set(b, a + 16, len);
        Set(b, a + 20, 24, 2);
        Set(b, a + 24, parent, 8);
        b[a + 88] = (byte)name.Length;
        b[a + 89] = (byte)kind;
        Encoding.Unicode.GetBytes(name).CopyTo(b, a + 90);
        Set(b, a + size, -1);
        return a + size;
    }

    static Entry Scan(Scanner scanner, CancellationToken token)
    {
        return new MftReader(info, (offset, buffer, count) =>
            Array.Copy(volume, offset, buffer, 0, count)).Scan(@"X:\", scanner, token);
    }

    public static void Run()
    {
        Set(info, 16, 16, 8);
        Set(info, 40, 512);
        Set(info, 44, Cluster);
        Set(info, 48, 1024);
        Set(info, 56, 6 * Cluster, 8);
        Set(info, 64, 9, 8);
        Record(0, 1, (b, a) => {
            Set(b, a, 0x80);
            Set(b, a + 4, 72);
            b[a + 8] = 1;
            Set(b, a + 24, 5, 8);
            Set(b, a + 32, 64, 2);
            new byte[] { 0x11, 4, 9, 0x11, 2, 248, 0 }.CopyTo(b, a + 64);
            Set(b, a + 72, -1);
        });
        Record(5, 3, (b, a) => Set(b, a, -1));
        Record(16, 1, (b, a) => {
            a = Name(b, a, Sequence + 17, "資料");
            a = Name(b, a, Sequence + 17, "SHORT~1", 2);
            Set(b, a, 0x20);
            Set(b, a + 4, 24);
            Set(b, a + 20, 24, 2);
            a += 24;
            Set(b, a, 0x80);
            Set(b, a + 4, 72);
            b[a + 8] = 1;
            Set(b, a + 12, 0x8000, 2);
            Set(b, a + 40, 8192, 8);
            Set(b, a + 48, 7777, 8);
            Set(b, a + 64, 4096, 8);
            Set(b, a + 72, -1);
        });
        Record(17, 3, (b, a) => Name(b, a, Sequence + 5, "Folder"));
        Record(18, 1, (b, a) => Name(b, a, Sequence + 5, "alias"), 16);
        Record(19, 1, (b, a) => {
            a = Name(b, a, Sequence + 5, new string('z', 200));
            Set(b, a, 0x80);
            Set(b, a + 4, 32);
            Set(b, a + 16, 5);
            Set(b, a + 20, 24, 2);
            Set(b, a + 32, -1);
        });
        Record(20, 0, (b, a) => Name(b, a, Sequence + 5, "deleted"));
        Record(21, 1, (b, a) => Name(b, a, 2 * Sequence + 5, "stale"));
        Record(22, 3, (b, a) => {
            a = Name(b, a, Sequence + 5, "junction");
            Set(b, a, 0xc0);
            Set(b, a + 4, 24);
            Set(b, a + 20, 24, 2);
            Set(b, a + 24, -1);
        });
        var scanner = new Scanner();
        Entry root = Scan(scanner, CancellationToken.None);
        Check(root.Files == 3 && root.Allocated == 4096 && root.Logical == 15559, "MFT sizes");
        Check(scanner.Skipped == 2 && scanner.Links == 1 && root.Children.Count == 3, "MFT links");
        Check(root.Children.Find(e => e.Name == "Folder").Children[0].Name == "資料", "MFT hierarchy");
        Check(root.Children.Exists(e => e.Name == new string('z', 200)), "Update sequence restoration");
        Check(Scanner.IsDriveRoot(@"X:\") && !Scanner.IsDriveRoot(@"X:\folder"), "Drive routing");
        try
        {
            Scan(scanner, new CancellationToken(true));
            throw new Exception("MFT cancellation ignored");
        }
        catch (OperationCanceledException) { }
        volume[Position(16) + 510] ^= 1;
        try
        {
            Scan(scanner, CancellationToken.None);
            throw new Exception("Torn record accepted");
        }
        catch (InvalidDataException) { }
    }

    // Opt-in integration check on the volume containing the test executable.
    public static void Live()
    {
        string exe = typeof(MftTests).Assembly.Location;
        string drive = Path.GetPathRoot(exe);
        var scanner = new Scanner();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Entry item = scanner.TryScanVolume(drive, CancellationToken.None);
        var principal = new System.Security.Principal.WindowsPrincipal(
            System.Security.Principal.WindowsIdentity.GetCurrent());
        if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            Check(item == null && scanner.Method.Contains("admin"), "Expected raw access denial");
            Console.WriteLine("NTFS access denied, directory fallback selected");
            return;
        }
        Check(item != null, "Direct NTFS scan failed");
        Console.WriteLine("NTFS MFT: {0:N0} files in {1:N2}s", item.Files, clock.Elapsed.TotalSeconds);
        foreach (string part in exe.Substring(drive.Length).Split('\\'))
        {
            item = item.Children.Find(e => String.Equals(e.Name, part, StringComparison.OrdinalIgnoreCase));
            Check(item != null, "Test executable missing from MFT tree");
        }
        Check(item.Logical == new FileInfo(exe).Length, "Live MFT size");
    }
}
