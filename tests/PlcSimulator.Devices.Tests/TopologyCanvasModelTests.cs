using PlcSimulator.Core.Configuration;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Devices.Topology;

namespace PlcSimulator.Devices.Tests;

public class TopologyCanvasModelTests
{
    private static StationConfig Station(
        string no,
        int x,
        int y,
        int w = 1,
        int h = 1,
        string dir = "4",
        string zone = "Z1")
        => new()
        {
            StationNo = no,
            Name = no,
            LocationX = x,
            LocationY = y,
            Width = w,
            Height = h,
            ArrowDirection = dir,
            ZoneCode = zone,
        };

    [Fact]
    public void LayoutBuilder_WithValidCoordinates_BuildsNormalizedNodesEdgesAndZones()
    {
        StationConfig[] stations =
        [
            Station("1001", 10, 20, 1, 1, "4", "A1"),
            Station("1002", 11, 20, 1, 1, "4", "A1"),
            Station("1003", 12, 20, 1, 1, "4", "A1"),
        ];

        TopologyLayoutModel model = TopologyLayoutBuilder.Build("CV-1", stations);

        Assert.False(model.HasFallbackNodes);
        Assert.Equal(3, model.Nodes.Count);
        Assert.Equal(2, model.Edges.Count);
        Assert.Contains(model.Edges, e => e.FromStationNo == "1001" && e.ToStationNo == "1002");
        Assert.Contains(model.Edges, e => e.FromStationNo == "1002" && e.ToStationNo == "1003");
        Assert.Single(model.Zones, z => z.ZoneCode == "A1");

        // 归一化后节点横坐标严格递增且不重叠
        Assert.True(model.Nodes[0].Bounds.Right < model.Nodes[1].Bounds.X);
        Assert.True(model.Nodes[1].Bounds.Right < model.Nodes[2].Bounds.X);
    }

    [Fact]
    public void LayoutBuilder_AllZeroCoordinates_GeneratesNonOverlappingFallbackGrid()
    {
        StationConfig[] stations =
        [
            Station("2001", 0, 0, 1, 1, "0", "Z1"),
            Station("2002", 0, 0, 1, 1, "0", "Z1"),
            Station("2003", 0, 0, 1, 1, "0", "Z1"),
            Station("2004", 0, 0, 1, 1, "0", "Z2"),
        ];

        TopologyLayoutModel model = TopologyLayoutBuilder.Build("CV-2", stations);

        Assert.True(model.HasFallbackNodes);
        Assert.Equal(4, model.Nodes.Count);
        Assert.All(model.Nodes, n =>
        {
            Assert.True(n.UsedFallbackLayout);
            Assert.True(n.Bounds.Width > 0 && n.Bounds.Height > 0);
        });

        for (int i = 0; i < model.Nodes.Count; i++)
        {
            for (int j = i + 1; j < model.Nodes.Count; j++)
            {
                TopologyRect a = model.Nodes[i].Bounds;
                TopologyRect b = model.Nodes[j].Bounds;
                bool overlaps = a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;
                Assert.False(overlaps);
            }
        }
    }

    [Fact]
    public void LayoutBuilder_EmptyAndMixedCoordinates_HandlesSafelyWithoutOverlap()
    {
        TopologyLayoutModel empty = TopologyLayoutBuilder.Build("CV-EMPTY", []);
        Assert.Empty(empty.Nodes);
        Assert.True(empty.WorldBounds.Width > 0 && empty.WorldBounds.Height > 0);

        StationConfig[] mixed =
        [
            Station("3001", 5, 5, 2, 1, "4", "Z1"),
            Station("3002", 7, 5, 2, 1, "0", "Z1"),
            Station("3003", 0, 0, 1, 1, "0", "Z2"),
        ];

        TopologyLayoutModel model = TopologyLayoutBuilder.Build("CV-MIX", mixed);
        Assert.True(model.HasFallbackNodes);
        TopologyNodeLayout n1 = model.FindNode("3001")!;
        TopologyNodeLayout n3 = model.FindNode("3003")!;
        Assert.False(n1.UsedFallbackLayout);
        Assert.True(n3.UsedFallbackLayout);
        Assert.True(n3.Bounds.Y > n1.Bounds.Bottom);
    }

