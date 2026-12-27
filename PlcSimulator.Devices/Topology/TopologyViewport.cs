namespace PlcSimulator.Devices.Topology;

/// <summary>
/// 2D 拓扑画布的纯数学视口控制器：
/// 负责世界坐标 ↔ 屏幕坐标转换、以光标为中心平滑缩放、平移、自适应居中与节点命中测试。
/// </summary>
public sealed class TopologyViewport
{
    public const float MinZoom = 0.15f;
    public const float MaxZoom = 4.0f;

    public float Zoom { get; private set; } = 1.0f;

    public float OffsetX { get; private set; }

    public float OffsetY { get; private set; }

    public TopologyPoint WorldToScreen(TopologyPoint world)
        => new((world.X * Zoom) + OffsetX, (world.Y * Zoom) + OffsetY);

    public TopologyRect WorldToScreen(TopologyRect rect)
        => new((rect.X * Zoom) + OffsetX, (rect.Y * Zoom) + OffsetY, rect.Width * Zoom, rect.Height * Zoom);

    public TopologyPoint ScreenToWorld(TopologyPoint screen)
    {
        float safeZoom = Math.Max(MinZoom, Zoom);
        return new TopologyPoint((screen.X - OffsetX) / safeZoom, (screen.Y - OffsetY) / safeZoom);
    }

    public void SetTransform(float zoom, float offsetX, float offsetY)
    {
        if (!float.IsFinite(zoom) || !float.IsFinite(offsetX) || !float.IsFinite(offsetY))
        {
            return;
        }

        Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        OffsetX = offsetX;
        OffsetY = offsetY;
    }

    public void PanBy(float deltaScreenX, float deltaScreenY)
    {
        if (!float.IsFinite(deltaScreenX) || !float.IsFinite(deltaScreenY))
        {
            return;
        }

        OffsetX += deltaScreenX;
        OffsetY += deltaScreenY;
    }

    /// <summary>以屏幕坐标 (<paramref name="anchorScreenX"/>, <paramref name="anchorScreenY"/>) 为中心缩放。</summary>
    public bool ZoomAt(float anchorScreenX, float anchorScreenY, float factor)
    {
        if (factor <= 0f
            || !float.IsFinite(factor)
            || !float.IsFinite(anchorScreenX)
            || !float.IsFinite(anchorScreenY))
        {
            return false;
        }

        float nextZoom = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(nextZoom - Zoom) < 0.0001f)
        {
            return false;
        }

        TopologyPoint anchorWorld = ScreenToWorld(new TopologyPoint(anchorScreenX, anchorScreenY));
        Zoom = nextZoom;
        OffsetX = anchorScreenX - (anchorWorld.X * Zoom);
        OffsetY = anchorScreenY - (anchorWorld.Y * Zoom);
        return true;
    }

    /// <summary>将指定世界区域居中并自适应缩放至当前视口内。</summary>
    public void FitBounds(TopologyRect worldBounds, float viewportWidth, float viewportHeight, float padding = 28f)
    {
        if (!float.IsFinite(viewportWidth)
            || !float.IsFinite(viewportHeight)
            || !float.IsFinite(padding)
            || !float.IsFinite(worldBounds.X)
            || !float.IsFinite(worldBounds.Y)
            || !float.IsFinite(worldBounds.Width)
            || !float.IsFinite(worldBounds.Height)
            || viewportWidth <= 1f
            || viewportHeight <= 1f
            || worldBounds.Width <= 0.01f
            || worldBounds.Height <= 0.01f)
        {
            Zoom = 1.0f;
            OffsetX = 0f;
            OffsetY = 0f;
            return;
        }

        float usableW = Math.Max(16f, viewportWidth - (padding * 2f));
        float usableH = Math.Max(16f, viewportHeight - (padding * 2f));

        float fitZoom = Math.Min(usableW / worldBounds.Width, usableH / worldBounds.Height);
        if (!float.IsFinite(fitZoom) || fitZoom <= 0f)
        {
            Zoom = 1.0f;
            OffsetX = 0f;
            OffsetY = 0f;
            return;
        }

        Zoom = Math.Clamp(fitZoom, MinZoom, MaxZoom);

        float nextOffsetX = (viewportWidth * 0.5f) - (worldBounds.CenterX * Zoom);
        float nextOffsetY = (viewportHeight * 0.5f) - (worldBounds.CenterY * Zoom);
        OffsetX = float.IsFinite(nextOffsetX) ? nextOffsetX : 0f;
        OffsetY = float.IsFinite(nextOffsetY) ? nextOffsetY : 0f;
    }

    /// <summary>根据屏幕像素坐标进行站台命中测试（后绘制节点优先，带小缩放容差）。</summary>
    public TopologyNodeLayout? HitTestNode(TopologyLayoutModel layout, float screenX, float screenY)
    {
        ArgumentNullException.ThrowIfNull(layout);

        TopologyPoint world = ScreenToWorld(new TopologyPoint(screenX, screenY));
        float tolerance = 4f / Math.Max(MinZoom, Zoom);

        for (int i = layout.Nodes.Count - 1; i >= 0; i--)
        {
            TopologyNodeLayout node = layout.Nodes[i];
            if (node.Bounds.Inflate(tolerance, tolerance).Contains(world.X, world.Y))
            {
                return node;
            }
        }

        return null;
    }
}
