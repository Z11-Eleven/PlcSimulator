using System.ComponentModel;
using PlcSimulator.App.Shared;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Devices.Topology;

namespace PlcSimulator.App.Conveyor.Topology;

/// <summary>
/// 双缓冲 2D 产线拓扑画布控件：
/// 支持以鼠标光标为中心缩放（0.15x~4.0x）、左键空白区或中键拖拽平移、
/// 节点悬停 Tooltip、左键点选联动与右键上下文菜单。
/// </summary>
public sealed class TopologyCanvasControl : Control
{
    private readonly ITopologyCanvasRenderer _renderer;
    private readonly TopologyViewport _viewport = new();
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 8000, InitialDelay = 250, ReshowDelay = 120 };

    private TopologyLayoutModel _layout = TopologyLayoutModel.Empty;
    private IReadOnlyDictionary<string, StationSnapshot> _snapshots = new Dictionary<string, StationSnapshot>();
    private TopologyHighlightOverlay _highlight = TopologyHighlightOverlay.Empty;

    private string? _selectedStationNo;
    private string? _hoveredStationNo;
    private string _lastToolTipText = string.Empty;
    private bool _showZones = true;
    private bool _fittedOnce;
    private int _lastSnapshotSignature;
    private int _lastSnapshotCount = -1;

    private bool _panning;
    private bool _panDragged;
    private bool _pointerDownOnNode;
    private Point _pointerDownPoint;
    private Point _lastPanPoint;

    public TopologyCanvasControl(ITopologyCanvasRenderer? renderer = null)
    {
        _renderer = renderer ?? new GdiTopologyCanvasRenderer();

        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw
            | ControlStyles.Selectable,
            true);

        BackColor = UiTheme.Colors.Panel;
        Dock = DockStyle.Fill;
    }

    public event EventHandler<TopologyNodeLayout?>? NodeSelected;

    public event EventHandler<(TopologyNodeLayout Node, Point ScreenLocation)>? NodeContextMenuRequested;

    public event EventHandler<float>? ZoomChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowZones
    {
        get => _showZones;
        set
        {
            if (_showZones == value)
            {
                return;
            }

            _showZones = value;
            _renderer.InvalidateStaticLayer();
            Invalidate();
        }
    }

    public float CurrentZoom => _viewport.Zoom;

    public string? SelectedStationNo => _selectedStationNo;

    public void SetLayout(TopologyLayoutModel layout, bool fitToView = true)
    {
        _layout = layout ?? TopologyLayoutModel.Empty;
        _hoveredStationNo = null;
        _lastToolTipText = string.Empty;
        _toolTip.Hide(this);

        bool selectionCleared = false;
        if (_selectedStationNo is not null && _layout.FindNode(_selectedStationNo) is null)
        {
            _selectedStationNo = null;
            selectionCleared = true;
        }

        _fittedOnce = false;
        _renderer.InvalidateStaticLayer();

        if (fitToView && ClientSize.Width > 10 && ClientSize.Height > 10)
        {
            FitAll();
        }
        else
        {
            Invalidate();
        }

        if (selectionCleared)
        {
            NodeSelected?.Invoke(this, null);
        }
    }

    public void UpdateSnapshots(IReadOnlyDictionary<string, StationSnapshot> snapshots)
    {
        _snapshots = snapshots;
        int sig = ComputeSnapshotSignature(snapshots);
        bool changed = snapshots.Count != _lastSnapshotCount || sig != _lastSnapshotSignature;
        _lastSnapshotCount = snapshots.Count;
        _lastSnapshotSignature = sig;

        if (Visible && changed)
        {
            if (_hoveredStationNo is not null && !_panning)
            {
                UpdateHoverTooltip(_layout.FindNode(_hoveredStationNo));
            }

            Invalidate();
        }
    }

    private static int ComputeSnapshotSignature(IReadOnlyDictionary<string, StationSnapshot> snapshots)
    {
        int hash = 17;
        foreach ((string key, StationSnapshot s) in snapshots)
        {
            int item = HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(key),
                (int)s.State,
                s.Manual,
                s.Loaded,
                s.TaskDisplay,
                s.Barcode);
            hash ^= item;
        }

        return hash;
    }

    public void SetHighlight(TopologyHighlightOverlay highlight)
    {
        _highlight = highlight ?? TopologyHighlightOverlay.Empty;
        Invalidate();
    }

    public void SelectStation(string? stationNo, bool raiseEvent = true)
    {
        if (string.Equals(_selectedStationNo, stationNo, StringComparison.Ordinal))
        {
            return;
        }

        _selectedStationNo = stationNo;
        Invalidate();

        if (raiseEvent)
        {
            TopologyNodeLayout? node = stationNo is null ? null : _layout.FindNode(stationNo);
            NodeSelected?.Invoke(this, node);
        }
    }

    public void FitAll()
    {
        if (ClientSize.Width <= 10 || ClientSize.Height <= 10)
        {
            return;
        }

        // 四周留出 32px 安全边距，确保 462+ 站台大图精准居中不上下裁切。
        _viewport.FitBounds(_layout.WorldBounds, ClientSize.Width, ClientSize.Height, padding: 32f);
        _fittedOnce = true;
        _renderer.InvalidateStaticLayer();
        ZoomChanged?.Invoke(this, _viewport.Zoom);
        Invalidate();
    }

    public void ZoomIn() => ZoomCentered(1.2f);

    public void ZoomOut() => ZoomCentered(1f / 1.2f);

    private void ZoomCentered(float factor)
    {
        if (ClientSize.Width <= 10 || ClientSize.Height <= 10)
        {
            return;
        }

        if (_viewport.ZoomAt(ClientSize.Width * 0.5f, ClientSize.Height * 0.5f, factor))
        {
            _fittedOnce = true;
            _renderer.InvalidateStaticLayer();
            ZoomChanged?.Invoke(this, _viewport.Zoom);
            Invalidate();
        }
    }

    public void ResetZoom100()
    {
        if (ClientSize.Width <= 10 || ClientSize.Height <= 10)
        {
            return;
        }

        TopologyRect wb = _layout.WorldBounds;
        float offsetX = (ClientSize.Width * 0.5f) - wb.CenterX;
        float offsetY = (ClientSize.Height * 0.5f) - wb.CenterY;
        _viewport.SetTransform(1.0f, offsetX, offsetY);
        _fittedOnce = true;
        _renderer.InvalidateStaticLayer();
        ZoomChanged?.Invoke(this, _viewport.Zoom);
        Invalidate();
    }

    public void FocusStations(IEnumerable<string> stationNos)
    {
        if (ClientSize.Width <= 10 || ClientSize.Height <= 10)
        {
            return;
        }

        TopologyRect? bounds = _layout.ComputeBoundsForStations(stationNos);
        if (bounds is null)
        {
            FitAll();
            return;
        }

        TopologyRect padded = bounds.Value.Inflate(72f, 56f);
        _viewport.FitBounds(padded, ClientSize.Width, ClientSize.Height, padding: 28f);
        _fittedOnce = true;
        _renderer.InvalidateStaticLayer();
        ZoomChanged?.Invoke(this, _viewport.Zoom);
        Invalidate();
    }

    public void ApplyTheme()
    {
        BackColor = UiTheme.Colors.Panel;
        _renderer.InvalidateStaticLayer();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _renderer.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _renderer.InvalidateStaticLayer();

        if (!_fittedOnce && _layout.Nodes.Count > 0 && ClientSize.Width > 20 && ClientSize.Height > 20)
        {
            FitAll();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        var state = new TopologyRenderState(
            _layout,
            _viewport,
            ClientSize,
            _snapshots,
            _highlight,
            _selectedStationNo,
            _hoveredStationNo,
            _showZones,
            UiTheme.Current);

        _renderer.Render(e.Graphics, in state);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        float factor = e.Delta > 0 ? 1.15f : (1f / 1.15f);
        if (_viewport.ZoomAt(e.X, e.Y, factor))
        {
            _renderer.InvalidateStaticLayer();
            ZoomChanged?.Invoke(this, _viewport.Zoom);
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        TopologyNodeLayout? hit = _viewport.HitTestNode(_layout, e.X, e.Y);

        if (e.Button == MouseButtons.Middle)
        {
            BeginPan(e.Location);
            return;
        }

        if (e.Button == MouseButtons.Left)
        {
            _pointerDownPoint = e.Location;
            _lastPanPoint = e.Location;

            if (hit is null)
            {
                _pointerDownOnNode = false;
                BeginPan(e.Location);
            }
            else
            {
                _pointerDownOnNode = true;
            }

            return;
        }

        if (e.Button == MouseButtons.Right && hit is not null)
        {
            SelectStation(hit.StationNo, raiseEvent: true);
            NodeContextMenuRequested?.Invoke(this, (hit, PointToScreen(e.Location)));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_panning)
        {
            int dx = e.X - _lastPanPoint.X;
            int dy = e.Y - _lastPanPoint.Y;
            if (dx != 0 || dy != 0)
            {
                if (Math.Abs(e.X - _pointerDownPoint.X) + Math.Abs(e.Y - _pointerDownPoint.Y) >= 4)
                {
                    _panDragged = true;
                }

                _lastPanPoint = e.Location;
                _viewport.PanBy(dx, dy);
                _renderer.InvalidateStaticLayer();
                Invalidate();
            }

            return;
        }

        if (_pointerDownOnNode && (e.Button & MouseButtons.Left) != 0)
        {
            int moved = Math.Abs(e.X - _pointerDownPoint.X) + Math.Abs(e.Y - _pointerDownPoint.Y);
            if (moved >= 6)
            {
                _pointerDownOnNode = false;
                BeginPan(e.Location);
                _panDragged = true;
                return;
            }
        }

        TopologyNodeLayout? hit = _viewport.HitTestNode(_layout, e.X, e.Y);
        string? nextHover = hit?.StationNo;

        if (!string.Equals(nextHover, _hoveredStationNo, StringComparison.Ordinal))
        {
            _hoveredStationNo = nextHover;
            Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
            UpdateHoverTooltip(hit);
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (_panning)
        {
            bool dragged = _panDragged;
            _panning = false;
            _panDragged = false;
            Cursor = _hoveredStationNo is not null ? Cursors.Hand : Cursors.Default;

            if (e.Button == MouseButtons.Left && !dragged)
            {
                SelectStation(null, raiseEvent: true);
            }

            return;
        }

        if (e.Button == MouseButtons.Left && _pointerDownOnNode)
        {
            _pointerDownOnNode = false;
            TopologyNodeLayout? hit = _viewport.HitTestNode(_layout, e.X, e.Y);
            SelectStation(hit?.StationNo, raiseEvent: true);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredStationNo is not null)
        {
            _hoveredStationNo = null;
            _toolTip.Hide(this);
            if (!_panning)
            {
                Cursor = Cursors.Default;
            }

            Invalidate();
        }
    }

    private void BeginPan(Point point)
    {
        _panning = true;
        _panDragged = false;
        _lastPanPoint = point;
        Cursor = Cursors.SizeAll;
        _lastToolTipText = string.Empty;
        _toolTip.Hide(this);
    }

    private void UpdateHoverTooltip(TopologyNodeLayout? node)
    {
        if (node is null)
        {
            _lastToolTipText = string.Empty;
            _toolTip.Hide(this);
            return;
        }

        bool hasSnap = _snapshots.TryGetValue(node.StationNo, out StationSnapshot snap)
            || _snapshots.TryGetValue(node.PrimaryStationNo, out snap);

        List<string> lines =
        [
            string.IsNullOrWhiteSpace(node.Name) || string.Equals(node.Name, node.StationNo, StringComparison.Ordinal)
                ? $"站台 {node.StationNo}"
                : $"站台 {node.StationNo}（{node.Name}）",
        ];

        if (!string.IsNullOrWhiteSpace(node.ZoneCode))
        {
            lines.Add($"分区：{node.ZoneCode}");
        }

        if (hasSnap)
        {
            string mode = snap.Manual ? "手动" : "自动";
            lines.Add($"状态：{snap.StateText}（{mode}）· 停留 {snap.TimeInState.TotalSeconds:F1} s");
            if (!string.IsNullOrEmpty(snap.TaskDisplay))
            {
                lines.Add($"任务号：{snap.TaskDisplay}");
            }

            if (!string.IsNullOrEmpty(snap.Barcode))
            {
                lines.Add($"条码：{snap.Barcode}");
            }
        }

        if (node.IsAlias)
        {
            lines.Add($"共用物理站台：{node.PrimaryStationNo}");
        }

        string tipText = string.Join(Environment.NewLine, lines);
        if (!string.Equals(tipText, _lastToolTipText, StringComparison.Ordinal))
        {
            _lastToolTipText = tipText;
            _toolTip.SetToolTip(this, tipText);
        }
    }
}
