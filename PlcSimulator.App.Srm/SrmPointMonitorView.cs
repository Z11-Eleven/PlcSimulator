using PlcSimulator.App.Shared;
using PlcSimulator.Core;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机点位/帧监视表：
/// 上屏按逻辑区（command / status / alarm）逐字段显示传输映射地址与在线编辑，
/// 下屏实时展示所选逻辑区的原始字节（Hex + ASCII）转储并支持复制。
/// </summary>
public sealed class SrmPointMonitorView : UserControl
{
    private const int ColumnDevice = 0;
    private const int ColumnArea = 1;
    private const int ColumnField = 2;
    private const int ColumnOffset = 3;
    private const int ColumnTransportAddr = 4;
    private const int ColumnKind = 5;
    private const int ColumnValue = 6;
    private const int ColumnChanged = 7;

    private static readonly string[] OrderedAreas = ["command", "status", "alarm"];

    private readonly CardPanel _toolbarCard = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        UseSurfaceBackground = false,
        Padding = new Padding(8, 6, 8, 6),
        Margin = new Padding(0, 0, 0, 6),
    };
    private readonly ComboBox _deviceFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(0, 2, 10, 0) };
    private readonly ComboBox _areaFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120, Margin = new Padding(0, 2, 10, 0) };
    private readonly TextBox _searchBox = new() { Width = 190, PlaceholderText = "搜索字段名或设备 (Esc 清除)…", Margin = new Padding(0, 2, 6, 0) };
    private readonly Button _clearFilterButton = new() { Text = "清除", Width = 62, Height = 26, Margin = new Padding(0, 1, 10, 0) };
    private readonly Button _submitCommandButton = new() { Text = "发送当前指令区", Width = 124, Height = 28, Margin = new Padding(0, 0, 12, 0) };
    private readonly Label _countLabel = new() { AutoSize = true, Margin = new Padding(4, 6, 4, 0) };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    private readonly BufferedDataGridView _grid = new();

    private readonly Panel _rawPanel = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 0) };
    private readonly ToolStrip _rawStrip = new() { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
    private readonly ToolStripLabel _rawTitle = new("原始字节（选择设备与逻辑区查看）");
    private readonly ToolStripComboBox _rawAreaCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly ToolStripButton _copyHexButton = new("复制完整 Hex") { Alignment = ToolStripItemAlignment.Right };
    private readonly ToolStripButton _copyDumpButton = new("复制 Hex+ASCII") { Alignment = ToolStripItemAlignment.Right };
    private readonly CardPanel _rawCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly TextBox _rawBox = new();

    private readonly List<SrmPointRow> _allRows = [];
    private readonly List<SrmPointRow> _rows = [];
    private readonly Dictionary<SrmPointRow, DateTime> _lastChanged = [];
    private readonly List<SrmDeviceRange> _deviceRanges = [];
    private readonly List<SrmDeviceRuntime> _devices = [];

    private bool _splitInitialized;
    private byte[] _lastRawBytes = [];
    private SrmDeviceRuntime? _lastRawDevice;
    private string _lastRawArea = string.Empty;
    private long _lastRawSpaceVersion = -1;
    private long _lastRawAlarmRevision = -1;

    public SrmPointMonitorView()
    {
        Dock = DockStyle.Fill;
        Font = UiTheme.UiFont;
        BuildToolbarAndGrid();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_split, 150, 110, ratio: 0.66, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }
    }

    public void Bind(SimulatorHost host)
    {
        _allRows.Clear();
        _lastChanged.Clear();
        _deviceRanges.Clear();
        _devices.Clear();
        _devices.AddRange(host.SrmDevices);

        _deviceFilter.Items.Clear();
        _deviceFilter.Items.Add("全部设备");
        foreach (SrmDeviceRuntime srm in host.SrmDevices)
        {
            _deviceFilter.Items.Add(srm.DeviceId);

            foreach (string area in OrderedAreas)
            {
                foreach (ProtocolFieldConfig field in srm.ProtocolDefinition.GetFields(area))
                {
                    _allRows.Add(new SrmPointRow(srm, area, field));
                }
            }
        }

        _deviceFilter.SelectedIndex = 0;
        _areaFilter.SelectedIndex = 0;
        ApplyFilter();
        RefreshRawDump(force: true);
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.MutedLabel(_countLabel);
        UiTheme.AccentButton(_submitCommandButton);
        _rawTitle.ForeColor = UiTheme.Colors.Muted;
        _rawBox.BorderStyle = BorderStyle.None;
        _rawBox.BackColor = UiTheme.Colors.Surface;
        _rawBox.ForeColor = UiTheme.Colors.Text;
        _grid.Invalidate();
    }

    public void RefreshDirty()
    {
        if (_grid.IsCurrentCellInEditMode)
        {
            return;
        }

        foreach (SrmDeviceRange range in _deviceRanges)
        {
            List<(int Start, int End)> dirty = range.Device.Space.TakeDirtyRanges();
            if (dirty.Count == 0)
            {
                continue;
            }

            DateTime now = DateTime.Now;
            int end = range.RowStart + range.RowCount;

            for (int i = range.RowStart; i < end; i++)
            {
                SrmPointRow row = _rows[i];
                (int baseOffset, _) = row.Device.ResolveAreaRange(row.Area);
                if (OverlapsField(dirty, baseOffset, row.Field))
                {
                    _lastChanged[row] = now;
                    _grid.InvalidateRow(i);
                }
            }
        }

        // 独立检测原始字节预览目标设备的 Space.Version / AlarmRevision，不受上方过滤结果为空影响。
        RefreshRawDump(force: false);
    }

    private void BuildToolbarAndGrid()
    {
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
        };

        _areaFilter.Items.AddRange(["全部区域", "command", "status", "alarm"]);
        _deviceFilter.SelectedIndexChanged += (_, _) =>
        {
            ApplyFilter();
            RefreshRawDump(force: true);
        };
        _areaFilter.SelectedIndexChanged += (_, _) =>
        {
            ApplyFilter();
            if (_areaFilter.SelectedIndex > 0 && _areaFilter.SelectedItem is string area)
            {
                _rawAreaCombo.SelectedItem = area;
            }

            RefreshRawDump(force: true);
        };
        _searchBox.TextChanged += (_, _) => ApplyFilter();
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _searchBox.TextLength > 0)
            {
                _searchBox.Clear();
                e.SuppressKeyPress = true;
            }
        };
        _clearFilterButton.Click += (_, _) =>
        {
            _searchBox.Clear();
            if (_deviceFilter.Items.Count > 0) _deviceFilter.SelectedIndex = 0;
            if (_areaFilter.Items.Count > 0) _areaFilter.SelectedIndex = 0;
        };
        _submitCommandButton.Click += OnSubmitCommandClick;

        toolbar.Controls.Add(new Label { Text = "设备", AutoSize = true, Margin = new Padding(2, 6, 6, 0) });
        toolbar.Controls.Add(_deviceFilter);
        toolbar.Controls.Add(new Label { Text = "逻辑区", AutoSize = true, Margin = new Padding(2, 6, 6, 0) });
        toolbar.Controls.Add(_areaFilter);
        toolbar.Controls.Add(new Label { Text = "过滤", AutoSize = true, Margin = new Padding(2, 6, 6, 0) });
        toolbar.Controls.Add(_searchBox);
        toolbar.Controls.Add(_clearFilterButton);
        toolbar.Controls.Add(_submitCommandButton);
        toolbar.Controls.Add(_countLabel);

        _toolbarCard.Controls.Add(toolbar);

        _grid.Dock = DockStyle.Fill;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 82, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "逻辑区", FillWeight = 70, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "字段", FillWeight = 148, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "数据区偏移", FillWeight = 108, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "传输地址映射", FillWeight = 126, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "类型", FillWeight = 88, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前值（可编辑）", FillWeight = 128, ReadOnly = false });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "最后变更", FillWeight = 86, ReadOnly = true });

        _grid.CellValueNeeded += OnCellValueNeeded;
        _grid.CellEndEdit += OnCellEndEdit;
        _grid.CellFormatting += OnCellFormatting;
        _grid.CurrentCellChanged += OnCurrentCellChanged;
        _grid.DataError += (_, e) => e.ThrowException = false;

        _rawAreaCombo.Items.AddRange(["command", "status", "alarm"]);
        _rawAreaCombo.SelectedIndex = 1; // 默认看状态区
        _rawAreaCombo.SelectedIndexChanged += (_, _) => RefreshRawDump(force: true);
        _copyHexButton.Click += (_, _) => CopyRaw(asDump: false);
        _copyDumpButton.Click += (_, _) => CopyRaw(asDump: true);

        _rawStrip.Items.Add(new ToolStripLabel("原始区"));
        _rawStrip.Items.Add(_rawAreaCombo);
        _rawStrip.Items.Add(new ToolStripSeparator());
        _rawStrip.Items.Add(_rawTitle);
        _rawStrip.Items.Add(_copyDumpButton);
        _rawStrip.Items.Add(_copyHexButton);

        _rawBox.Dock = DockStyle.Fill;
        _rawBox.Multiline = true;
        _rawBox.ReadOnly = true;
        _rawBox.WordWrap = false;
        _rawBox.ScrollBars = ScrollBars.Both;
        _rawBox.Font = UiTheme.MonoFont;

        _rawCard.Controls.Add(_rawBox);
        _rawPanel.Controls.Add(_rawCard);
        _rawPanel.Controls.Add(_rawStrip);

        _split.Panel1.Controls.Add(_grid);
        _split.Panel2.Controls.Add(_rawPanel);

        Controls.Add(_split);
        Controls.Add(_toolbarCard);
    }

    private void OnCurrentCellChanged(object? sender, EventArgs e)
    {
        if (_grid.CurrentCell is { RowIndex: >= 0 } cell && cell.RowIndex < _rows.Count)
        {
            SrmPointRow row = _rows[cell.RowIndex];
            if (!string.Equals(_rawAreaCombo.SelectedItem?.ToString(), row.Area, StringComparison.OrdinalIgnoreCase))
            {
                _rawAreaCombo.SelectedItem = row.Area;
            }
            else
            {
                RefreshRawDump(force: true);
            }
        }
    }

    private void RefreshRawDump(bool force)
    {
        SrmDeviceRuntime? device = ResolveRawPreviewDevice();
        string area = _rawAreaCombo.SelectedItem?.ToString() ?? "status";

        if (device is null)
        {
            _lastRawDevice = null;
            _lastRawArea = string.Empty;
            _lastRawSpaceVersion = -1;
            _lastRawAlarmRevision = -1;
            _lastRawBytes = [];
            _rawTitle.Text = "原始字节（请先选择一台堆垛机）";
            _rawBox.Clear();
            return;
        }

        long spaceVersion = device.Space.Version;
        long alarmRevision = device.AlarmRevision;
        if (!force
            && ReferenceEquals(device, _lastRawDevice)
            && string.Equals(area, _lastRawArea, StringComparison.OrdinalIgnoreCase)
            && spaceVersion == _lastRawSpaceVersion
            && alarmRevision == _lastRawAlarmRevision)
        {
            return;
        }

        _lastRawDevice = device;
        _lastRawArea = area;
        _lastRawSpaceVersion = spaceVersion;
        _lastRawAlarmRevision = alarmRevision;

        byte[] bytes = device.ReadAreaBytes(area);
        if (!force && bytes.AsSpan().SequenceEqual(_lastRawBytes))
        {
            return;
        }

        _lastRawBytes = bytes;
        _rawTitle.Text = $"{device.DeviceId} · {area} · {FormatAreaTransportHeader(device, area)} · 共 {bytes.Length} 字节";
        string dump = HexFormat.FormatDump(bytes);
        if (!string.Equals(_rawBox.Text, dump, StringComparison.Ordinal))
        {
            _rawBox.Text = dump;
        }
    }

    private void CopyRaw(bool asDump)
    {
        if (_lastRawBytes.Length == 0)
        {
            return;
        }

        string text = asDump ? HexFormat.FormatDump(_lastRawBytes) : HexFormat.ToHex(_lastRawBytes);
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            // 剪贴板占用时静默忽略。
        }
    }

    private void ApplyFilter()
    {
        _grid.EndEdit();
        _grid.CurrentCell = null;
        _grid.RowCount = 0;
        _rows.Clear();
        _deviceRanges.Clear();

        string? selectedDevice = _deviceFilter.SelectedIndex > 0 ? _deviceFilter.SelectedItem?.ToString() : null;
        string? selectedArea = _areaFilter.SelectedIndex > 0 ? _areaFilter.SelectedItem?.ToString() : null;
        string query = _searchBox.Text.Trim();

        foreach (IGrouping<SrmDeviceRuntime, SrmPointRow> group in _allRows.GroupBy(static r => r.Device))
        {
            if (selectedDevice is not null && !group.Key.DeviceId.Equals(selectedDevice, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int start = _rows.Count;
            foreach (SrmPointRow row in group)
            {
                if (selectedArea is not null && !row.Area.Equals(selectedArea, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (query.Length > 0
                    && !row.Field.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !row.Field.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !row.Device.DeviceId.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _rows.Add(row);
            }

            if (_rows.Count > start)
            {
                _deviceRanges.Add(new SrmDeviceRange(group.Key, start, _rows.Count - start));
            }
        }

        _grid.RowCount = _rows.Count;
        _grid.Invalidate();
        _countLabel.Text = $"显示 {_rows.Count} / {_allRows.Count} 个点位";
    }

    private void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        SrmPointRow row = _rows[e.RowIndex];
        e.Value = e.ColumnIndex switch
        {
            ColumnDevice => row.Device.DeviceId,
            ColumnArea => row.Area,
            ColumnField => string.IsNullOrWhiteSpace(row.Field.DisplayName)
                ? row.Field.Name
                : $"{row.Field.DisplayName}（{row.Field.Name}）",
            ColumnOffset => FormatOffset(row),
            ColumnTransportAddr => FormatTransportAddress(row),
            ColumnKind => FormatKind(row.Field),
            ColumnValue => row.Device.ReadFieldText(row.Area, row.Field),
            ColumnChanged => _lastChanged.TryGetValue(row, out DateTime dt) ? dt.ToString("HH:mm:ss.fff") : string.Empty,
            _ => null,
        };
    }

    private void OnCellEndEdit(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.ColumnIndex != ColumnValue || e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        SrmPointRow row = _rows[e.RowIndex];
        if (row.Field.IsViewOnly)
        {
            MessageBox.Show(this, "该字段为只读组合视图，请直接修改对应的独立字段或位字段。", "只读字段", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _grid.InvalidateRow(e.RowIndex);
            return;
        }

        string text = _grid.Rows[e.RowIndex].Cells[ColumnValue].Value?.ToString() ?? string.Empty;
        if (!row.Device.TryWriteFieldText(row.Area, row.Field, text, out string error))
        {
            MessageBox.Show(this, error, "写入失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            _lastChanged[row] = DateTime.Now;
            RefreshRawDump(force: true);
        }

        _grid.InvalidateRow(e.RowIndex);
    }

    private void OnCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count || e.CellStyle is null)
        {
            return;
        }

        SrmPointRow row = _rows[e.RowIndex];
        if (_lastChanged.TryGetValue(row, out DateTime changed)
            && (DateTime.Now - changed).TotalMilliseconds <= 800)
        {
            UiTheme.Colors.Warning.Apply(e.CellStyle);
            return;
        }

        if (e.ColumnIndex == ColumnArea)
        {
            e.CellStyle.ForeColor = row.Area switch
            {
                "command" => UiTheme.Colors.Active.Fore,
                "status" => UiTheme.Colors.Ready.Fore,
                "alarm" => UiTheme.Colors.Warning.Fore,
                _ => UiTheme.Colors.Text,
            };
        }
        else if (e.ColumnIndex == ColumnValue && row.Field.IsViewOnly)
        {
            e.CellStyle.ForeColor = UiTheme.Colors.Muted;
        }
        else if (e.ColumnIndex is ColumnOffset or ColumnTransportAddr or ColumnChanged)
        {
            e.CellStyle.ForeColor = UiTheme.Colors.Muted;
        }
    }

    private void OnSubmitCommandClick(object? sender, EventArgs e)
    {
        SrmDeviceRuntime? target = ResolveCommandTargetDevice();
        if (target is null)
        {
            MessageBox.Show(this, "多台堆垛机模式下请先在左上角下拉框明确选择一台设备，或在表格中选中该设备的任意行。", "未明确选择设备", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!target.SubmitCurrentCommandArea())
        {
            MessageBox.Show(this, $"设备 {target.DeviceId} 的当前指令区未能解析出有效指令。", "下发无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>指令下发目标：多设备且未明确选择时不静默回退到首台，防止误发指令。</summary>
    private SrmDeviceRuntime? ResolveCommandTargetDevice()
    {
        if (_deviceFilter.SelectedIndex > 0 && _deviceFilter.SelectedItem is string deviceId)
        {
            return _devices.FirstOrDefault(d => d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        }

        if (_grid.CurrentCell is not null && _grid.CurrentCell.RowIndex >= 0 && _grid.CurrentCell.RowIndex < _rows.Count)
        {
            return _rows[_grid.CurrentCell.RowIndex].Device;
        }

        return _devices.Count == 1 ? _devices[0] : null;
    }

    /// <summary>原始字节只读预览目标：未明确选中时默认预览首台设备。</summary>
    private SrmDeviceRuntime? ResolveRawPreviewDevice()
        => ResolveCommandTargetDevice() ?? (_devices.Count > 0 ? _devices[0] : null);

    private static string FormatOffset(SrmPointRow row)
    {
        (int baseOffset, _) = row.Device.ResolveAreaRange(row.Area);
        ProtocolFieldConfig field = row.Field;
        string relPart = field.ByteIndices is { Count: > 0 } indices
            ? $"[{string.Join(",", indices)}]"
            : field.ByteOffset.ToString();
        string text = $"{baseOffset}+{relPart}";
        return field.DataType == FieldKind.Bit && field.BitIndex is int bit
            ? $"{text} (bit {bit})"
            : text;
    }

    private static string FormatTransportAddress(SrmPointRow row)
    {
        int rel = row.Field.ByteIndices is { Count: > 0 } indices ? indices[0] : row.Field.ByteOffset;

        if (row.Device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && row.Device.Config.S7 is { } s7)
        {
            (int db, int baseOff) = row.Area switch
            {
                "command" => (s7.Command.DbNumber, s7.Command.ByteOffset + s7.CommandPayloadOffset),
                "alarm" => (s7.Alarm.DbNumber, s7.Alarm.ByteOffset),
                _ => (s7.Status.DbNumber, s7.Status.ByteOffset),
            };
            int addrByte = baseOff + rel;
            return row.Field.DataType == FieldKind.Bit && row.Field.BitIndex is int bit
                ? $"DB{db}.DBX{addrByte}.{bit}"
                : $"DB{db}.DBB{addrByte}";
        }

        if (row.Device.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
        {
            (int areaBase, _) = row.Device.ResolveAreaRange(row.Area);
            int abs = areaBase + rel;
            return $"Reg {abs / 2} (+{abs})";
        }

        (int port, int payloadOff) = row.Area switch
        {
            "command" => (row.Device.Ports.Command, row.Device.ProtocolDefinition.GetArea("command")?.PayloadOffset ?? SrmLayout.CommandPayloadOffset),
            "alarm" => (row.Device.Ports.Alarm, 0),
            _ => (row.Device.Ports.Status, 0),
        };
        return $"Port {port} +{payloadOff + rel}";
    }

    private static string FormatAreaTransportHeader(SrmDeviceRuntime device, string area)
    {
        if (device.Config.Protocol.Equals("S7", StringComparison.OrdinalIgnoreCase) && device.Config.S7 is { } s7)
        {
            return area switch
            {
                "command" => $"S7 DB{s7.Command.DbNumber}.{s7.Command.ByteOffset}（负载+{s7.CommandPayloadOffset}）",
                "alarm" => $"S7 DB{s7.Alarm.DbNumber}.{s7.Alarm.ByteOffset}",
                _ => $"S7 DB{s7.Status.DbNumber}.{s7.Status.ByteOffset}",
            };
        }

        if (device.Config.Protocol.Equals("Modbus", StringComparison.OrdinalIgnoreCase))
        {
            (int baseOff, _) = device.ResolveAreaRange(area);
            return $"Modbus 寄存器 {baseOff / 2}（字节 +{baseOff}）";
        }

        int port = area switch
        {
            "command" => device.Ports.Command,
            "alarm" => device.Ports.Alarm,
            _ => device.Ports.Status,
        };
        return $"Socket 端口 {port}";
    }

    private static string FormatKind(ProtocolFieldConfig field)
    {
        string type = field.DataType == FieldKind.Bit
            ? $"Bit({field.BitContainer})"
            : (field.DataType is FieldKind.Ascii or FieldKind.Hex ? $"{field.DataType}[{field.EffectiveSizeInBytes}]" : field.DataType.ToString());
        return field.IsViewOnly ? $"{type} (只读视图)" : type;
    }

    private static bool OverlapsField(List<(int Start, int End)> ranges, int areaBaseOffset, ProtocolFieldConfig field)
    {
        foreach (int rel in field.ResolvePhysicalByteOffsets())
        {
            int abs = areaBaseOffset + rel;
            foreach ((int start, int end) in ranges)
            {
                if (start <= abs && end > abs)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed record SrmDeviceRange(SrmDeviceRuntime Device, int RowStart, int RowCount);

    private sealed record SrmPointRow(SrmDeviceRuntime Device, string Area, ProtocolFieldConfig Field);
}
