using PlcSimulator.App.Shared;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机面板：每台一行，显示作业状态、工作模式、当前位置与两个货叉，
/// 提供搜索栏、状态筛选芯片以及打手动 / 置火警 / 复位按钮。
/// </summary>
public sealed class SrmStateView : UserControl
{
    private const int ColumnDevice = 0;
    private const int ColumnReport = 1;
    private const int ColumnMode = 2;
    private const int ColumnPosition = 3;
    private const int ColumnFork1 = 4;
    private const int ColumnFork2 = 5;
    private const int ColumnEvent = 6;
    private const int ColumnManual = 7;
    private const int ColumnFire = 8;
    private const int ColumnReset = 9;

    private const string FilterAll = "all";
    private const string FilterWorking = "working";
    private const string FilterIdle = "idle";
    private const string FilterManual = "manual";
    private const string FilterAlert = "alert";

    private readonly ToolStrip _searchStrip = new() { Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden };
    private readonly ToolStripTextBox _searchBox = new() { AutoSize = false, Width = 260 };
    private readonly ToolStripButton _clearSearchButton = new("清除搜索");
    private readonly ToolStripLabel _countLabel = new("显示 0 / 0 台堆垛机") { Alignment = ToolStripItemAlignment.Right };
    private readonly FilterChipBar _filterChips = new() { SelectionMode = true };
    private readonly BufferedDataGridView _grid = new();

    private SimulationEngine? _engine;
    private List<SrmMachine> _machines = [];
    private string _query = string.Empty;
    private string _activeChip = FilterAll;
    private int _hoverRow = -1;
    private int _hoverCol = -1;

    public SrmStateView()
    {
        Dock = DockStyle.Fill;
        BuildSearchAndChips();
        BuildGrid();

        Controls.Add(_grid);
        Controls.Add(_filterChips);
        Controls.Add(_searchStrip);
    }

    public void Bind(SimulatorHost host)
    {
        _engine = host.Engine;
        _machines = [.. host.Engine.DeviceMachines.OfType<SrmMachine>()];

        _grid.Rows.Clear();

        foreach (SrmMachine machine in _machines)
        {
            _grid.Rows.Add(
                machine.DeviceId + (machine.Runtime.Options.Interaction.Enabled ? "（联动）" : "（独立）"),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                ManualButtonText(machine.Manual),
                FireButtonText(machine.FireAlarm),
                "复位");
        }

        UpdateMachines();
        ApplyFilter(resetCursor: true);
    }

    /// <summary>按当前状态刷新各行。名字避开 <see cref="Control.Update"/>——那是强制重绘，语义完全不同。</summary>
    public void UpdateMachines()
    {
        int total = Math.Min(_machines.Count, _grid.Rows.Count);
        int workingCount = 0;
        int idleCount = 0;
        int manualCount = 0;
        int alertCount = 0;
        int visibleCount = 0;

        for (int i = 0; i < total; i++)
        {
            SrmMachine machine = _machines[i];
            SrmSnapshot snapshot = machine.Snapshot();
            SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
            (string modeText, UiTheme.Tone modeTone) = ModeDisplay(snapshot.FunctionMode, sem);
            DataGridViewRow row = _grid.Rows[i];

            bool isIdle = snapshot.FunctionReport == sem.Idle;
            bool isAlert = machine.Faulted || machine.FireAlarm || machine.Runtime.HasActiveAlarms;
            if (isIdle) idleCount++; else workingCount++;
            if (machine.Manual) manualCount++;
            if (isAlert) alertCount++;

            string reportText = ReportText(snapshot.FunctionReport, sem);
            string posText = snapshot.Position.ToChineseText();
            string fork1Text = ForkText(snapshot.Forks, 1);
            string fork2Text = ForkText(snapshot.Forks, 2);

            SetCell(row, ColumnReport, reportText);
            SetCell(row, ColumnMode, modeText);
            SetCell(row, ColumnPosition, posText);
            SetCell(row, ColumnFork1, fork1Text);
            SetCell(row, ColumnFork2, fork2Text);
            SetCell(row, ColumnEvent, snapshot.LastEvent);
            SetCell(row, ColumnManual, ManualButtonText(machine.Manual));
            SetCell(row, ColumnFire, FireButtonText(machine.FireAlarm));

            ReportTone(snapshot.FunctionReport, sem).Apply(row.Cells[ColumnReport].Style);
            modeTone.Apply(row.Cells[ColumnMode].Style);

            Color rowColor = machine.Manual
                ? UiTheme.Colors.Warning.Back
                : (isAlert ? UiTheme.Colors.Error.Back : UiTheme.Colors.Surface);
            if (row.DefaultCellStyle.BackColor != rowColor)
            {
                row.DefaultCellStyle.BackColor = rowColor;
            }

            if (row.DefaultCellStyle.ForeColor != UiTheme.Colors.Text)
            {
                row.DefaultCellStyle.ForeColor = UiTheme.Colors.Text;
            }

            if (row.DefaultCellStyle.SelectionBackColor != UiTheme.Colors.Selection)
            {
                row.DefaultCellStyle.SelectionBackColor = UiTheme.Colors.Selection;
            }

            if (row.DefaultCellStyle.SelectionForeColor != UiTheme.Colors.Text)
            {
                row.DefaultCellStyle.SelectionForeColor = UiTheme.Colors.Text;
            }

            bool match = MatchesFilter(machine, in snapshot, sem, isIdle, isAlert, posText, fork1Text, fork2Text);
            if (row.Visible != match)
            {
                if (!match && _grid.CurrentCell?.RowIndex == i)
                {
                    _grid.CurrentCell = null;
                }

                row.Visible = match;
            }

            if (match)
            {
                visibleCount++;
            }
        }

        _filterChips.UpdateChip(FilterAll, $"全部 ({total})");
        _filterChips.UpdateChip(FilterWorking, $"作业中 ({workingCount})");
        _filterChips.UpdateChip(FilterIdle, $"空闲 ({idleCount})");
        _filterChips.UpdateChip(FilterManual, $"手动 ({manualCount})");
        _filterChips.UpdateChip(FilterAlert, $"故障或火警 ({alertCount})");
        _countLabel.Text = visibleCount == 0 && total > 0
            ? $"未找到匹配堆垛机（共 {total} 台）"
            : $"显示 {visibleCount} / {total} 台堆垛机";
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _grid.ColumnHeadersHeight = UiTheme.Scale(40, _grid);
        _filterChips.ApplyTheme();
        UpdateMachines();
        _grid.Invalidate();
    }

