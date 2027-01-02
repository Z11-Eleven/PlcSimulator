using System.Text;
using System.Text.Json;
using PlcSimulator.App.Shared;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Import;

namespace PlcSimulator.App.Views;

/// <summary>
/// 「配置生成」页：按三张独立分组卡片组织参数，选定导入表后自动进行只读预检，
/// 并与命令行工具 <c>PlcSimulator.Import</c> 100% 共用同一套解析、生成与校验代码。
/// </summary>
internal sealed class ConfigImportView : UserControl
{
    private const int Pad = 12;
    private const int LabelWidth = 88;
    private const int BrowseWidth = 84;
    private const int Gap = 10;
    private const int RowHeight = 32;
    private const int SectionHeaderHeight = 24;
    private const int ValueUnitByteIndex = 0;
    private const int ValueUnitRegisterIndex = 1;

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
        FixedPanel = FixedPanel.Panel2,
    };

    private readonly Panel _topScrollHost = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 0, 2, 4) };
    private readonly Panel _cardsCanvas = new() { Location = Point.Empty };

    // 卡片 1：数据源与设备类型
    private readonly CardPanel _sourceCard = new() { Padding = new Padding(2) };
    private readonly Panel _sourceBody = new() { Dock = DockStyle.Fill };
    private readonly Label _sourceTitle = new() { Text = "1. 数据源与设备类型", AutoSize = true };

    // 卡片 2：通信与地址映射
    private readonly CardPanel _commCard = new() { Padding = new Padding(2) };
    private readonly Panel _commBody = new() { Dock = DockStyle.Fill };
    private readonly Label _commTitle = new() { Text = "2. 通信与地址映射", AutoSize = true };

    // 卡片 3：仿真时序参数
    private readonly CardPanel _timingCard = new() { Padding = new Padding(2) };
    private readonly Panel _timingBody = new() { Dock = DockStyle.Fill };
    private readonly Label _timingTitle = new() { Text = "3. 仿真时序参数", AutoSize = true };

    // 预检摘要与操作卡
    private readonly CardPanel _previewCard = new() { Padding = new Padding(2) };
    private readonly Panel _previewBody = new() { Dock = DockStyle.Fill };
    private readonly Label _previewTitle = new() { Text = "导入预检摘要", AutoSize = true };
    private readonly Label _previewBadge = new()
    {
        Text = "未选择文件",
        AutoSize = true,
        Padding = new Padding(8, 3, 8, 3),
    };
    private readonly Label _previewSummary = new()
    {
        Text = "选择 .csv / .xlsx 导出表后自动预检总行数、预计设备/站台数、跳过原因与网卡绑定状态。",
        AutoSize = true,
    };
    private readonly Button _refreshPreview = new() { Text = "重新预检" };
    private readonly Button _generate = new() { Text = "生成配置" };

    // 底部生成日志区
    private readonly Panel _logSection = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
    private readonly Label _logTitle = new() { Text = "生成日志", AutoSize = true };
    private readonly Button _clearLog = new() { Text = "清空日志", Width = 80, Height = 26 };
    private readonly CardPanel _logCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly TextBox _log = new();
    private readonly Label _logEmptyLabel = new()
    {
        Text = "暂无生成日志：选择导入文件并点击「生成配置」后在此显示详细输出",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Visible = true,
    };

    // 卡片 1 控件
    private readonly Label _kindLabel = new() { Text = "设备类型", AutoSize = true };
    private readonly ComboBox _kind = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _transportLabel = new() { Text = "通讯方式", AutoSize = true };
    private readonly ComboBox _transport = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _loopback = new() { Text = "每台使用独立回环 IP", AutoSize = true, Checked = false };
    private readonly Label _csvLabel = new() { Text = "导出文件", AutoSize = true };
    private readonly TextBox _csvPath = new();
    private readonly Button _browseCsv = new() { Text = "浏览…" };
    private readonly Label _outputLabel = new() { Text = "输出配置", AutoSize = true };
    private readonly TextBox _outputPath = new();
    private readonly Button _browseOutput = new() { Text = "浏览…" };

    // 卡片 2 控件
    private readonly Label _ipLabel = new() { Text = "设备 IP 覆盖", AutoSize = true };
    private readonly TextBox _ipOverride = new();
    private readonly Label _loopbackStartLabel = new() { Text = "起始回环 IP", AutoSize = true };
    private readonly TextBox _loopbackStart = new() { Text = "127.0.0.1" };
    private readonly Label _portLabel = new() { Text = "端口", AutoSize = true };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 502 };
    private readonly Label _protocolTypeLabel = new() { Text = "对接协议", AutoSize = true };
    private readonly ComboBox _protocolType = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _embedProtocol = new() { Text = "内嵌自定义协议", AutoSize = true, Checked = true };
    private readonly Label _unitLabel = new() { Text = "value 单位", AutoSize = true };
    private readonly ComboBox _valueUnit = new() { DropDownStyle = ComboBoxStyle.DropDownList };

    private readonly Label _commandDbLabel = new() { Text = "指令 DB", AutoSize = true };
    private readonly TextBox _commandDb = new() { PlaceholderText = "留空取表/60" };
    private readonly Label _statusDbLabel = new() { Text = "状态 DB", AutoSize = true };
    private readonly TextBox _statusDb = new() { PlaceholderText = "留空取表/61" };
    private readonly Label _alarmDbLabel = new() { Text = "报警 DB", AutoSize = true };
    private readonly NumericUpDown _alarmDb = new() { Minimum = 1, Maximum = 65535, Value = 70 };
    private readonly Label _payloadLabel = new() { Text = "指令布局", AutoSize = true };
    private readonly ComboBox _payload = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _statusLengthLabel = new() { Text = "状态长度", AutoSize = true };
    private readonly NumericUpDown _statusLength = new() { Minimum = 23, Maximum = 171, Value = 74 };
    private readonly Label _alarmLengthLabel = new() { Text = "报警长度", AutoSize = true };
    private readonly NumericUpDown _alarmLength = new() { Minimum = 1, Maximum = 100, Value = 100 };

    private readonly Label _readDbLabel = new() { Text = "读 DB", AutoSize = true };
    private readonly NumericUpDown _readDb = new() { Minimum = 1, Maximum = 65535, Value = 100 };
    private readonly Label _writeDbLabel = new() { Text = "写 DB(0共用)", AutoSize = true };
    private readonly NumericUpDown _writeDb = new() { Minimum = 0, Maximum = 65535, Value = 0 };
    private readonly Label _readDbOffsetLabel = new() { Text = "读偏移", AutoSize = true };
    private readonly NumericUpDown _readDbOffset = new() { Minimum = 0, Maximum = 65535, Value = 0 };
    private readonly Label _writeDbOffsetLabel = new() { Text = "写偏移", AutoSize = true };
    private readonly NumericUpDown _writeDbOffset = new() { Minimum = 0, Maximum = 65535, Value = 0 };

    private readonly Label _modbusCmdOffsetLabel = new() { Text = "指令字节偏移", AutoSize = true };
    private readonly NumericUpDown _modbusCmdOffset = new() { Minimum = 0, Maximum = 65535, Value = 0 };
    private readonly Label _modbusStatusOffsetLabel = new() { Text = "状态字节偏移", AutoSize = true };
    private readonly NumericUpDown _modbusStatusOffset = new() { Minimum = 0, Maximum = 65535, Value = 100 };
    private readonly Label _modbusAlarmOffsetLabel = new() { Text = "报警字节偏移", AutoSize = true };
    private readonly NumericUpDown _modbusAlarmOffset = new() { Minimum = 0, Maximum = 65535, Value = 200 };

    private readonly Label _hint = new()
    {
        Text = "「设备 IP 覆盖」留空表示用数据库 userid 字段里的地址",
        AutoSize = true,
    };

    // 卡片 3 控件
    private readonly Label _delayLabel = new() { Text = "动作延时 (ms)", AutoSize = true };
    private readonly NumericUpDown _delay = new() { Minimum = 0, Maximum = 600_000, Value = 3000 };
    private readonly Label _jitterLabel = new() { Text = "抖动 (ms)", AutoSize = true };
    private readonly NumericUpDown _jitter = new() { Minimum = 0, Maximum = 60_000, Value = 200 };
    private readonly Label _travelLabel = new() { Text = "行走延时 (ms)", AutoSize = true };
    private readonly NumericUpDown _travel = new() { Minimum = 0, Maximum = 600_000, Value = 1000 };
    private readonly CheckBox _interaction = new() { Text = "启用设备交互（等待输送机交接）", AutoSize = true };

    private readonly System.Windows.Forms.Timer _previewDebounce = new() { Interval = 260 };

    private bool IsSrm => _kind.SelectedIndex == 1;
    private string SourceTable => IsSrm ? "wcs_equipmentinfo" : "wcs_opcitem";

    private bool _layingOut;
    private bool _updatingControls;
    private bool _previousSrm = true;
    private string _previousTransport = string.Empty;
    private bool _splitInitialized;
    private bool _autoDetectKindOnNextPreview;
    private bool _isGenerating;
    private int _previewGeneration;
    private PreviewStateKind _previewState = PreviewStateKind.Idle;
    private CancellationTokenSource? _generateCts;

    private enum PreviewStateKind
    {
        Idle,
        Running,
        Ok,
        Warning,
        Error,
    }

    public ConfigImportView()
    {
        Dock = DockStyle.Fill;
        Padding = new Padding(12);
        Font = UiTheme.UiFont;

        _kind.Items.AddRange(["输送机", "堆垛机"]);
        _kind.SelectedIndex = 0;
        _payload.Items.AddRange(["26 字节（负载偏移 2）", "23 字节（负载偏移 0）"]);
        _payload.SelectedIndex = 0;
        _valueUnit.Items.AddRange(["字节（默认）", "寄存器"]);
        _valueUnit.SelectedIndex = ValueUnitByteIndex;

        _csvPath.PlaceholderText = "选择 wcs_opcitem 或 wcs_equipmentinfo 导出的 .xlsx / .csv 文件";
        _outputPath.PlaceholderText = "生成的模拟器 JSON 配置文件路径";
        _ipOverride.PlaceholderText = "留空使用导出表地址";

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.None;
        _log.WordWrap = false;
        _log.Font = UiTheme.MonoFont;
        _log.Dock = DockStyle.Fill;
        _log.Visible = false;

        _browseCsv.Click += OnBrowseCsvClick;
        _browseOutput.Click += OnBrowseOutputClick;
        _refreshPreview.Click += (_, _) => TriggerPreviewNow();
        _generate.Click += OnGenerateClick;
        _clearLog.Click += (_, _) =>
        {
            _log.Clear();
            _log.ScrollBars = ScrollBars.None;
            _log.Visible = false;
            _logEmptyLabel.Visible = true;
        };

        _kind.SelectedIndexChanged += (_, _) =>
        {
            UpdateDeviceKind();
            SchedulePreview();
        };
        _transport.SelectedIndexChanged += (_, _) =>
        {
            UpdateDeviceKind();
            SchedulePreview();
        };
        _loopback.CheckedChanged += (_, _) =>
        {
            UpdateDeviceKind();
            SchedulePreview();
        };
        _protocolType.DropDown += (_, _) => RefreshProtocolChoices();
        _protocolType.SelectedIndexChanged += (_, _) => SchedulePreview();
        _csvPath.TextChanged += (_, _) => SchedulePreview();
        _ipOverride.TextChanged += (_, _) => SchedulePreview();
        _loopbackStart.TextChanged += (_, _) => SchedulePreview();
        _port.ValueChanged += (_, _) => SchedulePreview();
        _valueUnit.SelectedIndexChanged += (_, _) => SchedulePreview();
        _commandDb.TextChanged += (_, _) => SchedulePreview();
        _statusDb.TextChanged += (_, _) => SchedulePreview();
        _alarmDb.ValueChanged += (_, _) => SchedulePreview();
        _payload.SelectedIndexChanged += (_, _) => SchedulePreview();
        _statusLength.ValueChanged += (_, _) => SchedulePreview();
        _alarmLength.ValueChanged += (_, _) => SchedulePreview();
        _readDb.ValueChanged += (_, _) => SchedulePreview();
        _writeDb.ValueChanged += (_, _) => SchedulePreview();
        _readDbOffset.ValueChanged += (_, _) => SchedulePreview();
        _writeDbOffset.ValueChanged += (_, _) => SchedulePreview();
        _modbusCmdOffset.ValueChanged += (_, _) => SchedulePreview();
        _modbusStatusOffset.ValueChanged += (_, _) => SchedulePreview();
        _modbusAlarmOffset.ValueChanged += (_, _) => SchedulePreview();
        _embedProtocol.CheckedChanged += (_, _) => SchedulePreview();

        _previewDebounce.Tick += (_, _) =>
        {
            _previewDebounce.Stop();
            TriggerPreviewNow();
        };

        _sourceBody.Controls.AddRange(
        [
            _sourceTitle,
            _kindLabel, _kind, _transportLabel, _transport, _loopback,
            _csvLabel, _csvPath, _browseCsv,
            _outputLabel, _outputPath, _browseOutput,
        ]);
        _sourceCard.Controls.Add(_sourceBody);

        _commBody.Controls.AddRange(
        [
            _commTitle,
            _ipLabel, _ipOverride, _loopbackStartLabel, _loopbackStart,
            _portLabel, _port, _protocolTypeLabel, _protocolType, _embedProtocol,
            _unitLabel, _valueUnit,
            _commandDbLabel, _commandDb, _statusDbLabel, _statusDb, _alarmDbLabel, _alarmDb,
            _payloadLabel, _payload, _statusLengthLabel, _statusLength, _alarmLengthLabel, _alarmLength,
            _readDbLabel, _readDb, _writeDbLabel, _writeDb, _readDbOffsetLabel, _readDbOffset, _writeDbOffsetLabel, _writeDbOffset,
            _modbusCmdOffsetLabel, _modbusCmdOffset, _modbusStatusOffsetLabel, _modbusStatusOffset, _modbusAlarmOffsetLabel, _modbusAlarmOffset,
            _hint,
        ]);
        _commCard.Controls.Add(_commBody);

        _timingBody.Controls.AddRange(
        [
            _timingTitle,
            _delayLabel, _delay, _jitterLabel, _jitter, _travelLabel, _travel, _interaction,
        ]);
        _timingCard.Controls.Add(_timingBody);

        _previewBody.Controls.AddRange(
        [
            _previewTitle, _previewBadge, _previewSummary, _refreshPreview, _generate,
        ]);
        _previewCard.Controls.Add(_previewBody);

        _cardsCanvas.Controls.AddRange([_sourceCard, _commCard, _timingCard, _previewCard]);
        _topScrollHost.Controls.Add(_cardsCanvas);
        _topScrollHost.Resize += (_, _) => LayoutCards();

        var logHeader = new Panel { Dock = DockStyle.Top, Height = 28, Padding = new Padding(2, 0, 2, 4) };
        _logTitle.Dock = DockStyle.Left;
        _clearLog.Dock = DockStyle.Right;
        logHeader.Controls.Add(_logTitle);
        logHeader.Controls.Add(_clearLog);

        _logCard.Controls.Add(_log);
        _logCard.Controls.Add(_logEmptyLabel);
        _logSection.Controls.Add(_logCard);
        _logSection.Controls.Add(logHeader);

        _split.Panel1.Controls.Add(_topScrollHost);
        _split.Panel2.Controls.Add(_logSection);

        Controls.Add(_split);
        UpdateDeviceKind();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _previewDebounce.Stop();
            _previewDebounce.Dispose();
            _generateCts?.Cancel();
            _generateCts?.Dispose();
            _generateCts = null;
        }

        base.Dispose(disposing);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_split, 260, 110, ratio: 0.72, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }

        LayoutCards();
    }

    /// <summary>生成成功后触发，参数是生成的配置文件路径。</summary>
    public event EventHandler<string>? ConfigGenerated;

    /// <summary>最近一次配置生成时附带产出的数据库 PLC IP 更新 SQL 路径；未生成时为 <see langword="null"/>。</summary>
    public string? LastGeneratedSqlPath { get; private set; }

    /// <summary>启动或拖拽时回填路径；<paramref name="autoDetectDeviceKind"/> 为真时在后台异步预检阶段自动匹配设备类型。</summary>
    public void PrefillPaths(string csvPath, string outputPath, bool autoDetectDeviceKind = false)
    {
        _autoDetectKindOnNextPreview = autoDetectDeviceKind;
        _csvPath.Text = csvPath;
        _outputPath.Text = outputPath;
    }

    /// <summary>读回当前填的路径，供退出/生成后记录到设置里。</summary>
    public (string Csv, string Output) ReadPaths() => (_csvPath.Text, _outputPath.Text);

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.SectionTitle(_sourceTitle);
        UiTheme.SectionTitle(_commTitle);
        UiTheme.SectionTitle(_timingTitle);
        UiTheme.SectionTitle(_previewTitle);
        UiTheme.SectionTitle(_logTitle);
        UiTheme.MutedLabel(_hint);
        UiTheme.MutedLabel(_logEmptyLabel);
        _logEmptyLabel.BackColor = UiTheme.Colors.Surface;
        UiTheme.AccentButton(_generate);
        ApplyPreviewBadgeStyle();
        _log.BorderStyle = BorderStyle.None;
    }

    /// <summary>立即触发一次异步轻量预检（不阻塞 UI 线程）。</summary>
    public void TriggerPreviewNow()
    {
        if (_isGenerating)
        {
            return;
        }

        _previewDebounce.Stop();

        string csvPath = _csvPath.Text.Trim();
        if (csvPath.Length == 0)
        {
            SetPreviewDisplay(
                PreviewStateKind.Idle,
                "未选择文件",
                "选择 .csv / .xlsx 导出表后自动预检总行数、预计设备/站台数、跳过原因与网卡绑定状态。");
            return;
        }

        if (!File.Exists(csvPath))
        {
            SetPreviewDisplay(PreviewStateKind.Error, "文件不存在", $"找不到文件：{Path.GetFullPath(csvPath)}");
            return;
        }

        if (!TryBuildImportOptions(csvPath, _outputPath.Text.Trim(), out ImportOptions options, out string optionError))
        {
            SetPreviewDisplay(PreviewStateKind.Error, "参数有误", optionError);
            return;
        }

        int generation = Interlocked.Increment(ref _previewGeneration);
        bool allowAutoDetect = _autoDetectKindOnNextPreview;
        _autoDetectKindOnNextPreview = false;
        SetPreviewDisplay(PreviewStateKind.Running, "预检中…", $"正在读取并校验 {Path.GetFileName(csvPath)} …");

        _ = Task.Run(() => ImportPreviewAnalyzer.AnalyzeFile(csvPath, options))
            .ContinueWith(task =>
            {
                if (IsDisposed || !IsHandleCreated || generation != Volatile.Read(ref _previewGeneration))
                {
                    return;
                }

                ImportPreviewResult result = task.IsFaulted
                    ? new ImportPreviewResult(false, 0, 0, 0, 0, [], [], [], [], [task.Exception?.GetBaseException().Message ?? "预检失败"])
                    : task.Result;

                try
                {
                    BeginInvoke(() =>
                    {
                        if (IsDisposed || Disposing || _isGenerating || generation != Volatile.Read(ref _previewGeneration))
                        {
                            return;
                        }

                        if (allowAutoDetect
                            && result.SuggestedDeviceKind is { } suggested
                            && ((suggested == ImportDeviceKind.Srm) != IsSrm))
                        {
                            _kind.SelectedIndex = suggested == ImportDeviceKind.Srm ? 1 : 0;
                            if (string.IsNullOrWhiteSpace(_outputPath.Text))
                            {
                                _outputPath.Text = DefaultOutputPath();
                            }

                            TriggerPreviewNow();
                            return;
                        }

                        RenderPreviewResult(result);
                    });
                }
                catch (InvalidOperationException)
                {
                    // 控件销毁中。
                }
            }, TaskScheduler.Default);
    }

    private void SchedulePreview()
    {
        if (_updatingControls || _isGenerating)
        {
            return;
        }

        _previewDebounce.Stop();
        if (string.IsNullOrWhiteSpace(_csvPath.Text))
        {
            SetPreviewDisplay(
                PreviewStateKind.Idle,
                "未选择文件",
                "选择 .csv / .xlsx 导出表后自动预检总行数、预计设备/站台数、跳过原因与网卡绑定状态。");
            return;
        }

        _previewDebounce.Start();
    }

    private void RenderPreviewResult(ImportPreviewResult result)
    {
        var lines = new List<string>();

        if (!result.Succeeded)
        {
            if (result.TotalRows > 0)
            {
                lines.Add($"读取总行数：{result.TotalRows} 行");
            }

            foreach (string err in result.Errors.Take(4))
            {
                lines.Add($"· 错误：{err}");
            }

            if (result.SuggestedDeviceKind is { } suggested
                && ((suggested == ImportDeviceKind.Srm) != IsSrm))
            {
                string kindName = suggested == ImportDeviceKind.Srm ? "堆垛机" : "输送机";
                lines.Add($"· 提示：表头特征更像「{kindName}」导出表，请在卡片 1 切换设备类型。");
            }

            SetPreviewDisplay(PreviewStateKind.Error, "预检未通过", string.Join(Environment.NewLine, lines));
            return;
        }

        string entitySummary = IsSrm
            ? $"预计生成 {result.DeviceCount} 台堆垛机"
            : $"预计生成 {result.DeviceCount} 台设备 / {result.StationCount} 个站台";
        lines.Add($"总行数 {result.TotalRows} · {entitySummary} · 跳过 {result.SkippedRowCount} 行");

        if (result.SkippedReasons.Count > 0)
        {
            string skipSummary = string.Join("；", result.SkippedReasons.Take(3));
            if (result.SkippedReasons.Count > 3)
            {
                skipSummary += $" 等 {result.SkippedReasons.Count} 项";
            }

            lines.Add($"跳过明细：{skipSummary}");
        }

        if (result.UnbindableAddresses.Count > 0)
        {
            string ips = string.Join("、", result.UnbindableAddresses.Select(static u => u.Ip));
            lines.Add($"网卡提醒：以下 IP 本机无法直接绑定（{ips}），生成时可一键替换为 127.0.0.x 回环地址。");
        }

        foreach (string warning in result.Warnings
            .Where(static w => !w.StartsWith("检测到 ", StringComparison.Ordinal))
            .Take(2))
        {
            lines.Add($"提醒：{warning}");
        }

        if (result.HasWarnings)
        {
            SetPreviewDisplay(PreviewStateKind.Warning, "预检通过（含提醒）", string.Join(Environment.NewLine, lines));
        }
        else
        {
            SetPreviewDisplay(PreviewStateKind.Ok, "预检通过", string.Join(Environment.NewLine, lines));
        }
    }

    private void SetPreviewDisplay(PreviewStateKind state, string badgeText, string summaryText)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _previewState = state;
        _previewBadge.Text = badgeText;
        _previewSummary.Text = summaryText;
        _generate.Enabled = !_isGenerating && state != PreviewStateKind.Error;
        ApplyPreviewBadgeStyle();
        LayoutCards();
    }

    private void ApplyPreviewBadgeStyle()
    {
        (Color back, Color fore) = _previewState switch
        {
            PreviewStateKind.Ok => (UiTheme.Colors.Ready.Back, UiTheme.Colors.Ready.Fore),
            PreviewStateKind.Warning => (UiTheme.Colors.Warning.Back, UiTheme.Colors.Warning.Fore),
            PreviewStateKind.Error => (UiTheme.Colors.Error.Back, UiTheme.Colors.Error.Fore),
            PreviewStateKind.Running => (UiTheme.Colors.Active.Back, UiTheme.Colors.Active.Fore),
            _ => (UiTheme.Colors.Panel, UiTheme.Colors.Muted),
        };

        _previewBadge.BackColor = back;
        _previewBadge.ForeColor = fore;
        _previewSummary.ForeColor = _previewState == PreviewStateKind.Error
            ? UiTheme.Colors.Error.Fore
            : (_previewState == PreviewStateKind.Idle ? UiTheme.Colors.Muted : UiTheme.Colors.Text);
    }

    private void RefreshProtocolChoices()
    {
        string? previous = _protocolType.SelectedItem?.ToString();
        ProtocolDeviceKind kind = IsSrm ? ProtocolDeviceKind.Srm : ProtocolDeviceKind.Conveyor;
        IReadOnlyList<ProtocolDefinition> protocols = ProtocolCatalog.ListAll(kind);

        _protocolType.Items.Clear();
        foreach (ProtocolDefinition p in protocols)
        {
            _protocolType.Items.Add(p.Name);
        }

        if (previous is not null && _protocolType.Items.Contains(previous))
        {
            _protocolType.SelectedItem = previous;
        }
        else if (_protocolType.Items.Count > 0)
        {
            _protocolType.SelectedIndex = 0;
        }
    }

    private void UpdateDeviceKind()
    {
        if (_updatingControls)
        {
            return;
        }

        _updatingControls = true;
        try
        {
            if (IsSrm != _previousSrm)
            {
                _transport.Items.Clear();
                if (IsSrm)
                {
                    _transport.Items.AddRange(["S7", "Socket", "Modbus"]);
                }
                else
                {
                    _transport.Items.AddRange(["S7", "Modbus"]);
                }

                _transport.SelectedIndex = 0;
                RefreshProtocolChoices();
            }

            string transport = _transport.SelectedItem?.ToString() ?? "S7";
            bool srmS7 = IsSrm && transport == "S7";
            bool srmModbus = IsSrm && transport == "Modbus";
            bool conveyorS7 = !IsSrm && transport == "S7";

            _loopback.Visible = IsSrm;
            _travelLabel.Visible = _travel.Visible = IsSrm;
            _interaction.Visible = IsSrm;
            _transportLabel.Visible = _transport.Visible = true;
            _protocolTypeLabel.Visible = _protocolType.Visible = true;
            _embedProtocol.Visible = true;

            foreach (Control control in new Control[]
            {
                _commandDbLabel, _commandDb, _statusDbLabel, _statusDb, _alarmDbLabel, _alarmDb,
                _payloadLabel, _payload, _statusLengthLabel, _statusLength, _alarmLengthLabel, _alarmLength,
            })
            {
                control.Visible = srmS7;
            }

            foreach (Control control in new Control[]
            {
                _readDbLabel, _readDb, _writeDbLabel, _writeDb,
                _readDbOffsetLabel, _readDbOffset, _writeDbOffsetLabel, _writeDbOffset,
            })
            {
                control.Visible = conveyorS7;
            }

            foreach (Control control in new Control[]
            {
                _modbusCmdOffsetLabel, _modbusCmdOffset,
                _modbusStatusOffsetLabel, _modbusStatusOffset,
                _modbusAlarmOffsetLabel, _modbusAlarmOffset,
            })
            {
                control.Visible = srmModbus;
            }

            _unitLabel.Visible = _valueUnit.Visible = !IsSrm;
            _valueUnit.Enabled = !conveyorS7;
            if (conveyorS7)
            {
                _valueUnit.SelectedIndex = ValueUnitByteIndex;
            }

            _portLabel.Visible = _port.Visible = !IsSrm || srmS7 || srmModbus;
            _ipOverride.Enabled = !IsSrm || !_loopback.Checked;
            _ipLabel.Visible = _ipOverride.Visible = !IsSrm || !_loopback.Checked;
            _loopbackStartLabel.Visible = _loopbackStart.Visible = IsSrm && _loopback.Checked;

            if (IsSrm != _previousSrm || transport != _previousTransport)
            {
                _port.Value = (srmS7 || conveyorS7) ? 102 : 502;
            }

            _previousSrm = IsSrm;
            _previousTransport = transport;
            _hint.Text = IsSrm
                ? (srmS7
                    ? "导入 wcs_equipmentinfo；设备 IP 与指令/状态 DB 留空时默认从导入表读取，勾选回环 IP 可自动分配。"
                    : "导入 wcs_equipmentinfo；支持 Socket、S7 或 Modbus 传输，支持内置与自定义协议。")
                : (conveyorS7
                    ? "S7 输送机：导入表含四组/五组 DB 时自动按站台级映射（字节单位）；否则使用上方读/写 DB 配置。"
                    : "导入 wcs_opcitem；设备 IP 覆盖留空时使用 userid，支持 Modbus 或 S7 传输。");
        }
        finally
        {
            _updatingControls = false;
        }

        LayoutCards();
    }

    private void LayoutCards()
    {
        if (_layingOut)
        {
            return;
        }

        int scrollWidth = _topScrollHost.ClientSize.Width;
        if (scrollWidth <= 0)
        {
            return;
        }

        _layingOut = true;
        try
        {
            int cardWidth = Math.Max(680, scrollWidth - SystemInformation.VerticalScrollBarWidth - 6);
            int cardY = 0;
            const int cardGap = 8;

            // ---- 卡片 1：数据源与设备类型 ----
            int h1 = LayoutSourceCard(cardWidth);
            _sourceCard.SetBounds(0, cardY, cardWidth, h1);
            cardY += h1 + cardGap;

            // ---- 卡片 2：通信与地址映射 ----
            int h2 = LayoutCommCard(cardWidth);
            _commCard.SetBounds(0, cardY, cardWidth, h2);
            cardY += h2 + cardGap;

            // ---- 卡片 3：仿真时序参数 ----
            int h3 = LayoutTimingCard(cardWidth);
            _timingCard.SetBounds(0, cardY, cardWidth, h3);
            cardY += h3 + cardGap;

            // ---- 预检摘要与操作卡 ----
            int h4 = LayoutPreviewCard(cardWidth);
            _previewCard.SetBounds(0, cardY, cardWidth, h4);
            cardY += h4 + 4;

            _cardsCanvas.Size = new Size(cardWidth, cardY);
        }
        finally
        {
            _layingOut = false;
        }
    }

    private int LayoutSourceCard(int cardWidth)
    {
        int innerWidth = cardWidth - 4;
        int inputX = Pad + LabelWidth;
        int textWidth = Math.Max(180, innerWidth - inputX - BrowseWidth - (Gap * 2));
        int browseX = inputX + textWidth + Gap;
        int y = Pad;

        _sourceTitle.Location = new Point(Pad, y);
        y += SectionHeaderHeight;

        int x = Pad;
        MoveLabel(_kindLabel, ref x, y);
        _kind.SetBounds(x, y, 114, 24);
        x += 114 + 18;
        MoveLabel(_transportLabel, ref x, y);
        _transport.SetBounds(x, y, 108, 24);
        x += 108 + 18;
        if (_loopback.Visible)
        {
            _loopback.Location = new Point(x, y + 3);
        }

        y += RowHeight;
        PlacePathRow(_csvLabel, _csvPath, _browseCsv, y, inputX, textWidth, browseX);
        y += RowHeight;
        PlacePathRow(_outputLabel, _outputPath, _browseOutput, y, inputX, textWidth, browseX);
        y += RowHeight + 6;

        return y + 4;
    }

    private int LayoutCommCard(int cardWidth)
    {
        int innerWidth = cardWidth - 4;
        int y = Pad;

        _commTitle.Location = new Point(Pad, y);
        y += SectionHeaderHeight;

        int x = Pad;
        bool useLoopback = IsSrm && _loopback.Checked;
        MoveLabel(useLoopback ? _loopbackStartLabel : _ipLabel, ref x, y);
        (useLoopback ? _loopbackStart : _ipOverride).SetBounds(x, y, 150, 24);
        x += 150 + 16;

        if (_port.Visible)
        {
            MoveLabel(_portLabel, ref x, y);
            _port.SetBounds(x, y, 74, 24);
            x += 74 + 16;
        }

        MoveLabel(_protocolTypeLabel, ref x, y);
        _protocolType.SetBounds(x, y, 156, 24);
        x += 156 + 14;

        if (x + _embedProtocol.PreferredSize.Width + Pad <= innerWidth)
        {
            _embedProtocol.Location = new Point(x, y + 3);
            y += RowHeight;
        }
        else
        {
            y += RowHeight;
            _embedProtocol.Location = new Point(Pad, y + 3);
            y += RowHeight;
        }

        string transport = _transport.SelectedItem?.ToString() ?? string.Empty;

        if (!IsSrm)
        {
            x = Pad;
            if (transport == "S7")
            {
                MoveLabel(_readDbLabel, ref x, y);
                _readDb.SetBounds(x, y, 66, 24); x += 80;
                MoveLabel(_readDbOffsetLabel, ref x, y);
                _readDbOffset.SetBounds(x, y, 66, 24); x += 80;

                int writeRowMinWidth = _writeDbLabel.PreferredWidth + 8 + 80 + _writeDbOffsetLabel.PreferredWidth + 8 + 66 + Pad;
                if (x + writeRowMinWidth > innerWidth)
                {
                    y += RowHeight;
                    x = Pad;
                }

                MoveLabel(_writeDbLabel, ref x, y);
                _writeDb.SetBounds(x, y, 66, 24); x += 80;
                MoveLabel(_writeDbOffsetLabel, ref x, y);
                _writeDbOffset.SetBounds(x, y, 66, 24);
                y += RowHeight;
            }

            x = Pad;
            MoveLabel(_unitLabel, ref x, y);
            _valueUnit.SetBounds(x, y, 168, 24);
            y += RowHeight;
        }
        else if (transport == "S7")
        {
            x = Pad;
            MoveLabel(_commandDbLabel, ref x, y);
            _commandDb.SetBounds(x, y, 100, 24); x += 116;
            MoveLabel(_statusDbLabel, ref x, y);
            _statusDb.SetBounds(x, y, 100, 24); x += 116;
            MoveLabel(_alarmDbLabel, ref x, y);
            _alarmDb.SetBounds(x, y, 74, 24);
            y += RowHeight;

            x = Pad;
            MoveLabel(_payloadLabel, ref x, y);
            _payload.SetBounds(x, y, 196, 24); x += 212;
            MoveLabel(_statusLengthLabel, ref x, y);
            _statusLength.SetBounds(x, y, 72, 24); x += 88;
            MoveLabel(_alarmLengthLabel, ref x, y);
            _alarmLength.SetBounds(x, y, 72, 24);
            y += RowHeight;
        }
        else if (transport == "Modbus")
        {
            x = Pad;
            MoveLabel(_modbusCmdOffsetLabel, ref x, y);
            _modbusCmdOffset.SetBounds(x, y, 76, 24); x += 92;
            MoveLabel(_modbusStatusOffsetLabel, ref x, y);
            _modbusStatusOffset.SetBounds(x, y, 76, 24); x += 92;
            MoveLabel(_modbusAlarmOffsetLabel, ref x, y);
            _modbusAlarmOffset.SetBounds(x, y, 76, 24);
            y += RowHeight;
        }

        _hint.Location = new Point(Pad, y + 2);
        _hint.MaximumSize = new Size(Math.Max(180, innerWidth - Pad * 2), 0);
        y += Math.Max(22, _hint.PreferredHeight + 8);

        return y + 6;
    }

    private int LayoutTimingCard(int cardWidth)
    {
        int innerWidth = cardWidth - 4;
        int y = Pad;

        _timingTitle.Location = new Point(Pad, y);
        y += SectionHeaderHeight;

        int x = Pad;
        MoveLabel(_delayLabel, ref x, y);
        _delay.SetBounds(x, y, 86, 24);
        x += 86 + 18;

        MoveLabel(_jitterLabel, ref x, y);
        _jitter.SetBounds(x, y, 76, 24);
        x += 76 + 18;

        if (IsSrm)
        {
            MoveLabel(_travelLabel, ref x, y);
            _travel.SetBounds(x, y, 86, 24);
            x += 86 + 18;

            if (x + _interaction.PreferredSize.Width + Pad <= innerWidth)
            {
                _interaction.Location = new Point(x, y + 3);
                y += RowHeight;
            }
            else
            {
                y += RowHeight;
                _interaction.Location = new Point(Pad, y + 3);
                y += RowHeight;
            }
        }
        else
        {
            y += RowHeight;
        }

        return y + 8;
    }

    private int LayoutPreviewCard(int cardWidth)
    {
        int innerWidth = cardWidth - 4;
        int y = Pad;

        _previewTitle.Location = new Point(Pad, y + 3);
        _previewBadge.Location = new Point(Pad + _previewTitle.PreferredWidth + 10, y + 1);

        int genWidth = 108;
        int refreshWidth = 86;
        _generate.SetBounds(innerWidth - Pad - genWidth, y - 2, genWidth, 28);
        _refreshPreview.SetBounds(_generate.Left - Gap - refreshWidth, y - 2, refreshWidth, 28);

        y += 30;
        _previewSummary.Location = new Point(Pad, y);
        _previewSummary.MaximumSize = new Size(Math.Max(200, innerWidth - Pad * 2), 0);
        y += Math.Max(24, _previewSummary.PreferredHeight + 10);

        return y + 6;
    }

    private static void PlacePathRow(
        Label label, Control input, Control button, int y, int inputX, int textWidth, int browseX)
    {
        label.Location = new Point(Pad, y + 4);
        input.SetBounds(inputX, y, textWidth, 24);
        button.SetBounds(browseX, y, BrowseWidth, 24);
    }

    private static void MoveLabel(Label label, ref int x, int y)
    {
        label.Location = new Point(x, y + 4);
        x += label.PreferredWidth + 8;
    }

    private void OnBrowseCsvClick(object? sender, EventArgs e)
    {
        using OpenFileDialog dialog = FileDialogs.Open(
            $"选择 {SourceTable} 的导出（.xlsx 或 .csv）",
            "点位表 (*.xlsx;*.csv)|*.xlsx;*.csv|Excel 工作簿 (*.xlsx)|*.xlsx|CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*");

        if (!string.IsNullOrWhiteSpace(_csvPath.Text) && File.Exists(_csvPath.Text))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(_csvPath.Text));
            dialog.FileName = Path.GetFileName(_csvPath.Text);
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _autoDetectKindOnNextPreview = true;
            _csvPath.Text = dialog.FileName;

            if (string.IsNullOrWhiteSpace(_outputPath.Text))
            {
                _outputPath.Text = DefaultOutputPath();
            }

            TriggerPreviewNow();
        }
    }

    private void OnBrowseOutputClick(object? sender, EventArgs e)
    {
        using SaveFileDialog dialog = FileDialogs.Save(
            "选择生成的配置文件保存位置",
            "配置文件 (*.json)|*.json|所有文件 (*.*)|*.*");

        string resolvedOutput = ConfigOutputPaths.ResolveOutputPath(
            _outputPath.Text,
            IsSrm,
            _transport.SelectedItem?.ToString());

        dialog.DefaultExt = "json";
        dialog.FileName = Path.GetFileName(resolvedOutput);

        string defaultDir = ConfigOutputPaths.DefaultConfigDirectory;
        string? directory = Path.GetDirectoryName(resolvedOutput);
        if (!string.IsNullOrEmpty(directory))
        {
            if (string.Equals(
                    directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    defaultDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Directory.CreateDirectory(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 默认目录无法创建时交由对话框回退，实际写入阶段会明确报错。
                }
            }

            if (Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _outputPath.Text = dialog.FileName;
        }
    }

    private bool TryBuildImportOptions(
        string csvPath,
        string outputPath,
        out ImportOptions options,
        out string error)
    {
        options = null!;
        error = string.Empty;

        if (!TryParseOptionalDb(_commandDb.Text, "指令 DB", out int? commandDbOverride, out error)
            || !TryParseOptionalDb(_statusDb.Text, "状态 DB", out int? statusDbOverride, out error))
        {
            return false;
        }

        string transport = _transport.SelectedItem?.ToString() ?? "S7";
        string selectedProtocol = _protocolType.SelectedItem?.ToString() ?? (IsSrm ? "SRM" : "NTI");

        options = new ImportOptions
        {
            InputPath = csvPath,
            OutputPath = outputPath,
            IpOverride = string.IsNullOrWhiteSpace(_ipOverride.Text) ? null : _ipOverride.Text.Trim(),
            Port = (int)_port.Value,
            ProtocolType = IsSrm ? "NTI" : selectedProtocol,
            SrmProtocolType = IsSrm ? selectedProtocol : "SRM",
            ConveyorTransport = IsSrm ? "Modbus" : transport,
            SrmTransport = IsSrm ? transport : "Socket",
            EmbedCustomProtocol = _embedProtocol.Checked,
            ActionDelayMs = (int)_delay.Value,
            JitterMs = (int)_jitter.Value,
            ValueIsRegister = _valueUnit.SelectedIndex == ValueUnitRegisterIndex,
            DeviceKind = IsSrm ? ImportDeviceKind.Srm : ImportDeviceKind.Conveyor,
            UseLoopbackIps = IsSrm && _loopback.Checked,
            LoopbackStartIp = _loopbackStart.Text.Trim(),
            TravelDelayMs = (int)_travel.Value,
            EnableDeviceInteraction = IsSrm && _interaction.Checked,
            SrmCommandDbOverride = commandDbOverride,
            SrmStatusDbOverride = statusDbOverride,
            S7 = new()
            {
                Port = (int)_port.Value,
                CommandPayloadOffset = _payload.SelectedIndex == 0 ? 2 : 0,
                Command = new() { DbNumber = commandDbOverride ?? 60 },
                Status = new() { DbNumber = statusDbOverride ?? 61 },
                Alarm = new() { DbNumber = (int)_alarmDb.Value },
                StatusLength = (int)_statusLength.Value,
                AlarmLength = (int)_alarmLength.Value,
            },
            S7Conveyor = new()
            {
                Port = (int)_port.Value,
                ReadDbNumber = (int)_readDb.Value,
                ReadDbByteOffset = (int)_readDbOffset.Value,
                WriteDbNumber = _writeDb.Value == 0 ? null : (int)_writeDb.Value,
                WriteDbByteOffset = (int)_writeDbOffset.Value,
            },
            ModbusSrm = new()
            {
                CommandByteOffset = (int)_modbusCmdOffset.Value,
                StatusByteOffset = (int)_modbusStatusOffset.Value,
                AlarmByteOffset = (int)_modbusAlarmOffset.Value,
            },
        };

        if (options.UseLoopbackIps)
        {
            options.IpOverride = null;
        }

        return true;
    }

    private async void OnGenerateClick(object? sender, EventArgs e)
    {
        if (_isGenerating || IsDisposed || Disposing)
        {
            return;
        }

        string csvPath = _csvPath.Text.Trim();

        if (csvPath.Length == 0)
        {
            Log($"请先选择 {SourceTable} 的导出文件（.xlsx 或 .csv）。");
            return;
        }

        if (!File.Exists(csvPath))
        {
            Log($"找不到文件：{Path.GetFullPath(csvPath)}");
            return;
        }

        string rawOutputPath = _outputPath.Text.Trim();
        string outputPath = ConfigOutputPaths.ResolveOutputPath(
            rawOutputPath,
            IsSrm,
            _transport.SelectedItem?.ToString());
        if (!string.Equals(rawOutputPath, outputPath, StringComparison.Ordinal))
        {
            _outputPath.Text = outputPath;
        }

        if (string.Equals(Path.GetFullPath(csvPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
        {
            Log("输出路径不能和输入文件相同，会覆盖掉原始导出数据。");
            return;
        }

        if (!TryBuildImportOptions(csvPath, outputPath, out ImportOptions options, out string optionError))
        {
            Log(optionError);
            return;
        }

        _isGenerating = true;
        _previewDebounce.Stop();
        Interlocked.Increment(ref _previewGeneration);
        _generate.Enabled = false;
        _refreshPreview.Enabled = false;
        SetInputsEnabled(false);
        LastGeneratedSqlPath = null;
        SetPreviewDisplay(PreviewStateKind.Running, "生成中…", $"正在后台解析 {Path.GetFileName(csvPath)} 并构建配置…");
        Log($"读取 {Path.GetFullPath(csvPath)} …");

        _generateCts?.Cancel();
        _generateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _generateCts = cts;
        CancellationToken ct = cts.Token;

        try
        {
            string fullOutputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
            var buildResult = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                ImportTable loadedTable = ImportTable.Load(csvPath);
                ct.ThrowIfCancellationRequested();
                SimulatorConfig built = ConfigBuilder.Build(
                    loadedTable,
                    options,
                    out List<string> buildNotes,
                    out IReadOnlyList<PlcIpRewriteEntry> buildInitialRewrites);
                ct.ThrowIfCancellationRequested();
                ConfigLoadResult initialValidation = ConfigLoader.Validate(built, fullOutputDir);
                return (loadedTable.Rows.Count, built, buildNotes, buildInitialRewrites, initialValidation);
            }, ct).ConfigureAwait(true);

            if (IsDisposed || Disposing || ct.IsCancellationRequested)
            {
                return;
            }

            Log($"已读取 {buildResult.Count} 行。");
            SimulatorConfig config = buildResult.built;
            List<string> notes = buildResult.buildNotes;
            IReadOnlyList<PlcIpRewriteEntry> initialIpRewrites = buildResult.buildInitialRewrites;
            ConfigLoadResult validation = buildResult.initialValidation;

            if (!validation.IsValid)
            {
                throw new InvalidDataException(string.Join("；", validation.Errors));
            }

            IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(config);
            IReadOnlyList<DeviceIpSnapshot> beforeLoopbackSnapshots = PlcIpUpdateSqlGenerator.CaptureDeviceIps(config);
            IReadOnlyList<LoopbackRewriteInfo> loopbackRewrites = [];
            if (unbindable.Count > 0)
            {
                string prompt =
                    LocalNetworkChecker.FormatUnbindableWarning(unbindable)
                    + "\n\n是否自动将这些地址改为本机回环 IP（127.0.0.1、127.0.0.2 …）后再保存配置？\n"
                    + "· 是：自动改为独立回环 IP 并保存，同时生成修改数据库 PLC IP 的 SQL\n"
                    + "· 否：保留原 IP 直接保存\n"
                    + "· 取消：取消本次生成";

                DialogResult choice = MessageBox.Show(
                    this,
                    prompt,
                    "检测到本机网卡无法绑定的 IP",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Warning);

                if (IsDisposed || Disposing)
                {
                    return;
                }

                if (choice == DialogResult.Cancel)
                {
                    Log("已取消生成配置。");
                    SetPreviewDisplay(PreviewStateKind.Idle, "已取消", "用户已取消本次配置生成，可修改参数后重新点击「生成配置」。");
                    return;
                }

                if (choice == DialogResult.Yes)
                {
                    loopbackRewrites = LocalNetworkChecker.ReplaceUnbindableWithLoopback(config);
                    validation = ConfigLoader.Validate(config, fullOutputDir);
                    if (!validation.IsValid)
                    {
                        throw new InvalidDataException(string.Join("；", validation.Errors));
                    }

                    unbindable = LocalNetworkChecker.FindUnbindableAddresses(config);
                }
            }

            string json = JsonSerializer.Serialize(config, ConfigLoader.SerializerOptions);

            // 不带 BOM：ConfigLoader 能读，但别的 JSON 工具对 BOM 支持不一。
            Directory.CreateDirectory(fullOutputDir);
            File.WriteAllText(outputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            IReadOnlyList<PlcIpRewriteEntry> finalIpRewrites = PlcIpUpdateSqlGenerator.BuildFinalEntries(
                initialIpRewrites,
                beforeLoopbackSnapshots,
                config,
                loopbackRewrites);

            PlcIpUpdateSqlResult sqlResult = PlcIpUpdateSqlGenerator.Generate(
                options.DeviceKind,
                finalIpRewrites,
                sourceFileName: Path.GetFileName(csvPath),
                configFileName: Path.GetFileName(outputPath));

            if (sqlResult.HasChanges)
            {
                string sqlPath = PlcIpUpdateSqlGenerator.GetDefaultSqlOutputPath(outputPath);
                File.WriteAllText(sqlPath, sqlResult.SqlContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                LastGeneratedSqlPath = sqlPath;
            }

            foreach (string note in notes)
            {
                Log("  " + note);
            }

            if (finalIpRewrites.Count > 0)
            {
                Log("");
                Log("已自动将设备 IP 替换为本机回环地址（WCS 连接 IP 也需同步修改）：");
                foreach (PlcIpRewriteEntry rewrite in finalIpRewrites)
                {
                    string devices = rewrite.DeviceIds.Count > 0 ? $"（{string.Join("、", rewrite.DeviceIds)}）" : string.Empty;
                    Log($"  {rewrite.OriginalIp} -> {rewrite.NewIp}{devices}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(options.IpOverride))
            {
                Log("");
                Log("已使用手动 IP 覆盖，未触发回环 IP 变更，不生成数据库 PLC IP 更新 SQL。");
            }

            Log("");
            Log($"已生成 {Path.GetFullPath(outputPath)}");
            if (!string.IsNullOrEmpty(LastGeneratedSqlPath))
            {
                Log($"已生成数据库 PLC IP 修改 SQL：{Path.GetFullPath(LastGeneratedSqlPath)}");
            }
            if (!IsSrm)
            {
                Log($"value/signaltype 单位：{(options.ConveyorTransport != "S7" && options.ValueIsRegister ? "寄存器（字节偏移 = value × 2）" : "字节")}");
            }

            foreach (DeviceConfig device in config.Devices)
            {
                if (device.Srm is not null)
                {
                    Log($"  {device.Id}  {device.Ip}  {device.Protocol}  货叉 {device.Srm.ForkCount} 个  动作点 {device.Srm.StationPoints.Count} 个");
                    continue;
                }

                int maxEnd = device.Stations.Count == 0
                    ? 0
                    : device.Stations.Max(static s => s.ByteOffset + s.LengthBytes);

                Log(
                    $"  {device.Id}  IP {device.Ip}  站台 {device.Stations.Count} 个  "
                    + $"块 [0, {device.Blocks[0].LengthBytes}) 字节（站台最大到 {maxEnd}）");
            }

            if (unbindable.Count > 0)
            {
                Log("");
                foreach (string line in LocalNetworkChecker.FormatUnbindableWarning(unbindable).Split('\n'))
                {
                    Log($"[警告] {line}");
                }
                SetPreviewDisplay(PreviewStateKind.Warning, "已生成（含警告）", $"已生成 {Path.GetFileName(outputPath)}，存在本机不可绑定 IP 提醒。");
            }
            else
            {
                SetPreviewDisplay(PreviewStateKind.Ok, "生成完成", $"已成功生成 {Path.GetFileName(outputPath)}。");
            }

            Log("");
            ConfigGenerated?.Invoke(this, outputPath);
        }
        catch (OperationCanceledException)
        {
            // 控件销毁或取消时静默退出。
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                Log($"生成失败：{ex.Message}");
                SetPreviewDisplay(PreviewStateKind.Error, "生成失败", ex.Message);
            }
        }
        finally
        {
            _isGenerating = false;
            if (ReferenceEquals(_generateCts, cts))
            {
                _generateCts = null;
            }
            cts.Dispose();

            if (!IsDisposed && !Disposing)
            {
                SetInputsEnabled(true);
                _refreshPreview.Enabled = true;
                _generate.Enabled = _previewState != PreviewStateKind.Error;
            }
        }
    }

    private void SetInputsEnabled(bool enabled)
    {
        _sourceBody.Enabled = enabled;
        _commBody.Enabled = enabled;
        _timingBody.Enabled = enabled;
    }

    private static bool TryParseOptionalDb(string raw, string fieldName, out int? value, out string error)
    {
        value = null;
        error = string.Empty;
        string text = raw.Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (!int.TryParse(text, out int parsed) || parsed < 1 || parsed > 65535)
        {
            error = $"{fieldName} 必须是 1～65535 之间的整数，或留空以从导入文件读取。";
            return false;
        }

        value = parsed;
        return true;
    }

    private void Log(string message)
    {
        if (!_log.Visible)
        {
            _logEmptyLabel.Visible = false;
            _log.ScrollBars = ScrollBars.Both;
            _log.Visible = true;
        }

        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private string DefaultOutputPath() => ConfigOutputPaths.GetDefaultOutputPath(
        IsSrm,
        _transport.SelectedItem?.ToString());
}
