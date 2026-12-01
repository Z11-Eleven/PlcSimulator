using PlcSimulator.App.Shared;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机点位监视表：按逻辑区（command / status / alarm）逐字段显示与在线修改字节/位映射值，
/// 并支持一键「发送当前指令区」触发状态机执行。
/// </summary>
public sealed class SrmPointMonitorView : UserControl
{
    private const int ColumnDevice = 0;
    private const int ColumnArea = 1;
    private const int ColumnField = 2;
    private const int ColumnOffset = 3;
    private const int ColumnKind = 4;
    private const int ColumnValue = 5;
    private const int ColumnChanged = 6;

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
    private readonly BufferedDataGridView _grid = new();

    private readonly List<SrmPointRow> _allRows = [];
    private readonly List<SrmPointRow> _rows = [];
    private readonly Dictionary<SrmPointRow, DateTime> _lastChanged = [];
    private readonly List<SrmDeviceRange> _deviceRanges = [];
    private readonly List<SrmDeviceRuntime> _devices = [];

    public SrmPointMonitorView()
    {
        Dock = DockStyle.Fill;
        Font = UiTheme.UiFont;
        BuildToolbarAndGrid();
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
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.MutedLabel(_countLabel);
        UiTheme.AccentButton(_submitCommandButton);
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
        _deviceFilter.SelectedIndexChanged += (_, _) => ApplyFilter();
        _areaFilter.SelectedIndexChanged += (_, _) => ApplyFilter();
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

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 90, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "逻辑区", FillWeight = 75, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "字段", FillWeight = 155, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "字节偏移（区基址+相对）", FillWeight = 125, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "类型", FillWeight = 95, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前值（可编辑）", FillWeight = 130, ReadOnly = false });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "最后变更", FillWeight = 90, ReadOnly = true });

        _grid.CellValueNeeded += OnCellValueNeeded;
        _grid.CellEndEdit += OnCellEndEdit;
        _grid.CellFormatting += OnCellFormatting;
        _grid.DataError += (_, e) => e.ThrowException = false;

        Controls.Add(_grid);
        Controls.Add(_toolbarCard);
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
        else if (e.ColumnIndex is ColumnOffset or ColumnChanged)
        {
            e.CellStyle.ForeColor = UiTheme.Colors.Muted;
        }
    }

    private void OnSubmitCommandClick(object? sender, EventArgs e)
    {
        SrmDeviceRuntime? target = ResolveTargetDevice();
        if (target is null)
        {
            MessageBox.Show(this, "请先在左上角下拉框选择一台堆垛机（或在列表中选中它的任意行）。", "未选择设备", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!target.SubmitCurrentCommandArea())
        {
            MessageBox.Show(this, $"设备 {target.DeviceId} 的当前指令区未能解析出有效指令。", "下发无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private SrmDeviceRuntime? ResolveTargetDevice()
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