    [Fact]
    public void Viewport_TransformsZoomAtAnchorClampsAndHitTestsAccurately()
    {
        StationConfig[] stations =
        [
            Station("1001", 1, 1, 1, 1, "4"),
            Station("1002", 2, 1, 1, 1, "0"),
        ];
        TopologyLayoutModel model = TopologyLayoutBuilder.Build("CV-1", stations);
        var viewport = new TopologyViewport();

        // 零视口安全保护
        viewport.FitBounds(model.WorldBounds, 0f, 0f);
        Assert.Equal(1.0f, viewport.Zoom);

        // 正常自适应居中
        viewport.FitBounds(model.WorldBounds, 800f, 500f);
        TopologyNodeLayout node1 = model.FindNode("1001")!;
        TopologyPoint centerScreen = viewport.WorldToScreen(new TopologyPoint(node1.Bounds.CenterX, node1.Bounds.CenterY));
        TopologyPoint roundTrip = viewport.ScreenToWorld(centerScreen);
        Assert.InRange(roundTrip.X, node1.Bounds.CenterX - 0.01f, node1.Bounds.CenterX + 0.01f);
        Assert.InRange(roundTrip.Y, node1.Bounds.CenterY - 0.01f, node1.Bounds.CenterY + 0.01f);

        // 命中测试
        TopologyNodeLayout? hit = viewport.HitTestNode(model, centerScreen.X, centerScreen.Y);
        Assert.NotNull(hit);
        Assert.Equal("1001", hit.StationNo);
        Assert.Null(viewport.HitTestNode(model, -500f, -500f));

        // 以光标为中心缩放时，锚点下的世界坐标保持不变
        TopologyPoint beforeWorld = viewport.ScreenToWorld(new TopologyPoint(320f, 210f));
        Assert.True(viewport.ZoomAt(320f, 210f, 1.5f));
        TopologyPoint afterWorld = viewport.ScreenToWorld(new TopologyPoint(320f, 210f));
        Assert.InRange(afterWorld.X, beforeWorld.X - 0.05f, beforeWorld.X + 0.05f);
        Assert.InRange(afterWorld.Y, beforeWorld.Y - 0.05f, beforeWorld.Y + 0.05f);

        // 缩放上下限钳位
        viewport.ZoomAt(100f, 100f, 100f);
        Assert.Equal(TopologyViewport.MaxZoom, viewport.Zoom);
        viewport.ZoomAt(100f, 100f, 0.001f);
        Assert.Equal(TopologyViewport.MinZoom, viewport.Zoom);
    }

    [Fact]
    public void Viewport_FitBounds_FitsLargeLineBelowOld15PercentFloor()
    {
        var viewport = new TopologyViewport();
        var largeBounds = new TopologyRect(0f, 0f, 14000f, 6500f);

        viewport.FitBounds(largeBounds, 1280f, 720f, padding: 32f);

        Assert.InRange(viewport.Zoom, TopologyViewport.MinZoom, 0.14f);
        TopologyPoint topLeft = viewport.WorldToScreen(new TopologyPoint(largeBounds.X, largeBounds.Y));
        TopologyPoint bottomRight = viewport.WorldToScreen(new TopologyPoint(largeBounds.Right, largeBounds.Bottom));
        Assert.True(topLeft.X >= 31f && topLeft.Y >= 31f, $"左上角越界：{topLeft}");
        Assert.True(bottomRight.X <= 1249f && bottomRight.Y <= 689f, $"右下角越界：{bottomRight}");
    }

