using PlcSimulator.App.Shared;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Conveyor;

/// <summary>
/// 点位监视表：逐字段显示每个站台的当前值，可直接改值（相当于代替 WCS 下发）。
/// 支持连续切片、离散字节（ByteIndices）、位字段（Bit）以及只读组合视图（IsViewOnly）。
/// </summary>
public sealed class PointMonitorView : UserControl
{
    private const int ColumnDevice = 0;
    private const int ColumnStation = 1;
    private const int ColumnField = 2;
    private const int ColumnOffset = 3;
    private const int ColumnRegister = 4;
    private const int ColumnKind = 5;
    private const int ColumnValue = 6;
    private const int ColumnIncoming = 7;
    private const int ColumnChanged = 8;

    private static readonly Dictionary<string, string> FieldDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tasknum"] = "任务号",
        ["goodstype"] = "货物类型",
        ["from"] = "起始站台",
        ["to"] = "目标站台",
        ["heartbeat"] = "心跳",
        ["barcode"] = "条码",
        ["status"] = "设备状态",
        ["ack"] = "回执",
        ["autoManual"] = "手自动",
        ["fault"] = "故障",
        ["loaded"] = "载货",
        ["auto"] = "自动",
    };

    private readonly BufferedDataGridView _grid = new();
    private readonly DeviceSearchBar _search = new();
    private readonly List<PointRow> _allRows = [];
    private readonly List<PointRow> _rows = [];
    private readonly Dictionary<PointRow, DateTime> _lastChanged = [];
    private readonly List<DeviceRange> _deviceRanges = [];
    private SimulatorHost? _host;

    public PointMonitorView()
    {
        Dock = DockStyle.Fill;
        BuildGrid();
        _search.QueryChanged += (_, _) => ApplyFilter();
        Controls.Add(_search);
    }

    public void Bind(SimulatorHost host)
    {
        _host = host;
        _allRows.Clear();
        _lastChanged.Clear();
        _deviceRanges.Clear();

        foreach (DeviceRuntime device in host.Devices)
        {
            foreach (StationRuntime station in device.Stations)
            {
                foreach (ProtocolFieldConfig field in station.EnumerateProtocolFields())
                {
                    bool isReadField = device.ProtocolDefinition.TryGetField("read", field.Name, out _);
                    _allRows.Add(new PointRow(device, station, field, isReadField));
                }
            }
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        // 结束当前编辑后再换行映射，确保写入仍落到编辑时的站台。
        _grid.EndEdit();
        _grid.CurrentCell = null;
        _grid.RowCount = 0;
        _rows.Clear();
        _deviceRanges.Clear();

        foreach (IGrouping<DeviceRuntime, PointRow> group in _allRows.GroupBy(static row => row.Device))
        {
            int start = _rows.Count;
            _rows.AddRange(group.Where(row => _search.Matches(row.Station)));
            _deviceRanges.Add(new DeviceRange(group.Key, start, _rows.Count - start));
        }

        _grid.RowCount = _rows.Count;
        _grid.Invalidate();
        _search.ShowResult(_rows.Count, _allRows.Count, "个点位");
    }

    /// <summary>按数据区的脏区刷新受影响的行，其余行不动。</summary>
    public void RefreshDirty()
    {
        if (_host is null || _grid.IsCurrentCellInEditMode)
        {
            return;
        }

        foreach (DeviceRange range in _deviceRanges)
        {
            List<(int Start, int End)> readDirty = range.Device.Space.TakeDirtyRanges();
            List<(int Start, int End)> writeDirty = ReferenceEquals(range.Device.WriteSpace, range.Device.Space)
                ? readDirty
                : range.Device.WriteSpace.TakeDirtyRanges();

            if (readDirty.Count == 0 && writeDirty.Count == 0)
            {
                continue;
            }

            DateTime now = DateTime.Now;
            int end = range.RowStart + range.RowCount;

            for (int index = range.RowStart; index < end; index++)
            {
                PointRow row = _rows[index];
                bool dirty = false;

                if (row.IsReadField)
                {
                    dirty = OverlapsField(readDirty, row.Station.ByteOffset, row.Field);
                }
                else
                {
                    dirty = OverlapsField(writeDirty, row.Station.WriteByteOffset, row.Field);
                }

                if (!dirty
                    && row.IsReadField
                    && row.Device.ProtocolDefinition.TryGetFieldWithFallback("write", row.Field.Name, out ProtocolFieldConfig writeField, out _))
                {
                    dirty = OverlapsField(writeDirty, row.Station.WriteByteOffset, writeField);
                }

                if (dirty)
                {
                    _lastChanged[row] = now;
                    _grid.InvalidateRow(index);
                }
            }
        }
    }

    public void Reset()
    {
        _lastChanged.Clear();
        _grid.Invalidate();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _grid.ColumnHeadersHeight = UiTheme.Scale(40, _grid);
        _grid.Invalidate();
    }

    private static bool OverlapsField(List<(int Start, int End)> ranges, int stationBaseOffset, ProtocolFieldConfig field)
    {
        if (ranges.Count == 0)
        {
            return false;
        }

        foreach (int relByte in field.ResolvePhysicalByteOffsets())
        {
            int abs = stationBaseOffset + relByte;
            foreach ((int rangeStart, int rangeEnd) in ranges)
            {
                if (rangeStart <= abs && rangeEnd > abs)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string DisplayName(ProtocolFieldConfig field)
    {
        if (!string.IsNullOrWhiteSpace(field.DisplayName)
            && !string.Equals(field.DisplayName, field.Name, StringComparison.OrdinalIgnoreCase))
        {
            return $"{field.DisplayName}（{field.Name}）";
        }

        return FieldDisplayNames.TryGetValue(field.Name, out string? name)
            ? $"{name}（{field.Name}）"
            : field.Name;
    }

    private static string FormatS7Offset(int readBaseOffset, ProtocolFieldConfig field)
    {
        string bytePart = field.ByteIndices is { Count: > 0 } indices
            ? $"{readBaseOffset}+[{string.Join(",", indices)}]"
            : (readBaseOffset + field.ByteOffset).ToString();

        return field.DataType == FieldKind.Bit && field.BitIndex is int bit
            ? $"{bytePart} (bit {bit})"
            : bytePart;
    }

    private static string FormatOffset(PointRow row)
    {
        int baseOffset = row.IsReadField ? row.Station.ByteOffset : row.Station.WriteByteOffset;
        ProtocolFieldConfig field = row.Field;

        string bytePart = field.ByteIndices is { Count: > 0 } indices
            ? $"{baseOffset}+[{string.Join(",", indices)}]"
            : (baseOffset + field.ByteOffset).ToString();

        if (field.DataType == FieldKind.Bit && field.BitIndex is int bit)
        {
            return $"{bytePart} (bit {bit})";
        }

        return bytePart;
    }

    private static string FormatRegister(PointRow row)
    {
        int baseOffset = row.IsReadField ? row.Station.ByteOffset : row.Station.WriteByteOffset;
        int firstRel = row.Field.ByteIndices is { Count: > 0 } indices ? indices[0] : row.Field.ByteOffset;
        return ((baseOffset + firstRel) / 2).ToString();
    }

    private static string FormatKind(ProtocolFieldConfig field)
    {
        string type = field.DataType == FieldKind.Bit
            ? $"Bit({field.BitContainer})"
            : (field.DataType is FieldKind.Ascii or FieldKind.Hex ? $"{field.DataType}[{field.EffectiveSizeInBytes}]" : field.DataType.ToString());
        return field.IsViewOnly ? $"{type} (只读视图)" : type;
    }

    private void BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.RowHeadersWidth = 64;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
        _grid.ColumnHeadersHeight = UiTheme.Scale(40, _grid);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 100, MinimumWidth = 128 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "站台", FillWeight = 64, MinimumWidth = 64 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "字段", FillWeight = 150, MinimumWidth = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "字节偏移", FillWeight = 95, MinimumWidth = 84 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "寄存器 / DB", FillWeight = 110, MinimumWidth = 100 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "类型", FillWeight = 95, MinimumWidth = 76 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前值（WCS 读到）", FillWeight = 150, MinimumWidth = 120 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "写入侧释义（状态机读到）",
            FillWeight = 150,
            MinimumWidth = 120,
            ReadOnly = true,
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "最后变更", FillWeight = 100, MinimumWidth = 92, ReadOnly = true });

        _grid.Columns[ColumnValue].ReadOnly = false;
        _grid.Columns[ColumnChanged].ReadOnly = true;

        _grid.CellValueNeeded += OnCellValueNeeded;
        _grid.CellEndEdit += OnCellEndEdit;
        _grid.CellFormatting += OnCellFormatting;
        _grid.DataError += (_, e) => e.ThrowException = false;

        Controls.Add(_grid);
    }

    private void OnCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        PointRow row = _rows[e.RowIndex];

        e.Value = e.ColumnIndex switch
        {
            ColumnDevice => row.Device.Config.Id,
            ColumnStation => row.Station.IsAlias
                ? $"{row.Station.StationNo}（共用 {row.Station.PrimaryStationNo}）"
                : row.Station.StationNo,
            ColumnField => DisplayName(row.Field),
            ColumnOffset => row.Station.Config.S7 is { } s7Map
                ? FormatS7Offset(s7Map.Read.ByteOffset, row.Field)
                : FormatOffset(row),
            ColumnRegister => row.Station.Config.S7 is { } dbMap
                ? $"DB{dbMap.Read.DbNumber}.{dbMap.Read.ByteOffset + (row.Field.ByteIndices is { Count: > 0 } idx ? idx[0] : row.Field.ByteOffset)}"
                : FormatRegister(row),
            ColumnKind => FormatKind(row.Field),
            ColumnValue => FormatValue(row),
            ColumnIncoming => FormatIncomingValue(row),
            ColumnChanged => _lastChanged.TryGetValue(row, out DateTime changed)
                ? changed.ToString("HH:mm:ss.fff")
                : string.Empty,
            _ => null,
        };
    }

    private void OnCellEndEdit(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.ColumnIndex != ColumnValue || e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        PointRow row = _rows[e.RowIndex];
        string text = _grid.Rows[e.RowIndex].Cells[ColumnValue].Value?.ToString() ?? string.Empty;

        try
        {
            ApplyValue(row, text);
            _lastChanged[row] = DateTime.Now;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"无法写入该字段：{ex.Message}",
                "写入失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        _grid.InvalidateRow(e.RowIndex);
    }

    private static string FormatValue(PointRow row)
    {
        try
        {
            return row.IsReadField
                ? row.Station.ReadFieldText("read", row.Field)
                : row.Station.ReadFieldText("write", row.Field);
        }
        catch (InvalidOperationException)
        {
            return "-";
        }
    }

    /// <summary>
    /// 状态机实际读到的值（写入侧口径）。与「当前值」（WCS 读到的值）不一致时会被高亮，
    /// 提示两个口径对不上——字节序错位或分块读写不同步时就表现为这种差异。
    /// </summary>
    private static string FormatIncomingValue(PointRow row)
    {
        if (!row.IsReadField)
        {
            return string.Empty;
        }

        if (!row.Device.ProtocolDefinition.TryGetFieldWithFallback("write", row.Field.Name, out ProtocolFieldConfig field, out _))
        {
            return string.Empty;
        }

        try
        {
            return row.Station.ReadFieldText("write", field);
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static void ApplyValue(PointRow row, string text)
    {
        if (row.Field.IsViewOnly)
        {
            throw new InvalidOperationException("该字段为只读组合视图，请直接修改对应的独立字节或位字段。");
        }

        if (!row.IsReadField)
        {
            throw new InvalidOperationException("该字段属于 WCS 写入侧，请通过站台状态面板手动注入。");
        }

        if (!row.Station.TryWriteFieldText("read", row.Field, text, out string error))
        {
            throw new InvalidOperationException(error);
        }
    }

    private void OnCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count)
        {
            return;
        }

        // 两个口径对不上时优先标出来：这是最需要人注意的情况。
        if (e.ColumnIndex is ColumnValue or ColumnIncoming)
        {
            PointRow row = _rows[e.RowIndex];
            if (row.IsReadField)
            {
                string readSide = FormatValue(row);
                string writeSide = FormatIncomingValue(row);

                if (writeSide.Length > 0 && !string.Equals(readSide, writeSide, StringComparison.Ordinal))
                {
                    if (e.CellStyle is not null)
                    {
                        UiTheme.Colors.Error.Apply(e.CellStyle);
                    }
                    return;
                }
            }
        }

        if (!_lastChanged.TryGetValue(_rows[e.RowIndex], out DateTime changed)
            || (DateTime.Now - changed).TotalMilliseconds > 800)
        {
            if (e.CellStyle is not null)
            {
                PointRow row = _rows[e.RowIndex];
                if (e.ColumnIndex == ColumnValue && (row.Field.IsViewOnly || !row.IsReadField))
                {
                    e.CellStyle.ForeColor = UiTheme.Colors.Muted;
                }
                else if (e.ColumnIndex is ColumnOffset or ColumnRegister or ColumnChanged)
                {
                    e.CellStyle.ForeColor = UiTheme.Colors.Muted;
                }
            }
            return;
        }

        if (e.CellStyle is not null)
        {
            UiTheme.Colors.Warning.Apply(e.CellStyle);
        }
    }

    private sealed record DeviceRange(DeviceRuntime Device, int RowStart, int RowCount);

    private sealed record PointRow(
        DeviceRuntime Device,
        StationRuntime Station,
        ProtocolFieldConfig Field,
        bool IsReadField);
}
