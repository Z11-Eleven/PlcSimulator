using PlcSimulator.App.Shared;
using PlcSimulator.Core.Faults;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Conveyor;

/// <summary>
/// 流程状态机面板：
/// 顶部提供 KPI 摘要胶囊条与快捷筛选芯片，支持 Ctrl/Shift 多选右键批量操控、
/// 一键全部复位以及富信息“上货（带托盘信息）…”。
/// </summary>
public sealed class StationStateView : UserControl
{
    private const int ColumnDevice = 0;
    private const int ColumnStation = 1;
    private const int ColumnState = 2;
    private const int ColumnStep = 3;
    private const int ColumnDwell = 4;
    private const int ColumnTaskNum = 5;
    private const int ColumnBarcode = 6;
    private const int ColumnInject = 7;
    private const int ColumnManual = 8;
    private const int ColumnReset = 9;

    private const string FilterAll = "all";
    private const string FilterActive = "active";
    private const string FilterBlocked = "blocked";
    private const string FilterManual = "manual";
    private const string FilterFault = "fault";

    private const string KpiConnections = "kpi_conn";
    private const string KpiLoaded = "kpi_loaded";
    private const string KpiBlocked = "kpi_blocked";
    private const string KpiManual = "kpi_manual";
    private const string KpiFault = "kpi_fault";

    private readonly FilterChipBar _kpiBar = new() { SelectionMode = false };
    private readonly FilterChipBar _filterChips = new() { SelectionMode = true };
    private readonly DeviceSearchBar _search = new();
    private readonly ToolStripButton _richInjectButton = new("上货(带托盘信息)…")
    {
        ToolTipText = "对选中站台写入条码、货型、任务号与目标站台并置为有货",
    };
    private readonly ToolStripButton _resetAllButton = new("一键全部复位")
    {
        ToolTipText = "按配置初值复位当前全部站台状态",
    };

    private readonly BufferedDataGridView _grid = new();
    private readonly ContextMenuStrip _contextMenu = new();
    private readonly ToolStripMenuItem _menuRichInject = new("上货（带托盘信息）…");
    private readonly ToolStripMenuItem _menuBatchManual = new("全部打手动");
    private readonly ToolStripMenuItem _menuBatchAuto = new("全部恢复自动");
    private readonly ToolStripMenuItem _menuBatchClear = new("批量清空");
    private readonly ToolStripMenuItem _menuBatchReset = new("批量复位");

    private SimulatorHost? _host;
    private SimulationEngine? _engine;
    private List<ConveyorStationMachine> _machines = [];
    private IReadOnlyList<StationSnapshot> _latestSnapshots = [];
    private string _activeChip = FilterAll;

    public StationStateView()
    {
        Dock = DockStyle.Fill;
        BuildKpiAndFilterBars();
        BuildContextMenu();
        BuildGrid();

        // Dock Z-order：Fill 先加，Top 后加（最后加的位于最上方）。
        Controls.Add(_grid);
        Controls.Add(_filterChips);
        Controls.Add(_search);
        Controls.Add(_kpiBar);
    }

    /// <summary>用户点击顶部「故障注入」KPI 胶囊时触发，供父窗口切至故障注入页。</summary>
    public event EventHandler? FaultKpiClicked;

    public void Bind(SimulatorHost host)
    {
        _host = host;
        _engine = host.Engine;
        _machines = [.. host.Engine.Machines];
        _latestSnapshots = host.Engine.Snapshots();

        _grid.Rows.Clear();

        foreach (ConveyorStationMachine machine in _machines)
        {
            _grid.Rows.Add(
                machine.Station.Device.Config.Id,
                machine.Station.StationNo,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                machine.State == StationState.Idle ? "有货" : "清空",
                ManualButtonText(machine.IsManual),
                "复位");
        }

        Update(_latestSnapshots);
        ApplyFilter(resetCursor: true);
    }

