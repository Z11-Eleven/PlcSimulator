using PlcSimulator.Core.Protocol;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 在线连接监视器（设备无关）：
/// 上半区展示监听端点及活跃连接数，下半区展示在线客户端流量统计，
/// 支持单条精确踢断、一键断开全部连接与自动/手动刷新。
/// </summary>
public sealed class ConnectionsView : UserControl
{
    private readonly ToolStrip _toolStrip = new();
    private readonly ToolStripButton _kickSelectedButton = new("踢断选中连接")
    {
        Enabled = false,
        ToolTipText = "仅断开当前选中的单条客户端连接，不影响其他在线连接",
    };
    private readonly ToolStripButton _disconnectAllButton = new("断开全部连接")
    {
        Enabled = false,
        ToolTipText = "断开当前会话全部协议服务上的所有在线客户端连接",
    };
    private readonly ToolStripButton _refreshButton = new("立即刷新")
    {
        ToolTipText = "立即刷新监听端点与在线客户端状态",
    };
    private readonly ToolStripButton _autoRefreshButton = new("自动刷新")
    {
        CheckOnClick = true,
        Checked = true,
        ToolTipText = "每秒自动刷新在线连接与收发流量统计",
    };
    private readonly ToolStripLabel _summaryLabel = new("监听 0 个端点 · 在线 0 条连接")
    {
        Alignment = ToolStripItemAlignment.Right,
    };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    private readonly CardPanel _endpointCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _endpointHeader = new()
    {
        Text = "监听端点",
        Dock = DockStyle.Top,
        Height = 26,
        Padding = new Padding(8, 4, 8, 0),
    };
    private readonly BufferedDataGridView _endpointGrid = new();

