using System.Globalization;
using PlcSimulator.App.Shared;
using PlcSimulator.Core.Events;
using PlcSimulator.Core.Frames;

namespace PlcSimulator.App.Workbench;

/// <summary>
/// 工作台底部可折叠全局日志与摘要抽屉：
/// 跨全部已加载会话聚合最新实时报文流水与运行状态摘要（不修改 <see cref="FrameLogView"/>），
/// 并预留 <see cref="RegisterExtensionTab"/> 以便后续接入全局事件时间线等扩展页签。
/// </summary>
internal sealed class WorkbenchDrawerControl : UserControl
{
    private const int MaxEntries = 800;
    private const int MaxBatchPerSession = 200;

    private const int ColTime = 0;
    private const int ColSession = 1;
    private const int ColDevice = 2;
    private const int ColDirection = 3;
    private const int ColProtocol = 4;
    private const int ColSummary = 5;
    private const int ColElapsed = 6;

    private const string AllSessionsText = "全部会话";

    private readonly Panel _headerBar = new() { Dock = DockStyle.Top, Height = 32, Padding = new Padding(8, 3, 6, 3) };
    private readonly Label _titleLabel = new() { Text = "全局日志与运行摘要", Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(0, 4, 12, 0) };
    private readonly Label _kpiLabel = new() { Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(0, 5, 12, 0) };
    private readonly ComboBox _sessionFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170, Dock = DockStyle.Right };
    private readonly Button _clearButton = new() { Text = "清空流水", Dock = DockStyle.Right, Width = 84 };
    private readonly Button _collapseButton = new() { Text = "收起", Dock = DockStyle.Right, Width = 60 };

    private readonly ThemedTabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly BufferedDataGridView _grid = new();

    private readonly Dictionary<string, long> _cursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _eventCursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly RingBufferEventLog _globalEventLog = new(4000);
    private readonly EventTimelineView _globalTimelineView = new();
    private readonly List<AggregatedEntry> _allEntries = [];
    private readonly List<AggregatedEntry> _visibleEntries = [];
    private readonly Dictionary<string, SimulatorSession> _sessionsByName = new(StringComparer.OrdinalIgnoreCase);
    private bool _updatingFilter;
    private AggregatedEntry? _selectedEntry;

    public WorkbenchDrawerControl()
    {
        Dock = DockStyle.Fill;
        Font = UiTheme.UiFont;

        BuildHeader();
        BuildTabs();

        Controls.Add(_tabs);
        Controls.Add(_headerBar);
    }

    /// <summary>用户双击流水行时触发，定位到对应会话工作页。</summary>
    public event EventHandler<SimulatorSession>? SessionLocateRequested;

    /// <summary>用户在全局事件时间线双击或点击定位时触发，跳转对应会话并定位到报文。</summary>
    public event EventHandler<(SimulatorSession Session, DateTimeOffset Timestamp, string? DeviceId)>? EventLocateRequested;

    /// <summary>用户点击抽屉右上角「收起」按钮时触发。</summary>
    public event EventHandler? CollapseRequested;

    /// <summary>
    /// 预留扩展接口：允许后续 P1-04 等模块一键挂载全局事件时间线或连接总览页签。
    /// </summary>
    public void RegisterExtensionTab(string title, Control content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(content);

        content.Dock = DockStyle.Fill;
        var page = new TabPage(title) { Padding = new Padding(2) };
        page.Controls.Add(content);
        _tabs.TabPages.Add(page);
    }

    /// <summary>同步已加载会话集合（增删配置后调用）。</summary>
    public void SyncSessions(IReadOnlyList<SimulatorSession> sessions)
    {
        HashSet<string> alive = new(sessions.Select(static s => s.Path), StringComparer.OrdinalIgnoreCase);
        _sessionsByName.Clear();
        foreach (SimulatorSession s in sessions)
        {
            _sessionsByName[s.DisplayName] = s;
        }
        foreach (string key in _cursors.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            _cursors.Remove(key);
        }

        foreach (string key in _eventCursors.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            _eventCursors.Remove(key);
        }

        string? previous = _sessionFilter.SelectedItem as string;
        _updatingFilter = true;
        try
        {
            _sessionFilter.Items.Clear();
            _sessionFilter.Items.Add(AllSessionsText);
            foreach (SimulatorSession session in sessions)
            {
                _sessionFilter.Items.Add(session.DisplayName);
            }

            int idx = previous is null ? 0 : _sessionFilter.Items.IndexOf(previous);
            _sessionFilter.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _updatingFilter = false;
        }

        RefreshFromSessions(sessions);
    }

    /// <summary>定时拉取跨会话最新报文流水并更新全局统计摘要。</summary>
    public void RefreshFromSessions(IReadOnlyList<SimulatorSession> sessions)
    {
        if (IsDisposed)
        {
            return;
        }

        int runningCount = 0;
        int errorCount = 0;
        int totalConnections = 0;
        double totalRate = 0;
        bool appended = false;

        foreach (SimulatorSession session in sessions)
        {
            if (session.IsRunning)
            {
                runningCount++;
            }
            else if (!string.IsNullOrWhiteSpace(session.LastStartError))
            {
                errorCount++;
            }

            totalConnections += session.ActiveConnectionCount;
            totalRate += session.SampleFramesPerSecond();

            long cursor = _cursors.GetValueOrDefault(session.Path);
            FrameLogEntry[] batch = session.FrameLog.TakeSince(cursor, MaxBatchPerSession, out long nextCursor);
            _cursors[session.Path] = nextCursor;

            if (batch.Length > 0)
            {
                foreach (FrameLogEntry entry in batch)
                {
                    _allEntries.Add(new AggregatedEntry(session, entry));
                }

                appended = true;
            }

            long evtCursor = _eventCursors.GetValueOrDefault(session.Path);
            SimulatorEvent[] evtBatch = session.EventLog.TakeSince(evtCursor, MaxBatchPerSession, out long nextEvtCursor);
            _eventCursors[session.Path] = nextEvtCursor;
            foreach (SimulatorEvent evt in evtBatch)
            {
                _globalEventLog.Add(
                    evt.Category,
                    evt.Level,
                    string.IsNullOrWhiteSpace(evt.DeviceId) ? session.DisplayName : $"{session.DisplayName}/{evt.DeviceId}",
                    evt.StationNo,
                    evt.Summary,
                    evt.Detail,
                    evt.Timestamp);
            }
        }

        _globalTimelineView.PullEvents();

        _kpiLabel.Text = errorCount > 0
            ? $"会话 {sessions.Count}（运行 {runningCount} · 异常 {errorCount}） · 活跃连接 {totalConnections} · 总速率 {totalRate:F1} msg/s · 流水 {_allEntries.Count}"
            : $"会话 {sessions.Count}（运行 {runningCount}） · 活跃连接 {totalConnections} · 总速率 {totalRate:F1} msg/s · 流水 {_allEntries.Count}";

        if (!appended)
        {
            return;
        }

        if (_allEntries.Count > MaxEntries)
        {
            _allEntries.RemoveRange(0, _allEntries.Count - MaxEntries);
        }

        RebuildVisibleGrid();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.SectionTitle(_titleLabel);
        UiTheme.MutedLabel(_kpiLabel);

        _headerBar.BackColor = UiTheme.Colors.Header;
        _titleLabel.BackColor = UiTheme.Colors.Header;
        _kpiLabel.BackColor = UiTheme.Colors.Header;
        _globalTimelineView.ApplyTheme();

        RebuildVisibleGrid();
    }

    private void BuildHeader()
    {
        _sessionFilter.Items.Add(AllSessionsText);
        _sessionFilter.SelectedIndex = 0;
        _sessionFilter.SelectedIndexChanged += (_, _) =>
        {
            if (!_updatingFilter)
            {
                RebuildVisibleGrid();
            }
        };

        _clearButton.Click += (_, _) =>
        {
            if (_tabs.SelectedIndex == 1)
            {
                _globalEventLog.Clear();
                _globalTimelineView.PullEvents();
            }
            else
            {
                _allEntries.Clear();
                _selectedEntry = null;
                RebuildVisibleGrid();
            }
        };

        _tabs.SelectedIndexChanged += (_, _) =>
        {
            _clearButton.Text = _tabs.SelectedIndex == 1 ? "清空时间线" : "清空流水";
            _sessionFilter.Enabled = _tabs.SelectedIndex != 1;
        };

        _collapseButton.Click += (_, _) => CollapseRequested?.Invoke(this, EventArgs.Empty);

        var spacer1 = new Panel { Dock = DockStyle.Right, Width = 6 };
        var spacer2 = new Panel { Dock = DockStyle.Right, Width = 6 };

        _headerBar.Controls.Add(_kpiLabel);
        _headerBar.Controls.Add(_titleLabel);
        _headerBar.Controls.Add(_sessionFilter);
        _headerBar.Controls.Add(spacer1);
        _headerBar.Controls.Add(_clearButton);
        _headerBar.Controls.Add(spacer2);
        _headerBar.Controls.Add(_collapseButton);
    }

    private void BuildTabs()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.VirtualMode = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = false;

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "时间", FillWeight = 78, MinimumWidth = 92 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "会话", FillWeight = 110, MinimumWidth = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "设备", FillWeight = 86, MinimumWidth = 84 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "方向", FillWeight = 48, MinimumWidth = 48 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "协议", FillWeight = 62, MinimumWidth = 56 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "报文摘要（双击定位对应会话）", FillWeight = 320, MinimumWidth = 160 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "耗时(ms)", FillWeight = 62, MinimumWidth = 68 });
        _grid.DataError += (_, e) => e.ThrowException = false;
        _grid.CellValueNeeded += OnGridCellValueNeeded;
        _grid.CellFormatting += OnGridCellFormatting;
        _grid.SelectionChanged += (_, _) =>
        {
            if (_grid.SelectedRows.Count > 0)
            {
                int idx = _grid.SelectedRows[0].Index;
                _selectedEntry = idx >= 0 && idx < _visibleEntries.Count ? _visibleEntries[idx] : null;
            }
        };
        _grid.CellDoubleClick += OnGridDoubleClick;

        var summaryPage = new TabPage("全局实时流水") { Padding = new Padding(2) };
        summaryPage.Controls.Add(_grid);
        _tabs.TabPages.Add(summaryPage);

        _globalTimelineView.Bind(_globalEventLog);
        _globalTimelineView.EventActivated += OnGlobalTimelineEventActivated;
        RegisterExtensionTab("全局事件时间线", _globalTimelineView);
    }

    private void OnGlobalTimelineEventActivated(DateTimeOffset timestamp, string? deviceTag)
    {
        SimulatorSession? targetSession = null;
        string? rawDeviceId = deviceTag;

        if (!string.IsNullOrWhiteSpace(deviceTag))
        {
            int slash = deviceTag.IndexOf('/');
            if (slash > 0)
            {
                string sessionName = deviceTag[..slash];
                rawDeviceId = deviceTag[(slash + 1)..];
                _sessionsByName.TryGetValue(sessionName, out targetSession);
            }
            else if (_sessionsByName.TryGetValue(deviceTag, out SimulatorSession? exactSession))
            {
                targetSession = exactSession;
                rawDeviceId = null;
            }
        }

        targetSession ??= _allEntries.LastOrDefault().Session ?? _sessionsByName.Values.FirstOrDefault();
        if (targetSession is not null)
        {
            EventLocateRequested?.Invoke(this, (targetSession, timestamp, rawDeviceId));
        }
    }

    private void OnGridCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _visibleEntries.Count)
        {
            return;
        }

        AggregatedEntry item = _visibleEntries[e.RowIndex];
        FrameLogEntry entry = item.Entry;
        e.Value = e.ColumnIndex switch
        {
            ColTime => entry.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            ColSession => item.Session.DisplayName,
            ColDevice => entry.DeviceId,
            ColDirection => entry.Direction == FrameDirection.Sent ? "TX" : "RX",
            ColProtocol => entry.ProtocolTag,
            ColSummary => entry.Summary,
            ColElapsed => entry.LatencyMs > 0 ? entry.LatencyMs.ToString("F1", CultureInfo.InvariantCulture) : string.Empty,
            _ => null,
        };
    }

    private void OnGridCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _visibleEntries.Count || e.CellStyle is null)
        {
            return;
        }

        FrameLogEntry entry = _visibleEntries[e.RowIndex].Entry;
        if (entry.IsFaultOrError)
        {
            UiTheme.Colors.Error.Apply(e.CellStyle);
        }
        else if (e.ColumnIndex == ColDirection)
        {
            e.CellStyle.ForeColor = entry.Direction == FrameDirection.Sent
                ? UiTheme.Colors.Ready.Fore
                : UiTheme.Colors.Active.Fore;
        }
    }

    private void OnGridDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _visibleEntries.Count)
        {
            return;
        }

        SessionLocateRequested?.Invoke(this, _visibleEntries[e.RowIndex].Session);
    }

    private void RebuildVisibleGrid()
    {
        if (IsDisposed)
        {
            return;
        }

        AggregatedEntry? prevSelection = _selectedEntry;
        string? filterName = _sessionFilter.SelectedIndex > 0 ? _sessionFilter.SelectedItem as string : null;
        _visibleEntries.Clear();

        // 最新报文倒序置顶，方便值守一眼看到最新动态。
        for (int i = _allEntries.Count - 1; i >= 0; i--)
        {
            AggregatedEntry item = _allEntries[i];
            if (filterName is not null
                && !string.Equals(item.Session.DisplayName, filterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _visibleEntries.Add(item);
        }

        _grid.RowCount = _visibleEntries.Count;
        if (prevSelection is { } prev)
        {
            int idx = _visibleEntries.FindIndex(x =>
                ReferenceEquals(x.Session, prev.Session) && Equals(x.Entry, prev.Entry));
            if (idx >= 0 && idx < _grid.RowCount)
            {
                _grid.ClearSelection();
                _grid.Rows[idx].Selected = true;
            }
        }

        _grid.Invalidate();
    }

    private readonly record struct AggregatedEntry(SimulatorSession Session, FrameLogEntry Entry);
}
