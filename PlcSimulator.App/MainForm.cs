using System.Diagnostics;
using PlcSimulator.App.Conveyor;
using PlcSimulator.App.Shared;
using PlcSimulator.App.Shared.Help;
using PlcSimulator.App.Shared.Protocols;
using PlcSimulator.App.Srm;
using PlcSimulator.App.Views;
using PlcSimulator.App.Workbench;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;
using PlcSimulator.Hosting;
using PlcSimulator.Hosting.ControlApi;
using PlcSimulator.Import;

namespace PlcSimulator.App;

/// <summary>
/// 调试台主窗口——**只做会话总览**：列出已加载的配置与运行状态，支持双击/回车开窗、一键进入单工作台模式与右键单项启停。
/// <para>
/// 设备明细不在这一层：输送线的站台在「输送机模拟器」窗口的点位监视表里，
/// 堆垛机在「堆垛机模拟器」窗口的面板里。两类功能各自成窗，亦可在统一单工作台中并排嵌入联调。
/// </para>
/// </summary>
internal sealed class MainForm : Form, IWorkbenchHost
{
    private const int UiRefreshMs = 300;

    private const int ColumnConfig = 0;
    private const int ColumnComposition = 1;
    private const int ColumnState = 2;
    private const int ColumnEndpoints = 3;
    private const int ColumnConnections = 4;
    private const int ColumnRate = 5;
    private const int ColumnInteraction = 6;
    private const int ColumnPath = 7;

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly DeviceInteractionCoordinator _interactionCoordinator = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new();

