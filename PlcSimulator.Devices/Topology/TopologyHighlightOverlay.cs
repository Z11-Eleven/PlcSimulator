namespace PlcSimulator.Devices.Topology;

/// <summary>一条有向拓扑边键。</summary>
public readonly record struct TopologyEdgeKey(string FromStationNo, string ToStationNo);

/// <summary>
/// 路径诊断结果映射到 2D 拓扑画布的高亮模型：
/// 区分预期路径（主色加粗）、断裂/缺失方向边与节点（红框虚线）、当前堵塞站台（黄色警示圈）。
/// </summary>
public sealed record TopologyHighlightOverlay(
    string DeviceId,
    string FromStationNo,
    string ToStationNo,
    string Summary,
    IReadOnlyList<string> ExpectedPathNodes,
    IReadOnlySet<TopologyEdgeKey> ExpectedPathEdges,
    IReadOnlySet<TopologyEdgeKey> BrokenEdges,
    IReadOnlySet<string> BrokenNodes,
    IReadOnlySet<string> BlockedNodes)
{
    public static readonly TopologyHighlightOverlay Empty = new(
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        [],
        new HashSet<TopologyEdgeKey>(),
        new HashSet<TopologyEdgeKey>(),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));

    public bool IsEmpty
        => ExpectedPathNodes.Count == 0
            && ExpectedPathEdges.Count == 0
            && BrokenEdges.Count == 0
            && BrokenNodes.Count == 0
            && BlockedNodes.Count == 0
            && string.IsNullOrWhiteSpace(FromStationNo)
            && string.IsNullOrWhiteSpace(ToStationNo);

    public IReadOnlyList<string> GetAllInvolvedStations()
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(FromStationNo)) result.Add(FromStationNo);
        if (!string.IsNullOrWhiteSpace(ToStationNo)) result.Add(ToStationNo);

        foreach (string n in ExpectedPathNodes) result.Add(n);
        foreach (string n in BrokenNodes) result.Add(n);
        foreach (string n in BlockedNodes) result.Add(n);
        foreach (TopologyEdgeKey e in ExpectedPathEdges)
        {
            result.Add(e.FromStationNo);
            result.Add(e.ToStationNo);
        }

        foreach (TopologyEdgeKey e in BrokenEdges)
        {
            result.Add(e.FromStationNo);
            result.Add(e.ToStationNo);
        }

        return [.. result];
    }

    public static TopologyHighlightOverlay FromReport(PathDiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (report.Outcome is PathDiagnosticOutcome.FromNotInConfig or PathDiagnosticOutcome.ToNotInConfig)
        {
            return Empty;
        }

        List<string> expectedNodes = [];
        HashSet<TopologyEdgeKey> expectedEdges = [];
        HashSet<TopologyEdgeKey> brokenEdges = [];
        HashSet<string> brokenNodes = new(StringComparer.Ordinal);
        HashSet<string> blockedNodes = new(StringComparer.Ordinal);

        if (report.Outcome == PathDiagnosticOutcome.Found && report.Path.Count > 0)
        {
            expectedNodes.AddRange(report.Path);
            for (int i = 0; i < report.Path.Count - 1; i++)
            {
                expectedEdges.Add(new TopologyEdgeKey(report.Path[i], report.Path[i + 1]));
            }
        }
        else if (report.Outcome == PathDiagnosticOutcome.SameNode && !string.IsNullOrWhiteSpace(report.From))
        {
            expectedNodes.Add(report.From);
            if (!string.IsNullOrWhiteSpace(report.To) && !string.Equals(report.From, report.To, StringComparison.Ordinal))
            {
                expectedNodes.Add(report.To);
            }
        }
        else if (report.Outcome == PathDiagnosticOutcome.FromNotInTopology)
        {
            if (!string.IsNullOrWhiteSpace(report.From)) brokenNodes.Add(report.From);
            CollectDirectionBreaks(report.Directions, expectedNodes, expectedEdges, brokenEdges, brokenNodes);
        }
        else if (report.Outcome == PathDiagnosticOutcome.ToNotInTopology)
        {
            if (!string.IsNullOrWhiteSpace(report.To)) brokenNodes.Add(report.To);
            CollectDirectionBreaks(report.Directions, expectedNodes, expectedEdges, brokenEdges, brokenNodes);
        }
        else if (report.Outcome == PathDiagnosticOutcome.NoPath)
        {
            bool hasDirectionBreaks = CollectDirectionBreaks(
                report.Directions,
                expectedNodes,
                expectedEdges,
                brokenEdges,
                brokenNodes);

            if (!hasDirectionBreaks)
            {
                if (!string.IsNullOrWhiteSpace(report.From)) brokenNodes.Add(report.From);
                if (!string.IsNullOrWhiteSpace(report.To)) brokenNodes.Add(report.To);
            }
        }

        if (report.Live is { } live)
        {
            string startNode = report.Path.Count > 0 ? report.Path[0] : report.From;
            foreach (StationLiveNote station in live.Stations)
            {
                bool isStart = string.Equals(station.StationNo, startNode, StringComparison.Ordinal);
                if (station.Manual || (!isStart && station.NotAccepting))
                {
                    blockedNodes.Add(station.StationNo);
                }
            }

            string terminalNode = report.Path.Count > 0 ? report.Path[^1] : report.To;
            if (!string.IsNullOrWhiteSpace(live.StopStationNo)
                && !string.Equals(live.StopStationNo, report.To, StringComparison.Ordinal)
                && !string.Equals(live.StopStationNo, terminalNode, StringComparison.Ordinal))
            {
                blockedNodes.Add(live.StopStationNo);
            }
        }

        string summary = report.Outcome switch
        {
            PathDiagnosticOutcome.Found when blockedNodes.Count > 0 =>
                $"{report.From} → {report.To}（{report.Path.Count - 1} 跳，{blockedNodes.Count} 处堵塞）",
            PathDiagnosticOutcome.Found =>
                $"{report.From} → {report.To}（{report.Path.Count - 1} 跳，畅通）",
            PathDiagnosticOutcome.NoPath when brokenEdges.Count > 0 =>
                $"{report.From} → {report.To} 不通（{brokenEdges.Count} 处方向/边断裂）",
            PathDiagnosticOutcome.NoPath =>
                $"{report.From} → {report.To} 不通",
            PathDiagnosticOutcome.FromNotInTopology =>
                $"起点 {report.From} 未参与拓扑",
            PathDiagnosticOutcome.ToNotInTopology =>
                $"终点 {report.To} 未参与拓扑",
            PathDiagnosticOutcome.SameNode =>
                $"{report.From} 与 {report.To} 同节点",
            _ => $"{report.From} → {report.To}（{report.Outcome}）",
        };

        return new TopologyHighlightOverlay(
            report.DeviceId,
            report.From,
            report.To,
            summary,
            expectedNodes,
            expectedEdges,
            brokenEdges,
            brokenNodes,
            blockedNodes);
    }

    private static bool CollectDirectionBreaks(
        DirectionCheck? directions,
        List<string> expectedNodes,
        HashSet<TopologyEdgeKey> expectedEdges,
        HashSet<TopologyEdgeKey> brokenEdges,
        HashSet<string> brokenNodes)
    {
        if (directions is null || directions.Hops.Count == 0)
        {
            return false;
        }

        bool anyBreak = false;
        if (directions.Path.Count > 0)
        {
            expectedNodes.AddRange(directions.Path);
        }

        foreach (HopCheck hop in directions.Hops)
        {
            var key = new TopologyEdgeKey(hop.FromStationNo, hop.ToStationNo);
            if (hop.Passes)
            {
                expectedEdges.Add(key);
            }
            else
            {
                brokenEdges.Add(key);
                brokenNodes.Add(hop.FromStationNo);
                brokenNodes.Add(hop.ToStationNo);
                anyBreak = true;
            }
        }

        return anyBreak;
    }
}
