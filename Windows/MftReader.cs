using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace SpaceTree
{
    internal sealed class MftReader
    {
        public const int BatchSize = 4 * 1024 * 1024;
        const long RecordMask = 0x0000ffffffffffffL;
        readonly byte[] data = new byte[BatchSize];
        readonly Action<long, byte[], int> read;
        readonly int cluster, record;
        readonly long clusters, start, length;
        readonly Dictionary<long, Run> runs = new Dictionary<long, Run>();
        readonly Dictionary<long, List<Link>> children = new Dictionary<long, List<Link>>();
        readonly Dictionary<long, Node> extended = new Dictionary<long, Node>();
        long rootId, mftId, names;

        struct Run
        {
            public long Lcn, Count;
        }

        // Multiple FILE_NAME attributes can share a single DATA attribute,
        // including when the attributes reside in separate FILE records.
        sealed class Node
        {
            public long Id, Size, Allocation;
            public bool Present, Directory, Reparse, Counted;
        }

        struct Link
        {
            public Node File;
            public string Name;
        }

        static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException("Unsupported or inconsistent NTFS metadata");
        }

        static bool PowerOfTwo(int value)
        {
            return value > 0 && (value & (value - 1)) == 0;
        }

        public MftReader(byte[] info, Action<long, byte[], int> readVolume)
        {
            read = readVolume;
            clusters = BitConverter.ToInt64(info, 16);
            int sector = BitConverter.ToInt32(info, 40);
            cluster = BitConverter.ToInt32(info, 44);
            record = BitConverter.ToInt32(info, 48);
            length = BitConverter.ToInt64(info, 56);
            start = BitConverter.ToInt64(info, 64);
            Require(PowerOfTwo(sector) && sector >= 512 && PowerOfTwo(cluster) &&
                cluster >= sector && cluster <= BatchSize && PowerOfTwo(record) &&
                record >= 512 && record <= cluster && start > 0 && start < clusters &&
                length >= 16L * record && length % record == 0 && length / cluster <= clusters);
        }

        public Entry Scan(string root, Scanner progress, CancellationToken token)
        {
            checked
            {
                token.ThrowIfCancellationRequested();
                read(start * cluster, data, cluster);
                Parse(0, 0);
                Require(runs.ContainsKey(0) && runs[0].Lcn == start);
                long offset = 0;
                while (offset < length)
                {
                    Run run;
                    // Extension records in earlier extents can describe later extents.
                    Require(runs.TryGetValue(offset / cluster, out run));
                    long bytes = Math.Min(run.Count * cluster, length - offset);
                    for (long pos = 0; pos < bytes; )
                    {
                        token.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(bytes - pos, BatchSize);
                        int rounded = (count + cluster - 1) / cluster * cluster;
                        read(run.Lcn * cluster + pos, data, rounded);
                        for (int i = 0; i < count; i += record)
                        {
                            long index = (offset + i) / record;
                            if (index != 0) Parse(i, index);
                        }
                        pos += count;
                        offset += count;
                        progress.Items = names;
                        progress.Current = String.Format("Reading NTFS MFT  {0:P0}", (double)offset / length);
                    }
                }
                Require(rootId != 0);
                progress.Current = "Building folder tree";
                return Build(root, progress, token);
            }
        }

        int U16(int p) { return BitConverter.ToUInt16(data, p); }
        int I32(int p) { return BitConverter.ToInt32(data, p); }
        long I64(int p) { return BitConverter.ToInt64(data, p); }

        void Parse(int p, long index)
        {
            if (I32(p) == 0 || (U16(p + 22) & 1) == 0) return;
            Require(I32(p) == 0x454c4946); // FILE
            int usa = U16(p + 4), count = U16(p + 6);
            int first = U16(p + 20), used = I32(p + 24);
            Require(first >= 42 && first <= used - 4 && used <= record && used > 0 &&
                usa >= 42 && usa + 2 * count <= first && count == record / 512 + 1);
            // Restore the two bytes overwritten at each 512-byte stride. A
            // mismatched update sequence indicates a torn or stale record.
            for (int j = 1; j < count; j++)
            {
                int tail = p + j * 512 - 2;
                Require(U16(tail) == U16(p + usa));
                data[tail] = data[p + usa + 2 * j];
                data[tail + 1] = data[p + usa + 2 * j + 1];
            }

            long id = index | ((long)U16(p + 16) << 48);
            long owner = I64(p + 32);
            if (index == 0) mftId = id;
            if (index == 5) { rootId = id; return; }
            if (owner != 0) id = owner;
            if ((id & RecordMask) < 16 && id != mftId) return;
            Node node;
            if (!extended.TryGetValue(id, out node)) node = new Node { Id = id };
            if (owner != 0) extended[id] = node;
            else
            {
                node.Present = true;
                node.Directory = (U16(p + 22) & 2) != 0;
            }

            int end = p + used;
            for (int a = p + first; a <= end - 4; )
            {
                int type = I32(a);
                if (type == -1) return;
                Require(end - a >= 16);
                int size = I32(a + 4);
                bool resident = data[a + 8] == 0;
                Require(size >= (resident ? 24 : 64) && size <= end - a);
                int value = 0, len = 0;
                if (resident)
                {
                    value = U16(a + 20);
                    len = I32(a + 16);
                    Require(value >= 24 && len >= 0 && len <= size - value);
                    value += a;
                }
                if (type == 0x20) extended[id] = node; // ATTRIBUTE_LIST
                if (type == 0xc0) node.Reparse = true;
                if (type == 0x10 && resident && len >= 36)
                    node.Reparse |= (I32(value + 32) & (int)FileAttributes.ReparsePoint) != 0;
                if (type == 0x30 && id != mftId)
                {
                    Require(resident && len >= 66);
                    int chars = data[value + 64];
                    Require(chars > 0 && 66 + chars * 2 <= len);
                    if (data[value + 65] != 2) // omit DOS-only short names
                    {
                        long parent = I64(value);
                        List<Link> list;
                        if (!children.TryGetValue(parent, out list))
                            children[parent] = list = new List<Link>();
                        string name = Encoding.Unicode.GetString(data, value + 66, chars * 2);
                        Require(name != "." && name != ".." && name.IndexOf('\\') < 0 &&
                            name.IndexOf('/') < 0 && name.IndexOf('\0') < 0 && name.IndexOf(':') < 0);
                        list.Add(new Link { File = node, Name = name });
                        names++;
                    }
                }
                if (type == 0x80 && data[a + 9] == 0) // unnamed DATA
                {
                    if (id == mftId)
                    {
                        Require(!resident);
                        ReadRuns(a, size);
                    }
                    else if (resident) node.Size = len;
                    else if (I64(a + 16) == 0)
                    {
                        bool sparseOrCompressed = (U16(a + 12) & 0x80ff) != 0;
                        Require(!sparseOrCompressed || size >= 72);
                        node.Allocation = I64(a + (sparseOrCompressed ? 64 : 40));
                        node.Size = I64(a + 48);
                        Require(node.Allocation >= 0 && node.Size >= 0);
                    }
                }
                a += size;
            }
            throw new InvalidDataException("Missing NTFS attribute terminator");
        }

        void ReadRuns(int a, int size)
        {
            long vcn = I64(a + 16), lcn = 0;
            int pos = U16(a + 32);
            Require(pos >= 64 && vcn >= 0);
            while (pos < size && data[a + pos] != 0)
            {
                int header = data[a + pos++];
                int n = header & 15, d = header >> 4;
                Require(n > 0 && n <= 8 && d > 0 && d <= 8 && pos + n + d <= size);
                long count = 0;
                for (int i = 0; i < n; i++) count |= (long)data[a + pos++] << (8 * i);
                // The cluster displacement is a signed little-endian delta.
                long delta = (sbyte)data[a + pos + d - 1];
                for (int i = d - 2; i >= 0; i--) delta = (delta << 8) | data[a + pos + i];
                pos += d;
                lcn = checked(lcn + delta);
                Require(lcn > 0 && count > 0 && count <= clusters - lcn && !runs.ContainsKey(vcn));
                runs.Add(vcn, new Run { Lcn = lcn, Count = count });
                vcn = checked(vcn + count);
            }
            Require(pos < size && vcn - 1 == I64(a + 24));
        }

        Entry Build(string path, Scanner progress, CancellationToken token)
        {
            var root = new Entry(path, null, true);
            var folders = new List<KeyValuePair<long, Entry>>();
            folders.Add(new KeyValuePair<long, Entry>(rootId, root));
            long attached = 0;
            for (int i = 0; i < folders.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                List<Link> list;
                if (!children.TryGetValue(folders[i].Key, out list)) continue;
                var parent = folders[i].Value;
                foreach (Link link in list)
                {
                    token.ThrowIfCancellationRequested();
                    Node node = link.File;
                    if (!node.Present || node.Reparse || (node.Directory && node.Counted)) continue;
                    var entry = new Entry(link.Name, parent, node.Directory) { Id = node.Id };
                    parent.Children.Add(entry);
                    attached++;
                    if (node.Directory) folders.Add(new KeyValuePair<long, Entry>(node.Id, entry));
                    else
                    {
                        entry.Files = 1;
                        entry.Logical = node.Size;
                        if (node.Counted)
                        {
                            entry.Note = "Hard link · allocation counted elsewhere";
                            progress.Links++;
                        }
                        else entry.Allocated = node.Allocation;
                    }
                    node.Counted = true;
                }
                children.Remove(folders[i].Key);
            }
            progress.Skipped = names - attached;
            for (int i = folders.Count - 1; i >= 0; i--)
            {
                Entry folder = folders[i].Value;
                foreach (Entry item in folder.Children)
                {
                    token.ThrowIfCancellationRequested();
                    checked
                    {
                        folder.Files += item.Files;
                        folder.Logical += item.Logical;
                        folder.Allocated += item.Allocated;
                    }
                }
            }
            return root;
        }
    }
}