    [Fact]
    public void HighlightOverlay_MapsExpectedBlockedAndBrokenPathReports()
    {
        // 1. 畅通路径但中间站台打手动 -> 预期路径 + 堵塞点
        DeviceConfig foundDevice = new()
        {
            Id = "CV-1",
            Name = "一号线",
            Stations =
            [
                Station("1001", 1, 1, 1, 1, "4"),
                Station("1002", 2, 1, 1, 1, "4"),
                Station("1003", 3, 1, 1, 1, "4"),
            ],
        };
        StationTopology foundTopo = StationTopology.Build(foundDevice.Stations);
        var snapshots = new Dictionary<string, StationSnapshot>(StringComparer.Ordinal)
        {
            ["1001"] = new("CV-1", "1001", "1001", StationState.Loaded, "有货", 0, "", true, true, false, TimeSpan.Zero, 1, Manual: false),
            ["1002"] = new("CV-1", "1002", "1002", StationState.Idle, "手动", 0, "", false, false, false, TimeSpan.Zero, 1, Manual: true),
            ["1003"] = new("CV-1", "1003", "1003", StationState.Idle, "空闲", 0, "", false, true, false, TimeSpan.Zero, 1, Manual: false),
        };

        PathDiagnosticReport foundReport = PathDiagnostics.Analyze(foundDevice, foundTopo, "1001", "1003", snapshots);
        TopologyHighlightOverlay foundOverlay = TopologyHighlightOverlay.FromReport(foundReport);

        Assert.False(foundOverlay.IsEmpty);
        Assert.Equal(["1001", "1002", "1003"], foundOverlay.ExpectedPathNodes);
        Assert.Contains(new TopologyEdgeKey("1001", "1002"), foundOverlay.ExpectedPathEdges);
        Assert.Contains(new TopologyEdgeKey("1002", "1003"), foundOverlay.ExpectedPathEdges);
        Assert.Contains("1002", foundOverlay.BlockedNodes);
        Assert.Empty(foundOverlay.BrokenEdges);

        // 2. 1002 方向错误（配成向左 "3" 而不是向右 "4"）-> 放开方向后检出断裂边 1002 -> 1003
        DeviceConfig brokenDevice = new()
        {
            Id = "CV-2",
            Name = "二号线",
            Stations =
            [
                Station("1001", 1, 1, 1, 1, "4"),
                Station("1002", 2, 1, 1, 1, "3"),
                Station("1003", 3, 1, 1, 1, "4"),
            ],
        };
        StationTopology brokenTopo = StationTopology.Build(brokenDevice.Stations);

        PathDiagnosticReport brokenReport = PathDiagnostics.Analyze(brokenDevice, brokenTopo, "1001", "1003");
        TopologyHighlightOverlay brokenOverlay = TopologyHighlightOverlay.FromReport(brokenReport);

        Assert.Equal(PathDiagnosticOutcome.NoPath, brokenReport.Outcome);
        Assert.Contains(new TopologyEdgeKey("1002", "1003"), brokenOverlay.BrokenEdges);
        Assert.Contains("1002", brokenOverlay.BrokenNodes);
        Assert.Contains("1003", brokenOverlay.BrokenNodes);
        Assert.Contains("1001", brokenOverlay.GetAllInvolvedStations());
    }

    [Fact]
    public void HighlightOverlay_NotInConfigReturnsEmpty_AndLifterAliasArrivalNotBlocked()
    {
        DeviceConfig device = new()
        {
            Id = "CV-LIFT",
            Name = "提升机线",
            Stations =
            [
                Station("1001", 0, 0, 1, 1, "4"),
                new StationConfig
                {
                    StationNo = "2001A",
                    Name = "2001A",
                    LocationX = 1,
                    LocationY = 0,
                    Width = 1,
                    Height = 1,
                    ArrowDirection = "4",
                    ZoneCode = "Z1",
                    Remark = "提升机",
                },
                new StationConfig
                {
                    StationNo = "2001B",
                    Name = "2001B",
                    LocationX = 1,
                    LocationY = 5,
                    Width = 1,
                    Height = 1,
                    ArrowDirection = "4",
                    ZoneCode = "Z2",
                    Remark = "提升机",
                },
            ],
        };
        StationTopology topo = StationTopology.Build(device.Stations);

        // BUG-P1-01：不存在的站台号必须返回 Empty
        PathDiagnosticReport missingFrom = PathDiagnostics.Analyze(device, topo, "9999", "1001");
        Assert.Equal(PathDiagnosticOutcome.FromNotInConfig, missingFrom.Outcome);
        Assert.True(TopologyHighlightOverlay.FromReport(missingFrom).IsEmpty);

        PathDiagnosticReport missingTo = PathDiagnostics.Analyze(device, topo, "1001", "8888");
        Assert.Equal(PathDiagnosticOutcome.ToNotInConfig, missingTo.Outcome);
        Assert.True(TopologyHighlightOverlay.FromReport(missingTo).IsEmpty);

        // BUG-P1-03：终点为同位置代表节点（2001A/2001B 叠层提升机）且畅通到达时，不得误标黄色堵塞
        var snapshots = new Dictionary<string, StationSnapshot>(StringComparer.Ordinal)
        {
            ["1001"] = new("CV-LIFT", "1001", "1001", StationState.Loaded, "有货", 0, "", true, true, false, TimeSpan.Zero, 1, Manual: false),
            ["2001A"] = new("CV-LIFT", "2001A", "2001A", StationState.Idle, "空闲", 0, "", false, true, false, TimeSpan.Zero, 1, Manual: false),
            ["2001B"] = new("CV-LIFT", "2001B", "2001B", StationState.Idle, "空闲", 0, "", false, true, false, TimeSpan.Zero, 1, Manual: false),
        };
        PathDiagnosticReport aliasReport = PathDiagnostics.Analyze(device, topo, "1001", "2001B", snapshots);
        TopologyHighlightOverlay aliasOverlay = TopologyHighlightOverlay.FromReport(aliasReport);
        Assert.Equal(PathDiagnosticOutcome.Found, aliasReport.Outcome);
        Assert.Empty(aliasOverlay.BlockedNodes);
    }

