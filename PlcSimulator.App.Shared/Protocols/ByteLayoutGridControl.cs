using System.Drawing.Drawing2D;
using System.Text;
using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.App.Shared.Protocols;

/// <summary>
/// 协议字节占用与 Bit 布局可视化网格（每行 16 字节，支持滚动、只读视图标识、冲突高亮与悬停提示）。
/// </summary>
public sealed class ByteLayoutGridControl : UserControl
{
    private const int BytesPerRow = 16;
    private const int CellWidth = 68;
    private const int CellHeight = 56;
    private const int CellGap = 4;
    private const int PaddingPx = 10;
    private const int RowHeaderWidth = 52;

    private static readonly Color[] Palette =
    [
        Color.FromArgb(227, 242, 253),
        Color.FromArgb(232, 245, 233),
        Color.FromArgb(255, 243, 224),
        Color.FromArgb(243, 229, 245),
        Color.FromArgb(224, 247, 250),
        Color.FromArgb(255, 249, 196),
        Color.FromArgb(252, 228, 236),
        Color.FromArgb(232, 234, 246),
    ];

    private static readonly Color EmptyCellColor = Color.FromArgb(248, 249, 250);
    private static readonly Color ViewOnlyCellColor = Color.FromArgb(238, 240, 244);
    private static readonly Color ConflictFillColor = Color.FromArgb(255, 235, 238);
    private static readonly Color ConflictBorderColor = Color.FromArgb(211, 47, 47);

    private readonly ToolTip _toolTip = new();
    private readonly Dictionary<string, Color> _fieldColors = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<ByteOccupancyCell> _cells = [];
    private int _hoveredByte = -1;

