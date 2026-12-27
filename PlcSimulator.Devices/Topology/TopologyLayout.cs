using PlcSimulator.Core.Configuration;

namespace PlcSimulator.Devices.Topology;

/// <summary>与 UI 框架无关的 2D 坐标点。</summary>
public readonly record struct TopologyPoint(float X, float Y);

/// <summary>与 UI 框架无关的 2D 矩形。</summary>
public readonly record struct TopologyRect(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;

    public float Bottom => Y + Height;

    public float CenterX => X + (Width * 0.5f);

    public float CenterY => Y + (Height * 0.5f);

    public bool Contains(float x, float y)
        => x >= X && x <= Right && y >= Y && y <= Bottom;

    public TopologyRect Inflate(float padX, float padY)
        => new(X - padX, Y - padY, Math.Max(0f, Width + (padX * 2f)), Math.Max(0f, Height + (padY * 2f)));
}

public sealed record TopologyNodeLayout(
    string DeviceId,
    string StationNo,
    string PrimaryStationNo,
    string Name,
    string ZoneCode,
    string Remark,
    string ArrowDirection,
    bool IsAlias,
    bool UsedFallbackLayout,
    TopologyRect Bounds);

public sealed record TopologyEdgeLayout(string FromStationNo, string ToStationNo);

public sealed record TopologyZoneLayout(string ZoneCode, TopologyRect Bounds);

/// <summary>2D 产线拓扑的纯逻辑布局模型（世界坐标系）。</summary>
public sealed record TopologyLayoutModel(
    IReadOnlyList<TopologyNodeLayout> Nodes,
    IReadOnlyList<TopologyEdgeLayout> Edges,
    IReadOnlyList<TopologyZoneLayout> Zones,
    TopologyRect WorldBounds,
    bool HasFallbackNodes)
{
    public static readonly TopologyLayoutModel Empty = new([], [], [], new TopologyRect(0f, 0f, 800f, 500f), false);

    public TopologyNodeLayout? FindNode(string stationNo)
        => Nodes.FirstOrDefault(n => string.Equals(n.StationNo, stationNo, StringComparison.Ordinal));

    public TopologyRect? ComputeBoundsForStations(IEnumerable<string> stationNos)
    {
        HashSet<string> set = new(stationNos, StringComparer.Ordinal);
        if (set.Count == 0)
        {
            return null;
        }

        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;
        bool found = false;

        foreach (TopologyNodeLayout node in Nodes)
        {
            if (!set.Contains(node.StationNo) && !set.Contains(node.PrimaryStationNo))
            {
                continue;
            }

            minX = Math.Min(minX, node.Bounds.X);
            minY = Math.Min(minY, node.Bounds.Y);
            maxX = Math.Max(maxX, node.Bounds.Right);
            maxY = Math.Max(maxY, node.Bounds.Bottom);
            found = true;
        }

        if (!found)
        {
            return null;
        }

        return new TopologyRect(minX, minY, Math.Max(1f, maxX - minX), Math.Max(1f, maxY - minY));
    }
}

/// <summary>
/// 将 <see cref="StationConfig"/> 坐标与 <see cref="StationTopology"/> 有向边归一化为整洁的 2D 世界布局。
/// 当部分或全部站台未设置有效坐标（如均为 0,0）时，自动按分区与拓扑序生成不重叠的网格排布。
/// </summary>
public static class TopologyLayoutBuilder
{
    private const float FallbackNodeWidth = 88f;
    private const float FallbackNodeHeight = 44f;
    private const float FallbackGapX = 34f;
    private const float FallbackGapY = 38f;
    private const int FallbackColumns = 8;
    private const float CanvasPadding = 48f;

    public static TopologyLayoutModel Build(IEnumerable<DeviceRuntime> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);

        List<StationInput> inputs = [];
        List<(string DeviceId, StationTopology Topology)> topologies = [];

        foreach (DeviceRuntime device in devices)
        {
            topologies.Add((device.Config.Id, device.Topology));
            foreach (StationRuntime station in device.Stations)
            {
                inputs.Add(new StationInput(
                    device.Config.Id,
                    station.Config,
                    station.PrimaryStationNo,
                    station.IsAlias));
            }
        }

