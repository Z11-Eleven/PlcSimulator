using System.Globalization;
using PlcSimulator.App.Shared;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Conveyor;

/// <summary>
/// 输送机内置“模拟 WCS 自测”发单面板：
/// 支持按当前设备协议写入指令区触发真实逐站搬运、起点无货时自动先上货、
/// 可选自动应答完成握手清零，并实时追踪发单记录状态流转。
/// </summary>
public sealed class ConveyorSelfTestView : UserControl
{
    private const int MaxRecords = 200;

    private const int ColTime = 0;
    private const int ColDevice = 1;
    private const int ColRoute = 2;
    private const int ColTask = 3;
    private const int ColBarcode = 4;
    private const int ColStage = 5;
    private const int ColDetail = 6;

    private readonly SelfTestWarningBanner _warningBanner = new();

    private readonly CardPanel _formCard = new()
    {
        Dock = DockStyle.Top,
        Padding = new Padding(12, 10, 12, 10),
        Margin = new Padding(0, 6, 0, 6),
    };
    private readonly Label _formTitle = new() { Text = "模拟 WCS 搬运任务下发", AutoSize = true };
    private readonly Label _protocolHint = new() { AutoSize = true };
    private readonly ComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly ComboBox _startStationCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 175 };
    private readonly ComboBox _targetStationCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 175 };
    private readonly Label _routePreviewLabel = new() { AutoSize = true };

    private readonly TextBox _barcodeBox = new() { Width = 170, PlaceholderText = "如 PLT2612270001（可选）" };
    private readonly Button _randomBarcodeButton = new() { Text = "随机生成", Width = 78, Height = 26 };
    private readonly TextBox _taskCodeBox = new() { Width = 110, PlaceholderText = "如 1001" };
    private readonly Button _nextTaskButton = new() { Text = "自动递增", Width = 78, Height = 26 };
    private readonly NumericUpDown _goodsTypeInput = new() { Minimum = 0, Maximum = 65535, Value = 1, Width = 86 };

    private readonly CheckBox _autoInjectCheck = new()
    {
        Text = "起点无货时自动先上货",
        Checked = true,
        AutoSize = true,
    };
    private readonly CheckBox _autoAckCheck = new()
    {
        Text = "自动应答完成握手清零",
        Checked = true,
        AutoSize = true,
    };
    private readonly Button _dispatchButton = new() { Text = "一键下发搬运任务", Width = 148, Height = 30 };
    private readonly Label _feedbackLabel = new() { AutoSize = true };

    private readonly Panel _recordsHost = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
    private readonly CardPanel _recordsCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _recordsHeader = new() { Dock = DockStyle.Top, Height = 34, Padding = new Padding(10, 4, 8, 4) };
    private readonly Label _recordsTitle = new() { Text = "自测发单记录与状态流转", Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(0, 4, 0, 0) };
    private readonly Label _activeSummaryLabel = new() { Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(14, 5, 0, 0) };
    private readonly Button _clearRecordsButton = new() { Text = "清空记录", Dock = DockStyle.Right, Width = 82, Height = 24 };
    private readonly BufferedDataGridView _recordsGrid = new();

    private readonly List<DeviceRuntime> _devices = [];
    private readonly List<StationRuntime> _currentStations = [];
    private readonly List<SelfTestRecord> _records = [];

    private SimulatorHost? _host;
    private long _nextTaskSeed = 1001;
    private long _recordSequence;
    private bool _binding;

    public ConveyorSelfTestView()
    {
        Dock = DockStyle.Fill;
        Padding = new Padding(8, 6, 8, 6);
        Font = UiTheme.UiFont;

        _taskCodeBox.Text = _nextTaskSeed.ToString(CultureInfo.InvariantCulture);
        _barcodeBox.Text = GenerateRandomBarcode();

        BuildFormCard();
        BuildRecordsCard();

        // Dock 顺序：Fill 先加，Top 后加（最后加入的警示横幅位于最顶部）。
        Controls.Add(_recordsHost);
        Controls.Add(_formCard);
        Controls.Add(_warningBanner);
    }

    public void Bind(SimulatorHost host)
    {
        _binding = true;
        try
        {
            _host = host;
            _devices.Clear();
            _devices.AddRange(host.Devices);

            // 重载宿主后旧记录不再属于新引擎，标记未终结记录为已解绑并清空待应答状态。
            foreach (SelfTestRecord record in _records)
            {
                if (!record.IsTerminal)
                {
                    record.Stage = SelfTestStage.Cancelled;
                    record.Detail = "会话已重新加载，停止追踪旧任务";
                }
            }

            _deviceCombo.Items.Clear();
            foreach (DeviceRuntime device in _devices)
            {
                _deviceCombo.Items.Add(FormatDeviceLabel(device));
            }

            if (_devices.Count > 0)
            {
                _deviceCombo.SelectedIndex = 0;
                PopulateStations(_devices[0]);
            }
            else
            {
                PopulateStations(null);
            }

            _feedbackLabel.Text = _devices.Count > 0
                ? "就绪：选择起终点并点击「一键下发搬运任务」。"
                : "当前配置没有启用的输送机设备。";
            RefreshRecordsGrid();
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>由主窗体 UI 周期刷新调用：推进自测任务状态流转并在开启开关时投递握手清零。</summary>
    public void UpdateSnapshots(IReadOnlyList<StationSnapshot> snapshots)
    {
        if (_host is null || _records.Count == 0 || IsDisposed)
        {
            return;
        }

        bool anyChanged = false;
        DateTime nowUtc = DateTime.UtcNow;

        for (int i = 0; i < _records.Count; i++)
        {
            SelfTestRecord record = _records[i];
            if (record.IsTerminal)
            {
                continue;
            }

            if (AdvanceRecord(record, snapshots, nowUtc))
            {
                anyChanged = true;
            }
        }

        if (anyChanged)
        {
            RefreshRecordsGrid();
        }
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _warningBanner.ApplyTheme();
        UiTheme.SectionTitle(_formTitle);
        UiTheme.SectionTitle(_recordsTitle);
        UiTheme.MutedLabel(_protocolHint);
        UiTheme.MutedLabel(_routePreviewLabel);
        UiTheme.MutedLabel(_activeSummaryLabel);
        UiTheme.MutedLabel(_feedbackLabel);
        UiTheme.AccentButton(_dispatchButton);

        _recordsHeader.BackColor = UiTheme.Colors.Header;
        _recordsTitle.BackColor = UiTheme.Colors.Header;
        _activeSummaryLabel.BackColor = UiTheme.Colors.Header;

        RefreshRecordsGrid();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _host = null;
            _records.Clear();
            _devices.Clear();
            _currentStations.Clear();
        }

        base.Dispose(disposing);
    }

    private void BuildFormCard()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 5,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // 标题行
        var headerRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        headerRow.Controls.Add(_formTitle);
        _protocolHint.Margin = new Padding(14, 2, 0, 0);
        headerRow.Controls.Add(_protocolHint);

        // 第一行：设备 + 起点 + 终点
        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        _deviceCombo.Margin = new Padding(0, 2, 14, 2);
        _startStationCombo.Margin = new Padding(0, 2, 14, 2);
        _targetStationCombo.Margin = new Padding(0, 2, 14, 2);
        _routePreviewLabel.Margin = new Padding(0, 6, 0, 2);

        _deviceCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_binding)
            {
                PopulateStations(SelectedDevice);
            }
        };
        _startStationCombo.SelectedIndexChanged += (_, _) => UpdateRoutePreview();
        _targetStationCombo.SelectedIndexChanged += (_, _) => UpdateRoutePreview();

        row1.Controls.Add(MakeFieldLabel("目标设备"));
        row1.Controls.Add(_deviceCombo);
        row1.Controls.Add(MakeFieldLabel("起点站台"));
        row1.Controls.Add(_startStationCombo);
        row1.Controls.Add(MakeFieldLabel("终点站台"));
        row1.Controls.Add(_targetStationCombo);
        row1.Controls.Add(_routePreviewLabel);

        // 第二行：条码 + 任务号 + 货物类型
        var row2 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6),
        };
        _barcodeBox.Margin = new Padding(0, 3, 6, 2);
        _randomBarcodeButton.Margin = new Padding(0, 2, 16, 2);
        _taskCodeBox.Margin = new Padding(0, 3, 6, 2);
        _nextTaskButton.Margin = new Padding(0, 2, 16, 2);
        _goodsTypeInput.Margin = new Padding(0, 3, 12, 2);

        _randomBarcodeButton.Click += (_, _) => _barcodeBox.Text = GenerateRandomBarcode();
        _nextTaskButton.Click += (_, _) => _taskCodeBox.Text = AllocateNextTaskCode();

        row2.Controls.Add(MakeFieldLabel("托盘条码"));
        row2.Controls.Add(_barcodeBox);
        row2.Controls.Add(_randomBarcodeButton);
        row2.Controls.Add(MakeFieldLabel("任务号"));
        row2.Controls.Add(_taskCodeBox);
        row2.Controls.Add(_nextTaskButton);
        row2.Controls.Add(MakeFieldLabel("货物类型"));
        row2.Controls.Add(_goodsTypeInput);

        // 第三行：选项开关 + 下发按钮
        var row3 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        _autoInjectCheck.Margin = new Padding(2, 6, 18, 2);
        _autoAckCheck.Margin = new Padding(0, 6, 20, 2);
        _dispatchButton.Margin = new Padding(0, 0, 14, 0);
        _feedbackLabel.Margin = new Padding(0, 7, 0, 0);

        _dispatchButton.Click += (_, _) => DispatchTask();

        row3.Controls.Add(_autoInjectCheck);
        row3.Controls.Add(_autoAckCheck);
        row3.Controls.Add(_dispatchButton);
        row3.Controls.Add(_feedbackLabel);

        layout.Controls.Add(headerRow, 0, 0);
        layout.Controls.Add(row1, 0, 1);
        layout.Controls.Add(row2, 0, 2);
        layout.Controls.Add(row3, 0, 3);

        _formCard.AutoSize = true;
        _formCard.Controls.Add(layout);
    }

    private void BuildRecordsCard()
    {
        _clearRecordsButton.Click += (_, _) =>
        {
            _records.Clear();
            RefreshRecordsGrid();
        };

        _recordsHeader.Controls.Add(_activeSummaryLabel);
        _recordsHeader.Controls.Add(_recordsTitle);
        _recordsHeader.Controls.Add(_clearRecordsButton);

        _recordsGrid.Dock = DockStyle.Fill;
        _recordsGrid.AllowUserToAddRows = false;
        _recordsGrid.AllowUserToDeleteRows = false;
        _recordsGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _recordsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _recordsGrid.MultiSelect = false;
        _recordsGrid.ReadOnly = true;

        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "发单时间", FillWeight = 76 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 90 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "起点 → 终点", FillWeight = 112 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "任务号", FillWeight = 78 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "条码", FillWeight = 135 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态流转", FillWeight = 92 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "回执与实时轨迹", FillWeight = 290 });
        _recordsGrid.DataError += (_, e) => e.ThrowException = false;

        _recordsCard.Controls.Add(_recordsGrid);
        _recordsCard.Controls.Add(_recordsHeader);
        _recordsHost.Controls.Add(_recordsCard);
    }

    private DeviceRuntime? SelectedDevice
    {
        get
        {
            int idx = _deviceCombo.SelectedIndex;
            return idx >= 0 && idx < _devices.Count ? _devices[idx] : null;
        }
    }

    private StationRuntime? SelectedStartStation
    {
        get
        {
            int idx = _startStationCombo.SelectedIndex;
            return idx >= 0 && idx < _currentStations.Count ? _currentStations[idx] : null;
        }
    }

    private StationRuntime? SelectedTargetStation
    {
        get
        {
            int idx = _targetStationCombo.SelectedIndex;
            return idx >= 0 && idx < _currentStations.Count ? _currentStations[idx] : null;
        }
    }

    private void PopulateStations(DeviceRuntime? device)
    {
        _currentStations.Clear();
        _startStationCombo.Items.Clear();
        _targetStationCombo.Items.Clear();

        if (device is null)
        {
            _protocolHint.Text = string.Empty;
            _routePreviewLabel.Text = string.Empty;
            return;
        }

        _currentStations.AddRange(device.Stations);
        foreach (StationRuntime station in _currentStations)
        {
            string label = FormatStationLabel(station);
            _startStationCombo.Items.Add(label);
            _targetStationCombo.Items.Add(label);
        }

        if (_currentStations.Count > 0)
        {
            _startStationCombo.SelectedIndex = 0;
            _targetStationCombo.SelectedIndex = _currentStations.Count > 1 ? 1 : 0;
        }

        StationRuntime? firstStation = _currentStations.Count > 0 ? _currentStations[0] : null;
        string handshakeDesc = ConveyorSelfTestHelper.DescribeHandshakeClearRule(device, firstStation);
        _protocolHint.Text = $"协议：{device.ProtocolDefinition.Name}（{device.Config.Protocol}） · 握手：{handshakeDesc}";
        UpdateRoutePreview();
    }

    private void UpdateRoutePreview()
    {
        DeviceRuntime? device = SelectedDevice;
        StationRuntime? start = SelectedStartStation;
        StationRuntime? target = SelectedTargetStation;

        if (device is null || start is null || target is null)
        {
            _routePreviewLabel.Text = string.Empty;
            return;
        }

        if (string.Equals(start.StationNo, target.StationNo, StringComparison.Ordinal))
        {
            _routePreviewLabel.Text = "起点与终点相同，请选择不同目标站台";
            return;
        }

        if (device.Topology.TryGetPath(start.StationNo, target.StationNo, out IReadOnlyList<string> path))
        {
            string preview = path.Count <= 6
                ? string.Join(" → ", path)
                : $"{path[0]} → {path[1]} → … → {path[^1]}";
            _routePreviewLabel.Text = $"拓扑路线：{preview}（{path.Count - 1} 跳）";
        }
        else
        {
            _routePreviewLabel.Text = "无拓扑路径，将按目标站台直接投送";
        }
    }

    private void DispatchTask()
    {
        if (_host is null)
        {
            ShowValidationError("尚未加载任何配置，无法下发任务。");
            return;
        }

        if (!_host.IsRunning)
        {
            ShowValidationError("当前模拟会话未启动，请先点击顶部工具栏「启动」后再进行模拟 WCS 发单。");
            return;
        }

        DeviceRuntime? device = SelectedDevice;
        StationRuntime? start = SelectedStartStation;
        StationRuntime? target = SelectedTargetStation;
        if (device is null || start is null || target is null)
        {
            ShowValidationError("请先选择有效的目标设备、起点站台与终点站台。");
            return;
        }

        string taskCode = _taskCodeBox.Text.Trim();
        string barcode = _barcodeBox.Text.Trim();
        long goodsType = (long)_goodsTypeInput.Value;
        bool autoInject = _autoInjectCheck.Checked;

        ConveyorStationMachine? startMachine = _host.Engine.Find(start.StationNo);
        var request = new ConveyorSelfTestHelper.DispatchRequest(
            device,
            start,
            target,
            taskCode,
            barcode,
            goodsType,
            autoInject);

        ConveyorSelfTestHelper.DispatchValidation validation = ConveyorSelfTestHelper.Validate(request, startMachine);
        if (!validation.IsValid)
        {
            ShowValidationError(validation.Message);
            return;
        }

        string? handshakeField = StationInitializer.ResolveHandshakeFieldName(device.ProtocolDefinition);
        var record = new SelfTestRecord(
            ++_recordSequence,
            DateTime.Now,
            DateTime.UtcNow,
            device.Config.Id,
            start.StationNo,
            start.PrimaryStationNo,
            target.StationNo,
            target.PrimaryStationNo,
            taskCode,
            barcode,
            goodsType,
            hasHandshake: !string.IsNullOrWhiteSpace(handshakeField))
        {
            Stage = SelfTestStage.Dispatched,
            Detail = autoInject
                ? $"已写入指令区（起点 {start.StationNo} 无货时自动上货），等待引擎接单"
                : $"已写入指令区（起点 {start.StationNo} → 终点 {target.StationNo}），等待引擎接单",
        };

        _records.Insert(0, record);
        while (_records.Count > MaxRecords)
        {
            _records.RemoveAt(_records.Count - 1);
        }

        SimulationEngine engine = _host.Engine;
        ConveyorStationMachine capturedStart = startMachine!;
        engine.Enqueue(() =>
        {
            bool ok = ConveyorSelfTestHelper.WriteCommandOnEngineThread(request, capturedStart, out string writeError);
            if (!ok)
            {
                BeginInvokeIfAlive(() =>
                {
                    record.Stage = SelfTestStage.Faulted;
                    record.Detail = writeError;
                    _feedbackLabel.Text = $"发单失败：{writeError}";
                    RefreshRecordsGrid();
                });
            }
        });

        // 自动递增下次任务号，方便连续压测/自测。
        if (long.TryParse(taskCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out long numericTask))
        {
            _nextTaskSeed = Math.Max(_nextTaskSeed, numericTask + 1);
            if (_nextTaskSeed > 65535)
            {
                _nextTaskSeed = 1;
            }

            _taskCodeBox.Text = _nextTaskSeed.ToString(CultureInfo.InvariantCulture);
        }

        _feedbackLabel.Text = $"已下发任务 {taskCode}：{start.StationNo} → {target.StationNo}";
        RefreshRecordsGrid();
    }

    private bool AdvanceRecord(SelfTestRecord record, IReadOnlyList<StationSnapshot> snapshots, DateTime nowUtc)
    {
        if (_host is null)
        {
            return false;
        }

        StationSnapshot? startSnap = FindStationSnapshot(snapshots, record.DeviceId, record.StartPrimaryNo);
        StationSnapshot? targetSnap = FindStationSnapshot(snapshots, record.DeviceId, record.TargetPrimaryNo);
        StationSnapshot? carrierSnap = FindCarrierSnapshot(snapshots, record.DeviceId, record.TaskCode);

        SelfTestStage prevStage = record.Stage;
        string prevDetail = record.Detail;
        bool autoAck = _autoAckCheck.Checked;

        // 1. 监测起点完成握手（StationState.Done），开启开关时自动通过引擎线程写入清零值。
        if (startSnap is { State: StationState.Done })
        {
            record.HasEnteredActive = true;
            record.StartDoneSeen = true;

            if (autoAck && CanSendAck(record.LastStartAckUtc, nowUtc))
            {
                record.LastStartAckUtc = nowUtc;
                record.StartAckSent = true;
                EnqueueHandshakeClear(record.StartPrimaryNo);
            }
        }
        else if (record.StartDoneSeen && startSnap is { State: not StationState.Done })
        {
            record.StartCleared = true;
        }
        else if (!record.HasHandshake && record.HasEnteredActive && startSnap is { State: StationState.Idle })
        {
            record.StartCleared = true;
        }

        // 2. 检测货物是否已到达终点站台（起点仍在搬运中时不提前误判为到达，避免终点残留同任务号旧货误触发）。
        bool startStillCarrying = startSnap is { State: StationState.Executing or StationState.WaitingDownstream or StationState.Transferring };
        if (!startStillCarrying
            && (record.HasEnteredActive || startSnap is { State: StationState.Done } || (nowUtc - record.DispatchedAtUtc).TotalMilliseconds >= 150)
            && targetSnap is { } ts
            && ts.Loaded
            && string.Equals(ts.TaskDisplay, record.TaskCode, StringComparison.Ordinal)
            && ts.State is StationState.Loaded or StationState.Done)
        {
            record.HasEnteredActive = true;
            record.TargetArrived = true;

            if (ts.State == StationState.Done && autoAck && CanSendAck(record.LastTargetAckUtc, nowUtc))
            {
                record.LastTargetAckUtc = nowUtc;
                record.TargetAckSent = true;
                EnqueueHandshakeClear(record.TargetPrimaryNo);
            }
        }

        // 3. 判定异常状态（故障）。
        if (carrierSnap is { State: StationState.Fault } faultCarrier)
        {
            record.Stage = SelfTestStage.Faulted;
            record.Detail = $"站台 {faultCarrier.StationNo} 故障：{faultCarrier.LastEvent}";
            return record.Stage != prevStage || !string.Equals(record.Detail, prevDetail, StringComparison.Ordinal);
        }

        if (!record.TargetArrived && startSnap is { State: StationState.Fault } faultStart)
        {
            record.Stage = SelfTestStage.Faulted;
            record.Detail = $"起点站台 {faultStart.StationNo} 故障：{faultStart.LastEvent}";
            return record.Stage != prevStage || !string.Equals(record.Detail, prevDetail, StringComparison.Ordinal);
        }

        // 4. 判定到达与握手清零闭环。
        if (record.TargetArrived)
        {
            bool startStillDone = startSnap is { State: StationState.Done };
            bool targetStillDone = targetSnap is { State: StationState.Done };

            if (!startStillDone && !targetStillDone)
            {
                if (autoAck)
                {
                    if (!record.HasHandshake || record.StartCleared || record.StartAckSent || record.TargetAckSent)
                    {
                        record.Stage = SelfTestStage.Cleared;
                        record.Detail = record.HasHandshake
                            ? $"已到达终点 {record.TargetStationNo}，完成握手已自动清零"
                            : $"已到达终点 {record.TargetStationNo}（无握手字段，状态机已自动复位）";
                    }
                    else
                    {
                        record.Stage = SelfTestStage.Cleared;
                        record.Detail = $"已到达终点 {record.TargetStationNo}，自动握手闭环完成";
                    }
                }
                else
                {
                    record.Stage = SelfTestStage.Arrived;
                    record.Detail = $"已到达终点 {record.TargetStationNo}（未开启自动应答握手）";
                }
            }
            else
            {
                record.Stage = SelfTestStage.Arrived;
                string waitingStation = targetStillDone ? record.TargetStationNo : record.StartStationNo;
                record.Detail = autoAck
                    ? $"已到达终点 {record.TargetStationNo}，正在自动应答站台 {waitingStation} 握手清零…"
                    : $"已到达终点 {record.TargetStationNo}，站台 {waitingStation} 等待手动握手清零";
            }

            return record.Stage != prevStage || !string.Equals(record.Detail, prevDetail, StringComparison.Ordinal);
        }

        // 5. 仍在搬运途中。
        if (carrierSnap is { } carrier)
        {
            record.HasEnteredActive = true;
            record.Stage = SelfTestStage.Moving;
            string ackSuffix = record.StartCleared
                ? "（起点握手已清零）"
                : (record.StartDoneSeen ? "（起点待清零）" : string.Empty);

            record.Detail = carrier.State == StationState.WaitingDownstream
                ? $"搬运堵塞：站台 {carrier.StationNo} 等待下游{ackSuffix}"
                : $"搬运中：当前在 {carrier.StationNo}（{carrier.StateText}）{ackSuffix}";
            return record.Stage != prevStage || !string.Equals(record.Detail, prevDetail, StringComparison.Ordinal);
        }

        if (startSnap is { IsBusy: true } busyStart)
        {
            record.HasEnteredActive = true;
            record.Stage = SelfTestStage.Moving;
            record.Detail = $"搬运中：起点 {busyStart.StationNo}（{busyStart.StateText}）";
            return record.Stage != prevStage || !string.Equals(record.Detail, prevDetail, StringComparison.Ordinal);
        }

        // 6. 超过接单宽限期后全图已无该任务，判定为被手动取消/清空。
        double elapsedSec = (nowUtc - record.DispatchedAtUtc).TotalSeconds;
        if (record.HasEnteredActive || elapsedSec >= 2.5)
        {
            record.Stage = SelfTestStage.Cancelled;
            record.Detail = record.HasEnteredActive
                ? "任务未达终点前已被清空或复位"
                : "起点站台未受理该任务（可能已被清空、打手动或任务号未生效）";
        }

        return record.Stage != prevStage || !string.Equals(record.Detail, prevDetail, StringComparison.Ordinal);
    }

    private void EnqueueHandshakeClear(string stationNo)
    {
        SimulatorHost? host = _host;
        if (host is null || !host.IsRunning)
        {
            return;
        }

        host.Engine.Enqueue(() =>
        {
            ConveyorStationMachine? machine = host.Engine.Find(stationNo);
            if (machine is not null)
            {
                ConveyorSelfTestHelper.AcknowledgeHandshakeClearOnEngineThread(machine);
            }
        });
    }

    private void RefreshRecordsGrid()
    {
        if (IsDisposed)
        {
            return;
        }

        _recordsGrid.SuspendLayout();
        try
        {
            while (_recordsGrid.Rows.Count > _records.Count)
            {
                _recordsGrid.Rows.RemoveAt(_recordsGrid.Rows.Count - 1);
            }

            while (_recordsGrid.Rows.Count < _records.Count)
            {
                _recordsGrid.Rows.Add();
            }

            int activeCount = 0;
            for (int i = 0; i < _records.Count; i++)
            {
                SelfTestRecord rec = _records[i];
                if (!rec.IsTerminal)
                {
                    activeCount++;
                }

                DataGridViewRow row = _recordsGrid.Rows[i];
                SetCell(row, ColTime, rec.CreatedAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                SetCell(row, ColDevice, rec.DeviceId);
                SetCell(row, ColRoute, $"{rec.StartStationNo} → {rec.TargetStationNo}");
                SetCell(row, ColTask, rec.TaskCode);
                SetCell(row, ColBarcode, string.IsNullOrEmpty(rec.Barcode) ? "—" : rec.Barcode);
                SetCell(row, ColStage, StageText(rec.Stage));
                SetCell(row, ColDetail, rec.Detail);

                StageTone(rec.Stage).Apply(row.Cells[ColStage].Style);
            }

            _activeSummaryLabel.Text = $"共 {_records.Count} 条 · 进行中 {activeCount} 条";
        }
        finally
        {
            _recordsGrid.ResumeLayout();
        }
    }

    private void ShowValidationError(string message)
    {
        _feedbackLabel.Text = message;
        MessageBox.Show(this, message, "无法下发模拟 WCS 任务", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private string AllocateNextTaskCode()
    {
        if (long.TryParse(_taskCodeBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long cur)
            && cur >= _nextTaskSeed)
        {
            _nextTaskSeed = cur + 1;
        }

        if (_nextTaskSeed > 65535)
        {
            _nextTaskSeed = 1;
        }

        long allocated = _nextTaskSeed++;
        return allocated.ToString(CultureInfo.InvariantCulture);
    }

    private void BeginInvokeIfAlive(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(action);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static bool CanSendAck(DateTime? lastSentUtc, DateTime nowUtc)
        => lastSentUtc is null || (nowUtc - lastSentUtc.Value).TotalMilliseconds >= 900;

    private static StationSnapshot? FindStationSnapshot(
        IReadOnlyList<StationSnapshot> snapshots,
        string deviceId,
        string stationNo)
    {
        for (int i = 0; i < snapshots.Count; i++)
        {
            StationSnapshot snap = snapshots[i];
            if (string.Equals(snap.DeviceId, deviceId, StringComparison.Ordinal)
                && string.Equals(snap.StationNo, stationNo, StringComparison.Ordinal))
            {
                return snap;
            }
        }

        return null;
    }

    private static StationSnapshot? FindCarrierSnapshot(
        IReadOnlyList<StationSnapshot> snapshots,
        string deviceId,
        string taskCode)
    {
        for (int i = 0; i < snapshots.Count; i++)
        {
            StationSnapshot snap = snapshots[i];
            if (string.Equals(snap.DeviceId, deviceId, StringComparison.Ordinal)
                && string.Equals(snap.TaskDisplay, taskCode, StringComparison.Ordinal))
            {
                return snap;
            }
        }

        return null;
    }

    private static Label MakeFieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(2, 6, 6, 2),
    };

    private static string FormatDeviceLabel(DeviceRuntime device)
        => string.IsNullOrWhiteSpace(device.Config.Name) || string.Equals(device.Config.Id, device.Config.Name, StringComparison.Ordinal)
            ? $"{device.Config.Id}（{device.Config.Protocol}）"
            : $"{device.Config.Id} - {device.Config.Name}（{device.Config.Protocol}）";

    private static string FormatStationLabel(StationRuntime station)
    {
        if (station.IsAlias)
        {
            return $"{station.StationNo}（共用 {station.PrimaryStationNo}）";
        }

        return string.IsNullOrWhiteSpace(station.Name) || string.Equals(station.StationNo, station.Name, StringComparison.Ordinal)
            ? station.StationNo
            : $"{station.StationNo}（{station.Name}）";
    }

    private static string GenerateRandomBarcode()
        => $"P{DateTime.Now:MMddHHmm}{Random.Shared.Next(1000, 9999)}";

    private static string StageText(SelfTestStage stage) => stage switch
    {
        SelfTestStage.Dispatched => "发单",
        SelfTestStage.Moving => "搬运中",
        SelfTestStage.Arrived => "到达完成",
        SelfTestStage.Cleared => "握手清零",
        SelfTestStage.Faulted => "异常",
        SelfTestStage.Cancelled => "已取消",
        _ => stage.ToString(),
    };

    private static UiTheme.Tone StageTone(SelfTestStage stage) => stage switch
    {
        SelfTestStage.Dispatched => UiTheme.Colors.Active,
        SelfTestStage.Moving => UiTheme.Colors.Ready,
        SelfTestStage.Arrived => UiTheme.Colors.Warning,
        SelfTestStage.Cleared => UiTheme.Colors.Ready,
        SelfTestStage.Faulted => UiTheme.Colors.Error,
        _ => new(UiTheme.Colors.Panel, UiTheme.Colors.Muted),
    };

    private static void SetCell(DataGridViewRow row, int columnIndex, string value)
    {
        if (!string.Equals(row.Cells[columnIndex].Value as string, value, StringComparison.Ordinal))
        {
            row.Cells[columnIndex].Value = value;
        }
    }

    private enum SelfTestStage
    {
        Dispatched,
        Moving,
        Arrived,
        Cleared,
        Faulted,
        Cancelled,
    }

    private sealed class SelfTestRecord(
        long id,
        DateTime createdAt,
        DateTime dispatchedAtUtc,
        string deviceId,
        string startStationNo,
        string startPrimaryNo,
        string targetStationNo,
        string targetPrimaryNo,
        string taskCode,
        string barcode,
        long goodsType,
        bool hasHandshake)
    {
        public long Id { get; } = id;
        public DateTime CreatedAt { get; } = createdAt;
        public DateTime DispatchedAtUtc { get; } = dispatchedAtUtc;
        public string DeviceId { get; } = deviceId;
        public string StartStationNo { get; } = startStationNo;
        public string StartPrimaryNo { get; } = startPrimaryNo;
        public string TargetStationNo { get; } = targetStationNo;
        public string TargetPrimaryNo { get; } = targetPrimaryNo;
        public string TaskCode { get; } = taskCode;
        public string Barcode { get; } = barcode;
        public long GoodsType { get; } = goodsType;
        public bool HasHandshake { get; } = hasHandshake;

        public SelfTestStage Stage { get; set; } = SelfTestStage.Dispatched;
        public string Detail { get; set; } = string.Empty;
        public bool HasEnteredActive { get; set; }
        public bool StartDoneSeen { get; set; }
        public bool StartAckSent { get; set; }
        public bool StartCleared { get; set; }
        public bool TargetArrived { get; set; }
        public bool TargetAckSent { get; set; }
        public DateTime? LastStartAckUtc { get; set; }
        public DateTime? LastTargetAckUtc { get; set; }

        public bool IsTerminal => Stage is SelfTestStage.Cleared or SelfTestStage.Faulted or SelfTestStage.Cancelled;
    }
}
