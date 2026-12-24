using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace SpaceTree
{
    internal sealed class Entry
    {
        public string Name;
        public Entry Parent;
        public long Id;
        public readonly List<Entry> Children;
        public long Allocated, Logical, Files;
        public string Note;

        public Entry(string name, Entry parent, bool directory)
        {
            Name = name;
            Parent = parent;
            if (directory) Children = new List<Entry>();
        }

        public string FullPath
        {
            get { return Parent == null ? Name : Path.Combine(Parent.FullPath, Name); }
        }

        public void Adjust(long files, long logical, long allocated)
        {
            for (Entry p = this; p != null; p = p.Parent)
            {
                p.Files += files;
                p.Logical += logical;
                p.Allocated += allocated;
            }
        }

        public bool IsWithin(Entry folder)
        {
            for (Entry p = this; p != null; p = p.Parent)
                if (p == folder) return true;
            return false;
        }
    }

    internal sealed class Scanner
    {
        const int BufferSize = 64 * 1024;
        const int FileIdBothDirectoryInfo = 10;
        const int NoMoreFiles = 18;
        const uint ListDirectory = 1;
        const uint BackupSemantics = 0x02000000;
        const uint OpenReparsePoint = 0x00200000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int information,
            IntPtr buffer, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, [Out] uint[] info);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        static extern bool ReadStandardInfo(SafeFileHandle handle, int information, [Out] long[] info, int size);

        // Read only the changed name. Sharing delete access lets Explorer finish
        // a move even if it overlaps this metadata read.
        internal static Entry ReadEntry(string path, Entry parent)
        {
            using (var handle = CreateFile(ExtendedPath(path), 0, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2 || error == 3 || error == 303) return null;
                    throw new Win32Exception(error);
                }
                var info = new uint[13]; // BY_HANDLE_FILE_INFORMATION
                if (!GetFileInformationByHandle(handle, info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var attributes = (FileAttributes)info[0];
                if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
                var item = new Entry(Path.GetFileName(path), parent, (attributes & FileAttributes.Directory) != 0);
                item.Id = ((long)info[11] << 32) | info[12];
                if (item.Children == null)
                {
                    var standard = new long[3]; // FILE_STANDARD_INFO
                    if (!ReadStandardInfo(handle, 1, standard, 24)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    item.Files = 1;
                    item.Allocated = standard[0];
                    item.Logical = standard[1];
                }
                return item;
            }
        }

        readonly HashSet<long> fileIds = new HashSet<long>();
        public long Items, Skipped, Links;
        public volatile string Current;
        public volatile string Method;

        internal static bool IsDriveRoot(string path)
        {
            return path.Length == 3 && path[1] == ':' && path[2] == '\\' && Char.IsLetter(path[0]);
        }

        static string FallbackReason(Exception ex)
        {
            var native = ex as Win32Exception;
            if (ex is UnauthorizedAccessException || (native != null && native.NativeErrorCode == 5))
                return "Folders (MFT needs admin)";
            if (native != null || ex is IOException || ex is InvalidDataException || ex is OverflowException)
                return "Folders (MFT unavailable)";
            return null;
        }

        internal Entry TryScanVolume(string rootPath, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsDriveRoot(rootPath)) return null;
            try
            {
                var drive = new DriveInfo(rootPath);
                if ((drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) ||
                    drive.DriveFormat != "NTFS") return null;
                Method = "NTFS MFT";
                return NtfsVolume.Scan(rootPath, this, token);
            }
            catch (Exception ex)
            {
                string reason = FallbackReason(ex);
                if (reason == null) throw;
                token.ThrowIfCancellationRequested();
                Method = reason;
                Items = Skipped = Links = 0;
                return null;
            }
        }

        public Entry Scan(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Items = Skipped = Links = 0;
            Current = path;
            Method = "Folders";
            string rootPath = Path.GetFullPath(path);
            if ((File.GetAttributes(ExtendedPath(rootPath)) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Choose the target folder directly instead of a reparse point.");
            Entry volume = TryScanVolume(rootPath, token);
            if (volume != null) return volume;
            var root = new Entry(rootPath, null, true);
            var pending = new Stack<Entry>();
            pending.Push(root);
            IntPtr buffer = Marshal.AllocHGlobal(BufferSize);
            try
            {
                while (pending.Count != 0)
                {
                    token.ThrowIfCancellationRequested();
                    Entry folder = pending.Pop();
                    string folderPath = folder.FullPath;
                    Current = folderPath;
                    try { ReadFolder(folder, folderPath, pending, buffer, token); }
                    catch (Win32Exception ex)
                    {
                        if (folder == root) throw;
                        folder.Note = ex.Message;
                        Interlocked.Increment(ref Skipped);
                    }
                    for (Entry p = folder.Parent; p != null; p = p.Parent)
                    {
                        p.Allocated += folder.Allocated;
                        p.Logical += folder.Logical;
                        p.Files += folder.Files;
                    }
                }
                return root;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                fileIds.Clear();
            }
        }

        static string ExtendedPath(string path)
        {
            if (path.StartsWith(@"\\?\")) return path;
            return path.StartsWith(@"\\") ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
        }

        void ReadFolder(Entry folder, string path, Stack<Entry> pending, IntPtr buffer, CancellationToken token)
        {
            using (var handle = CreateFile(ExtendedPath(path), ListDirectory, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                while (GetFileInformationByHandleEx(handle, FileIdBothDirectoryInfo, buffer, BufferSize))
                {
                    token.ThrowIfCancellationRequested();
                    // FILE_ID_BOTH_DIR_INFO has a variable-length UTF-16 name and
                    // an offset to the next record. The last offset is zero.
                    IntPtr record = buffer;
                    while (true)
                    {
                        int length = Marshal.ReadInt32(record, 60);
                        string name = Marshal.PtrToStringUni(IntPtr.Add(record, 104), length / 2);
                        if (name != "." && name != "..")
                            AddEntry(folder, pending, record, name);
                        int next = Marshal.ReadInt32(record);
                        if (next == 0) break;
                        record = IntPtr.Add(record, next);
                    }
                }
                int error = Marshal.GetLastWin32Error();
                if (error != NoMoreFiles) throw new Win32Exception(error);
            }
        }

        void AddEntry(Entry folder, Stack<Entry> pending, IntPtr record, string name)
        {
            Interlocked.Increment(ref Items);
            var attributes = (FileAttributes)Marshal.ReadInt32(record, 56);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                Interlocked.Increment(ref Skipped);
                return;
            }
            bool directory = (attributes & FileAttributes.Directory) != 0;
            var item = new Entry(name, folder, directory);
            item.Id = Marshal.ReadInt64(record, 96);
            folder.Children.Add(item);
            if (directory)
            {
                pending.Push(item);
                return;
            }

            item.Files = 1;
            folder.Files++;
            item.Logical = Marshal.ReadInt64(record, 40);
            folder.Logical += item.Logical;
            // Mount points are skipped, so file IDs belong to one volume.
            long id = item.Id;
            if (id != 0 && id != -1 && !fileIds.Add(id))
            {
                item.Note = "Hard link · allocation counted elsewhere";
                Interlocked.Increment(ref Links);
                return;
            }
            item.Allocated = Marshal.ReadInt64(record, 48);
            folder.Allocated += item.Allocated;
        }
    }
}
