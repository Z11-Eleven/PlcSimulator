namespace PlcSimulator.App.Shared;

/// <summary>
/// 跟随 <see cref="UiTheme"/> 自绘页签栏的 TabControl，避免深色主题下出现原生浅灰页签条和 3D 亮边框。
/// </summary>
public sealed class ThemedTabControl : TabControl
{
    private int _hoverIndex = -1;

    public ThemedTabControl()
    {
        SetStyle(
            ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        Padding = new Point(16, 7);
        ItemSize = new Size(0, 34);
    }

    public override Color BackColor
    {
        get => UiTheme.Colors.Header;
        set => base.BackColor = value;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateCompactPadding();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateCompactPadding();
    }

    private void UpdateCompactPadding()
    {
        bool compact = Width > 0 && Width < UiTheme.Scale(700, this);
        Point desired = compact
            ? new Point(UiTheme.Scale(6, this), UiTheme.Scale(6, this))
            : new Point(UiTheme.Scale(14, this), UiTheme.Scale(7, this));
        if (Padding != desired)
        {
            Padding = desired;
        }
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int index = HitTestTab(e.Location);
        Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
        if (index != _hoverIndex)
        {
            _hoverIndex = index;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        Cursor = Cursors.Default;
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        UiTheme.Palette palette = UiTheme.Colors;
        Graphics g = e.Graphics;

        using var headerBrush = new SolidBrush(palette.Header);
        using var surfaceBrush = new SolidBrush(palette.Surface);
        using var hoverBrush = new SolidBrush(palette.Selection);
        using var accentBrush = new SolidBrush(palette.Accent);
        using var linePen = new Pen(palette.Line);

        g.FillRectangle(headerBrush, ClientRectangle);

        Rectangle pageBounds = DisplayRectangle;
        int stripBottom = Math.Max(0, pageBounds.Top - 1);
        g.DrawLine(linePen, 0, stripBottom, ClientSize.Width, stripBottom);

        for (int i = 0; i < TabCount; i++)
        {
            Rectangle tabRect = GetTabRect(i);
            if (tabRect.Right < 0 || tabRect.Left > ClientSize.Width)
            {
                continue;
            }

            bool selected = i == SelectedIndex;
            bool hovered = !selected && i == _hoverIndex;

            if (selected)
            {
                Rectangle activeRect = new(tabRect.X, tabRect.Y, tabRect.Width, Math.Max(tabRect.Height, stripBottom - tabRect.Y + 1));
                g.FillRectangle(surfaceBrush, activeRect);
                g.FillRectangle(accentBrush, activeRect.X, activeRect.Y, activeRect.Width, 3);
                g.DrawLine(linePen, activeRect.Left, activeRect.Top, activeRect.Left, stripBottom);
                g.DrawLine(linePen, activeRect.Right - 1, activeRect.Top, activeRect.Right - 1, stripBottom);
            }
            else if (hovered)
            {
                g.FillRectangle(hoverBrush, tabRect);
            }

            Color textColor = selected ? palette.Text : (hovered ? palette.Text : palette.Muted);
            Font tabFont = selected ? UiTheme.UiFontBold : Font;
            TextRenderer.DrawText(
                g,
                TabPages[i].Text,
                tabFont,
                tabRect,
                textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        if (pageBounds.Width > 0 && pageBounds.Height > 0)
        {
            Rectangle frame = Rectangle.Inflate(pageBounds, 1, 1);
            g.DrawLine(linePen, frame.Left, frame.Top, frame.Left, frame.Bottom);
            g.DrawLine(linePen, frame.Right - 1, frame.Top, frame.Right - 1, frame.Bottom);
            g.DrawLine(linePen, frame.Left, frame.Bottom - 1, frame.Right - 1, frame.Bottom - 1);
        }
    }

    private int HitTestTab(Point location)
    {
        for (int i = 0; i < TabCount; i++)
        {
            if (GetTabRect(i).Contains(location))
            {
                return i;
            }
        }

        return -1;
    }
}
