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
        DrawHoverNeighborEdges(graphics, state.Viewport, nodeByNo, state.Layout.Edges, state.HoveredStationNo);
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

    private const float SafeCoordLimit = 32000f;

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
            if (s.Width < 10f || s.Height < 10f || !TryToSafeRectangle(s, out Rectangle rect))
            {
                continue;
            }

            using GraphicsPath path = UiTheme.CreateRoundedRect(rect, 8);
            g.FillPath(fillBrush, path);
            g.DrawPath(borderPen, path);

            if (rect.Width >= 48 && rect.Height >= 24)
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
        // 非路径/未选中边默认降低不透明度（alpha=82），提升大规模产线拓扑可读性。
        Color baseRgb = UiTheme.Blend(UiTheme.Colors.Muted, UiTheme.Colors.Line, 0.25f);
        Color edgeColor = Color.FromArgb(82, baseRgb);
        using var pen = new Pen(edgeColor, Math.Clamp(1.3f * viewport.Zoom, 1.0f, 2.0f));
        using var arrowBrush = new SolidBrush(edgeColor);

        HashSet<(string From, string To)> edgeSet = new(edges.Count);
        foreach (TopologyEdgeLayout e in edges)
        {
            edgeSet.Add((e.FromStationNo, e.ToStationNo));
        }

        float bidirectionalOffset = Math.Clamp(5.0f * viewport.Zoom, 3.0f, 8.0f);

        foreach (TopologyEdgeLayout edge in edges)
        {
            if (!nodeByNo.TryGetValue(edge.FromStationNo, out TopologyNodeLayout? from)
                || !nodeByNo.TryGetValue(edge.ToStationNo, out TopologyNodeLayout? to))
            {
                continue;
            }

            bool hasReverse = edgeSet.Contains((edge.ToStationNo, edge.FromStationNo));
            DrawDirectedSegment(
                g,
                viewport,
                from.Bounds,
                to.Bounds,
                pen,
                arrowBrush,
                arrowSize: Math.Clamp(6.5f * viewport.Zoom, 4.5f, 9f),
                lateralOffset: hasReverse ? bidirectionalOffset : 0f,
                allowOrthogonal: true);
        }
    }

    private static void DrawHoverNeighborEdges(
        Graphics g,
        TopologyViewport viewport,
        Dictionary<string, TopologyNodeLayout> nodeByNo,
        IReadOnlyList<TopologyEdgeLayout> edges,
        string? hoveredStationNo)
    {
        if (string.IsNullOrEmpty(hoveredStationNo))
        {
            return;
        }

        Color upstreamColor = UiTheme.IsDark ? Color.FromArgb(0x4E, 0xD1, 0xB8) : Color.FromArgb(0x18, 0x8F, 0x7A);
        Color downstreamColor = UiTheme.Colors.Accent;
        float stroke = Math.Clamp(2.5f * viewport.Zoom, 1.8f, 3.8f);
        float arrowSize = Math.Clamp(8.0f * viewport.Zoom, 5.5f, 11.0f);

        using var upPen = new Pen(upstreamColor, stroke);
        using var upBrush = new SolidBrush(upstreamColor);
        using var downPen = new Pen(downstreamColor, stroke);
        using var downBrush = new SolidBrush(downstreamColor);

        foreach (TopologyEdgeLayout edge in edges)
        {
            bool isUpstream = string.Equals(edge.ToStationNo, hoveredStationNo, StringComparison.Ordinal);
            bool isDownstream = string.Equals(edge.FromStationNo, hoveredStationNo, StringComparison.Ordinal);
            if (!isUpstream && !isDownstream)
            {
                continue;
            }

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
                isUpstream ? upPen : downPen,
                isUpstream ? upBrush : downBrush,
                arrowSize,
                allowOrthogonal: true);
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
            using var crossPen = new Pen(errorColor, 2.2f);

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
                    if (IsSafeCoord(mx) && IsSafeCoord(my))
                    {
                        g.DrawLine(crossPen, mx - 5, my - 5, mx + 5, my + 5);
                        g.DrawLine(crossPen, mx + 5, my - 5, mx - 5, my + 5);
                    }
                }
            }
        }
    }

    private static void DrawDynamicNodes(Graphics g, in TopologyRenderState state)
    {
        UiTheme.Palette p = UiTheme.Colors;
        Rectangle viewRect = new(0, 0, state.SurfaceSize.Width, state.SurfaceSize.Height);

        using var manualHatch = new HatchBrush(HatchStyle.LightUpwardDiagonal, Color.FromArgb(42, p.Warning.Fore), Color.Transparent);
        using var warnOuterPen = new Pen(p.Warning.Fore, 2f);
        using var accentDotBrush = new SolidBrush(p.Accent);
        using var manualBadgeBrush = new SolidBrush(p.Warning.Fore);
        using var fillBrush = new SolidBrush(p.Surface);
        using var borderPen = new Pen(p.Line, 1.3f);

        HashSet<string>? expectedSet = state.Highlight.ExpectedPathNodes.Count > 0
            ? new HashSet<string>(state.Highlight.ExpectedPathNodes, StringComparer.Ordinal)
            : null;

        HashSet<string>? upstreamNeighbors = null;
        HashSet<string>? downstreamNeighbors = null;
        if (!string.IsNullOrEmpty(state.HoveredStationNo))
        {
            upstreamNeighbors = new HashSet<string>(StringComparer.Ordinal);
            downstreamNeighbors = new HashSet<string>(StringComparer.Ordinal);
            foreach (TopologyEdgeLayout edge in state.Layout.Edges)
            {
                if (string.Equals(edge.ToStationNo, state.HoveredStationNo, StringComparison.Ordinal))
                {
                    upstreamNeighbors.Add(edge.FromStationNo);
                }

                if (string.Equals(edge.FromStationNo, state.HoveredStationNo, StringComparison.Ordinal))
                {
                    downstreamNeighbors.Add(edge.ToStationNo);
                }
            }
        }
        Color upstreamAccent = UiTheme.IsDark ? Color.FromArgb(0x4E, 0xD1, 0xB8) : Color.FromArgb(0x18, 0x8F, 0x7A);

        foreach (TopologyNodeLayout node in state.Layout.Nodes)
        {
            TopologyRect s = state.Viewport.WorldToScreen(node.Bounds);
            TopologyRect clampedSize = new(s.X, s.Y, Math.Max(4f, s.Width), Math.Max(4f, s.Height));
            if (!TryToSafeRectangle(clampedSize, out Rectangle rect) || !rect.IntersectsWith(viewRect))
            {
                continue;
            }

            bool hasSnapshot = state.Snapshots.TryGetValue(node.StationNo, out StationSnapshot snap)
                || state.Snapshots.TryGetValue(node.PrimaryStationNo, out snap);

            (Color fill, Color border, Color text) = ResolveNodeColors(hasSnapshot, in snap);

            int radius = Math.Clamp((int)Math.Round(Math.Min(rect.Width, rect.Height) * 0.18), 2, 8);
            using GraphicsPath path = UiTheme.CreateRoundedRect(rect, radius);

            fillBrush.Color = fill;
            g.FillPath(fillBrush, path);

            // 手动模式附加浅斜纹纹理，方便色弱或远距识别。
            if (hasSnapshot && snap.Manual && rect.Width >= 14 && rect.Height >= 12)
            {
                g.FillPath(manualHatch, path);
            }

            float borderWidth = 1.3f;
            bool isSelected = string.Equals(node.StationNo, state.SelectedStationNo, StringComparison.Ordinal);
            bool isHovered = string.Equals(node.StationNo, state.HoveredStationNo, StringComparison.Ordinal);
            bool isBroken = state.Highlight.BrokenNodes.Contains(node.StationNo);
            bool isBlocked = state.Highlight.BlockedNodes.Contains(node.StationNo);
            bool isExpected = expectedSet is not null && expectedSet.Contains(node.StationNo);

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
                borderWidth = 2.2f;
            }
            else if (upstreamNeighbors is not null && upstreamNeighbors.Contains(node.StationNo))
            {
                border = upstreamAccent;
                borderWidth = 2.0f;
            }
            else if (downstreamNeighbors is not null && downstreamNeighbors.Contains(node.StationNo))
            {
                border = p.Accent;
                borderWidth = 2.0f;
            }

            borderPen.Color = border;
            borderPen.Width = borderWidth;
            borderPen.DashStyle = isBroken ? DashStyle.Dash : DashStyle.Solid;
            g.DrawPath(borderPen, path);

            // 堵塞点叠加外警告框；断裂点叠加红色外框。
            if (isBlocked && rect.Width >= 12)
            {
                Rectangle outer = Rectangle.Inflate(rect, 3, 3);
                using GraphicsPath outerPath = UiTheme.CreateRoundedRect(outer, radius + 2);
                g.DrawPath(warnOuterPen, outerPath);
            }

            // 右上角有货微缩托盘圆角矩形图标与圆角手动 M 徽标
            if (hasSnapshot && rect.Width >= 18 && rect.Height >= 14)
            {
                if (snap.Loaded)
                {
                    int pw = Math.Clamp(rect.Width / 5, 7, 13);
                    int ph = Math.Clamp(rect.Height / 5, 5, 9);
                    Rectangle palletRect = new(rect.Right - pw - 4, rect.Top + 4, pw, ph);
                    using var palletPath = UiTheme.CreateRoundedRect(palletRect, 2);
                    using var palletBorder = new Pen(p.Surface, 1f);
                    g.FillPath(accentDotBrush, palletPath);
                    g.DrawPath(palletBorder, palletPath);
                }

                if (snap.Manual && rect.Width >= 32 && rect.Height >= 18)
                {
                    Rectangle mRect = new(rect.Right - 17, rect.Bottom - 16, 14, 13);
                    using var badgePath = UiTheme.CreateRoundedRect(mRect, 3);
                    g.FillPath(manualBadgeBrush, badgePath);
                    TextRenderer.DrawText(
                        g,
                        "M",
                        UiTheme.SmallFont,
                        mRect,
                        p.Surface,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }

            // 站台号与第二行状态/任务摘要（600+ 节点缩小时跳过不可读小字以降低绘制开销）
            if (rect.Width >= 34 && rect.Height >= 16)
            {
                bool showSubLine = hasSnapshot && rect.Width >= 56 && rect.Height >= 32;
                Rectangle titleRect = showSubLine
                    ? new Rectangle(rect.X + 3, rect.Y + 3, rect.Width - 6, rect.Height / 2)
                    : new Rectangle(rect.X + 2, rect.Y + 2, rect.Width - 4, rect.Height - 4);

                TextRenderer.DrawText(
                    g,
                    node.StationNo,
                    rect.Width >= 64 ? UiTheme.UiFontBold : UiTheme.SmallFont,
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
        float arrowSize,
        float lateralOffset = 0f,
        bool allowOrthogonal = false)
    {
        TopologyPoint startCenter = viewport.WorldToScreen(new TopologyPoint(fromWorld.CenterX, fromWorld.CenterY));
        TopologyPoint endCenter = viewport.WorldToScreen(new TopologyPoint(toWorld.CenterX, toWorld.CenterY));
        if (!IsSafeCoord(startCenter.X) || !IsSafeCoord(startCenter.Y)
            || !IsSafeCoord(endCenter.X) || !IsSafeCoord(endCenter.Y))
        {
            return;
        }

        float dx = endCenter.X - startCenter.X;
        float dy = endCenter.Y - startCenter.Y;
        float dist = MathF.Sqrt((dx * dx) + (dy * dy));
        if (dist < 2f || !float.IsFinite(dist))
        {
            return;
        }

        TopologyRect fromScreen = viewport.WorldToScreen(fromWorld);
        TopologyRect toScreen = viewport.WorldToScreen(toWorld);

        PointF pStart = ClipFromCenter(startCenter, fromScreen, dx, dy);
        PointF pEnd = ClipFromCenter(endCenter, toScreen, -dx, -dy);

        if (lateralOffset != 0f)
        {
            float nx = -dy / dist;
            float ny = dx / dist;
            pStart = new PointF(pStart.X + (nx * lateralOffset), pStart.Y + (ny * lateralOffset));
            pEnd = new PointF(pEnd.X + (nx * lateralOffset), pEnd.Y + (ny * lateralOffset));
        }

        if (!IsSafeCoord(pStart.X) || !IsSafeCoord(pStart.Y)
            || !IsSafeCoord(pEnd.X) || !IsSafeCoord(pEnd.Y))
        {
            return;
        }

        float segDx = pEnd.X - pStart.X;
        float segDy = pEnd.Y - pStart.Y;
        float segDist = MathF.Sqrt((segDx * segDx) + (segDy * segDy));
        if (segDist < 4f || !float.IsFinite(segDist))
        {
            return;
        }

        float ux;
        float uy;

        // 跨区/长边（|dx|>30 && |dy|>30）采用曼哈顿正交折线（L/Z 形）提升可读性。
        if (allowOrthogonal && MathF.Abs(segDx) > 30f && MathF.Abs(segDy) > 30f)
        {
            float midX = (pStart.X + pEnd.X) * 0.5f;
            float midY = (pStart.Y + pEnd.Y) * 0.5f;
            PointF[] ortho = MathF.Abs(segDx) >= MathF.Abs(segDy)
                ? [pStart, new(midX, pStart.Y), new(midX, pEnd.Y), pEnd]
                : [pStart, new(pStart.X, midY), new(pEnd.X, midY), pEnd];

            g.DrawLines(pen, ortho);

            PointF prev = ortho[^2];
            float adx = pEnd.X - prev.X;
            float ady = pEnd.Y - prev.Y;
            float adist = MathF.Sqrt((adx * adx) + (ady * ady));
            if (adist > 0.1f)
            {
                ux = adx / adist;
                uy = ady / adist;
            }
            else
            {
                ux = segDx / segDist;
                uy = segDy / segDist;
            }
        }
        else
        {
            g.DrawLine(pen, pStart, pEnd);
            ux = segDx / segDist;
            uy = segDy / segDist;
        }

        PointF tip = pEnd;
        PointF left = new(
            tip.X - (ux * arrowSize) - (uy * arrowSize * 0.45f),
            tip.Y - (uy * arrowSize) + (ux * arrowSize * 0.45f));
        PointF right = new(
            tip.X - (ux * arrowSize) + (uy * arrowSize * 0.45f),
            tip.Y - (uy * arrowSize) - (ux * arrowSize * 0.45f));

        g.FillPolygon(arrowBrush, [tip, left, right]);
    }

    private static bool IsSafeCoord(float value)
        => float.IsFinite(value) && value is >= -SafeCoordLimit and <= SafeCoordLimit;

    private static bool TryToSafeRectangle(TopologyRect s, out Rectangle rect)
    {
        if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Width) || !float.IsFinite(s.Height))
        {
            rect = Rectangle.Empty;
            return false;
        }

        float left = Math.Clamp(s.X, -SafeCoordLimit, SafeCoordLimit);
        float top = Math.Clamp(s.Y, -SafeCoordLimit, SafeCoordLimit);
        float right = Math.Clamp(s.Right, -SafeCoordLimit, SafeCoordLimit);
        float bottom = Math.Clamp(s.Bottom, -SafeCoordLimit, SafeCoordLimit);
        if (right <= left || bottom <= top)
        {
            rect = Rectangle.Empty;
            return false;
        }

        rect = Rectangle.Round(new RectangleF(left, top, right - left, bottom - top));
        return rect.Width > 0 && rect.Height > 0;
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
