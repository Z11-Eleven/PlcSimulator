using PlcSimulator.App.Shared;
using PlcSimulator.Core;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机报警位图注入面板：
/// 支持勾选预置 NTI 报警项或按任意字节偏移（0..99）+ 位索引（0..7）置位/清除，
/// 直接写入 <see cref="SrmDeviceRuntime"/> 报警区，天然同步生效于 S7 DB70、Socket 6000 端口与 Modbus 报警区。
/// 通过 <see cref="SrmDeviceRuntime.AlarmRevision"/> 轻量检测变更，不与点位监视页争抢脏区队列。
/// </summary>
public sealed class SrmAlarmInjectionView : UserControl
{
    private const int ColActive = 0;
    private const int ColCode = 1;
    private const int ColCategory = 2;
    private const int ColName = 3;
    private const int ColPosition = 4;

    private readonly CardPanel _toolbarCard = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        UseSurfaceBackground = false,
        Padding = new Padding(8, 6, 8, 6),
        Margin = new Padding(0, 0, 0, 6),
    };
    private readonly ComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, Margin = new Padding(0, 2, 12, 0) };
    private readonly NumericUpDown _byteOffset = new() { Minimum = 0, Maximum = 99, Value = 0, Width = 68, Margin = new Padding(0, 2, 8, 0) };
    private readonly NumericUpDown _bitIndex = new() { Minimum = 0, Maximum = 7, Value = 0, Width = 54, Margin = new Padding(0, 2, 10, 0) };
    private readonly Button _setBitButton = new() { Text = "置位报警", Width = 86, Height = 27, Margin = new Padding(0, 1, 6, 0) };
    private readonly Button _clearBitButton = new() { Text = "清除该位", Width = 86, Height = 27, Margin = new Padding(0, 1, 10, 0) };
    private readonly Button _clearAllButton = new() { Text = "一键清空报警", Width = 110, Height = 27, Margin = new Padding(0, 1, 10, 0) };
    private readonly Label _statusLabel = new() { AutoSize = true, Margin = new Padding(4, 6, 4, 0) };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
    };

    private readonly CardPanel _presetCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _presetHeader = new() { Text = "预置 NTI 报警项（勾选即实时写入报警位图）", Dock = DockStyle.Top, Height = 26, Padding = new Padding(8, 4, 8, 0) };
    private readonly BufferedDataGridView _presetGrid = new();

    private readonly SplitContainer _rightSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    private readonly CardPanel _activeCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _activeHeader = new() { Text = "当前活跃报警位（双击某项可清除）", Dock = DockStyle.Top, Height = 26, Padding = new Padding(8, 4, 8, 0) };
    private readonly ListBox _activeList = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };

    private readonly CardPanel _rawCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _rawHeader = new() { Text = "报警位图原始字节（Hex + ASCII）", Dock = DockStyle.Top, Height = 26, Padding = new Padding(8, 4, 8, 0) };
    private readonly TextBox _rawBox = new();

    private readonly List<SrmDeviceRuntime> _devices = [];
    private SrmDeviceRuntime? _current;
    private long _lastRenderedRevision = -1;
    private bool _loadingGrid;
    private bool _splitsInitialized;

    public SrmAlarmInjectionView()
    {
        Dock = DockStyle.Fill;
        Font = UiTheme.UiFont;
        BuildLayout();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        bool mainFitted = UiTheme.ApplySafeSplit(_split, 240, 200, ratio: 0.56, applyRatio: !_splitsInitialized);
        bool rightFitted = UiTheme.ApplySafeSplit(_rightSplit, 100, 100, ratio: 0.52, applyRatio: !_splitsInitialized);
        if (mainFitted && rightFitted)
        {
            _splitsInitialized = true;
        }
    }

    public void Bind(SimulatorHost host)
    {
        _devices.Clear();
        _devices.AddRange(host.SrmDevices);
        _lastRenderedRevision = -1;

        _deviceCombo.Items.Clear();
        foreach (SrmDeviceRuntime device in _devices)
        {
            _deviceCombo.Items.Add(FormatDeviceLabel(device));
        }

        if (_devices.Count > 0)
        {
            _deviceCombo.SelectedIndex = 0;
            SelectDevice(_devices[0]);
        }
        else
        {
            SelectDevice(null);
        }
    }

    /// <summary>按版本号轻量刷新，避免与点位监视页争抢脏区队列。</summary>
    public void RefreshAlarms()
    {
        if (_current is null)
        {
            return;
        }

        long rev = _current.AlarmRevision;
        if (rev == _lastRenderedRevision)
        {
            return;
        }

        RenderCurrentDevice();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.SectionTitle(_presetHeader);
        UiTheme.SectionTitle(_activeHeader);
        UiTheme.SectionTitle(_rawHeader);
        UiTheme.AccentButton(_setBitButton);
        UiTheme.DangerButton(_clearAllButton);

        _presetHeader.BackColor = UiTheme.Colors.Header;
        _activeHeader.BackColor = UiTheme.Colors.Header;
        _rawHeader.BackColor = UiTheme.Colors.Header;
        _activeList.BorderStyle = BorderStyle.None;
        _activeList.BackColor = UiTheme.Colors.Surface;
        _activeList.ForeColor = UiTheme.Colors.Text;
        _rawBox.BorderStyle = BorderStyle.None;
        _rawBox.BackColor = UiTheme.Colors.Surface;
        _rawBox.ForeColor = UiTheme.Colors.Text;

        UpdateStatusTone();
        _presetGrid.Invalidate();
    }

    private void BuildLayout()
    {
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
        };

        _deviceCombo.SelectedIndexChanged += (_, _) =>
        {
            int idx = _deviceCombo.SelectedIndex;
            SelectDevice(idx >= 0 && idx < _devices.Count ? _devices[idx] : null);
        };
        _setBitButton.Click += (_, _) => SetCustomBit(active: true);
        _clearBitButton.Click += (_, _) => SetCustomBit(active: false);
        _clearAllButton.Click += (_, _) => ClearAllAlarms();

        toolbar.Controls.Add(new Label { Text = "堆垛机", AutoSize = true, Margin = new Padding(2, 6, 6, 0) });
        toolbar.Controls.Add(_deviceCombo);
        toolbar.Controls.Add(new Label { Text = "字节偏移", AutoSize = true, Margin = new Padding(2, 6, 6, 0) });
        toolbar.Controls.Add(_byteOffset);
        toolbar.Controls.Add(new Label { Text = "位索引", AutoSize = true, Margin = new Padding(2, 6, 6, 0) });
        toolbar.Controls.Add(_bitIndex);
        toolbar.Controls.Add(_setBitButton);
        toolbar.Controls.Add(_clearBitButton);
        toolbar.Controls.Add(_clearAllButton);
        toolbar.Controls.Add(_statusLabel);
        _toolbarCard.Controls.Add(toolbar);

        _presetGrid.Dock = DockStyle.Fill;
        _presetGrid.AllowUserToAddRows = false;
        _presetGrid.AllowUserToDeleteRows = false;
        _presetGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _presetGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _presetGrid.MultiSelect = false;

        _presetGrid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "触发", FillWeight = 46 });
        _presetGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "编码", FillWeight = 76, ReadOnly = true });
        _presetGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "分类", FillWeight = 58, ReadOnly = true });
        _presetGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "预置报警名称", FillWeight = 190, ReadOnly = true });
        _presetGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "字节.位", FillWeight = 78, ReadOnly = true });

        foreach (SrmAlarmDefinition def in SrmAlarmCatalog.BuiltIn)
        {
            _presetGrid.Rows.Add(false, def.Code, def.Category, def.Name, $"Byte {def.ByteOffset}.Bit {def.BitIndex}");
        }

        _presetGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_presetGrid.IsCurrentCellDirty)
            {
                _presetGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
        _presetGrid.CellValueChanged += OnPresetCellValueChanged;
        _presetGrid.CellPainting += OnPresetCellPainting;
        _presetGrid.DataError += (_, e) => e.ThrowException = false;

        _presetCard.Controls.Add(_presetGrid);
        _presetCard.Controls.Add(_presetHeader);

        _activeList.Font = UiTheme.MonoFont;
        _activeList.DoubleClick += OnActiveListDoubleClick;
        _activeCard.Controls.Add(_activeList);
        _activeCard.Controls.Add(_activeHeader);

        _rawBox.Dock = DockStyle.Fill;
        _rawBox.Multiline = true;
        _rawBox.ReadOnly = true;
        _rawBox.WordWrap = false;
        _rawBox.ScrollBars = ScrollBars.Both;
        _rawBox.Font = UiTheme.MonoFont;
        _rawCard.Controls.Add(_rawBox);
        _rawCard.Controls.Add(_rawHeader);

        _rightSplit.Panel1.Controls.Add(_activeCard);
        _rightSplit.Panel2.Controls.Add(_rawCard);

        _split.Panel1.Controls.Add(_presetCard);
        _split.Panel2.Controls.Add(_rightSplit);

        Controls.Add(_split);
        Controls.Add(_toolbarCard);
    }

    private void SelectDevice(SrmDeviceRuntime? device)
    {
        _current = device;
        _lastRenderedRevision = -1;

        bool hasDevice = device is not null;
        _byteOffset.Enabled = hasDevice;
        _bitIndex.Enabled = hasDevice;
        _setBitButton.Enabled = hasDevice;
        _clearBitButton.Enabled = hasDevice;
        _clearAllButton.Enabled = hasDevice;
        _presetGrid.Enabled = hasDevice;

        if (device is not null)
        {
            _byteOffset.Maximum = Math.Max(0, device.AlarmAreaLength - 1);
            RenderCurrentDevice();
        }
        else
        {
            _activeList.Items.Clear();
            _rawBox.Clear();
            _statusLabel.Text = "无可用堆垛机";
            UpdateStatusTone();
        }
    }

    private void RenderCurrentDevice()
    {
        if (_current is null)
        {
            return;
        }

        _lastRenderedRevision = _current.AlarmRevision;
        byte[] bytes = _current.ReadAlarmBytes();
        IReadOnlyList<SrmAlarmBit> activeBits = _current.GetActiveAlarmBits();

        _loadingGrid = true;
        try
        {
            for (int i = 0; i < SrmAlarmCatalog.BuiltIn.Count && i < _presetGrid.Rows.Count; i++)
            {
                SrmAlarmDefinition def = SrmAlarmCatalog.BuiltIn[i];
                bool isOn = def.ByteOffset < bytes.Length && (bytes[def.ByteOffset] & (1 << def.BitIndex)) != 0;
                _presetGrid.Rows[i].Cells[ColActive].Value = isOn;
            }
        }
        finally
        {
            _loadingGrid = false;
        }

        _activeList.BeginUpdate();
        try
        {
            _activeList.Items.Clear();
            if (activeBits.Count == 0)
            {
                _activeList.Items.Add("（当前无活跃报警位）");
            }
            else
            {
                foreach (SrmAlarmBit bit in activeBits)
                {
                    SrmAlarmDefinition? def = SrmAlarmCatalog.Find(bit.ByteOffset, bit.BitIndex);
                    string desc = def is null ? "自定义报警位" : $"{def.Code} {def.Name}";
                    _activeList.Items.Add(new ActiveBitItem(bit, $"Byte {bit.ByteOffset:00}.Bit {bit.BitIndex}  {desc}"));
                }
            }
        }
        finally
        {
            _activeList.EndUpdate();
        }

        string dump = HexFormat.FormatDump(bytes);
        if (!string.Equals(_rawBox.Text, dump, StringComparison.Ordinal))
        {
            _rawBox.Text = dump;
        }

        _statusLabel.Text = activeBits.Count == 0
            ? $"正常（0 个活跃报警 · 报警区 {_current.AlarmAreaLength}B）"
            : $"活跃报警 {activeBits.Count} 位（已同步至 {FormatTransportChannel(_current)}）";
        UpdateStatusTone();
    }

    private void UpdateStatusTone()
    {
        bool hasActive = _current is not null && _current.HasActiveAlarms;
        _statusLabel.ForeColor = hasActive ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Muted;
    }

    private void OnPresetCellValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (_loadingGrid || _current is null || e.ColumnIndex != ColActive || e.RowIndex < 0 || e.RowIndex >= SrmAlarmCatalog.BuiltIn.Count)
        {
            return;
        }

        SrmAlarmDefinition def = SrmAlarmCatalog.BuiltIn[e.RowIndex];
        bool active = _presetGrid.Rows[e.RowIndex].Cells[ColActive].Value is true;
        _current.SetAlarmBit(def.ByteOffset, def.BitIndex, active);
        RenderCurrentDevice();
    }

    private void SetCustomBit(bool active)
    {
        if (_current is null)
        {
            return;
        }

        int byteOffset = (int)_byteOffset.Value;
        int bitIndex = (int)_bitIndex.Value;
        if (!_current.SetAlarmBit(byteOffset, bitIndex, active))
        {
            MessageBox.Show(
                this,
                $"报警位 Byte {byteOffset}.Bit {bitIndex} 超出当前设备报警区范围（0..{_current.AlarmAreaLength - 1}）。",
                "偏移越界",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        RenderCurrentDevice();
    }

    private void OnPresetCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.ColumnIndex != ColActive || e.RowIndex < 0 || e.Graphics is null)
        {
            return;
        }

        UiTheme.Palette palette = UiTheme.Colors;
        bool isSelected = (e.State & DataGridViewElementStates.Selected) != 0;
        bool isChecked = e.Value is true;
        bool isEnabled = _presetGrid.Enabled;

        Color cellBack = isSelected ? palette.Selection : palette.Surface;
        using (var backBrush = new SolidBrush(cellBack))
        {
            e.Graphics.FillRectangle(backBrush, e.CellBounds);
        }

        using (var linePen = new Pen(palette.Line))
        {
            e.Graphics.DrawLine(linePen, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
        }

        const int boxSize = 15;
        int bx = e.CellBounds.X + (e.CellBounds.Width - boxSize) / 2;
        int by = e.CellBounds.Y + (e.CellBounds.Height - boxSize) / 2;
        var boxRect = new Rectangle(bx, by, boxSize, boxSize);

        System.Drawing.Drawing2D.SmoothingMode prevMode = e.Graphics.SmoothingMode;
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = UiTheme.CreateRoundedRect(boxRect, 3))
        {
            Color fill = !isEnabled
                ? palette.DisabledBack
                : isChecked
                    ? palette.Accent
                    : (UiTheme.IsDark ? palette.Panel : palette.Surface);
            Color border = !isEnabled
                ? palette.Line
                : isChecked
                    ? palette.Accent
                    : palette.BorderStrong;

            using var fillBrush = new SolidBrush(fill);
            using var borderPen = new Pen(border, 1.2f);
            e.Graphics.FillPath(fillBrush, path);
            e.Graphics.DrawPath(borderPen, path);
        }

        if (isChecked)
        {
            Color checkColor = isEnabled ? palette.OnAccent : palette.DisabledFore;
            using var checkPen = new Pen(checkColor, 1.9f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
            };
            e.Graphics.DrawLines(checkPen,
            [
                new Point(boxRect.Left + 3, boxRect.Top + boxRect.Height / 2),
                new Point(boxRect.Left + boxRect.Width / 2 - 1, boxRect.Bottom - 4),
                new Point(boxRect.Right - 3, boxRect.Top + 4),
            ]);
        }

        e.Graphics.SmoothingMode = prevMode;
        e.Handled = true;
    }

    private void ClearAllAlarms()
    {
        if (_current is null)
        {
            return;
        }

        DialogResult confirm = MessageBox.Show(
            FindForm(),
            $"确定要一键清空堆垛机「{_current.DeviceId}」的全部活跃报警位吗？",
            "确认清空报警",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.OK)
        {
            return;
        }

        _current.ClearAlarmBitmap();
        RenderCurrentDevice();
    }

    private void OnActiveListDoubleClick(object? sender, EventArgs e)
    {
        if (_current is null || _activeList.SelectedItem is not ActiveBitItem item)
        {
            return;
        }

        _current.SetAlarmBit(item.Bit.ByteOffset, item.Bit.BitIndex, active: false);
        RenderCurrentDevice();
    }

    private static string FormatDeviceLabel(SrmDeviceRuntime device)
        => $"{device.DeviceId}（{FormatTransportChannel(device)}）";

    private static string FormatTransportChannel(SrmDeviceRuntime device)
    {
        if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } s7)
        {
            return $"S7 DB{s7.Alarm.DbNumber}.{s7.Alarm.ByteOffset}";
        }

        if (device.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase) && device.Config.ModbusSrm is { } modbus)
        {
            return $"Modbus @{modbus.AlarmByteOffset}";
        }

        return $"Socket 端口 {device.Ports.Alarm}";
    }

    private sealed record ActiveBitItem(SrmAlarmBit Bit, string Label)
    {
        public override string ToString() => Label;
    }
}
