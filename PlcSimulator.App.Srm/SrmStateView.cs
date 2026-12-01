using PlcSimulator.App.Shared;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Srm;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机面板：每台一行，显示作业状态、工作模式、当前位置与两个货叉，
/// 并提供打手动 / 置火警 / 复位按钮。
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

    private readonly BufferedDataGridView _grid = new();
    private SimulationEngine? _engine;
    private List<SrmMachine> _machines = [];

    public SrmStateView()
    {
        Dock = DockStyle.Fill;
        BuildGrid();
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
    }

    /// <summary>按当前状态刷新各行。名字避开 <see cref="Control.Update"/>——那是强制重绘，语义完全不同。</summary>
    public void UpdateMachines()
    {
        for (int i = 0; i < _machines.Count && i < _grid.Rows.Count; i++)
        {
            SrmMachine machine = _machines[i];
            SrmSnapshot snapshot = machine.Snapshot();
            SrmSemanticsConfig sem = machine.Runtime.ProtocolDefinition.SrmSemantics ?? new SrmSemanticsConfig();
            (string modeText, UiTheme.Tone modeTone) = ModeDisplay(snapshot.FunctionMode, sem);
            DataGridViewRow row = _grid.Rows[i];

            SetCell(row, ColumnReport, ReportText(snapshot.FunctionReport, sem));
            SetCell(row, ColumnMode, modeText);
            SetCell(row, ColumnPosition, snapshot.Position.ToChineseText());
            SetCell(row, ColumnFork1, ForkText(snapshot.Forks, 1));
            SetCell(row, ColumnFork2, ForkText(snapshot.Forks, 2));
            SetCell(row, ColumnEvent, snapshot.LastEvent);
            SetCell(row, ColumnManual, ManualButtonText(machine.Manual));
            SetCell(row, ColumnFire, FireButtonText(machine.FireAlarm));

            ReportTone(snapshot.FunctionReport, sem).Apply(row.Cells[ColumnReport].Style);
            modeTone.Apply(row.Cells[ColumnMode].Style);

            // 打手动的整行铺底色，与站台面板的观感一致。
            Color rowColor = machine.Manual ? UiTheme.Colors.Warning.Back : UiTheme.Colors.Surface;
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
        }
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UpdateMachines();
        _grid.Invalidate();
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

        return "—";   // 单货叉配置下没有第 2 个货叉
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

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 70, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "作业状态", FillWeight = 110, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "模式", FillWeight = 80, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "当前位置", FillWeight = 200, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "货叉1（状态/任务号）", FillWeight = 160, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "货叉2（状态/任务号）", FillWeight = 160, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "最近事件", FillWeight = 280, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "手动", FillWeight = 80, UseColumnTextForButtonValue = false });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "火警", FillWeight = 80, UseColumnTextForButtonValue = false });
        _grid.Columns.Add(new DataGridViewButtonColumn { HeaderText = "复位", FillWeight = 60, UseColumnTextForButtonValue = false });

        _grid.CellContentClick += OnCellContentClick;
        _grid.DataError += (_, e) => e.ThrowException = false;

        Controls.Add(_grid);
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
