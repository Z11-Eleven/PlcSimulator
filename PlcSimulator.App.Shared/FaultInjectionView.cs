using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Faults;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 故障注入视图绑定参数（设备无关）。
/// </summary>
public sealed record FaultInjectionViewOptions(
    bool SupportsHeartbeatStop = true,
    IReadOnlyList<string>? DeviceIds = null,
    Func<string?, Task<int>>? DisconnectClientsAsync = null,
    Func<string?>? GetConfigPath = null,
    Action<string>? SaveConfigToFile = null,
    Action<string>? NotifyStatus = null);

/// <summary>
/// 全协议热生效故障注入可视化面板：
/// 支持全局总开关、规则增删改查、一键高频模板、主动断连、命中计数归零与仅替换 faultInjection 节点写回 JSON 配置。
/// </summary>
public sealed class FaultInjectionView : UserControl
{
    private const int ColumnEnabled = 0;
    private const int ColumnName = 1;
    private const int ColumnEffect = 2;
    private const int ColumnMatch = 3;
    private const int ColumnParams = 4;
    private const int ColumnHits = 5;

    private readonly ToolStrip _toolStrip = new();
    private readonly CheckBox _globalEnabledCheck = new()
    {
        Text = "启用故障注入",
        AutoSize = true,
        Cursor = Cursors.Hand,
        Padding = new Padding(4, 0, 6, 0),
    };
    private readonly ToolStripButton _addButton = new("新建规则") { ToolTipText = "添加一条故障注入规则（热生效，不断开连接）" };
    private readonly ToolStripButton _editButton = new("编辑") { Enabled = false, ToolTipText = "编辑当前选中的故障规则（也可双击行）" };
    private readonly ToolStripButton _duplicateButton = new("复制") { Enabled = false, ToolTipText = "复制当前选中的规则" };
    private readonly ToolStripButton _deleteButton = new("删除") { Enabled = false, ToolTipText = "删除当前选中的规则（立即失效）" };
    private readonly ToolStripDropDownButton _templateDropDown = new("一键模板") { ToolTipText = "快速应用高频演练故障模板" };
    private readonly ToolStripMenuItem _tplDropNextWrite = new("下一次写入丢包（SilentDrop · 限 1 次）");
    private readonly ToolStripMenuItem _tplDelay3s = new("持续延迟 3s（DelayThenPass · 3000ms）");
    private readonly ToolStripMenuItem _tplHeartbeatStop = new("禁止置完成心跳（HeartbeatStop）");
    private readonly ToolStripMenuItem _tplDisconnectNow = new("强制断开当前连接（立即踢断在线客户端）");
    private readonly ToolStripButton _resetHitsButton = new("重置命中计数") { ToolTipText = "将所有规则的命中次数归零" };
    private readonly ToolStripButton _saveConfigButton = new("另存回配置 (JSON)")
    {
        Alignment = ToolStripItemAlignment.Right,
        ToolTipText = "仅替换 faultInjection 节点（不保留 JSON 注释）",
    };

    private readonly Label _summary = new();
    private readonly BufferedDataGridView _grid = new();

    private IFaultInjector _injector = PassThroughFaultInjector.Instance;
    private FaultInjectionViewOptions _options = new();
    private bool _loading;
    private bool _disconnecting;
    private string? _transientMessage;
    private SummaryTone _summaryTone = SummaryTone.Muted;

    private enum SummaryTone
    {
        Muted,
        ActiveError,
        Info,
        Warning,
    }

    public FaultInjectionView()
    {
        Dock = DockStyle.Fill;
        BuildLayout();
    }

    public void Bind(IFaultInjector injector, FaultInjectionViewOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(injector);
        _injector = injector;
        _options = options ?? new FaultInjectionViewOptions();
        _transientMessage = null;
        UpdateTemplateCapabilities();
        Reload();
    }

    public void Bind(
        SimulatorSession session,
        bool supportsHeartbeatStop = true,
        IReadOnlyList<string>? deviceIds = null,
        Action<string>? notifyStatus = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        IReadOnlyList<string> resolvedDevices = deviceIds
            ?? [.. session.Result.Config.Devices
                .Where(static d => d.Enabled && !string.IsNullOrWhiteSpace(d.Id))
                .Select(static d => d.Id)];

        Bind(
            session.Host.FaultInjector,
            new FaultInjectionViewOptions(
                SupportsHeartbeatStop: supportsHeartbeatStop,
                DeviceIds: resolvedDevices,
                DisconnectClientsAsync: id => session.Host.DisconnectClientsAsync(id),
                GetConfigPath: () => session.Path,
                SaveConfigToFile: path => session.Host.SaveFaultConfigToFile(path),
                NotifyStatus: notifyStatus));
    }