    private readonly CardPanel _clientCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Label _clientHeader = new()
    {
        Text = "在线客户端连接",
        Dock = DockStyle.Top,
        Height = 26,
        Padding = new Padding(8, 4, 8, 0),
    };
    private readonly BufferedDataGridView _clientGrid = new();
    private readonly ContextMenuStrip _clientContextMenu = new();
    private readonly ToolStripMenuItem _ctxKickItem = new("踢断此连接");

    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 1000 };

    private Func<IReadOnlyList<ListenEndpointSnapshot>>? _getEndpoints;
    private Func<IReadOnlyList<ClientConnectionSnapshot>>? _getConnections;
    private Func<string, Task<bool>>? _disconnectClientAsync;
    private Func<Task<int>>? _disconnectAllAsync;
    private Action<string>? _notifyStatus;

    private bool _splitInitialized;
    private bool _busy;
    private bool _suppressSelectionEvents;
    private DateTime _lastAutoRefreshUtc = DateTime.MinValue;

    public ConnectionsView()
    {
        Dock = DockStyle.Fill;
        BuildLayout();
    }

    public void Bind(SimulatorSession session, Action<string>? notifyStatus = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        Bind(
            session.GetListenEndpoints,
            session.GetClientConnections,
            session.DisconnectClientAsync,
            session.DisconnectAllClientsAsync,
            notifyStatus);
    }

    public void Bind(
        Func<IReadOnlyList<ListenEndpointSnapshot>> getEndpoints,
        Func<IReadOnlyList<ClientConnectionSnapshot>> getConnections,
        Func<string, Task<bool>> disconnectClientAsync,
        Func<Task<int>> disconnectAllAsync,
        Action<string>? notifyStatus = null)
    {
        _getEndpoints = getEndpoints;
        _getConnections = getConnections;
        _disconnectClientAsync = disconnectClientAsync;
        _disconnectAllAsync = disconnectAllAsync;
        _notifyStatus = notifyStatus;
        RefreshData();
        SyncTimerState();
    }

    /// <summary>供宿主 UI 节拍调用的轻量节流刷新（自动刷新开启且距上次刷新 >= 900ms 才执行）。</summary>
    public void RefreshIfAuto()
    {
        if (!_autoRefreshButton.Checked)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        if ((now - _lastAutoRefreshUtc).TotalMilliseconds < 900)
        {
            return;
        }

        RefreshData();
    }

    public void RefreshData()
    {
        if (IsDisposed)
        {
            return;
        }

        _lastAutoRefreshUtc = DateTime.UtcNow;

        IReadOnlyList<ListenEndpointSnapshot> endpoints = _getEndpoints?.Invoke() ?? [];
        IReadOnlyList<ClientConnectionSnapshot> connections = _getConnections?.Invoke() ?? [];

        RenderEndpoints(endpoints);
        RenderConnections(connections);

        _summaryLabel.Text = $"监听 {endpoints.Count} 个端点 · 在线 {connections.Count} 条连接";
        UpdateActionButtons();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.Apply(_clientContextMenu);
        UiTheme.SectionTitle(_endpointHeader);
        UiTheme.SectionTitle(_clientHeader);
        _endpointHeader.BackColor = UiTheme.Colors.Header;
        _clientHeader.BackColor = UiTheme.Colors.Header;
        _summaryLabel.ForeColor = UiTheme.Colors.Muted;
        _kickSelectedButton.ForeColor = _kickSelectedButton.Enabled ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Muted;
        _disconnectAllButton.ForeColor = _disconnectAllButton.Enabled ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Muted;
        _endpointGrid.Invalidate();
        _clientGrid.Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_split, 110, 140, ratio: 0.36, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncTimerState();
        if (Visible && IsHandleCreated && _autoRefreshButton.Checked)
        {
            RefreshData();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SyncTimerState();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
            _clientContextMenu.Dispose();
        }

        base.Dispose(disposing);
    }

    private void BuildLayout()
    {
        _toolStrip.GripStyle = ToolStripGripStyle.Hidden;
        _toolStrip.Dock = DockStyle.Top;
        _toolStrip.Items.Add(_kickSelectedButton);
        _toolStrip.Items.Add(_disconnectAllButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_refreshButton);
        _toolStrip.Items.Add(_autoRefreshButton);
        _toolStrip.Items.Add(_summaryLabel);

        _kickSelectedButton.Click += async (_, _) => await KickSelectedAsync().ConfigureAwait(true);
        _disconnectAllButton.Click += async (_, _) =>
        {
            int count = _clientGrid.Rows.Count;
            if (count == 0)
            {
                return;
            }

            DialogResult confirm = MessageBox.Show(
                FindForm(),
                $"确定要断开当前会话全部 {count} 条在线客户端连接吗？",
                "确认断开全部连接",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (confirm == DialogResult.OK)
            {
                await DisconnectAllAsync().ConfigureAwait(true);
            }
        };
        _refreshButton.Click += (_, _) => RefreshData();
        _autoRefreshButton.CheckedChanged += (_, _) => SyncTimerState();

        _refreshTimer.Tick += (_, _) =>
        {
            if (Visible && IsHandleCreated && _autoRefreshButton.Checked)
            {
                RefreshData();
            }
        };

        ConfigureGrid(_endpointGrid);
        _endpointGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "协议", FillWeight = 65 });
        _endpointGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "监听 IP:Port", FillWeight = 160 });
        _endpointGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "角色 / 设备", FillWeight = 220 });
        _endpointGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "活跃连接数", FillWeight = 80 });

        _endpointCard.Controls.Add(_endpointGrid);
        _endpointCard.Controls.Add(_endpointHeader);

        ConfigureGrid(_clientGrid);
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "连接 ID", FillWeight = 85 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "协议", FillWeight = 60 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "监听端点", FillWeight = 145 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "客户端 IP:Port", FillWeight = 145 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "连接时长", FillWeight = 78 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "接收 (字节 / 帧)", FillWeight = 125 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "发送 (字节 / 帧)", FillWeight = 125 });
        _clientGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "最近活动", FillWeight = 95 });

        _clientGrid.SelectionChanged += (_, _) =>
        {
            if (!_suppressSelectionEvents)
            {
                UpdateActionButtons();
            }
        };
        _clientGrid.CellMouseDown += OnClientGridMouseDown;

        _ctxKickItem.Click += async (_, _) => await KickSelectedAsync().ConfigureAwait(true);
        _clientContextMenu.Items.Add(_ctxKickItem);
        _clientGrid.ContextMenuStrip = _clientContextMenu;

        _clientCard.Controls.Add(_clientGrid);
        _clientCard.Controls.Add(_clientHeader);

        _split.Panel1.Controls.Add(_endpointCard);
        _split.Panel2.Controls.Add(_clientCard);

        Controls.Add(_split);
        Controls.Add(_toolStrip);
    }

    private static void ConfigureGrid(BufferedDataGridView grid)
    {
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.DataError += (_, e) => e.ThrowException = false;
    }

    private void RenderEndpoints(IReadOnlyList<ListenEndpointSnapshot> endpoints)
    {
        if (_endpointGrid.Rows.Count == endpoints.Count)
        {
            for (int i = 0; i < endpoints.Count; i++)
            {
                ListenEndpointSnapshot ep = endpoints[i];
                DataGridViewRow row = _endpointGrid.Rows[i];
                UpdateCell(row, 0, ep.Protocol);
                UpdateCell(row, 1, ep.Endpoint);
                UpdateCell(row, 2, ep.RoleOrDevice);
                UpdateCell(row, 3, ep.ActiveConnections.ToString());
            }

            return;
        }

        _endpointGrid.Rows.Clear();
        foreach (ListenEndpointSnapshot ep in endpoints)
        {
            _endpointGrid.Rows.Add(ep.Protocol, ep.Endpoint, ep.RoleOrDevice, ep.ActiveConnections.ToString());
        }
    }

    private void RenderConnections(IReadOnlyList<ClientConnectionSnapshot> connections)
    {
        string? selectedId = SelectedConnectionId();
        DateTimeOffset now = DateTimeOffset.Now;

        bool sameShape = _clientGrid.Rows.Count == connections.Count;
        if (sameShape)
        {
            for (int i = 0; i < connections.Count; i++)
            {
                if (!string.Equals(_clientGrid.Rows[i].Tag as string, connections[i].ConnectionId, StringComparison.OrdinalIgnoreCase))
                {
                    sameShape = false;
                    break;
                }
            }
        }

        if (sameShape)
        {
            for (int i = 0; i < connections.Count; i++)
            {
                PopulateConnectionRow(_clientGrid.Rows[i], connections[i], now);
            }

            return;
        }

        _suppressSelectionEvents = true;
        try
        {
            _clientGrid.Rows.Clear();
            int restoreIndex = -1;

            for (int i = 0; i < connections.Count; i++)
            {
                ClientConnectionSnapshot conn = connections[i];
                int rowIndex = _clientGrid.Rows.Add(
                    conn.ConnectionId,
                    conn.Protocol,
                    conn.ListenEndpoint,
                    conn.RemoteEndpoint,
                    FormatDuration(now - conn.ConnectedAt),
                    FormatTraffic(conn.BytesReceived, conn.FramesReceived),
                    FormatTraffic(conn.BytesSent, conn.FramesSent),
                    conn.LastActivityAt.ToString("HH:mm:ss.fff"));
                _clientGrid.Rows[rowIndex].Tag = conn.ConnectionId;

                if (selectedId is not null
                    && string.Equals(conn.ConnectionId, selectedId, StringComparison.OrdinalIgnoreCase))
                {
                    restoreIndex = rowIndex;
                }
            }

            _clientGrid.ClearSelection();
            if (restoreIndex >= 0 && restoreIndex < _clientGrid.Rows.Count)
            {
                _clientGrid.Rows[restoreIndex].Selected = true;
                _clientGrid.CurrentCell = _clientGrid.Rows[restoreIndex].Cells[0];
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private static void PopulateConnectionRow(DataGridViewRow row, ClientConnectionSnapshot conn, DateTimeOffset now)
    {
        UpdateCell(row, 0, conn.ConnectionId);
        UpdateCell(row, 1, conn.Protocol);
        UpdateCell(row, 2, conn.ListenEndpoint);
        UpdateCell(row, 3, conn.RemoteEndpoint);
        UpdateCell(row, 4, FormatDuration(now - conn.ConnectedAt));
        UpdateCell(row, 5, FormatTraffic(conn.BytesReceived, conn.FramesReceived));
        UpdateCell(row, 6, FormatTraffic(conn.BytesSent, conn.FramesSent));
        UpdateCell(row, 7, conn.LastActivityAt.ToString("HH:mm:ss.fff"));
    }

    private static void UpdateCell(DataGridViewRow row, int columnIndex, string value)
    {
        if (!string.Equals(row.Cells[columnIndex].Value as string, value, StringComparison.Ordinal))
        {
            row.Cells[columnIndex].Value = value;
        }
    }

    private string? SelectedConnectionId()
    {
        if (_clientGrid.SelectedRows.Count > 0)
        {
            return _clientGrid.SelectedRows[0].Tag as string;
        }

        return _clientGrid.CurrentRow?.Tag as string;
    }

    private void UpdateActionButtons()
    {
        bool hasSelection = !_busy && !string.IsNullOrWhiteSpace(SelectedConnectionId()) && _disconnectClientAsync is not null;
        bool hasAny = !_busy && _clientGrid.Rows.Count > 0 && _disconnectAllAsync is not null;

        _kickSelectedButton.Enabled = hasSelection;
        _ctxKickItem.Enabled = hasSelection;
        _disconnectAllButton.Enabled = hasAny;

        _kickSelectedButton.ForeColor = hasSelection ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Muted;
        _disconnectAllButton.ForeColor = hasAny ? UiTheme.Colors.Error.Fore : UiTheme.Colors.Muted;
    }

    private void OnClientGridMouseDown(object? sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right || e.RowIndex < 0 || e.RowIndex >= _clientGrid.Rows.Count)
        {
            return;
        }

        _clientGrid.ClearSelection();
        _clientGrid.Rows[e.RowIndex].Selected = true;
        _clientGrid.CurrentCell = _clientGrid.Rows[e.RowIndex].Cells[Math.Max(0, e.ColumnIndex)];
        UpdateActionButtons();
    }

    private async Task KickSelectedAsync()
    {
        if (_busy || _disconnectClientAsync is null)
        {
            return;
        }

        string? connectionId = SelectedConnectionId();
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        _busy = true;
        UpdateActionButtons();

        try
        {
            bool kicked = await _disconnectClientAsync(connectionId).ConfigureAwait(true);
            if (IsDisposed)
            {
                return;
            }

            RefreshData();
            _notifyStatus?.Invoke(kicked
                ? $"已踢断客户端连接 {connectionId}"
                : $"连接 {connectionId} 已关闭或不存在");
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _notifyStatus?.Invoke($"踢断连接失败：{ex.Message}");
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateActionButtons();
            }
        }
    }

    private async Task DisconnectAllAsync()
    {
        if (_busy || _disconnectAllAsync is null)
        {
            return;
        }

        _busy = true;
        UpdateActionButtons();

        try
        {
            int count = await _disconnectAllAsync().ConfigureAwait(true);
            if (IsDisposed)
            {
                return;
            }

            RefreshData();
            _notifyStatus?.Invoke(count > 0
                ? $"已断开全部 {count} 条在线客户端连接"
                : "当前没有可断开的在线连接");
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _notifyStatus?.Invoke($"断开全部连接失败：{ex.Message}");
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UpdateActionButtons();
            }
        }
    }

    private void SyncTimerState()
    {
        if (IsDisposed)
        {
            return;
        }

        bool shouldRun = _autoRefreshButton.Checked && Visible && IsHandleCreated && _getConnections is not null;
        if (shouldRun)
        {
            if (!_refreshTimer.Enabled)
            {
                _refreshTimer.Start();
            }
        }
        else if (_refreshTimer.Enabled)
        {
            _refreshTimer.Stop();
        }
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        if (duration.TotalMinutes < 1)
        {
            return $"{(int)duration.TotalSeconds}s";
        }

        if (duration.TotalHours < 1)
        {
            return $"{duration.Minutes:D2}:{duration.Seconds:D2}";
        }

        return $"{(int)duration.TotalHours}h {duration.Minutes:D2}m";
    }

    private static string FormatTraffic(long bytes, long frames)
    {
        string sizeText = bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            _ => $"{bytes / (1024.0 * 1024.0):F2} MB",
        };

        return $"{sizeText} / {frames} 帧";
    }
}
