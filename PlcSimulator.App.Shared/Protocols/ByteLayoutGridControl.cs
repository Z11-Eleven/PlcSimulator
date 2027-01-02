using System.Drawing.Drawing2D;
using System.Text;
using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Protocols;

namespace PlcSimulator.App.Shared.Protocols;

/// <summary>
/// 协议字节占用与 Bit 布局可视化网格（每行 16 字节，支持主题自适应、只读视图标识、冲突高亮、点击整字段高亮与双击跳转编辑）。
/// </summary>
public sealed class ByteLayoutGridControl : UserControl
{
    private const int DefaultBytesPerRow = 16;
    private const int BaseCellWidth = 72;
    private const int MinCompactCellWidth = 60;
    private const int CellHeight = 60;
    private const int CellGap = 4;
    private const int PaddingPx = 10;
    private const int RowHeaderWidth = 48;

    private int _effectiveBytesPerRow = DefaultBytesPerRow;
    private int _effectiveCellWidth = BaseCellWidth;

    private static readonly Color[] LightFieldPalette =
    [
        Color.FromArgb(224, 240, 253),
        Color.FromArgb(228, 244, 232),
        Color.FromArgb(255, 242, 222),
        Color.FromArgb(241, 229, 247),
        Color.FromArgb(222, 245, 248),
        Color.FromArgb(252, 246, 206),
        Color.FromArgb(251, 229, 236),
        Color.FromArgb(230, 234, 248),
    ];

    private static readonly Color[] DarkFieldPalette =
    [
        Color.FromArgb(30, 56, 76),
        Color.FromArgb(28, 62, 54),
        Color.FromArgb(68, 53, 34),
        Color.FromArgb(56, 41, 68),
        Color.FromArgb(26, 61, 68),
        Color.FromArgb(61, 58, 34),
        Color.FromArgb(68, 40, 50),
        Color.FromArgb(38, 48, 76),
    ];

    private readonly ToolTip _toolTip = new();
    private readonly Dictionary<string, int> _fieldColorIndex = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<ByteOccupancyCell> _cells = [];
    private int _hoveredByte = -1;
    private string? _selectedFieldName;

    public ByteLayoutGridControl()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        ResizeRedraw = true;
        Font = UiTheme.SmallFont;
        BackColor = UiTheme.Colors.Surface;
        ForeColor = UiTheme.Colors.Text;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>单击某个已占用字节时触发，参数为该字节主字段名。</summary>
    public event EventHandler<string>? FieldSelected;

    /// <summary>双击某个已占用字节时触发，用于快速跳转到字段映射表编辑该字段。</summary>
    public event EventHandler<string>? FieldActivated;

    public void ApplyTheme()
    {
        BackColor = UiTheme.Colors.Surface;
        ForeColor = UiTheme.Colors.Text;
        Invalidate();
    }

    public void HighlightField(string? fieldName)
    {
        string? normalized = string.IsNullOrWhiteSpace(fieldName) ? null : fieldName.Trim();
        if (string.Equals(_selectedFieldName, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedFieldName = normalized;
        Invalidate();
    }

    public void SetData(
        ProtocolDefinition? protocol,
        string area,
        ByteOrderPolicy? devicePolicy = null,
        int? minimumDisplayBytes = null)
    {
        _fieldColorIndex.Clear();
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
                    if (!usage.IsViewOnly && !_fieldColorIndex.ContainsKey(usage.Field.Name))
                    {
                        _fieldColorIndex[usage.Field.Name] = paletteIndex++;
                    }
                }
            }
        }

        UpdateScrollBounds();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateScrollBounds();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        UiTheme.Palette palette = UiTheme.Colors;
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(palette.Surface);

        if (_cells.Count == 0)
        {
            TextRenderer.DrawText(
                g,
                "暂无字节定义可预览。",
                UiTheme.UiFont,
                new Point(PaddingPx, PaddingPx),
                palette.Muted);
            return;
        }

        RecalculateMetrics();
        g.TranslateTransform(AutoScrollPosition.X, AutoScrollPosition.Y);

        int bytesPerRow = _effectiveBytesPerRow;
        int cellWidth = _effectiveCellWidth;
        int rows = (_cells.Count + bytesPerRow - 1) / bytesPerRow;
        using var headerFont = new Font(UiTheme.UiFont.FontFamily, 8.5f, FontStyle.Bold);
        using var bitFont = new Font("Consolas", 7.5f, FontStyle.Regular);
        using var viewPen = new Pen(palette.Muted, 1f) { DashStyle = DashStyle.Dash };
        using var normalPen = new Pen(palette.Line, 1f);
        using var conflictPen = new Pen(palette.Error.Fore, 2f);
        using var accentPen = new Pen(palette.Accent, 2f);

