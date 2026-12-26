using PlcSimulator.App.Shared;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Devices.Topology;

namespace PlcSimulator.App.Conveyor.Topology;

/// <summary>单帧 2D 拓扑画布渲染输入状态。</summary>
public readonly record struct TopologyRenderState(
    TopologyLayoutModel Layout,
    TopologyViewport Viewport,
    Size SurfaceSize,
    IReadOnlyDictionary<string, StationSnapshot> Snapshots,
    TopologyHighlightOverlay Highlight,
    string? SelectedStationNo,
    string? HoveredStationNo,
    bool ShowZones,
    AppTheme Theme);

/// <summary>
/// 2D 产线拓扑画布的轻量渲染抽象。
/// 默认使用原生 WinForms GDI+ 双层缓存实现，未来超大规模产线可无痛切换 SkiaSharp 后端。
/// </summary>
public interface ITopologyCanvasRenderer : IDisposable
{
    /// <summary>通知渲染器静态底图（分区/网格/拓扑底边）需要重建。</summary>
    void InvalidateStaticLayer();

    /// <summary>渲染完整画布（静态底图层 + 实时动态状态层）。</summary>
    void Render(Graphics graphics, in TopologyRenderState state);
}
