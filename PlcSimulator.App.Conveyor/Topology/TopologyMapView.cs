using PlcSimulator.App.Shared;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Devices.Topology;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Conveyor.Topology;

/// <summary>
/// 「产线拓扑」2D 可视化视图：
/// 顶部提供设备筛选、缩放控制、分区显示与图例；左侧为原生 GDI+ 双缓冲 2D 画布；
/// 右侧为可折叠站台详情与上下游邻居卡；支持右键快捷操作并与路径诊断高亮联动。
/// </summary>
public sealed class TopologyMapView : UserControl
{
    private const string AllDevicesText = "全部设备";

    private readonly ToolStrip _toolStrip = new() { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
    private readonly ToolStripComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly ToolStripButton _fitButton = new("适应全图") { ToolTipText = "缩放并居中展示全部站台" };
    private readonly ToolStripButton _zoomOutButton = new("-") { ToolTipText = "缩小", DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };
    private readonly ToolStripLabel _zoomLabel = new("100%") { AutoSize = false, Width = 46, TextAlign = ContentAlignment.MiddleCenter };
    private readonly ToolStripButton _zoomInButton = new("+") { ToolTipText = "放大", DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };
    private readonly ToolStripButton _zoom100Button = new("100%") { ToolTipText = "恢复 100% 实际比例" };
    private readonly ToolStripButton _zonesButton = new("显示分区背景") { CheckOnClick = true, Checked = true };
    private readonly ToolStripButton _detailToggleButton = new("详情栏") { CheckOnClick = true, Checked = true };
    private readonly ToolStripButton _clearHighlightButton = new("清除路径高亮") { Enabled = false };
    private readonly ToolStripLabel _infoLabel = new(string.Empty) { Alignment = ToolStripItemAlignment.Right };

    private readonly FilterChipBar _legendBar = new() { SelectionMode = false };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
        FixedPanel = FixedPanel.Panel2,
    };

    private readonly TopologyCanvasControl _canvas = new();

    private readonly CardPanel _detailCard = new() { Dock = DockStyle.Fill, Padding = new Padding(12) };
    private readonly Label _detailTitle = new() { Text = "站台详情", AutoSize = true };
    private readonly Label _detailMeta = new() { Text = "点击画布中的站台查看详情与快捷操作", AutoSize = true };
    private readonly Label _detailState = new() { AutoSize = true };
    private readonly Label _detailNeighborsTitle = new() { Text = "上下游拓扑邻居（双击定位）", AutoSize = true };
    private readonly ListBox _neighborsList = new() { Height = 128, BorderStyle = BorderStyle.FixedSingle };
    private readonly Button _quickLoadButton = new() { Text = "有货", Height = 28, Enabled = false };
    private readonly Button _richLoadButton = new() { Text = "上货(带托盘信息)…", Height = 28, Enabled = false };
    private readonly Button _manualButton = new() { Text = "打手动", Height = 28, Enabled = false };
    private readonly Button _resetButton = new() { Text = "复位", Height = 28, Enabled = false };

    private readonly ContextMenuStrip _nodeMenu = new();
    private readonly ToolStripMenuItem _menuQuickLoad = new("有货（快捷）");
    private readonly ToolStripMenuItem _menuRichLoad = new("上货（带托盘信息）…");
    private readonly ToolStripMenuItem _menuClear = new("清空");
    private readonly ToolStripMenuItem _menuManual = new("打手动");
    private readonly ToolStripMenuItem _menuReset = new("复位");

    private SimulatorHost? _host;
    private TopologyLayoutModel _layout = TopologyLayoutModel.Empty;
    private TopologyHighlightOverlay _highlight = TopologyHighlightOverlay.Empty;
    private Dictionary<string, StationSnapshot> _snapshotLookup = new(StringComparer.Ordinal);
    private TopologyNodeLayout? _selectedNode;
    private bool _splitInitialized;
    private bool _updatingDeviceCombo;

