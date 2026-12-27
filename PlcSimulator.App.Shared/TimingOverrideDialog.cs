using PlcSimulator.Core.Timing;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 运行时延时热调弹窗：
/// 支持勾选并临时覆盖 ActionDelayMs / TransferDelayMs / TravelDelayMs / JitterMs，
/// 仅内存态实时生效，不断开在线连接，不修改磁盘上的 JSON 配置文件。
/// </summary>
public sealed class TimingOverrideDialog : Form
{
    private readonly SimulationTimingSnapshot _timing;
    private readonly SimulationDelayDefaults _defaults;

    private readonly CheckBox _actionCheck = new() { Text = "动作延时 (ActionDelayMs)", AutoSize = true };
    private readonly NumericUpDown _actionValue = new() { Minimum = 0, Maximum = 600_000, Increment = 100 };
    private readonly Label _actionDefault = new() { AutoSize = true };

    private readonly CheckBox _transferCheck = new() { Text = "传输延时 (TransferDelayMs)", AutoSize = true };
    private readonly NumericUpDown _transferValue = new() { Minimum = 0, Maximum = 600_000, Increment = 100 };
    private readonly Label _transferDefault = new() { AutoSize = true };

    private readonly CheckBox _travelCheck = new() { Text = "行走延时 (TravelDelayMs)", AutoSize = true };
    private readonly NumericUpDown _travelValue = new() { Minimum = 0, Maximum = 600_000, Increment = 100 };
    private readonly Label _travelDefault = new() { AutoSize = true };

    private readonly CheckBox _jitterCheck = new() { Text = "随机抖动 (JitterMs)", AutoSize = true };
    private readonly NumericUpDown _jitterValue = new() { Minimum = 0, Maximum = 60_000, Increment = 50 };
    private readonly Label _jitterDefault = new() { AutoSize = true };

    private readonly Label _scaleNote = new() { AutoSize = true };
    private readonly Label _hint = new()
    {
        Text = "仅内存态热生效，不断开在线连接，也不修改原 JSON 配置文件；随机抖动覆写为 0 时确定性无抖动。",
        AutoSize = true,
    };

    private readonly Button _resetDefaults = new() { Text = "恢复配置默认", Width = 112, Height = 30 };
    private readonly Button _apply = new() { Text = "确定并生效", Width = 102, Height = 30 };
    private readonly Button _cancel = new() { Text = "取消", Width = 78, Height = 30 };

    public TimingOverrideDialog(SimulationTimingSnapshot timing, SimulationDelayDefaults defaults)
    {
        _timing = timing;
        _defaults = defaults;

        Text = "延时热调（运行时内存覆盖）";
        Font = UiTheme.UiFont;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(540, 300);

        InitializeValues();
        BuildLayout();

        UiTheme.Apply(this);
        UiTheme.MutedLabel(_actionDefault);
        UiTheme.MutedLabel(_transferDefault);
        UiTheme.MutedLabel(_travelDefault);
        UiTheme.MutedLabel(_jitterDefault);
        UiTheme.MutedLabel(_hint);
        UiTheme.SectionTitle(_scaleNote);
        UiTheme.AccentButton(_apply);

        AcceptButton = _apply;
        CancelButton = _cancel;
    }

