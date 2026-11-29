namespace PlcSimulator.App.Shared;

public sealed class ThemedListView : ListView
{
    public ThemedListView()
    {
        OwnerDraw = true;
        DoubleBuffered = true;
        GridLines = false;
        BorderStyle = BorderStyle.None;
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        using var background = new SolidBrush(UiTheme.Colors.Header);
        using var border = new Pen(UiTheme.Colors.Line);
        e.Graphics.FillRectangle(background, e.Bounds);
        e.Graphics.DrawLine(border, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        e.Graphics.DrawLine(border, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
        DrawText(e.Graphics, e.Header?.Text ?? string.Empty, e.Bounds, UiTheme.Colors.Muted, e.Header?.TextAlign);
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
        bool customBack = !e.Item.UseItemStyleForSubItems
            && e.SubItem.BackColor != Color.Empty
            && e.SubItem.BackColor != SystemColors.Window
            && e.SubItem.BackColor != BackColor;
        bool customFore = !e.Item.UseItemStyleForSubItems
            && e.SubItem.ForeColor != Color.Empty
            && e.SubItem.ForeColor != SystemColors.WindowText;

        Color backColor = customBack
            ? e.SubItem.BackColor
            : (selected ? UiTheme.Colors.Selection : BackColor);
        Color foreColor = customFore ? e.SubItem.ForeColor : ForeColor;

        using var background = new SolidBrush(backColor);
        using var border = new Pen(UiTheme.Colors.Line);
        e.Graphics.FillRectangle(background, cellBounds);
        e.Graphics.DrawLine(border, cellBounds.Left, cellBounds.Bottom - 1, cellBounds.Right, cellBounds.Bottom - 1);
        DrawText(e.Graphics, e.SubItem.Text, cellBounds, foreColor, e.Header?.TextAlign);

        if (e.ColumnIndex == 0 && e.Item.Focused && Focused && ShowFocusCues)
        {
            ControlPaint.DrawFocusRectangle(e.Graphics, cellBounds, ForeColor, backColor);
        }
    }

    private void DrawText(Graphics graphics, string text, Rectangle bounds, Color color, HorizontalAlignment? alignment)
    {
        bounds.Inflate(-6, 0);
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
        TextRenderer.DrawText(graphics, text, Font, bounds, color, flags);
    }
}
