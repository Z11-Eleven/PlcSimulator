using System.Globalization;
using PlcSimulator.App.Shared;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机内置“模拟 WCS 自测”发单面板：
/// 支持单步可视化指令（取货/放货/移动/盘点/清除）及一键取放循环（Pick → Put → 可选清除），
/// 兼容 Socket / S7 / Modbus 协议与单叉/双叉设备，并实时跟踪堆垛机状态与下发记录。
/// </summary>
public sealed class SrmSelfTestView : UserControl
{
    private const int MaxRecords = 200;

    private const int ColTime = 0;
    private const int ColDevice = 1;
    private const int ColSource = 2;
    private const int ColCommand = 3;
    private const int ColFork = 4;
    private const int ColTask = 5;
    private const int ColTarget = 6;
    private const int ColBarcode = 7;
    private const int ColStatus = 8;

    private readonly SelfTestWarningBanner _warningBanner = new();
    private readonly SplitContainer _mainSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    // ---- 上半区：可滚动表单宿主（单步指令卡片 + 取放循环卡片） ----
    private readonly Panel _topScrollHost = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 6, 0, 4) };

    // 卡片1：单步指令
    private readonly CardPanel _singleCard = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        Padding = new Padding(12, 8, 12, 8),
        Margin = new Padding(0, 0, 0, 6),
    };
    private readonly Label _singleTitle = new() { Text = "单步指令下发（写入指令区并提交执行）", AutoSize = true };
    private readonly Label _deviceMetaLabel = new() { AutoSize = true };
    private readonly ComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
    private readonly ComboBox _cmdTypeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 128 };
    private readonly ComboBox _forkCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
    private readonly Label _forkHintLabel = new() { AutoSize = true };

    private readonly TextBox _taskBox = new() { Width = 104, PlaceholderText = "如 2001" };
    private readonly Button _nextTaskButton = new() { Text = "自动递增", Width = 74, Height = 26 };
    private readonly TextBox _barcodeBox = new() { Width = 160, PlaceholderText = "可选托盘条码" };
    private readonly Button _randomBarcodeButton = new() { Text = "随机生成", Width = 74, Height = 26 };
    private readonly NumericUpDown _goodsTypeInput = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 64 };

    private readonly RadioButton _targetStationRadio = new() { Text = "动作点站台", Checked = true, AutoSize = true };
    private readonly RadioButton _targetLocationRadio = new() { Text = "货位（排/列/层）", AutoSize = true };
    private readonly ComboBox _stationCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 188 };
    private readonly NumericUpDown _actionPointInput = new() { Minimum = 0, Maximum = 255, Value = 2, Width = 60 };
    private readonly NumericUpDown _aisleInput = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 54 };
    private readonly NumericUpDown _rowInput = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 54 };
    private readonly NumericUpDown _colInput = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 54 };
    private readonly NumericUpDown _levelInput = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 54 };
    private readonly NumericUpDown _depthInput = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 54 };

    private readonly Button _sendSingleButton = new() { Text = "下发指令", Width = 106, Height = 28 };
    private readonly Button _quickClearButton = new() { Text = "快捷清除", Width = 88, Height = 28 };
    private readonly Label _singleFeedbackLabel = new() { AutoSize = true };

    // 卡片2：一键取放循环
    private readonly Panel _cycleSpacer = new() { Dock = DockStyle.Top, Height = 6 };
    private readonly CardPanel _cycleCard = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        Padding = new Padding(12, 8, 12, 8),
    };
    private readonly Label _cycleTitle = new() { Text = "一键取放循环（Pick → Put）", AutoSize = true };
    private readonly Label _cycleStatusLabel = new() { AutoSize = true };

    private readonly ComboBox _pickModeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 104 };
    private readonly ComboBox _pickStationCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 172 };
    private readonly NumericUpDown _pickActionPoint = new() { Minimum = 0, Maximum = 255, Value = 2, Width = 56 };
    private readonly NumericUpDown _pickRow = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 50 };
    private readonly NumericUpDown _pickCol = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 50 };
    private readonly NumericUpDown _pickLevel = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 50 };

    private readonly ComboBox _putModeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 104 };
    private readonly ComboBox _putStationCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 172 };
    private readonly NumericUpDown _putActionPoint = new() { Minimum = 0, Maximum = 255, Value = 3, Width = 56 };
    private readonly NumericUpDown _putRow = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 50 };
    private readonly NumericUpDown _putCol = new() { Minimum = 0, Maximum = 255, Value = 2, Width = 50 };
    private readonly NumericUpDown _putLevel = new() { Minimum = 0, Maximum = 255, Value = 1, Width = 50 };

    private readonly CheckBox _cycleAutoClearCheck = new() { Text = "放货完成后自动清除归零", Checked = true, AutoSize = true };
    private readonly Button _startCycleButton = new() { Text = "一键取放循环（Pick → Put）", Width = 192, Height = 28 };
    private readonly Button _stopCycleButton = new() { Text = "停止/取消循环", Width = 112, Height = 28, Enabled = false };

    // ---- 下半区：实时状态卡片 + 最近下发记录 ----
    private readonly Panel _bottomHost = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 0) };
    private readonly CardPanel _statusCard = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        Padding = new Padding(12, 8, 12, 8),
    };
    private readonly Label _statusTitle = new() { Text = "当前堆垛机实时状态", AutoSize = true };
    private readonly Label _liveReportBadge = new() { AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
    private readonly Label _liveModeBadge = new() { AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
    private readonly Label _livePositionLabel = new() { AutoSize = true };
    private readonly Label _liveFork1Label = new() { AutoSize = true };
    private readonly Label _liveFork2Label = new() { AutoSize = true };
    private readonly Label _liveEventLabel = new() { AutoSize = true };

    private readonly Panel _recordsHost = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
    private readonly CardPanel _recordsCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _recordsHeader = new() { Dock = DockStyle.Top, Height = 32, Padding = new Padding(10, 4, 8, 4) };
    private readonly Label _recordsTitle = new() { Text = "最近自测下发记录", Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(0, 3, 0, 0) };
    private readonly Label _recordsCountLabel = new() { Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(12, 4, 0, 0) };
    private readonly Button _clearRecordsButton = new() { Text = "清空记录", Dock = DockStyle.Right, Width = 80, Height = 24 };
    private readonly BufferedDataGridView _recordsGrid = new();

    private readonly List<SrmMachine> _machines = [];
    private readonly List<StationOption> _stationOptions = [];
    private readonly List<ForkOption> _forkOptions = [];
    private readonly List<CommandRecord> _records = [];

    private SimulatorHost? _host;
    private ActiveCycle? _activeCycle;
    private long _nextTaskSeed = 2001;
    private bool _binding;
    private bool _splitInitialized;

    public SrmSelfTestView()
    {
        Dock = DockStyle.Fill;
        Padding = new Padding(8, 6, 8, 6);
        Font = UiTheme.UiFont;

        _taskBox.Text = _nextTaskSeed.ToString(CultureInfo.InvariantCulture);
        _barcodeBox.Text = GenerateRandomBarcode();

        BuildSingleCard();
        BuildCycleCard();
        BuildBottomSection();

        // Dock=Top 后添加的位于上方：先加 _cycleCard，再加间隔，再加 _singleCard。
        _topScrollHost.Controls.Add(_cycleCard);
        _topScrollHost.Controls.Add(_cycleSpacer);
        _topScrollHost.Controls.Add(_singleCard);

        _mainSplit.Panel1.Controls.Add(_topScrollHost);
        _mainSplit.Panel2.Controls.Add(_bottomHost);

        Controls.Add(_mainSplit);
        Controls.Add(_warningBanner);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_mainSplit, 180, 150, 0.54, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }
    }

    public void Bind(SimulatorHost host)
    {
        _binding = true;
        try
        {
            CancelActiveCycle("会话已重新加载，取放循环已自动停止");

            _host = host;
            _machines.Clear();
            _machines.AddRange(host.Engine.DeviceMachines.OfType<SrmMachine>());

            _deviceCombo.Items.Clear();
            foreach (SrmMachine machine in _machines)
            {
                _deviceCombo.Items.Add(FormatDeviceLabel(machine));
            }

            if (_machines.Count > 0)
            {
                _deviceCombo.SelectedIndex = 0;
                PopulateDeviceOptions(_machines[0]);
            }
            else
            {
                PopulateDeviceOptions(null);
            }

            _singleFeedbackLabel.Text = _machines.Count > 0
                ? "就绪：选择指令与目标后点击「下发指令」，或使用下方一键取放循环。"
                : "当前配置没有启用的堆垛机设备。";

            RefreshState();
            RefreshRecordsGrid();
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>由主窗体 UI 周期刷新调用：刷新实时状态摘要并推进一键取放循环状态机。</summary>
    public void RefreshState()
    {
        if (IsDisposed)
        {
            return;
        }

        AdvanceActiveCycle();
        UpdateLiveStatusPanel();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _warningBanner.ApplyTheme();

        UiTheme.SectionTitle(_singleTitle);
        UiTheme.SectionTitle(_cycleTitle);
        UiTheme.SectionTitle(_statusTitle);
        UiTheme.SectionTitle(_recordsTitle);

        UiTheme.MutedLabel(_deviceMetaLabel);
        UiTheme.MutedLabel(_forkHintLabel);
        UiTheme.MutedLabel(_singleFeedbackLabel);
        UiTheme.MutedLabel(_recordsCountLabel);
        UiTheme.MutedLabel(_livePositionLabel);
        UiTheme.MutedLabel(_liveFork1Label);
        UiTheme.MutedLabel(_liveFork2Label);
        UiTheme.MutedLabel(_liveEventLabel);

        UiTheme.AccentButton(_sendSingleButton);
        UiTheme.AccentButton(_startCycleButton);
        UiTheme.DangerButton(_stopCycleButton);

        _recordsHeader.BackColor = UiTheme.Colors.Header;
        _recordsTitle.BackColor = UiTheme.Colors.Header;
        _recordsCountLabel.BackColor = UiTheme.Colors.Header;
        _cycleSpacer.BackColor = UiTheme.Colors.Panel;

        UpdateCycleStatusTone();
        UpdateLiveStatusPanel();
        RefreshRecordsGrid();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _activeCycle = null;
            _host = null;
            _machines.Clear();
            _records.Clear();
        }

        base.Dispose(disposing);
    }

    private void BuildSingleCard()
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
        var header = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        header.Controls.Add(_singleTitle);
        _deviceMetaLabel.Margin = new Padding(14, 2, 0, 0);
        header.Controls.Add(_deviceMetaLabel);

        // 第一行：设备 + 指令类型 + 货叉
        var row1 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        _cmdTypeCombo.Items.AddRange(
        [
            new CommandOption(SrmCommandKind.Pick, "取货（GetC）"),
            new CommandOption(SrmCommandKind.Put, "放货（PutC）"),
            new CommandOption(SrmCommandKind.Move, "移动（PosGet）"),
            new CommandOption(SrmCommandKind.Stock, "盘点（Stock）"),
            new CommandOption(SrmCommandKind.Clear, "清除（NoFunc）"),
        ]);
        _cmdTypeCombo.SelectedIndex = 0;

        _deviceCombo.Margin = new Padding(0, 2, 12, 2);
        _cmdTypeCombo.Margin = new Padding(0, 2, 12, 2);
        _forkCombo.Margin = new Padding(0, 2, 8, 2);
        _forkHintLabel.Margin = new Padding(0, 6, 0, 2);

        _deviceCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_binding)
            {
                PopulateDeviceOptions(SelectedMachine);
                UpdateLiveStatusPanel();
            }
        };
        _cmdTypeCombo.SelectedIndexChanged += (_, _) => UpdateSingleInputStates();

        row1.Controls.Add(MakeFieldLabel("堆垛机"));
        row1.Controls.Add(_deviceCombo);
        row1.Controls.Add(MakeFieldLabel("指令类型"));
        row1.Controls.Add(_cmdTypeCombo);
        row1.Controls.Add(MakeFieldLabel("货叉"));
        row1.Controls.Add(_forkCombo);
        row1.Controls.Add(_forkHintLabel);

        // 第二行：任务号 + 货物类型 + 条码
        var row2 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        _taskBox.Margin = new Padding(0, 3, 6, 2);
        _nextTaskButton.Margin = new Padding(0, 2, 14, 2);
        _goodsTypeInput.Margin = new Padding(0, 3, 14, 2);
        _barcodeBox.Margin = new Padding(0, 3, 6, 2);
        _randomBarcodeButton.Margin = new Padding(0, 2, 8, 2);

        _nextTaskButton.Click += (_, _) => _taskBox.Text = AllocateNextTaskCode();
        _randomBarcodeButton.Click += (_, _) => _barcodeBox.Text = GenerateRandomBarcode();

        row2.Controls.Add(MakeFieldLabel("任务号"));
        row2.Controls.Add(_taskBox);
        row2.Controls.Add(_nextTaskButton);
        row2.Controls.Add(MakeFieldLabel("货型"));
        row2.Controls.Add(_goodsTypeInput);
        row2.Controls.Add(MakeFieldLabel("条码"));
        row2.Controls.Add(_barcodeBox);
        row2.Controls.Add(_randomBarcodeButton);

        // 第三行：目标类型 + 站台/动作点 + 货位(巷道/排/列/层/深)
        var row3 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        _targetStationRadio.Margin = new Padding(2, 5, 8, 2);
        _targetLocationRadio.Margin = new Padding(0, 5, 14, 2);
        _stationCombo.Margin = new Padding(0, 2, 8, 2);
        _actionPointInput.Margin = new Padding(0, 3, 14, 2);
        _aisleInput.Margin = new Padding(0, 3, 6, 2);
        _rowInput.Margin = new Padding(0, 3, 6, 2);
        _colInput.Margin = new Padding(0, 3, 6, 2);
        _levelInput.Margin = new Padding(0, 3, 6, 2);
        _depthInput.Margin = new Padding(0, 3, 4, 2);

        _targetStationRadio.CheckedChanged += (_, _) => UpdateSingleInputStates();
        _targetLocationRadio.CheckedChanged += (_, _) => UpdateSingleInputStates();
        _stationCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_stationCombo.SelectedItem is StationOption opt && opt.ActionPoint > 0)
            {
                _actionPointInput.Value = Math.Clamp(opt.ActionPoint, 0, 255);
            }
        };

        row3.Controls.Add(MakeFieldLabel("目标类型"));
        row3.Controls.Add(_targetStationRadio);
        row3.Controls.Add(_targetLocationRadio);
        row3.Controls.Add(MakeFieldLabel("站台"));
        row3.Controls.Add(_stationCombo);
        row3.Controls.Add(MakeFieldLabel("动作点"));
        row3.Controls.Add(_actionPointInput);
        row3.Controls.Add(MakeFieldLabel("巷"));
        row3.Controls.Add(_aisleInput);
        row3.Controls.Add(MakeFieldLabel("排"));
        row3.Controls.Add(_rowInput);
        row3.Controls.Add(MakeFieldLabel("列"));
        row3.Controls.Add(_colInput);
        row3.Controls.Add(MakeFieldLabel("层"));
        row3.Controls.Add(_levelInput);
        row3.Controls.Add(MakeFieldLabel("深"));
        row3.Controls.Add(_depthInput);

        // 第四行：按钮 + 反馈
        var row4 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0) };
        _sendSingleButton.Margin = new Padding(0, 0, 8, 0);
        _quickClearButton.Margin = new Padding(0, 0, 14, 0);
        _singleFeedbackLabel.Margin = new Padding(0, 6, 0, 0);

        _sendSingleButton.Click += (_, _) => SendSingleCommand();
        _quickClearButton.Click += (_, _) => SendQuickClearCommand();

        row4.Controls.Add(_sendSingleButton);
        row4.Controls.Add(_quickClearButton);
        row4.Controls.Add(_singleFeedbackLabel);

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(row1, 0, 1);
        layout.Controls.Add(row2, 0, 2);
        layout.Controls.Add(row3, 0, 3);
        layout.Controls.Add(row4, 0, 4);

        _singleCard.Controls.Add(layout);
    }

    private void BuildCycleCard()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 4,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var header = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        header.Controls.Add(_cycleTitle);
        _cycleStatusLabel.Margin = new Padding(14, 2, 0, 0);
        _cycleStatusLabel.Text = "循环状态：空闲";
        header.Controls.Add(_cycleStatusLabel);

        _pickModeCombo.Items.AddRange(["动作点站台", "货位"]);
        _putModeCombo.Items.AddRange(["动作点站台", "货位"]);
        _pickModeCombo.SelectedIndex = 0;
        _putModeCombo.SelectedIndex = 0;

        _pickModeCombo.SelectedIndexChanged += (_, _) => UpdateCycleInputStates();
        _putModeCombo.SelectedIndexChanged += (_, _) => UpdateCycleInputStates();
        _pickStationCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_pickStationCombo.SelectedItem is StationOption opt && opt.ActionPoint > 0)
            {
                _pickActionPoint.Value = Math.Clamp(opt.ActionPoint, 0, 255);
            }
        };
        _putStationCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_putStationCombo.SelectedItem is StationOption opt && opt.ActionPoint > 0)
            {
                _putActionPoint.Value = Math.Clamp(opt.ActionPoint, 0, 255);
            }
        };

        // 取货点行
        var pickRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        _pickModeCombo.Margin = new Padding(0, 2, 8, 2);
        _pickStationCombo.Margin = new Padding(0, 2, 8, 2);
        _pickActionPoint.Margin = new Padding(0, 3, 12, 2);
        _pickRow.Margin = new Padding(0, 3, 6, 2);
        _pickCol.Margin = new Padding(0, 3, 6, 2);
        _pickLevel.Margin = new Padding(0, 3, 4, 2);

        pickRow.Controls.Add(MakeFieldLabel("取货目标"));
        pickRow.Controls.Add(_pickModeCombo);
        pickRow.Controls.Add(MakeFieldLabel("站台"));
        pickRow.Controls.Add(_pickStationCombo);
        pickRow.Controls.Add(MakeFieldLabel("动作点"));
        pickRow.Controls.Add(_pickActionPoint);
        pickRow.Controls.Add(MakeFieldLabel("排"));
        pickRow.Controls.Add(_pickRow);
        pickRow.Controls.Add(MakeFieldLabel("列"));
        pickRow.Controls.Add(_pickCol);
        pickRow.Controls.Add(MakeFieldLabel("层"));
        pickRow.Controls.Add(_pickLevel);

        // 放货点行
        var putRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
        _putModeCombo.Margin = new Padding(0, 2, 8, 2);
        _putStationCombo.Margin = new Padding(0, 2, 8, 2);
        _putActionPoint.Margin = new Padding(0, 3, 12, 2);
        _putRow.Margin = new Padding(0, 3, 6, 2);
        _putCol.Margin = new Padding(0, 3, 6, 2);
        _putLevel.Margin = new Padding(0, 3, 4, 2);

        putRow.Controls.Add(MakeFieldLabel("放货目标"));
        putRow.Controls.Add(_putModeCombo);
        putRow.Controls.Add(MakeFieldLabel("站台"));
        putRow.Controls.Add(_putStationCombo);
        putRow.Controls.Add(MakeFieldLabel("动作点"));
        putRow.Controls.Add(_putActionPoint);
        putRow.Controls.Add(MakeFieldLabel("排"));
        putRow.Controls.Add(_putRow);
        putRow.Controls.Add(MakeFieldLabel("列"));
        putRow.Controls.Add(_putCol);
        putRow.Controls.Add(MakeFieldLabel("层"));
        putRow.Controls.Add(_putLevel);

        // 控制按钮行
        var actionRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0) };
        _cycleAutoClearCheck.Margin = new Padding(2, 5, 16, 2);
        _startCycleButton.Margin = new Padding(0, 0, 8, 0);
        _stopCycleButton.Margin = new Padding(0, 0, 8, 0);

        _startCycleButton.Click += (_, _) => StartPickPutCycle();
        _stopCycleButton.Click += (_, _) => CancelActiveCycle("用户手动停止了取放循环");

        actionRow.Controls.Add(_cycleAutoClearCheck);
        actionRow.Controls.Add(_startCycleButton);
        actionRow.Controls.Add(_stopCycleButton);

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(pickRow, 0, 1);
        layout.Controls.Add(putRow, 0, 2);
        layout.Controls.Add(actionRow, 0, 3);

        _cycleCard.Controls.Add(layout);
        UpdateCycleInputStates();
    }

    private void BuildBottomSection()
    {
        // 实时状态卡片
        var statusLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        statusLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var statusRow1 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 4) };
        _statusTitle.Margin = new Padding(0, 2, 12, 0);
        _liveReportBadge.Margin = new Padding(0, 0, 8, 0);
        _liveModeBadge.Margin = new Padding(0, 0, 14, 0);
        _livePositionLabel.Margin = new Padding(0, 2, 14, 0);
        _liveFork1Label.Margin = new Padding(0, 2, 14, 0);
        _liveFork2Label.Margin = new Padding(0, 2, 0, 0);

        statusRow1.Controls.Add(_statusTitle);
        statusRow1.Controls.Add(_liveReportBadge);
        statusRow1.Controls.Add(_liveModeBadge);
        statusRow1.Controls.Add(_livePositionLabel);
        statusRow1.Controls.Add(_liveFork1Label);
        statusRow1.Controls.Add(_liveFork2Label);

        var statusRow2 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0) };
        _liveEventLabel.Margin = new Padding(0, 0, 0, 0);
        statusRow2.Controls.Add(_liveEventLabel);

        statusLayout.Controls.Add(statusRow1, 0, 0);
        statusLayout.Controls.Add(statusRow2, 0, 1);
        _statusCard.Controls.Add(statusLayout);

        // 最近下发记录卡片
        _clearRecordsButton.Click += (_, _) =>
        {
            _records.Clear();
            RefreshRecordsGrid();
        };

        _recordsHeader.Controls.Add(_recordsCountLabel);
        _recordsHeader.Controls.Add(_recordsTitle);
        _recordsHeader.Controls.Add(_clearRecordsButton);

        _recordsGrid.Dock = DockStyle.Fill;
        _recordsGrid.AllowUserToAddRows = false;
        _recordsGrid.AllowUserToDeleteRows = false;
        _recordsGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _recordsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _recordsGrid.MultiSelect = false;
        _recordsGrid.ReadOnly = true;

        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "时间", FillWeight = 72 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 78 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "来源", FillWeight = 74 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "指令", FillWeight = 86 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "货叉", FillWeight = 62 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "任务号", FillWeight = 76 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "目标位置", FillWeight = 170 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "条码", FillWeight = 115 });
        _recordsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态", FillWeight = 160 });
        _recordsGrid.DataError += (_, e) => e.ThrowException = false;

        _recordsCard.Controls.Add(_recordsGrid);
        _recordsCard.Controls.Add(_recordsHeader);
        _recordsHost.Controls.Add(_recordsCard);

        _bottomHost.Controls.Add(_recordsHost);
        _bottomHost.Controls.Add(_statusCard);
    }

    private SrmMachine? SelectedMachine
    {
        get
        {
            int idx = _deviceCombo.SelectedIndex;
            return idx >= 0 && idx < _machines.Count ? _machines[idx] : null;
        }
    }

    private void PopulateDeviceOptions(SrmMachine? machine)
    {
        _forkOptions.Clear();
        _forkCombo.Items.Clear();
        _stationOptions.Clear();
        _stationCombo.Items.Clear();
        _pickStationCombo.Items.Clear();
        _putStationCombo.Items.Clear();

        if (machine is null)
        {
            _deviceMetaLabel.Text = string.Empty;
            _forkHintLabel.Text = string.Empty;
            UpdateSingleInputStates();
            UpdateCycleInputStates();
            return;
        }

        SrmDeviceRuntime rt = machine.Runtime;
        SrmOptionsConfig opt = rt.Options;
        string linkTag = opt.Interaction.Enabled ? "已启用输送机联动" : "独立模式";
        _deviceMetaLabel.Text = $"通信：{rt.Config.Protocol} · 协议：{rt.ProtocolDefinition.Name} · {linkTag}";

        // 货叉选项：兼容单叉/双叉设备，单叉禁用副叉并明确提示。
        int forkCount = Math.Clamp(opt.ForkCount, 1, 2);
        byte firstFork = opt.FirstEnabledForkNo();
        if (forkCount == 1)
        {
            _forkOptions.Add(new ForkOption(firstFork, $"货叉 {firstFork}"));
            int disabledFork = firstFork == 1 ? 2 : 1;
            _forkHintLabel.Text = $"单叉设备（仅货叉 {firstFork} 可用，副叉 {disabledFork} 已禁用）";
        }
        else
        {
            _forkOptions.Add(new ForkOption(1, "货叉 1"));
            _forkOptions.Add(new ForkOption(2, "货叉 2"));
            _forkOptions.Add(new ForkOption(3, "双叉（1+2）"));
            _forkHintLabel.Text = "双叉设备（支持单叉或双叉联动）";
        }

        foreach (ForkOption fo in _forkOptions)
        {
            _forkCombo.Items.Add(fo);
        }

        _forkCombo.SelectedIndex = 0;

        // 站台与动作点映射列表
        HashSet<string> pickSet = new(opt.PickStations, StringComparer.Ordinal);
        HashSet<string> putSet = new(opt.PutStations, StringComparer.Ordinal);
        foreach ((string stationNo, int actionPoint) in opt.StationPoints.OrderBy(static kv => kv.Value).ThenBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            bool isPick = pickSet.Contains(stationNo);
            bool isPut = putSet.Contains(stationNo);
            string role = (isPick, isPut) switch
            {
                (true, true) => "取/放",
                (true, false) => "取货",
                (false, true) => "放货",
                _ => "站台",
            };
            _stationOptions.Add(new StationOption(stationNo, actionPoint, role, isPick, isPut));
        }

        if (_stationOptions.Count == 0)
        {
            _stationOptions.Add(new StationOption(string.Empty, 0, "无预设站台（手动填动作点）", false, false));
        }

        foreach (StationOption so in _stationOptions)
        {
            _stationCombo.Items.Add(so);
            _pickStationCombo.Items.Add(so);
            _putStationCombo.Items.Add(so);
        }

        _stationCombo.SelectedIndex = 0;
        if (_stationOptions[0].ActionPoint > 0)
        {
            _actionPointInput.Value = Math.Clamp(_stationOptions[0].ActionPoint, 0, 255);
        }

        // 取放循环默认选择：优先取货站台 → 放货站台；若无站台映射则自动切到货位模式。
        int defaultPickIdx = _stationOptions.FindIndex(static s => s.IsPick);
        if (defaultPickIdx < 0)
        {
            defaultPickIdx = _stationOptions.FindIndex(static s => s.ActionPoint > 0);
        }

        int defaultPutIdx = _stationOptions.FindIndex(static s => s.IsPut);
        if (defaultPutIdx < 0)
        {
            defaultPutIdx = _stationOptions.FindIndex(s => s.ActionPoint > 0 && _stationOptions.IndexOf(s) != defaultPickIdx);
        }

        if (defaultPickIdx >= 0)
        {
            _pickModeCombo.SelectedIndex = 0;
            _pickStationCombo.SelectedIndex = defaultPickIdx;
            _pickActionPoint.Value = Math.Clamp(_stationOptions[defaultPickIdx].ActionPoint, 0, 255);
        }
        else
        {
            _pickModeCombo.SelectedIndex = 1;
            _pickStationCombo.SelectedIndex = 0;
        }

        if (defaultPutIdx >= 0)
        {
            _putModeCombo.SelectedIndex = 0;
            _putStationCombo.SelectedIndex = defaultPutIdx;
            _putActionPoint.Value = Math.Clamp(_stationOptions[defaultPutIdx].ActionPoint, 0, 255);
        }
        else
        {
            _putModeCombo.SelectedIndex = 1;
            _putStationCombo.SelectedIndex = 0;
        }

        _aisleInput.Value = Math.Clamp(opt.InitialPoint.Aisle, 0, 255);
        _depthInput.Value = Math.Clamp(Math.Max(1, opt.InitialPoint.Depth), 0, 255);

        UpdateSingleInputStates();
        UpdateCycleInputStates();
    }

    private void UpdateSingleInputStates()
    {
        bool hasDevice = SelectedMachine is not null;
        SrmCommandKind kind = (_cmdTypeCombo.SelectedItem as CommandOption)?.Kind ?? SrmCommandKind.Pick;
        bool isClear = kind == SrmCommandKind.Clear;
        bool useStation = _targetStationRadio.Checked;

        _cmdTypeCombo.Enabled = hasDevice;
        _forkCombo.Enabled = hasDevice && _forkOptions.Count > 1;
        _taskBox.Enabled = hasDevice && !isClear;
        _nextTaskButton.Enabled = hasDevice && !isClear;
        _goodsTypeInput.Enabled = hasDevice && !isClear;
        _barcodeBox.Enabled = hasDevice && !isClear;
        _randomBarcodeButton.Enabled = hasDevice && !isClear;

        _targetStationRadio.Enabled = hasDevice && !isClear;
        _targetLocationRadio.Enabled = hasDevice && !isClear;

        bool enableStation = hasDevice && !isClear && useStation;
        bool enableLocation = hasDevice && !isClear && !useStation;

        _stationCombo.Enabled = enableStation;
        _actionPointInput.Enabled = enableStation;
        _aisleInput.Enabled = enableLocation;
        _rowInput.Enabled = enableLocation;
        _colInput.Enabled = enableLocation;
        _levelInput.Enabled = enableLocation;
        _depthInput.Enabled = enableLocation;

        _sendSingleButton.Enabled = hasDevice && !IsSelectedDeviceRunningCycle();
        _quickClearButton.Enabled = hasDevice;
    }

    private bool IsSelectedDeviceRunningCycle()
        => _activeCycle is not null && ReferenceEquals(_activeCycle.Machine, SelectedMachine);

    private void UpdateCycleInputStates()
    {
        bool hasDevice = SelectedMachine is not null;
        bool running = _activeCycle is not null;
        bool editable = hasDevice && !running;

        bool pickStation = _pickModeCombo.SelectedIndex == 0;
        bool putStation = _putModeCombo.SelectedIndex == 0;

        _pickModeCombo.Enabled = editable;
        _pickStationCombo.Enabled = editable && pickStation;
        _pickActionPoint.Enabled = editable && pickStation;
        _pickRow.Enabled = editable && !pickStation;
        _pickCol.Enabled = editable && !pickStation;
        _pickLevel.Enabled = editable && !pickStation;

        _putModeCombo.Enabled = editable;
        _putStationCombo.Enabled = editable && putStation;
        _putActionPoint.Enabled = editable && putStation;
        _putRow.Enabled = editable && !putStation;
        _putCol.Enabled = editable && !putStation;
        _putLevel.Enabled = editable && !putStation;

        _cycleAutoClearCheck.Enabled = editable;
        _startCycleButton.Enabled = hasDevice && !running;
        _stopCycleButton.Enabled = running;
        _sendSingleButton.Enabled = hasDevice && !IsSelectedDeviceRunningCycle();
    }

    private void SendSingleCommand()
    {
        if (!EnsureHostRunning(out SimulatorHost host))
        {
            return;
        }

        SrmMachine? machine = SelectedMachine;
        if (machine is null)
        {
            ShowWarning("请先选择一台堆垛机设备。");
            return;
        }

        CommandOption cmdOpt = _cmdTypeCombo.SelectedItem as CommandOption ?? new CommandOption(SrmCommandKind.Pick, "取货（GetC）");
        ForkOption forkOpt = _forkCombo.SelectedItem as ForkOption ?? _forkOptions.FirstOrDefault() ?? new ForkOption(1, "货叉 1");

        if (cmdOpt.Kind == SrmCommandKind.Clear)
        {
            ExecuteClearCommand(machine, forkOpt.ForkNo, sourceLabel: "单步指令");
            return;
        }

        if (machine.Faulted)
        {
            ShowWarning($"堆垛机 {machine.DeviceId} 当前处于故障状态，请先复位后再下发指令。");
            return;
        }

        if (machine.Manual)
        {
            ShowWarning($"堆垛机 {machine.DeviceId} 当前处于手动模式，请先恢复自动后再下发指令。");
            return;
        }

        if (machine.FireAlarm)
        {
            ShowWarning($"堆垛机 {machine.DeviceId} 当前处于火警状态，请先清除火警后再下发指令。");
            return;
        }

        if (IsSelectedDeviceRunningCycle())
        {
            ShowWarning($"堆垛机 {machine.DeviceId} 正在执行一键取放循环，请先停止循环再下发单步指令。");
            return;
        }

        string taskCode = _taskBox.Text.Trim();
        if (!ValidateTaskCode(machine.Runtime, taskCode, out string taskErr))
        {
            ShowWarning(taskErr);
            return;
        }

        if (!ValidateForkStateForCommand(machine, forkOpt.ForkNo, cmdOpt.Kind, out string stateErr))
        {
            ShowWarning(stateErr);
            return;
        }

        TargetSpec target = ReadSingleTargetSpec(machine.Runtime);
        SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
        int cmdCode = ResolveCommandCode(sem, cmdOpt.Kind);
        string barcode = _barcodeBox.Text.Trim();
        int goodsType = (int)_goodsTypeInput.Value;

        SrmRuntimeCommand cmd = BuildRuntimeCommand(cmdCode, taskCode, forkOpt.ForkNo, goodsType, target);
        if (!SubmitAndRecord(host, machine, cmd, barcode, "单步指令", cmdOpt.DisplayName, forkOpt.Label, taskCode, target.Summary))
        {
            return;
        }

        AutoIncrementTaskInput(taskCode);
        _singleFeedbackLabel.Text = $"已向 {machine.DeviceId} 下发 {cmdOpt.DisplayName}（任务 {taskCode}，{target.Summary}）";
    }

    private void SendQuickClearCommand()
    {
        if (!EnsureHostRunning(out _))
        {
            return;
        }

        SrmMachine? machine = SelectedMachine;
        if (machine is null)
        {
            ShowWarning("请先选择一台堆垛机设备。");
            return;
        }

        ForkOption forkOpt = _forkCombo.SelectedItem as ForkOption ?? _forkOptions.FirstOrDefault() ?? new ForkOption(1, "货叉 1");
        ExecuteClearCommand(machine, forkOpt.ForkNo, sourceLabel: "快捷清除");
    }

    private void ExecuteClearCommand(SrmMachine machine, int forkNo, string sourceLabel)
    {
        if (_host is null)
        {
            return;
        }

        SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
        int effectiveFork = forkNo == 3 ? 0 : forkNo;
        SrmRuntimeCommand clearCmd = new(
            Fork1TaskNum: string.Empty,
            Fork2TaskNum: string.Empty,
            CommandType: sem.NoFunc,
            ForkNo: effectiveFork,
            Fork1GoodsType: 0,
            Fork2GoodsType: 0,
            ActionPoint: 0,
            Aisle: 0,
            Row: 0,
            Column: 0,
            Cell: 0,
            Level: 0,
            Depth: 0,
            FireFlag: 0,
            Face1: 0,
            Face2: 0);

        string forkLabel = effectiveFork == 0 ? "全部货叉" : $"货叉 {effectiveFork}";
        if (SubmitAndRecord(_host, machine, clearCmd, string.Empty, sourceLabel, "清除（NoFunc）", forkLabel, "0", "归零"))
        {
            _singleFeedbackLabel.Text = $"已向 {machine.DeviceId} 下发清除指令（{forkLabel}）。";
        }
    }

    private void StartPickPutCycle()
    {
        if (_activeCycle is not null)
        {
            return;
        }

        if (!EnsureHostRunning(out SimulatorHost host))
        {
            return;
        }

        SrmMachine? machine = SelectedMachine;
        if (machine is null)
        {
            ShowWarning("请先选择一台堆垛机设备。");
            return;
        }

        if (machine.Faulted || machine.Manual || machine.FireAlarm)
        {
            string reason = machine.Faulted ? "故障" : (machine.FireAlarm ? "火警" : "手动");
            ShowWarning($"堆垛机 {machine.DeviceId} 当前处于{reason}状态，无法启动取放循环。");
            return;
        }

        ForkOption forkOpt = _forkCombo.SelectedItem as ForkOption ?? _forkOptions.FirstOrDefault() ?? new ForkOption(1, "货叉 1");
        if (!ValidateForkStateForCommand(machine, forkOpt.ForkNo, SrmCommandKind.Pick, out string forkErr))
        {
            ShowWarning($"启动取放循环前要求货叉处于空闲状态：{forkErr}");
            return;
        }

        string taskCode = _taskBox.Text.Trim();
        if (!ValidateTaskCode(machine.Runtime, taskCode, out string taskErr))
        {
            ShowWarning(taskErr);
            return;
        }

        TargetSpec pickTarget = ReadCycleTargetSpec(machine.Runtime, isPick: true);
        TargetSpec putTarget = ReadCycleTargetSpec(machine.Runtime, isPick: false);
        string barcode = _barcodeBox.Text.Trim();
        int goodsType = (int)_goodsTypeInput.Value;
        bool autoClear = _cycleAutoClearCheck.Checked;

        SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
        SrmRuntimeCommand pickCmd = BuildRuntimeCommand(sem.GetC, taskCode, forkOpt.ForkNo, goodsType, pickTarget);

        if (!SubmitAndRecord(
            host,
            machine,
            pickCmd,
            barcode,
            "取放循环 1/3",
            "取货（GetC）",
            forkOpt.Label,
            taskCode,
            pickTarget.Summary))
        {
            return;
        }

        _activeCycle = new ActiveCycle(
            machine,
            forkOpt.ForkNo,
            forkOpt.Label,
            taskCode,
            barcode,
            goodsType,
            pickTarget,
            putTarget,
            autoClear,
            DateTime.UtcNow)
        {
            Step = CycleStep.WaitingPickDone,
        };

        AutoIncrementTaskInput(taskCode);
        UpdateCycleInputStates();
        UpdateCycleStatusLabel($"[{machine.DeviceId}] 步骤 1/{(autoClear ? 3 : 2)}：取货执行中（任务 {taskCode}，{pickTarget.Summary}）…");
    }

    private void AdvanceActiveCycle()
    {
        ActiveCycle? cycle = _activeCycle;
        if (cycle is null)
        {
            return;
        }

        if (_host is null || !_host.IsRunning)
        {
            CancelActiveCycle("模拟会话已停止，取放循环中止");
            return;
        }

        SrmMachine machine = cycle.Machine;
        if (machine.Faulted)
        {
            CancelActiveCycle($"堆垛机 {machine.DeviceId} 进入故障状态，循环中止");
            return;
        }

        if (machine.Manual)
        {
            CancelActiveCycle($"堆垛机 {machine.DeviceId} 切换为手动模式，循环中止");
            return;
        }

        if (machine.FireAlarm)
        {
            CancelActiveCycle($"堆垛机 {machine.DeviceId} 触发火警状态，循环中止");
            return;
        }

        SrmSnapshot snap = machine.Snapshot();
        SrmForkState[] trackedStates = GetTrackedForkStates(snap, cycle.ForkNo);
        if (trackedStates.Length == 0)
        {
            CancelActiveCycle("未找到目标货叉状态，循环中止");
            return;
        }

        SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
        int totalSteps = cycle.AutoClear ? 3 : 2;

        switch (cycle.Step)
        {
            case CycleStep.WaitingPickDone:
                if (trackedStates.Any(static s => s == SrmForkState.PickLocating))
                {
                    cycle.StepActiveSeen = true;
                }

                if (trackedStates.All(static s => s == SrmForkState.PickDone))
                {
                    // 取货完成，自动衔接放货。
                    SrmRuntimeCommand putCmd = BuildRuntimeCommand(
                        sem.PutC,
                        cycle.TaskCode,
                        cycle.ForkNo,
                        cycle.GoodsType,
                        cycle.PutTarget);

                    if (!SubmitAndRecord(
                        _host,
                        machine,
                        putCmd,
                        cycle.Barcode,
                        $"取放循环 2/{totalSteps}",
                        "放货（PutC）",
                        cycle.ForkLabel,
                        cycle.TaskCode,
                        cycle.PutTarget.Summary))
                    {
                        CancelActiveCycle("自动下发放货指令失败，循环中止");
                        return;
                    }

                    cycle.Step = CycleStep.WaitingPutDone;
                    cycle.StepStartedAtUtc = DateTime.UtcNow;
                    cycle.StepActiveSeen = false;
                    UpdateCycleStatusLabel($"[{machine.DeviceId}] 步骤 2/{totalSteps}：放货执行中（任务 {cycle.TaskCode}，{cycle.PutTarget.Summary}）…");
                }
                else if (cycle.StepActiveSeen && trackedStates.All(static s => s == SrmForkState.Idle))
                {
                    CancelActiveCycle("取货阶段堆垛机被复位或清除，循环中止");
                }

                break;

            case CycleStep.WaitingPutDone:
                if (trackedStates.Any(static s => s == SrmForkState.PutLocating))
                {
                    cycle.StepActiveSeen = true;
                }

                if (trackedStates.All(static s => s == SrmForkState.PutDone))
                {
                    if (!cycle.AutoClear)
                    {
                        FinishActiveCycle($"取放循环完成（任务 {cycle.TaskCode} 已放货完成，未自动清除）");
                        return;
                    }

                    int clearFork = cycle.ForkNo == 3 ? 0 : cycle.ForkNo;
                    SrmRuntimeCommand clearCmd = new(
                        Fork1TaskNum: string.Empty,
                        Fork2TaskNum: string.Empty,
                        CommandType: sem.NoFunc,
                        ForkNo: clearFork,
                        Fork1GoodsType: 0,
                        Fork2GoodsType: 0,
                        ActionPoint: 0,
                        Aisle: 0,
                        Row: 0,
                        Column: 0,
                        Cell: 0,
                        Level: 0,
                        Depth: 0,
                        FireFlag: 0,
                        Face1: 0,
                        Face2: 0);

                    if (!SubmitAndRecord(
                        _host,
                        machine,
                        clearCmd,
                        string.Empty,
                        "取放循环 3/3",
                        "清除（NoFunc）",
                        cycle.ForkLabel,
                        "0",
                        "归零"))
                    {
                        CancelActiveCycle("自动下发清除指令失败，循环中止");
                        return;
                    }

                    cycle.Step = CycleStep.WaitingClearIdle;
                    cycle.StepStartedAtUtc = DateTime.UtcNow;
                    UpdateCycleStatusLabel($"[{machine.DeviceId}] 步骤 3/3：正在等待清除归零（任务 {cycle.TaskCode}）…");
                }
                else if (cycle.StepActiveSeen && trackedStates.All(static s => s == SrmForkState.Idle))
                {
                    CancelActiveCycle("放货阶段堆垛机被复位或清除，循环中止");
                }

                break;

            case CycleStep.WaitingClearIdle:
                if (trackedStates.All(static s => s == SrmForkState.Idle))
                {
                    FinishActiveCycle($"[{machine.DeviceId}] 取放循环闭环完成（任务 {cycle.TaskCode}：取货 → 放货 → 清除归零）");
                }

                break;
        }
    }

    private void FinishActiveCycle(string message)
    {
        _activeCycle = null;
        UpdateCycleInputStates();
        UpdateCycleStatusLabel(message);
        UpdateLatestRecordStatus("闭环完成");
    }

    private void CancelActiveCycle(string reason)
    {
        if (_activeCycle is null)
        {
            return;
        }

        SrmMachine machine = _activeCycle.Machine;
        string taskCode = _activeCycle.TaskCode;
        string forkLabel = _activeCycle.ForkLabel;
        _activeCycle = null;

        AddRecord(new CommandRecord(
            DateTime.Now,
            machine.DeviceId,
            "取放循环",
            "循环中止",
            forkLabel,
            taskCode,
            "—",
            "—",
            reason,
            RecordTone.Warning));

        UpdateCycleInputStates();
        UpdateCycleStatusLabel(reason);
    }

    private bool SubmitAndRecord(
        SimulatorHost host,
        SrmMachine machine,
        in SrmRuntimeCommand command,
        string barcode,
        string sourceLabel,
        string commandLabel,
        string forkLabel,
        string taskCode,
        string targetSummary)
    {
        SrmRuntimeCommand capturedCmd = command;
        string capturedBarcode = barcode;
        bool submitted = machine.Runtime.WriteAndSubmitCommand(capturedCmd, capturedBarcode);
        if (!submitted)
        {
            ShowWarning($"设备 {machine.DeviceId} 指令区写入后未能解析出有效指令，请检查协议字段映射。");
            return false;
        }

        // 同时向引擎投递一次轻量空操作以确保日志与调度顺畅（状态机下个 tick 将自动出队执行）。
        host.Engine.Enqueue(static () => { });

        AddRecord(new CommandRecord(
            DateTime.Now,
            machine.DeviceId,
            sourceLabel,
            commandLabel,
            forkLabel,
            string.IsNullOrEmpty(taskCode) ? "0" : taskCode,
            targetSummary,
            string.IsNullOrEmpty(barcode) ? "—" : barcode,
            "已写入指令区并提交",
            RecordTone.Active));

        return true;
    }

    private void AddRecord(CommandRecord record)
    {
        _records.Insert(0, record);
        while (_records.Count > MaxRecords)
        {
            _records.RemoveAt(_records.Count - 1);
        }

        RefreshRecordsGrid();
    }

    private void UpdateLatestRecordStatus(string status)
    {
        if (_records.Count > 0)
        {
            _records[0].Status = status;
            _records[0].Tone = RecordTone.Ready;
            RefreshRecordsGrid();
        }
    }

    private void UpdateLiveStatusPanel()
    {
        SrmMachine? machine = SelectedMachine;
        if (machine is null)
        {
            _liveReportBadge.Text = "无设备";
            _liveModeBadge.Text = "—";
            _livePositionLabel.Text = "当前位置：—";
            _liveFork1Label.Text = "货叉1：—";
            _liveFork2Label.Text = "货叉2：—";
            _liveEventLabel.Text = "最近事件 / 交接状态：—";
            return;
        }

        SrmSnapshot snap = machine.Snapshot();
        SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();

        _liveReportBadge.Text = ReportText(snap.FunctionReport, sem);
        UiTheme.Tone reportTone = ReportTone(snap.FunctionReport, sem);
        _liveReportBadge.BackColor = reportTone.Back;
        _liveReportBadge.ForeColor = reportTone.Fore;

        (string modeText, UiTheme.Tone modeTone) = ModeDisplay(snap.FunctionMode, sem);
        _liveModeBadge.Text = modeText;
        _liveModeBadge.BackColor = modeTone.Back;
        _liveModeBadge.ForeColor = modeTone.Fore;

        string stationAlias = ResolveStationName(machine.Runtime.Options, snap.Position.ActionPoint);
        string posExtra = string.IsNullOrEmpty(stationAlias) ? string.Empty : $"（站台 {stationAlias}）";
        _livePositionLabel.Text = $"位置：{snap.Position.ToChineseText()}{posExtra}";
        _liveFork1Label.Text = $"货叉1：{FormatForkSnapshot(snap.Forks, 1)}";
        _liveFork2Label.Text = $"货叉2：{FormatForkSnapshot(snap.Forks, 2)}";

        string linkTag = machine.Runtime.Options.Interaction.Enabled ? "交接联动已启用" : "独立模式";
        _liveEventLabel.Text = $"[{linkTag}] 最近事件：{snap.LastEvent}";

        // 实时回填最新一条同一设备的执行状态（便于直观看到进行中/已完成）。
        if (_records.Count > 0 && _activeCycle is null
            && string.Equals(_records[0].DeviceId, machine.DeviceId, StringComparison.Ordinal)
            && _records[0].Tone == RecordTone.Active)
        {
            string liveSummary = $"{ReportText(snap.FunctionReport, sem)} · {snap.LastEvent}";
            if (!string.Equals(_records[0].Status, liveSummary, StringComparison.Ordinal))
            {
                _records[0].Status = liveSummary;
                if (snap.FunctionReport == sem.GetDone
                    || snap.FunctionReport == sem.PutDone
                    || snap.FunctionReport == sem.PosGetDone
                    || snap.FunctionReport == sem.StockDone
                    || snap.FunctionReport == sem.Idle)
                {
                    if (_records[0].Command.StartsWith("清除", StringComparison.Ordinal) && snap.FunctionReport == sem.Idle)
                    {
                        _records[0].Tone = RecordTone.Ready;
                    }
                    else if (!_records[0].Command.StartsWith("清除", StringComparison.Ordinal) && snap.FunctionReport != sem.Idle)
                    {
                        _records[0].Tone = RecordTone.Ready;
                    }
                }

                RefreshRecordsGrid();
            }
        }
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

            for (int i = 0; i < _records.Count; i++)
            {
                CommandRecord rec = _records[i];
                DataGridViewRow row = _recordsGrid.Rows[i];
                SetCell(row, ColTime, rec.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                SetCell(row, ColDevice, rec.DeviceId);
                SetCell(row, ColSource, rec.Source);
                SetCell(row, ColCommand, rec.Command);
                SetCell(row, ColFork, rec.Fork);
                SetCell(row, ColTask, rec.TaskCode);
                SetCell(row, ColTarget, rec.Target);
                SetCell(row, ColBarcode, rec.Barcode);
                SetCell(row, ColStatus, rec.Status);

                ToneFor(rec.Tone).Apply(row.Cells[ColStatus].Style);
            }

            _recordsCountLabel.Text = $"共 {_records.Count} 条";
        }
        finally
        {
            _recordsGrid.ResumeLayout();
        }
    }

    private void UpdateCycleStatusLabel(string text)
    {
        _cycleStatusLabel.Text = $"循环状态：{text}";
        UpdateCycleStatusTone();
    }

    private void UpdateCycleStatusTone()
    {
        if (_activeCycle is not null)
        {
            _cycleStatusLabel.ForeColor = UiTheme.Colors.Active.Fore;
        }
        else if (_cycleStatusLabel.Text.Contains("中止", StringComparison.Ordinal)
            || _cycleStatusLabel.Text.Contains("停止", StringComparison.Ordinal))
        {
            _cycleStatusLabel.ForeColor = UiTheme.Colors.Warning.Fore;
        }
        else if (_cycleStatusLabel.Text.Contains("完成", StringComparison.Ordinal))
        {
            _cycleStatusLabel.ForeColor = UiTheme.Colors.Ready.Fore;
        }
        else
        {
            _cycleStatusLabel.ForeColor = UiTheme.Colors.Muted;
        }
    }

    private bool EnsureHostRunning(out SimulatorHost host)
    {
        if (_host is null)
        {
            host = null!;
            ShowWarning("尚未加载任何配置，无法下发模拟 WCS 指令。");
            return false;
        }

        if (!_host.IsRunning)
        {
            host = _host;
            ShowWarning("当前模拟会话未启动，请先点击顶部工具栏「启动」后再下发指令。");
            return false;
        }

        host = _host;
        return true;
    }

    private TargetSpec ReadSingleTargetSpec(SrmDeviceRuntime runtime)
    {
        int defaultAisle = Math.Max(0, runtime.Options.InitialPoint.Aisle);
        if (_targetStationRadio.Checked)
        {
            int ap = (int)_actionPointInput.Value;
            string stationNo = (_stationCombo.SelectedItem as StationOption)?.StationNo ?? string.Empty;
            string label = string.IsNullOrEmpty(stationNo)
                ? $"动作点 {ap}"
                : $"站台 {stationNo}（动作点 {ap}）";
            return new TargetSpec(ap, defaultAisle, 0, 0, 0, 0, 1, label);
        }

        int aisle = (int)_aisleInput.Value;
        int row = (int)_rowInput.Value;
        int col = (int)_colInput.Value;
        int level = (int)_levelInput.Value;
        int depth = (int)_depthInput.Value;
        return new TargetSpec(
            ActionPoint: 1,
            Aisle: aisle,
            Row: row,
            Column: col,
            Cell: 0,
            Level: level,
            Depth: depth,
            Summary: $"货位 巷{aisle}-排{row}-列{col}-层{level}-深{depth}");
    }

    private TargetSpec ReadCycleTargetSpec(SrmDeviceRuntime runtime, bool isPick)
    {
        int defaultAisle = Math.Max(0, runtime.Options.InitialPoint.Aisle);
        int defaultDepth = Math.Max(1, runtime.Options.InitialPoint.Depth);
        bool useStation = isPick ? _pickModeCombo.SelectedIndex == 0 : _putModeCombo.SelectedIndex == 0;

        if (useStation)
        {
            int ap = (int)(isPick ? _pickActionPoint.Value : _putActionPoint.Value);
            ComboBox combo = isPick ? _pickStationCombo : _putStationCombo;
            string stationNo = (combo.SelectedItem as StationOption)?.StationNo ?? string.Empty;
            string label = string.IsNullOrEmpty(stationNo)
                ? $"动作点 {ap}"
                : $"站台 {stationNo}（动作点 {ap}）";
            return new TargetSpec(ap, defaultAisle, 0, 0, 0, 0, defaultDepth, label);
        }

        int row = (int)(isPick ? _pickRow.Value : _putRow.Value);
        int col = (int)(isPick ? _pickCol.Value : _putCol.Value);
        int level = (int)(isPick ? _pickLevel.Value : _putLevel.Value);
        return new TargetSpec(
            ActionPoint: 1,
            Aisle: defaultAisle,
            Row: row,
            Column: col,
            Cell: 0,
            Level: level,
            Depth: defaultDepth,
            Summary: $"货位 排{row}-列{col}-层{level}");
    }

    private void AutoIncrementTaskInput(string usedTaskCode)
    {
        if (long.TryParse(usedTaskCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out long numeric))
        {
            _nextTaskSeed = Math.Max(_nextTaskSeed, numeric + 1);
            if (_nextTaskSeed > 65535)
            {
                _nextTaskSeed = 1;
            }

            _taskBox.Text = _nextTaskSeed.ToString(CultureInfo.InvariantCulture);
        }
    }

    private string AllocateNextTaskCode()
    {
        if (long.TryParse(_taskBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long cur)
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

    private void ShowWarning(string message)
    {
        _singleFeedbackLabel.Text = message;
        MessageBox.Show(this, message, "无法下发堆垛机指令", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static bool ValidateTaskCode(SrmDeviceRuntime runtime, string taskCode, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(taskCode) || taskCode == "0")
        {
            error = "任务号不能为空，且不能为 0。";
            return false;
        }

        SrmSemanticsConfig sem = runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
        string? taskFieldName = sem.CommandFork1TaskField ?? sem.CommandFork2TaskField;
        if (!string.IsNullOrWhiteSpace(taskFieldName)
            && runtime.ProtocolDefinition.TryGetField("command", taskFieldName, out ProtocolFieldConfig field))
        {
            byte[] dummy = new byte[Math.Max(1, field.MaxEndByteOffset)];
            if (!FieldCodec.TryWriteText(dummy, field, runtime.WritePolicy, taskCode, out string codecError))
            {
                error = $"任务号格式不符合当前协议（{runtime.ProtocolDefinition.Name}）：{codecError}";
                return false;
            }
        }

        return true;
    }

    private static bool ValidateForkStateForCommand(
        SrmMachine machine,
        int forkNo,
        SrmCommandKind kind,
        out string error)
    {
        error = string.Empty;
        SrmSnapshot snap = machine.Snapshot();
        SrmForkSnapshot[] selected = [.. snap.Forks.Where(f => forkNo is 0 or 3 || f.ForkNo == forkNo)];
        if (selected.Length == 0)
        {
            error = $"堆垛机 {machine.DeviceId} 未启用所选货叉（货叉 {forkNo}）。";
            return false;
        }

        foreach (SrmForkSnapshot fork in selected)
        {
            if (kind == SrmCommandKind.Put)
            {
                if (fork.State != SrmForkState.PickDone)
                {
                    error = $"货叉 {fork.ForkNo} 当前为「{fork.State.ToChineseText()}」，仅在「取货完成」状态下可受理放货指令。";
                    return false;
                }
            }
            else if (kind is SrmCommandKind.Pick or SrmCommandKind.Move or SrmCommandKind.Stock)
            {
                if (fork.State != SrmForkState.Idle)
                {
                    error = $"货叉 {fork.ForkNo} 当前为「{fork.State.ToChineseText()}」，请先等待完成或点击「快捷清除」后再发新指令。";
                    return false;
                }
            }
        }

        return true;
    }

    private static SrmRuntimeCommand BuildRuntimeCommand(
        int commandType,
        string taskCode,
        int forkNo,
        int goodsType,
        in TargetSpec target)
    {
        string fork1Task = forkNo == 2 ? string.Empty : taskCode;
        string fork2Task = forkNo == 1 ? string.Empty : taskCode;
        int fork1Goods = forkNo == 2 ? 0 : goodsType;
        int fork2Goods = forkNo == 1 ? 0 : goodsType;

        return new SrmRuntimeCommand(
            Fork1TaskNum: fork1Task,
            Fork2TaskNum: fork2Task,
            CommandType: commandType,
            ForkNo: forkNo,
            Fork1GoodsType: fork1Goods,
            Fork2GoodsType: fork2Goods,
            ActionPoint: target.ActionPoint,
            Aisle: target.Aisle,
            Row: target.Row,
            Column: target.Column,
            Cell: target.Cell,
            Level: target.Level,
            Depth: target.Depth,
            FireFlag: 0,
            Face1: 0,
            Face2: 0);
    }

    private static int ResolveCommandCode(SrmSemanticsConfig sem, SrmCommandKind kind) => kind switch
    {
        SrmCommandKind.Pick => sem.GetC,
        SrmCommandKind.Put => sem.PutC,
        SrmCommandKind.Move => sem.PosGet,
        SrmCommandKind.Stock => sem.Stock,
        _ => sem.NoFunc,
    };

    private static SrmForkState[] GetTrackedForkStates(in SrmSnapshot snap, int forkNo)
        => [.. snap.Forks.Where(f => forkNo is 0 or 3 || f.ForkNo == forkNo).Select(static f => f.State)];

    private static string ResolveStationName(SrmOptionsConfig opt, int actionPoint)
    {
        if (actionPoint <= 1)
        {
            return string.Empty;
        }

        string[] matches = [.. opt.StationPoints.Where(p => p.Value == actionPoint).Select(static p => p.Key)];
        return matches.Length == 0 ? string.Empty : string.Join("/", matches);
    }

    private static string FormatDeviceLabel(SrmMachine machine)
    {
        string mode = machine.Runtime.Config.Protocol;
        string link = machine.Runtime.Options.Interaction.Enabled ? "联动" : "独立";
        return $"{machine.DeviceId}（{mode} · {link}）";
    }

    private static string FormatForkSnapshot(IReadOnlyList<SrmForkSnapshot> forks, byte forkNo)
    {
        foreach (SrmForkSnapshot fork in forks)
        {
            if (fork.ForkNo == forkNo)
            {
                string task = string.IsNullOrEmpty(fork.TaskDisplay) ? "-" : fork.TaskDisplay;
                return $"{fork.StateText} / 任务 {task}";
            }
        }

        return "未启用";
    }

    private static string ReportText(int report, SrmSemanticsConfig sem)
    {
        if (report == sem.Idle) return $"{report} 空闲";
        if (report == sem.GetPosRunning) return $"{report} 取货定位中";
        if (report == sem.GetDone) return $"{report} 取货完成";
        if (report == sem.PutPosRunning) return $"{report} 放货定位中";
        if (report == sem.PutDone) return $"{report} 放货完成";
        if (report == sem.StockRunning) return $"{report} 盘点中";
        if (report == sem.StockDone) return $"{report} 盘点完成";
        if (report == sem.PosGetRunning) return $"{report} 移动中";
        if (report == sem.PosGetDone) return $"{report} 移动完成";
        return report.ToString(CultureInfo.InvariantCulture);
    }

    private static UiTheme.Tone ReportTone(int report, SrmSemanticsConfig sem)
    {
        if (report == sem.Idle)
        {
            return new(UiTheme.Colors.Panel, UiTheme.Colors.Muted);
        }

        if (report == sem.GetDone || report == sem.PutDone || report == sem.StockDone || report == sem.PosGetDone)
        {
            return UiTheme.Colors.Active;
        }

        return UiTheme.Colors.Ready;
    }

    private static (string Text, UiTheme.Tone Tone) ModeDisplay(int mode, SrmSemanticsConfig sem)
    {
        if (sem.ModeFault != 0 && (mode & sem.ModeFault) == sem.ModeFault)
        {
            return ("故障", UiTheme.Colors.Error);
        }

        bool isManual = sem.ModeManual != 0
            ? (mode & sem.ModeManual) == sem.ModeManual
            : sem.ModeAutoBit != 0 && (mode & sem.ModeAutoBit) == 0;
        if (isManual)
        {
            return ("手动", UiTheme.Colors.Warning);
        }

        bool isReady = sem.ModeReadyBit != 0 && (mode & sem.ModeReadyBit) == sem.ModeReadyBit;
        return (isReady ? "自动·就绪" : "自动", UiTheme.Colors.Ready);
    }

    private static UiTheme.Tone ToneFor(RecordTone tone) => tone switch
    {
        RecordTone.Ready => UiTheme.Colors.Ready,
        RecordTone.Active => UiTheme.Colors.Active,
        RecordTone.Warning => UiTheme.Colors.Warning,
        RecordTone.Error => UiTheme.Colors.Error,
        _ => new(UiTheme.Colors.Panel, UiTheme.Colors.Muted),
    };

    private static Label MakeFieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(2, 6, 4, 2),
    };

    private static string GenerateRandomBarcode()
        => $"S{DateTime.Now:MMddHHmm}{Random.Shared.Next(1000, 9999)}";

    private static void SetCell(DataGridViewRow row, int columnIndex, string value)
    {
        if (!string.Equals(row.Cells[columnIndex].Value as string, value, StringComparison.Ordinal))
        {
            row.Cells[columnIndex].Value = value;
        }
    }

    private enum SrmCommandKind
    {
        Pick,
        Put,
        Move,
        Stock,
        Clear,
    }

    private enum CycleStep
    {
        WaitingPickDone,
        WaitingPutDone,
        WaitingClearIdle,
    }

    private enum RecordTone
    {
        Neutral,
        Active,
        Ready,
        Warning,
        Error,
    }

    private sealed record CommandOption(SrmCommandKind Kind, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record ForkOption(int ForkNo, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record StationOption(string StationNo, int ActionPoint, string Role, bool IsPick, bool IsPut)
    {
        public override string ToString()
            => string.IsNullOrEmpty(StationNo)
                ? Role
                : $"{StationNo}（点{ActionPoint}·{Role}）";
    }

    private readonly record struct TargetSpec(
        int ActionPoint,
        int Aisle,
        int Row,
        int Column,
        int Cell,
        int Level,
        int Depth,
        string Summary);

    private sealed class ActiveCycle(
        SrmMachine machine,
        int forkNo,
        string forkLabel,
        string taskCode,
        string barcode,
        int goodsType,
        TargetSpec pickTarget,
        TargetSpec putTarget,
        bool autoClear,
        DateTime startedAtUtc)
    {
        public SrmMachine Machine { get; } = machine;
        public int ForkNo { get; } = forkNo;
        public string ForkLabel { get; } = forkLabel;
        public string TaskCode { get; } = taskCode;
        public string Barcode { get; } = barcode;
        public int GoodsType { get; } = goodsType;
        public TargetSpec PickTarget { get; } = pickTarget;
        public TargetSpec PutTarget { get; } = putTarget;
        public bool AutoClear { get; } = autoClear;

        public CycleStep Step { get; set; }
        public DateTime StepStartedAtUtc { get; set; } = startedAtUtc;
        public bool StepActiveSeen { get; set; }
    }

    private sealed class CommandRecord(
        DateTime time,
        string deviceId,
        string source,
        string command,
        string fork,
        string taskCode,
        string target,
        string barcode,
        string status,
        RecordTone tone)
    {
        public DateTime Time { get; } = time;
        public string DeviceId { get; } = deviceId;
        public string Source { get; } = source;
        public string Command { get; } = command;
        public string Fork { get; } = fork;
        public string TaskCode { get; } = taskCode;
        public string Target { get; } = target;
        public string Barcode { get; } = barcode;
        public string Status { get; set; } = status;
        public RecordTone Tone { get; set; } = tone;
    }
}