    private void BuildSearchAndChips()
    {
        _searchBox.ToolTipText = "搜索设备编号、名称、任务号、当前位置或最近事件 (Esc 清除)";
        _searchBox.TextBox.PlaceholderText = "设备编号 / 名称 / 任务号 / 事件 (Esc)";
        _searchBox.TextChanged += (_, _) =>
        {
            _query = _searchBox.Text.Trim();
            ApplyFilter(resetCursor: true);
        };
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _searchBox.Text.Length > 0)
            {
                _searchBox.Clear();
                e.SuppressKeyPress = true;
            }
        };
        _clearSearchButton.Click += (_, _) => _searchBox.Clear();

        _searchStrip.Items.AddRange(
        [
            new ToolStripLabel("搜索堆垛机"),
            _searchBox,
            _clearSearchButton,
            _countLabel,
        ]);

        _filterChips.AddChip(FilterAll, "全部", ChipToneKind.Neutral);
        _filterChips.AddChip(FilterWorking, "作业中", ChipToneKind.Ready);
        _filterChips.AddChip(FilterIdle, "空闲", ChipToneKind.Neutral);
        _filterChips.AddChip(FilterManual, "手动", ChipToneKind.Warning);
        _filterChips.AddChip(FilterAlert, "故障或火警", ChipToneKind.Error);
        _filterChips.SelectionChanged += (_, key) =>
        {
            _activeChip = key;
            ApplyFilter(resetCursor: true);
        };
    }

    private void ApplyFilter(bool resetCursor)
    {
        if (resetCursor)
        {
            _grid.CurrentCell = null;
        }

        UpdateMachines();

        if (resetCursor)
        {
            DataGridViewRow? first = _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(static r => r.Visible);
            if (first is not null)
            {
                if (_grid.DisplayedRowCount(true) > 0 && first.Index >= 0 && first.Index < _grid.RowCount)
                {
                    try
                    {
                        _grid.FirstDisplayedScrollingRowIndex = first.Index;
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                _grid.CurrentCell = first.Cells[ColumnDevice];
            }
        }
    }

    private bool MatchesFilter(
        SrmMachine machine,
        in SrmSnapshot snapshot,
        SrmSemanticsConfig sem,
        bool isIdle,
        bool isAlert,
        string posText,
        string fork1Text,
        string fork2Text)
    {
        bool chipMatch = _activeChip switch
        {
            FilterWorking => !isIdle,
            FilterIdle => isIdle,
            FilterManual => machine.Manual,
            FilterAlert => isAlert,
            _ => true,
        };

        if (!chipMatch)
        {
            return false;
        }

        if (_query.Length == 0)
        {
            return true;
        }

        return machine.DeviceId.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || machine.Runtime.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || posText.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || fork1Text.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || fork2Text.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || snapshot.LastEvent.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || ReportText(snapshot.FunctionReport, sem).Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    private static string ManualButtonText(bool manual) => manual ? "恢复自动" : "打手动";

    private static string FireButtonText(bool fire) => fire ? "清火警" : "置火警";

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
        return report.ToString();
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

    private static string ForkText(IReadOnlyList<SrmForkSnapshot> forks, byte forkNo)
    {
        foreach (SrmForkSnapshot fork in forks)
        {
            if (fork.ForkNo == forkNo)
            {
                string task = string.IsNullOrEmpty(fork.TaskDisplay) ? "-" : fork.TaskDisplay;
                return $"{fork.StateText} / {task}";
            }
        }

        return "—";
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

    private static void SetCell(DataGridViewRow row, int columnIndex, string value)
    {
        if (!string.Equals(row.Cells[columnIndex].Value as string, value, StringComparison.Ordinal))
        {
            row.Cells[columnIndex].Value = value;
        }
    }

    private void BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.RowHeadersWidth = 40;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.ColumnHeadersHeight = UiTheme.Scale(40, _grid);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 130, MinimumWidth = 128, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "作业状态", FillWeight = 110, MinimumWidth = 96, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "模式", FillWeight = 80, MinimumWidth = 68, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前位置", FillWeight = 200, MinimumWidth = 120, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "货叉1（状态/任务）", FillWeight = 155, MinimumWidth = 116, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "货叉2（状态/任务）", FillWeight = 155, MinimumWidth = 116, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "最近事件", FillWeight = 270, MinimumWidth = 120, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "手动", FillWeight = 78, MinimumWidth = 76, UseColumnTextForButtonValue = false });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "火警", FillWeight = 78, MinimumWidth = 76, UseColumnTextForButtonValue = false });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "复位", FillWeight = 64, MinimumWidth = 72, UseColumnTextForButtonValue = false });

        _grid.CellContentClick += OnCellContentClick;
        _grid.CellPainting += OnButtonCellPainting;
        _grid.CellMouseEnter += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex is ColumnManual or ColumnFire or ColumnReset)
            {
                _hoverRow = e.RowIndex;
                _hoverCol = e.ColumnIndex;
                _grid.Cursor = Cursors.Hand;
                _grid.InvalidateCell(e.ColumnIndex, e.RowIndex);
            }
        };
        _grid.CellMouseLeave += (_, e) =>
        {
            if (e.RowIndex == _hoverRow && e.ColumnIndex == _hoverCol)
            {
                _hoverRow = -1;
                _hoverCol = -1;
                _grid.Cursor = Cursors.Default;
                if (e.RowIndex >= 0 && e.ColumnIndex >= 0)
                {
                    _grid.InvalidateCell(e.ColumnIndex, e.RowIndex);
                }
            }
        };
        _grid.DataError += (_, e) => e.ThrowException = false;
    }

    private void OnButtonCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex is not (ColumnManual or ColumnFire or ColumnReset) || e.Graphics is null)
        {
            return;
        }

        UiTheme.Palette p = UiTheme.Colors;
        bool isSelected = (e.State & DataGridViewElementStates.Selected) != 0;
        bool isHovered = e.RowIndex == _hoverRow && e.ColumnIndex == _hoverCol;
        bool isDisabled = !_grid.Enabled;

        Color rowBack = isSelected
            ? p.Selection
            : (_grid.Rows[e.RowIndex].DefaultCellStyle.BackColor.IsEmpty
                ? p.Surface
                : _grid.Rows[e.RowIndex].DefaultCellStyle.BackColor);
        using (var bg = new SolidBrush(rowBack))
        {
            e.Graphics.FillRectangle(bg, e.CellBounds);
        }

        using (var gridLine = new Pen(p.Line))
        {
            e.Graphics.DrawLine(gridLine, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
        }

        Rectangle btnRect = Rectangle.Inflate(e.CellBounds, -5, -4);
        btnRect.Height = Math.Max(16, btnRect.Height);
        if (btnRect.Width > 8 && btnRect.Height > 8)
        {
            Color btnBack = isDisabled ? p.DisabledBack : (isHovered ? p.Selection : p.Panel);
            Color btnBorder = isDisabled ? p.Line : (isHovered ? p.Accent : p.Line);
            Color btnFore = isDisabled ? p.DisabledFore : p.Text;

            var prev = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = UiTheme.CreateRoundedRect(btnRect, 4))
            using (var fill = new SolidBrush(btnBack))
            using (var border = new Pen(btnBorder))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }
            e.Graphics.SmoothingMode = prev;

            string text = e.FormattedValue?.ToString() ?? string.Empty;
            TextRenderer.DrawText(
                e.Graphics,
                text,
                UiTheme.SmallFont,
                btnRect,
                btnFore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        e.Handled = true;
    }

    private void OnCellContentClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _machines.Count)
        {
            return;
        }

        SrmMachine machine = _machines[e.RowIndex];

        switch (e.ColumnIndex)
        {
            case ColumnManual:
                Post(() => machine.Manual = !machine.Manual);
                break;

            case ColumnFire:
                Post(() => machine.FireAlarm = !machine.FireAlarm);
                break;

            case ColumnReset:
                Post(machine.Reset);
                break;

            default:
                break;
        }
    }

    /// <summary>交回引擎线程执行，避免与同一时刻的 tick 抢状态机字段。</summary>
    private void Post(Action action) => _engine?.Enqueue(action);
}