    public TopologyMapView()
    {
        Dock = DockStyle.Fill;
        Font = UiTheme.UiFont;

        BuildToolbarAndLegend();
        BuildContextMenu();
        BuildDetailPanel();
        BuildSplitLayout();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (!_split.Panel2Collapsed)
        {
            bool fitted = UiTheme.ApplySafeSplit(_split, 260, 230, ratio: 0.72, applyRatio: !_splitInitialized);
            if (fitted)
            {
                _splitInitialized = true;
            }
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);

        if (Visible && _host is not null)
        {
            UpdateSnapshots(_host.Engine.Snapshots());
            _canvas.Invalidate();
        }
    }

    public void Bind(SimulatorHost host)
    {
        _host = host;
        _highlight = TopologyHighlightOverlay.Empty;
        _selectedNode = null;
        _clearHighlightButton.Enabled = false;

        _updatingDeviceCombo = true;
        try
        {
            _deviceCombo.Items.Clear();
            _deviceCombo.Items.Add(AllDevicesText);
            foreach (DeviceRuntime device in host.Devices)
            {
                _deviceCombo.Items.Add(device.Config.Id);
            }

            _deviceCombo.SelectedIndex = 0;
        }
        finally
        {
            _updatingDeviceCombo = false;
        }

        RebuildLayout();
        UpdateSnapshots(host.Engine.Snapshots());
    }

    public void UpdateSnapshots(IReadOnlyList<StationSnapshot> snapshots)
    {
        if (_host is null || !Visible)
        {
            return;
        }

        Dictionary<string, StationSnapshot> lookup = new(StringComparer.Ordinal);
        foreach (DeviceRuntime device in _host.Devices)
        {
            foreach ((string stationNo, StationSnapshot snap) in PathDiagnostics.BuildSnapshotLookup(device, snapshots))
            {
                lookup[stationNo] = snap;
            }
        }

        _snapshotLookup = lookup;
        _canvas.UpdateSnapshots(_snapshotLookup);
        RefreshSelectedDetail();
    }

    /// <summary>接收路径诊断高亮模型，自动定位并居中显示相关路径区域。</summary>
    public void ShowPathHighlight(TopologyHighlightOverlay overlay)
    {
        ArgumentNullException.ThrowIfNull(overlay);

        _highlight = overlay;
        _clearHighlightButton.Enabled = !overlay.IsEmpty;

        if (!string.IsNullOrWhiteSpace(overlay.DeviceId)
            && _deviceCombo.SelectedIndex > 0
            && !string.Equals(_deviceCombo.SelectedItem?.ToString(), overlay.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            int matchIdx = _deviceCombo.Items.IndexOf(overlay.DeviceId);
            _deviceCombo.SelectedIndex = matchIdx >= 0 ? matchIdx : 0;
        }

        _canvas.SetHighlight(_highlight);
        UpdateInfoLabel();

        if (!overlay.IsEmpty)
        {
            IReadOnlyList<string> stations = overlay.GetAllInvolvedStations();
            if (stations.Count > 0)
            {
                _canvas.FocusStations(stations);
                _canvas.SelectStation(overlay.FromStationNo, raiseEvent: true);
            }
        }
    }

    public void ClearHighlight()
    {
        _highlight = TopologyHighlightOverlay.Empty;
        _clearHighlightButton.Enabled = false;
        _canvas.SetHighlight(_highlight);
        UpdateInfoLabel();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.Apply(_nodeMenu);
        UiTheme.SectionTitle(_detailTitle);
        UiTheme.SectionTitle(_detailNeighborsTitle);
        UiTheme.MutedLabel(_detailMeta);
        UiTheme.AccentButton(_richLoadButton);
        _legendBar.ApplyTheme();
        _canvas.ApplyTheme();
        _fitButton.Image = UiIcons.GetToolbarIcon(UiIconKind.FitAll, UiTheme.Colors.Text);
        _zoomOutButton.Text = string.Empty;
        _zoomOutButton.Image = UiIcons.GetToolbarIcon(UiIconKind.ZoomOut, UiTheme.Colors.Text);
        _zoomInButton.Text = string.Empty;
        _zoomInButton.Image = UiIcons.GetToolbarIcon(UiIconKind.ZoomIn, UiTheme.Colors.Text);
        _zoomLabel.ForeColor = UiTheme.Colors.Muted;
        _infoLabel.ForeColor = !_highlight.IsEmpty ? UiTheme.Colors.Accent : UiTheme.Colors.Muted;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _nodeMenu.Dispose();
        }

        base.Dispose(disposing);
    }

