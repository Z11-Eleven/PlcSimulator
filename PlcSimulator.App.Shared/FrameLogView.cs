using System.Text;
using PlcSimulator.Core;
using PlcSimulator.Core.Frames;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 专业级报文检视器：
/// <list type="bullet">
/// <item>多维组合过滤（设备、方向 RX/TX、全协议仅看写入、仅看异常/故障、关键词防抖搜索）</item>
/// <item>暂停捕获/继续（冻结当前列表与选中行，后台暂存新报文）</item>
/// <item>上下分屏详情解析器（左侧完整 Hex+ASCII 转储支持复制，右侧协议字段级树状解码）</item>
/// </list>
/// 高频报文下仍保持虚拟列表增量渲染，仅在选中行变化时按需解码单条报文。
/// </summary>
public sealed class FrameLogView : UserControl
{
    private const int MaxRendered = 20_000;
    private const string AllDevicesText = "全部设备";

    private readonly ToolStrip _actionStrip = new();
    private readonly ToolStripButton _clearButton = new("清空");
    private readonly ToolStripButton _exportButton = new("导出 CSV…");
    private readonly ToolStripButton _autoScrollButton = new("自动滚动") { CheckOnClick = true, Checked = true };
    private readonly ToolStripButton _pauseButton = new("暂停捕获") { CheckOnClick = true };
    private readonly ToolStripLabel _statsLabel = new("显示 0 / 0 条") { Alignment = ToolStripItemAlignment.Right };

