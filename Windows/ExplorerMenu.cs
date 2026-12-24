using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SpaceTree
{
    // Host Explorer's classic shortcut menu on the UI's STA thread.
    internal sealed class ExplorerMenu : NativeWindow, IDisposable
    {
        internal const int ContextMessage = 0x7b; // WM_CONTEXTMENU

        const int FirstCommand = 1;
        const uint ExtendedVerbs = 0x100;
        const uint ReturnCommand = 0x100, RightButton = 2;
        const uint Unicode = 0x4000, PointInvoke = 0x20000000;
        const int InitMenuPopup = 0x117, DrawItem = 0x2b, MeasureItem = 0x2c, MenuChar = 0x120;

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid,
                [MarshalAs(UnmanagedType.Interface)] out IContextMenu menu);
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr menu, int index, int first, int last, uint flags);
            void InvokeCommand(ref InvokeInfo info);
            void GetCommandString();
        }

        // COM interfaces include the inherited slots before HandleMenuMsg.
        [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu2
        {
            void QueryContextMenu();
            void InvokeCommand();
            void GetCommandString();
            [PreserveSig] int HandleMenuMsg(int message, IntPtr wParam, IntPtr lParam);
        }

        [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IContextMenu3
        {
            void QueryContextMenu();
            void InvokeCommand();
            void GetCommandString();
            void HandleMenuMsg();
            [PreserveSig] int HandleMenuMsg2(int message, IntPtr wParam, IntPtr lParam, out IntPtr result);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct InvokeInfo
        {
            public int Size;
            public uint Mask;
            public IntPtr Owner, Verb, Parameters, Directory;
            public int Show, HotKey;
            public IntPtr Icon, Title, VerbW, ParametersW, DirectoryW, TitleW;
            public Point Location;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")]
        static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll")]
        static extern int GetMenuItemCount(IntPtr menu);
        [DllImport("user32.dll")]
        static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

        IShellItem item;
        IContextMenu commands;
        IntPtr popup;

        internal int Count { get { return GetMenuItemCount(popup); } }

        public ExplorerMenu(string path, bool extended)
        {
            try
            {
                var shellItem = typeof(IShellItem).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref shellItem, out item);
                var uiObject = new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"); // BHID_SFUIObject
                var contextMenu = typeof(IContextMenu).GUID;
                item.BindToHandler(IntPtr.Zero, ref uiObject, ref contextMenu, out commands);
                popup = CreatePopupMenu();
                if (popup == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                Marshal.ThrowExceptionForHR(commands.QueryContextMenu(popup, 0, FirstCommand, 0x7fff,
                    extended ? ExtendedVerbs : 0));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool Show(IntPtr owner, Point location)
        {
            int id;
            AssignHandle(owner);
            try
            {
                id = TrackPopupMenuEx(popup, ReturnCommand | RightButton, location.X, location.Y, owner, IntPtr.Zero);
            }
            finally { ReleaseHandle(); }
            if (id == 0) return false;

            // The shell expects the zero-based offset from QueryContextMenu.
            var verb = new IntPtr(id - FirstCommand);
            var info = new InvokeInfo {
                Size = Marshal.SizeOf(typeof(InvokeInfo)), Mask = Unicode | PointInvoke,
                Owner = owner, Verb = verb, VerbW = verb, Show = 1, Location = location
            };
            commands.InvokeCommand(ref info);
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            // Extensions populate submenus on demand and may draw their own items.
            if (m.Msg == InitMenuPopup || m.Msg == MenuChar ||
                ((m.Msg == DrawItem || m.Msg == MeasureItem) && m.WParam == IntPtr.Zero))
            {
                var v3 = commands as IContextMenu3;
                IntPtr result;
                if (v3 != null && v3.HandleMenuMsg2(m.Msg, m.WParam, m.LParam, out result) == 0)
                {
                    m.Result = result;
                    return;
                }
                var v2 = commands as IContextMenu2;
                if (v3 == null && v2 != null && m.Msg != MenuChar &&
                    v2.HandleMenuMsg(m.Msg, m.WParam, m.LParam) == 0)
                {
                    m.Result = m.Msg == InitMenuPopup ? IntPtr.Zero : new IntPtr(1);
                    return;
                }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (popup != IntPtr.Zero) DestroyMenu(popup);
            if (commands != null) Marshal.ReleaseComObject(commands);
            if (item != null) Marshal.ReleaseComObject(item);
            popup = IntPtr.Zero;
            commands = null;
            item = null;
        }
    }
}