    private void BuildToolbarAndLegend()
    {
        _deviceCombo.Items.Add(AllDevicesText);
        _deviceCombo.SelectedIndex = 0;
        _deviceCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_updatingDeviceCombo)
            {
                RebuildLayout();
            }
        };

        _fitButton.Click += (_, _) => _canvas.FitAll();
        _zoomOutButton.Click += (_, _) => _canvas.ZoomOut();
        _zoomInButton.Click += (_, _) => _canvas.ZoomIn();
        _zoom100Button.Click += (_, _) => _canvas.ResetZoom100();
        _zonesButton.CheckedChanged += (_, _) => _canvas.ShowZones = _zonesButton.Checked;
        _detailToggleButton.CheckedChanged += (_, _) => _split.Panel2Collapsed = !_detailToggleButton.Checked;
        _clearHighlightButton.Click += (_, _) => ClearHighlight();

        _toolStrip.Items.Add(new ToolStripLabel("设备"));
        _toolStrip.Items.Add(_deviceCombo);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_fitButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_zoomOutButton);
        _toolStrip.Items.Add(_zoomLabel);
        _toolStrip.Items.Add(_zoomInButton);
        _toolStrip.Items.Add(_zoom100Button);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_zonesButton);
        _toolStrip.Items.Add(_detailToggleButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_clearHighlightButton);
        _toolStrip.Items.Add(_infoLabel);

        _legendBar.AddChip("l_idle", "空闲", ChipToneKind.Neutral, clickable: false);
        _legendBar.AddChip("l_loaded", "有货 ●", ChipToneKind.Active, clickable: false);
        _legendBar.AddChip("l_exec", "动作中", ChipToneKind.Ready, clickable: false);
        _legendBar.AddChip("l_trans", "在途 ⇄", ChipToneKind.Ready, clickable: false);
        _legendBar.AddChip("l_wait", "等下游", ChipToneKind.Warning, clickable: false);
        _legendBar.AddChip("l_manual", "手动 [M/斜纹]", ChipToneKind.Warning, clickable: false);
        _legendBar.AddChip("l_fault", "故障", ChipToneKind.Error, clickable: false);
    }

    private void BuildContextMenu()
    {
        _menuQuickLoad.Click += (_, _) => ExecuteOnSelected(static m => m.SetLoaded(true));
        _menuRichLoad.Click += (_, _) => OpenRichInjectForSelected();
        _menuClear.Click += (_, _) => ExecuteOnSelected(static m => m.SetLoaded(false));
        _menuManual.Click += (_, _) => ExecuteOnSelected(static m => m.SetManual(!m.IsManual));
        _menuReset.Click += (_, _) => ExecuteOnSelected(static m => m.Reset());

        _nodeMenu.Items.Add(_menuQuickLoad);
        _nodeMenu.Items.Add(_menuRichLoad);
        _nodeMenu.Items.Add(_menuClear);
        _nodeMenu.Items.Add(new ToolStripSeparator());
        _nodeMenu.Items.Add(_menuManual);
        _nodeMenu.Items.Add(_menuReset);

        _nodeMenu.Opening += (_, e) =>
        {
            ConveyorStationMachine? machine = ResolveSelectedMachine();
            if (machine is null)
            {
                e.Cancel = true;
                return;
            }

            _menuManual.Text = machine.IsManual ? "恢复自动" : "打手动";
        };
    }

    private void BuildDetailPanel()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            AutoScroll = true,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _detailTitle.Margin = new Padding(0, 0, 0, 6);
        _detailMeta.Margin = new Padding(0, 0, 0, 8);
        _detailState.Margin = new Padding(0, 0, 0, 10);
        _detailCard.Resize += (_, _) => UpdateDetailWrapWidths();
        UpdateDetailWrapWidths();
        _detailNeighborsTitle.Margin = new Padding(0, 4, 0, 4);
        _neighborsList.Dock = DockStyle.Top;
        _neighborsList.DoubleClick += OnNeighborDoubleClick;

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 10, 0, 0),
        };
        _quickLoadButton.Width = 114;
        _richLoadButton.Width = 132;
        _manualButton.Width = 114;
        _resetButton.Width = 114;
        _quickLoadButton.Margin = new Padding(0, 0, 6, 6);
        _richLoadButton.Margin = new Padding(0, 0, 6, 6);
        _manualButton.Margin = new Padding(0, 0, 6, 6);
        _resetButton.Margin = new Padding(0, 0, 6, 6);

        _quickLoadButton.Click += (_, _) => ExecuteOnSelected(static m => m.SetLoaded(m.State == StationState.Idle));
        _richLoadButton.Click += (_, _) => OpenRichInjectForSelected();
        _manualButton.Click += (_, _) => ExecuteOnSelected(static m => m.SetManual(!m.IsManual));
        _resetButton.Click += (_, _) => ExecuteOnSelected(static m => m.Reset());

        actions.Controls.AddRange([_quickLoadButton, _richLoadButton, _manualButton, _resetButton]);

        layout.Controls.Add(_detailTitle, 0, 0);
        layout.Controls.Add(_detailMeta, 0, 1);
        layout.Controls.Add(_detailState, 0, 2);
        layout.Controls.Add(_detailNeighborsTitle, 0, 3);
        layout.Controls.Add(_neighborsList, 0, 4);
        layout.Controls.Add(actions, 0, 5);

        _detailCard.Controls.Add(layout);
    }

    private void BuildSplitLayout()
    {
        _canvas.NodeSelected += (_, node) =>
        {
            _selectedNode = node;
            RefreshSelectedDetail();
        };
        _canvas.NodeContextMenuRequested += (_, args) =>
        {
            _selectedNode = args.Node;
            RefreshSelectedDetail();
            _nodeMenu.Show(args.ScreenLocation);
        };
        _canvas.ZoomChanged += (_, zoom) => _zoomLabel.Text = $"{Math.Round(zoom * 100):F0}%";

        _split.Panel1.Controls.Add(_canvas);
        _split.Panel2.Controls.Add(_detailCard);

        Controls.Add(_split);
        Controls.Add(_legendBar);
        Controls.Add(_toolStrip);
    }

    private void RebuildLayout()
    {
        if (_host is null)
        {
            _layout = TopologyLayoutModel.Empty;
            _canvas.SetLayout(_layout);
            UpdateInfoLabel();
            return;
        }

        string? selectedDevice = _deviceCombo.SelectedIndex > 0 ? _deviceCombo.SelectedItem?.ToString() : null;
        if (!_highlight.IsEmpty
            && selectedDevice is not null
            && !string.IsNullOrWhiteSpace(_highlight.DeviceId)
            && !string.Equals(_highlight.DeviceId, selectedDevice, StringComparison.OrdinalIgnoreCase))
        {
            _highlight = TopologyHighlightOverlay.Empty;
            _clearHighlightButton.Enabled = false;
        }

        IEnumerable<DeviceRuntime> devices = selectedDevice is null
            ? _host.Devices
            : _host.Devices.Where(d => string.Equals(d.Config.Id, selectedDevice, StringComparison.OrdinalIgnoreCase));

        _layout = TopologyLayoutBuilder.Build(devices);
        _canvas.SetLayout(_layout, fitToView: true);
        _selectedNode = _canvas.SelectedStationNo is null ? null : _layout.FindNode(_canvas.SelectedStationNo);
        _canvas.SetHighlight(_highlight);
        _zoomLabel.Text = $"{Math.Round(_canvas.CurrentZoom * 100):F0}%";
        UpdateInfoLabel();
        RefreshSelectedDetail();
    }

    private void UpdateInfoLabel()
    {
        if (!_highlight.IsEmpty)
        {
            _infoLabel.Text = $"路径高亮：{_highlight.Summary}";
            _infoLabel.ForeColor = UiTheme.Colors.Accent;
            return;
        }

        string fallback = _layout.HasFallbackNodes ? "（含自动网格兜底排布）" : string.Empty;
        _infoLabel.Text = $"节点 {_layout.Nodes.Count} · 有向边 {_layout.Edges.Count}{fallback}";
        _infoLabel.ForeColor = UiTheme.Colors.Muted;
    }

    private void RefreshSelectedDetail()
    {
        if (_selectedNode is null)
        {
            _detailTitle.Text = "站台详情";
            _detailMeta.Text = "左键点击画布站台查看详情，右键可执行快捷注入/手动/复位；滚轮缩放、左键空白或中键拖拽平移。";
            _detailState.Text = string.Empty;
            _neighborsList.Items.Clear();
            SetActionButtonsEnabled(false);
            return;
        }

        TopologyNodeLayout node = _selectedNode;
        _detailTitle.Text = $"站台 {node.StationNo}";

        List<string> meta =
        [
            $"设备：{node.DeviceId}",
            $"名称：{(string.IsNullOrWhiteSpace(node.Name) ? node.StationNo : node.Name)}",
        ];
        if (!string.IsNullOrWhiteSpace(node.ZoneCode)) meta.Add($"分区：{node.ZoneCode}");
        if (!string.IsNullOrWhiteSpace(node.Remark)) meta.Add($"备注：{node.Remark}");
        if (!string.IsNullOrWhiteSpace(node.ArrowDirection)) meta.Add($"方向值：{node.ArrowDirection}");
        if (node.IsAlias) meta.Add($"物理主站台：{node.PrimaryStationNo}");
        _detailMeta.Text = string.Join(Environment.NewLine, meta);

        bool hasSnap = _snapshotLookup.TryGetValue(node.StationNo, out StationSnapshot snap)
            || _snapshotLookup.TryGetValue(node.PrimaryStationNo, out snap);

        if (hasSnap)
        {
            _detailState.Text = string.Join(
                Environment.NewLine,
                [
                    $"状态：{snap.StateText}（{(snap.Manual ? "手动" : "自动")}）",
                    $"停留：{snap.TimeInState.TotalSeconds:F1} s",
                    $"任务号：{(string.IsNullOrEmpty(snap.TaskDisplay) ? "—" : snap.TaskDisplay)}",
                    $"条码：{(string.IsNullOrEmpty(snap.Barcode) ? "—" : snap.Barcode)}",
                    $"步骤：{snap.LastEvent}",
                ]);

            _quickLoadButton.Text = snap.State == StationState.Idle ? "有货" : "清空";
            _manualButton.Text = snap.Manual ? "恢复自动" : "打手动";
        }
        else
        {
            _detailState.Text = "状态：未关联运行快照";
            _quickLoadButton.Text = "有货";
            _manualButton.Text = "打手动";
        }

        RefreshNeighborsList(node.StationNo);
        SetActionButtonsEnabled(ResolveSelectedMachine() is not null);
    }

    private void RefreshNeighborsList(string stationNo)
    {
        List<NeighborItem> nextItems = [];
        foreach (TopologyEdgeLayout edge in _layout.Edges)
        {
            if (string.Equals(edge.ToStationNo, stationNo, StringComparison.Ordinal))
            {
                nextItems.Add(new NeighborItem(edge.FromStationNo, $"← 上游 {edge.FromStationNo}"));
            }
        }

        foreach (TopologyEdgeLayout edge in _layout.Edges)
        {
            if (string.Equals(edge.FromStationNo, stationNo, StringComparison.Ordinal))
            {
                nextItems.Add(new NeighborItem(edge.ToStationNo, $"→ 下游 {edge.ToStationNo}"));
            }
        }

        if (_neighborsList.Items.Count == nextItems.Count)
        {
            bool same = true;
            for (int i = 0; i < nextItems.Count; i++)
            {
                if (!string.Equals(_neighborsList.Items[i]?.ToString(), nextItems[i].Label, StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        _neighborsList.BeginUpdate();
        try
        {
            _neighborsList.Items.Clear();
            foreach (NeighborItem item in nextItems)
            {
                _neighborsList.Items.Add(item);
            }
        }
        finally
        {
            _neighborsList.EndUpdate();
        }
    }

    private void OnNeighborDoubleClick(object? sender, EventArgs e)
    {
        if (_neighborsList.SelectedItem is not NeighborItem item)
        {
            return;
        }

        _canvas.SelectStation(item.StationNo, raiseEvent: true);
        _canvas.FocusStations([item.StationNo]);
    }

    private void SetActionButtonsEnabled(bool enabled)
    {
        _quickLoadButton.Enabled = enabled;
        _richLoadButton.Enabled = enabled;
        _manualButton.Enabled = enabled;
        _resetButton.Enabled = enabled;
    }

    private ConveyorStationMachine? ResolveSelectedMachine()
    {
        if (_host is null || _selectedNode is null)
        {
            return null;
        }

        return _host.Engine.Find(_selectedNode.PrimaryStationNo)
            ?? _host.Engine.Find(_selectedNode.StationNo);
    }

    private void ExecuteOnSelected(Action<ConveyorStationMachine> action)
    {
        ConveyorStationMachine? machine = ResolveSelectedMachine();
        if (_host is null || machine is null)
        {
            return;
        }

        _host.Engine.Enqueue(() => action(machine));
    }

    private void UpdateDetailWrapWidths()
    {
        int available = Math.Max(140, _detailCard.ClientSize.Width - _detailCard.Padding.Horizontal - 22);
        _detailMeta.MaximumSize = new Size(available, 0);
        _detailState.MaximumSize = new Size(available, 0);
    }

    private void OpenRichInjectForSelected()
    {
        ConveyorStationMachine? machine = ResolveSelectedMachine();
        if (_host is null || machine is null)
        {
            return;
        }

        string[] choices = machine.Station.Device.Stations
            .Select(static s => s.StationNo)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        ProtocolDefinition protocol = machine.Station.Device.ProtocolDefinition;
        ConveyorSemanticsConfig sem = protocol.ConveyorSemantics ?? new ConveyorSemanticsConfig();
        bool taskNumRequiresInteger = !string.IsNullOrWhiteSpace(sem.TaskNumField)
            && protocol.TryGetField("read", sem.TaskNumField, out ProtocolFieldConfig taskField)
            && taskField.DataType is not FieldKind.Ascii and not FieldKind.Hex;
        bool toStationRequiresInteger = !string.IsNullOrWhiteSpace(sem.ToField)
            && protocol.TryGetField("read", sem.ToField, out ProtocolFieldConfig toField)
            && toField.DataType is not FieldKind.Ascii and not FieldKind.Hex;
        int? maxBarcodeBytes = !string.IsNullOrWhiteSpace(sem.BarcodeField)
            && protocol.TryGetFieldWithFallback("read", sem.BarcodeField, out ProtocolFieldConfig barcodeField, out _)
            && barcodeField.EffectiveSizeInBytes > 0
            ? barcodeField.EffectiveSizeInBytes
            : null;

        using var dialog = new CargoInjectDialog(
            $"站台 {machine.Station.StationNo}",
            choices,
            machine.Snapshot().Barcode,
            taskNumRequiresInteger,
            toStationRequiresInteger,
            maxBarcodeBytes);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string barcode = dialog.Barcode;
        long goodsType = dialog.GoodsType;
        string taskCode = dialog.TaskCode;
        string toStationNo = dialog.ToStationNo;
        _host.Engine.Enqueue(() =>
        {
            if (!machine.TryInjectCargo(barcode, goodsType, taskCode, toStationNo, out string error)
                && !IsDisposed
                && IsHandleCreated)
            {
                try
                {
                    BeginInvoke(() => MessageBox.Show(this, error, "无法上货", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }
        });
    }

    private sealed record NeighborItem(string StationNo, string Label)
    {
        public override string ToString() => Label;
    }
}
