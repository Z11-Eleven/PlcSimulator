using System.Drawing.Drawing2D;
using PlcSimulator.App.Shared;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Devices.Topology;

namespace PlcSimulator.App.Conveyor.Topology;

/// <summary>
/// 原生 WinForms GDI+ 拓扑渲染器：
/// 将网格、分区底色块与基础有向连线缓存至离屏位图，仅在视口/主题/布局变更时重建；
/// 节点实时状态填充、托盘标记、选中/悬停与路径诊断高亮在动态层按节拍增量绘制。
/// </summary>
public sealed class GdiTopologyCanvasRenderer : ITopologyCanvasRenderer
{
    private Bitmap? _staticCache;
    private TopologyLayoutModel? _cachedLayout;
    private Size _cachedSize;
    private float _cachedZoom;
    private float _cachedOffsetX;
    private float _cachedOffsetY;
    private bool _cachedShowZones;
    private AppTheme _cachedTheme;
    private bool _staticDirty = true;

    public void InvalidateStaticLayer() => _staticDirty = true;

    public void Render(Graphics graphics, in TopologyRenderState state)
    {
        ArgumentNullException.ThrowIfNull(graphics);

        if (state.SurfaceSize.Width <= 0 || state.SurfaceSize.Height <= 0)
        {
            return;
        }

        EnsureStaticLayer(in state);

        if (_staticCache is not null)
        {
            graphics.DrawImageUnscaled(_staticCache, 0, 0);
        }
        else
        {
            graphics.Clear(UiTheme.Colors.Panel);
        }

        if (state.Layout.Nodes.Count == 0)
        {
            DrawEmptyMessage(graphics, state.SurfaceSize);
            return;
        }

        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Dictionary<string, TopologyNodeLayout> nodeByNo = BuildNodeLookup(state.Layout);

        DrawHighlightEdges(graphics, state.Viewport, nodeByNo, state.Highlight);
        DrawDynamicNodes(graphics, in state);
    }

    public void Dispose()
    {
        _staticCache?.Dispose();
        _staticCache = null;
    }

    private void EnsureStaticLayer(in TopologyRenderState state)
    {
        bool unchanged = !_staticDirty
            && _staticCache is not null
            && ReferenceEquals(_cachedLayout, state.Layout)
            && _cachedSize == state.SurfaceSize
            && Math.Abs(_cachedZoom - state.Viewport.Zoom) < 0.0001f
            && Math.Abs(_cachedOffsetX - state.Viewport.OffsetX) < 0.01f
            && Math.Abs(_cachedOffsetY - state.Viewport.OffsetY) < 0.01f
            && _cachedShowZones == state.ShowZones
            && _cachedTheme == state.Theme;

        if (unchanged)
        {
            return;
        }

        _staticCache?.Dispose();
        _staticCache = new Bitmap(state.SurfaceSize.Width, state.SurfaceSize.Height);

        using Graphics g = Graphics.FromImage(_staticCache);
        g.Clear(UiTheme.Colors.Panel);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        DrawGrid(g, state.Viewport, state.SurfaceSize);

        if (state.ShowZones && state.Layout.Zones.Count > 0)
        {
            DrawZones(g, state.Viewport, state.Layout.Zones);
        }

        Dictionary<string, TopologyNodeLayout> nodeByNo = BuildNodeLookup(state.Layout);
        DrawBaseEdges(g, state.Viewport, nodeByNo, state.Layout.Edges);

        _cachedLayout = state.Layout;
        _cachedSize = state.SurfaceSize;
        _cachedZoom = state.Viewport.Zoom;
        _cachedOffsetX = state.Viewport.OffsetX;
        _cachedOffsetY = state.Viewport.OffsetY;
        _cachedShowZones = state.ShowZones;
        _cachedTheme = state.Theme;
        _staticDirty = false;
    }

