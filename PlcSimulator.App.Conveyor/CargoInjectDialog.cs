using System.Globalization;
using PlcSimulator.App.Shared;

namespace PlcSimulator.App.Conveyor;

/// <summary>富信息上货参数弹窗：输入条码（仅 ASCII，支持一键随机生成）、货物类型、任务号与目标站台。</summary>
internal sealed class CargoInjectDialog : Form
{
    private readonly bool _taskNumRequiresInteger;
    private readonly bool _toStationRequiresInteger;

    private readonly TextBox _barcode = new() { PlaceholderText = "仅可打印 ASCII，如 P122610301234（可留空）" };
    private readonly Button _randomBarcode = new() { Text = "随机生成", Width = 86, Height = 26 };
    private readonly NumericUpDown _goodsType = new() { Minimum = 0, Maximum = 65535, Value = 1 };
    private readonly TextBox _taskCode = new() { PlaceholderText = "可选，留空仅上货等待 WCS 派单" };
    private readonly ComboBox _toStation = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly Label _hint = new()
    {
        Text = "提示：任务号留空时仅在站台写入托盘信息并置为有货待命；同时填写任务号与目标站台将推进仿真。",
        AutoSize = true,
    };
    private readonly Button _ok = new() { Text = "确定上货", Width = 96, Height = 30 };
    private readonly Button _cancel = new() { Text = "取消", Width = 80, Height = 30 };

    public CargoInjectDialog(
        string targetTitle,
        IReadOnlyList<string> stationChoices,
        string? initialBarcode = null,
        bool taskNumRequiresInteger = true,
        bool toStationRequiresInteger = false)
    {
        _taskNumRequiresInteger = taskNumRequiresInteger;
        _toStationRequiresInteger = toStationRequiresInteger;

        Text = $"上货（带托盘信息）— {targetTitle}";
        Font = UiTheme.UiFont;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 256);

        _barcode.Text = string.IsNullOrWhiteSpace(initialBarcode) ? GenerateRandomBarcode() : initialBarcode.Trim();
        _toStation.Items.Add(string.Empty);
        foreach (string stationNo in stationChoices)
        {
            _toStation.Items.Add(stationNo);
        }

        BuildLayout();
        UiTheme.Apply(this);
        UiTheme.MutedLabel(_hint);
        UiTheme.AccentButton(_ok);
        AcceptButton = _ok;
        CancelButton = _cancel;
    }

    public string Barcode => _barcode.Text.Trim();

    public long GoodsType => (long)_goodsType.Value;

    public string TaskCode => _taskCode.Text.Trim();

    public string ToStationNo => _toStation.Text.Trim();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    private void BuildLayout()
    {
        const int pad = 16;
        const int labelWidth = 76;
        const int inputX = pad + labelWidth + 8;
        int inputWidth = ClientSize.Width - inputX - pad;
        int y = pad;

        AddRow("托盘条码", _barcode, y, inputX, inputWidth - 94);
        _randomBarcode.SetBounds(inputX + inputWidth - 86, y - 1, 86, 26);
        _randomBarcode.Click += (_, _) => _barcode.Text = GenerateRandomBarcode();
        Controls.Add(_randomBarcode);
        y += 38;

        AddRow("货物类型", _goodsType, y, inputX, 130);
        y += 38;

        AddRow("任务号", _taskCode, y, inputX, inputWidth);
        y += 38;

        AddRow("目标站台", _toStation, y, inputX, inputWidth);
        y += 42;

        _hint.Location = new Point(pad, y);
        _hint.MaximumSize = new Size(ClientSize.Width - pad * 2, 0);
        Controls.Add(_hint);
        y += Math.Max(30, _hint.PreferredHeight + 12);

        _cancel.Location = new Point(ClientSize.Width - pad - _cancel.Width, y);
        _ok.Location = new Point(_cancel.Left - 10 - _ok.Width, y);
        _ok.Click += OnOkClick;
        _cancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };

        Controls.Add(_ok);
        Controls.Add(_cancel);
        ClientSize = new Size(ClientSize.Width, y + _ok.Height + pad);
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        string barcode = Barcode;
        if (barcode.Any(static ch => ch is < (char)0x20 or > (char)0x7E))
        {
            MessageBox.Show(
                this,
                "托盘条码仅支持可打印 ASCII 字符（0x20～0x7E），不允许中文或控制字符，避免协议截断乱码。",
                "条码格式无效",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _barcode.Focus();
            return;
        }

        string taskCode = TaskCode;
        if (taskCode.Length > 0 && _taskNumRequiresInteger
            && !ulong.TryParse(taskCode, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            MessageBox.Show(
                this,
                "当前协议的任务号字段为整数类型，请输入非负整数或留空。",
                "任务号格式无效",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _taskCode.Focus();
            return;
        }

        string toStation = ToStationNo;
        if (toStation.Length > 0 && _toStationRequiresInteger
            && !ulong.TryParse(toStation, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            MessageBox.Show(
                this,
                "当前协议的目标站台字段为整数类型，请选择或输入数字站台号。",
                "目标站台格式无效",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _toStation.Focus();
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void AddRow(string title, Control editor, int y, int inputX, int width)
    {
        var label = new Label
        {
            Text = title,
            Location = new Point(16, y + 4),
            AutoSize = true,
        };
        editor.SetBounds(inputX, y, width, 24);
        Controls.Add(label);
        Controls.Add(editor);
    }

    private static string GenerateRandomBarcode()
        => $"P{DateTime.Now:MMddHHmm}{Random.Shared.Next(1000, 9999)}";
}
