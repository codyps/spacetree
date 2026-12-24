using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SpaceTree
{
    // Raw volume reads have sector alignment requirements, even without
    // FILE_FLAG_NO_BUFFERING. Keep one aligned native buffer for the scan.
    internal static class NtfsVolume
    {
        const uint GenericRead = 0x80000000;
        const uint GetNtfsVolumeData = 0x90064;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input,
            int inputSize, [Out] byte[] output, int size, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFilePointerEx(SafeFileHandle handle, long position, IntPtr result, int origin);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, int size, out int read, IntPtr overlapped);

        public static Entry Scan(string root, Scanner progress, CancellationToken token)
        {
            using (var handle = CreateFile(@"\\.\" + root.Substring(0, 2), GenericRead,
                FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var info = new byte[96]; // NTFS_VOLUME_DATA_BUFFER
                int length;
                if (!DeviceIoControl(handle, GetNtfsVolumeData, IntPtr.Zero, 0, info, info.Length,
                    out length, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (length < info.Length) throw new InvalidDataException("Incomplete NTFS geometry");

                IntPtr memory = Marshal.AllocHGlobal(MftReader.BatchSize + 65535);
                try
                {
                    var aligned = new IntPtr((memory.ToInt64() + 65535) & ~65535L);
                    var reader = new MftReader(info, (position, buffer, count) => {
                        int actual;
                        if (!SetFilePointerEx(handle, position, IntPtr.Zero, 0) ||
                            !ReadFile(handle, aligned, count, out actual, IntPtr.Zero))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        if (actual != count) throw new EndOfStreamException();
                        Marshal.Copy(aligned, buffer, 0, count);
                    });
                    return reader.Scan(root, progress, token);
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
        }
    }
}
