using System.Text;
using System.Text.Json;
using PlcSimulator.App.Shared;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Import;

namespace PlcSimulator.App.Views;

/// <summary>
/// 「配置生成」页：按设备类型将输送机点位表或堆垛机设备表导出生成模拟器配置。
/// <para>
/// 与命令行工具 <c>PlcSimulator.Import</c> 共用同一套解析与生成代码
/// （<see cref="ImportTable"/> + <see cref="ConfigBuilder"/>），只是把参数摆到界面上、
/// 把提示信息回显到页内的日志区，生成完还能一键切过去。
/// </para>
/// </summary>
internal sealed class ConfigImportView : UserControl
{
    private const int Pad = 14;
    private const int LabelWidth = 96;
    private const int BrowseWidth = 86;
    private const int Gap = 10;
    private const int RowHeight = 34;
    private const int ValueUnitByteIndex = 0;
    private const int ValueUnitRegisterIndex = 1;

    private readonly CardPanel _formCard = new() { Dock = DockStyle.Top, Padding = new Padding(2) };
    private readonly Panel _form = new() { Dock = DockStyle.Fill };
    private readonly Panel _logSection = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0) };
    private readonly Label _logTitle = new() { Text = "生成日志", AutoSize = true };
    private readonly Button _clearLog = new() { Text = "清空日志", Width = 80, Height = 26 };
    private readonly CardPanel _logCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly TextBox _log = new();
    private readonly Label _basicSectionLabel = new() { Text = "基础配置与文件", AutoSize = true };
    private readonly Label _paramsSectionLabel = new() { Text = "网络、协议与动作参数", AutoSize = true };
    private readonly Label _transportSectionLabel = new() { Text = "传输专属地址映射", AutoSize = true };
    private readonly Label _kindLabel = new() { Text = "设备类型", AutoSize = true };
    private readonly ComboBox _kind = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _transportLabel = new() { Text = "通讯方式", AutoSize = true };
    private readonly ComboBox _transport = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _loopback = new() { Text = "每台使用独立回环 IP", AutoSize = true, Checked = false };
    private readonly CheckBox _interaction = new() { Text = "启用设备交互（等待输送机交接）", AutoSize = true };
    private readonly Label _loopbackStartLabel = new() { Text = "起始回环 IP", AutoSize = true };
    private readonly TextBox _loopbackStart = new() { Text = "127.0.0.1" };
    private readonly Label _travelLabel = new() { Text = "行走延时 (ms)", AutoSize = true };
    private readonly NumericUpDown _travel = new() { Minimum = 0, Maximum = 600_000, Value = 1000 };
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
    private readonly NumericUpDown _readDb = new() { Minimum = 1, Maximum = 65535, Value = 1 };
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
    private readonly CheckBox _embedProtocol = new() { Text = "内嵌自定义协议到配置", AutoSize = true, Checked = true };

    private bool IsSrm => _kind.SelectedIndex == 1;
    private string SourceTable => IsSrm ? "wcs_equipmentinfo" : "wcs_opcitem";

    private readonly Label _csvLabel = new() { Text = "导出文件", AutoSize = true };
    private readonly TextBox _csvPath = new();
    private readonly Button _browseCsv = new() { Text = "浏览…" };

    private readonly Label _outputLabel = new() { Text = "输出配置", AutoSize = true };
    private readonly TextBox _outputPath = new();
    private readonly Button _browseOutput = new() { Text = "浏览…" };

    private readonly Label _ipLabel = new() { Text = "设备 IP 覆盖", AutoSize = true };
    private readonly TextBox _ipOverride = new();
    private readonly Label _portLabel = new() { Text = "端口", AutoSize = true };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 502 };
    private readonly Label _protocolTypeLabel = new() { Text = "对接协议", AutoSize = true };
    private readonly ComboBox _protocolType = new() { DropDownStyle = ComboBoxStyle.DropDownList };

    private readonly Label _delayLabel = new() { Text = "动作延时 (ms)", AutoSize = true };
    private readonly NumericUpDown _delay = new() { Minimum = 0, Maximum = 600_000, Value = 3000 };
    private readonly Label _jitterLabel = new() { Text = "抖动 (ms)", AutoSize = true };
    private readonly NumericUpDown _jitter = new() { Minimum = 0, Maximum = 60_000, Value = 200 };
    private readonly Label _unitLabel = new() { Text = "value 单位", AutoSize = true };
    private readonly ComboBox _valueUnit = new() { DropDownStyle = ComboBoxStyle.DropDownList };

    private readonly Label _hint = new()
    {
        Text = "「设备 IP 覆盖」留空表示用数据库 userid 字段里的地址",
        AutoSize = true,
    };

    private readonly Button _generate = new() { Text = "生成配置" };

    private bool _layingOut;
    private bool _updatingControls;
    private bool _previousSrm = true;
    private string _previousTransport = string.Empty;

    public ConfigImportView()
    {
        Dock = DockStyle.Fill;
        Padding = new Padding(12);
        Font = UiTheme.UiFont;
        _kind.Items.AddRange(["输送机", "堆垛机"]);
        _kind.SelectedIndex = 0;
        _payload.Items.AddRange(["26 字节（负载偏移 2）", "23 字节（负载偏移 0）"]);
        _payload.SelectedIndex = 0;
        _ipOverride.PlaceholderText = "留空使用导出表地址";

        _csvPath.PlaceholderText = "选择 wcs_opcitem 或 wcs_equipmentinfo 导出的 .xlsx / .csv 文件";
        _outputPath.PlaceholderText = "生成的模拟器 JSON 配置文件路径";
        _ipOverride.PlaceholderText = "留空使用导出表地址";

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Both;
        _log.WordWrap = false;
        _log.Font = UiTheme.MonoFont;
        _log.Dock = DockStyle.Fill;

        _valueUnit.Items.AddRange(["字节（默认）", "寄存器"]);
        _valueUnit.SelectedIndex = ValueUnitByteIndex;

        _browseCsv.Click += OnBrowseCsvClick;
        _browseOutput.Click += OnBrowseOutputClick;
        _generate.Click += OnGenerateClick;
        _clearLog.Click += (_, _) => _log.Clear();
        _kind.SelectedIndexChanged += (_, _) => UpdateDeviceKind();
        _transport.SelectedIndexChanged += (_, _) => UpdateDeviceKind();
        _loopback.CheckedChanged += (_, _) => UpdateDeviceKind();
        _protocolType.DropDown += (_, _) => RefreshProtocolChoices();

        foreach (Control control in new Control[]
        {
            _basicSectionLabel, _paramsSectionLabel, _transportSectionLabel,
            _kindLabel, _kind, _transportLabel, _transport, _loopback, _loopbackStartLabel, _loopbackStart, _travelLabel, _travel,
            _commandDbLabel, _commandDb, _statusDbLabel, _statusDb, _alarmDbLabel, _alarmDb,
            _payloadLabel, _payload, _statusLengthLabel, _statusLength, _alarmLengthLabel, _alarmLength,
            _readDbLabel, _readDb, _writeDbLabel, _writeDb, _readDbOffsetLabel, _readDbOffset, _writeDbOffsetLabel, _writeDbOffset,
            _modbusCmdOffsetLabel, _modbusCmdOffset, _modbusStatusOffsetLabel, _modbusStatusOffset, _modbusAlarmOffsetLabel, _modbusAlarmOffset,
            _csvLabel, _csvPath, _browseCsv,
            _outputLabel, _outputPath, _browseOutput,
            _ipLabel, _ipOverride, _portLabel, _port, _protocolTypeLabel, _protocolType, _embedProtocol,
            _delayLabel, _delay, _jitterLabel, _jitter, _unitLabel, _valueUnit,
            _hint, _generate, _interaction,
        })
        {
            _form.Controls.Add(control);
        }

        _formCard.Controls.Add(_form);

        var logHeader = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(2, 0, 2, 4) };
        _logTitle.Dock = DockStyle.Left;
        _clearLog.Dock = DockStyle.Right;
        logHeader.Controls.Add(_logTitle);
        logHeader.Controls.Add(_clearLog);

        _logCard.Controls.Add(_log);
        _logSection.Controls.Add(_logCard);
        _logSection.Controls.Add(logHeader);

        // Dock 布局按 z 序从后往前处理：先加 Fill 的日志区，再加 Dock=Top 的表单卡片。
        Controls.Add(_logSection);
        Controls.Add(_formCard);

        _form.Resize += (_, _) => LayoutForm();
        UpdateDeviceKind();
    }

    /// <summary>
    /// 除了表单区自己的 Resize，还跟着整个控件的布局走一遍：
    /// TabPage 里的控件在切换标签、窗口尺寸变化时不一定各自触发 Resize，
    /// 多挂一个布局事件能保证输入框与「浏览…」按钮始终贴着当前宽度排。
    /// </summary>
    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        LayoutForm();
    }

    /// <summary>生成成功后触发，参数是生成的配置文件路径。</summary>
    public event EventHandler<string>? ConfigGenerated;

    /// <summary>启动时把上次用过的路径填进来（之后由用户自己改，不被重新加载冲掉）。</summary>
    public void PrefillPaths(string csvPath, string outputPath)
    {
        _csvPath.Text = csvPath;
        _outputPath.Text = outputPath;
    }

    /// <summary>读回当前填的路径，供退出/生成后记录到设置里。</summary>
    public (string Csv, string Output) ReadPaths() => (_csvPath.Text, _outputPath.Text);

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.SectionTitle(_basicSectionLabel);
        UiTheme.SectionTitle(_paramsSectionLabel);
        UiTheme.SectionTitle(_transportSectionLabel);
        UiTheme.SectionTitle(_logTitle);
        UiTheme.MutedLabel(_hint);
        UiTheme.AccentButton(_generate);
        _log.BorderStyle = BorderStyle.None;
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

            string transport = _transport.SelectedItem?.ToString() ?? (IsSrm ? "S7" : "S7");
            bool srmS7 = IsSrm && transport == "S7";
            bool srmModbus = IsSrm && transport == "Modbus";
            bool conveyorS7 = !IsSrm && transport == "S7";

            foreach (Control control in new Control[] { _loopback, _travelLabel, _travel })
            {
                control.Visible = IsSrm;
            }

            _interaction.Visible = IsSrm;
            _transportLabel.Visible = _transport.Visible = true;
            _protocolTypeLabel.Visible = _protocolType.Visible = true;
            _embedProtocol.Visible = true;

            foreach (Control control in new Control[] { _commandDbLabel, _commandDb, _statusDbLabel, _statusDb,
                _alarmDbLabel, _alarmDb, _payloadLabel, _payload, _statusLengthLabel, _statusLength, _alarmLengthLabel, _alarmLength })
            {
                control.Visible = srmS7;
            }

            foreach (Control control in new Control[] { _readDbLabel, _readDb, _writeDbLabel, _writeDb,
                _readDbOffsetLabel, _readDbOffset, _writeDbOffsetLabel, _writeDbOffset })
            {
                control.Visible = conveyorS7;
            }

            foreach (Control control in new Control[] { _modbusCmdOffsetLabel, _modbusCmdOffset,
                _modbusStatusOffsetLabel, _modbusStatusOffset, _modbusAlarmOffsetLabel, _modbusAlarmOffset })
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
                ? (srmS7 ? "导入 wcs_equipmentinfo；设备 IP 与指令/状态 DB 留空时默认从导入表读取，勾选回环 IP 可自动分配。"
                    : "导入 wcs_equipmentinfo；支持 Socket、S7 或 Modbus 传输，支持内置与自定义协议。")
                : (conveyorS7 ? "S7 输送机：导入表含四组/五组 DB 时自动按站台级映射（字节单位）；否则使用下方读/写 DB 配置。"
                    : "导入 wcs_opcitem；设备 IP 覆盖留空时使用 userid，支持 Modbus 或 S7 传输。");
        }
        finally
        {
            _updatingControls = false;
        }

        LayoutForm();
    }

    /// <summary>
    /// 按当前宽度摆放表单区的控件：路径输入框跟着窗口拉伸，其余按自然宽度依次排。
    /// 不用 Anchor 是因为构造期控件宽度还没定，锚定出来的位置不可靠。
    /// </summary>
    private void LayoutForm()
    {
        if (_layingOut)
        {
            return;
        }

        int width = _form.ClientSize.Width;
        if (width <= 0)
        {
            return;
        }

        _layingOut = true;

        try
        {
            int inputX = Pad + LabelWidth;
            int textWidth = Math.Max(160, width - inputX - BrowseWidth - (Gap * 2));
            int browseX = inputX + textWidth + Gap;
            int y = Pad;

            _basicSectionLabel.Location = new Point(Pad, y);
            y += 24;

            int kindX = Pad;
            MoveLabel(_kindLabel, ref kindX, y);
            _kind.SetBounds(kindX, y, 114, 26);
            kindX += 130;
            MoveLabel(_transportLabel, ref kindX, y);
            _transport.SetBounds(kindX, y, 104, 26);
            _loopback.Location = new Point(kindX + 120, y + 4);
            y += RowHeight;

            PlacePathRow(_csvLabel, _csvPath, _browseCsv, y, inputX, textWidth, browseX);
            y += RowHeight;

            PlacePathRow(_outputLabel, _outputPath, _browseOutput, y, inputX, textWidth, browseX);
            y += RowHeight + 8;

            _paramsSectionLabel.Location = new Point(Pad, y);
            y += 24;

            // IP 覆盖 / 端口 / 对接协议
            int x = Pad;
            bool useLoopback = IsSrm && _loopback.Checked;
            MoveLabel(useLoopback ? _loopbackStartLabel : _ipLabel, ref x, y);
            (useLoopback ? _loopbackStart : _ipOverride).SetBounds(x, y, 155, 26);
            x += 155 + 16;
            if (_port.Visible)
            {
                MoveLabel(_portLabel, ref x, y);
                _port.SetBounds(x, y, 72, 26);
                x += 72 + 16;
            }

            MoveLabel(_protocolTypeLabel, ref x, y);
            _protocolType.SetBounds(x, y, 165, 26);
            y += RowHeight;

            // 动作延时 / 抖动 / value 单位
            x = Pad;
            MoveLabel(_delayLabel, ref x, y);
            _delay.SetBounds(x, y, 84, 26);
            x += 84 + 18;
            MoveLabel(_jitterLabel, ref x, y);
            _jitter.SetBounds(x, y, 74, 26);
            x += 74 + 18;
            if (IsSrm)
            {
                MoveLabel(_travelLabel, ref x, y);
                _travel.SetBounds(x, y, 84, 26);
            }
            else
            {
                MoveLabel(_unitLabel, ref x, y);
                _valueUnit.SetBounds(x, y, 185, 26);
            }
            y += RowHeight + 6;

            if (IsSrm)
            {
                _interaction.Location = new Point(Pad, y);
                y += RowHeight;
            }

            string transport = _transport.SelectedItem?.ToString() ?? string.Empty;
            bool hasTransportExtras = (IsSrm && transport is "S7" or "Modbus") || (!IsSrm && transport == "S7");
            _transportSectionLabel.Visible = hasTransportExtras;
            if (hasTransportExtras)
            {
                _transportSectionLabel.Location = new Point(Pad, y);
                y += 24;
            }

            if (IsSrm && transport == "S7")
            {
                x = Pad;
                MoveLabel(_commandDbLabel, ref x, y);
                _commandDb.SetBounds(x, y, 96, 26); x += 112;
                MoveLabel(_statusDbLabel, ref x, y);
                _statusDb.SetBounds(x, y, 96, 26); x += 112;
                MoveLabel(_alarmDbLabel, ref x, y);
                _alarmDb.SetBounds(x, y, 72, 26);
                y += RowHeight;
                x = Pad;
                MoveLabel(_payloadLabel, ref x, y);
                _payload.SetBounds(x, y, 200, 26); x += 218;
                MoveLabel(_statusLengthLabel, ref x, y);
                _statusLength.SetBounds(x, y, 72, 26); x += 90;
                MoveLabel(_alarmLengthLabel, ref x, y);
                _alarmLength.SetBounds(x, y, 72, 26);
                y += RowHeight + 4;
            }
            else if (!IsSrm && transport == "S7")
            {
                x = Pad;
                MoveLabel(_readDbLabel, ref x, y);
                _readDb.SetBounds(x, y, 68, 26); x += 82;
                MoveLabel(_readDbOffsetLabel, ref x, y);
                _readDbOffset.SetBounds(x, y, 68, 26); x += 82;
                MoveLabel(_writeDbLabel, ref x, y);
                _writeDb.SetBounds(x, y, 68, 26); x += 82;
                MoveLabel(_writeDbOffsetLabel, ref x, y);
                _writeDbOffset.SetBounds(x, y, 68, 26);
                y += RowHeight + 4;
            }
            else if (IsSrm && transport == "Modbus")
            {
                x = Pad;
                MoveLabel(_modbusCmdOffsetLabel, ref x, y);
                _modbusCmdOffset.SetBounds(x, y, 74, 26); x += 90;
                MoveLabel(_modbusStatusOffsetLabel, ref x, y);
                _modbusStatusOffset.SetBounds(x, y, 74, 26); x += 90;
                MoveLabel(_modbusAlarmOffsetLabel, ref x, y);
                _modbusAlarmOffset.SetBounds(x, y, 74, 26);
                y += RowHeight + 4;
            }

            _generate.SetBounds(Pad + LabelWidth, y, 120, 30);
            _embedProtocol.Location = new Point(Pad + LabelWidth + 134, y + 6);
            y += 38;

            _hint.Location = new Point(Pad + LabelWidth, y);
            _hint.MaximumSize = new Size(Math.Max(1, width - Pad - LabelWidth - Pad), 0);
            y += Math.Max(26, _hint.PreferredHeight + 10);

            _formCard.Height = y + 4;
        }
        finally
        {
            _layingOut = false;
        }
    }

    private static void PlacePathRow(
        Label label, Control input, Control button, int y, int inputX, int textWidth, int browseX)
    {
        label.Location = new Point(Pad, y + 4);
        input.SetBounds(inputX, y, textWidth, 24);
        button.SetBounds(browseX, y, BrowseWidth, 24);
    }

    /// <summary>把标签摆到 <paramref name="x"/>，并把游标推进到下一个控件的位置。</summary>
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
            _csvPath.Text = dialog.FileName;

            if (string.IsNullOrWhiteSpace(_outputPath.Text))
            {
                _outputPath.Text = DefaultOutputPath();
            }
        }
    }

    private void OnBrowseOutputClick(object? sender, EventArgs e)
    {
        using SaveFileDialog dialog = FileDialogs.Save(
            "选择生成的配置文件保存位置",
            "配置文件 (*.json)|*.json|所有文件 (*.*)|*.*");

        dialog.DefaultExt = "json";
        dialog.FileName = string.IsNullOrWhiteSpace(_outputPath.Text)
            ? "simulator.generated.json"
            : Path.GetFileName(_outputPath.Text);

        if (!string.IsNullOrWhiteSpace(_outputPath.Text))
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(_outputPath.Text));
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                dialog.InitialDirectory = directory;
            }
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _outputPath.Text = dialog.FileName;
        }
    }

    private void OnGenerateClick(object? sender, EventArgs e)
    {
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

        string outputPath = _outputPath.Text.Trim();
        if (outputPath.Length == 0)
        {
            outputPath = DefaultOutputPath();
            _outputPath.Text = outputPath;
        }

        if (string.Equals(Path.GetFullPath(csvPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
        {
            Log("输出路径不能和输入文件相同，会覆盖掉原始导出数据。");
            return;
        }

        if (!TryParseOptionalDb(_commandDb.Text, "指令 DB", out int? commandDbOverride)
            || !TryParseOptionalDb(_statusDb.Text, "状态 DB", out int? statusDbOverride))
        {
            return;
        }

        string transport = _transport.SelectedItem?.ToString() ?? "S7";
        string selectedProtocol = _protocolType.SelectedItem?.ToString() ?? (IsSrm ? "SRM" : "NTI");
        var options = new ImportOptions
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
                Port = (int)_port.Value, CommandPayloadOffset = _payload.SelectedIndex == 0 ? 2 : 0,
                Command = new() { DbNumber = commandDbOverride ?? 60 },
                Status = new() { DbNumber = statusDbOverride ?? 61 },
                Alarm = new() { DbNumber = (int)_alarmDb.Value },
                StatusLength = (int)_statusLength.Value, AlarmLength = (int)_alarmLength.Value,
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

        _generate.Enabled = false;
        Log($"读取 {Path.GetFullPath(csvPath)} …");

        try
        {
            ImportTable table = ImportTable.Load(csvPath);
            Log($"已读取 {table.Rows.Count} 行。");

            SimulatorConfig config = ConfigBuilder.Build(table, options, out List<string> notes);
            ConfigLoadResult validation = ConfigLoader.Validate(
                config,
                Path.GetDirectoryName(Path.GetFullPath(outputPath)));
            if (!validation.IsValid)
            {
                throw new InvalidDataException(string.Join("；", validation.Errors));
            }

            IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(config);
            IReadOnlyList<LoopbackRewriteInfo> loopbackRewrites = [];
            if (unbindable.Count > 0)
            {
                string prompt =
                    LocalNetworkChecker.FormatUnbindableWarning(unbindable)
                    + "\n\n是否自动将这些地址改为本机回环 IP（127.0.0.1、127.0.0.2 …）后再保存配置？\n"
                    + "· 是：自动改为独立回环 IP 并保存（WCS 连接 IP 也需同步改为对应回环地址）\n"
                    + "· 否：保留原 IP 直接保存\n"
                    + "· 取消：取消本次生成";

                DialogResult choice = MessageBox.Show(
                    this,
                    prompt,
                    "检测到本机网卡无法绑定的 IP",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Warning);

                if (choice == DialogResult.Cancel)
                {
                    Log("已取消生成配置。");
                    return;
                }

                if (choice == DialogResult.Yes)
                {
                    loopbackRewrites = LocalNetworkChecker.ReplaceUnbindableWithLoopback(config);
                    validation = ConfigLoader.Validate(config);
                    if (!validation.IsValid)
                    {
                        throw new InvalidDataException(string.Join("；", validation.Errors));
                    }

                    unbindable = LocalNetworkChecker.FindUnbindableAddresses(config);
                }
            }

            string json = JsonSerializer.Serialize(config, ConfigLoader.SerializerOptions);

            // 不带 BOM：ConfigLoader 能读，但别的 JSON 工具对 BOM 支持不一。
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            File.WriteAllText(outputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            foreach (string note in notes)
            {
                Log("  " + note);
            }

            if (loopbackRewrites.Count > 0)
            {
                Log("");
                Log("已自动将无法绑定的 IP 替换为本机回环地址（WCS 连接 IP 也需同步修改）：");
                foreach (LoopbackRewriteInfo rewrite in loopbackRewrites)
                {
                    string devices = rewrite.DeviceIds.Count > 0 ? $"（{string.Join("、", rewrite.DeviceIds)}）" : string.Empty;
                    Log($"  {rewrite.OriginalIp} -> {rewrite.LoopbackIp}{devices}");
                }
            }

            Log("");
            Log($"已生成 {Path.GetFullPath(outputPath)}");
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
            }

            Log("");
            ConfigGenerated?.Invoke(this, outputPath);
        }
        catch (Exception ex)
        {
            Log($"生成失败：{ex.Message}");
        }
        finally
        {
            _generate.Enabled = true;
        }
    }

    private bool TryParseOptionalDb(string raw, string fieldName, out int? value)
    {
        value = null;
        string text = raw.Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (!int.TryParse(text, out int parsed) || parsed < 1 || parsed > 65535)
        {
            Log($"{fieldName} 必须是 1～65535 之间的整数，或留空以从导入文件读取。");
            return false;
        }

        value = parsed;
        return true;
    }

    private void Log(string message)
    {
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private string DefaultOutputPath() => Path.Combine("config", IsSrm
        ? $"simulator.srm.{_transport.SelectedItem?.ToString()?.ToLowerInvariant()}.generated.json"
        : "simulator.generated.json");
}
