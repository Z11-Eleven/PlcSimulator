using System.ComponentModel;

namespace PlcSimulator.App.Shared;

public sealed class ThemedListView : ListView
{
    private readonly ImageList _rowHeightSpacer = new() { ImageSize = new Size(1, 30) };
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _rowHeightSpacer.Dispose();
        }

        base.Dispose(disposing);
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
        e.Graphics.DrawLine(border, e.Bounds.Right - 1, e.Bounds.Top + 5, e.Bounds.Right - 1, e.Bounds.Bottom - 6);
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
}