    public void Update(IReadOnlyList<StationSnapshot> snapshots)
    {
        _latestSnapshots = snapshots;
        int count = Math.Min(snapshots.Count, _grid.Rows.Count);

        int loadedOrBusy = 0;
        int blocked = 0;
        int manual = 0;
        int fault = 0;
        bool visibilityChanged = false;

        for (int i = 0; i < count; i++)
        {
            StationSnapshot snapshot = snapshots[i];
            DataGridViewRow row = _grid.Rows[i];

            if (IsLoadedOrBusy(snapshot.State)) loadedOrBusy++;
            if (snapshot.State == StationState.WaitingDownstream) blocked++;
            if (snapshot.Manual) manual++;
            if (snapshot.State == StationState.Fault) fault++;

            SetCell(row, ColumnState, snapshot.StateText);
            SetCell(row, ColumnStep, snapshot.LastEvent);
            SetCell(row, ColumnDwell, $"{snapshot.TimeInState.TotalSeconds:F1} s");
            SetCell(row, ColumnTaskNum, snapshot.TaskDisplay);
            SetCell(row, ColumnBarcode, snapshot.Barcode);
            SetCell(row, ColumnInject, snapshot.State == StationState.Idle ? "有货" : "清空");
            SetCell(row, ColumnManual, ManualButtonText(snapshot.Manual));

            StateTone(snapshot.State).Apply(row.Cells[ColumnState].Style);

            // 手动站台整行铺底色，堵塞时一眼能看出卡在哪个站台。
            Color rowColor = snapshot.Manual ? UiTheme.Colors.Warning.Back : UiTheme.Colors.Surface;
            if (row.DefaultCellStyle.BackColor != rowColor)
            {
                row.DefaultCellStyle.BackColor = rowColor;
            }

            if (row.DefaultCellStyle.ForeColor != UiTheme.Colors.Text)
            {
                row.DefaultCellStyle.ForeColor = UiTheme.Colors.Text;
            }

            if (row.DefaultCellStyle.SelectionBackColor != UiTheme.Colors.Selection)
            {
                row.DefaultCellStyle.SelectionBackColor = UiTheme.Colors.Selection;
            }

            if (row.DefaultCellStyle.SelectionForeColor != UiTheme.Colors.Text)
            {
                row.DefaultCellStyle.SelectionForeColor = UiTheme.Colors.Text;
            }

            bool shouldBeVisible = MatchesCombinedFilter(i, in snapshot);
            if (row.Visible != shouldBeVisible)
            {
                if (!shouldBeVisible && _grid.CurrentCell?.RowIndex == i)
                {
                    _grid.CurrentCell = null;
                }

                row.Visible = shouldBeVisible;
                visibilityChanged = true;
            }
        }

        UpdateKpisAndChips(count, loadedOrBusy, blocked, manual, fault);

        if (visibilityChanged)
        {
            UpdateVisibleCountLabel();
        }
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _kpiBar.ApplyTheme();
        _filterChips.ApplyTheme();
        if (_engine is not null)
        {
            Update(_engine.Snapshots());
        }

        _grid.Invalidate();
    }

    private void BuildKpiAndFilterBars()
    {
        _kpiBar.AddChip(KpiConnections, "在线连接 0", ChipToneKind.Neutral, "当前活跃客户端 TCP 连接总数", clickable: false);
        _kpiBar.AddChip(KpiLoaded, "有货/作业 0", ChipToneKind.Active, "点击筛选有货或作业中的站台");
        _kpiBar.AddChip(KpiBlocked, "等待下游 0", ChipToneKind.Neutral, "点击筛选处于等待下游堵塞的站台");
        _kpiBar.AddChip(KpiManual, "手动 0", ChipToneKind.Neutral, "点击筛选处于手动状态的站台");
        _kpiBar.AddChip(KpiFault, "故障注入 未启用", ChipToneKind.Neutral, "点击切换到「故障注入」页签");
        _kpiBar.ChipClicked += OnKpiChipClicked;

        _filterChips.AddChip(FilterAll, "全部", ChipToneKind.Neutral);
        _filterChips.AddChip(FilterActive, "有货或作业中", ChipToneKind.Active);
        _filterChips.AddChip(FilterBlocked, "堵塞(等下游)", ChipToneKind.Warning);
        _filterChips.AddChip(FilterManual, "手动", ChipToneKind.Warning);
        _filterChips.AddChip(FilterFault, "故障", ChipToneKind.Error);
        _filterChips.SelectionChanged += (_, key) =>
        {
            _activeChip = key;
            ApplyFilter(resetCursor: true);
        };

        _search.Items.Add(new ToolStripSeparator());
        _search.Items.Add(_richInjectButton);
        _search.Items.Add(_resetAllButton);

        _richInjectButton.Click += (_, _) => OpenRichInjectForSelection();
        _resetAllButton.Click += (_, _) => ResetAllStations();
        _search.QueryChanged += (_, _) => ApplyFilter(resetCursor: true);
    }