    private static void DrawGrid(Graphics g, TopologyViewport viewport, Size size)
    {
        float worldStep = viewport.Zoom < 0.45f ? 160f : (viewport.Zoom < 0.9f ? 80f : 40f);
        float screenStep = worldStep * viewport.Zoom;
        if (screenStep < 14f)
        {
            return;
        }

        Color gridColor = UiTheme.Blend(UiTheme.Colors.Panel, UiTheme.Colors.Line, 0.45f);
        using var pen = new Pen(gridColor, 1f);

        float startX = viewport.OffsetX % screenStep;
        if (startX < 0) startX += screenStep;
        for (float x = startX; x < size.Width; x += screenStep)
        {
            g.DrawLine(pen, x, 0, x, size.Height);
        }

        float startY = viewport.OffsetY % screenStep;
        if (startY < 0) startY += screenStep;
        for (float y = startY; y < size.Height; y += screenStep)
        {
            g.DrawLine(pen, 0, y, size.Width, y);
        }
    }

    private static void DrawZones(Graphics g, TopologyViewport viewport, IReadOnlyList<TopologyZoneLayout> zones)
    {
        UiTheme.Palette p = UiTheme.Colors;
        Color zoneFill = UiTheme.Blend(p.Panel, p.Header, 0.72f);
        Color zoneBorder = UiTheme.Blend(p.Line, p.Accent, 0.22f);

        using var fillBrush = new SolidBrush(zoneFill);
        using var borderPen = new Pen(zoneBorder, 1.2f) { DashStyle = DashStyle.Dash };

        foreach (TopologyZoneLayout zone in zones)
        {
            TopologyRect s = viewport.WorldToScreen(zone.Bounds);
            if (s.Width < 10f || s.Height < 10f)
            {
                continue;
            }

            Rectangle rect = Rectangle.Round(new RectangleF(s.X, s.Y, s.Width, s.Height));
            using GraphicsPath path = UiTheme.CreateRoundedRect(rect, 8);
            g.FillPath(fillBrush, path);
            g.DrawPath(borderPen, path);

            if (s.Width >= 48f && s.Height >= 24f)
            {
                Rectangle titleRect = new(rect.X + 8, rect.Y + 4, Math.Max(10, rect.Width - 16), 18);
                TextRenderer.DrawText(
                    g,
                    $"分区 {zone.ZoneCode}",
                    UiTheme.SmallFont,
                    titleRect,
                    p.Muted,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }

    private static void DrawBaseEdges(
        Graphics g,
        TopologyViewport viewport,
        Dictionary<string, TopologyNodeLayout> nodeByNo,
        IReadOnlyList<TopologyEdgeLayout> edges)
    {
        Color edgeColor = UiTheme.Blend(UiTheme.Colors.Muted, UiTheme.Colors.Line, 0.35f);
        using var pen = new Pen(edgeColor, Math.Clamp(1.4f * viewport.Zoom, 1.0f, 2.2f));
        using var arrowBrush = new SolidBrush(edgeColor);

        foreach (TopologyEdgeLayout edge in edges)
        {
            if (!nodeByNo.TryGetValue(edge.FromStationNo, out TopologyNodeLayout? from)
                || !nodeByNo.TryGetValue(edge.ToStationNo, out TopologyNodeLayout? to))
            {
                continue;
            }

            DrawDirectedSegment(
                g,
                viewport,
                from.Bounds,
                to.Bounds,
                pen,
                arrowBrush,
                arrowSize: Math.Clamp(6.5f * viewport.Zoom, 4.5f, 9f));
        }
    }

    private static void DrawHighlightEdges(
        Graphics g,
        TopologyViewport viewport,
        Dictionary<string, TopologyNodeLayout> nodeByNo,
        TopologyHighlightOverlay highlight)
    {
        if (highlight.IsEmpty)
        {
            return;
        }

        if (highlight.ExpectedPathEdges.Count > 0)
        {
            Color pathColor = UiTheme.Colors.Accent;
            using var pen = new Pen(pathColor, Math.Clamp(3.2f * viewport.Zoom, 2.2f, 5.0f));
            using var brush = new SolidBrush(pathColor);

            foreach (TopologyEdgeKey edge in highlight.ExpectedPathEdges)
            {
                if (nodeByNo.TryGetValue(edge.FromStationNo, out TopologyNodeLayout? from)
                    && nodeByNo.TryGetValue(edge.ToStationNo, out TopologyNodeLayout? to))
                {
                    DrawDirectedSegment(g, viewport, from.Bounds, to.Bounds, pen, brush, Math.Clamp(9f * viewport.Zoom, 6f, 12f));
                }
            }
        }

        if (highlight.BrokenEdges.Count > 0)
        {
            Color errorColor = UiTheme.Colors.Error.Fore;
            using var pen = new Pen(errorColor, Math.Clamp(3.0f * viewport.Zoom, 2.0f, 4.5f))
            {
                DashStyle = DashStyle.Dash,
            };
            using var brush = new SolidBrush(errorColor);

            foreach (TopologyEdgeKey edge in highlight.BrokenEdges)
            {
                if (nodeByNo.TryGetValue(edge.FromStationNo, out TopologyNodeLayout? from)
                    && nodeByNo.TryGetValue(edge.ToStationNo, out TopologyNodeLayout? to))
                {
                    DrawDirectedSegment(g, viewport, from.Bounds, to.Bounds, pen, brush, Math.Clamp(8.5f * viewport.Zoom, 5.5f, 11f));

                    // 在断裂边中点绘制醒目红色 X 标记。
                    TopologyPoint p1 = viewport.WorldToScreen(new TopologyPoint(from.Bounds.CenterX, from.Bounds.CenterY));
                    TopologyPoint p2 = viewport.WorldToScreen(new TopologyPoint(to.Bounds.CenterX, to.Bounds.CenterY));
                    float mx = (p1.X + p2.X) * 0.5f;
                    float my = (p1.Y + p2.Y) * 0.5f;
                    using var crossPen = new Pen(errorColor, 2.2f);
                    g.DrawLine(crossPen, mx - 5, my - 5, mx + 5, my + 5);
                    g.DrawLine(crossPen, mx + 5, my - 5, mx - 5, my + 5);
                }
            }
        }
    }

    private static void DrawDynamicNodes(Graphics g, in TopologyRenderState state)
    {
        UiTheme.Palette p = UiTheme.Colors;
        Rectangle viewRect = new(0, 0, state.SurfaceSize.Width, state.SurfaceSize.Height);

        foreach (TopologyNodeLayout node in state.Layout.Nodes)
        {
            TopologyRect s = state.Viewport.WorldToScreen(node.Bounds);
            Rectangle rect = Rectangle.Round(new RectangleF(s.X, s.Y, Math.Max(4f, s.Width), Math.Max(4f, s.Height)));
            if (!rect.IntersectsWith(viewRect))
            {
                continue;
            }

            bool hasSnapshot = state.Snapshots.TryGetValue(node.StationNo, out StationSnapshot snap)
                || state.Snapshots.TryGetValue(node.PrimaryStationNo, out snap);

            (Color fill, Color border, Color text) = ResolveNodeColors(hasSnapshot, in snap);

            int radius = Math.Clamp((int)Math.Round(Math.Min(rect.Width, rect.Height) * 0.18), 2, 8);
            using GraphicsPath path = UiTheme.CreateRoundedRect(rect, radius);

            using (var fillBrush = new SolidBrush(fill))
            {
                g.FillPath(fillBrush, path);
            }

            // 手动模式附加浅斜纹纹理，方便色弱或远距识别。
            if (hasSnapshot && snap.Manual && rect.Width >= 14 && rect.Height >= 12)
            {
                Color stripe = Color.FromArgb(42, p.Warning.Fore);
                using var hatch = new HatchBrush(HatchStyle.LightUpwardDiagonal, stripe, Color.Transparent);
                g.FillPath(hatch, path);
            }

            float borderWidth = 1.3f;
            bool isSelected = string.Equals(node.StationNo, state.SelectedStationNo, StringComparison.Ordinal);
            bool isHovered = string.Equals(node.StationNo, state.HoveredStationNo, StringComparison.Ordinal);
            bool isBroken = state.Highlight.BrokenNodes.Contains(node.StationNo);
            bool isBlocked = state.Highlight.BlockedNodes.Contains(node.StationNo);
            bool isExpected = state.Highlight.ExpectedPathNodes.Contains(node.StationNo, StringComparer.Ordinal);

            if (isSelected)
            {
                border = p.Accent;
                borderWidth = 2.6f;
            }
            else if (isBroken)
            {
                border = p.Error.Fore;
                borderWidth = 2.4f;
            }
            else if (isBlocked)
            {
                border = p.Warning.Fore;
                borderWidth = 2.4f;
            }
            else if (isExpected)
            {
                border = p.Accent;
                borderWidth = 2.0f;
            }
            else if (isHovered)
            {
                border = p.Accent;
                borderWidth = 1.9f;
            }

            using (var borderPen = new Pen(border, borderWidth))
            {
                if (isBroken)
                {
                    borderPen.DashStyle = DashStyle.Dash;
                }

                g.DrawPath(borderPen, path);
            }

            // 堵塞点叠加外警告框；断裂点叠加红色外框。
            if (isBlocked && rect.Width >= 12)
            {
                Rectangle outer = Rectangle.Inflate(rect, 3, 3);
                using var warnPen = new Pen(p.Warning.Fore, 2f);
                using GraphicsPath outerPath = UiTheme.CreateRoundedRect(outer, radius + 2);
                g.DrawPath(warnPen, outerPath);
            }

            // 右上角有货托盘圆点或手动徽标
            if (hasSnapshot && rect.Width >= 16 && rect.Height >= 14)
            {
                if (snap.Loaded)
                {
                    int dot = Math.Clamp(rect.Height / 5, 5, 9);
                    Rectangle dotRect = new(rect.Right - dot - 4, rect.Top + 4, dot, dot);
                    using var dotBrush = new SolidBrush(p.Accent);
                    g.FillEllipse(dotBrush, dotRect);
                }

                if (snap.Manual && rect.Width >= 28)
                {
                    Rectangle mRect = new(rect.Right - 16, rect.Bottom - 15, 13, 12);
                    using var mBack = new SolidBrush(p.Warning.Fore);
                    g.FillRectangle(mBack, mRect);
                    TextRenderer.DrawText(
                        g,
                        "M",
                        UiTheme.SmallFont,
                        mRect,
                        p.Surface,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }

            // 站台号与第二行状态/任务摘要
            if (rect.Width >= 26 && rect.Height >= 14)
            {
                bool showSubLine = hasSnapshot && rect.Width >= 46 && rect.Height >= 28;
                Rectangle titleRect = showSubLine
                    ? new Rectangle(rect.X + 3, rect.Y + 3, rect.Width - 6, rect.Height / 2)
                    : new Rectangle(rect.X + 2, rect.Y + 2, rect.Width - 4, rect.Height - 4);

                TextRenderer.DrawText(
                    g,
                    node.StationNo,
                    rect.Width >= 60 ? UiTheme.UiFontBold : UiTheme.SmallFont,
                    titleRect,
                    text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                if (showSubLine)
                {
                    string subText = !string.IsNullOrEmpty(snap.TaskDisplay)
                        ? $"#{snap.TaskDisplay}"
                        : snap.StateText;
                    Rectangle subRect = new(rect.X + 3, rect.Y + (rect.Height / 2), rect.Width - 6, (rect.Height / 2) - 2);
                    TextRenderer.DrawText(
                        g,
                        subText,
                        UiTheme.SmallFont,
                        subRect,
                        text,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }

            // 诊断起终点徽章
            if (string.Equals(node.StationNo, state.Highlight.FromStationNo, StringComparison.Ordinal))
            {
                DrawCornerBadge(g, rect.Left - 4, rect.Top - 8, "起", p.Accent, p.OnAccent);
            }
            else if (string.Equals(node.StationNo, state.Highlight.ToStationNo, StringComparison.Ordinal))
            {
                DrawCornerBadge(g, rect.Left - 4, rect.Top - 8, "终", p.Ready.Fore, p.Surface);
            }
        }
    }

    private static (Color Fill, Color Border, Color Text) ResolveNodeColors(bool hasSnapshot, in StationSnapshot snap)
    {
        UiTheme.Palette p = UiTheme.Colors;
        if (!hasSnapshot)
        {
            return (p.Surface, p.Line, p.Muted);
        }

        if (snap.State == StationState.Fault)
        {
            return (p.Error.Back, p.Error.Fore, p.Error.Fore);
        }

        if (snap.Manual)
        {
            return (p.Warning.Back, p.Warning.Fore, p.Warning.Fore);
        }

        return snap.State switch
        {
            StationState.Loaded => (p.Active.Back, p.Active.Fore, p.Active.Fore),
            StationState.Executing => (p.Ready.Back, p.Ready.Fore, p.Ready.Fore),
            StationState.WaitingDownstream => (p.Warning.Back, p.Warning.Fore, p.Warning.Fore),
            StationState.Transferring => (
                UiTheme.Blend(p.Ready.Back, p.Active.Back, 0.5f),
                UiTheme.Blend(p.Ready.Fore, p.Active.Fore, 0.5f),
                p.Ready.Fore),
            StationState.Done => (p.Active.Back, p.Accent, p.Active.Fore),
            _ => (p.Surface, p.Line, p.Text),
        };
    }

    private static void DrawDirectedSegment(
        Graphics g,
        TopologyViewport viewport,
        TopologyRect fromWorld,
        TopologyRect toWorld,
        Pen pen,
        Brush arrowBrush,
        float arrowSize)
    {
        TopologyPoint startCenter = viewport.WorldToScreen(new TopologyPoint(fromWorld.CenterX, fromWorld.CenterY));
        TopologyPoint endCenter = viewport.WorldToScreen(new TopologyPoint(toWorld.CenterX, toWorld.CenterY));

        float dx = endCenter.X - startCenter.X;
        float dy = endCenter.Y - startCenter.Y;
        float dist = MathF.Sqrt((dx * dx) + (dy * dy));
        if (dist < 2f)
        {
            return;
        }

        TopologyRect fromScreen = viewport.WorldToScreen(fromWorld);
        TopologyRect toScreen = viewport.WorldToScreen(toWorld);

        PointF pStart = ClipFromCenter(startCenter, fromScreen, dx, dy);
        PointF pEnd = ClipFromCenter(endCenter, toScreen, -dx, -dy);

        float segDx = pEnd.X - pStart.X;
        float segDy = pEnd.Y - pStart.Y;
        float segDist = MathF.Sqrt((segDx * segDx) + (segDy * segDy));
        if (segDist < 4f)
        {
            return;
        }

        g.DrawLine(pen, pStart, pEnd);

        float ux = segDx / segDist;
        float uy = segDy / segDist;
        PointF tip = pEnd;
        PointF left = new(
            tip.X - (ux * arrowSize) - (uy * arrowSize * 0.45f),
            tip.Y - (uy * arrowSize) + (ux * arrowSize * 0.45f));
        PointF right = new(
            tip.X - (ux * arrowSize) + (uy * arrowSize * 0.45f),
            tip.Y - (uy * arrowSize) - (ux * arrowSize * 0.45f));

        g.FillPolygon(arrowBrush, [tip, left, right]);
    }

    private static PointF ClipFromCenter(TopologyPoint center, TopologyRect box, float dx, float dy)
    {
        float halfW = Math.Max(2f, (box.Width * 0.5f) + 2f);
        float halfH = Math.Max(2f, (box.Height * 0.5f) + 2f);

        float tx = Math.Abs(dx) > 0.001f ? halfW / Math.Abs(dx) : float.MaxValue;
        float ty = Math.Abs(dy) > 0.001f ? halfH / Math.Abs(dy) : float.MaxValue;
        float t = Math.Min(tx, ty);
        return new PointF(center.X + (dx * t), center.Y + (dy * t));
    }

    private static void DrawCornerBadge(Graphics g, int x, int y, string text, Color back, Color fore)
    {
        Rectangle rect = new(x, y, 18, 16);
        using GraphicsPath path = UiTheme.CreateRoundedRect(rect, 4);
        using var brush = new SolidBrush(back);
        g.FillPath(brush, path);
        TextRenderer.DrawText(
            g,
            text,
            UiTheme.SmallFont,
            rect,
            fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private static void DrawEmptyMessage(Graphics g, Size size)
    {
        Rectangle rect = new(0, 0, size.Width, size.Height);
        TextRenderer.DrawText(
            g,
            "当前配置没有可显示的输送机站台",
            UiTheme.SectionFont,
            rect,
            UiTheme.Colors.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    private static Dictionary<string, TopologyNodeLayout> BuildNodeLookup(TopologyLayoutModel layout)
    {
        Dictionary<string, TopologyNodeLayout> map = new(layout.Nodes.Count, StringComparer.Ordinal);
        foreach (TopologyNodeLayout node in layout.Nodes)
        {
            map[node.StationNo] = node;
        }

        return map;
    }
}