    [Fact]
    public void LayoutBuilder_ValidOriginStation_IsPreservedInNormalizedLayout()
    {
        // BUG-P1-02：quick-start.conveyor.json 的 1001(0,0)->1002(1,0)->1003(2,0) 应全部正常布局
        StationConfig[] stations =
        [
            Station("1001", 0, 0, 1, 1, "4", "Z1"),
            Station("1002", 1, 0, 1, 1, "4", "Z1"),
            Station("1003", 2, 0, 1, 1, "4", "Z1"),
        ];

        TopologyLayoutModel model = TopologyLayoutBuilder.Build("CV-QS", stations);

        Assert.False(model.HasFallbackNodes);
        TopologyNodeLayout n1 = model.FindNode("1001")!;
        TopologyNodeLayout n2 = model.FindNode("1002")!;
        TopologyNodeLayout n3 = model.FindNode("1003")!;
        Assert.False(n1.UsedFallbackLayout);
        Assert.True(n1.Bounds.Right < n2.Bounds.X);
        Assert.True(n2.Bounds.Right < n3.Bounds.X);
        Assert.Equal(n1.Bounds.Y, n2.Bounds.Y);
    }

    [Fact]
    public void LayoutBuilder_ZeroNegativeAndCompactPixelSizes_DoNotStretchOrOverlap()
    {
        // BUG-P2-05：有效像素坐标搭配零/负宽高时不应被 76 倍极端拉伸
        StationConfig[] zeroWidthPixel =
        [
            Station("4001", 100, 100, 0, -5, "4", "Z1"),
            Station("4002", 200, 100, 0, 0, "4", "Z1"),
            Station("4003", 300, 100, 0, 0, "0", "Z1"),
        ];
        TopologyLayoutModel pixelModel = TopologyLayoutBuilder.Build("CV-PX", zeroWidthPixel);
        Assert.True(pixelModel.WorldBounds.Width < 1000f);

        // 紧凑像素坐标不因强撑最小宽高而发生节点重叠
        StationConfig[] compactPixel =
        [
            Station("5001", 100, 100, 24, 20, "4", "Z1"),
            Station("5002", 130, 100, 24, 20, "4", "Z1"),
            Station("5003", 160, 100, 24, 20, "0", "Z1"),
        ];
        TopologyLayoutModel compactModel = TopologyLayoutBuilder.Build("CV-CMP", compactPixel);
        for (int i = 0; i < compactModel.Nodes.Count; i++)
        {
            for (int j = i + 1; j < compactModel.Nodes.Count; j++)
            {
                TopologyRect a = compactModel.Nodes[i].Bounds;
                TopologyRect b = compactModel.Nodes[j].Bounds;
                bool overlaps = a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;
                Assert.False(overlaps);
            }
        }
    }

    [Fact]
    public void Viewport_RejectsNaNAndInfinityInputsSafely()
    {
        // BUG-P2-06：拦截 NaN / Infinity
        var viewport = new TopologyViewport();
        viewport.SetTransform(1.5f, 20f, 30f);

        viewport.SetTransform(float.NaN, float.PositiveInfinity, float.NegativeInfinity);
        Assert.Equal(1.5f, viewport.Zoom);
        Assert.Equal(20f, viewport.OffsetX);
        Assert.Equal(30f, viewport.OffsetY);

        viewport.PanBy(float.NaN, float.PositiveInfinity);
        Assert.Equal(20f, viewport.OffsetX);
        Assert.Equal(30f, viewport.OffsetY);

        viewport.FitBounds(new TopologyRect(float.NaN, 0f, float.PositiveInfinity, 100f), 800f, 600f);
        Assert.True(float.IsFinite(viewport.Zoom));
        Assert.True(float.IsFinite(viewport.OffsetX));
        Assert.True(float.IsFinite(viewport.OffsetY));
    }
}
