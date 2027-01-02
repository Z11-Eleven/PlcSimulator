using PlcSimulator.App.Shared.Help;
using PlcSimulator.Core.Frames;
using PlcSimulator.Core.Timing;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 子窗口骨架：一份配置一个窗口。
/// <para>
/// 基类只管**生命周期**——定时器、异步关闭、重载换宿主、报文游标、状态栏、启停工具栏；
/// 不管布局，页签由子类在构造体里用 <see cref="AddTab"/> 自己加。这样重复的不是布局，
/// 而是那几段「一个窗口停干净了、另一个没停」最难靠评审发现的生命周期代码。
/// </para>
/// <para>
/// 判据：基类里一旦出现 <c>this is XxxForm</c> 这类分支，就该把它拆掉。
/// </para>
/// </summary>
public abstract class SimulatorWindowBase : Form
{
    private const int UiRefreshMs = 300;

    private readonly System.Windows.Forms.Timer _uiTimer = new();
    private readonly ToolStrip _toolStrip = new();
    private readonly ToolStripButton _startStopButton = new("启动") { ToolTipText = "启动或停止当前配置的服务与状态机" };
    private readonly ToolStripButton _resetButton = new("复位") { ToolTipText = "按配置初值重建设备与站台状态" };
    private readonly ToolStripButton _reloadButton = new("重新加载") { ToolTipText = "重新读取配置文件并重建宿主" };
    private readonly ToolStripComboBox _scaleCombo = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 74,
        ToolTipText = "运行时仿真时间倍率（热生效，不断开在线连接）",
    };
    private readonly ToolStripButton _pauseResumeButton = new("暂停")
    {
        ToolTipText = "暂停或继续状态机推演（暂停时保持协议连接，支持人工操作与单步推进）",
    };
    private readonly ToolStripButton _stepButton = new("单步 Tick")
    {
        Enabled = false,
        ToolTipText = "暂停状态下精确推进一次仿真评估周期",
    };
    private readonly ToolStripButton _timingOverrideButton = new("延时热调…")
    {
        ToolTipText = "运行时内存覆写动作/传输/行走/抖动延时（不修改原 JSON）",
    };
    private readonly ToolStripButton _helpButton = new("帮助") { Alignment = ToolStripItemAlignment.Right, ToolTipText = "查看当前页的帮助 (F1)" };
    private readonly Panel _banner = new();
    private readonly Label _bannerLabel = new();
    private readonly Panel _workspaceHost = new() { Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6) };
    private readonly ThemedTabControl _tabs = new();
    private readonly ConnectionsView _connectionsView = new();
    private readonly EventTimelineView _timelineView = new();
    private readonly FrameLogView _frameView = new();
    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _runLabel = new("已停止");
    private readonly ToolStripStatusLabel _sepRunFrame = new("  |  ");
    private readonly ToolStripStatusLabel _frameLabel = new("报文 0");
    private readonly ToolStripStatusLabel _sepFrameStatus = new("  |  ");
    private readonly ToolStripStatusLabel _statusLabel = new("就绪") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _sepStatusPath = new("  |  ");
    private readonly ToolStripStatusLabel _pathLabel = new();
    private string _fullPathText = string.Empty;

    private long _frameVersion;
    private bool _busy;
    private bool _updatingTimingUi;
    private bool _frameLogTabAdded;
    private DeviceComposition _lastComposition;

    /// <summary>当前窗口是否处于单工作台嵌入态（非独立顶层窗口）。</summary>
    public bool IsEmbedded { get; private set; }

    protected SimulatorWindowBase(SimulatorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        Session = session;
        _lastComposition = session.Composition;

        Text = $"{WindowKind} — {session.DisplayName}";
        Font = UiTheme.UiFont;
        MinimumSize = new Size(920, 600);
        Size = new Size(1240, 800);
        UiIcons.ApplyAppIcon(this);

        // 位置由主窗口给（层叠错开）。用 CenterParent 的话多个子窗口会全部落在主窗口
        // 正中央、完全重叠，同时开两个状态机就只能看见最上面那个。
        StartPosition = FormStartPosition.Manual;

        BuildLayout();

        Session.Reloaded += OnSessionReloaded;
        Session.Logged += OnSessionLogged;
        UiTheme.Changed += OnThemeChanged;
        _timelineView.EventActivated += OnTimelineEventActivated;

        _uiTimer.Interval = UiRefreshMs;
        _uiTimer.Tick += OnUiTick;
    }

    public SimulatorSession Session { get; }

    /// <summary>标题栏里的窗口类型名。</summary>
    protected abstract string WindowKind { get; }

    /// <summary>把视图绑到 <see cref="Session"/>.Host。初次与重载后都走这里。</summary>
    protected abstract void BindSession();

    /// <summary>每个 UI 周期的刷新钩子，子类刷自己的视图。</summary>
    protected virtual void RefreshSession()
    {
    }

    /// <summary>加一个功能页。子类在构造体里调用；「报文日志」由基类在 OnLoad 追加到最后。</summary>
    protected void AddTab(string title, Control content, HelpTopic topic)
    {
        var page = new TabPage(title) { Padding = new Padding(2), Tag = topic };
        page.Controls.Add(content);
        _tabs.TabPages.Add(page);
    }

    /// <summary>顶部常驻提示条（混合配置、空配置这类需要一眼看到的情况）。</summary>
    protected void ShowBanner(string text)
    {
        _bannerLabel.Text = text;
        _banner.Visible = true;
    }

    protected void SetStatus(string message)
    {
        _statusLabel.Text = message;
        UpdateStatusSeparators();
    }

    /// <summary>切到指定标题的页；找不到就不动。</summary>
    protected void SelectTab(string title)
    {
        foreach (TabPage page in _tabs.TabPages)
        {
            if (string.Equals(page.Text, title, StringComparison.Ordinal))
            {
                _tabs.SelectedTab = page;
                return;
            }
        }
    }

    /// <summary>切换至「报文日志」页签并按时间戳定位到对应报文（供工作台全局时间线跳转联动）。</summary>
    public string LocateFrameByTimestamp(DateTimeOffset timestamp, string? deviceId = null)
    {
        PullFrameLog();
        SelectTab("报文日志");
        string status = _frameView.JumpToTimestamp(timestamp, deviceId);
        SetStatus(status);
        return status;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        // 子类的构造体在基类之后才跑，所以「最后一个页签」的位置只能在这里占——
        // 基类构造函数里加的话，报文日志会跑到子类那些页的中间去。
        if (!_frameLogTabAdded)
        {
            _frameLogTabAdded = true;
            AddTab("在线连接", _connectionsView, HelpTopic.Connections);
            AddTab("事件时间线", _timelineView, HelpTopic.EventTimeline);
            AddTab("报文日志", _frameView, HelpTopic.FrameLog);
        }

        BindSharedViews();
        BindSession();

        // 窗口可能后开：把会话已经攒下的日志补显示一条，免得看起来像什么都没发生。
        IReadOnlyList<string> history = Session.LogHistory;
        if (history.Count > 0)
        {
            SetStatus(history[^1]);
        }

        UpdateRunState();
        ApplyTheme();
        _uiTimer.Start();
    }

    /// <summary>切换到工作台内嵌模式前调用：清除最小尺寸约束并设为非顶层无边框控件。</summary>
    public void PrepareForEmbedding()
    {
        if (IsHandleCreated && TopLevel)
        {
            Hide();
        }

        IsEmbedded = true;
        TopLevel = false;
        FormBorderStyle = FormBorderStyle.None;
        MinimumSize = Size.Empty;
        Dock = DockStyle.Fill;
    }

    /// <summary>从工作台弹出为独立顶层窗口前调用（调用前须先从原父容器中移除）。</summary>
    public void PrepareForPopOut(Point location)
    {
        if (Parent is not null)
        {
            Parent.Controls.Remove(this);
        }

        IsEmbedded = false;
        Dock = DockStyle.None;
        TopLevel = true;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(920, 600);
        Size = new Size(1240, 800);
        StartPosition = FormStartPosition.Manual;
        Location = location;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (TopLevel)
        {
            UiTheme.ApplyWindowChrome(this);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F1)
        {
            ShowCurrentHelp();
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ShowCurrentHelp() => HelpCenter.Open(this,
        _tabs.SelectedTab?.Tag is HelpTopic topic ? topic : HelpTopic.QuickStart);

    /// <summary>响应全局主题切换；子类覆盖后可刷新自定义语义色。</summary>
    protected virtual void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.Banner(_banner, _bannerLabel);
        _pathLabel.ForeColor = UiTheme.Colors.Muted;
        _sepRunFrame.ForeColor = UiTheme.Colors.Line;
        _sepFrameStatus.ForeColor = UiTheme.Colors.Line;
        _sepStatusPath.ForeColor = UiTheme.Colors.Line;

        Color iconColor = UiTheme.Colors.Text;
        _reloadButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Reload, iconColor);
        _resetButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Reset, iconColor);
        _stepButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Step, iconColor);
        _timingOverrideButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Timing, iconColor);
        _helpButton.Image = UiIcons.GetToolbarIcon(UiIconKind.Help, iconColor);

        _connectionsView.ApplyTheme();
        _timelineView.ApplyTheme();
        _frameView.ApplyTheme();
        UpdateRunState();
    }

    /// <summary>
    /// 关窗口**不停服务**：窗口只是这份配置的一个视图，收起来之后引擎照跑，
    /// 主窗口里双击那一行就能把它再开出来。停引擎是主窗口关闭时的统一动作，
    /// 或者本窗口工具栏上的「停止」。
    /// </summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _uiTimer.Stop();
        base.OnFormClosing(e);
    }

    /// <summary>
    /// 解绑会话事件。窗口可以反复开关，不解绑的话每开一次就多留一份回调：
    /// 旧窗口回收不掉，日志也要多发几路。
    /// </summary>
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Session.Reloaded -= OnSessionReloaded;
        Session.Logged -= OnSessionLogged;
        UiTheme.Changed -= OnThemeChanged;
        _timelineView.EventActivated -= OnTimelineEventActivated;
        base.OnFormClosed(e);
    }

    private void BuildLayout()
    {
        _scaleCombo.Items.AddRange(
        [
            new TimeScaleOption(SimulationTimeScaleMode.Half, "0.5x"),
            new TimeScaleOption(SimulationTimeScaleMode.Normal, "1x"),
            new TimeScaleOption(SimulationTimeScaleMode.Double, "2x"),
            new TimeScaleOption(SimulationTimeScaleMode.Fast5x, "5x"),
            new TimeScaleOption(SimulationTimeScaleMode.Turbo, "极速"),
        ]);
        _scaleCombo.SelectedIndex = 1;

        _toolStrip.GripStyle = ToolStripGripStyle.Hidden;
        _toolStrip.Items.Add(_startStopButton);
        _toolStrip.Items.Add(_reloadButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_resetButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(new ToolStripLabel("倍率"));
        _toolStrip.Items.Add(_scaleCombo);
        _toolStrip.Items.Add(_pauseResumeButton);
        _toolStrip.Items.Add(_stepButton);
        _toolStrip.Items.Add(_timingOverrideButton);
        _toolStrip.Items.Add(_helpButton);

        _startStopButton.Click += OnStartStopClick;
        _reloadButton.Click += OnReloadClick;
        _resetButton.Click += (_, _) =>
        {
            DialogResult confirm = MessageBox.Show(
                this,
                $"确定要按配置初值复位会话「{Session.DisplayName}」的全部设备与站台状态吗？",
                "确认复位",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (confirm == DialogResult.OK)
            {
                SessionCommands.Reset(Session, SetStatus);
            }
        };
        _scaleCombo.SelectedIndexChanged += OnTimeScaleChanged;
        _pauseResumeButton.Click += OnPauseResumeClick;
        _stepButton.Click += OnSingleStepClick;
        _timingOverrideButton.Click += OnTimingOverrideClick;
        _helpButton.Click += (_, _) => ShowCurrentHelp();

        _banner.Dock = DockStyle.Top;
        _banner.Height = 36;
        _banner.Padding = new Padding(12, 0, 12, 0);
        _banner.Visible = false;

        _bannerLabel.Dock = DockStyle.Fill;
        _bannerLabel.TextAlign = ContentAlignment.MiddleLeft;
        _banner.Controls.Add(_bannerLabel);

        _tabs.Dock = DockStyle.Fill;
        _workspaceHost.Controls.Add(_tabs);

        _pathLabel.AutoSize = false;
        _pathLabel.TextAlign = ContentAlignment.MiddleRight;
        _fullPathText = System.IO.Path.GetFullPath(Session.Path);
        _pathLabel.Text = _fullPathText;
        _pathLabel.ToolTipText = _fullPathText;

        _statusStrip.Items.Add(_runLabel);
        _statusStrip.Items.Add(_sepRunFrame);
        _statusStrip.Items.Add(_frameLabel);
        _statusStrip.Items.Add(_sepFrameStatus);
        _statusStrip.Items.Add(_statusLabel);
        _statusStrip.Items.Add(_sepStatusPath);
        _statusStrip.Items.Add(_pathLabel);
        UpdateStatusPathWidth();
        UpdateStatusSeparators();

        // Dock 的停靠优先级由 Z 序决定（后加的先停靠），所以 Fill 的页签容器要先加。
        Controls.Add(_workspaceHost);
        Controls.Add(_banner);
        Controls.Add(_toolStrip);
        Controls.Add(_statusStrip);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateStatusPathWidth();
        if (!IsUiPausedForMinimize() && IsHandleCreated && !IsDisposed)
        {
            OnUiTick(this, EventArgs.Empty);
        }
    }

    private void UpdateStatusPathWidth()
    {
        int totalWidth = _statusStrip.ClientSize.Width > 0 ? _statusStrip.ClientSize.Width : ClientSize.Width;
        if (totalWidth <= 0)
        {
            return;
        }

        // 限制路径标签最大占比，并使用 PathEllipsis 保留盘符与文件名，避免把左侧状态消息挤成截断碎字。
        int maxPathWidth = Math.Clamp((int)(totalWidth * 0.32), 120, 380);
        _pathLabel.Width = maxPathWidth;

        if (!string.IsNullOrEmpty(_fullPathText))
        {
            int textBudget = Math.Max(48, maxPathWidth - 10);
            _pathLabel.Text = EllipsizePath(_fullPathText, _pathLabel.Font, textBudget);
        }

        UpdateStatusSeparators();
    }

    private void UpdateStatusSeparators()
    {
        bool hasRun = !string.IsNullOrWhiteSpace(_runLabel.Text);
        bool hasFrame = !string.IsNullOrWhiteSpace(_frameLabel.Text);
        bool hasStatus = !string.IsNullOrWhiteSpace(_statusLabel.Text);
        bool hasPath = !string.IsNullOrWhiteSpace(_pathLabel.Text);

        _sepRunFrame.Visible = hasRun && hasFrame;
        _sepFrameStatus.Visible = hasFrame && (hasStatus || hasPath);
        _sepStatusPath.Visible = hasStatus && hasPath;
    }

    private static string EllipsizePath(string path, Font font, int maxWidth)
    {
        if (TextRenderer.MeasureText(path, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= maxWidth)
        {
            return path;
        }

        string fileName = System.IO.Path.GetFileName(path);
        string root = System.IO.Path.GetPathRoot(path) ?? string.Empty;
        string compact = string.IsNullOrEmpty(fileName) ? path : $"{root}…{System.IO.Path.DirectorySeparatorChar}{fileName}";
        if (TextRenderer.MeasureText(compact, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= maxWidth)
        {
            return compact;
        }

        return string.IsNullOrEmpty(fileName) ? path : fileName;
    }

    private bool IsUiPausedForMinimize()
    {
        if (TopLevel)
        {
            return WindowState == FormWindowState.Minimized;
        }

        Form? hostForm = FindForm();
        return !Visible || (hostForm is not null && hostForm.WindowState == FormWindowState.Minimized);
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (IsUiPausedForMinimize())
        {
            return;
        }

        try
        {
            PullFrameLog();
            _timelineView.PullEvents();
            if (_connectionsView.Visible)
            {
                _connectionsView.RefreshIfAuto();
            }

            UpdateRunState();
            RefreshSession();
        }
        catch (Exception ex)
        {
            SetStatus($"刷新失败：{ex.Message}");
        }
    }

    private void BindSharedViews()
    {
        _connectionsView.Bind(Session, SetStatus);
        _timelineView.Bind(Session);
        _frameView.SetDecodeContextResolver(deviceId => Session.Host.ResolveFrameDecodeContext(deviceId));
    }

    private void OnTimelineEventActivated(DateTimeOffset timestamp, string? deviceId)
    {
        PullFrameLog();
        SelectTab("报文日志");
        string status = _frameView.JumpToTimestamp(timestamp, deviceId);
        SetStatus(status);
    }

    /// <summary>从这份会话自己的环形缓冲增量拉报文——每份配置一条流水，互不掺和。</summary>
    private void PullFrameLog()
    {
        FrameLogEntry[] batch = Session.FrameLog.TakeSince(_frameVersion, maxItems: 2000, out long nextVersion);
        _frameVersion = nextVersion;

        if (batch.Length > 0)
        {
            _frameView.Append(batch);
        }

        _frameLabel.Text = $"报文 {Session.LogRevision}";
        UpdateStatusSeparators();
    }

    private void UpdateRunState()
    {
        bool running = Session.IsRunning;
        SimulationTimingSnapshot timing = Session.TimingSnapshot;

        _startStopButton.Text = running ? "停止" : "启动";
        _startStopButton.Image = UiIcons.GetToolbarIcon(running ? UiIconKind.Stop : UiIconKind.Start, UiTheme.Colors.Text);

        if (!running)
        {
            if (!string.IsNullOrWhiteSpace(Session.LastStartError))
            {
                _runLabel.Text = "端口异常";
                _runLabel.ForeColor = UiTheme.Colors.Error.Fore;
            }
            else
            {
                _runLabel.Text = "已停止";
                _runLabel.ForeColor = UiTheme.Colors.Muted;
            }
        }
        else if (timing.Paused)
        {
            _runLabel.Text = $"已暂停 · {timing.ScaleLabel}";
            _runLabel.ForeColor = UiTheme.Colors.Warning.Fore;
        }
        else
        {
            _runLabel.Text = $"运行中 · {timing.ScaleLabel}（tick {Session.Host.Engine.TickInterval.TotalMilliseconds:F0} ms）";
            _runLabel.ForeColor = UiTheme.Colors.Ready.Fore;
        }

        SyncTimingControls(in timing, running);
        UpdateStatusSeparators();
    }

    private void SyncTimingControls(in SimulationTimingSnapshot timing, bool running)
    {
        _updatingTimingUi = true;
        try
        {
            for (int i = 0; i < _scaleCombo.Items.Count; i++)
            {
                if (_scaleCombo.Items[i] is TimeScaleOption opt && opt.Mode == timing.ScaleMode)
                {
                    if (_scaleCombo.SelectedIndex != i)
                    {
                        _scaleCombo.SelectedIndex = i;
                    }

                    break;
                }
            }
        }
        finally
        {
            _updatingTimingUi = false;
        }

        _pauseResumeButton.Text = timing.Paused ? "继续" : "暂停";
        _pauseResumeButton.Image = UiIcons.GetToolbarIcon(timing.Paused ? UiIconKind.Start : UiIconKind.Pause, timing.Paused ? UiTheme.Colors.Warning.Fore : UiTheme.Colors.Text);
        _pauseResumeButton.BackColor = timing.Paused ? UiTheme.Colors.Warning.Back : UiTheme.Colors.Header;
        _pauseResumeButton.ForeColor = timing.Paused ? UiTheme.Colors.Warning.Fore : UiTheme.Colors.Text;
        _stepButton.Enabled = running && timing.Paused;

        int overrideCount = timing.DelayOverrides.ActiveOverrideCount;
        if (overrideCount > 0)
        {
            _timingOverrideButton.Text = $"延时热调({overrideCount})…";
            _timingOverrideButton.BackColor = UiTheme.Colors.Active.Back;
            _timingOverrideButton.ForeColor = UiTheme.Colors.Active.Fore;
            _timingOverrideButton.ToolTipText = FormatOverrideToolTip(timing.DelayOverrides);
        }
        else
        {
            _timingOverrideButton.Text = "延时热调…";
            _timingOverrideButton.BackColor = UiTheme.Colors.Header;
            _timingOverrideButton.ForeColor = UiTheme.Colors.Text;
            _timingOverrideButton.ToolTipText = "运行时内存覆写动作/传输/行走/抖动延时（不修改原 JSON）";
        }
    }

    private static string FormatOverrideToolTip(SimulationDelayOverrides ov)
    {
        List<string> parts = [];
        if (ov.ActionDelayMs.HasValue) parts.Add($"动作={ov.ActionDelayMs}ms");
        if (ov.TransferDelayMs.HasValue) parts.Add($"传输={ov.TransferDelayMs}ms");
        if (ov.TravelDelayMs.HasValue) parts.Add($"行走={ov.TravelDelayMs}ms");
        if (ov.JitterMs.HasValue) parts.Add($"抖动={ov.JitterMs}ms");
        return "已启用内存延时热覆盖（不改 JSON）：" + string.Join("，", parts);
    }

    private void OnTimeScaleChanged(object? sender, EventArgs e)
    {
        if (_updatingTimingUi || _scaleCombo.SelectedItem is not TimeScaleOption option)
        {
            return;
        }

        Session.SetTimeScale(option.Mode);
        UpdateRunState();
        SetStatus($"仿真时间倍率已切换为：{option.Label}（不断连热生效）");
    }

    private void OnPauseResumeClick(object? sender, EventArgs e)
    {
        bool nextPaused = !Session.TimingSnapshot.Paused;
        Session.SetPaused(nextPaused);
        UpdateRunState();
        SetStatus(nextPaused ? "仿真推进已暂停（在线连接保持，可点击「单步 Tick」逐步推进）" : "仿真推进已恢复");
    }

    private void OnSingleStepClick(object? sender, EventArgs e)
    {
        if (!Session.IsRunning || !Session.TimingSnapshot.Paused)
        {
            return;
        }

        if (Session.StepOnce())
        {
            SetStatus($"已触发单步 Tick（步长 {SimulationTimingController.ComputeEffectiveDelta(Session.Host.Engine.TickInterval, Session.TimingSnapshot.ScaleMode).TotalMilliseconds:F0} ms）");
        }
    }

    private void OnTimingOverrideClick(object? sender, EventArgs e)
    {
        using var dialog = new TimingOverrideDialog(Session.TimingSnapshot, Session.DelayDefaults);
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        Session.SetDelayOverrides(dialog.ResultOverrides);
        UpdateRunState();
        SetStatus(dialog.ResultOverrides.HasAnyOverride
            ? FormatOverrideToolTip(dialog.ResultOverrides)
            : "已恢复配置默认延时参数");
    }

    private sealed record TimeScaleOption(SimulationTimeScaleMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (!IsDisposed)
        {
            ApplyTheme();
        }
    }

    private async void OnStartStopClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;

        try
        {
            await SessionCommands.ToggleAsync(Session, this, SetStatus).ConfigureAwait(true);
            UpdateRunState();
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnReloadClick(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;

        try
        {
            SetStatus("正在重新加载…");

            ReloadResult result = await Session.ReloadAsync().ConfigureAwait(true);

            if (!result.Success)
            {
                UpdateRunState();
                bool portError = !Session.IsRunning && !string.IsNullOrWhiteSpace(Session.LastStartError);
                MessageBox.Show(
                    this,
                    result.Failure,
                    portError ? "重启失败（端口异常）" : "配置错误",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                SetStatus(portError
                    ? $"配置已重载，但重启失败（端口异常）：{Session.LastStartError}"
                    : "重新加载失败，正在跑的这份没有受影响");
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnSessionReloaded(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        BeginInvoke(() =>
        {
            BindSharedViews();
            BindSession();
            UpdateRunState();

            // 构成变了的话，这个窗口的类型可能已经不是最合适的——但换类型等于重建窗口，
            // 收益不值这个复杂度，提示用户自己关掉重开。
            DeviceComposition current = Session.Composition;
            if (current != _lastComposition)
            {
                _lastComposition = current;
                SetStatus("设备构成已变化，请关闭本窗口重新打开");
            }
            else
            {
                SetStatus($"已重新加载：{Session.DisplayName}");
            }
        });
    }

    private void OnSessionLogged(object? sender, string message) => PostStatus(message);

    /// <summary>把后台线程来的日志封送回 UI 线程。窗口还没句柄、或正在销毁时丢掉。</summary>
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
}