    /// <summary>增量刷新命中次数与总开关状态，避免高频刷新时重建整张表。</summary>
    public void RefreshHits()
    {
        IReadOnlyList<FaultRuleStatus> rules = _injector.Rules;
        if (rules.Count != _grid.Rows.Count)
        {
            Reload();
            return;
        }

        _loading = true;
        bool stateChanged = false;
        FaultInjectionConfig snapshot = _injector.GetConfigSnapshot();

        try
        {
            if (_globalEnabledCheck.Checked != _injector.GlobalEnabled)
            {
                _globalEnabledCheck.Checked = _injector.GlobalEnabled;
                stateChanged = true;
            }

            for (int i = 0; i < rules.Count; i++)
            {
                FaultRuleStatus status = rules[i];
                FaultRuleConfig? config = i < snapshot.Rules.Count ? snapshot.Rules[i] : null;
                bool exhausted = config is { MaxTimes: > 0 } && status.HitCount >= config.MaxTimes;

                if (_grid.Rows[i].Cells[ColumnEnabled].Value is not bool currentEnabled || currentEnabled != status.RuntimeEnabled)
                {
                    _grid.Rows[i].Cells[ColumnEnabled].Value = status.RuntimeEnabled;
                    stateChanged = true;
                }

                string desiredName = exhausted ? $"{status.Name}（已耗尽）" : status.Name;
                if (!string.Equals(_grid.Rows[i].Cells[ColumnName].Value?.ToString(), desiredName, StringComparison.Ordinal))
                {
                    _grid.Rows[i].Cells[ColumnName].Value = desiredName;
                    _grid.Rows[i].Cells[ColumnParams].Value = FormatParams(config, exhausted);
                    ApplyRowExhaustedStyle(_grid.Rows[i], exhausted);
                    stateChanged = true;
                }

                if (_grid.Rows[i].Cells[ColumnHits].Value is not int currentHits || currentHits != status.HitCount)
                {
                    _grid.Rows[i].Cells[ColumnHits].Value = status.HitCount;
                    stateChanged = true;
                }
            }
        }
        finally
        {
            _loading = false;
        }

        if (stateChanged && _transientMessage is null)
        {
            UpdateSummaryBanner();
        }
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        _globalEnabledCheck.BackColor = UiTheme.Colors.Header;
        _globalEnabledCheck.ForeColor = UiTheme.Colors.Text;
        ApplySummaryStyle();

        // 主题切换后重刷已耗尽规则行配色，避免 UiTheme.Apply 覆盖前景色。
        FaultInjectionConfig snapshot = _injector.GetConfigSnapshot();
        IReadOnlyList<FaultRuleStatus> rules = _injector.Rules;
        for (int i = 0; i < _grid.Rows.Count && i < rules.Count; i++)
        {
            FaultRuleConfig? config = i < snapshot.Rules.Count ? snapshot.Rules[i] : null;
            bool exhausted = config is { MaxTimes: > 0 } && rules[i].HitCount >= config.MaxTimes;
            ApplyRowExhaustedStyle(_grid.Rows[i], exhausted);
        }

        _grid.Invalidate();
    }