    private void BuildContextMenu()
    {
        _menuRichInject.Click += (_, _) => OpenRichInjectForSelection();
        _menuBatchManual.Click += (_, _) => ApplyBatchAction(static m => m.SetManual(true));
        _menuBatchAuto.Click += (_, _) => ApplyBatchAction(static m => m.SetManual(false));
        _menuBatchClear.Click += (_, _) => ApplyBatchAction(static m => m.SetLoaded(false));
        _menuBatchReset.Click += (_, _) => ApplyBatchAction(static m => m.Reset());

        _contextMenu.Items.Add(_menuRichInject);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(_menuBatchManual);
        _contextMenu.Items.Add(_menuBatchAuto);
        _contextMenu.Items.Add(_menuBatchClear);
        _contextMenu.Items.Add(_menuBatchReset);

        _contextMenu.Opening += (_, e) =>
        {
            List<ConveyorStationMachine> selected = GetSelectedMachines();
            if (selected.Count == 0)
            {
                e.Cancel = true;
                return;
            }

            string suffix = selected.Count > 1 ? $"（{selected.Count} 项）" : string.Empty;
            _menuRichInject.Text = $"上货（带托盘信息）…{suffix}";
            _menuBatchManual.Text = $"全部打手动{suffix}";
            _menuBatchAuto.Text = $"全部恢复自动{suffix}";
            _menuBatchClear.Text = $"批量清空{suffix}";
            _menuBatchReset.Text = $"批量复位{suffix}";
        };
    }

