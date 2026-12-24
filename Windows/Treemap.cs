using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceTree
{
    internal sealed class Treemap : Control
    {
        readonly ToolTip tip = new ToolTip();
        struct Tile
        {
            public Entry Item;
            public Rectangle Bounds;
        }
        readonly List<Tile> tiles = new List<Tile>();
        readonly Color[] colors = {
            Color.FromArgb(22, 108, 142), Color.FromArgb(17, 131, 121),
            Color.FromArgb(76, 93, 169), Color.FromArgb(161, 78, 105),
            Color.FromArgb(173, 93, 41), Color.FromArgb(107, 84, 157)
        };
        Entry[] entries = new Entry[0];
        bool logical;
        Bitmap image;
        Entry hover;
        public Entry Selected;
        public Action<Entry, bool> Activate;
        public Action<Entry, Point> MenuRequested;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == ExplorerMenu.ContextMessage && MenuRequested != null && m.LParam != new IntPtr(-1))
            {
                var screen = new Point(unchecked((int)m.LParam.ToInt64()));
                Entry item = Hit(PointToClient(screen));
                if (item != null)
                {
                    tip.Hide(this);
                    MenuRequested(item, screen);
                }
                return;
            }
            base.WndProc(ref m);
        }

        public Treemap()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(24, 35, 51);
            ForeColor = Color.White;
            Dock = DockStyle.Fill;
        }

        public void SetEntries(IEnumerable<Entry> items, bool logical)
        {
            this.logical = logical;
            entries = items.ToArray();
            Selected = hover = null;
            ResetImage();
            tip.SetToolTip(this, "");
            Invalidate();
        }

        void ResetImage()
        {
            if (image != null) image.Dispose();
            image = null;
            tiles.Clear();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            ResetImage();
            base.OnFontChanged(e);
        }

        protected override void OnResize(EventArgs e)
        {
            ResetImage();
            base.OnResize(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (ClientSize.Width < 1 || ClientSize.Height < 1) return;
            // Hover and selection only repaint outlines. Reuse the layout,
            // labels and hit regions until the view or its dimensions change.
            if (image == null)
            {
                // GDI text can clear alpha bits on ARGB surfaces. Cache opaque
                // pixels and use grayscale smoothing to avoid colored fringes.
                image = new Bitmap(ClientSize.Width, ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using (var g = Graphics.FromImage(image))
                {
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.Clear(BackColor);
                    if (!DrawLevel(g, ClientRectangle, entries, 0))
                        TextRenderer.DrawText(g, "No bytes to display", Font, ClientRectangle, ForeColor);
                }
            }
            e.Graphics.DrawImageUnscaled(image, Point.Empty);
            foreach (Tile tile in tiles)
            {
                if (tile.Item != Selected && tile.Item != hover) continue;
                using (var pen = new Pen(tile.Item == Selected ? Color.Gold : Color.White, 2))
                {
                    pen.Alignment = System.Drawing.Drawing2D.PenAlignment.Inset;
                    e.Graphics.DrawRectangle(pen, tile.Bounds);
                }
            }
        }

        long Weight(Entry item)
        {
            return logical ? item.Logical : item.Allocated;
        }

        bool DrawLevel(Graphics g, Rectangle rect, IEnumerable<Entry> items, int palette)
        {
            long total = items.Sum(item => Weight(item));
            if (total == 0) return false;
            // Keep sub-pixel files in the area calculation without sorting
            // hundreds of thousands of invisible entries in a small folder.
            double minimum = total * 4.0 / (rect.Width * rect.Height);
            var ordered = items.Where(item => Weight(item) >= minimum).OrderByDescending(Weight).ToArray();
            var sums = new long[ordered.Length + 2];
            int count = 0;
            foreach (Entry item in ordered)
            {
                sums[count + 1] = sums[count] + Weight(item);
                count++;
            }
            if (sums[count] < total) sums[++count] = total;
            DrawRange(g, rect, ordered, sums, 0, count, palette);
            return true;
        }

        // Split near half the bytes on the longer axis. Stop subdividing
        // when a group is too small to navigate with the mouse.
        void DrawRange(Graphics g, Rectangle rect, Entry[] items, long[] sums, int start, int end, int palette)
        {
            if (rect.Width < 2 || rect.Height < 2) return;
            long total = sums[end] - sums[start];
            if (end - start > 1 && rect.Width * rect.Height > 36)
            {
                long target = sums[start] + total / 2;
                int mid = Array.BinarySearch(sums, start + 1, end - start - 1, target);
                if (mid < 0) mid = ~mid;
                if (mid > start + 1 && (mid == end || target - sums[mid-1] < sums[mid] - target)) mid--;
                double share = (double)(sums[mid] - sums[start]) / total;
                Rectangle first = rect, second = rect;
                if (rect.Width >= rect.Height)
                {
                    first.Width = (int)Math.Round(rect.Width * share);
                    second.X += first.Width;
                    second.Width -= first.Width;
                }
                else
                {
                    first.Height = (int)Math.Round(rect.Height * share);
                    second.Y += first.Height;
                    second.Height -= first.Height;
                }
                DrawRange(g, first, items, sums, start, mid, palette);
                DrawRange(g, second, items, sums, mid, end, palette);
                return;
            }
            rect.Width--;
            rect.Height--;
            if (end - start > 1 || start == items.Length)
            {
                g.FillRectangle(Brushes.SlateGray, rect);
                return;
            }
            Entry item = items[start];
            tiles.Add(new Tile { Item = item, Bounds = rect });
            int color = (palette + start) % colors.Length;
            bool folder = item.Children != null && rect.Width >= 6 && rect.Height >= 8;
            using (var brush = new SolidBrush(folder ? ControlPaint.Dark(colors[color]) : colors[color]))
                g.FillRectangle(brush, rect);
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
            if (folder)
            {
                int header = rect.Width >= 40 && rect.Height >= Font.Height + 12 ? Font.Height + 3 : 2;
                if (header > 2)
                {
                    var label = new Rectangle(rect.X + 3, rect.Y, rect.Width - 6, header);
                    string title = item.Name;
                    if (rect.Width > 180) title += "   ·   " + MainWindow.Bytes(total);
                    TextRenderer.DrawText(g, title, Font, label, ForeColor, flags | TextFormatFlags.VerticalCenter);
                }
                var content = new Rectangle(rect.X + 1, rect.Y + header, rect.Width - 1, rect.Height - header);
                DrawLevel(g, content, item.Children, color + 1);
                return;
            }
            if (rect.Width < 46 || rect.Height < Font.Height + 6) return;
            rect.Inflate(-5, -3);
            bool showSize = rect.Height >= Font.Height * 2 + 3;
            rect.Height = Font.Height;
            TextRenderer.DrawText(g, item.Name, Font, rect, ForeColor, flags);
            if (showSize)
            {
                rect.Y += Font.Height + 3;
                TextRenderer.DrawText(g, MainWindow.Bytes(total), Font, rect, ForeColor, flags);
            }
        }

        internal Entry Hit(Point point)
        {
            // Parents are painted first. Prefer the innermost tile, leaving
            // the header and any unlabelled aggregate owned by the folder.
            for (int i = tiles.Count - 1; i >= 0; i--)
                if (tiles[i].Bounds.Contains(point)) return tiles[i].Item;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            Entry item = Hit(e.Location);
            if (item == hover) return;
            hover = item;
            tip.SetToolTip(this, item == null ? "" : item.FullPath + "\nAllocated " +
                MainWindow.Bytes(item.Allocated) + "   Size " + MainWindow.Bytes(item.Logical));
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = null;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Entry item = Hit(e.Location);
            if (item != null && e.Button == MouseButtons.Left) Activate(item, e.Clicks == 2);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ResetImage();
                tip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