    public ByteLayoutGridControl()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        BackColor = Color.White;
        ResizeRedraw = true;
        Font = new Font("Microsoft YaHei UI", 8.2f);
    }

    public void SetData(
        ProtocolDefinition? protocol,
        string area,
        ByteOrderPolicy? devicePolicy = null,
        int? minimumDisplayBytes = null)
    {
        _fieldColors.Clear();
        _hoveredByte = -1;
        _toolTip.Hide(this);

        if (protocol is null || string.IsNullOrWhiteSpace(area))
        {
            _cells = [];
        }
        else
        {
            _cells = ProtocolValidator.BuildByteOccupancy(protocol, area, devicePolicy, minimumDisplayBytes);
            int paletteIndex = 0;
            foreach (ByteOccupancyCell cell in _cells)
            {
                foreach (ByteFieldUsage usage in cell.Usages)
                {
                    if (!usage.IsViewOnly && !_fieldColors.ContainsKey(usage.Field.Name))
                    {
                        _fieldColors[usage.Field.Name] = Palette[paletteIndex++ % Palette.Length];
                    }
                }
            }
        }

        UpdateScrollBounds();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        if (_cells.Count == 0)
        {
            using var hintBrush = new SolidBrush(Color.Gray);
            g.DrawString("暂无字节定义可预览。", Font, hintBrush, PaddingPx, PaddingPx);
            return;
        }

        g.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);

        int rows = (_cells.Count + BytesPerRow - 1) / BytesPerRow;
        using var headerFont = new Font(Font.FontFamily, 7.8f, FontStyle.Bold);
        using var bitFont = new Font("Consolas", 6.8f, FontStyle.Regular);
        using var viewPen = new Pen(Color.FromArgb(120, 144, 156), 1f) { DashStyle = DashStyle.Dash };
        using var normalPen = new Pen(Color.FromArgb(189, 195, 199), 1f);
        using var conflictPen = new Pen(ConflictBorderColor, 2f);
        using var hoverPen = new Pen(Color.FromArgb(25, 118, 210), 2f);

        for (int row = 0; row < rows; row++)
        {
            int y = PaddingPx + row * (CellHeight + CellGap);
            int rowStart = row * BytesPerRow;
            Rectangle rowLabelRect = new(PaddingPx, y, RowHeaderWidth - 4, CellHeight);
            TextRenderer.DrawText(
                g,
                $"B{rowStart}+",
                headerFont,
                rowLabelRect,
                Color.FromArgb(90, 100, 110),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

            for (int col = 0; col < BytesPerRow; col++)
            {
                int index = rowStart + col;
                if (index >= _cells.Count)
                {
                    break;
                }

                ByteOccupancyCell cell = _cells[index];
                int x = PaddingPx + RowHeaderWidth + col * (CellWidth + CellGap);
                Rectangle rect = new(x, y, CellWidth, CellHeight);

                DrawCell(g, cell, rect, headerFont, bitFont, normalPen, viewPen, conflictPen, hoverPen);
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int byteIndex = HitTestByte(e.Location);
        if (byteIndex == _hoveredByte)
        {
            return;
        }

        _hoveredByte = byteIndex;
        Invalidate();

        if (byteIndex < 0 || byteIndex >= _cells.Count)
        {
            _toolTip.Hide(this);
            return;
        }

        _toolTip.SetToolTip(this, BuildToolTipText(_cells[byteIndex]));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredByte = -1;
        _toolTip.Hide(this);
        Invalidate();
    }

    private void DrawCell(
        Graphics g,
        ByteOccupancyCell cell,
        Rectangle rect,
        Font headerFont,
        Font bitFont,
        Pen normalPen,
        Pen viewPen,
        Pen conflictPen,
        Pen hoverPen)
    {
        bool onlyView = cell.Usages.Count > 0 && cell.Usages.All(static u => u.IsViewOnly);
        ByteFieldUsage? primary = cell.Usages.FirstOrDefault(static u => !u.IsViewOnly) ?? cell.Usages.FirstOrDefault();

        Color fill = EmptyCellColor;
        if (cell.HasConflict)
        {
            fill = ConflictFillColor;
        }
        else if (onlyView)
        {
            fill = ViewOnlyCellColor;
        }
        else if (primary is not null && _fieldColors.TryGetValue(primary.Field.Name, out Color c))
        {
            fill = c;
        }

        using (var brush = new SolidBrush(fill))
        {
            g.FillRectangle(brush, rect);
        }

        Pen border = cell.HasConflict
            ? conflictPen
            : (cell.ByteIndex == _hoveredByte ? hoverPen : (onlyView ? viewPen : normalPen));
        g.DrawRectangle(border, rect);

        // 顶部左：字节编号；右：状态标签（冲突 / 视图）
        TextRenderer.DrawText(
            g,
            $"B{cell.ByteIndex}",
            headerFont,
            new Rectangle(rect.X + 3, rect.Y + 2, rect.Width - 6, 14),
            cell.HasConflict ? ConflictBorderColor : Color.FromArgb(60, 70, 80),
            TextFormatFlags.Left | TextFormatFlags.Top);

        if (cell.HasConflict)
        {
            TextRenderer.DrawText(
                g,
                "冲突",
                bitFont,
                new Rectangle(rect.X + 3, rect.Y + 2, rect.Width - 6, 14),
                ConflictBorderColor,
                TextFormatFlags.Right | TextFormatFlags.Top);
        }
        else if (onlyView)
        {
            TextRenderer.DrawText(
                g,
                "视图",
                bitFont,
                new Rectangle(rect.X + 3, rect.Y + 2, rect.Width - 6, 14),
                Color.FromArgb(96, 125, 139),
                TextFormatFlags.Right | TextFormatFlags.Top);
        }

        // 中部：字段名摘要
        string summary = BuildCellSummary(cell);
        Rectangle bodyRect = new(rect.X + 3, rect.Y + 16, rect.Width - 6, 22);
        TextRenderer.DrawText(
            g,
            summary,
            Font,
            bodyRect,
            Color.FromArgb(30, 35, 40),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        // 底部：8 位 Bit 条
        bool hasBits = cell.Usages.Any(static u => u.IsBit);
        if (hasBits)
        {
            DrawBitStrip(g, cell, rect, bitFont);
        }
        else if (primary is not null)
        {
            TextRenderer.DrawText(
                g,
                primary.Field.DataType.ToString(),
                bitFont,
                new Rectangle(rect.X + 3, rect.Bottom - 15, rect.Width - 6, 13),
                Color.FromArgb(100, 110, 120),
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.EndEllipsis);
        }
    }

    private static void DrawBitStrip(Graphics g, ByteOccupancyCell cell, Rectangle rect, Font bitFont)
    {
        int stripWidth = (rect.Width - 6) / 8;
        int startX = rect.X + 3;
        int y = rect.Bottom - 14;

        for (int b = 7; b >= 0; b--)
        {
            int col = 7 - b;
            Rectangle slot = new(startX + col * stripWidth, y, Math.Max(6, stripWidth - 1), 11);
            int bitMatches = cell.Usages.Count(u => u.IsBit && u.BitInByte == b);

            Color slotBack = bitMatches switch
            {
                0 => Color.FromArgb(236, 239, 241),
                1 => Color.FromArgb(129, 199, 132),
                _ => Color.FromArgb(229, 115, 115),
            };

            using var slotBrush = new SolidBrush(slotBack);
            g.FillRectangle(slotBrush, slot);
            TextRenderer.DrawText(
                g,
                b.ToString(),
                bitFont,
                slot,
                bitMatches == 0 ? Color.Gray : Color.Black,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    private static string BuildCellSummary(ByteOccupancyCell cell)
    {
        if (cell.Usages.Count == 0)
        {
            return "—";
        }

        List<ByteFieldUsage> bitUsages = cell.Usages.Where(static u => u.IsBit).ToList();
        if (bitUsages.Count > 0 && cell.Usages.All(static u => u.IsBit || u.IsViewOnly))
        {
            return bitUsages.Count == 1
                ? $"{bitUsages[0].Field.Name}(b{bitUsages[0].BitInByte})"
                : $"{bitUsages.Count} Bits";
        }

        ByteFieldUsage? main = cell.Usages.FirstOrDefault(static u => !u.IsViewOnly) ?? cell.Usages[0];
        return main.Field.Name;
    }

    private static string BuildToolTipText(ByteOccupancyCell cell)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Byte {cell.ByteIndex}");

        if (cell.Usages.Count == 0)
        {
            sb.Append("未分配字段");
            return sb.ToString();
        }

        foreach (ByteFieldUsage usage in cell.Usages)
        {
            string tag = usage.IsViewOnly ? " [只读视图]" : string.Empty;
            if (usage.IsBit)
            {
                sb.AppendLine($"• {usage.Field.Name} ({usage.Field.DataType} / {usage.Field.BitContainer} -> Byte bit {usage.BitInByte}){tag}");
            }
            else
            {
                sb.AppendLine($"• {usage.Field.Name} ({usage.Field.DataType}, {usage.Field.ByteOrder}){tag}");
            }
        }

        if (cell.HasConflict && !string.IsNullOrWhiteSpace(cell.ConflictReason))
        {
            sb.Append($"冲突：{cell.ConflictReason}");
        }

        return sb.ToString().TrimEnd();
    }

    private void UpdateScrollBounds()
    {
        if (_cells.Count == 0)
        {
            AutoScrollMinSize = Size.Empty;
            return;
        }

        int rows = (_cells.Count + BytesPerRow - 1) / BytesPerRow;
        int totalWidth = PaddingPx * 2 + RowHeaderWidth + BytesPerRow * (CellWidth + CellGap);
        int totalHeight = PaddingPx * 2 + rows * (CellHeight + CellGap);
        AutoScrollMinSize = new Size(totalWidth, totalHeight);
    }

    private int HitTestByte(Point clientPoint)
    {
        int x = clientPoint.X - AutoScrollPosition.X - PaddingPx - RowHeaderWidth;
        int y = clientPoint.Y - AutoScrollPosition.Y - PaddingPx;

        if (x < 0 || y < 0)
        {
            return -1;
        }

        int colStep = CellWidth + CellGap;
        int rowStep = CellHeight + CellGap;
        int col = x / colStep;
        int row = y / rowStep;

        if (col < 0 || col >= BytesPerRow || x % colStep >= CellWidth || y % rowStep >= CellHeight)
        {
            return -1;
        }

        int index = row * BytesPerRow + col;
        return index >= 0 && index < _cells.Count ? index : -1;
    }
}
