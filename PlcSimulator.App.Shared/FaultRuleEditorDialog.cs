using System.Globalization;
using PlcSimulator.Core.Configuration;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 故障注入规则可视化编辑器对话框。支持新建与编辑，适配全部三套 <see cref="UiTheme"/> 主题，
/// 并内置字段联动与合法性校验。
/// </summary>
public sealed class FaultRuleEditorDialog : Form
{
    private readonly record struct EffectOption(string Key, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }

    private readonly record struct RoleOption(string? Key, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }

    private static readonly EffectOption[] AllEffects =
    [
        new("SilentDrop", "SilentDrop — 静默丢包（不回帧）"),
        new("DelayThenPass", "DelayThenPass — 延迟后正常通过"),
        new("ExceptionResponse", "ExceptionResponse — 返回协议异常响应"),
        new("DelayThenException", "DelayThenException — 延迟后返回异常响应"),
        new("CloseConnection", "CloseConnection — 直接断开连接"),
        new("HeartbeatStop", "HeartbeatStop — 禁止置完成心跳（输送机）"),
        new("Pass", "Pass — 放行（占位/仅观察）"),
    ];

    private static readonly RoleOption[] RoleOptions =
    [
        new(null, "不限（读 + 写）"),
        new("R", "仅读（R / 状态 / 报警）"),
        new("W", "仅写（W / 指令）"),
    ];

    private readonly TextBox _nameBox = new();
    private readonly CheckBox _enabledCheck = new() { Text = "保存后立即启用此规则", AutoSize = true, Checked = true };
    private readonly ComboBox _effectCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _stationNoBox = new();
    private readonly ComboBox _roleCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _functionCodesBox = new();
    private readonly TextBox _remoteAddressBox = new();
    private readonly TextBox _addressFromBox = new();
    private readonly TextBox _addressToBox = new();
    private readonly NumericUpDown _delayMsUpDown = new() { Minimum = 0, Maximum = 600_000, Increment = 100, Value = 3000 };
    private readonly NumericUpDown _exceptionCodeUpDown = new() { Minimum = 1, Maximum = 255, Value = 4 };
    private readonly NumericUpDown _probabilityUpDown = new() { Minimum = 0, Maximum = 100, Value = 100 };
    private readonly NumericUpDown _maxTimesUpDown = new() { Minimum = 0, Maximum = 1_000_000, Value = 0 };

    private readonly Label _hintLabel = new();
    private readonly Label _errorLabel = new();
    private readonly Button _okButton = new() { Text = "确定", Width = 88, Height = 30 };
    private readonly Button _cancelButton = new() { Text = "取消", Width = 88, Height = 30, DialogResult = DialogResult.Cancel };

    private readonly bool _supportsHeartbeatStop;

    public FaultRuleEditorDialog(
        FaultRuleConfig? initial = null,
        IReadOnlyList<string>? deviceIds = null,
        bool supportsHeartbeatStop = true)
    {
        _supportsHeartbeatStop = supportsHeartbeatStop;

        Text = initial is null ? "新建故障规则" : "编辑故障规则";
        Font = UiTheme.UiFont;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(540, 560);

        BuildLayout(deviceIds, initial);
        LoadRule(initial);
        UpdateFieldAvailability();
        ApplyTheme();
    }