    private readonly ToolStrip _toolStrip = new();
    private readonly ToolStripButton _startAllButton = new("全部启动") { ToolTipText = "启动总览中所有尚未运行的配置" };
    private readonly ToolStripButton _stopAllButton = new("全部停止") { ToolTipText = "停止总览中所有运行中的配置" };
    private readonly ToolStripButton _openConfigButton = new("打开配置…") { ToolTipText = "加载一份新的 JSON 配置文件 (Ctrl+O)" };
    private readonly ToolStripButton _openWindowButton = new("打开窗口") { ToolTipText = "以独立窗口打开或切到当前选中配置的模拟器 (Enter)" };
    private readonly ToolStripButton _workbenchButton = new("工作台模式") { ToolTipText = "打开统一单工作台（左侧会话导航树 + 左右分屏对照 + 底部全局日志抽屉）" };
    private readonly ToolStripButton _closeConfigButton = new("关闭配置") { ToolTipText = "卸载当前选中的配置并停止其服务 (Delete)" };
    private readonly ToolStripButton _generateConfigButton = new("配置生成…") { ToolTipText = "从点位表/设备表生成模拟器 JSON 配置" };
    private readonly ToolStripButton _manageProtocolsButton = new("协议管理…") { ToolTipText = "浏览内置协议或可视化编辑自定义协议模板" };
    private readonly ToolStripButton _scenarioApiButton = new("剧本 / HTTP API…") { ToolTipText = "打开轻量测试剧本引擎与可选本地回环 HTTP 控制 API" };
    private readonly ToolStripDropDownButton _settingsButton = new("设置") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "界面外观与偏好设置" };
    private readonly ToolStripDropDownButton _helpButton = new("帮助") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "使用帮助 (F1) 与上手示例" };
    private readonly ToolStripMenuItem _appearanceMenu = new("外观");
    private readonly List<ToolStripMenuItem> _themeMenuItems = [];

    private readonly Panel _contentHost = new() { Dock = DockStyle.Fill, Padding = new Padding(12, 10, 12, 10) };
    private readonly Label _sectionTitleLabel = new() { Text = "会话总览", AutoSize = true };
    private readonly Label _sectionHintLabel = new() { Text = "双击或按 Enter 打开窗口 · 右键快捷操作 · 支持拖入 .json / .csv / .xlsx", AutoSize = true };
    private readonly Button _gettingStartedButton = new() { Text = "查看上手指引", Dock = DockStyle.Right, Width = 140 };
    private readonly CardPanel _overviewCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly ThemedListView _overview = new();

    private readonly ContextMenuStrip _overviewMenu = new();
    private readonly ToolStripMenuItem _menuOpenWindow = new("打开窗口");
    private readonly ToolStripMenuItem _menuOpenWorkbench = new("在工作台中打开");
    private readonly ToolStripMenuItem _menuToggleRun = new("启动");
    private readonly ToolStripMenuItem _menuReloadConfig = new("重新加载");
    private readonly ToolStripMenuItem _menuEditJson = new("打开 JSON 编辑");
    private readonly ToolStripMenuItem _menuRevealFile = new("打开所在目录");
    private readonly ToolStripMenuItem _menuCopyEndpoints = new("复制监听地址");
    private readonly ToolStripMenuItem _menuCloseConfig = new("卸载配置");

    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _statusLabel = new("未加载配置") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusSeparator = new("  |  ") { Visible = false };
    private readonly ToolStripStatusLabel _summaryLabel = new();

    private readonly List<SimulatorSession> _configs = [];

    /// <summary>已经开出来的子窗口，按配置路径索引（不区分大小写，与判重口径一致）。</summary>
    private readonly Dictionary<string, SimulatorWindowBase> _windows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前已打开的统一单工作台窗口（可随时与独立子窗口模式无缝切换）。</summary>
    private WorkbenchForm? _workbench;

    /// <summary>轻量剧本引擎与本地 HTTP 控制 API 窗口。</summary>
    private ScenarioRunnerForm? _scenarioForm;

    /// <summary>可选本地 HTTP 控制 API 服务（默认关闭，仅绑定 127.0.0.1 回环）。</summary>
    private readonly LocalControlApiServer _controlApi;

    private readonly List<SimulatorSession> _pendingPresent = [];
    /// <summary>新开窗口的层叠序号，让多个子窗口在屏幕上错开而不是完全重叠。</summary>
    private int _windowCascade;

    private bool _busy;

    /// <summary>
    /// <paramref name="configPaths"/> 为空时把上次打开的几份加载到总览；给了就只加载这几份。
    /// </summary>
    public MainForm(IReadOnlyList<string> configPaths)
    {
        Text = "PLC 模拟器";
        Font = UiTheme.UiFont;
        MinimumSize = new Size(1120, 540);
        Size = new Size(1420, 680);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        AllowDrop = true;
        UiIcons.ApplyAppIcon(this);

        UiTheme.Select(UiTheme.ParseOrDefault(_settings.Theme));
        _controlApi = new LocalControlApiServer(
            () => [.. _configs.Select(static s => new ControlApiSessionBinding(s.DisplayName, s.Path, s.Host))],
            new ControlApiOptions { Enabled = false, Port = ControlApiOptions.DefaultPort });
        BuildLayout();
        ApplyTheme();
        UiTheme.Changed += OnThemeChanged;
        LoadInitialConfigurations(configPaths);

        _uiTimer.Interval = UiRefreshMs;
        _uiTimer.Tick += (_, _) => RefreshOverview();
        _uiTimer.Start();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ResizePathColumn();

        if (_pendingPresent.Count == 0)
        {
            return;
        }

        // 呈现在这里而不是构造函数里：那时本窗口还没有句柄与位置，
        // 子窗口以它为 owner 时定位与显示都没有可依据的坐标。
        SimulatorSession[] pending = [.. _pendingPresent];
        _pendingPresent.Clear();

        foreach (SimulatorSession session in pending)
        {
            OpenSessionWindow(session);
        }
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
            HelpCenter.Open(this, HelpTopic.QuickStart);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        _uiTimer.Stop();

        if (_configs.Count > 0 || _controlApi.IsRunning)
        {
            e.Cancel = true;

            if (_scenarioForm is { IsDisposed: false })
            {
                _scenarioForm.Close();
                _scenarioForm = null;
            }

            if (_controlApi.IsRunning)
            {
                await _controlApi.DisposeAsync().ConfigureAwait(true);
            }

            // 先关闭统一单工作台与各个独立子窗口（只是收界面，不停服务），再统一停掉所有引擎——
            // 子窗口关闭不停服务，停引擎这件事只在这里做一次。不依赖「owner 关闭时
            // 连带关闭 owned form」与 e.Cancel 的隐晦交互。
            if (_workbench is { IsDisposed: false })
            {
                _workbench.Close();
                _workbench = null;
            }

            foreach (SimulatorWindowBase window in _windows.Values.ToList())
            {
                window.Close();
            }

            _windows.Clear();

            foreach (SimulatorSession session in _configs)
            {
                await session.DisposeAsync().ConfigureAwait(true);
            }

            _configs.Clear();

            // 这一次关闭已经被取消掉了，停完服务得再关一次——否则窗口留着，用户要按两次 X。
            Close();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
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
            _uiTimer.Dispose();
            _overviewMenu.Dispose();
        }

        base.Dispose(disposing);
    }

    private void BuildLayout()
    {
        BuildAppearanceMenu();
        BuildOverviewContextMenu();

        _toolStrip.GripStyle = ToolStripGripStyle.Hidden;
        _toolStrip.Items.Add(_startAllButton);
        _toolStrip.Items.Add(_stopAllButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_openConfigButton);
        _toolStrip.Items.Add(_openWindowButton);
        _toolStrip.Items.Add(_workbenchButton);
        _toolStrip.Items.Add(_closeConfigButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_generateConfigButton);
        _toolStrip.Items.Add(_manageProtocolsButton);
        _toolStrip.Items.Add(_scenarioApiButton);
        _toolStrip.Items.Add(_helpButton);
        _toolStrip.Items.Add(_settingsButton);

        var helpContents = new ToolStripMenuItem("使用帮助") { ShortcutKeyDisplayString = "F1" };
        helpContents.Click += (_, _) => HelpCenter.Open(this, HelpTopic.QuickStart);
        var loadExample = new ToolStripMenuItem("加载上手示例");
        loadExample.Click += (_, _) => LoadQuickStartExample();
        _helpButton.DropDownItems.AddRange([helpContents, loadExample]);

        _startAllButton.Click += OnStartAllClick;
        _stopAllButton.Click += OnStopAllClick;
        _openConfigButton.Click += OnOpenConfigClick;
        _openWindowButton.Click += OnOpenWindowClick;
        _workbenchButton.Click += (_, _) => OpenWorkbench(SelectedSession());
        _closeConfigButton.Click += OnCloseConfigClick;
        _generateConfigButton.Click += OnGenerateConfigClick;
        _manageProtocolsButton.Click += OnManageProtocolsClick;
        _scenarioApiButton.Click += (_, _) => OpenScenarioAndApiWindow();

        var headerBar = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(2, 0, 2, 6) };
        _sectionTitleLabel.Dock = DockStyle.Left;
        _sectionHintLabel.Dock = DockStyle.Right;
        _sectionHintLabel.TextAlign = ContentAlignment.MiddleRight;
        _gettingStartedButton.Click += (_, _) => HelpCenter.Open(this, HelpTopic.QuickStart);
        headerBar.Controls.Add(_sectionTitleLabel);
        headerBar.Controls.Add(_sectionHintLabel);
        headerBar.Controls.Add(_gettingStartedButton);

        _overview.Dock = DockStyle.Fill;
        _overview.View = View.Details;
        _overview.FullRowSelect = true;
        _overview.MultiSelect = false;
        _overview.HideSelection = false;
        _overview.ShowItemToolTips = true;
        _overview.AllowDrop = true;
        _overview.RowHeight = 32;
        _overview.ContextMenuStrip = _overviewMenu;

        _overview.Columns.Add("配置", 230);
        _overview.Columns.Add("构成", 145);
        _overview.Columns.Add("状态", 112, HorizontalAlignment.Center);
        _overview.Columns.Add("监听地址", 185);
        _overview.Columns.Add("连接", 58, HorizontalAlignment.Right);
        _overview.Columns.Add("速率(msg/s)", 108, HorizontalAlignment.Right);
        _overview.Columns.Add("联动", 132, HorizontalAlignment.Center);
        _overview.Columns.Add("路径", 340);

        _overview.DoubleClick += OnOverviewDoubleClick;
        _overview.SelectedIndexChanged += OnOverviewSelectionChanged;
        _overview.KeyDown += OnOverviewKeyDown;
        _overview.Resize += (_, _) => ResizePathColumn();
        _overview.DragEnter += OnFileDragEnter;
        _overview.DragDrop += OnFileDragDrop;
        DragEnter += OnFileDragEnter;
        DragDrop += OnFileDragDrop;

        _overviewCard.Controls.Add(_overview);
        _contentHost.Controls.Add(_overviewCard);
        _contentHost.Controls.Add(headerBar);

        _statusStrip.Items.Add(_statusLabel);
        _statusStrip.Items.Add(_statusSeparator);
        _statusStrip.Items.Add(_summaryLabel);

        Controls.Add(_contentHost);
        Controls.Add(_toolStrip);
        Controls.Add(_statusStrip);
    }

    private void BuildOverviewContextMenu()
    {
        _menuOpenWindow.Font = UiTheme.UiFontBold;
        _menuOpenWindow.Click += OnOpenWindowClick;
        _menuOpenWorkbench.Click += (_, _) => OpenWorkbench(SelectedSession());
        _menuToggleRun.Click += OnToggleSelectedSessionClick;
        _menuReloadConfig.Click += OnReloadSelectedSessionClick;
        _menuEditJson.Click += OnEditConfigJsonClick;
        _menuRevealFile.Click += OnRevealConfigFileClick;
        _menuCopyEndpoints.Click += OnCopyEndpointsClick;
        _menuCloseConfig.Click += OnCloseConfigClick;

        _overviewMenu.Items.Add(_menuOpenWindow);
        _overviewMenu.Items.Add(_menuOpenWorkbench);
        _overviewMenu.Items.Add(_menuToggleRun);
        _overviewMenu.Items.Add(_menuReloadConfig);
        _overviewMenu.Items.Add(new ToolStripSeparator());
        _overviewMenu.Items.Add(_menuEditJson);
        _overviewMenu.Items.Add(_menuRevealFile);
        _overviewMenu.Items.Add(_menuCopyEndpoints);
        _overviewMenu.Items.Add(new ToolStripSeparator());
        _overviewMenu.Items.Add(_menuCloseConfig);
        _overviewMenu.Opening += (_, e) =>
        {
            SimulatorSession? selected = SelectedSession();
            if (selected is null)
            {
                e.Cancel = true;
                return;
            }

            bool exists = File.Exists(selected.Path);
            _menuToggleRun.Text = selected.IsRunning ? "停止" : "启动";
            _menuToggleRun.Enabled = !_busy;
            _menuReloadConfig.Enabled = !_busy && exists;
            _menuEditJson.Enabled = exists;
            _menuRevealFile.Enabled = exists;
            _menuCopyEndpoints.Enabled = selected.ConfiguredEndpoints.Count > 0;
            _menuCloseConfig.Enabled = !_busy;
        };
    }

    // ---- 加载与呈现 ----

    private void LoadInitialConfigurations(IReadOnlyList<string> commandLinePaths)
    {
        List<string> paths;
        int missingCached = 0;

        if (commandLinePaths.Count > 0)
        {
            paths = [.. commandLinePaths];
        }
        else
        {
            paths = [.. _settings.OpenConfigPaths.Where(SafeFileExists)];
            missingCached = _settings.OpenConfigPaths.Count - paths.Count;

            if (missingCached > 0)
            {
                _settings.OpenConfigPaths = [.. paths];
                _settings.Save();
            }

            if (paths.Count == 0)
            {
                string defaultConfig = Path.Combine("config", "simulator.json");
                string appDirConfig = Path.Combine(AppContext.BaseDirectory, "config", "simulator.json");

                if (SafeFileExists(defaultConfig))
                {
                    paths = [defaultConfig];
                }
                else if (SafeFileExists(appDirConfig))
                {
                    paths = [appDirConfig];
                }
            }
        }

        int failures = 0;

        foreach (string path in paths)
        {
            if (!TryAddConfiguration(path, out _))
            {
                failures++;
            }
        }

        RebuildOverview();

        if (commandLinePaths.Count > 0 && _configs.Count > 0)
        {
            // 命令行明确指定配置时按请求打开对应子窗口；从设置恢复的配置只加载到总览，
            // 由用户双击后再打开子窗口。
            _pendingPresent.AddRange(_configs);
        }

        SetStatus(_configs.Count switch
        {
            0 when missingCached > 0 => $"上次缓存的 {missingCached} 份配置已不存在，请用「打开配置…」或「配置生成…」重新选择",
            0 => "没有加载任何配置，请用「打开配置…」选一份或点击「配置生成…」",
            _ when failures > 0 => $"已加载 {_configs.Count} 份配置，另有 {failures} 份没加载成功",
            _ when missingCached > 0 => $"已加载 {_configs.Count} 份配置（已自动跳过 {missingCached} 份不存在的缓存路径）",
            _ => $"已加载 {_configs.Count} 份配置，双击或按 Enter 打开模拟器窗口",
        });
    }

    /// <summary>
    /// 读盘、校验、建会话并挂上。失败时弹框说明并返回 false，
    /// **不影响已经挂着的其它配置**。
    /// </summary>
    private bool TryAddConfiguration(string configPath, out SimulatorSession? added)
    {
        added = null;

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(configPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"配置路径无效：{ex.Message}", "配置错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus("配置路径无效");
            return false;
        }

        if (_configs.Exists(c => string.Equals(Path.GetFullPath(c.Path), normalizedPath, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"这份配置已经打开了：{normalizedPath}");
            return false;
        }

        if (!SessionFactory.TryLoad(normalizedPath, out SimulatorSession session, out string failure, _interactionCoordinator))
        {
            MessageBox.Show(this, failure, "配置错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus("配置加载失败");
            return false;
        }

        // 会话接住宿主日志（这样窗口后开也不会错过 Build 阶段那几条），
        // 这里只把「这份配置出事了」这类消息显示到主窗口状态栏。
        session.Logged += (_, message) => PostStatus($"[{session.DisplayName}] {message}");

        _configs.Add(session);
        added = session;

        return true;
    }

    private void LoadQuickStartExample()
    {
        if (_busy)
        {
            return;
        }

        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config", "examples", "quick-start.conveyor.json"));
        if (_configs.Find(session => string.Equals(Path.GetFullPath(session.Path), path, StringComparison.OrdinalIgnoreCase))
            is SimulatorSession existing)
        {
            OpenSessionWindow(existing);
            return;
        }

        if (TryAddConfiguration(path, out SimulatorSession? added) && added is not null)
        {
            SaveOpenConfigs();
            RebuildOverview();
            OpenSessionWindow(added);
        }
    }

    private void OpenSessionWindow(SimulatorSession session)
    {
        if (_windows.TryGetValue(session.Path, out SimulatorWindowBase? existing))
        {
            if (existing.WindowState == FormWindowState.Minimized)
            {
                existing.WindowState = FormWindowState.Normal;
            }

            existing.Activate();
            SetStatus($"已切到：{session.DisplayName}");
            return;
        }

        // 若该会话正嵌入在单工作台中，则平滑弹出为独立窗口而非重复建第二份视图。
        if (_workbench is { IsDisposed: false })
        {
            _workbench.PopOutSession(session);
            if (_windows.ContainsKey(session.Path))
            {
                return;
            }
        }

        SimulatorWindowBase window = CreateSessionWindow(session);
        AttachStandaloneWindow(session, window, NextWindowLocation());
        SetStatus($"已打开：{session.DisplayName}（{session.DeviceSummary}）");
    }

    private void OpenWorkbench(SimulatorSession? focusSession)
    {
        if (_workbench is null || _workbench.IsDisposed)
        {
            _workbench = new WorkbenchForm(this, _settings);
            _workbench.FormClosed += (_, _) => _workbench = null;
            _workbench.Show();
        }
        else
        {
            if (_workbench.WindowState == FormWindowState.Minimized)
            {
                _workbench.WindowState = FormWindowState.Normal;
            }

            _workbench.SyncSessions();
            _workbench.Activate();
        }

        if (focusSession is not null)
        {
            _workbench.OpenSessionInPrimary(focusSession);
        }
        else if (_configs.Count > 0)
        {
            _workbench.OpenSessionInPrimary(_configs[0]);
        }

        SetStatus("已进入单工作台模式（支持左右分屏对照与一键弹出独立窗口）");
    }

    private SimulatorWindowBase CreateSessionWindow(SimulatorSession session)
        => session.Composition == DeviceComposition.SrmOnly
            ? new SrmSimulatorForm(session)
            : new ConveyorSimulatorForm(session);

    private void AttachStandaloneWindow(SimulatorSession session, SimulatorWindowBase window, Point? location)
    {
        window.FormClosed += OnStandaloneWindowClosed;
        _windows[session.Path] = window;
        if (location is Point pt)
        {
            window.Location = pt;
        }

        window.Show();
    }

    private void OnStandaloneWindowClosed(object? sender, FormClosedEventArgs e)
    {
        if (sender is SimulatorWindowBase window)
        {
            window.FormClosed -= OnStandaloneWindowClosed;
            OnSessionWindowClosed(window.Session);
        }
    }

    /// <summary>新窗口的落点：沿屏幕左上方向右下层叠错开。</summary>
    private Point NextWindowLocation()
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;

        int step = _windowCascade++ % 5 * 32;

        return new Point(
            Math.Min(area.Left + 80 + step, Math.Max(area.Left, area.Right - 420)),
            Math.Min(area.Top + 60 + step, Math.Max(area.Top, area.Bottom - 320)));
    }

    private void OnSessionWindowClosed(SimulatorSession session)
    {
        _windows.Remove(session.Path);

        // 关窗口只是把界面收起来，**不卸载配置、也不停服务**——引擎继续在后台跑，
        // 主窗口里双击那一行就能把窗口再开出来。真想停下用工具栏的「全部停止」。
        SetStatus(session.IsRunning
            ? $"已关闭窗口：{session.DisplayName}（引擎仍在后台运行，双击可重新打开）"
            : $"已关闭窗口：{session.DisplayName}（配置仍在列表里，双击可重新打开）");
    }

    // ---- 总览 ----

    private void RebuildOverview()
    {
        string? previousPath = SelectedSession()?.Path;

        _overview.BeginUpdate();
        _overview.Items.Clear();

        foreach (SimulatorSession session in _configs)
        {
            var item = new ListViewItem(session.DisplayName)
            {
                Tag = session,
                UseItemStyleForSubItems = false,
            };
            item.SubItems.Add(session.DeviceSummary);
            item.SubItems.Add(FormatSessionState(session));
            var endpointsSub = item.SubItems.Add(session.ConfiguredEndpointSummary);
            endpointsSub.Font = UiTheme.MonoFont;
            var connectionsSub = item.SubItems.Add(session.ActiveConnectionCount.ToString());
            connectionsSub.Font = UiTheme.MonoFont;
            var rateSub = item.SubItems.Add("0.0");
            rateSub.Font = UiTheme.MonoFont;
            item.SubItems.Add(session.InteractionStatus.Text);
            item.SubItems.Add(Path.GetFullPath(session.Path));

            _overview.Items.Add(item);
            if (previousPath is not null && string.Equals(session.Path, previousPath, StringComparison.OrdinalIgnoreCase))
            {
                item.Selected = true;
            }
        }

        if (_overview.SelectedItems.Count == 0 && _overview.Items.Count > 0)
        {
            _overview.Items[0].Selected = true;
        }

        _overview.EndUpdate();
        RefreshOverview();
        ResizePathColumn();
        _workbench?.SyncSessions();
        _scenarioForm?.SyncSessions();
    }

    /// <summary>只更新会变的列，不重建——重建会丢选中项。</summary>
    private void RefreshOverview()
    {
        if (WindowState == FormWindowState.Minimized)
        {
            return;
        }

        int totalConnections = 0;

        foreach (ListViewItem item in _overview.Items)
        {
            if (item.Tag is not SimulatorSession session)
            {
                continue;
            }

            double rate = session.SampleFramesPerSecond();
            int connections = session.ActiveConnectionCount;
            totalConnections += connections;
            InteractionStatusSummary interaction = session.InteractionStatus;

            SetSubItem(item, ColumnComposition, session.DeviceSummary);
            SetSubItem(item, ColumnState, FormatSessionState(session));
            ApplyOverviewStateStyle(item.SubItems[ColumnState], session);
            SetSubItem(item, ColumnEndpoints, session.ConfiguredEndpointSummary);
            item.SubItems[ColumnEndpoints].ForeColor = UiTheme.Colors.Text;
            SetSubItem(item, ColumnConnections, connections.ToString());
            item.SubItems[ColumnConnections].ForeColor = connections > 0 ? UiTheme.Colors.Active.Fore : UiTheme.Colors.Muted;
            SetSubItem(item, ColumnRate, rate >= 100 ? rate.ToString("F0") : rate.ToString("F1"));
            item.SubItems[ColumnRate].ForeColor = rate > 0.05 ? UiTheme.Colors.Ready.Fore : UiTheme.Colors.Muted;
            SetSubItem(item, ColumnInteraction, interaction.Text);
            ApplyInteractionStyle(item.SubItems[ColumnInteraction], interaction.State);
            item.SubItems[ColumnPath].ForeColor = UiTheme.Colors.Muted;

            string tooltip = BuildSessionToolTip(session, interaction, rate);
            if (!string.Equals(item.ToolTipText, tooltip, StringComparison.Ordinal))
            {
                item.ToolTipText = tooltip;
            }
        }

        UpdateToolbarState();

        bool hasAny = _configs.Count > 0;
        _sectionHintLabel.Visible = hasAny;
        _gettingStartedButton.Visible = !hasAny;
        int running = _configs.Count(static c => c.IsRunning);
        int failed = _configs.Count(static c => !c.IsRunning && !string.IsNullOrWhiteSpace(c.LastStartError));
        _summaryLabel.Text = hasAny
            ? failed > 0
                ? $"{_configs.Count} 份配置，{running} 运行中，{failed} 异常 · 活跃连接 {totalConnections}"
                : $"{_configs.Count} 份配置，{running} 份运行中 · 活跃连接 {totalConnections}"
            : string.Empty;
        UpdateStatusSeparator();
    }

    private void UpdateToolbarState()
    {
        bool hasAny = _configs.Count > 0;
        bool hasSelection = SelectedSession() is not null;
        _openWindowButton.Enabled = hasSelection;
        _closeConfigButton.Enabled = hasSelection;
        _startAllButton.Enabled = hasAny && _configs.Exists(static c => !c.IsRunning);
        _stopAllButton.Enabled = hasAny && _configs.Exists(static c => c.IsRunning);
    }

    private SimulatorSession? SelectedSession()
        => _overview.SelectedItems.Count > 0 ? _overview.SelectedItems[0].Tag as SimulatorSession : null;

    private void ResizePathColumn()
    {
        if (_overview.Columns.Count <= ColumnPath || _overview.ClientSize.Width <= 0)
        {
            return;
        }

        int used = 0;
        for (int i = 0; i < ColumnPath; i++)
        {
            used += _overview.Columns[i].Width;
        }

        int target = Math.Max(180, _overview.ClientSize.Width - used - 4);
        if (_overview.Columns[ColumnPath].Width != target)
        {
            _overview.Columns[ColumnPath].Width = target;
        }
    }

    private static string FormatSessionState(SimulatorSession session)
    {
        if (session.IsRunning)
        {
            return "● 运行中";
        }

        return string.IsNullOrWhiteSpace(session.LastStartError)
            ? "● 已停止"
            : "● 端口异常";
    }

    private static void ApplyOverviewStateStyle(ListViewItem.ListViewSubItem subItem, SimulatorSession session)
    {
        Color back;
        Color fore;

        if (session.IsRunning)
        {
            back = UiTheme.Colors.Ready.Back;
            fore = UiTheme.Colors.Ready.Fore;
        }
        else if (!string.IsNullOrWhiteSpace(session.LastStartError))
        {
            back = UiTheme.Colors.Error.Back;
            fore = UiTheme.Colors.Error.Fore;
        }
        else
        {
            back = UiTheme.Colors.Panel;
            fore = UiTheme.Colors.Muted;
        }

        if (subItem.BackColor != back)
        {
            subItem.BackColor = back;
        }

        if (subItem.ForeColor != fore)
        {
            subItem.ForeColor = fore;
        }
    }

    private static void ApplyInteractionStyle(ListViewItem.ListViewSubItem subItem, InteractionLinkState state)
    {
        Color back;
        Color fore;

        switch (state)
        {
            case InteractionLinkState.Linked:
                back = UiTheme.Colors.Ready.Back;
                fore = UiTheme.Colors.Ready.Fore;
                break;
            case InteractionLinkState.WaitingPeer:
                back = UiTheme.Colors.Warning.Back;
                fore = UiTheme.Colors.Warning.Fore;
                break;
            default:
                back = Color.Empty;
                fore = UiTheme.Colors.Muted;
                break;
        }

        if (subItem.BackColor != back)
        {
            subItem.BackColor = back;
        }

        if (subItem.ForeColor != fore)
        {
            subItem.ForeColor = fore;
        }
    }

    private static string BuildSessionToolTip(SimulatorSession session, InteractionStatusSummary interaction, double rate)
    {
        var lines = new List<string>
        {
            $"{session.DisplayName}（{session.DeviceSummary}）",
            $"路径：{Path.GetFullPath(session.Path)}",
        };

        if (session.ConfiguredEndpoints.Count > 0)
        {
            lines.Add($"监听：{string.Join(", ", session.ConfiguredEndpoints)}");
        }

        lines.Add($"连接：{session.ActiveConnectionCount} · 速率：{rate:F1} msg/s · 累计报文：{session.LogRevision}");
        lines.Add($"联动：{interaction.Text}（{interaction.Detail}）");

        if (!session.IsRunning && !string.IsNullOrWhiteSpace(session.LastStartError))
        {
            lines.Add($"端口异常：{session.LastStartError}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private void BuildAppearanceMenu()
    {
        foreach (AppTheme theme in new[] { AppTheme.ClassicBlue, AppTheme.LightGreen, AppTheme.DarkWatch })
        {
            var item = new ToolStripMenuItem(UiTheme.DisplayName(theme)) { Tag = theme };
            item.Click += (_, _) => SelectTheme(theme);
            _themeMenuItems.Add(item);
            _appearanceMenu.DropDownItems.Add(item);
        }

        _settingsButton.DropDownItems.Add(_appearanceMenu);
    }

    private void SelectTheme(AppTheme theme)
    {
        _settings.Theme = theme.ToString();
        _settings.Save();
        UiTheme.Select(theme);
        SetStatus($"已切换外观：{UiTheme.DisplayName(theme)}");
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
        UiTheme.SectionTitle(_sectionTitleLabel);
        UiTheme.MutedLabel(_sectionHintLabel);
        UiTheme.AccentButton(_gettingStartedButton);
        _summaryLabel.ForeColor = UiTheme.Colors.Muted;
        _statusSeparator.ForeColor = UiTheme.Colors.Line;
        UpdateStatusSeparator();

        Color iconColor = UiTheme.Colors.Text;
        _startAllButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Start, iconColor);
        _stopAllButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Stop, iconColor);
        _openConfigButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Open, iconColor);
        _openWindowButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Window, iconColor);
        _workbenchButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Workbench, iconColor);
        _closeConfigButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Close, iconColor);
        _generateConfigButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Generate, iconColor);
        _manageProtocolsButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Protocol, iconColor);
        _scenarioApiButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Scenario, iconColor);
        _helpButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Help, iconColor);
        _settingsButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Settings, iconColor);

        foreach (ToolStripMenuItem item in _themeMenuItems)
        {
            item.Checked = item.Tag is AppTheme theme && theme == UiTheme.Current;
        }

        RefreshOverview();
        _overview.Invalidate();
    }

    private static void SetSubItem(ListViewItem item, int index, string value)
    {
        if (!string.Equals(item.SubItems[index].Text, value, StringComparison.Ordinal))
        {
            item.SubItems[index].Text = value;
        }
    }

    private void OnOverviewSelectionChanged(object? sender, EventArgs e)
    {
        UpdateToolbarState();

        if (SelectedSession() is { IsRunning: false, LastStartError: { Length: > 0 } error } selected)
        {
            string firstLine = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? error;
            SetStatus($"端口异常 [{selected.DisplayName}]：{firstLine}");
        }
    }

    private void OnOverviewDoubleClick(object? sender, EventArgs e) => OnOpenWindowClick(sender, e);

    private void OnOverviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            OnOpenWindowClick(sender, e);
        }
        else if (e.KeyCode == Keys.Delete)
        {
            e.SuppressKeyPress = true;
            OnCloseConfigClick(sender, e);
        }
    }

    private void OnOpenWindowClick(object? sender, EventArgs e)
    {
        if (SelectedSession() is SimulatorSession session)
        {
            OpenSessionWindow(session);
        }
    }

    private async void OnToggleSelectedSessionClick(object? sender, EventArgs e)
    {
        if (_busy || SelectedSession() is not SimulatorSession session)
        {
            return;
        }

        _busy = true;
        try
        {
            await SessionCommands.ToggleAsync(session, this, SetStatus).ConfigureAwait(true);
            RefreshOverview();
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnReloadSelectedSessionClick(object? sender, EventArgs e)
    {
        if (_busy || SelectedSession() is not SimulatorSession session)
        {
            return;
        }

        _busy = true;
        try
        {
            SetStatus($"正在重新加载：{session.DisplayName} …");
            ReloadResult result = await session.ReloadAsync().ConfigureAwait(true);
            RefreshOverview();

            if (!result.Success)
            {
                MessageBox.Show(this, result.Failure, "重新加载失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus($"重新加载失败：{session.DisplayName}");
                return;
            }

            SetStatus($"已重新加载：{session.DisplayName}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnEditConfigJsonClick(object? sender, EventArgs e)
    {
        if (SelectedSession() is not SimulatorSession session)
        {
            return;
        }

        string fullPath = Path.GetFullPath(session.Path);
        if (!File.Exists(fullPath))
        {
            SetStatus($"配置文件不存在：{fullPath}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            SetStatus($"已打开配置编辑：{session.DisplayName}");
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开配置文件：{ex.Message}");
        }
    }

    private void OnCopyEndpointsClick(object? sender, EventArgs e)
    {
        if (SelectedSession() is not SimulatorSession session)
        {
            return;
        }

        IReadOnlyList<string> endpoints = session.ConfiguredEndpoints;
        if (endpoints.Count == 0)
        {
            SetStatus("当前配置没有可复制的监听地址");
            return;
        }

        string text = string.Join(", ", endpoints);
        try
        {
            Clipboard.SetText(text);
            SetStatus($"已复制监听地址：{text}");
        }
        catch (Exception ex)
        {
            SetStatus($"复制监听地址失败：{ex.Message}");
        }
    }

    private void OnRevealConfigFileClick(object? sender, EventArgs e)
    {
        if (SelectedSession() is not SimulatorSession session)
        {
            return;
        }

        string fullPath = Path.GetFullPath(session.Path);
        if (!File.Exists(fullPath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开目录：{ex.Message}");
        }
    }

    // ---- 工具栏 ----

    private async void OnStartAllClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;

        try
        {
            foreach (SimulatorSession session in _configs.Where(static c => !c.IsRunning).ToList())
            {
                // 一份起不来（多半是端口被占）不该拦着其它的。
                await SessionCommands.StartAsync(session, this, SetStatus).ConfigureAwait(true);
            }

            RefreshOverview();
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnStopAllClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;

        try
        {
            foreach (SimulatorSession session in _configs.Where(static c => c.IsRunning).ToList())
            {
                await SessionCommands.StopAsync(session, SetStatus).ConfigureAwait(true);
            }

            RefreshOverview();
            SetStatus("已停止全部配置");
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnOpenConfigClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        using OpenFileDialog dialog = FileDialogs.Open(
            "选择模拟器配置（可多份并存）",
            "配置文件 (*.json)|*.json|所有文件 (*.*)|*.*");

        string startFrom = _configs.FirstOrDefault()?.Path
            ?? _settings.OpenConfigPaths.FirstOrDefault(SafeFileExists)
            ?? ConfigOutputPaths.DefaultConfigDirectory;

        string? directory = Directory.Exists(startFrom)
            ? Path.GetFullPath(startFrom)
            : TryGetExistingDirectory(startFrom);
        if (!string.IsNullOrEmpty(directory))
        {
            dialog.InitialDirectory = directory;
        }

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        if (!TryAddConfiguration(dialog.FileName, out SimulatorSession? added) || added is null)
        {
            return;
        }

        SaveOpenConfigs();
        RebuildOverview();
        WarnIfUnbindableAddresses(added.Result.Config, added.DisplayName);
        OpenSessionWindow(added);
    }

    /// <summary>
    /// 卸载一份配置：关掉它的窗口、停掉服务、从总览里移除。
    /// 与「关窗口」不同——关窗口只是收起界面，配置还留着。
    /// </summary>
    private async void OnCloseConfigClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (SelectedSession() is not SimulatorSession session)
        {
            SetStatus("先在列表里选中一份配置");
            return;
        }

        string confirmText = session.IsRunning
            ? $"配置「{session.DisplayName}」当前正在运行中。\n确定要停止其服务并从总览卸载吗？"
            : $"确定要卸载配置「{session.DisplayName}」吗？（不会删除磁盘上的 JSON 文件）";
        DialogResult confirm = MessageBox.Show(
            this,
            confirmText,
            "确认卸载配置",
            MessageBoxButtons.OKCancel,
            session.IsRunning ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.OK)
        {
            return;
        }

        _busy = true;

        try
        {
            // 窗口开着就先关窗口（只是收界面，不停服务）；停服务统一由下面的 DisposeAsync 做。
            if (_windows.TryGetValue(session.Path, out SimulatorWindowBase? window))
            {
                window.Close();
            }

            await session.DisposeAsync().ConfigureAwait(true);

            _windows.Remove(session.Path);
            _configs.Remove(session);
            SaveOpenConfigs();
            RebuildOverview();

            SetStatus($"已卸载：{session.DisplayName}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnGenerateConfigClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        string initialCsv = SafeFileExists(_settings.LastCsvPath)
            ? _settings.LastCsvPath!
            : string.Empty;
        string initialOutput = ConfigOutputPaths.ShouldReuseSavedOutputPath(_settings.LastOutputPath)
            ? _settings.LastOutputPath!
            : ConfigOutputPaths.GetDefaultOutputPath();

        OpenConfigGenerator(initialCsv, initialOutput, autoPreview: false);
    }

    private void OpenConfigGenerator(string initialCsv, string initialOutput, bool autoPreview)
    {
        using var dialog = new ConfigGeneratorForm(initialCsv, initialOutput, autoPreview);

        dialog.ConfigGenerated += OnConfigGenerated;
        dialog.ShowDialog(this);
    }

    private void OnFileDragEnter(object? sender, DragEventArgs e)
    {
        if (_busy || e.Data is null || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effect = DragDropEffects.None;
            return;
        }

        string[]? files = e.Data.GetData(DataFormats.FileDrop) as string[];
        bool supported = files is { Length: > 0 } && files.Any(IsSupportedDropFile);
        e.Effect = supported ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnFileDragDrop(object? sender, DragEventArgs e)
    {
        if (_busy || e.Data is null || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return;
        }

        string[] jsonFiles = files
            .Where(static path => File.Exists(path) && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string[] tableFiles = files
            .Where(static path => File.Exists(path)
                && (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        if (jsonFiles.Length > 0)
        {
            List<SimulatorSession> newlyAdded = [];
            foreach (string path in jsonFiles)
            {
                if (TryAddConfiguration(path, out SimulatorSession? added) && added is not null)
                {
                    newlyAdded.Add(added);
                }
            }

            if (newlyAdded.Count > 0)
            {
                SaveOpenConfigs();
                RebuildOverview();
                foreach (SimulatorSession session in newlyAdded)
                {
                    WarnIfUnbindableAddresses(session.Result.Config, session.DisplayName);
                }

                if (newlyAdded.Count == 1 && tableFiles.Length == 0)
                {
                    OpenSessionWindow(newlyAdded[0]);
                }
                else
                {
                    SetStatus(tableFiles.Length > 0
                        ? $"已拖入并加载 {newlyAdded.Count} 份 JSON 配置，随后打开表格配置生成：{Path.GetFileName(tableFiles[0])}"
                        : $"已拖入并加载 {newlyAdded.Count} 份配置");
                }
            }

            if (tableFiles.Length == 0)
            {
                return;
            }
        }

        if (tableFiles.Length > 0)
        {
            string sourcePath = tableFiles[0];
            if (tableFiles.Length > 1)
            {
                SetStatus($"已拖入 {tableFiles.Length} 个表格文件，仅打开首个：{Path.GetFileName(sourcePath)}");
            }

            string defaultOutput = ConfigOutputPaths.GetDefaultOutputPathForSource(sourcePath);
            OpenConfigGenerator(sourcePath, defaultOutput, autoPreview: true);
        }
    }

    private static bool IsSupportedDropFile(string path)
        => File.Exists(path)
            && (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase));

    private void OnManageProtocolsClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        using var dialog = new ProtocolManagerForm(ProtocolCatalog.GetDefaultLibraryDirectory());
        dialog.ShowDialog(this);
        if (dialog.HasChanges && _configs.Count > 0)
        {
            SetStatus("协议库已更新；已打开的配置窗口请点击「重新加载」使变更生效");
        }
    }

    private void OnConfigGenerated(object? sender, string configPath)
    {
        string? generatedSqlPath = null;
        if (sender is ConfigGeneratorForm form)
        {
            // 记住这次的输入输出路径，下次打开直接回填。
            (string csvPath, string outputPath) = form.ReadPaths();
            _settings.LastCsvPath = csvPath;
            _settings.LastOutputPath = outputPath;
            _settings.Save();
            generatedSqlPath = form.LastGeneratedSqlPath;
        }

        string bindWarning = string.Empty;
        try
        {
            ConfigLoadResult loaded = ConfigLoader.LoadFromFile(configPath);
            IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(loaded.Config);
            if (unbindable.Count > 0)
            {
                bindWarning = "\n\n注意：" + LocalNetworkChecker.FormatUnbindableWarning(unbindable);
            }
        }
        catch (Exception)
        {
            // 仅作前置提示，读取异常交由后续加载流程处理。
        }

        string sqlHint = string.IsNullOrWhiteSpace(generatedSqlPath)
            ? string.Empty
            : $"\n\n已生成数据库 PLC IP 修改 SQL：\n{Path.GetFullPath(generatedSqlPath)}";

        DialogResult answer = MessageBox.Show(
            this,
            $"配置已生成：\n{Path.GetFullPath(configPath)}{sqlHint}{bindWarning}\n\n是否立即加载这份配置？",
            "配置生成完成",
            MessageBoxButtons.YesNo,
            bindWarning.Length > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question);

        if (answer != DialogResult.Yes)
        {
            return;
        }

        if (!TryAddConfiguration(configPath, out SimulatorSession? added) || added is null)
        {
            return;
        }

        SaveOpenConfigs();
        RebuildOverview();
        OpenSessionWindow(added);
    }

    private void WarnIfUnbindableAddresses(SimulatorConfig config, string displayName)
    {
        IReadOnlyList<UnbindableAddressInfo> unbindable = LocalNetworkChecker.FindUnbindableAddresses(config);
        if (unbindable.Count == 0)
        {
            return;
        }

        MessageBox.Show(
            this,
            $"已导入配置「{displayName}」，但{LocalNetworkChecker.FormatUnbindableWarning(unbindable)}",
            "本机网卡地址提示",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    private void SaveOpenConfigs()
    {
        _settings.OpenConfigPaths = [.. _configs.Select(static c => c.Path)];
        _settings.Save();
    }

    /// <summary>把后台线程来的状态消息封送回 UI 线程。</summary>
    private void PostStatus(string message)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed)
            {
                BeginInvoke(() => SetStatus(message));
            }
        }
        catch (InvalidOperationException)
        {
            // 窗口正在销毁，丢一条状态日志无妨。
        }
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

    private static bool SafeFileExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? TryGetExistingDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            return !string.IsNullOrEmpty(directory) && Directory.Exists(directory) ? directory : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- IWorkbenchHost 实现 ----

    IReadOnlyList<SimulatorSession> IWorkbenchHost.Sessions => _configs;

    bool IWorkbenchHost.IsBusy => _busy;

    SimulatorWindowBase IWorkbenchHost.CreateSessionWindow(SimulatorSession session)
        => CreateSessionWindow(session);

    SimulatorWindowBase? IWorkbenchHost.DetachStandaloneWindow(SimulatorSession session)
    {
        if (!_windows.Remove(session.Path, out SimulatorWindowBase? window))
        {
            return null;
        }

        window.FormClosed -= OnStandaloneWindowClosed;
        return window;
    }

    void IWorkbenchHost.AttachPoppedOutWindow(SimulatorSession session, SimulatorWindowBase window)
    {
        window.FormClosed -= OnStandaloneWindowClosed;
        window.FormClosed += OnStandaloneWindowClosed;
        _windows[session.Path] = window;
    }

    void IWorkbenchHost.OpenStandaloneWindow(SimulatorSession session)
        => OpenSessionWindow(session);

    Point IWorkbenchHost.AllocateNextWindowLocation() => NextWindowLocation();

    async Task IWorkbenchHost.ToggleSessionAsync(SimulatorSession session, IWin32Window owner, Action<string> report)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            await SessionCommands.ToggleAsync(session, owner, report).ConfigureAwait(true);
            RefreshOverview();
        }
        finally
        {
            _busy = false;
        }
    }

    async Task IWorkbenchHost.ReloadSessionAsync(SimulatorSession session, IWin32Window owner, Action<string> report)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            report($"正在重新加载：{session.DisplayName} …");
            ReloadResult result = await session.ReloadAsync().ConfigureAwait(true);
            RefreshOverview();

            if (!result.Success)
            {
                MessageBox.Show(owner, result.Failure, "重新加载失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                report($"重新加载失败：{session.DisplayName}");
                return;
            }

            report($"已重新加载：{session.DisplayName}");
        }
        finally
        {
            _busy = false;
        }
    }

    async Task IWorkbenchHost.UnloadSessionAsync(SimulatorSession session, Action<string> report)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            if (_windows.TryGetValue(session.Path, out SimulatorWindowBase? window))
            {
                window.Close();
            }

            await session.DisposeAsync().ConfigureAwait(true);
            _windows.Remove(session.Path);
            _configs.Remove(session);
            SaveOpenConfigs();
            RebuildOverview();
            report($"已卸载：{session.DisplayName}");
        }
        finally
        {
            _busy = false;
        }
    }

    async Task IWorkbenchHost.StartAllAsync(IWin32Window owner, Action<string> report)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            foreach (SimulatorSession session in _configs.Where(static c => !c.IsRunning).ToList())
            {
                await SessionCommands.StartAsync(session, owner, report).ConfigureAwait(true);
            }

            RefreshOverview();
        }
        finally
        {
            _busy = false;
        }
    }

    async Task IWorkbenchHost.StopAllAsync(Action<string> report)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            foreach (SimulatorSession session in _configs.Where(static c => c.IsRunning).ToList())
            {
                await SessionCommands.StopAsync(session, report).ConfigureAwait(true);
            }

            RefreshOverview();
            report("已停止全部配置");
        }
        finally
        {
            _busy = false;
        }
    }

    SimulatorSession? IWorkbenchHost.PromptOpenConfig(IWin32Window owner)
    {
        if (_busy)
        {
            return null;
        }

        using OpenFileDialog dialog = FileDialogs.Open(
            "选择模拟器配置（可多份并存）",
            "配置文件 (*.json)|*.json|所有文件 (*.*)|*.*");

        string startFrom = _configs.FirstOrDefault()?.Path
            ?? _settings.OpenConfigPaths.FirstOrDefault(SafeFileExists)
            ?? ConfigOutputPaths.DefaultConfigDirectory;

        string? directory = Directory.Exists(startFrom)
            ? Path.GetFullPath(startFrom)
            : TryGetExistingDirectory(startFrom);
        if (!string.IsNullOrEmpty(directory))
        {
            dialog.InitialDirectory = directory;
        }

        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return null;
        }

        if (!TryAddConfiguration(dialog.FileName, out SimulatorSession? added) || added is null)
        {
            return null;
        }

        SaveOpenConfigs();
        RebuildOverview();
        WarnIfUnbindableAddresses(added.Result.Config, added.DisplayName);
        return added;
    }

    void IWorkbenchHost.SelectTheme(AppTheme theme) => SelectTheme(theme);

    void IWorkbenchHost.ActivateOverview()
    {
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        Activate();
    }

    void IWorkbenchHost.OpenScenarioAndApiWindow() => OpenScenarioAndApiWindow();

    private void OpenScenarioAndApiWindow()
    {
        if (_scenarioForm is null || _scenarioForm.IsDisposed)
        {
            _scenarioForm = new ScenarioRunnerForm(() => _configs, _controlApi);
            _scenarioForm.FormClosed += (_, _) => _scenarioForm = null;
            _scenarioForm.Show();
        }
        else
        {
            if (_scenarioForm.WindowState == FormWindowState.Minimized)
            {
                _scenarioForm.WindowState = FormWindowState.Normal;
            }

            _scenarioForm.SyncSessions();
            _scenarioForm.Activate();
        }
    }
}