    private void BuildLayout()
    {
        _toolStrip.GripStyle = ToolStripGripStyle.Hidden;
        _toolStrip.Dock = DockStyle.Top;

        var globalHost = new ToolStripControlHost(_globalEnabledCheck)
        {
            AutoSize = true,
            Margin = new Padding(4, 2, 6, 2),
        };
        _globalEnabledCheck.CheckedChanged += OnGlobalEnabledChanged;

        _addButton.Click += (_, _) => AddRule();
        _editButton.Click += (_, _) => EditSelectedRule();
        _duplicateButton.Click += (_, _) => DuplicateSelectedRule();
        _deleteButton.Click += (_, _) => DeleteSelectedRule();
        _resetHitsButton.Click += (_, _) => ResetHitCounts();
        _saveConfigButton.Click += (_, _) => SaveConfigToFile();

        _tplDropNextWrite.Click += (_, _) => ApplyRuleTemplate(new FaultRuleConfig
        {
            Name = "下一次写入丢包",
            Enabled = true,
            Effect = "SilentDrop",
            MaxTimes = 1,
            Match = new FaultMatchConfig { Role = "W" },
        });

        _tplDelay3s.Click += (_, _) => ApplyRuleTemplate(new FaultRuleConfig
        {
            Name = "持续延迟 3s",
            Enabled = true,
            Effect = "DelayThenPass",
            DelayMs = 3000,
            MaxTimes = 0,
        });

        _tplHeartbeatStop.Click += (_, _) => ApplyRuleTemplate(new FaultRuleConfig
        {
            Name = "禁止置完成心跳",
            Enabled = true,
            Effect = "HeartbeatStop",
        });

        _tplDisconnectNow.Click += async (_, _) => await DisconnectClientsNowAsync().ConfigureAwait(true);

        _templateDropDown.DropDownItems.Add(_tplDropNextWrite);
        _templateDropDown.DropDownItems.Add(_tplDelay3s);
        _templateDropDown.DropDownItems.Add(_tplHeartbeatStop);
        _templateDropDown.DropDownItems.Add(new ToolStripSeparator());
        _templateDropDown.DropDownItems.Add(_tplDisconnectNow);

        _toolStrip.Items.Add(globalHost);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_addButton);
        _toolStrip.Items.Add(_editButton);
        _toolStrip.Items.Add(_duplicateButton);
        _toolStrip.Items.Add(_deleteButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_templateDropDown);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_resetHitsButton);
        _toolStrip.Items.Add(_saveConfigButton);

        _summary.Dock = DockStyle.Top;
        _summary.Height = 34;
        _summary.TextAlign = ContentAlignment.MiddleLeft;
        _summary.Padding = new Padding(10, 0, 10, 0);

        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.MultiSelect = false;
        _grid.RowHeadersWidth = 40;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;

        _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "启用", FillWeight = 38 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "规则名称", FillWeight = 135, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "故障动作", FillWeight = 125, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "匹配条件", FillWeight = 220, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "参数", FillWeight = 140, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "命中次数", FillWeight = 62, ReadOnly = true });

        _grid.CellValueChanged += OnCellValueChanged;
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            // 让复选框的改动立刻提交，否则要切走单元格才生效。
            if (_grid.IsCurrentCellDirty)
            {
                _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
        _grid.SelectionChanged += (_, _) => UpdateSelectionButtons();
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex != ColumnEnabled)
            {
                EditSelectedRule();
            }
        };
        _grid.DataError += (_, e) => e.ThrowException = false;

        // Dock Z 序：后加的先停靠顶部。
        Controls.Add(_grid);
        Controls.Add(_summary);
        Controls.Add(_toolStrip);
    }

    private void UpdateTemplateCapabilities()
    {
        if (_options.SupportsHeartbeatStop)
        {
            _tplHeartbeatStop.Enabled = true;
            _tplHeartbeatStop.Text = "禁止置完成心跳（HeartbeatStop）";
            _tplHeartbeatStop.ToolTipText = "输送机站台完成动作后不置完成心跳";
        }
        else
        {
            _tplHeartbeatStop.Enabled = false;
            _tplHeartbeatStop.Text = "禁止置完成心跳（仅输送机适用）";
            _tplHeartbeatStop.ToolTipText = "当前为堆垛机场景，不使用输送机完成心跳语义";
        }

        _tplDisconnectNow.Enabled = _options.DisconnectClientsAsync is not null;
    }

    private void Reload(int? selectRowIndex = null)
    {
        _loading = true;

        try
        {
            _globalEnabledCheck.Checked = _injector.GlobalEnabled;
            _grid.Rows.Clear();

            IReadOnlyList<FaultRuleStatus> statuses = _injector.Rules;
            FaultInjectionConfig snapshot = _injector.GetConfigSnapshot();

            for (int i = 0; i < statuses.Count; i++)
            {
                FaultRuleStatus status = statuses[i];
                FaultRuleConfig? config = i < snapshot.Rules.Count ? snapshot.Rules[i] : null;
                bool exhausted = config is { MaxTimes: > 0 } && status.HitCount >= config.MaxTimes;
                int rowIdx = _grid.Rows.Add(
                    status.RuntimeEnabled,
                    exhausted ? $"{status.Name}（已耗尽）" : status.Name,
                    FormatEffect(status.Effect),
                    status.MatchSummary,
                    FormatParams(config, exhausted),
                    status.HitCount);
                ApplyRowExhaustedStyle(_grid.Rows[rowIdx], exhausted);
            }

            if (_grid.Rows.Count > 0)
            {
                int target = selectRowIndex.HasValue
                    ? Math.Clamp(selectRowIndex.Value, 0, _grid.Rows.Count - 1)
                    : 0;
                _grid.ClearSelection();
                _grid.Rows[target].Selected = true;
                _grid.CurrentCell = _grid.Rows[target].Cells[ColumnName];
            }
        }
        finally
        {
            _loading = false;
        }

        UpdateSelectionButtons();
        UpdateSummaryBanner();
    }

    private int SelectedRowIndex()
        => _grid.SelectedRows.Count > 0
            ? _grid.SelectedRows[0].Index
            : (_grid.CurrentCell?.RowIndex ?? -1);

    private void UpdateSelectionButtons()
    {
        bool hasSelection = SelectedRowIndex() >= 0 && SelectedRowIndex() < _grid.Rows.Count;
        _editButton.Enabled = hasSelection;
        _duplicateButton.Enabled = hasSelection;
        _deleteButton.Enabled = hasSelection;
    }

    private void OnGlobalEnabledChanged(object? sender, EventArgs e)
    {
        if (_loading)
        {
            return;
        }

        bool enabled = _globalEnabledCheck.Checked;
        _injector.SetGlobalEnabled(enabled);
        _transientMessage = null;
        UpdateSummaryBanner();
        Notify(enabled ? "已启用故障注入总开关（热生效）" : "已关闭故障注入总开关（所有规则暂停生效）");
    }

    private void OnCellValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (_loading || e.ColumnIndex != ColumnEnabled || e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count)
        {
            return;
        }

        bool enabled = _grid.Rows[e.RowIndex].Cells[ColumnEnabled].Value is true;

        if (!_injector.SetRuleEnabledAt(e.RowIndex, enabled))
        {
            SetTransientSummary($"未能切换第 {e.RowIndex + 1} 条规则。", SummaryTone.Warning);
            return;
        }

        _transientMessage = null;
        UpdateSummaryBanner();
        string ruleName = _grid.Rows[e.RowIndex].Cells[ColumnName].Value?.ToString() ?? $"#{e.RowIndex + 1}";
        Notify(enabled ? $"已启用故障规则「{ruleName}」（热生效）" : $"已停用故障规则「{ruleName}」（即时失效）");
    }

    private void AddRule()
    {
        using var dialog = new FaultRuleEditorDialog(
            initial: null,
            deviceIds: _options.DeviceIds,
            supportsHeartbeatStop: _options.SupportsHeartbeatStop);

        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        int index = _injector.AddRule(dialog.ResultRule);
        if (index < 0)
        {
            SetTransientSummary("当前故障注入器不支持动态添加规则。", SummaryTone.Warning);
            return;
        }

        _transientMessage = null;
        Reload(selectRowIndex: index);
        Notify($"已添加故障规则「{dialog.ResultRule.Name}」（热生效）");
    }

    private void EditSelectedRule()
    {
        int index = SelectedRowIndex();
        if (index < 0)
        {
            return;
        }

        FaultInjectionConfig snapshot = _injector.GetConfigSnapshot();
        if (index >= snapshot.Rules.Count)
        {
            return;
        }

        using var dialog = new FaultRuleEditorDialog(
            initial: snapshot.Rules[index],
            deviceIds: _options.DeviceIds,
            supportsHeartbeatStop: _options.SupportsHeartbeatStop);

        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
        {
            return;
        }

        if (!_injector.UpdateRuleAt(index, dialog.ResultRule))
        {
            SetTransientSummary("未能更新选中的规则。", SummaryTone.Warning);
            return;
        }

        _transientMessage = null;
        Reload(selectRowIndex: index);
        Notify($"已更新故障规则「{dialog.ResultRule.Name}」（热生效）");
    }

    private void DuplicateSelectedRule()
    {
        int index = SelectedRowIndex();
        if (index < 0)
        {
            return;
        }

        int newIndex = _injector.DuplicateRuleAt(index);
        if (newIndex < 0)
        {
            SetTransientSummary("未能复制选中的规则。", SummaryTone.Warning);
            return;
        }

        _transientMessage = null;
        Reload(selectRowIndex: newIndex);
        Notify("已复制故障规则（热生效）");
    }

    private void DeleteSelectedRule()
    {
        int index = SelectedRowIndex();
        if (index < 0 || index >= _grid.Rows.Count)
        {
            return;
        }

        string name = _grid.Rows[index].Cells[ColumnName].Value?.ToString() ?? $"第 {index + 1} 条规则";
        DialogResult confirm = MessageBox.Show(
            FindForm(),
            $"确定要删除故障规则「{name}」吗？删除后将立即失效。",
            "确认删除规则",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.OK)
        {
            return;
        }

        if (!_injector.RemoveRuleAt(index))
        {
            SetTransientSummary("未能删除选中的规则。", SummaryTone.Warning);
            return;
        }

        _transientMessage = null;
        Reload(selectRowIndex: Math.Min(index, Math.Max(0, _injector.Rules.Count - 1)));
        Notify($"已删除故障规则「{name}」（即时失效）");
    }

    private void ApplyRuleTemplate(FaultRuleConfig templateRule)
    {
        if (templateRule.Effect.Equals("HeartbeatStop", StringComparison.OrdinalIgnoreCase)
            && !_options.SupportsHeartbeatStop)
        {
            SetTransientSummary("当前堆垛机场景不支持「禁止置完成心跳」模板。", SummaryTone.Warning);
            return;
        }

        int index = _injector.AddRule(templateRule);
        if (index < 0)
        {
            SetTransientSummary("当前故障注入器不支持动态添加模板规则。", SummaryTone.Warning);
            return;
        }

        bool autoEnabledGlobal = false;
        if (!_injector.GlobalEnabled)
        {
            _injector.SetGlobalEnabled(true);
            autoEnabledGlobal = true;
        }

        Reload(selectRowIndex: index);
        string msg = autoEnabledGlobal
            ? $"已应用模板「{templateRule.Name}」并自动打开全局总开关（热生效）。"
            : $"已应用模板「{templateRule.Name}」（热生效）。";
        SetTransientSummary(msg, SummaryTone.ActiveError);
        Notify(msg);
    }

    private async Task DisconnectClientsNowAsync()
    {
        if (_disconnecting)
        {
            return;
        }

        if (_options.DisconnectClientsAsync is null)
        {
            SetTransientSummary("当前上下文未绑定断连操作。", SummaryTone.Warning);
            return;
        }

        _disconnecting = true;
        _tplDisconnectNow.Enabled = false;

        try
        {
            int count = await _options.DisconnectClientsAsync(null).ConfigureAwait(true);
            if (IsDisposed)
            {
                return;
            }

            string msg = count > 0
                ? $"已强制断开 {count} 条活跃客户端连接（详情见「报文日志」）。"
                : "当前没有活跃的客户端连接可断开。";
            SetTransientSummary(msg, count > 0 ? SummaryTone.Info : SummaryTone.Muted);
            Notify(msg);
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                string msg = $"断开连接失败：{ex.Message}";
                SetTransientSummary(msg, SummaryTone.Warning);
                Notify(msg);
            }
        }
        finally
        {
            _disconnecting = false;
            if (!IsDisposed)
            {
                _tplDisconnectNow.Enabled = _options.DisconnectClientsAsync is not null;
            }
        }
    }

    private void ResetHitCounts()
    {
        _injector.ResetHitCounts();
        RefreshHits();
        const string msg = "已将所有故障规则命中次数归零。";
        SetTransientSummary(msg, SummaryTone.Info);
        Notify(msg);
    }

    private void SaveConfigToFile()
    {
        string? configPath = _options.GetConfigPath?.Invoke();
        if (_options.SaveConfigToFile is null || string.IsNullOrWhiteSpace(configPath))
        {
            const string missing = "当前会话未绑定可写入的配置文件路径，无法另存回配置。";
            SetTransientSummary(missing, SummaryTone.Warning);
            MessageBox.Show(FindForm(), missing, "无法保存配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!File.Exists(configPath))
        {
            string notFound = $"找不到原始配置文件：{configPath}\n请先确认文件存在后再保存。";
            SetTransientSummary("原始配置文件不存在，未执行写入。", SummaryTone.Warning);
            MessageBox.Show(FindForm(), notFound, "文件不存在", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            _options.SaveConfigToFile(configPath);
            int ruleCount = _injector.Rules.Count;
            string fileName = Path.GetFileName(configPath);
            string msg = $"已保存故障注入配置到 {fileName}（仅替换 faultInjection 节点，不保留 JSON 注释；总开关：{(_injector.GlobalEnabled ? "开" : "关")}，共 {ruleCount} 条规则）。";
            SetTransientSummary(msg, SummaryTone.Info);
            Notify(msg);
            MessageBox.Show(
                FindForm(),
                $"{msg}\n\n原配置文件中的其余字段与结构已完整保留（注：原文件中的 JSON 注释不会保留），重新加载配置后会自动恢复当前规则。",
                "保存成功",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            string err = $"保存故障配置失败：{ex.Message}";
            SetTransientSummary(err, SummaryTone.Warning);
            Notify(err);
            MessageBox.Show(FindForm(), err, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void UpdateSummaryBanner()
    {
        IReadOnlyList<FaultRuleStatus> rules = _injector.Rules;
        int enabledCount = rules.Count(static r => r.RuntimeEnabled);
        int totalHits = rules.Sum(static r => r.HitCount);

        if (_injector.GlobalEnabled)
        {
            if (enabledCount > 0)
            {
                _summary.Text = $"故障注入已开启 · 共 {rules.Count} 条规则（启用 {enabledCount} 条），累计命中 {totalHits} 次。命中报文会在「报文日志」中自动标红。";
                _summaryTone = SummaryTone.ActiveError;
            }
            else
            {
                _summary.Text = $"故障注入总开关已开启，但当前没有启用任何规则（共 {rules.Count} 条）。可勾选规则或使用「一键模板」快速演练。";
                _summaryTone = SummaryTone.Warning;
            }
        }
        else
        {
            _summary.Text = $"故障注入已关闭（共 {rules.Count} 条规则，累计命中 {totalHits} 次）。勾选左上角「启用故障注入」即可热生效，无需断开连接。";
            _summaryTone = SummaryTone.Muted;
        }

        ApplySummaryStyle();
    }

    private void SetTransientSummary(string message, SummaryTone tone)
    {
        _transientMessage = message;
        _summary.Text = message;
        _summaryTone = tone;
        ApplySummaryStyle();
    }

    private void ApplySummaryStyle()
    {
        switch (_summaryTone)
        {
            case SummaryTone.ActiveError:
                _summary.BackColor = UiTheme.Colors.Error.Back;
                _summary.ForeColor = UiTheme.Colors.Error.Fore;
                break;

            case SummaryTone.Info:
                _summary.BackColor = UiTheme.Colors.Active.Back;
                _summary.ForeColor = UiTheme.Colors.Active.Fore;
                break;

            case SummaryTone.Warning:
                _summary.BackColor = UiTheme.Colors.Warning.Back;
                _summary.ForeColor = UiTheme.Colors.Warning.Fore;
                break;

            default:
                _summary.BackColor = UiTheme.Colors.Panel;
                _summary.ForeColor = UiTheme.Colors.Muted;
                break;
        }
    }

    private void Notify(string message) => _options.NotifyStatus?.Invoke(message);

    private static string FormatEffect(string effect) => effect switch
    {
        "SilentDrop" => "SilentDrop（静默丢包）",
        "DelayThenPass" => "DelayThenPass（延迟通过）",
        "ExceptionResponse" => "ExceptionResponse（异常响应）",
        "DelayThenException" => "DelayThenException（延迟异常）",
        "CloseConnection" => "CloseConnection（断开连接）",
        "HeartbeatStop" => "HeartbeatStop（禁置心跳）",
        "Pass" => "Pass（放行）",
        _ => effect,
    };

    private static void ApplyRowExhaustedStyle(DataGridViewRow row, bool exhausted)
    {
        UiTheme.Palette p = UiTheme.Colors;
        row.DefaultCellStyle.ForeColor = exhausted ? p.Muted : p.Text;
        row.Cells[ColumnParams].Style.ForeColor = exhausted ? p.Warning.Fore : p.Text;
    }

    private static string FormatParams(FaultRuleConfig? config, bool exhausted = false)
    {
        if (config is null)
        {
            return "—";
        }

        List<string> parts = [];
        if (config.Effect.Equals("DelayThenPass", StringComparison.OrdinalIgnoreCase)
            || config.Effect.Equals("DelayThenException", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"延迟 {config.DelayMs}ms");
        }

        if (config.Effect.Equals("ExceptionResponse", StringComparison.OrdinalIgnoreCase)
            || config.Effect.Equals("DelayThenException", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"异常码 0x{config.ExceptionCode:X2}");
        }

        if (config.Probability < 100)
        {
            parts.Add($"概率 {config.Probability}%");
        }

        parts.Add(config.MaxTimes > 0 ? $"限 {config.MaxTimes} 次" : "不限次数");
        if (exhausted)
        {
            parts.Add("已耗尽");
        }

        return string.Join(" · ", parts);
    }
}