        return BuildCore(inputs, topologies);
    }

    public static TopologyLayoutModel Build(
        string deviceId,
        IReadOnlyList<StationConfig> stations,
        StationTopology? topology = null)
    {
        ArgumentNullException.ThrowIfNull(stations);

        StationTopology resolved = topology ?? StationTopology.Build(stations);
        List<StationInput> inputs = [.. stations.Select(s => new StationInput(deviceId, s, s.StationNo, false))];
        return BuildCore(inputs, [(deviceId, resolved)]);
    }

    private static TopologyLayoutModel BuildCore(
        List<StationInput> inputs,
        List<(string DeviceId, StationTopology Topology)> topologies)
    {
        if (inputs.Count == 0)
        {
            return TopologyLayoutModel.Empty;
        }

        // 去重：重复站台号取最后一条，与 StationTopology.Build 口径一致。
        Dictionary<string, StationInput> uniqueByNo = new(StringComparer.Ordinal);
        List<string> order = [];
        foreach (StationInput input in inputs)
        {
            if (!uniqueByNo.ContainsKey(input.Config.StationNo))
            {
                order.Add(input.Config.StationNo);
            }

            uniqueByNo[input.Config.StationNo] = input;
        }

        List<StationInput> unique = [.. order.Select(no => uniqueByNo[no])];
        List<StationInput> withCoords = [];
        List<StationInput> withoutCoords = [];

        foreach (StationInput item in unique)
        {
            if (HasValidCoordinate(item.Config))
            {
                withCoords.Add(item);
            }
            else
            {
                withoutCoords.Add(item);
            }
        }

        // BUG-P1-02：当设备中存在其他非 (0,0) 坐标节点时，检查 (0,0) 节点是否为合法原点站台
        // （如 quick-start.conveyor.json 的 1001(0,0)->1002(1,0)->1003(2,0)），避免将其误拆入兜底网格。
        if (withCoords.Count > 0 && withoutCoords.Count > 0)
        {
            PromoteOriginStations(withCoords, withoutCoords, topologies);
        }

        // 如果有效坐标全部重合在同一点（例如只配置了一个非零常量坐标），统一走兜底网格避免完全重叠。
        if (withCoords.Count > 1
            && withCoords.All(c => c.Config.LocationX == withCoords[0].Config.LocationX
                && c.Config.LocationY == withCoords[0].Config.LocationY))
        {
            withoutCoords.InsertRange(0, withCoords);
            withCoords.Clear();
        }

        List<TopologyNodeLayout> nodes = [];
        float maxPlacedBottom = CanvasPadding;

        if (withCoords.Count > 0)
        {
            List<TopologyNodeLayout> placed = LayoutWithCoordinates(withCoords);
            nodes.AddRange(placed);
            maxPlacedBottom = placed.Max(static n => n.Bounds.Bottom) + 72f;
        }

        bool hasFallback = withoutCoords.Count > 0;
        if (hasFallback)
        {
            List<TopologyNodeLayout> fallbackPlaced = LayoutFallbackGrid(withoutCoords, topologies, startY: maxPlacedBottom);
            nodes.AddRange(fallbackPlaced);
        }

        List<TopologyEdgeLayout> edges = BuildEdges(nodes, topologies);
        List<TopologyZoneLayout> zones = BuildZones(nodes);
        TopologyRect worldBounds = ComputeWorldBounds(nodes, zones);

        return new TopologyLayoutModel(nodes, edges, zones, worldBounds, hasFallback);
    }

    private static bool HasValidCoordinate(StationConfig station)
        => station.LocationX != 0 || station.LocationY != 0;

    private static void PromoteOriginStations(
        List<StationInput> withCoords,
        List<StationInput> withoutCoords,
        List<(string DeviceId, StationTopology Topology)> topologies)
    {
        Dictionary<string, List<StationInput>> coordsByDevice = withCoords
            .GroupBy(static i => i.DeviceId, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);

        Dictionary<string, StationTopology> topoByDevice = new(StringComparer.Ordinal);
        foreach ((string deviceId, StationTopology topo) in topologies)
        {
            topoByDevice[deviceId] = topo;
        }

        // 按设备统计 (0,0) 节点数量，批量未填坐标的设备通常有多个 (0,0) 节点扎堆。
        Dictionary<string, int> originCountByDevice = withoutCoords
            .GroupBy(static i => i.DeviceId, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);

        List<StationInput> promoted = [];
        foreach (StationInput item in withoutCoords)
        {
            StationConfig cfg = item.Config;
            if (cfg.Width <= 0 || cfg.Height <= 0)
            {
                continue;
            }

            if (!coordsByDevice.TryGetValue(item.DeviceId, out List<StationInput>? siblings) || siblings.Count == 0)
            {
                continue;
            }

            bool hasTopoLink = false;
            if (topoByDevice.TryGetValue(item.DeviceId, out StationTopology? topo))
            {
                if (topo.NeighborsOf(cfg.StationNo).Count > 0)
                {
                    hasTopoLink = true;
                }
                else
                {
                    foreach (StationInput other in siblings)
                    {
                        if (topo.NeighborsOf(other.Config.StationNo).Contains(cfg.StationNo, StringComparer.Ordinal))
                        {
                            hasTopoLink = true;
                            break;
                        }
                    }
                }
            }

            bool isSingleAdjacentOrigin = originCountByDevice.GetValueOrDefault(item.DeviceId) == 1
                && siblings.Any(other =>
                {
                    int dx = Math.Abs(other.Config.LocationX);
                    int dy = Math.Abs(other.Config.LocationY);
                    int stepX = Math.Max(1, Math.Max(cfg.Width, other.Config.Width));
                    int stepY = Math.Max(1, Math.Max(cfg.Height, other.Config.Height));
                    return (dy == 0 && dx > 0 && dx <= stepX * 2)
                        || (dx == 0 && dy > 0 && dy <= stepY * 2);
                });

            if (hasTopoLink || isSingleAdjacentOrigin)
            {
                promoted.Add(item);
            }
        }

        if (promoted.Count > 0)
        {
            HashSet<string> promotedNos = [.. promoted.Select(static p => p.Config.StationNo)];
            withoutCoords.RemoveAll(i => promotedNos.Contains(i.Config.StationNo));
            withCoords.AddRange(promoted);
        }
    }

    private static List<TopologyNodeLayout> LayoutWithCoordinates(List<StationInput> items)
    {
        float minX = items.Min(static i => (float)i.Config.LocationX);
        float minY = items.Min(static i => (float)i.Config.LocationY);

        // 仅使用有效正宽高参与比例尺评估，避免零/负宽高把像素坐标极端拉伸。
        List<int> positiveWidths = [.. items.Where(static i => i.Config.Width > 0).Select(static i => i.Config.Width)];
        List<int> positiveHeights = [.. items.Where(static i => i.Config.Height > 0).Select(static i => i.Config.Height)];

        float typicalGapX = ComputeMinPositiveGap(items.Select(static i => i.Config.LocationX));
        float typicalGapY = ComputeMinPositiveGap(items.Select(static i => i.Config.LocationY));
        float minPositiveGap = Math.Min(
            typicalGapX > 0f ? typicalGapX : float.MaxValue,
            typicalGapY > 0f ? typicalGapY : float.MaxValue);

        bool looksLikePixelCoords = minPositiveGap is < float.MaxValue and >= 24f;
        float fallbackRawW = positiveWidths.Count > 0
            ? (float)positiveWidths.Average()
            : (looksLikePixelCoords ? Math.Clamp(minPositiveGap * 0.8f, 24f, 84f) : 1f);
        float fallbackRawH = positiveHeights.Count > 0
            ? (float)positiveHeights.Average()
            : (looksLikePixelCoords ? Math.Clamp(minPositiveGap * 0.6f, 20f, 44f) : 1f);

        float scale;
        if (looksLikePixelCoords)
        {
            scale = 1f;
        }
        else
        {
            float scaleX = fallbackRawW < 36f ? Math.Max(1f, 76f / Math.Max(1f, fallbackRawW)) : 1f;
            float scaleY = fallbackRawH < 24f ? Math.Max(1f, 44f / Math.Max(1f, fallbackRawH)) : 1f;
            scale = Math.Min(Math.Max(scaleX, scaleY), 96f);
        }

        // 若同一坐标有重叠站台（如别名/多层提升机），做轻微右下错位确保可点击区分。
        Dictionary<(int X, int Y), int> overlapCount = [];
        List<TopologyNodeLayout> result = new(items.Count);

        float maxAllowW = typicalGapX > 0f ? Math.Max(12f, (typicalGapX * scale) - 4f) : float.MaxValue;
        float maxAllowH = typicalGapY > 0f ? Math.Max(12f, (typicalGapY * scale) - 4f) : float.MaxValue;

        foreach (StationInput item in items)
        {
            StationConfig cfg = item.Config;
            (int X, int Y) key = (cfg.LocationX, cfg.LocationY);
            int dupIndex = overlapCount.GetValueOrDefault(key);
            overlapCount[key] = dupIndex + 1;

            float x = CanvasPadding + ((cfg.LocationX - minX) * scale) + (dupIndex * 14f);
            float y = CanvasPadding + ((cfg.LocationY - minY) * scale) + (dupIndex * 14f);

            float unitW = cfg.Width > 0 ? cfg.Width : fallbackRawW;
            float unitH = cfg.Height > 0 ? cfg.Height : fallbackRawH;
            float rawW = unitW * scale;
            float rawH = unitH * scale;

            // 在保证可读的同时，不把紧凑像素坐标强撑到超过相邻节点间距而造成重叠。
            float desiredW = rawW > 64f ? rawW - 6f : Math.Max(rawW, Math.Min(52f, maxAllowW));
            float desiredH = rawH > 38f ? rawH - 6f : Math.Max(rawH, Math.Min(30f, maxAllowH));
            float w = Math.Max(12f, Math.Min(desiredW, Math.Max(rawW, maxAllowW)));
            float h = Math.Max(12f, Math.Min(desiredH, Math.Max(rawH, maxAllowH)));

            result.Add(new TopologyNodeLayout(
                item.DeviceId,
                cfg.StationNo,
                item.PrimaryStationNo,
                cfg.Name,
                cfg.ZoneCode,
                cfg.Remark,
                cfg.ArrowDirection,
                item.IsAlias,
                UsedFallbackLayout: false,
                new TopologyRect(x, y, w, h)));
        }

        return result;
    }

    private static float ComputeMinPositiveGap(IEnumerable<int> coords)
    {
        int[] sorted = [.. coords.Distinct().OrderBy(static v => v)];
        if (sorted.Length < 2)
        {
            return 0f;
        }

        long minGap = long.MaxValue;
        for (int i = 1; i < sorted.Length; i++)
        {
            long diff = (long)sorted[i] - sorted[i - 1];
            if (diff > 0 && diff < minGap)
            {
                minGap = diff;
            }
        }

        return minGap == long.MaxValue ? 0f : (float)Math.Min(minGap, 100000L);
    }

    private static List<TopologyNodeLayout> LayoutFallbackGrid(
        List<StationInput> items,
        List<(string DeviceId, StationTopology Topology)> topologies,
        float startY)
    {
        List<StationInput> ordered = OrderByTopology(items, topologies);
        List<TopologyNodeLayout> result = new(ordered.Count);

        float cursorY = startY;
        foreach (IGrouping<string, StationInput> zoneGroup in ordered.GroupBy(static i =>
            string.IsNullOrWhiteSpace(i.Config.ZoneCode) ? i.DeviceId : i.Config.ZoneCode,
            StringComparer.Ordinal))
        {
            List<StationInput> members = [.. zoneGroup];
            int cols = Math.Clamp((int)Math.Ceiling(Math.Sqrt(members.Count * 1.5)), 4, FallbackColumns);

            for (int idx = 0; idx < members.Count; idx++)
            {
                int col = idx % cols;
                int row = idx / cols;
                StationInput item = members[idx];
                StationConfig cfg = item.Config;

                float x = CanvasPadding + (col * (FallbackNodeWidth + FallbackGapX));
                float y = cursorY + (row * (FallbackNodeHeight + FallbackGapY));

                result.Add(new TopologyNodeLayout(
                    item.DeviceId,
                    cfg.StationNo,
                    item.PrimaryStationNo,
                    cfg.Name,
                    cfg.ZoneCode,
                    cfg.Remark,
                    cfg.ArrowDirection,
                    item.IsAlias,
                    UsedFallbackLayout: true,
                    new TopologyRect(x, y, FallbackNodeWidth, FallbackNodeHeight)));
            }

            int totalRows = (members.Count + cols - 1) / cols;
            cursorY += (totalRows * (FallbackNodeHeight + FallbackGapY)) + 44f;
        }

        return result;
    }

    private static List<StationInput> OrderByTopology(
        List<StationInput> items,
        List<(string DeviceId, StationTopology Topology)> topologies)
    {
        Dictionary<string, StationInput> byNo = items.ToDictionary(static i => i.Config.StationNo, StringComparer.Ordinal);
        Dictionary<string, List<string>> adj = new(StringComparer.Ordinal);
        Dictionary<string, int> inDegree = new(StringComparer.Ordinal);

        foreach (StationInput item in items)
        {
            adj[item.Config.StationNo] = [];
            inDegree[item.Config.StationNo] = 0;
        }

        foreach ((string _, StationTopology topo) in topologies)
        {
            foreach (StationInput item in items)
            {
                string from = item.Config.StationNo;
                foreach (string to in topo.NeighborsOf(from))
                {
                    if (!string.Equals(from, to, StringComparison.Ordinal)
                        && byNo.ContainsKey(to)
                        && !adj[from].Contains(to, StringComparer.Ordinal))
                    {
                        adj[from].Add(to);
                        inDegree[to]++;
                    }
                }
            }
        }

        List<StationInput> ordered = new(items.Count);
        HashSet<string> visited = new(StringComparer.Ordinal);
        Queue<string> queue = new(
            items.Where(i => inDegree[i.Config.StationNo] == 0)
                .OrderBy(static i => i.Config.StationNo, StringComparer.Ordinal)
                .Select(static i => i.Config.StationNo));

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            ordered.Add(byNo[current]);
            foreach (string next in adj[current])
            {
                inDegree[next]--;
                if (inDegree[next] <= 0 && !visited.Contains(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        foreach (StationInput remaining in items.OrderBy(static i => i.Config.StationNo, StringComparer.Ordinal))
        {
            if (visited.Add(remaining.Config.StationNo))
            {
                ordered.Add(remaining);
            }
        }

        return ordered;
    }

    private static List<TopologyEdgeLayout> BuildEdges(
        List<TopologyNodeLayout> nodes,
        List<(string DeviceId, StationTopology Topology)> topologies)
    {
        HashSet<string> existing = [.. nodes.Select(static n => n.StationNo)];
        HashSet<(string From, string To)> seen = [];
        List<TopologyEdgeLayout> edges = [];

        foreach ((string deviceId, StationTopology topo) in topologies)
        {
            foreach (TopologyNodeLayout node in nodes)
            {
                if (!string.Equals(node.DeviceId, deviceId, StringComparison.Ordinal))
                {
                    continue;
                }

                string from = node.StationNo;
                foreach (string neighbor in topo.NeighborsOf(from))
                {
                    if (string.Equals(from, neighbor, StringComparison.Ordinal) || !existing.Contains(neighbor))
                    {
                        continue;
                    }

                    if (seen.Add((from, neighbor)))
                    {
                        edges.Add(new TopologyEdgeLayout(from, neighbor));
                    }
                }
            }
        }

        return edges;
    }

    private static List<TopologyZoneLayout> BuildZones(List<TopologyNodeLayout> nodes)
    {
        bool anyExplicitZone = nodes.Any(static n => !string.IsNullOrWhiteSpace(n.ZoneCode));
        bool multiDevice = nodes.Select(static n => n.DeviceId).Distinct(StringComparer.Ordinal).Count() > 1;
        if (!anyExplicitZone && !multiDevice)
        {
            return [];
        }

        List<TopologyZoneLayout> zones = [];
        foreach (IGrouping<string, TopologyNodeLayout> group in nodes.GroupBy(
            n => !string.IsNullOrWhiteSpace(n.ZoneCode) ? n.ZoneCode : n.DeviceId,
            StringComparer.Ordinal))
        {
            float minX = group.Min(static n => n.Bounds.X) - 18f;
            float minY = group.Min(static n => n.Bounds.Y) - 28f;
            float maxX = group.Max(static n => n.Bounds.Right) + 18f;
            float maxY = group.Max(static n => n.Bounds.Bottom) + 16f;
            zones.Add(new TopologyZoneLayout(group.Key, new TopologyRect(minX, minY, maxX - minX, maxY - minY)));
        }

        return zones;
    }

    private static TopologyRect ComputeWorldBounds(List<TopologyNodeLayout> nodes, List<TopologyZoneLayout> zones)
    {
        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;

        foreach (TopologyNodeLayout node in nodes)
        {
            minX = Math.Min(minX, node.Bounds.X);
            minY = Math.Min(minY, node.Bounds.Y);
            maxX = Math.Max(maxX, node.Bounds.Right);
            maxY = Math.Max(maxY, node.Bounds.Bottom);
        }

        foreach (TopologyZoneLayout zone in zones)
        {
            minX = Math.Min(minX, zone.Bounds.X);
            minY = Math.Min(minY, zone.Bounds.Y);
            maxX = Math.Max(maxX, zone.Bounds.Right);
            maxY = Math.Max(maxY, zone.Bounds.Bottom);
        }

        if (minX >= maxX || minY >= maxY)
        {
            return new TopologyRect(0f, 0f, 800f, 500f);
        }

        return new TopologyRect(
            minX - CanvasPadding,
            minY - CanvasPadding,
            Math.Max(1f, (maxX - minX) + (CanvasPadding * 2f)),
            Math.Max(1f, (maxY - minY) + (CanvasPadding * 2f)));
    }

    private sealed record StationInput(
        string DeviceId,
        StationConfig Config,
        string PrimaryStationNo,
        bool IsAlias);
}
