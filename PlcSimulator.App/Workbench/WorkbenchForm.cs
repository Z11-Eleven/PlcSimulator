using PlcSimulator.App.Shared;
using PlcSimulator.App.Shared.Help;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Workbench;

/// <summary>
/// 原生 WinForms 轻量单工作台（REQ-P2-01）：
/// 左侧可折叠会话导航树 + 中央多会话页签（支持左右分屏对照与平滑弹出独立窗口）+ 底部可折叠全局日志抽屉。
/// 100% 复用现有 <see cref="SimulatorWindowBase"/> 子窗口（非顶层嵌入），零外部依赖。
/// </summary>
internal sealed class WorkbenchForm : Form
{
    private const int UiRefreshMs = 300;

    private readonly IWorkbenchHost _host;
    private readonly AppSettings? _settings;
    private readonly System.Windows.Forms.Timer _uiTimer = new();

    private readonly ToolStrip _toolStrip = new() { GripStyle = ToolStripGripStyle.Hidden };
    private readonly ToolStripButton _navToggleButton = new("导航栏") { CheckOnClick = true, Checked = true, ToolTipText = "折叠或展开左侧会话导航树" };
    private readonly ToolStripButton _startAllButton = new("全部启动") { ToolTipText = "启动所有尚未运行的配置" };
    private readonly ToolStripButton _stopAllButton = new("全部停止") { ToolTipText = "停止所有运行中的配置" };
    private readonly ToolStripButton _openConfigButton = new("打开配置…") { ToolTipText = "加载一份新的 JSON 配置文件 (Ctrl+O)" };
    private readonly ToolStripButton _splitCompareButton = new("左右分屏对照") { CheckOnClick = true, Checked = false, ToolTipText = "并排展示两份配置（如堆垛机 + 输送机同屏联调）" };
    private readonly ToolStripButton _drawerToggleButton = new("全局日志抽屉") { CheckOnClick = true, Checked = false, ToolTipText = "折叠或展开底部跨会话实时日志与摘要抽屉" };
    private readonly ToolStripButton _scenarioApiButton = new("剧本 / HTTP API…") { ToolTipText = "打开轻量测试剧本引擎与可选本地回环 HTTP 控制 API" };
    private readonly ToolStripButton _overviewButton = new("总览窗口") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "切回会话总览窗口" };
    private readonly ToolStripDropDownButton _themeButton = new("外观") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "切换经典蓝 / 浅色绿 / 深色值守主题" };
    private readonly ToolStripButton _helpButton = new("帮助") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "打开帮助中心 (F1)" };
    private readonly List<ToolStripMenuItem> _themeMenuItems = [];

    private readonly SplitContainer _outerSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
        Panel2Collapsed = true,
    };

    private readonly SplitContainer _navSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
    };

    private readonly SplitContainer _workspaceSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Vertical,
        Panel2Collapsed = true,
    };

    private readonly CardPanel _navCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _navHeader = new() { Dock = DockStyle.Top, Height = 32, Padding = new Padding(10, 6, 8, 4) };
    private readonly Label _navTitle = new() { Text = "会话与设备导航", Dock = DockStyle.Left, AutoSize = true };
    private readonly Label _navHint = new() { Text = "单击打开 · 右键分屏/弹出", Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(10, 2, 8, 2) };
    private readonly TreeView _navTree = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        FullRowSelect = true,
        HideSelection = false,
        ShowLines = true,
        ShowPlusMinus = true,
        ShowRootLines = true,
        ItemHeight = 24,
    };

    private readonly ContextMenuStrip _treeMenu = new();
    private readonly ToolStripMenuItem _menuOpenPrimary = new("在主工作区打开");
    private readonly ToolStripMenuItem _menuOpenSecondary = new("在右侧对照区打开");
    private readonly ToolStripMenuItem _menuPopOut = new("弹出独立窗口");
    private readonly ToolStripMenuItem _menuToggleRun = new("启动");
    private readonly ToolStripMenuItem _menuReload = new("重新加载");
    private readonly ToolStripMenuItem _menuUnload = new("卸载配置");

    private readonly WorkbenchPane _primaryPane;
    private readonly WorkbenchPane _secondaryPane;
    private readonly WorkbenchDrawerControl _drawer = new();

    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _statusLabel = new("工作台就绪：点击左侧会话开始调试") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusSeparator = new("  |  ") { Visible = false };
    private readonly ToolStripStatusLabel _summaryLabel = new();

    /// <summary>当前嵌入在工作台中的会话映射（按配置路径索引）。</summary>
    private readonly Dictionary<string, EmbeddedEntry> _embedded = new(StringComparer.OrdinalIgnoreCase);

    private bool _outerSplitInitialized;
    private bool _navSplitInitialized;
    private bool _workspaceSplitInitialized;
    private double _preferredSplitRatio = 0.50;
    private bool _closing;

    public WorkbenchForm(IWorkbenchHost host)
        : this(host, settings: null)
    {
    }

    public WorkbenchForm(IWorkbenchHost host, AppSettings? settings)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _settings = settings;

        Text = "PLC 模拟器 — 单工作台";
        Font = UiTheme.UiFont;
        MinimumSize = new Size(980, 600);
        Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 900);
        Size = new Size(
            Math.Min(1600, Math.Max(MinimumSize.Width, workArea.Width - 24)),
            Math.Min(900, Math.Max(MinimumSize.Height, workArea.Height - 24)));
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        UiIcons.ApplyAppIcon(this);

        _primaryPane = new WorkbenchPane(isSecondary: false);
        _secondaryPane = new WorkbenchPane(isSecondary: true);

        BuildToolbar();
        BuildNavPanel();
        BuildWorkspacePanes();
        BuildLayout();

        if (_settings is not null)
        {
            _preferredSplitRatio = Math.Clamp(_settings.WorkbenchSplitRatio, 0.2, 0.8);
            SetNavVisible(_settings.WorkbenchNavVisible);
            SetSplitCompareMode(_settings.WorkbenchSplitCompare);
            SetDrawerVisible(_settings.WorkbenchDrawerVisible);
        }

        UiTheme.Changed += OnThemeChanged;
        ApplyTheme();
        SyncSessions();

        _uiTimer.Interval = UiRefreshMs;
        _uiTimer.Tick += OnUiTick;
        _uiTimer.Start();
    }

    /// <summary>底部抽屉控件（预留给 P1-04 等扩展页签挂载）。</summary>
    public WorkbenchDrawerControl Drawer => _drawer;

    public bool IsSplitCompareEnabled => !_workspaceSplit.Panel2Collapsed;

    public bool IsDrawerVisible => !_outerSplit.Panel2Collapsed;

    public void SetSplitCompareMode(bool enabled)
    {
        if (_splitCompareButton.Checked != enabled)
        {
            _splitCompareButton.Checked = enabled;
        }

        _workspaceSplit.Panel2Collapsed = !enabled;
        if (enabled)
        {
            ApplyAllSafeSplits(forceRatio: true);
        }
        else
        {
            // 关闭左右分屏时，将右侧对照区所有会话平滑并回主工作区，不丢任何页面。
            foreach (EmbeddedEntry entry in _embedded.Values.Where(static e => e.InSecondary).ToList())
            {
                MoveEntryBetweenPanes(entry, toSecondary: false);
            }
        }

        UpdatePaneActions();
    }

    public void SetDrawerVisible(bool visible)
    {
        if (_drawerToggleButton.Checked != visible)
        {
            _drawerToggleButton.Checked = visible;
        }

        _outerSplit.Panel2Collapsed = !visible;
        if (visible)
        {
            ApplyAllSafeSplits(forceRatio: !_outerSplitInitialized);
            _drawer.RefreshFromSessions(_host.Sessions);
        }
    }

    public void SetNavVisible(bool visible)
    {
        if (_navToggleButton.Checked != visible)
        {
            _navToggleButton.Checked = visible;
        }

        _navSplit.Panel1Collapsed = !visible;
        if (visible)
        {
            ApplyAllSafeSplits(forceRatio: false);
        }
    }

    /// <summary>在主工作区打开或切换到指定会话。</summary>
    public void OpenSessionInPrimary(SimulatorSession session)
        => OpenSessionInPane(session, inSecondary: false);

    /// <summary>在右侧对照工作区打开或切换到指定会话（自动开启左右分屏）。</summary>
    public void OpenSessionInSecondary(SimulatorSession session)
    {
        if (!IsSplitCompareEnabled)
        {
            SetSplitCompareMode(true);
        }

        OpenSessionInPane(session, inSecondary: true);
    }

    /// <summary>将当前嵌入的会话平滑弹出为独立顶层窗口；若尚未嵌入则直接打开独立窗口。</summary>
    public void PopOutSession(SimulatorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!_embedded.TryGetValue(session.Path, out EmbeddedEntry? entry))
        {
            _host.OpenStandaloneWindow(session);
            SetStatus($"已以独立窗口打开：{session.DisplayName}");
            return;
        }

        WorkbenchPane pane = entry.InSecondary ? _secondaryPane : _primaryPane;
        _embedded.Remove(session.Path);

        SimulatorWindowBase window = entry.Window;
        pane.RemoveTab(entry.Page, window);

        window.PrepareForPopOut(_host.AllocateNextWindowLocation());
        _host.AttachPoppedOutWindow(session, window);
        window.Show();
        window.Activate();

        UpdatePaneActions();
        SetStatus($"已弹出独立窗口：{session.DisplayName}（保持运行状态与当前页签）");
    }

    /// <summary>关闭工作台中的指定会话页签（仅回收界面，不停止后台服务）。</summary>
    public void CloseEmbeddedSession(SimulatorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!_embedded.TryGetValue(session.Path, out EmbeddedEntry? entry))
        {
            return;
        }

        WorkbenchPane pane = entry.InSecondary ? _secondaryPane : _primaryPane;
        _embedded.Remove(session.Path);

        pane.RemoveTab(entry.Page, entry.Window);
        entry.Window.Close();
        entry.Window.Dispose();

        UpdatePaneActions();
        SetStatus(session.IsRunning
            ? $"已关闭页签：{session.DisplayName}（引擎仍在后台运行）"
            : $"已关闭页签：{session.DisplayName}");
    }

    /// <summary>同步主窗口会话列表变更（新增/卸载/重载配置时由宿主调用）。</summary>
    public void SyncSessions()
    {
        if (IsDisposed || _closing)
        {
            return;
        }

        IReadOnlyList<SimulatorSession> sessions = _host.Sessions;
        HashSet<string> alivePaths = new(sessions.Select(static s => s.Path), StringComparer.OrdinalIgnoreCase);

        // 移除已被卸载的会话页签。
        foreach (string stalePath in _embedded.Keys.Where(p => !alivePaths.Contains(p)).ToList())
        {
            EmbeddedEntry entry = _embedded[stalePath];
            _embedded.Remove(stalePath);
            WorkbenchPane pane = entry.InSecondary ? _secondaryPane : _primaryPane;
            pane.RemoveTab(entry.Page, entry.Window);
            entry.Window.Close();
            entry.Window.Dispose();
        }

        RebuildNavTree(sessions);
        _drawer.SyncSessions(sessions);
        RefreshDynamicMetrics();
        UpdatePaneActions();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        ApplyAllSafeSplits(forceRatio: false);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState != FormWindowState.Minimized && IsHandleCreated && !IsDisposed)
        {
            ApplyAllSafeSplits(forceRatio: false);
            RefreshDynamicMetrics();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Control && e.KeyCode == Keys.O)
        {
            e.SuppressKeyPress = true;
            OnOpenConfigClick(this, EventArgs.Empty);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F1)
        {
            HelpCenter.Open(this, HelpTopic.Workbench);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        _uiTimer.Stop();

        if (_settings is not null)
        {
            _settings.WorkbenchNavVisible = !_navSplit.Panel1Collapsed;
            _settings.WorkbenchSplitCompare = !_workspaceSplit.Panel2Collapsed;
            _settings.WorkbenchDrawerVisible = !_outerSplit.Panel2Collapsed;
            if (!_workspaceSplit.Panel2Collapsed && _workspaceSplit.Width > 50)
            {
                _settings.WorkbenchSplitRatio = Math.Clamp((double)_workspaceSplit.SplitterDistance / _workspaceSplit.Width, 0.2, 0.8);
            }
            _settings.Save();
        }

        // 仅回收工作台内嵌的视图（不停任何运行中的后台引擎），回到总览后服务照常运行。
        foreach (EmbeddedEntry entry in _embedded.Values.ToList())
        {
            WorkbenchPane pane = entry.InSecondary ? _secondaryPane : _primaryPane;
            pane.RemoveTab(entry.Page, entry.Window);
            entry.Window.Close();
            entry.Window.Dispose();
        }

        _embedded.Clear();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        UiTheme.Changed -= OnThemeChanged;
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UiTheme.Changed -= OnThemeChanged;
            _uiTimer.Dispose();
            _treeMenu.Dispose();
        }

        base.Dispose(disposing);
    }

    private void BuildToolbar()
    {
        foreach (AppTheme theme in new[] { AppTheme.ClassicBlue, AppTheme.LightGreen, AppTheme.DarkWatch })
        {
            var item = new ToolStripMenuItem(UiTheme.DisplayName(theme)) { Tag = theme };
            item.Click += (_, _) => _host.SelectTheme(theme);
            _themeMenuItems.Add(item);
            _themeButton.DropDownItems.Add(item);
        }

        _navToggleButton.CheckedChanged += (_, _) => SetNavVisible(_navToggleButton.Checked);
        _startAllButton.Click += OnStartAllClick;
        _stopAllButton.Click += OnStopAllClick;
        _openConfigButton.Click += OnOpenConfigClick;
        _splitCompareButton.CheckedChanged += (_, _) => SetSplitCompareMode(_splitCompareButton.Checked);
        _drawerToggleButton.CheckedChanged += (_, _) => SetDrawerVisible(_drawerToggleButton.Checked);
        _scenarioApiButton.Click += (_, _) => _host.OpenScenarioAndApiWindow();
        _overviewButton.Click += (_, _) => _host.ActivateOverview();
        _helpButton.Click += (_, _) => HelpCenter.Open(this, HelpTopic.Workbench);

        _toolStrip.Items.Add(_navToggleButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_startAllButton);
        _toolStrip.Items.Add(_stopAllButton);
        _toolStrip.Items.Add(_openConfigButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_splitCompareButton);
        _toolStrip.Items.Add(_drawerToggleButton);
        _toolStrip.Items.Add(_scenarioApiButton);
        _toolStrip.Items.Add(_helpButton);
        _toolStrip.Items.Add(_themeButton);
        _toolStrip.Items.Add(_overviewButton);
    }

    private void BuildNavPanel()
    {
        _menuOpenPrimary.Font = UiTheme.UiFontBold;
        _menuOpenPrimary.Click += (_, _) =>
        {
            if (SelectedNavSession() is SimulatorSession session)
            {
                OpenSessionInPrimary(session);
            }
        };
        _menuOpenSecondary.Click += (_, _) =>
        {
            if (SelectedNavSession() is SimulatorSession session)
            {
                OpenSessionInSecondary(session);
            }
        };
        _menuPopOut.Click += (_, _) =>
        {
            if (SelectedNavSession() is SimulatorSession session)
            {
                PopOutSession(session);
            }
        };
        _menuToggleRun.Click += OnToggleNavSessionClick;
        _menuReload.Click += OnReloadNavSessionClick;
        _menuUnload.Click += OnUnloadNavSessionClick;

        _treeMenu.Items.AddRange(
        [
            _menuOpenPrimary,
            _menuOpenSecondary,
            _menuPopOut,
            new ToolStripSeparator(),
            _menuToggleRun,
            _menuReload,
            new ToolStripSeparator(),
            _menuUnload,
        ]);

        _treeMenu.Opening += (_, e) =>
        {
            SimulatorSession? session = SelectedNavSession();
            if (session is null)
            {
                e.Cancel = true;
                return;
            }

            _menuToggleRun.Text = session.IsRunning ? "停止" : "启动";
            _menuToggleRun.Enabled = !_host.IsBusy;
            _menuReload.Enabled = !_host.IsBusy && File.Exists(session.Path);
            _menuUnload.Enabled = !_host.IsBusy;
        };

        _navTree.ContextMenuStrip = _treeMenu;
        _navTree.NodeMouseClick += (_, e) =>
        {
            _navTree.SelectedNode = e.Node;
            if (e.Button == MouseButtons.Left && ResolveSessionFromNode(e.Node) is SimulatorSession session)
            {
                OpenSessionInPrimary(session);
            }
        };
        _navTree.NodeMouseDoubleClick += (_, e) =>
        {
            if (ResolveSessionFromNode(e.Node) is SimulatorSession session)
            {
                OpenSessionInPrimary(session);
            }
        };

        _navHeader.Controls.Add(_navTitle);
        _navCard.Controls.Add(_navTree);
        _navCard.Controls.Add(_navHint);
        _navCard.Controls.Add(_navHeader);
    }

    private void BuildWorkspacePanes()
    {
        _primaryPane.MoveRequested += (_, _) =>
        {
            if (_primaryPane.SelectedSession() is SimulatorSession session)
            {
                if (!IsSplitCompareEnabled)
                {
                    SetSplitCompareMode(true);
                }

                if (_embedded.TryGetValue(session.Path, out EmbeddedEntry? entry))
                {
                    MoveEntryBetweenPanes(entry, toSecondary: true);
                }
            }
        };
        _primaryPane.PopOutRequested += (_, _) =>
        {
            if (_primaryPane.SelectedSession() is SimulatorSession session)
            {
                PopOutSession(session);
            }
        };
        _primaryPane.CloseTabRequested += (_, _) =>
        {
            if (_primaryPane.SelectedSession() is SimulatorSession session)
            {
                CloseEmbeddedSession(session);
            }
        };

        _secondaryPane.MoveRequested += (_, _) =>
        {
            if (_secondaryPane.SelectedSession() is SimulatorSession session
                && _embedded.TryGetValue(session.Path, out EmbeddedEntry? entry))
            {
                MoveEntryBetweenPanes(entry, toSecondary: false);
            }
        };
        _secondaryPane.PopOutRequested += (_, _) =>
        {
            if (_secondaryPane.SelectedSession() is SimulatorSession session)
            {
                PopOutSession(session);
            }
        };
        _secondaryPane.CloseTabRequested += (_, _) =>
        {
            if (_secondaryPane.SelectedSession() is SimulatorSession session)
            {
                CloseEmbeddedSession(session);
            }
        };

        _drawer.SessionLocateRequested += (_, session) => OpenSessionInPrimary(session);
        _drawer.EventLocateRequested += (_, args) =>
        {
            OpenSessionInPrimary(args.Session);
            if (_embedded.TryGetValue(args.Session.Path, out EmbeddedEntry? entry))
            {
                string status = entry.Window.LocateFrameByTimestamp(args.Timestamp, args.DeviceId);
                SetStatus(status);
            }
        };
        _drawer.CollapseRequested += (_, _) => SetDrawerVisible(false);
    }

    private void BuildLayout()
    {
        _workspaceSplit.Panel1.Padding = new Padding(4, 4, 2, 4);
        _workspaceSplit.Panel2.Padding = new Padding(2, 4, 4, 4);
        _workspaceSplit.Panel1.Controls.Add(_primaryPane);
        _workspaceSplit.Panel2.Controls.Add(_secondaryPane);

        _navSplit.Panel1.Padding = new Padding(6, 4, 2, 4);
        _navSplit.Panel2.Padding = new Padding(2, 0, 2, 0);
        _navSplit.Panel1.Controls.Add(_navCard);
        _navSplit.Panel2.Controls.Add(_workspaceSplit);

        _outerSplit.Panel1.Controls.Add(_navSplit);
        _outerSplit.Panel2.Padding = new Padding(6, 2, 6, 4);
        _outerSplit.Panel2.Controls.Add(_drawer);

        _statusStrip.Items.Add(_statusLabel);
        _statusStrip.Items.Add(_statusSeparator);
        _statusStrip.Items.Add(_summaryLabel);

        Controls.Add(_outerSplit);
        Controls.Add(_toolStrip);
        Controls.Add(_statusStrip);
    }

    private void ApplyAllSafeSplits(bool forceRatio)
    {
        if (!_outerSplit.Panel2Collapsed)
        {
            if (UiTheme.ApplySafeSplit(_outerSplit, 240, 150, ratio: 0.72, applyRatio: forceRatio || !_outerSplitInitialized))
            {
                _outerSplitInitialized = true;
            }
        }

        if (!_navSplit.Panel1Collapsed)
        {
            if (UiTheme.ApplySafeSplit(_navSplit, 220, 420, ratio: 0.19, applyRatio: forceRatio || !_navSplitInitialized))
            {
                _navSplitInitialized = true;
            }
        }

        if (!_workspaceSplit.Panel2Collapsed)
        {
            if (UiTheme.ApplySafeSplit(_workspaceSplit, 280, 280, ratio: _preferredSplitRatio, applyRatio: forceRatio || !_workspaceSplitInitialized))
            {
                _workspaceSplitInitialized = true;
            }
        }
    }

    private void OpenSessionInPane(SimulatorSession session, bool inSecondary)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (_embedded.TryGetValue(session.Path, out EmbeddedEntry? existing))
        {
            if (existing.InSecondary != inSecondary)
            {
                MoveEntryBetweenPanes(existing, toSecondary: inSecondary);
            }
            else
            {
                WorkbenchPane pane = inSecondary ? _secondaryPane : _primaryPane;
                pane.SelectTab(existing.Page);
            }

            SetStatus($"已切到：{session.DisplayName}");
            return;
        }

        // 若该会话当前已在独立窗口中打开，将其平滑迁入嵌入；否则新建窗口实例。
        SimulatorWindowBase window = _host.DetachStandaloneWindow(session) ?? _host.CreateSessionWindow(session);
        window.PrepareForEmbedding();

        WorkbenchPane targetPane = inSecondary ? _secondaryPane : _primaryPane;
        TabPage page = targetPane.AddSessionTab(session, window);
        window.Show();

        _embedded[session.Path] = new EmbeddedEntry(session, window, page, inSecondary);
        UpdatePaneActions();
        SetStatus(inSecondary
            ? $"已在右侧对照区打开：{session.DisplayName}"
            : $"已在工作台打开：{session.DisplayName}");
    }

    private void MoveEntryBetweenPanes(EmbeddedEntry entry, bool toSecondary)
    {
        if (entry.InSecondary == toSecondary)
        {
            return;
        }

        WorkbenchPane sourcePane = entry.InSecondary ? _secondaryPane : _primaryPane;
        WorkbenchPane destPane = toSecondary ? _secondaryPane : _primaryPane;

        sourcePane.RemoveTab(entry.Page, entry.Window);
        TabPage newPage = destPane.AddSessionTab(entry.Session, entry.Window);
        entry.Window.Show();

        entry.Page = newPage;
        entry.InSecondary = toSecondary;
        UpdatePaneActions();
        SetStatus(toSecondary
            ? $"已将 {entry.Session.DisplayName} 移至右侧对照区"
            : $"已将 {entry.Session.DisplayName} 移回主工作区");
    }

    private void UpdatePaneActions()
    {
        _primaryPane.UpdateHeaderState();
        _secondaryPane.UpdateHeaderState();
    }

    private void RebuildNavTree(IReadOnlyList<SimulatorSession> sessions)
    {
        string? selectedPath = SelectedNavSession()?.Path;
        HashSet<string> expanded = new(StringComparer.OrdinalIgnoreCase);
        foreach (TreeNode root in _navTree.Nodes)
        {
            if (root.IsExpanded && root.Tag is SimulatorSession s)
            {
                expanded.Add(s.Path);
            }
        }

        _navTree.BeginUpdate();
        try
        {
            _navTree.Nodes.Clear();

            foreach (SimulatorSession session in sessions)
            {
                var root = new TreeNode(FormatNavRootText(session)) { Tag = session };
                root.Nodes.Add(new TreeNode($"构成：{session.DeviceSummary}") { Tag = session });
                root.Nodes.Add(new TreeNode($"监听：{session.ConfiguredEndpointSummary}") { Tag = session });
                root.Nodes.Add(new TreeNode($"联动：{session.InteractionStatus.Text}") { Tag = session });
                root.Nodes.Add(new TreeNode("速率：0.0 msg/s") { Tag = session });

                _navTree.Nodes.Add(root);
                if (expanded.Contains(session.Path) || sessions.Count <= 3)
                {
                    root.Expand();
                }

                if (selectedPath is not null && string.Equals(session.Path, selectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    _navTree.SelectedNode = root;
                }
            }
        }
        finally
        {
            _navTree.EndUpdate();
        }
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized || _closing || IsDisposed)
        {
            return;
        }

        RefreshDynamicMetrics();
    }

    private void RefreshDynamicMetrics()
    {
        IReadOnlyList<SimulatorSession> sessions = _host.Sessions;
        int running = 0;
        int failed = 0;
        int totalConnections = 0;

        for (int i = 0; i < _navTree.Nodes.Count; i++)
        {
            TreeNode root = _navTree.Nodes[i];
            if (root.Tag is not SimulatorSession session)
            {
                continue;
            }

            if (session.IsRunning)
            {
                running++;
            }
            else if (!string.IsNullOrWhiteSpace(session.LastStartError))
            {
                failed++;
            }

            totalConnections += session.ActiveConnectionCount;
            double rate = session.SampleFramesPerSecond();

            string rootText = FormatNavRootText(session);
            if (!string.Equals(root.Text, rootText, StringComparison.Ordinal))
            {
                root.Text = rootText;
            }

            Color rootFore = session.IsRunning
                ? UiTheme.Colors.Ready.Fore
                : !string.IsNullOrWhiteSpace(session.LastStartError)
                    ? UiTheme.Colors.Error.Fore
                    : UiTheme.Colors.Muted;
            if (root.ForeColor != rootFore)
            {
                root.ForeColor = rootFore;
            }

            if (root.Nodes.Count >= 4)
            {
                UpdateChildNode(root.Nodes[0], $"构成：{session.DeviceSummary}", UiTheme.Colors.Text);
                UpdateChildNode(root.Nodes[1], $"监听：{session.ConfiguredEndpointSummary}", UiTheme.Colors.Muted);
                InteractionStatusSummary interaction = session.InteractionStatus;
                Color linkFore = interaction.State switch
                {
                    InteractionLinkState.Linked => UiTheme.Colors.Ready.Fore,
                    InteractionLinkState.WaitingPeer => UiTheme.Colors.Warning.Fore,
                    _ => UiTheme.Colors.Muted,
                };
                UpdateChildNode(root.Nodes[2], $"联动：{interaction.Text}", linkFore);
                UpdateChildNode(root.Nodes[3], $"速率：{rate:F1} msg/s · 连接 {session.ActiveConnectionCount}", UiTheme.Colors.Muted);
            }

            // 同步嵌入页签标题（状态圆点 + 配置名）
            if (_embedded.TryGetValue(session.Path, out EmbeddedEntry? entry))
            {
                string tabTitle = FormatTabTitle(session);
                if (!string.Equals(entry.Page.Text, tabTitle, StringComparison.Ordinal))
                {
                    entry.Page.Text = tabTitle;
                }
            }
        }

        if (IsDrawerVisible)
        {
            _drawer.RefreshFromSessions(sessions);
        }

        bool hasAny = sessions.Count > 0;
        _startAllButton.Enabled = hasAny && sessions.Any(static s => !s.IsRunning);
        _stopAllButton.Enabled = hasAny && sessions.Any(static s => s.IsRunning);

        _summaryLabel.Text = hasAny
            ? failed > 0
                ? $"配置 {sessions.Count} · 运行 {running} · 异常 {failed} · 连接 {totalConnections} · 嵌入 {_embedded.Count}"
                : $"配置 {sessions.Count} · 运行 {running} · 连接 {totalConnections} · 嵌入 {_embedded.Count}"
            : string.Empty;
        UpdateStatusSeparator();
    }

    private static void UpdateChildNode(TreeNode node, string text, Color fore)
    {
        if (!string.Equals(node.Text, text, StringComparison.Ordinal))
        {
            node.Text = text;
        }

        if (node.ForeColor != fore)
        {
            node.ForeColor = fore;
        }
    }

    private static string FormatNavRootText(SimulatorSession session)
    {
        string status = session.IsRunning
            ? "● 运行中"
            : string.IsNullOrWhiteSpace(session.LastStartError) ? "● 已停止" : "● 端口异常";
        return $"{status} · {session.DisplayName} [{session.ActiveConnectionCount}]";
    }

    private static string FormatTabTitle(SimulatorSession session)
    {
        string dot = session.IsRunning
            ? "●"
            : string.IsNullOrWhiteSpace(session.LastStartError) ? "○" : "▲";
        return $"{dot} {session.DisplayName}";
    }

    private SimulatorSession? SelectedNavSession() => ResolveSessionFromNode(_navTree.SelectedNode);

    private static SimulatorSession? ResolveSessionFromNode(TreeNode? node)
        => node?.Tag as SimulatorSession ?? node?.Parent?.Tag as SimulatorSession;

    private async void OnStartAllClick(object? sender, EventArgs e)
    {
        await _host.StartAllAsync(this, SetStatus).ConfigureAwait(true);
        RefreshDynamicMetrics();
    }

    private async void OnStopAllClick(object? sender, EventArgs e)
    {
        await _host.StopAllAsync(SetStatus).ConfigureAwait(true);
        RefreshDynamicMetrics();
    }

    private void OnOpenConfigClick(object? sender, EventArgs e)
    {
        SimulatorSession? added = _host.PromptOpenConfig(this);
        if (added is not null)
        {
            SyncSessions();
            OpenSessionInPrimary(added);
        }
    }

    private async void OnToggleNavSessionClick(object? sender, EventArgs e)
    {
        if (SelectedNavSession() is SimulatorSession session)
        {
            await _host.ToggleSessionAsync(session, this, SetStatus).ConfigureAwait(true);
            RefreshDynamicMetrics();
        }
    }

    private async void OnReloadNavSessionClick(object? sender, EventArgs e)
    {
        if (SelectedNavSession() is SimulatorSession session)
        {
            await _host.ReloadSessionAsync(session, this, SetStatus).ConfigureAwait(true);
            SyncSessions();
        }
    }

    private async void OnUnloadNavSessionClick(object? sender, EventArgs e)
    {
        if (SelectedNavSession() is SimulatorSession session)
        {
            CloseEmbeddedSession(session);
            await _host.UnloadSessionAsync(session, SetStatus).ConfigureAwait(true);
            SyncSessions();
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed)
        {
            ApplyTheme();
        }
    }

    private void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.Apply(_treeMenu);
        UiTheme.SectionTitle(_navTitle);
        UiTheme.MutedLabel(_navHint);

        _navHeader.BackColor = UiTheme.Colors.Header;
        _navTitle.BackColor = UiTheme.Colors.Header;
        _navHint.BackColor = UiTheme.Colors.Header;
        _navTree.BackColor = UiTheme.Colors.Surface;
        _navTree.ForeColor = UiTheme.Colors.Text;
        _navTree.LineColor = UiTheme.Colors.Line;
        _summaryLabel.ForeColor = UiTheme.Colors.Muted;
        _statusSeparator.ForeColor = UiTheme.Colors.Line;
        UpdateStatusSeparator();

        _primaryPane.ApplyTheme();
        _secondaryPane.ApplyTheme();
        _drawer.ApplyTheme();

        Color iconColor = UiTheme.Colors.Text;
        _startAllButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Start, iconColor);
        _stopAllButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Stop, iconColor);
        _openConfigButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Open, iconColor);
        _scenarioApiButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Scenario, iconColor);
        _overviewButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Window, iconColor);
        _helpButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Help, iconColor);

        foreach (ToolStripMenuItem item in _themeMenuItems)
        {
            item.Checked = item.Tag is AppTheme theme && theme == UiTheme.Current;
        }

        RefreshDynamicMetrics();
    }

    private void SetStatus(string message)
    {
        _statusLabel.Text = message;
        UpdateStatusSeparator();
    }

    private void UpdateStatusSeparator()
    {
        _statusSeparator.Visible = !string.IsNullOrWhiteSpace(_statusLabel.Text)
            && !string.IsNullOrWhiteSpace(_summaryLabel.Text)
            && !string.Equals(_statusLabel.Text, _summaryLabel.Text, StringComparison.Ordinal);
    }

    private sealed class EmbeddedEntry(
        SimulatorSession session,
        SimulatorWindowBase window,
        TabPage page,
        bool inSecondary)
    {
        public SimulatorSession Session { get; } = session;

        public SimulatorWindowBase Window { get; } = window;

        public TabPage Page { get; set; } = page;

        public bool InSecondary { get; set; } = inSecondary;
    }

    /// <summary>工作台中的单个多会话页签面板（主工作区或右侧对照区）。</summary>
    private sealed class WorkbenchPane : UserControl
    {
        private readonly bool _isSecondary;
        private readonly CardPanel _card = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
        private readonly Panel _headerBar = new() { Dock = DockStyle.Top, Height = 32, Padding = new Padding(10, 3, 6, 3) };
        private readonly Label _titleLabel = new() { Dock = DockStyle.Left, AutoSize = true, Padding = new Padding(0, 4, 8, 0) };
        private readonly Button _moveButton = new() { Dock = DockStyle.Right, Width = 92 };
        private readonly Button _popOutButton = new() { Text = "弹出独立窗口", Dock = DockStyle.Right, Width = 102 };
        private readonly Button _closeTabButton = new() { Text = "关闭页签", Dock = DockStyle.Right, Width = 74 };

        private readonly ThemedTabControl _tabs = new() { Dock = DockStyle.Fill, Visible = false };
        private readonly Label _emptyHint = new()
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
        };

        public WorkbenchPane(bool isSecondary)
        {
            _isSecondary = isSecondary;
            Dock = DockStyle.Fill;

            _titleLabel.Text = isSecondary ? "右侧对照工作区" : "主工作区";
            _moveButton.Text = isSecondary ? "← 移至主区" : "移至右侧 →";
            _emptyHint.Text = isSecondary
                ? "右键左侧会话选择「在右侧对照区打开」\n或在主工作区点「移至右侧 →」，可同屏联调堆垛机与输送机"
                : "点击左侧导航树中的配置会话在此打开\n支持多会话页签切换、左右分屏对照与一键弹出独立窗口";

            _moveButton.Click += (_, _) => MoveRequested?.Invoke(this, EventArgs.Empty);
            _popOutButton.Click += (_, _) => PopOutRequested?.Invoke(this, EventArgs.Empty);
            _closeTabButton.Click += (_, _) => CloseTabRequested?.Invoke(this, EventArgs.Empty);
            _tabs.SelectedIndexChanged += (_, _) => UpdateHeaderState();

            var sp1 = new Panel { Dock = DockStyle.Right, Width = 6 };
            var sp2 = new Panel { Dock = DockStyle.Right, Width = 6 };

            _headerBar.Controls.Add(_titleLabel);
            _headerBar.Controls.Add(_moveButton);
            _headerBar.Controls.Add(sp1);
            _headerBar.Controls.Add(_popOutButton);
            _headerBar.Controls.Add(sp2);
            _headerBar.Controls.Add(_closeTabButton);

            _card.Controls.Add(_tabs);
            _card.Controls.Add(_emptyHint);
            _card.Controls.Add(_headerBar);
            Controls.Add(_card);

            UpdateHeaderState();
        }

        public event EventHandler? MoveRequested;

        public event EventHandler? PopOutRequested;

        public event EventHandler? CloseTabRequested;

        public TabPage AddSessionTab(SimulatorSession session, SimulatorWindowBase window)
        {
            var page = new TabPage(FormatTabTitle(session))
            {
                Tag = session,
                Padding = new Padding(0),
            };
            page.Controls.Add(window);
            _tabs.TabPages.Add(page);
            _tabs.SelectedTab = page;
            UpdateHeaderState();
            return page;
        }

        public void SelectTab(TabPage page)
        {
            if (_tabs.TabPages.Contains(page))
            {
                _tabs.SelectedTab = page;
                UpdateHeaderState();
            }
        }

        public void RemoveTab(TabPage page, SimulatorWindowBase window)
        {
            if (window.Parent == page)
            {
                page.Controls.Remove(window);
            }

            if (_tabs.TabPages.Contains(page))
            {
                _tabs.TabPages.Remove(page);
            }

            page.Dispose();
            UpdateHeaderState();
        }

        public SimulatorSession? SelectedSession()
            => _tabs.SelectedTab?.Tag as SimulatorSession;

        public void UpdateHeaderState()
        {
            bool hasTabs = _tabs.TabPages.Count > 0;
            _tabs.Visible = hasTabs;
            _emptyHint.Visible = !hasTabs;

            bool hasSelected = SelectedSession() is not null;
            _moveButton.Enabled = hasSelected;
            _popOutButton.Enabled = hasSelected;
            _closeTabButton.Enabled = hasSelected;
            _titleLabel.Text = _isSecondary
                ? hasTabs ? $"右侧对照工作区（{_tabs.TabPages.Count}）" : "右侧对照工作区"
                : hasTabs ? $"主工作区（{_tabs.TabPages.Count}）" : "主工作区";
        }

        public void ApplyTheme()
        {
            UiTheme.Apply(this);
            UiTheme.SectionTitle(_titleLabel);
            UiTheme.MutedLabel(_emptyHint);
            _headerBar.BackColor = UiTheme.Colors.Header;
            _titleLabel.BackColor = UiTheme.Colors.Header;
            _emptyHint.BackColor = UiTheme.Colors.Panel;
        }
    }
}