    public SimulationDelayOverrides ResultOverrides { get; private set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    private void InitializeValues()
    {
        SimulationDelayOverrides ov = _timing.DelayOverrides;

        InitRow(_actionCheck, _actionValue, _actionDefault, ov.ActionDelayMs, _defaults.ActionDelayMs, fallback: 3000);
        InitRow(_transferCheck, _transferValue, _transferDefault, ov.TransferDelayMs, _defaults.TransferDelayMs, fallback: 500);
        InitRow(_travelCheck, _travelValue, _travelDefault, ov.TravelDelayMs, _defaults.TravelDelayMs, fallback: 1000);
        InitRow(_jitterCheck, _jitterValue, _jitterDefault, ov.JitterMs, _defaults.JitterMs, fallback: 200);

        UpdateScaleNote();
    }

    private void InitRow(
        CheckBox check,
        NumericUpDown input,
        Label defaultLabel,
        int? currentOverride,
        int? configDefault,
        int fallback)
    {
        check.Checked = currentOverride.HasValue;
        input.Value = Math.Clamp(currentOverride ?? configDefault ?? fallback, (int)input.Minimum, (int)input.Maximum);
        input.Enabled = check.Checked;
        defaultLabel.Text = configDefault.HasValue ? $"配置默认：{configDefault.Value} ms" : "当前配置未定义";

        check.CheckedChanged += (_, _) =>
        {
            input.Enabled = check.Checked;
            UpdateScaleNote();
        };
        input.ValueChanged += (_, _) => UpdateScaleNote();
    }

    private void BuildLayout()
    {
        const int pad = 16;
        const int inputX = 236;
        const int inputW = 104;
        const int defaultX = inputX + inputW + 14;
        int y = pad;

        _scaleNote.Location = new Point(pad, y);
        y += 28;

        PlaceRow(_actionCheck, _actionValue, _actionDefault, y, pad, inputX, inputW, defaultX);
        y += 38;
        PlaceRow(_transferCheck, _transferValue, _transferDefault, y, pad, inputX, inputW, defaultX);
        y += 38;
        PlaceRow(_travelCheck, _travelValue, _travelDefault, y, pad, inputX, inputW, defaultX);
        y += 38;
        PlaceRow(_jitterCheck, _jitterValue, _jitterDefault, y, pad, inputX, inputW, defaultX);
        y += 42;

        _hint.Location = new Point(pad, y);
        _hint.MaximumSize = new Size(ClientSize.Width - (pad * 2), 0);
        Controls.Add(_scaleNote);
        Controls.Add(_hint);
        y += Math.Max(30, _hint.PreferredHeight + 14);

        _resetDefaults.Location = new Point(pad, y);
        _cancel.Location = new Point(ClientSize.Width - pad - _cancel.Width, y);
        _apply.Location = new Point(_cancel.Left - 10 - _apply.Width, y);

        _resetDefaults.Click += (_, _) =>
        {
            _actionCheck.Checked = false;
            _transferCheck.Checked = false;
            _travelCheck.Checked = false;
            _jitterCheck.Checked = false;
            ResultOverrides = SimulationDelayOverrides.None;
            DialogResult = DialogResult.OK;
            Close();
        };

        _apply.Click += (_, _) =>
        {
            ResultOverrides = new SimulationDelayOverrides(
                _actionCheck.Checked ? (int)_actionValue.Value : null,
                _transferCheck.Checked ? (int)_transferValue.Value : null,
                _travelCheck.Checked ? (int)_travelValue.Value : null,
                _jitterCheck.Checked ? (int)_jitterValue.Value : null).Normalize();
            DialogResult = DialogResult.OK;
            Close();
        };

        _cancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        Controls.Add(_resetDefaults);
        Controls.Add(_apply);
        Controls.Add(_cancel);
        ClientSize = new Size(ClientSize.Width, y + _apply.Height + pad);
    }

    private void PlaceRow(
        CheckBox check,
        NumericUpDown input,
        Label defaultLabel,
        int y,
        int pad,
        int inputX,
        int inputW,
        int defaultX)
    {
        check.Location = new Point(pad, y + 3);
        input.SetBounds(inputX, y, inputW, 24);
        defaultLabel.Location = new Point(defaultX, y + 4);
        Controls.Add(check);
        Controls.Add(input);
        Controls.Add(defaultLabel);
    }

    private void UpdateScaleNote()
    {
        int sampleAction = _actionCheck.Checked ? (int)_actionValue.Value : (_defaults.ActionDelayMs ?? 3000);
        int effectiveMs = SimulationTimingController.ScaleDelayMs(sampleAction, _timing.ScaleMode);
        _scaleNote.Text = $"当前时间倍率：{_timing.ScaleLabel}（示例动作延时 {sampleAction} ms → 约 {effectiveMs} ms 真实耗时）";
    }
}