    public FaultRuleConfig ResultRule { get; private set; } = new();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    private void BuildLayout(IReadOnlyList<string>? deviceIds, FaultRuleConfig? initial)
    {
        string? initialEffect = initial?.Effect;
        foreach (EffectOption option in AllEffects)
        {
            bool isHeartbeat = option.Key.Equals("HeartbeatStop", StringComparison.OrdinalIgnoreCase);
            if (isHeartbeat && !_supportsHeartbeatStop
                && !string.Equals(initialEffect, "HeartbeatStop", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _effectCombo.Items.Add(option);
        }

        foreach (RoleOption option in RoleOptions)
        {
            _roleCombo.Items.Add(option);
        }

        _deviceCombo.Items.Add(string.Empty);
        if (deviceIds is not null)
        {
            foreach (string id in deviceIds.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _deviceCombo.Items.Add(id);
            }
        }

        var root = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14, 12, 14, 12) };

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = false,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        int row = 0;
        AddRow(table, ref row, "规则名称 *", _nameBox);
        AddRow(table, ref row, "启用状态", _enabledCheck);
        AddRow(table, ref row, "故障动作 *", _effectCombo);
        AddRow(table, ref row, "匹配设备", _deviceCombo);
        AddRow(table, ref row, "站台号", _stationNoBox);
        AddRow(table, ref row, "方向 / 角色", _roleCombo);
        AddRow(table, ref row, "功能码白名单", _functionCodesBox);
        AddRow(table, ref row, "来源 IP", _remoteAddressBox);

        var rangePanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            Margin = new Padding(0),
            Height = 26,
        };
        rangePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        rangePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 8));
        rangePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        _addressFromBox.Dock = DockStyle.Fill;
        _addressFromBox.PlaceholderText = "起始（留空不限）";
        _addressToBox.Dock = DockStyle.Fill;
        _addressToBox.PlaceholderText = "结束（留空不限）";
        var dashLabel = new Label { Text = "~", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
        rangePanel.Controls.Add(_addressFromBox, 0, 0);
        rangePanel.Controls.Add(dashLabel, 1, 0);
        rangePanel.Controls.Add(_addressToBox, 2, 0);
        AddRow(table, ref row, "地址 / 端口范围", rangePanel);

        AddRow(table, ref row, "延迟 (ms)", _delayMsUpDown);
        AddRow(table, ref row, "异常码 (1-255)", _exceptionCodeUpDown);
        AddRow(table, ref row, "命中概率 (%)", _probabilityUpDown);
        AddRow(table, ref row, "最大次数 (0=不限)", _maxTimesUpDown);

        _nameBox.PlaceholderText = "例如：下一次写入丢包";
        _stationNoBox.PlaceholderText = "留空表示所有站台（仅 HeartbeatStop 生效）";
        _functionCodesBox.PlaceholderText = "留空不限；示例：3, 6, 16 或 0x03, 0x10";
        _remoteAddressBox.PlaceholderText = "留空不限；示例：127.0.0.1";

        _hintLabel.Dock = DockStyle.Bottom;
        _hintLabel.Height = 36;
        _hintLabel.Padding = new Padding(2, 4, 2, 4);
        _hintLabel.Text = "提示：地址范围在 Modbus 为寄存器地址、S7 为 DB 字节偏移、Socket 为监听端口。";

        _errorLabel.Dock = DockStyle.Bottom;
        _errorLabel.Height = 28;
        _errorLabel.TextAlign = ContentAlignment.MiddleLeft;
        _errorLabel.Padding = new Padding(8, 0, 8, 0);
        _errorLabel.Visible = false;

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 42,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0),
        };
        footer.Controls.Add(_cancelButton);
        footer.Controls.Add(_okButton);

        _effectCombo.SelectedIndexChanged += (_, _) => UpdateFieldAvailability();
        _okButton.Click += OnOkClick;

        AcceptButton = _okButton;
        CancelButton = _cancelButton;

        root.Controls.Add(table);
        root.Controls.Add(_hintLabel);
        root.Controls.Add(_errorLabel);
        root.Controls.Add(footer);

        Controls.Add(root);
    }

    private static void AddRow(TableLayoutPanel table, ref int row, string caption, Control editor)
    {
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
        var label = new Label
        {
            Text = caption,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 3, 6, 3),
        };
        editor.Dock = DockStyle.Fill;
        editor.Margin = new Padding(0, 4, 0, 4);
        table.Controls.Add(label, 0, row);
        table.Controls.Add(editor, 1, row);
        row++;
    }

    private void LoadRule(FaultRuleConfig? initial)
    {
        if (initial is null)
        {
            _effectCombo.SelectedIndex = 0;
            _roleCombo.SelectedIndex = 0;
            return;
        }

        _nameBox.Text = initial.Name ?? string.Empty;
        _enabledCheck.Checked = initial.Enabled;

        int effectIndex = 0;
        for (int i = 0; i < _effectCombo.Items.Count; i++)
        {
            if (_effectCombo.Items[i] is EffectOption opt
                && string.Equals(opt.Key, initial.Effect, StringComparison.OrdinalIgnoreCase))
            {
                effectIndex = i;
                break;
            }
        }
        _effectCombo.SelectedIndex = effectIndex;

        FaultMatchConfig match = initial.Match ?? new FaultMatchConfig();
        _deviceCombo.Text = match.DeviceId ?? string.Empty;
        _stationNoBox.Text = initial.StationNo ?? string.Empty;

        int roleIndex = 0;
        if (!string.IsNullOrWhiteSpace(match.Role))
        {
            bool isWrite = match.Role.Equals("W", StringComparison.OrdinalIgnoreCase)
                || match.Role.Equals("Write", StringComparison.OrdinalIgnoreCase);
            roleIndex = isWrite ? 2 : 1;
        }
        _roleCombo.SelectedIndex = roleIndex;

        _functionCodesBox.Text = match.FunctionCodes.Count > 0
            ? string.Join(", ", match.FunctionCodes)
            : string.Empty;
        _remoteAddressBox.Text = match.RemoteAddress ?? string.Empty;
        _addressFromBox.Text = match.AddressFrom?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        _addressToBox.Text = match.AddressTo?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        _delayMsUpDown.Value = Math.Clamp(initial.DelayMs, (int)_delayMsUpDown.Minimum, (int)_delayMsUpDown.Maximum);
        _exceptionCodeUpDown.Value = Math.Clamp(initial.ExceptionCode, (int)_exceptionCodeUpDown.Minimum, (int)_exceptionCodeUpDown.Maximum);
        _probabilityUpDown.Value = Math.Clamp(initial.Probability, (int)_probabilityUpDown.Minimum, (int)_probabilityUpDown.Maximum);
        _maxTimesUpDown.Value = Math.Clamp(initial.MaxTimes, (int)_maxTimesUpDown.Minimum, (int)_maxTimesUpDown.Maximum);
    }

    private string SelectedEffectKey()
        => _effectCombo.SelectedItem is EffectOption opt ? opt.Key : "SilentDrop";

    private void UpdateFieldAvailability()
    {
        string effect = SelectedEffectKey();
        bool isHeartbeat = effect.Equals("HeartbeatStop", StringComparison.OrdinalIgnoreCase);
        bool usesDelay = effect.Equals("DelayThenPass", StringComparison.OrdinalIgnoreCase)
            || effect.Equals("DelayThenException", StringComparison.OrdinalIgnoreCase);
        bool usesException = effect.Equals("ExceptionResponse", StringComparison.OrdinalIgnoreCase)
            || effect.Equals("DelayThenException", StringComparison.OrdinalIgnoreCase);

        _stationNoBox.Enabled = isHeartbeat;
        _roleCombo.Enabled = !isHeartbeat;
        _functionCodesBox.Enabled = !isHeartbeat;
        _remoteAddressBox.Enabled = !isHeartbeat;
        _addressFromBox.Enabled = !isHeartbeat;
        _addressToBox.Enabled = !isHeartbeat;

        _delayMsUpDown.Enabled = usesDelay;
        _exceptionCodeUpDown.Enabled = usesException;
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        if (!TryBuildRule(out FaultRuleConfig rule, out string error))
        {
            ShowError(error);
            return;
        }

        ResultRule = rule;
        DialogResult = DialogResult.OK;
        Close();
    }

    private bool TryBuildRule(out FaultRuleConfig rule, out string error)
    {
        rule = new FaultRuleConfig();
        error = string.Empty;

        string name = _nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "请填写规则名称。";
            _nameBox.Focus();
            return false;
        }

        string effect = SelectedEffectKey();
        bool isHeartbeat = effect.Equals("HeartbeatStop", StringComparison.OrdinalIgnoreCase);

        List<int> functionCodes = [];
        int? addressFrom = null;
        int? addressTo = null;
        string? roleKey = null;
        string? remoteAddress = null;

        if (!isHeartbeat)
        {
            if (!TryParseFunctionCodes(_functionCodesBox.Text, out functionCodes, out error))
            {
                _functionCodesBox.Focus();
                return false;
            }

            if (!TryParseOptionalUInt16(_addressFromBox.Text, "起始地址/端口", out addressFrom, out error))
            {
                _addressFromBox.Focus();
                return false;
            }

            if (!TryParseOptionalUInt16(_addressToBox.Text, "结束地址/端口", out addressTo, out error))
            {
                _addressToBox.Focus();
                return false;
            }

            if (addressFrom is int from && addressTo is int to && from > to)
            {
                error = $"地址/端口范围无效：起始 {from} 不能大于结束 {to}。";
                _addressFromBox.Focus();
                return false;
            }

            roleKey = _roleCombo.SelectedItem is RoleOption roleOpt ? roleOpt.Key : null;
            remoteAddress = NormalizeOptional(_remoteAddressBox.Text);
        }

        rule = new FaultRuleConfig
        {
            Name = name,
            Enabled = _enabledCheck.Checked,
            Effect = effect,
            DelayMs = (int)_delayMsUpDown.Value,
            ExceptionCode = (int)_exceptionCodeUpDown.Value,
            Probability = (int)_probabilityUpDown.Value,
            MaxTimes = (int)_maxTimesUpDown.Value,
            StationNo = isHeartbeat ? NormalizeOptional(_stationNoBox.Text) : null,
            Match = new FaultMatchConfig
            {
                DeviceId = NormalizeOptional(_deviceCombo.Text),
                RemoteAddress = remoteAddress,
                Role = roleKey,
                FunctionCodes = functionCodes,
                AddressFrom = addressFrom,
                AddressTo = addressTo,
            },
        };

        return true;
    }

    private static bool TryParseFunctionCodes(string raw, out List<int> codes, out string error)
    {
        codes = [];
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        string[] tokens = raw.Split([',', '，', ';', '；', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            string trimmed = token.Trim();
            int value;
            bool ok = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
                : int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

            if (!ok || value is < 0 or > 255)
            {
                error = $"功能码 \"{trimmed}\" 无效，请输入 0~255 的十进制或 0x00~0xFF 十六进制值。";
                return false;
            }

            if (!codes.Contains(value))
            {
                codes.Add(value);
            }
        }

        return true;
    }

    private static bool TryParseOptionalUInt16(string raw, string fieldName, out int? result, out string error)
    {
        result = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            || parsed is < 0 or > ushort.MaxValue)
        {
            error = $"{fieldName}必须是 0~65535 之间的整数。";
            return false;
        }

        result = parsed;
        return true;
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void ShowError(string message)
    {
        _errorLabel.Text = message;
        _errorLabel.BackColor = UiTheme.Colors.Error.Back;
        _errorLabel.ForeColor = UiTheme.Colors.Error.Fore;
        _errorLabel.Visible = true;
    }

    private void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.AccentButton(_okButton);
        UiTheme.MutedLabel(_hintLabel);
        _errorLabel.BackColor = UiTheme.Colors.Error.Back;
        _errorLabel.ForeColor = UiTheme.Colors.Error.Fore;
    }
}
