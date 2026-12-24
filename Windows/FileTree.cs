using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SpaceTree
{
    // Keep the native virtual list and its columns. Only expanded branches
    // contribute rows, and sorting is local to each sibling group.
    internal sealed class FileTree : ListView
    {
        readonly List<Entry> rows = new List<Entry>();
        readonly HashSet<Entry> expanded = new HashSet<Entry>();
        Entry folder;
        List<Entry> roots = new List<Entry>();
        int column = 1;
        bool descending = true;
        public Action<Entry, Point> MenuRequested;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == ExplorerMenu.ContextMessage && MenuRequested != null && m.WParam == Handle)
            {
                bool keyboard = m.LParam == new IntPtr(-1);
                var screen = new Point(unchecked((int)m.LParam.ToInt64()));
                var point = PointToClient(screen);
                var row = keyboard ? FocusedItem : GetItemAt(point.X, point.Y);
                if (row == null) return;
                if (keyboard) screen = PointToScreen(new Point(24, row.Bounds.Bottom));
                MenuRequested(rows[row.Index], screen);
                return;
            }
            base.WndProc(ref m);
        }

        public FileTree()
        {
            Dock = DockStyle.Fill;
            View = View.Details;
            FullRowSelect = true;
            MultiSelect = false;
            HideSelection = false;
            VirtualMode = true;
            BorderStyle = BorderStyle.None;
            DoubleBuffered = OwnerDraw = true;
            Columns.Add("Name", 360);
            Columns.Add("Allocated", 140, HorizontalAlignment.Right);
            Columns.Add("Logical size", 140, HorizontalAlignment.Right);
            Columns.Add("Files", 105, HorizontalAlignment.Right);
            Columns.Add("Type / status", 280);
            DrawColumnHeader += (s, e) => e.DrawDefault = true;
            DrawSubItem += DrawCell;
            RetrieveVirtualItem += (s, e) => {
                Entry item = rows[e.ItemIndex];
                e.Item = new ListViewItem(new[] { item.Name, MainWindow.Bytes(item.Allocated),
                    MainWindow.Bytes(item.Logical), item.Files.ToString("N0"), Description(item) });
            };
            ColumnClick += (s, e) => {
                descending = column == e.Column ? !descending : e.Column > 0 && e.Column < 4;
                column = e.Column;
                Rebuild(SelectedEntry);
            };
        }

        static string Description(Entry item)
        {
            return item.Note ?? (item.Children == null ? "File" : "Folder");
        }

        public Entry SelectedEntry
        {
            get { return SelectedIndices.Count == 0 ? null : rows[SelectedIndices[0]]; }
        }

        public void SetFolder(Entry parent, List<Entry> matches, bool sortBySize, bool logical, Entry selection)
        {
            if (folder != parent) expanded.Clear();
            else expanded.RemoveWhere(item => !item.IsWithin(parent));
            folder = parent;
            roots = matches;
            if (selection != null && selection.IsWithin(parent))
            {
                for (Entry p = selection.Parent; p != null && p != parent; p = p.Parent)
                    expanded.Add(p);
            }
            if (sortBySize)
            {
                column = logical ? 2 : 1;
                descending = true;
            }
            Rebuild(selection);
        }

        int Compare(Entry a, Entry b)
        {
            int order;
            switch (column)
            {
                case 1: order = a.Allocated.CompareTo(b.Allocated); break;
                case 2: order = a.Logical.CompareTo(b.Logical); break;
                case 3: order = a.Files.CompareTo(b.Files); break;
                case 4: order = String.Compare(Description(a), Description(b), StringComparison.OrdinalIgnoreCase); break;
                default: order = String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); break;
            }
            return descending ? -order : order;
        }

        void Rebuild(Entry selection)
        {
            BeginUpdate();
            try
            {
                SelectedIndices.Clear();
                VirtualListSize = 0;
                rows.Clear();
                var pending = new Stack<Entry>();
                PushSorted(pending, roots);
                while (pending.Count > 0)
                {
                    Entry item = pending.Pop();
                    rows.Add(item);
                    if (expanded.Contains(item)) PushSorted(pending, item.Children);
                }
                VirtualListSize = rows.Count;
                if (selection != null) SelectRow(rows.IndexOf(selection));
            }
            finally { EndUpdate(); }
            Invalidate();
        }

        void PushSorted(Stack<Entry> pending, List<Entry> children)
        {
            var ordered = children.ToArray();
            Array.Sort(ordered, Compare);
            for (int i = ordered.Length - 1; i >= 0; i--) pending.Push(ordered[i]);
        }

        void SelectRow(int index)
        {
            if (index < 0) return;
            SelectedIndices.Clear();
            var row = Items[index];
            row.Selected = true;
            row.Focused = true;
            EnsureVisible(index);
        }

        public void RevealEntry(Entry item)
        {
            bool changed = false;
            for (Entry p = item.Parent; p != null && p != folder; p = p.Parent)
                changed |= expanded.Add(p);
            if (changed) Rebuild(item);
            else SelectRow(rows.IndexOf(item));
        }

        static bool Expandable(Entry item)
        {
            return item.Children != null && item.Children.Count > 0;
        }

        void Toggle(Entry item)
        {
            if (!Expandable(item)) return;
            if (!expanded.Remove(item)) expanded.Add(item);
            Rebuild(item);
        }

        int Indent(Entry item)
        {
            int depth = 0;
            for (Entry p = item.Parent; p != null && p != folder; p = p.Parent) depth++;
            return Math.Min(depth * 16, Math.Max(0, Columns[0].Width - 88));
        }

        void DrawCell(object sender, DrawListViewSubItemEventArgs e)
        {
            if (e.ColumnIndex != 0) { e.DrawDefault = true; return; }
            Entry item = rows[e.ItemIndex];
            bool selected = SelectedIndices.Contains(e.ItemIndex);
            Rectangle cell = e.Bounds;
            cell.Width = Columns[0].Width;
            var background = selected ? (Focused ? SystemBrushes.Highlight : SystemBrushes.Control) : SystemBrushes.Window;
            var foreground = selected && Focused ? SystemBrushes.HighlightText : SystemBrushes.WindowText;
            e.Graphics.FillRectangle(background, cell);
            int left = cell.X + Indent(item);
            if (Expandable(item) && cell.Width >= 18)
            {
                int x = left + 10, y = cell.Y + cell.Height / 2;
                e.Graphics.FillPolygon(foreground, expanded.Contains(item)
                    ? new[] { new Point(x-5, y-2), new Point(x+5, y-2), new Point(x, y+3) }
                    : new[] { new Point(x-2, y-5), new Point(x-2, y+5), new Point(x+3, y) });
            }
            if (left + 20 >= cell.Right) return;
            var label = Rectangle.FromLTRB(left + 20, cell.Top, cell.Right, cell.Bottom);
            TextRenderer.DrawText(e.Graphics, item.Name, Font, label,
                selected && Focused ? SystemColors.HighlightText : SystemColors.WindowText,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left) ToggleAt(e.Location);
        }

        internal void ToggleAt(Point location)
        {
            var hit = GetItemAt(location.X, location.Y);
            if (hit == null) return;
            Entry item = rows[hit.Index];
            int x = location.X - hit.Bounds.Left - Indent(item);
            if (x >= 0 && x < 20) Toggle(item);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            Entry item = SelectedEntry;
            if (item == null || (e.KeyCode != Keys.Left && e.KeyCode != Keys.Right))
            {
                base.OnKeyDown(e);
                return;
            }
            e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.Left)
            {
                if (expanded.Contains(item)) Toggle(item);
                else if (item.Parent != folder) RevealEntry(item.Parent);
            }
            else if (Expandable(item))
            {
                if (expanded.Contains(item)) SelectRow(SelectedIndices[0] + 1);
                else Toggle(item);
            }
        }
    }
}
