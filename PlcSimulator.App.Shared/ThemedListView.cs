using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PlcSimulator.App.Shared;

public sealed class ThemedListView : ListView
{
    private const int WmEraseBkgnd = 0x0014;
    private const int WmPaint = 0x000F;
    private const int LvmGetHeader = 0x101F;
    private const int SbHorz = 0;

    private readonly ImageList _rowHeightSpacer = new() { ImageSize = new Size(1, 30) };
    private HeaderStripPainter? _headerPainter;
    private int _hoveredIndex = -1;

    public ThemedListView()
    {
        OwnerDraw = true;
        DoubleBuffered = true;
        GridLines = false;
        BorderStyle = BorderStyle.None;
        SmallImageList = _rowHeightSpacer;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int RowHeight
    {
        get => _rowHeightSpacer.ImageSize.Height;
        set
        {
            int clamped = Math.Clamp(value, 22, 48);
            if (_rowHeightSpacer.ImageSize.Height != clamped)
            {
                _rowHeightSpacer.ImageSize = new Size(1, clamped);
                Invalidate();
            }
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AttachHeaderPainter();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        DetachHeaderPainter();
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DetachHeaderPainter();
            _rowHeightSpacer.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnColumnWidthChanged(ColumnWidthChangedEventArgs e)
    {
        base.OnColumnWidthChanged(e);
        _headerPainter?.InvalidateHeader();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _headerPainter?.InvalidateHeader();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmEraseBkgnd && IsHandleCreated && ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            try
            {
                using Graphics g = Graphics.FromHdc(m.WParam);
                using var bg = new SolidBrush(BackColor);
                g.FillRectangle(bg, ClientRectangle);
                m.Result = 1;
                return;
            }
            catch
            {
                // 回退默认擦除逻辑。
            }
        }

        base.WndProc(ref m);

        if (m.Msg == WmPaint && UiTheme.IsDark && IsHandleCreated && View == View.Details)
        {
            PaintBlankRightEdge();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        ListViewHitTestInfo hit = HitTest(e.Location);
        int index = hit.Item?.Index ?? -1;
        if (index != _hoveredIndex)
        {
            int prev = _hoveredIndex;
            _hoveredIndex = index;
            InvalidateRowSafe(prev);
            InvalidateRowSafe(_hoveredIndex);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredIndex != -1)
        {
            int prev = _hoveredIndex;
            _hoveredIndex = -1;
            InvalidateRowSafe(prev);
        }
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        using var background = new SolidBrush(UiTheme.Colors.Header);
        using var border = new Pen(UiTheme.Colors.Line);
        e.Graphics.FillRectangle(background, e.Bounds);
        e.Graphics.DrawLine(border, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        if (e.ColumnIndex < Columns.Count - 1)
        {
            e.Graphics.DrawLine(border, e.Bounds.Right - 1, e.Bounds.Top + 5, e.Bounds.Right - 1, e.Bounds.Bottom - 6);
        }

        DrawText(e.Graphics, e.Header?.Text ?? string.Empty, e.Bounds, UiTheme.UiFontBold, UiTheme.Colors.Muted, e.Header?.TextAlign);
    }

    protected override void OnDrawItem(DrawListViewItemEventArgs e)
        => e.DrawDefault = View != View.Details;

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null || e.SubItem is null)
        {
            return;
        }

        Rectangle cellBounds = e.ColumnIndex == 0 && e.Header is not null
            ? new Rectangle(e.Bounds.X, e.Bounds.Y, e.Header.Width, e.Bounds.Height)
            : e.Bounds;

        bool selected = e.Item.Selected && (Focused || !HideSelection);
        bool hovered = !selected && e.ItemIndex == _hoveredIndex;
        Color rowBack = selected
            ? UiTheme.Colors.Selection
            : (hovered ? UiTheme.Blend(BackColor, UiTheme.Colors.Selection, 0.45f) : BackColor);

        bool customBack = !e.Item.UseItemStyleForSubItems
            && e.SubItem.BackColor != Color.Empty
            && e.SubItem.BackColor != SystemColors.Window
            && e.SubItem.BackColor != BackColor;
        bool customFore = !e.Item.UseItemStyleForSubItems
            && e.SubItem.ForeColor != Color.Empty
            && e.SubItem.ForeColor != SystemColors.WindowText;

        Color foreColor = customFore ? e.SubItem.ForeColor : ForeColor;

        using var background = new SolidBrush(rowBack);
        using var border = new Pen(UiTheme.Colors.Line);
        e.Graphics.FillRectangle(background, cellBounds);
        e.Graphics.DrawLine(border, cellBounds.Left, cellBounds.Bottom - 1, cellBounds.Right, cellBounds.Bottom - 1);

        if (customBack)
        {
            UiTheme.DrawPillBadge(
                e.Graphics,
                cellBounds,
                e.SubItem.Text,
                UiTheme.SmallFont,
                e.SubItem.BackColor,
                foreColor,
                e.Header?.TextAlign ?? HorizontalAlignment.Left);
        }
        else
        {
            Font cellFont = !e.Item.UseItemStyleForSubItems && e.SubItem.Font is not null
                ? e.SubItem.Font
                : Font;
            DrawText(e.Graphics, e.SubItem.Text, cellBounds, cellFont, foreColor, e.Header?.TextAlign);
        }

        if (e.ColumnIndex == 0 && e.Item.Focused && Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(e.Graphics, cellBounds, ForeColor, rowBack);
        }
    }

    private void InvalidateRowSafe(int index)
    {
        if (index < 0)
        {
            return;
        }

        int count = VirtualMode ? VirtualListSize : Items.Count;
        if (index < count)
        {
            try
            {
                Invalidate(GetItemRect(index));
            }
            catch (ArgumentOutOfRangeException)
            {
                Invalidate();
            }
        }
    }

    private static void DrawText(Graphics graphics, string text, Rectangle bounds, Font font, Color color, HorizontalAlignment? alignment)
    {
        bounds.Inflate(-8, 0);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
        flags |= alignment switch
        {
            HorizontalAlignment.Right => TextFormatFlags.Right,
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            _ => TextFormatFlags.Left,
        };
        TextRenderer.DrawText(graphics, text, font, bounds, color, flags);
    }

    private void AttachHeaderPainter()
    {
        DetachHeaderPainter();
        if (!IsHandleCreated)
        {
            return;
        }

        try
        {
            nint headerHwnd = SendMessage(Handle, LvmGetHeader, 0, 0);
            if (headerHwnd != 0)
            {
                _headerPainter = new HeaderStripPainter(this, headerHwnd);
            }
        }
        catch
        {
            // 受限句柄状态忽略表头子类化。
        }
    }

    private void DetachHeaderPainter()
    {
        _headerPainter?.Detach();
        _headerPainter = null;
    }

    private int GetColumnsTotalWidth()
    {
        int total = 0;
        foreach (ColumnHeader col in Columns)
        {
            total += Math.Max(0, col.Width);
        }

        return total;
    }

    private int GetHorizontalScrollOffset()
    {
        if (!IsHandleCreated)
        {
            return 0;
        }

        try
        {
            return Math.Max(0, GetScrollPos(Handle, SbHorz));
        }
        catch
        {
            return 0;
        }
    }

    private void PaintBlankRightEdge()
    {
        try
        {
            int rightEdge = GetColumnsTotalWidth() - GetHorizontalScrollOffset();
            int clientW = ClientSize.Width;
            int clientH = ClientSize.Height;
            if (clientW <= 0 || clientH <= 0 || rightEdge >= clientW)
            {
                return;
            }

            // 覆盖 OwnerDraw 与 DarkMode_Explorer 在空白客户区右侧可能残留的 1px 细灰竖线。
            int fillX = Math.Max(0, rightEdge);
            using Graphics g = Graphics.FromHwnd(Handle);
            using var bg = new SolidBrush(BackColor);
            g.FillRectangle(bg, fillX, 0, clientW - fillX, clientH);
        }
        catch
        {
            // 句柄状态瞬变时忽略补绘。
        }
    }

    private sealed class HeaderStripPainter : NativeWindow
    {
        private readonly ThemedListView _owner;

        public HeaderStripPainter(ThemedListView owner, nint headerHandle)
        {
            _owner = owner;
            AssignHandle(headerHandle);
        }

        public void Detach()
        {
            if (Handle != 0)
            {
                ReleaseHandle();
            }
        }

        public void InvalidateHeader()
        {
            if (Handle != 0 && !_owner.IsDisposed)
            {
                InvalidateRect(Handle, 0, false);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmEraseBkgnd && !_owner.IsDisposed)
            {
                try
                {
                    if (GetClientRect(Handle, out NativeRect rc) && rc.Right > rc.Left && rc.Bottom > rc.Top)
                    {
                        using Graphics g = Graphics.FromHdc(m.WParam);
                        using var bg = new SolidBrush(UiTheme.Colors.Header);
                        g.FillRectangle(bg, rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
                        m.Result = 1;
                        return;
                    }
                }
                catch
                {
                    // 回退默认擦除。
                }
            }

            base.WndProc(ref m);

            if (m.Msg == WmPaint && !_owner.IsDisposed && _owner.View == View.Details)
            {
                PaintTrailingArea();
            }
        }

        private void PaintTrailingArea()
        {
            try
            {
                if (!GetClientRect(Handle, out NativeRect rc))
                {
                    return;
                }

                int headerW = rc.Right - rc.Left;
                int headerH = rc.Bottom - rc.Top;
                if (headerW <= 0 || headerH <= 0)
                {
                    return;
                }

                int colsEnd = _owner.GetColumnsTotalWidth() - _owner.GetHorizontalScrollOffset();
                if (colsEnd >= headerW)
                {
                    return;
                }

                int startX = Math.Max(0, colsEnd);
                using Graphics g = Graphics.FromHwnd(Handle);
                using var bg = new SolidBrush(UiTheme.Colors.Header);
                using var line = new Pen(UiTheme.Colors.Line);
                g.FillRectangle(bg, startX, 0, headerW - startX, headerH);
                g.DrawLine(line, startX, headerH - 1, headerW, headerH - 1);
            }
            catch
            {
                // 句柄状态瞬变时忽略补绘。
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetScrollPos(nint hWnd, int nBar);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(nint hWnd, nint lpRect, bool bErase);
}