    private void OnKpiChipClicked(object? sender, string key)
    {
        switch (key)
        {
            case KpiLoaded:
                _filterChips.SelectChip(FilterActive);
                break;
            case KpiBlocked:
                _filterChips.SelectChip(FilterBlocked);
                break;
            case KpiManual:
                _filterChips.SelectChip(FilterManual);
                break;
            case KpiFault:
                FaultKpiClicked?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void UpdateKpisAndChips(int total, int loadedOrBusy, int blocked, int manual, int fault)
    {
        int connections = _host?.ActiveConnectionCount ?? 0;
        IFaultInjector? injector = _host?.FaultInjector;
        bool globalEnabled = injector?.GlobalEnabled == true;
        IReadOnlyList<FaultRuleStatus> rules = injector?.Rules ?? [];
        int activeRules = rules.Count(static r => r.RuntimeEnabled);
        int faultHits = rules.Sum(static r => r.HitCount);
        bool faultActive = globalEnabled && activeRules > 0;

        string faultText = faultActive
            ? $"故障注入 {activeRules}规则 · 命中{faultHits}"
            : (rules.Count > 0 ? "故障注入 已暂停" : "故障注入 未启用");

        _kpiBar.UpdateChip(
            KpiConnections,
            $"在线连接 {connections}",
            connections > 0 ? ChipToneKind.Ready : ChipToneKind.Neutral);
        _kpiBar.UpdateChip(
            KpiLoaded,
            $"有货/作业 {loadedOrBusy}",
            loadedOrBusy > 0 ? ChipToneKind.Active : ChipToneKind.Neutral);
        _kpiBar.UpdateChip(
            KpiBlocked,
            $"等待下游 {blocked}",
            blocked > 0 ? ChipToneKind.Warning : ChipToneKind.Neutral);
        _kpiBar.UpdateChip(
            KpiManual,
            $"手动 {manual}",
            manual > 0 ? ChipToneKind.Warning : ChipToneKind.Neutral);
        _kpiBar.UpdateChip(
            KpiFault,
            faultText,
            faultActive ? ChipToneKind.Error : ChipToneKind.Neutral);

        _filterChips.UpdateChip(FilterAll, $"全部 ({total})");
        _filterChips.UpdateChip(FilterActive, $"有货或作业中 ({loadedOrBusy})");
        _filterChips.UpdateChip(FilterBlocked, $"堵塞(等下游) ({blocked})");
        _filterChips.UpdateChip(FilterManual, $"手动 ({manual})");
        _filterChips.UpdateChip(FilterFault, $"故障 ({fault})");
    }

    private void ApplyFilter(bool resetCursor)
    {
        if (resetCursor)
        {
            _grid.CurrentCell = null;
        }

        int visible = 0;
        for (int i = 0; i < _machines.Count && i < _grid.Rows.Count; i++)
        {
            StationSnapshot snapshot = i < _latestSnapshots.Count
                ? _latestSnapshots[i]
                : _machines[i].Snapshot();

            bool match = MatchesCombinedFilter(i, in snapshot);
            if (!match && _grid.CurrentCell?.RowIndex == i)
            {
                _grid.CurrentCell = null;
            }

            _grid.Rows[i].Visible = match;
            if (match)
            {
                visible++;
            }
        }

        if (resetCursor)
        {
            DataGridViewRow? first = _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(static row => row.Visible);
            if (first is not null)
            {
                if (_grid.DisplayedRowCount(true) > 0 && first.Index >= 0 && first.Index < _grid.RowCount)
                {
                    try
                    {
                        _grid.FirstDisplayedScrollingRowIndex = first.Index;
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                _grid.CurrentCell = first.Cells[ColumnStation];
            }
        }

        _search.ShowResult(visible, _machines.Count, "个站台");
    }

    private void UpdateVisibleCountLabel()
    {
        int visible = _grid.Rows.Cast<DataGridViewRow>().Count(static row => row.Visible);
        _search.ShowResult(visible, _machines.Count, "个站台");
    }

    private bool MatchesCombinedFilter(int machineIndex, in StationSnapshot snapshot)
    {
        if (machineIndex < 0 || machineIndex >= _machines.Count)
        {
            return false;
        }

        bool stateMatch = _activeChip switch
        {
            FilterActive => IsLoadedOrBusy(snapshot.State),
            FilterBlocked => snapshot.State == StationState.WaitingDownstream,
            FilterManual => snapshot.Manual,
            FilterFault => snapshot.State == StationState.Fault,
            _ => true,
        };

        if (!stateMatch)
        {
            return false;
        }

        StationRuntime station = _machines[machineIndex].Station;
        return station.Device.Stations.Any(candidate =>
            candidate.PrimaryStationNo == station.PrimaryStationNo && _search.Matches(candidate));
    }

    private static bool IsLoadedOrBusy(StationState state)
        => state is StationState.Loaded
            or StationState.Executing
            or StationState.WaitingDownstream
            or StationState.Transferring
            or StationState.Done;

    private static string ManualButtonText(bool manual) => manual ? "恢复自动" : "打手动";

    private static UiTheme.Tone StateTone(StationState state) => state switch
    {
        StationState.Executing or StationState.Transferring => UiTheme.Colors.Ready,
        StationState.WaitingDownstream => UiTheme.Colors.Warning,
        StationState.Fault => UiTheme.Colors.Error,
        StationState.Loaded or StationState.Done => UiTheme.Colors.Active,
        _ => new(UiTheme.Colors.Panel, UiTheme.Colors.Muted),
    };

    private static void SetCell(DataGridViewRow row, int columnIndex, string value)
    {
        if (!string.Equals(row.Cells[columnIndex].Value as string, value, StringComparison.Ordinal))
        {
            row.Cells[columnIndex].Value = value;
        }
    }

    private void BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.RowHeadersWidth = 40;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = true;
        _grid.ContextMenuStrip = _contextMenu;

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 115, MinimumWidth = 128, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "站台", FillWeight = 62, MinimumWidth = 60, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态", FillWeight = 76, MinimumWidth = 68, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前步骤", FillWeight = 250, MinimumWidth = 120, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "停留", FillWeight = 60, MinimumWidth = 58, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "任务号", FillWeight = 68, MinimumWidth = 68, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "条码", FillWeight = 130, MinimumWidth = 96, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "注入", FillWeight = 76, MinimumWidth = 72, UseColumnTextForButtonValue = false });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "手动", FillWeight = 78, MinimumWidth = 76, UseColumnTextForButtonValue = false });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "复位", FillWeight = 64, MinimumWidth = 72, UseColumnTextForButtonValue = false });

        _grid.CellContentClick += OnCellContentClick;
        _grid.CellMouseDown += OnCellMouseDown;
        _grid.Columns[ColumnInject].CellTemplate!.ToolTipText = "有货：快捷注入模拟货物（右键或工具栏可带托盘信息上货）。清空：取消本站搬运。";
        _grid.Columns[ColumnManual].CellTemplate!.ToolTipText = "暂停或恢复本站机械动作。手动时暂停接货。";
        _grid.Columns[ColumnReset].CellTemplate!.ToolTipText = "按配置初值重建本站状态，包括手动／自动模式。";
        _grid.DataError += (_, e) => e.ThrowException = false;
    }

    private void OnCellMouseDown(object? sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right || e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count)
        {
            return;
        }

        DataGridViewRow clicked = _grid.Rows[e.RowIndex];
        if (!clicked.Selected)
        {
            _grid.ClearSelection();
            clicked.Selected = true;
            _grid.CurrentCell = clicked.Cells[Math.Max(0, e.ColumnIndex)];
        }
    }

    private void OnCellContentClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _machines.Count)
        {
            return;
        }

        ConveyorStationMachine machine = _machines[e.RowIndex];

        switch (e.ColumnIndex)
        {
            case ColumnInject:
                Post(() => machine.SetLoaded(machine.State == StationState.Idle));
                break;

            case ColumnManual:
                Post(() => machine.SetManual(!machine.IsManual));
                break;

            case ColumnReset:
                Post(machine.Reset);
                break;

            default:
                break;
        }
    }

    private List<ConveyorStationMachine> GetSelectedMachines()
    {
        List<ConveyorStationMachine> result = [];
        foreach (DataGridViewRow row in _grid.SelectedRows)
        {
            if (row.Visible && row.Index >= 0 && row.Index < _machines.Count)
            {
                result.Add(_machines[row.Index]);
            }
        }

        if (result.Count == 0
            && _grid.CurrentRow is { Visible: true } current
            && current.Index >= 0
            && current.Index < _machines.Count)
        {
            result.Add(_machines[current.Index]);
        }

        return result;
    }

    private void ApplyBatchAction(Action<ConveyorStationMachine> action)
    {
        List<ConveyorStationMachine> targets = GetSelectedMachines();
        if (targets.Count == 0)
        {
            return;
        }

        Post(() =>
        {
            foreach (ConveyorStationMachine machine in targets)
            {
                action(machine);
            }
        });
    }

    private void OpenRichInjectForSelection()
    {
        List<ConveyorStationMachine> targets = GetSelectedMachines();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "请先在列表中选中一个或多个站台。", "未选择站台", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string title = targets.Count == 1
            ? $"站台 {targets[0].Station.StationNo}"
            : $"已选 {targets.Count} 个站台";

        string[] stationChoices = targets
            .SelectMany(static m => m.Station.Device.Stations)
            .Select(static s => s.StationNo)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        bool taskRequiresInt = targets.All(static m => IsIntegerField(m.Station.Device.ProtocolDefinition, m.Station.Device.ProtocolDefinition.ConveyorSemantics?.TaskNumField));
        bool toRequiresInt = targets.All(static m => IsIntegerField(m.Station.Device.ProtocolDefinition, m.Station.Device.ProtocolDefinition.ConveyorSemantics?.ToField));

        string? initialBarcode = targets.Count == 1 ? targets[0].Snapshot().Barcode : null;

        using var dialog = new CargoInjectDialog(title, stationChoices, initialBarcode, taskRequiresInt, toRequiresInt);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string barcode = dialog.Barcode;
        long goodsType = dialog.GoodsType;
        string taskCode = dialog.TaskCode;
        string toStationNo = dialog.ToStationNo;

        int busyCount = targets.Count(static m => m.IsBusy);
        Post(() =>
        {
            foreach (ConveyorStationMachine machine in targets)
            {
                machine.InjectCargo(barcode, goodsType, taskCode, toStationNo);
            }
        });

        if (busyCount > 0)
        {
            int applied = targets.Count - busyCount;
            MessageBox.Show(
                this,
                applied > 0
                    ? $"已对 {applied} 个站台执行上货；另有 {busyCount} 个站台正在作业中，已跳过以免中断在途任务。"
                    : $"选中的 {busyCount} 个站台均正在作业中，已跳过上货。",
                "批量上货提示",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
    }

    private static bool IsIntegerField(ProtocolDefinition protocol, string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)
            || !protocol.TryGetField("read", fieldName, out ProtocolFieldConfig field))
        {
            return false;
        }

        return field.DataType is not (FieldKind.Ascii or FieldKind.Hex);
    }

    private void ResetAllStations()
    {
        if (_machines.Count == 0)
        {
            return;
        }

        DialogResult confirm = MessageBox.Show(
            FindForm(),
            $"确定要按配置初值一键复位全部 {_machines.Count} 个站台吗？在途任务与手动状态将被重置。",
            "确认全部复位",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.OK)
        {
            return;
        }

        List<ConveyorStationMachine> all = [.. _machines];
        Post(() =>
        {
            foreach (ConveyorStationMachine machine in all)
            {
                machine.Reset();
            }
        });
    }

    /// <summary>交回引擎线程执行，避免与同一时刻的 tick 抢状态机字段。</summary>
    private void Post(Action action) => _engine?.Enqueue(action);
}
