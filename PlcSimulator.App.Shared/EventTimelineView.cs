using PlcSimulator.Core.Events;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 统一事件/交接时间线面板（设备无关）：
/// 支持分类芯片筛选（复用 <see cref="FilterChipBar"/>）、级别筛选、设备/关键词搜索、
/// 虚拟列表增量拉取与详情展示，双击事件行或点击「定位到报文」联动跳转至报文日志。
/// </summary>
public sealed class EventTimelineView : UserControl
{
    private const int MaxRendered = 10_000;
    private const string AllCategoryKey = "All";
    private const string AllDevicesText = "全部设备";

    private readonly ToolStrip _filterStrip = new();
    private readonly ToolStripComboBox _levelCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
    private readonly ToolStripComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 132 };
    private readonly ToolStripTextBox _keywordBox = new() { AutoSize = false, Width = 220 };
    private readonly ToolStripButton _locateFrameButton = new("定位到报文")
    {
        Enabled = false,
        ToolTipText = "跳转到「报文日志」中时间戳最接近该事件的报文（也可双击事件行）",
    };
    private readonly ToolStripButton _autoScrollButton = new("自动滚动") { CheckOnClick = true, Checked = true };
    private readonly ToolStripButton _clearButton = new("清空");
    private readonly ToolStripLabel _statsLabel = new("显示 0 / 0 条") { Alignment = ToolStripItemAlignment.Right };

    private readonly FilterChipBar _categoryBar = new() { SelectionMode = true };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    private readonly ThemedListView _list = new();

    private readonly CardPanel _detailCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _detailHeader = new()
    {
        Text = "事件详情（双击列表行或点击「定位到报文」可按时间戳联动定位）",
        Dock = DockStyle.Top,
        Height = 26,
        Padding = new Padding(8, 4, 8, 0),
    };
    private readonly TextBox _detailBox = new();

    private readonly System.Windows.Forms.Timer _keywordDebounce = new() { Interval = 200 };

    private readonly List<SimulatorEvent> _events = [];
    private readonly List<SimulatorEvent> _visibleEvents = [];
    private readonly HashSet<string> _knownDevices = new(StringComparer.OrdinalIgnoreCase);

    private RingBufferEventLog? _eventLog;
    private long _lastSequence;
    private string _activeCategoryKey = AllCategoryKey;
    private string _activeKeyword = string.Empty;
    private bool _splitInitialized;
    private bool _updatingFilters;
    private SimulatorEvent? _selectedEvent;

    public EventTimelineView()
    {
        Dock = DockStyle.Fill;
        BuildLayout();
    }

    /// <summary>用户双击事件行或点击「定位到报文」时触发，携带事件时间戳与设备 ID。</summary>
    public event Action<DateTimeOffset, string?>? EventActivated;

    public void Bind(SimulatorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Bind(session.EventLog);
    }

    public void Bind(RingBufferEventLog eventLog)
    {
        ArgumentNullException.ThrowIfNull(eventLog);
        if (ReferenceEquals(_eventLog, eventLog))
        {
            PullEvents();
            return;
        }

        _eventLog = eventLog;
        _lastSequence = 0;
        ResetLocalState();
        PullEvents();
    }

    /// <summary>增量拉取环形缓冲中的新增事件。</summary>
    public void PullEvents()
    {
        if (IsDisposed || _eventLog is null)
        {
            return;
        }

        SimulatorEvent[] batch = _eventLog.TakeSince(_lastSequence, maxItems: 2000, out long nextSequence);
        _lastSequence = nextSequence;

        if (batch.Length == 0)
        {
            return;
        }

        RegisterDevices(batch);

        int prevCount = _events.Count;
        _events.AddRange(batch);

        bool trimmed = false;
        if (_events.Count > MaxRendered)
        {
            _events.RemoveRange(0, _events.Count - MaxRendered);
            trimmed = true;
        }

        if (trimmed || prevCount == 0)
        {
            RebuildVisible();
        }
        else
        {
            int addedVisible = 0;
            foreach (SimulatorEvent evt in batch)
            {
                if (MatchesFilter(evt))
                {
                    _visibleEvents.Add(evt);
                    addedVisible++;
                }
            }

            if (addedVisible > 0)
            {
                _list.VirtualListSize = _visibleEvents.Count;
                if (_autoScrollButton.Checked && _list.IsHandleCreated && _visibleEvents.Count > 0)
                {
                    _list.EnsureVisible(_visibleEvents.Count - 1);
                }
            }

            UpdateCategoryCounts();
            UpdateStatsLabel();
        }
    }

    public void Clear()
    {
        _eventLog?.Clear();
        if (_eventLog is not null)
        {
            _lastSequence = _eventLog.LastSequence;
        }

        ResetLocalState();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _categoryBar.ApplyTheme();
        UiTheme.SectionTitle(_detailHeader);
        _detailHeader.BackColor = UiTheme.Colors.Header;
        _detailBox.BorderStyle = BorderStyle.None;
        _detailBox.BackColor = UiTheme.Colors.Surface;
        _detailBox.ForeColor = UiTheme.Colors.Text;
        _statsLabel.ForeColor = UiTheme.Colors.Muted;
        _list.Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_split, 150, 110, ratio: 0.72, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _keywordDebounce.Stop();
            _keywordDebounce.Dispose();
        }

        base.Dispose(disposing);
    }

    private void BuildLayout()
    {
        _levelCombo.Items.AddRange(["全部级别", "警告与错误", "仅错误", "仅警告", "仅信息"]);
        _levelCombo.SelectedIndex = 0;

        _deviceCombo.Items.Add(AllDevicesText);
        _deviceCombo.SelectedIndex = 0;

        _keywordBox.ToolTipText = "搜索设备、站台、摘要或事件详情 (Esc 清空)";
        _keywordBox.TextBox.PlaceholderText = "设备 / 站台 / 关键词 (Esc)";

        _filterStrip.GripStyle = ToolStripGripStyle.Hidden;
        _filterStrip.Dock = DockStyle.Top;
        _filterStrip.Items.Add(new ToolStripLabel("级别"));
        _filterStrip.Items.Add(_levelCombo);
        _filterStrip.Items.Add(new ToolStripLabel("设备"));
        _filterStrip.Items.Add(_deviceCombo);
        _filterStrip.Items.Add(new ToolStripLabel("搜索"));
        _filterStrip.Items.Add(_keywordBox);
        _filterStrip.Items.Add(new ToolStripSeparator());
        _filterStrip.Items.Add(_locateFrameButton);
        _filterStrip.Items.Add(_autoScrollButton);
        _filterStrip.Items.Add(_clearButton);
        _filterStrip.Items.Add(_statsLabel);

        _levelCombo.SelectedIndexChanged += (_, _) => OnFilterChanged();
        _deviceCombo.SelectedIndexChanged += (_, _) => OnFilterChanged();
        _keywordBox.TextChanged += (_, _) =>
        {
            _keywordDebounce.Stop();
            _keywordDebounce.Start();
        };
        _keywordBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _keywordBox.Text.Length > 0)
            {
                _keywordBox.Clear();
                e.SuppressKeyPress = true;
            }
        };
        _keywordDebounce.Tick += (_, _) =>
        {
            _keywordDebounce.Stop();
            string next = _keywordBox.Text.Trim();
            if (!string.Equals(next, _activeKeyword, StringComparison.Ordinal))
            {
                _activeKeyword = next;
                RebuildVisible();
            }
        };
        _locateFrameButton.Click += (_, _) => ActivateSelectedEvent();
        _clearButton.Click += (_, _) => Clear();

        _categoryBar.AddChip(AllCategoryKey, "全部 (0)", ChipToneKind.Neutral, "显示全部分类事件");
        _categoryBar.AddChip(nameof(SimulatorEventCategory.StateTransition), "状态流转 (0)", ChipToneKind.Active, "输送机/堆垛机状态流转");
        _categoryBar.AddChip(nameof(SimulatorEventCategory.Handover), "交接 (0)", ChipToneKind.Ready, "堆垛机↔输送机交接等待与完成");
        _categoryBar.AddChip(nameof(SimulatorEventCategory.Timeout), "超时 (0)", ChipToneKind.Warning, "握手清零或作业超时告警");
        _categoryBar.AddChip(nameof(SimulatorEventCategory.FaultHit), "故障命中 (0)", ChipToneKind.Error, "故障注入规则命中记录");
        _categoryBar.AddChip(nameof(SimulatorEventCategory.Connection), "连接 (0)", ChipToneKind.Neutral, "客户端连入、断开与踢断");
        _categoryBar.AddChip(nameof(SimulatorEventCategory.System), "系统 (0)", ChipToneKind.Neutral, "启停、重载、倍率与系统事件");
        _categoryBar.SelectChip(AllCategoryKey, raiseEvent: false);
        _categoryBar.SelectionChanged += (_, key) =>
        {
            _activeCategoryKey = key;
            RebuildVisible();
        };

        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.VirtualMode = true;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.Font = UiTheme.UiFont;
        _list.RowHeight = 26;

        _list.Columns.Add("时间", 104);
        _list.Columns.Add("级别", 66, HorizontalAlignment.Center);
        _list.Columns.Add("分类", 82, HorizontalAlignment.Center);
        _list.Columns.Add("设备", 108);
        _list.Columns.Add("站台", 84);
        _list.Columns.Add("摘要", 560);

        _list.RetrieveVirtualItem += OnRetrieveVirtualItem;
        _list.SelectedIndexChanged += OnSelectedIndexChanged;
        _list.MouseDoubleClick += (_, _) => ActivateSelectedEvent();
        _list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                ActivateSelectedEvent();
                e.Handled = true;
            }
        };

        _detailBox.Dock = DockStyle.Fill;
        _detailBox.Multiline = true;
        _detailBox.ReadOnly = true;
        _detailBox.WordWrap = true;
        _detailBox.ScrollBars = ScrollBars.Vertical;
        _detailBox.Font = UiTheme.MonoFont;

        _detailCard.Controls.Add(_detailBox);
        _detailCard.Controls.Add(_detailHeader);

        _split.Panel1.Controls.Add(_list);
        _split.Panel2.Controls.Add(_detailCard);

        // Dock Z-order：Fill 先加，Top 后加（最后加的贴最顶）。
        Controls.Add(_split);
        Controls.Add(_categoryBar);
        Controls.Add(_filterStrip);
    }

    private void ResetLocalState()
    {
        _events.Clear();
        _visibleEvents.Clear();
        _knownDevices.Clear();
        _selectedEvent = null;

        _updatingFilters = true;
        try
        {
            _deviceCombo.Items.Clear();
            _deviceCombo.Items.Add(AllDevicesText);
            _deviceCombo.SelectedIndex = 0;
        }
        finally
        {
            _updatingFilters = false;
        }

        _list.SelectedIndices.Clear();
        _list.VirtualListSize = 0;
        _list.Invalidate();
        ClearDetail();
        UpdateCategoryCounts();
        UpdateStatsLabel();
    }

    private void RegisterDevices(IEnumerable<SimulatorEvent> batch)
    {
        foreach (SimulatorEvent evt in batch)
        {
            if (string.IsNullOrWhiteSpace(evt.DeviceId))
            {
                continue;
            }

            if (_knownDevices.Add(evt.DeviceId))
            {
                _deviceCombo.Items.Add(evt.DeviceId);
            }
        }
    }

    private void OnFilterChanged()
    {
        if (_updatingFilters)
        {
            return;
        }

        RebuildVisible();
    }

    private void RebuildVisible()
    {
        long? prevSeq = _selectedEvent?.Sequence;

        _visibleEvents.Clear();
        for (int i = 0; i < _events.Count; i++)
        {
            SimulatorEvent evt = _events[i];
            if (MatchesFilter(evt))
            {
                _visibleEvents.Add(evt);
            }
        }

        _list.SelectedIndices.Clear();
        _list.VirtualListSize = _visibleEvents.Count;
        _list.Invalidate();

        if (prevSeq.HasValue)
        {
            int idx = _visibleEvents.FindIndex(e => e.Sequence == prevSeq.Value);
            if (idx >= 0)
            {
                _list.SelectedIndices.Add(idx);
                _selectedEvent = _visibleEvents[idx];
                RenderDetail(_selectedEvent);
            }
            else
            {
                _selectedEvent = null;
                ClearDetail();
            }
        }
        else
        {
            ClearDetail();
        }

        if (_visibleEvents.Count > 0 && _autoScrollButton.Checked && _list.IsHandleCreated)
        {
            _list.EnsureVisible(_visibleEvents.Count - 1);
        }

        UpdateCategoryCounts();
        UpdateStatsLabel();
    }

    private bool MatchesFilter(SimulatorEvent evt)
    {
        if (!string.Equals(_activeCategoryKey, AllCategoryKey, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(evt.Category.ToString(), _activeCategoryKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        switch (_levelCombo.SelectedIndex)
        {
            case 1:
                if (evt.Level == SimulatorEventLevel.Info) return false;
                break;
            case 2:
                if (evt.Level != SimulatorEventLevel.Error) return false;
                break;
            case 3:
                if (evt.Level != SimulatorEventLevel.Warning) return false;
                break;
            case 4:
                if (evt.Level != SimulatorEventLevel.Info) return false;
                break;
        }

        if (_deviceCombo.SelectedIndex > 0
            && _deviceCombo.SelectedItem is string device
            && !string.Equals(evt.DeviceId, device, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_activeKeyword.Length > 0)
        {
            bool hit = evt.Summary.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase)
                || evt.Detail.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase)
                || evt.DeviceId.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase)
                || evt.StationNo.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase)
                || evt.Category.ToChineseText().Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase);
            if (!hit)
            {
                return false;
            }
        }

        return true;
    }

    private void OnRetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _visibleEvents.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        SimulatorEvent evt = _visibleEvents[e.ItemIndex];
        var item = new ListViewItem(
        [
            evt.Timestamp.ToString("HH:mm:ss.fff"),
            evt.Level.ToChineseText(),
            evt.Category.ToChineseText(),
            string.IsNullOrEmpty(evt.DeviceId) ? "—" : evt.DeviceId,
            string.IsNullOrEmpty(evt.StationNo) ? "—" : evt.StationNo,
            evt.Summary,
        ])
        {
            UseItemStyleForSubItems = false,
        };

        UiTheme.Tone levelTone = evt.Level switch
        {
            SimulatorEventLevel.Error => UiTheme.Colors.Error,
            SimulatorEventLevel.Warning => UiTheme.Colors.Warning,
            _ => UiTheme.Colors.Active,
        };

        item.SubItems[0].ForeColor = UiTheme.Colors.Muted;
        item.SubItems[1].BackColor = levelTone.Back;
        item.SubItems[1].ForeColor = levelTone.Fore;
        item.SubItems[2].ForeColor = evt.Category == SimulatorEventCategory.Handover
            ? UiTheme.Colors.Ready.Fore
            : UiTheme.Colors.Muted;
        item.SubItems[3].ForeColor = UiTheme.Colors.Text;
        item.SubItems[4].ForeColor = UiTheme.Colors.Muted;
        item.SubItems[5].ForeColor = evt.Level == SimulatorEventLevel.Error
            ? UiTheme.Colors.Error.Fore
            : (evt.Level == SimulatorEventLevel.Warning ? UiTheme.Colors.Warning.Fore : UiTheme.Colors.Text);

        e.Item = item;
    }

    private void OnSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_list.SelectedIndices.Count == 0)
        {
            _selectedEvent = null;
            ClearDetail();
            return;
        }

        int index = _list.SelectedIndices[0];
        if (index < 0 || index >= _visibleEvents.Count)
        {
            _selectedEvent = null;
            ClearDetail();
            return;
        }

        _selectedEvent = _visibleEvents[index];
        RenderDetail(_selectedEvent);
    }

    private void RenderDetail(SimulatorEvent evt)
    {
        string target = string.IsNullOrEmpty(evt.DeviceId)
            ? (string.IsNullOrEmpty(evt.StationNo) ? "系统" : $"站台 {evt.StationNo}")
            : (string.IsNullOrEmpty(evt.StationNo) ? evt.DeviceId : $"{evt.DeviceId} / {evt.StationNo}");

        _detailHeader.Text = $"#{evt.Sequence} · {evt.Timestamp:HH:mm:ss.fff} · {evt.Category.ToChineseText()} · {evt.Level.ToChineseText()} · {target}";
        _detailBox.Text = $"摘要：{evt.Summary}{Environment.NewLine}详情：{evt.Detail}";
        _locateFrameButton.Enabled = true;
    }

    private void ClearDetail()
    {
        _detailHeader.Text = "事件详情（双击列表行或点击「定位到报文」可按时间戳联动定位）";
        _detailBox.Clear();
        _locateFrameButton.Enabled = false;
    }

    private void ActivateSelectedEvent()
    {
        if (_selectedEvent is null)
        {
            return;
        }

        string? deviceId = string.IsNullOrWhiteSpace(_selectedEvent.DeviceId) ? null : _selectedEvent.DeviceId;
        EventActivated?.Invoke(_selectedEvent.Timestamp, deviceId);
    }

    private void UpdateCategoryCounts()
    {
        int stateCount = 0;
        int handoverCount = 0;
        int timeoutCount = 0;
        int faultCount = 0;
        int connCount = 0;
        int sysCount = 0;

        foreach (SimulatorEvent evt in _events)
        {
            switch (evt.Category)
            {
                case SimulatorEventCategory.StateTransition: stateCount++; break;
                case SimulatorEventCategory.Handover: handoverCount++; break;
                case SimulatorEventCategory.Timeout: timeoutCount++; break;
                case SimulatorEventCategory.FaultHit: faultCount++; break;
                case SimulatorEventCategory.Connection: connCount++; break;
                case SimulatorEventCategory.System: sysCount++; break;
            }
        }

        _categoryBar.UpdateChip(AllCategoryKey, $"全部 ({_events.Count})");
        _categoryBar.UpdateChip(nameof(SimulatorEventCategory.StateTransition), $"状态流转 ({stateCount})");
        _categoryBar.UpdateChip(nameof(SimulatorEventCategory.Handover), $"交接 ({handoverCount})");
        _categoryBar.UpdateChip(nameof(SimulatorEventCategory.Timeout), $"超时 ({timeoutCount})");
        _categoryBar.UpdateChip(nameof(SimulatorEventCategory.FaultHit), $"故障命中 ({faultCount})");
        _categoryBar.UpdateChip(nameof(SimulatorEventCategory.Connection), $"连接 ({connCount})");
        _categoryBar.UpdateChip(nameof(SimulatorEventCategory.System), $"系统 ({sysCount})");
    }

    private void UpdateStatsLabel()
        => _statsLabel.Text = $"显示 {_visibleEvents.Count} / {_events.Count} 条";
}