        for (int row = 0; row < rows; row++)
        {
            int y = PaddingPx + row * (CellHeight + CellGap);
            int rowStart = row * bytesPerRow;
            Rectangle rowLabelRect = new(PaddingPx, y, RowHeaderWidth - 4, CellHeight);
            TextRenderer.DrawText(
                g,
                $"B{rowStart}+",
                headerFont,
                rowLabelRect,
                palette.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

            for (int col = 0; col < bytesPerRow; col++)
            {
                int index = rowStart + col;
                if (index >= _cells.Count)
                {
                    break;
                }

                ByteOccupancyCell cell = _cells[index];
                int x = PaddingPx + RowHeaderWidth + col * (cellWidth + CellGap);
                Rectangle rect = new(x, y, cellWidth, CellHeight);

                DrawCell(g, cell, rect, palette, headerFont, bitFont, normalPen, viewPen, conflictPen, accentPen);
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
        Cursor = byteIndex >= 0 && byteIndex < _cells.Count && _cells[byteIndex].Usages.Count > 0
            ? Cursors.Hand
            : Cursors.Default;
        Invalidate();

        if (byteIndex < 0 || byteIndex >= _cells.Count)
        {
            _toolTip.Hide(this);
            return;
        }

        _toolTip.SetToolTip(this, BuildToolTipText(_cells[byteIndex]));
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        string? fieldName = ResolvePrimaryFieldAt(e.Location);
        HighlightField(fieldName);
        if (fieldName is not null)
        {
            FieldSelected?.Invoke(this, fieldName);
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        string? fieldName = ResolvePrimaryFieldAt(e.Location);
        if (fieldName is not null)
        {
            HighlightField(fieldName);
            FieldActivated?.Invoke(this, fieldName);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredByte = -1;
        Cursor = Cursors.Default;
        _toolTip.Hide(this);
        Invalidate();
    }

    private string? ResolvePrimaryFieldAt(Point location)
    {
        int byteIndex = HitTestByte(location);
        if (byteIndex < 0 || byteIndex >= _cells.Count)
        {
            return null;
        }

        ByteOccupancyCell cell = _cells[byteIndex];
        ByteFieldUsage? primary = cell.Usages.FirstOrDefault(static u => !u.IsViewOnly) ?? cell.Usages.FirstOrDefault();
        return primary?.Field.Name;
    }

    private void DrawCell(
        Graphics g,
        ByteOccupancyCell cell,
        Rectangle rect,
        UiTheme.Palette palette,
        Font headerFont,
        Font bitFont,
        Pen normalPen,
        Pen viewPen,
        Pen conflictPen,
        Pen accentPen)
    {
        bool onlyView = cell.Usages.Count > 0 && cell.Usages.All(static u => u.IsViewOnly);
        ByteFieldUsage? primary = cell.Usages.FirstOrDefault(static u => !u.IsViewOnly) ?? cell.Usages.FirstOrDefault();
        bool matchesSelectedField = !string.IsNullOrEmpty(_selectedFieldName)
            && cell.Usages.Any(u => string.Equals(u.Field.Name, _selectedFieldName, StringComparison.OrdinalIgnoreCase));

        Color[] fieldColors = UiTheme.IsDark ? DarkFieldPalette : LightFieldPalette;
        Color fill = palette.Panel;
        if (cell.HasConflict)
        {
            fill = palette.Error.Back;
        }
        else if (onlyView)
        {
            fill = UiTheme.Blend(palette.Panel, palette.Header, 0.7f);
        }
        else if (primary is not null && _fieldColorIndex.TryGetValue(primary.Field.Name, out int colorIdx))
        {
            fill = fieldColors[colorIdx % fieldColors.Length];
        }

        if (matchesSelectedField && !cell.HasConflict)
        {
            fill = UiTheme.Blend(fill, palette.Accent, UiTheme.IsDark ? 0.22f : 0.14f);
        }

        using (GraphicsPath path = UiTheme.CreateRoundedRect(rect, 4))
        {
            using (var brush = new SolidBrush(fill))
            {
                g.FillPath(brush, path);
            }

            Pen border = cell.HasConflict
                ? conflictPen
                : (cell.ByteIndex == _hoveredByte || matchesSelectedField
                    ? accentPen
                    : (onlyView ? viewPen : normalPen));
            g.DrawPath(border, path);
        }

        // 顶部左：字节编号；右：状态标签（冲突 / 视图）
        TextRenderer.DrawText(
            g,
            $"B{cell.ByteIndex}",
            headerFont,
            new Rectangle(rect.X + 4, rect.Y + 3, rect.Width - 8, 14),
            cell.HasConflict ? palette.Error.Fore : palette.Muted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix);

        if (cell.HasConflict)
        {
            TextRenderer.DrawText(
                g,
                "冲突",
                bitFont,
                new Rectangle(rect.X + 4, rect.Y + 3, rect.Width - 8, 14),
                palette.Error.Fore,
                TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
        }
        else if (onlyView)
        {
            TextRenderer.DrawText(
                g,
                "视图",
                bitFont,
                new Rectangle(rect.X + 4, rect.Y + 3, rect.Width - 8, 14),
                palette.Active.Fore,
                TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPrefix);
        }

        // 中部：字段名摘要
        string summary = BuildCellSummary(cell);
        Rectangle bodyRect = new(rect.X + 4, rect.Y + 17, rect.Width - 8, 22);
        TextRenderer.DrawText(
            g,
            summary,
            Font,
            bodyRect,
            cell.Usages.Count == 0 ? palette.Muted : palette.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // 底部：8 位 Bit 条
        bool hasBits = cell.Usages.Any(static u => u.IsBit);
        if (hasBits)
        {
            DrawBitStrip(g, cell, rect, palette, bitFont);
        }
        else if (primary is not null)
        {
            TextRenderer.DrawText(
                g,
                primary.Field.DataType.ToString(),
                bitFont,
                new Rectangle(rect.X + 4, rect.Bottom - 15, rect.Width - 8, 13),
                palette.Muted,
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private static void DrawBitStrip(Graphics g, ByteOccupancyCell cell, Rectangle rect, UiTheme.Palette palette, Font bitFont)
    {
        int stripWidth = (rect.Width - 8) / 8;
        int startX = rect.X + 4;
        int y = rect.Bottom - 15;

        for (int b = 7; b >= 0; b--)
        {
            int col = 7 - b;
            Rectangle slot = new(startX + col * stripWidth, y, Math.Max(6, stripWidth - 1), 11);
            int bitMatches = cell.Usages.Count(u => u.IsBit && u.BitInByte == b);

            Color slotBack = bitMatches switch
            {
                0 => palette.Panel,
                1 => palette.Ready.Back,
                _ => palette.Error.Back,
            };

            Color slotFore = bitMatches switch
            {
                0 => palette.Muted,
                1 => palette.Ready.Fore,
                _ => palette.Error.Fore,
            };

            using var slotBrush = new SolidBrush(slotBack);
            g.FillRectangle(slotBrush, slot);
            TextRenderer.DrawText(
                g,
                b.ToString(),
                bitFont,
                slot,
                slotFore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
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
            sb.AppendLine($"冲突：{cell.ConflictReason}");
        }

        sb.Append("（单击高亮所属字段，双击跳转编辑）");
        return sb.ToString().TrimEnd();
    }

    private void RecalculateMetrics()
    {
        int available = Math.Max(0, ClientSize.Width - PaddingPx * 2 - RowHeaderWidth - 8);
        if (available <= 0)
        {
            _effectiveBytesPerRow = DefaultBytesPerRow;
            _effectiveCellWidth = BaseCellWidth;
            return;
        }

        int fit16 = (available - (DefaultBytesPerRow - 1) * CellGap) / DefaultBytesPerRow;
        if (fit16 >= MinCompactCellWidth)
        {
            // 在 1280px 的协议管理窗体下自适应压缩列宽，确保 B0~B15 单行完整展示不截断。
            _effectiveBytesPerRow = DefaultBytesPerRow;
            _effectiveCellWidth = Math.Min(BaseCellWidth, fit16);
        }
        else
        {
            int perRow = Math.Max(4, (available + CellGap) / (MinCompactCellWidth + CellGap));
            _effectiveBytesPerRow = Math.Min(DefaultBytesPerRow, perRow);
            _effectiveCellWidth = Math.Clamp((available - (_effectiveBytesPerRow - 1) * CellGap) / _effectiveBytesPerRow, MinCompactCellWidth, BaseCellWidth);
        }
    }

    private void UpdateScrollBounds()
    {
        if (_cells.Count == 0)
        {
            AutoScrollMinSize = Size.Empty;
            return;
        }

        RecalculateMetrics();
        int rows = (_cells.Count + _effectiveBytesPerRow - 1) / _effectiveBytesPerRow;
        int totalWidth = PaddingPx * 2 + RowHeaderWidth + _effectiveBytesPerRow * (_effectiveCellWidth + CellGap);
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

        int colStep = _effectiveCellWidth + CellGap;
        int rowStep = CellHeight + CellGap;
        int col = x / colStep;
        int row = y / rowStep;

        if (col < 0 || col >= _effectiveBytesPerRow || x % colStep >= _effectiveCellWidth || y % rowStep >= CellHeight)
        {
            return -1;
        }

        int index = row * _effectiveBytesPerRow + col;
        return index >= 0 && index < _cells.Count ? index : -1;
    }
}