    private readonly ToolStrip _filterStrip = new();
    private readonly ToolStripComboBox _deviceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly ToolStripComboBox _directionCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 104 };
    private readonly ToolStripButton _writesOnlyButton = new("仅看写入") { CheckOnClick = true };
    private readonly ToolStripButton _faultsOnlyButton = new("仅看异常/故障") { CheckOnClick = true };
    private readonly ToolStripTextBox _keywordBox = new() { AutoSize = false, Width = 220 };
    private readonly ToolStripButton _resetFilterButton = new("重置筛选");

    private readonly SplitContainer _mainSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    private readonly ThemedListView _list = new();

    private readonly Panel _detailPanel = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 2, 0, 0) };
    private readonly ToolStrip _detailStrip = new();
    private readonly ToolStripLabel _detailTitleLabel = new("选择一条报文查看完整 Hex+ASCII 与协议字段解码");
    private readonly ToolStripButton _copyHexButton = new("复制完整 Hex") { Alignment = ToolStripItemAlignment.Right, Enabled = false };
    private readonly ToolStripButton _copyDumpButton = new("复制 Hex+ASCII") { Alignment = ToolStripItemAlignment.Right, Enabled = false };
    private readonly ToolStripButton _copySummaryButton = new("复制摘要") { Alignment = ToolStripItemAlignment.Right, Enabled = false };

    private readonly SplitContainer _detailSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
    };

    private readonly CardPanel _hexCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _hexHeader = new() { Text = "完整 Hex + ASCII", Dock = DockStyle.Top, Height = 24, Padding = new Padding(8, 4, 8, 0) };
    private readonly TextBox _hexDumpBox = new();
    private readonly Label _hexEmptyLabel = new()
    {
        Text = "未选中报文：在上方列表单击任意一行查看完整 Hex + ASCII 转储",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Visible = true,
    };

    private readonly CardPanel _treeCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _treeHeader = new() { Text = "协议字段解码", Dock = DockStyle.Top, Height = 24, Padding = new Padding(8, 4, 8, 0) };
    private readonly TreeView _decodeTree = new();
    private readonly Label _treeEmptyLabel = new()
    {
        Text = "未选中报文：选中后展开协议头与 S7/Modbus 业务字段解码",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Visible = true,
    };

    private readonly System.Windows.Forms.Timer _keywordDebounce = new() { Interval = 220 };

    private readonly List<FrameLogEntry> _entries = [];
    private readonly List<FrameLogEntry> _visibleEntries = [];
    private readonly List<FrameLogEntry> _pausedBuffer = [];
    private readonly HashSet<string> _knownDevices = new(StringComparer.OrdinalIgnoreCase);

    private string _activeKeyword = string.Empty;
    private bool _paused;
    private bool _mainSplitInitialized;
    private bool _detailSplitInitialized;
    private bool _updatingFilterControls;
    private FrameLogEntry? _selectedEntry;
    private Func<string, FrameDecodeContext?>? _decodeContextResolver;

    public FrameLogView()
    {
        Dock = DockStyle.Fill;
        BuildLayout();
    }

    /// <summary>配置可选的设备协议解码上下文解析器，用于在详情树中展开 S7 DB / Modbus 业务字段。</summary>
    public void SetDecodeContextResolver(Func<string, FrameDecodeContext?>? resolver)
        => _decodeContextResolver = resolver;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _keywordDebounce.Stop();
            _keywordDebounce.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_mainSplit, 120, 150, ratio: 0.58, applyRatio: !_mainSplitInitialized))
        {
            _mainSplitInitialized = true;
        }

        if (UiTheme.ApplySafeSplit(_detailSplit, 180, 180, ratio: 0.52, applyRatio: !_detailSplitInitialized))
        {
            _detailSplitInitialized = true;
        }
    }

    /// <summary>追加一批新条目；暂停捕获时暂存在缓冲区，保持当前列表与选中行不动。</summary>
    public void Append(FrameLogEntry[] batch)
    {
        if (batch.Length == 0)
        {
            return;
        }

        if (_paused)
        {
            _pausedBuffer.AddRange(batch);
            if (_pausedBuffer.Count > MaxRendered)
            {
                _pausedBuffer.RemoveRange(0, _pausedBuffer.Count - MaxRendered);
            }

            UpdateStatsLabel();
            return;
        }

        AppendLiveEntries(batch);
    }

    public void Clear()
    {
        _entries.Clear();
        _visibleEntries.Clear();
        _pausedBuffer.Clear();
        _knownDevices.Clear();
        _selectedEntry = null;

        _updatingFilterControls = true;
        try
        {
            _deviceCombo.Items.Clear();
            _deviceCombo.Items.Add(AllDevicesText);
            _deviceCombo.SelectedIndex = 0;
        }
        finally
        {
            _updatingFilterControls = false;
        }

        _list.SelectedIndices.Clear();
        _list.VirtualListSize = 0;
        _list.Invalidate();
        ClearInspector();
        UpdateStatsLabel();
    }

    /// <summary>
    /// 按时间戳定位并选中最接近的可见报文（优先匹配同 <paramref name="deviceId"/>）。
    /// 若目标报文被当前筛选条件隐藏，会自动清除筛选并显示非阻塞状态提示后再定位。
    /// </summary>
    public string JumpToTimestamp(DateTimeOffset timestamp, string? deviceId = null)
    {
        if (_entries.Count == 0)
        {
            string emptyMsg = _paused && _pausedBuffer.Count > 0
                ? $"报文日志当前处于暂停捕获状态（暂存 {_pausedBuffer.Count} 条），请继续捕获后再定位"
                : "当前尚无报文记录，无法按时间戳定位";
            _detailTitleLabel.Text = emptyMsg;
            _detailTitleLabel.ForeColor = UiTheme.Colors.Warning.Fore;
            return emptyMsg;
        }

        DateTime targetTime = timestamp.LocalDateTime;
        int bestAllIndex = FindClosestIndex(_entries, targetTime, deviceId);
        if (bestAllIndex < 0)
        {
            const string noneMsg = "未找到可定位的报文记录";
            _detailTitleLabel.Text = noneMsg;
            _detailTitleLabel.ForeColor = UiTheme.Colors.Warning.Fore;
            return noneMsg;
        }

        FrameLogEntry targetEntry = _entries[bestAllIndex];
        int visibleIndex = FindExactOrClosestVisibleIndex(in targetEntry, targetTime, deviceId);
        bool relaxedFilters = false;

        if (visibleIndex < 0 && HasActiveFilters())
        {
            ResetFilterControlsCore();
            RebuildVisibleEntries();
            relaxedFilters = true;
            visibleIndex = FindExactOrClosestVisibleIndex(in targetEntry, targetTime, deviceId);
        }

        if (visibleIndex < 0 || visibleIndex >= _visibleEntries.Count)
        {
            const string missMsg = "未能在当前报文列表中定位目标报文";
            _detailTitleLabel.Text = missMsg;
            _detailTitleLabel.ForeColor = UiTheme.Colors.Warning.Fore;
            return missMsg;
        }

        FrameLogEntry matched = _visibleEntries[visibleIndex];

        // 定位后暂停自动滚动，避免后续高频报文立刻把选中行滚出视野。
        if (_autoScrollButton.Checked)
        {
            _autoScrollButton.Checked = false;
        }

        _list.SelectedIndices.Clear();
        _list.SelectedIndices.Add(visibleIndex);
        if (_list.IsHandleCreated)
        {
            _list.EnsureVisible(visibleIndex);
            _list.FocusedItem = _list.Items[visibleIndex];
        }

        _selectedEntry = matched;
        RenderInspector(in matched);

        double diffMs = Math.Abs((matched.Timestamp - targetTime).TotalMilliseconds);
        string status = relaxedFilters
            ? $"已自动清除筛选并定位到报文 {matched.Timestamp:HH:mm:ss.fff}（时间差 {diffMs:F0} ms）"
            : $"已定位到报文 {matched.Timestamp:HH:mm:ss.fff}（时间差 {diffMs:F0} ms）";

        if (relaxedFilters)
        {
            _detailTitleLabel.Text = $"已自动清除筛选定位 · {_detailTitleLabel.Text}";
            _detailTitleLabel.ForeColor = UiTheme.Colors.Warning.Fore;
        }

        return status;
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.SectionTitle(_hexHeader);
        UiTheme.SectionTitle(_treeHeader);

        _hexHeader.BackColor = UiTheme.Colors.Header;
        _treeHeader.BackColor = UiTheme.Colors.Header;
        _hexDumpBox.BorderStyle = BorderStyle.None;
        _hexDumpBox.BackColor = UiTheme.Colors.Surface;
        _hexDumpBox.ForeColor = UiTheme.Colors.Text;
        UiTheme.MutedLabel(_hexEmptyLabel);
        _hexEmptyLabel.BackColor = UiTheme.Colors.Surface;

        _decodeTree.BorderStyle = BorderStyle.None;
        _decodeTree.BackColor = UiTheme.Colors.Surface;
        _decodeTree.ForeColor = UiTheme.Colors.Text;
        _decodeTree.LineColor = UiTheme.Colors.Line;
        UiTheme.MutedLabel(_treeEmptyLabel);
        _treeEmptyLabel.BackColor = UiTheme.Colors.Surface;

        _detailTitleLabel.ForeColor = UiTheme.Colors.Muted;
        _statsLabel.ForeColor = _paused ? UiTheme.Colors.Warning.Fore : UiTheme.Colors.Muted;
        _list.Invalidate();
    }

    private void AppendLiveEntries(IReadOnlyList<FrameLogEntry> batch)
    {
        RegisterDevices(batch);

        int previousCount = _entries.Count;
        _entries.AddRange(batch);

        bool trimmed = false;
        if (_entries.Count > MaxRendered)
        {
            _entries.RemoveRange(0, _entries.Count - MaxRendered);
            trimmed = true;
        }

        if (trimmed || previousCount == 0)
        {
            RebuildVisibleEntries();
        }
        else
        {
            int addedVisible = 0;
            foreach (FrameLogEntry entry in batch)
            {
                if (MatchesFilter(in entry))
                {
                    _visibleEntries.Add(entry);
                    addedVisible++;
                }
            }

            if (addedVisible > 0)
            {
                _list.VirtualListSize = _visibleEntries.Count;
                if (_autoScrollButton.Checked && _visibleEntries.Count > 0)
                {
                    _list.EnsureVisible(_visibleEntries.Count - 1);
                }
            }
        }

        UpdateStatsLabel();
    }

    private void RegisterDevices(IEnumerable<FrameLogEntry> batch)
    {
        foreach (FrameLogEntry entry in batch)
        {
            if (string.IsNullOrWhiteSpace(entry.DeviceId))
            {
                continue;
            }

            if (_knownDevices.Add(entry.DeviceId))
            {
                _deviceCombo.Items.Add(entry.DeviceId);
            }
        }
    }

    private void RebuildVisibleEntries()
    {
        FrameLogEntry? previousSelection = _selectedEntry;

        _visibleEntries.Clear();
        for (int i = 0; i < _entries.Count; i++)
        {
            FrameLogEntry entry = _entries[i];
            if (MatchesFilter(in entry))
            {
                _visibleEntries.Add(entry);
            }
        }

        _list.SelectedIndices.Clear();
        _list.VirtualListSize = _visibleEntries.Count;
        _list.Invalidate();

        if (_visibleEntries.Count == 0)
        {
            _selectedEntry = null;
            ClearInspector();
        }
        else if (previousSelection is { } prev)
        {
            int newIndex = _visibleEntries.FindIndex(e => Equals(e, prev));
            if (newIndex >= 0)
            {
                _list.SelectedIndices.Add(newIndex);
                FrameLogEntry matched = _visibleEntries[newIndex];
                _selectedEntry = matched;
                RenderInspector(in matched);
            }
            else
            {
                _selectedEntry = null;
                ClearInspector();
            }
        }

        if (_visibleEntries.Count > 0 && _autoScrollButton.Checked && !_paused)
        {
            _list.EnsureVisible(_visibleEntries.Count - 1);
        }

        UpdateStatsLabel();
    }

    private bool MatchesFilter(in FrameLogEntry entry)
    {
        if (_deviceCombo.SelectedIndex > 0
            && _deviceCombo.SelectedItem is string device
            && !string.Equals(entry.DeviceId, device, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_directionCombo.SelectedIndex == 1 && entry.Direction != FrameDirection.Received)
        {
            return false;
        }

        if (_directionCombo.SelectedIndex == 2 && entry.Direction != FrameDirection.Sent)
        {
            return false;
        }

        if (_writesOnlyButton.Checked && !entry.IsWriteFrame)
        {
            return false;
        }

        if (_faultsOnlyButton.Checked && !entry.IsFaultOrError)
        {
            return false;
        }

        if (_activeKeyword.Length > 0)
        {
            bool textHit = (entry.Summary?.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase) ?? false)
                || (entry.DeviceId?.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase) ?? false)
                || (entry.ConnectionId?.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase) ?? false)
                || entry.ProtocolTag.Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase);

            if (!textHit)
            {
                if (entry.Raw is null || entry.Raw.Length == 0)
                {
                    return false;
                }

                bool rawHit = HexFormat.ToHex(entry.Raw).Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase)
                    || HexFormat.ToAscii(entry.Raw).Contains(_activeKeyword, StringComparison.OrdinalIgnoreCase);
                if (!rawHit)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void BuildLayout()
    {
        _actionStrip.GripStyle = ToolStripGripStyle.Hidden;
        _actionStrip.Dock = DockStyle.Top;
        _actionStrip.Items.Add(_clearButton);
        _actionStrip.Items.Add(_exportButton);
        _actionStrip.Items.Add(new ToolStripSeparator());
        _actionStrip.Items.Add(_autoScrollButton);
        _actionStrip.Items.Add(_pauseButton);
        _actionStrip.Items.Add(_statsLabel);

        _clearButton.Click += (_, _) => Clear();
        _exportButton.Click += (_, _) => ExportWithDialog();
        _pauseButton.CheckedChanged += OnPauseCheckedChanged;

        _deviceCombo.Items.Add(AllDevicesText);
        _deviceCombo.SelectedIndex = 0;
        _directionCombo.Items.AddRange(["全部方向", "RX 接收", "TX 发送"]);
        _directionCombo.SelectedIndex = 0;

        _keywordBox.ToolTipText = "搜索设备、连接、摘要、Hex 或 ASCII 内容 (Esc 清除)";
        _keywordBox.TextBox.PlaceholderText = "关键词 / 任务号 / DB / Hex (Esc)";

        _filterStrip.GripStyle = ToolStripGripStyle.Hidden;
        _filterStrip.Dock = DockStyle.Top;
        _filterStrip.Items.Add(new ToolStripLabel("设备"));
        _filterStrip.Items.Add(_deviceCombo);
        _filterStrip.Items.Add(new ToolStripLabel("方向"));
        _filterStrip.Items.Add(_directionCombo);
        _filterStrip.Items.Add(new ToolStripSeparator());
        _filterStrip.Items.Add(_writesOnlyButton);
        _filterStrip.Items.Add(_faultsOnlyButton);
        _filterStrip.Items.Add(new ToolStripSeparator());
        _filterStrip.Items.Add(new ToolStripLabel("搜索"));
        _filterStrip.Items.Add(_keywordBox);
        _filterStrip.Items.Add(_resetFilterButton);

        _deviceCombo.SelectedIndexChanged += (_, _) => OnFilterChanged();
        _directionCombo.SelectedIndexChanged += (_, _) => OnFilterChanged();
        _writesOnlyButton.CheckedChanged += (_, _) => OnFilterChanged();
        _faultsOnlyButton.CheckedChanged += (_, _) => OnFilterChanged();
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
                RebuildVisibleEntries();
            }
        };
        _resetFilterButton.Click += OnResetFilterClick;

        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.VirtualMode = true;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.Font = UiTheme.MonoFont;
        _list.RowHeight = 26;

        _list.Columns.Add("时间", 128);
        _list.Columns.Add("方向", 72, HorizontalAlignment.Center);
        _list.Columns.Add("协议", 72, HorizontalAlignment.Center);
        _list.Columns.Add("连接", 155);
        _list.Columns.Add("设备", 136);
        _list.Columns.Add("摘要", 420);
        _list.Columns.Add("原始字节预览", 220);
        _list.Columns.Add("耗时ms", 74, HorizontalAlignment.Right);

        _list.RetrieveVirtualItem += OnRetrieveVirtualItem;
        _list.SelectedIndexChanged += OnSelectedIndexChanged;
        _list.Resize += (_, _) => ResizeSummaryColumn();

        _detailStrip.GripStyle = ToolStripGripStyle.Hidden;
        _detailStrip.Dock = DockStyle.Top;
        _detailStrip.Items.Add(_detailTitleLabel);
        _detailStrip.Items.Add(_copySummaryButton);
        _detailStrip.Items.Add(_copyDumpButton);
        _detailStrip.Items.Add(_copyHexButton);

        _copyHexButton.Click += OnCopyHexClick;
        _copyDumpButton.Click += OnCopyDumpClick;
        _copySummaryButton.Click += OnCopySummaryClick;

        _hexDumpBox.Dock = DockStyle.Fill;
        _hexDumpBox.Multiline = true;
        _hexDumpBox.ReadOnly = true;
        _hexDumpBox.WordWrap = false;
        _hexDumpBox.ScrollBars = ScrollBars.None;
        _hexDumpBox.Font = UiTheme.MonoFont;
        _hexDumpBox.Visible = false;

        _hexCard.Controls.Add(_hexDumpBox);
        _hexCard.Controls.Add(_hexEmptyLabel);
        _hexCard.Controls.Add(_hexHeader);

        _decodeTree.Dock = DockStyle.Fill;
        _decodeTree.ShowLines = true;
        _decodeTree.ShowPlusMinus = true;
        _decodeTree.ShowRootLines = true;
        _decodeTree.FullRowSelect = true;
        _decodeTree.HideSelection = false;
        _decodeTree.Font = UiTheme.UiFont;
        _decodeTree.Visible = false;

        _treeCard.Controls.Add(_decodeTree);
        _treeCard.Controls.Add(_treeEmptyLabel);
        _treeCard.Controls.Add(_treeHeader);

        _detailSplit.Panel1.Controls.Add(_hexCard);
        _detailSplit.Panel2.Controls.Add(_treeCard);

        _detailPanel.Controls.Add(_detailSplit);
        _detailPanel.Controls.Add(_detailStrip);

        _mainSplit.Panel1.Controls.Add(_list);
        _mainSplit.Panel2.Controls.Add(_detailPanel);

        // Dock Z-order：Fill 先加入，Top 工具栏后加入（最后加的贴最顶）。
        Controls.Add(_mainSplit);
        Controls.Add(_filterStrip);
        Controls.Add(_actionStrip);
    }

    private void ResizeSummaryColumn()
    {
        const int summaryColIndex = 5;
        if (_list.Columns.Count <= summaryColIndex || _list.ClientSize.Width <= 0)
        {
            return;
        }

        int otherWidth = 0;
        for (int i = 0; i < _list.Columns.Count; i++)
        {
            if (i != summaryColIndex)
            {
                otherWidth += _list.Columns[i].Width;
            }
        }

        int remaining = _list.ClientSize.Width - otherWidth - 8;
        int target = remaining >= 140 ? remaining : 140;
        if (_list.Columns[summaryColIndex].Width != target)
        {
            _list.Columns[summaryColIndex].Width = target;
        }
    }

    private void OnFilterChanged()
    {
        if (_updatingFilterControls)
        {
            return;
        }

        RebuildVisibleEntries();
    }

    private void OnResetFilterClick(object? sender, EventArgs e)
    {
        ResetFilterControlsCore();
        RebuildVisibleEntries();
    }

    private void ResetFilterControlsCore()
    {
        _updatingFilterControls = true;
        try
        {
            _keywordDebounce.Stop();
            _activeKeyword = string.Empty;
            _keywordBox.Clear();
            if (_deviceCombo.Items.Count > 0)
            {
                _deviceCombo.SelectedIndex = 0;
            }

            if (_directionCombo.Items.Count > 0)
            {
                _directionCombo.SelectedIndex = 0;
            }

            _writesOnlyButton.Checked = false;
            _faultsOnlyButton.Checked = false;
        }
        finally
        {
            _updatingFilterControls = false;
        }
    }

    private bool HasActiveFilters()
        => _deviceCombo.SelectedIndex > 0
            || _directionCombo.SelectedIndex > 0
            || _writesOnlyButton.Checked
            || _faultsOnlyButton.Checked
            || _activeKeyword.Length > 0;

    private int FindExactOrClosestVisibleIndex(in FrameLogEntry targetEntry, DateTime targetTime, string? deviceId)
    {
        for (int i = 0; i < _visibleEntries.Count; i++)
        {
            if (Equals(_visibleEntries[i], targetEntry))
            {
                return i;
            }
        }

        // 如果可见列表中有时间差同样极近且同设备的条目，优先返回它；否则交给外层放宽筛选。
        int visibleBest = FindClosestIndex(_visibleEntries, targetTime, deviceId);
        if (visibleBest < 0)
        {
            return -1;
        }

        long allDiff = Math.Abs((targetEntry.Timestamp - targetTime).Ticks);
        long visibleDiff = Math.Abs((_visibleEntries[visibleBest].Timestamp - targetTime).Ticks);
        return visibleDiff <= allDiff ? visibleBest : -1;
    }

    private static int FindClosestIndex(IReadOnlyList<FrameLogEntry> source, DateTime targetTime, string? deviceId)
    {
        if (source.Count == 0)
        {
            return -1;
        }

        bool filterDevice = !string.IsNullOrWhiteSpace(deviceId);
        int bestDeviceIndex = -1;
        long bestDeviceDiff = long.MaxValue;
        int bestAnyIndex = -1;
        long bestAnyDiff = long.MaxValue;

        for (int i = 0; i < source.Count; i++)
        {
            FrameLogEntry entry = source[i];
            long diff = Math.Abs((entry.Timestamp - targetTime).Ticks);

            if (diff < bestAnyDiff)
            {
                bestAnyDiff = diff;
                bestAnyIndex = i;
            }

            if (filterDevice
                && string.Equals(entry.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                && diff < bestDeviceDiff)
            {
                bestDeviceDiff = diff;
                bestDeviceIndex = i;
            }
        }

        return bestDeviceIndex >= 0 ? bestDeviceIndex : bestAnyIndex;
    }

    private void OnPauseCheckedChanged(object? sender, EventArgs e)
    {
        _paused = _pauseButton.Checked;
        _pauseButton.Text = _paused ? "继续捕获" : "暂停捕获";

        if (!_paused && _pausedBuffer.Count > 0)
        {
            FrameLogEntry[] buffered = [.. _pausedBuffer];
            _pausedBuffer.Clear();
            AppendLiveEntries(buffered);
        }
        else
        {
            UpdateStatsLabel();
        }
    }

    private void OnRetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _visibleEntries.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        FrameLogEntry entry = _visibleEntries[e.ItemIndex];
        bool isSent = entry.Direction == FrameDirection.Sent;
        bool isFault = entry.IsFaultOrError;
        string directionLabel = isSent ? "TX ←" : "RX →";

        var item = new ListViewItem(
        [
            entry.Timestamp.ToString("HH:mm:ss.fff"),
            directionLabel,
            entry.ProtocolTag,
            entry.ConnectionId,
            entry.DeviceId,
            entry.Summary,
            entry.Raw is null ? string.Empty : HexFormat.ToHex(entry.Raw, 32),
            entry.LatencyMs.ToString("F2"),
        ])
        {
            UseItemStyleForSubItems = false,
        };

        // 严禁在此处做协议树状解码或全量 Hex 转储：仅着色与截断预览，保证高频流畅。
        item.SubItems[0].ForeColor = UiTheme.Colors.Muted;

        UiTheme.Tone dirTone = isFault
            ? UiTheme.Colors.Error
            : (isSent ? UiTheme.Colors.Ready : UiTheme.Colors.Active);
        item.SubItems[1].BackColor = dirTone.Back;
        item.SubItems[1].ForeColor = dirTone.Fore;

        item.SubItems[2].ForeColor = UiTheme.Colors.Muted;
        item.SubItems[3].ForeColor = UiTheme.Colors.Muted;
        item.SubItems[4].ForeColor = isFault ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Text;
        item.SubItems[5].ForeColor = isFault ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Text;
        item.SubItems[6].ForeColor = UiTheme.Colors.Muted;
        item.SubItems[7].ForeColor = UiTheme.Colors.Muted;

        e.Item = item;
    }

    private void OnSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_list.SelectedIndices.Count == 0)
        {
            _selectedEntry = null;
            ClearInspector();
            return;
        }

        int index = _list.SelectedIndices[0];
        if (index < 0 || index >= _visibleEntries.Count)
        {
            _selectedEntry = null;
            ClearInspector();
            return;
        }

        FrameLogEntry entry = _visibleEntries[index];
        _selectedEntry = entry;
        RenderInspector(in entry);
    }

    private void RenderInspector(in FrameLogEntry entry)
    {
        string direction = entry.Direction == FrameDirection.Sent ? "TX 发送" : "RX 接收";
        int rawLen = entry.Raw?.Length ?? 0;
        _detailTitleLabel.Text =
            $"{entry.Timestamp:HH:mm:ss.fff} · {entry.ProtocolTag} · {direction} · {entry.DeviceId} · {rawLen} 字节 · {entry.LatencyMs:F2} ms";
        _detailTitleLabel.ForeColor = entry.IsFaultOrError ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Text;

        bool hasRaw = entry.Raw is { Length: > 0 };
        _copyHexButton.Enabled = hasRaw;
        _copyDumpButton.Enabled = hasRaw;
        _copySummaryButton.Enabled = true;

        _hexEmptyLabel.Visible = false;
        _hexDumpBox.Visible = true;
        _hexDumpBox.ScrollBars = hasRaw ? ScrollBars.Both : ScrollBars.None;
        _hexDumpBox.Text = hasRaw
            ? HexFormat.FormatDump(entry.Raw)
            : "（此条报文没有原始字节记录；若需抓包请确认配置中 server.recordRawFrames 为 true）";
        _hexDumpBox.SelectionStart = 0;

        _treeEmptyLabel.Visible = false;
        _decodeTree.Visible = true;
        FrameDecodeContext? context = ResolveDecodeContextForEntry(in entry);
        IReadOnlyList<FrameDecodeNode> nodes = FrameInspector.Decode(in entry, context);
        _decodeTree.BeginUpdate();
        try
        {
            _decodeTree.Nodes.Clear();
            foreach (FrameDecodeNode node in nodes)
            {
                TreeNode treeNode = BuildTreeNode(node);
                _decodeTree.Nodes.Add(treeNode);
                treeNode.Expand();
            }
        }
        finally
        {
            _decodeTree.EndUpdate();
        }
    }

    private FrameDecodeContext? ResolveDecodeContextForEntry(in FrameLogEntry entry)
    {
        if (_decodeContextResolver is null || string.IsNullOrWhiteSpace(entry.DeviceId))
        {
            return null;
        }

        FrameDecodeContext? context = _decodeContextResolver(entry.DeviceId);
        if (context is null)
        {
            return null;
        }

        if (entry.Direction != FrameDirection.Sent)
        {
            return context;
        }

        // 对于 TX 读响应帧：若摘要里缺少起始地址，向前回溯同连接最近一条匹配的 RX 请求作为地址提示。
        if (string.Equals(entry.ProtocolTag, "Modbus", StringComparison.Ordinal)
            && FrameInspector.TryParseModbusAddrFromSummary(entry.Summary) is null)
        {
            int? startByteOffset = FindRecentModbusReadStartByteOffset(in entry);
            if (startByteOffset.HasValue)
            {
                context = context with { ModbusStartByteOffsetHint = startByteOffset };
            }
        }
        else if (string.Equals(entry.ProtocolTag, "S7", StringComparison.Ordinal)
            && FrameInspector.ParseS7DbAddressesFromSummary(entry.Summary).Count == 0)
        {
            IReadOnlyList<(int DbNumber, int ByteOffset)>? items = FindRecentS7ReadItems(in entry);
            if (items is { Count: > 0 })
            {
                context = context with { S7ReadItemsHint = items };
            }
        }

        return context;
    }

    private int? FindRecentModbusReadStartByteOffset(in FrameLogEntry response)
    {
        int startIndex = FindEntryIndexFromEnd(in response);
        if (startIndex <= 0)
        {
            return null;
        }

        byte? respFc = response.Raw is { Length: > 0 } respRaw
            ? FrameInspector.TryGetModbusFunctionCode(respRaw, response.Direction)
            : null;
        int lower = Math.Max(0, startIndex - 200);
        for (int i = startIndex - 1; i >= lower; i--)
        {
            FrameLogEntry candidate = _entries[i];
            if (candidate.Direction != FrameDirection.Received
                || !string.Equals(candidate.ProtocolTag, "Modbus", StringComparison.Ordinal)
                || !string.Equals(candidate.ConnectionId, response.ConnectionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (respFc.HasValue && candidate.Raw is { Length: > 0 } reqRaw)
            {
                byte? reqFc = FrameInspector.TryGetModbusFunctionCode(reqRaw, candidate.Direction);
                if (reqFc.HasValue && reqFc.Value != respFc.Value)
                {
                    continue;
                }
            }

            int? offset = FrameInspector.TryParseModbusAddrFromSummary(candidate.Summary);
            if (offset.HasValue)
            {
                return offset;
            }
        }

        return null;
    }

    private IReadOnlyList<(int DbNumber, int ByteOffset)>? FindRecentS7ReadItems(in FrameLogEntry response)
    {
        int startIndex = FindEntryIndexFromEnd(in response);
        if (startIndex <= 0)
        {
            return null;
        }

        int lower = Math.Max(0, startIndex - 200);
        for (int i = startIndex - 1; i >= lower; i--)
        {
            FrameLogEntry candidate = _entries[i];
            if (candidate.Direction != FrameDirection.Received
                || !string.Equals(candidate.ProtocolTag, "S7", StringComparison.Ordinal)
                || !string.Equals(candidate.ConnectionId, response.ConnectionId, StringComparison.Ordinal))
            {
                continue;
            }

            // 仅回溯 S7 Read Var（功能码 0x04），忽略 Write Var（0x05）等，避免读写交错误套地址。
            if (candidate.Raw is { Length: > 0 } reqRaw)
            {
                byte? s7Func = FrameInspector.TryGetS7FunctionCode(reqRaw);
                if (s7Func != 0x04)
                {
                    continue;
                }
            }
            else if (candidate.Summary.Contains("写入 ", StringComparison.Ordinal)
                || !candidate.Summary.Contains("读取 ", StringComparison.Ordinal))
            {
                continue;
            }

            IReadOnlyList<(int DbNumber, int ByteOffset)> items = FrameInspector.ParseS7DbAddressesFromSummary(candidate.Summary);
            if (items.Count > 0)
            {
                return items;
            }
        }

        return null;
    }

    private int FindEntryIndexFromEnd(in FrameLogEntry target)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (Equals(_entries[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private void ClearInspector()
    {
        _detailTitleLabel.Text = "选择一条报文查看完整 Hex+ASCII 与协议字段解码";
        _detailTitleLabel.ForeColor = UiTheme.Colors.Muted;
        _copyHexButton.Enabled = false;
        _copyDumpButton.Enabled = false;
        _copySummaryButton.Enabled = false;
        _hexDumpBox.Clear();
        _hexDumpBox.ScrollBars = ScrollBars.None;
        _hexDumpBox.Visible = false;
        _hexEmptyLabel.Visible = true;
        _decodeTree.Nodes.Clear();
        _decodeTree.Visible = false;
        _treeEmptyLabel.Visible = true;
    }

    private static TreeNode BuildTreeNode(FrameDecodeNode node)
    {
        string range = node.ByteLength > 0 ? $"  [+{node.ByteOffset}, {node.ByteLength}B]" : string.Empty;
        string label = string.IsNullOrEmpty(node.Value)
            ? $"{node.Name}{range}"
            : $"{node.Name}: {node.Value}{range}";

        var treeNode = new TreeNode(label);
        foreach (FrameDecodeNode child in node.Children)
        {
            treeNode.Nodes.Add(BuildTreeNode(child));
        }

        return treeNode;
    }

    private void UpdateStatsLabel()
    {
        _statsLabel.Text = _paused
            ? $"已暂停 · 新到 {_pausedBuffer.Count} 条 · 显示 {_visibleEntries.Count} / {_entries.Count} 条"
            : $"显示 {_visibleEntries.Count} / {_entries.Count} 条";
        _statsLabel.ForeColor = _paused ? UiTheme.Colors.Warning.Fore : UiTheme.Colors.Muted;
    }

    private void OnCopyHexClick(object? sender, EventArgs e)
    {
        if (_selectedEntry is { Raw: { Length: > 0 } raw })
        {
            TryCopyToClipboard(HexFormat.ToHex(raw));
        }
    }

    private void OnCopyDumpClick(object? sender, EventArgs e)
    {
        if (_selectedEntry is { Raw: { Length: > 0 } raw })
        {
            TryCopyToClipboard(HexFormat.FormatDump(raw));
        }
    }

    private void OnCopySummaryClick(object? sender, EventArgs e)
    {
        if (_selectedEntry is { } entry)
        {
            TryCopyToClipboard(entry.Summary);
        }
    }

    private static void TryCopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            // 剪贴板短暂被占用时静默忽略，避免干扰调试会话。
        }
    }

    private void ExportWithDialog()
    {
        using SaveFileDialog dialog = FileDialogs.Save(
            "导出报文日志",
            "CSV 文件|*.csv|文本文件|*.txt");

        dialog.FileName = $"frames-{DateTime.Now:yyyyMMdd-HHmmss}.csv";

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            ExportTo(dialog.FileName);
            MessageBox.Show(this, $"已导出 {_visibleEntries.Count} 条到：\n{dialog.FileName}", "导出完成");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportTo(string path)
    {
        // 带 BOM：不带的话 Excel 会按本地代码页解释，中文摘要列全是乱码。
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine("时间,方向,协议,连接,设备,摘要,原始字节,耗时ms");

        foreach (FrameLogEntry entry in _visibleEntries)
        {
            writer.Write(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            writer.Write(',');
            writer.Write(entry.Direction == FrameDirection.Sent ? "TX" : "RX");
            writer.Write(',');
            writer.Write(Escape(entry.ProtocolTag));
            writer.Write(',');
            writer.Write(Escape(entry.ConnectionId));
            writer.Write(',');
            writer.Write(Escape(entry.DeviceId));
            writer.Write(',');
            writer.Write(Escape(entry.Summary));
            writer.Write(',');
            writer.Write(entry.Raw is null ? string.Empty : HexFormat.ToHex(entry.Raw));
            writer.Write(',');
            writer.Write(entry.LatencyMs.ToString("F2"));
            writer.WriteLine();
        }
    }

    private static string Escape(string value)
        => value.Contains(',') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
}
