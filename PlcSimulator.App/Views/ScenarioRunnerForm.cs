using System.Globalization;
using PlcSimulator.App.Shared;
using PlcSimulator.Core.Scenarios;
using PlcSimulator.Hosting.ControlApi;
using PlcSimulator.Hosting.Scenarios;

namespace PlcSimulator.App.Views;

/// <summary>
/// 轻量测试剧本引擎 & 可选本地 HTTP 控制 API 窗口（REQ-P2-02）：
/// 支持加载/编辑/保存 JSON 剧本、一键加载内置示例剧本、逐步执行并可视化展示通过/失败/耗时报告，
/// 同屏集成默认关闭且仅绑定 <c>127.0.0.1</c> 回环的本地 HTTP 控制 API 开关面板。
/// </summary>
internal sealed class ScenarioRunnerForm : Form
{
    private const int ColIndex = 0;
    private const int ColAtMs = 1;
    private const int ColAction = 2;
    private const int ColTarget = 3;
    private const int ColParams = 4;
    private const int ColStatus = 5;
    private const int ColResult = 6;

    private readonly Func<IReadOnlyList<SimulatorSession>> _sessionsProvider;
    private readonly LocalControlApiServer _controlApi;
    private readonly ScenarioRunner _runner = new();

    private readonly ToolStrip _toolStrip = new() { GripStyle = ToolStripGripStyle.Hidden };
    private readonly ToolStripComboBox _sessionCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly ToolStripButton _sampleButton = new("示例剧本");
    private readonly ToolStripButton _loadJsonButton = new("导入 JSON…");
    private readonly ToolStripButton _saveJsonButton = new("导出 JSON…");
    private readonly ToolStripButton _runButton = new("运行剧本");
    private readonly ToolStripButton _stopButton = new("中止") { Enabled = false };
    private readonly ToolStripButton _exportReportButton = new("导出报告…") { Enabled = false };

    private readonly SplitContainer _split = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    private readonly CardPanel _stepsCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _stepsHeader = new() { Dock = DockStyle.Top, Height = 34, Padding = new Padding(10, 4, 8, 4) };
    private readonly Label _scenarioNameLabel = new() { AutoSize = true, Dock = DockStyle.Left, Padding = new Padding(0, 4, 8, 0) };
    private readonly TextBox _scenarioNameBox = new() { Width = 240, Dock = DockStyle.Left };
    private readonly Button _moveUpButton = new() { Text = "上移", Dock = DockStyle.Right, Width = 58 };
    private readonly Button _moveDownButton = new() { Text = "下移", Dock = DockStyle.Right, Width = 58 };
    private readonly Button _removeStepButton = new() { Text = "删除步骤", Dock = DockStyle.Right, Width = 78 };

    private readonly BufferedDataGridView _stepsGrid = new();

    private readonly Panel _stepEditorBar = new() { Dock = DockStyle.Bottom, Height = 68, Padding = new Padding(8, 6, 8, 6) };
    private readonly ComboBox _actionCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
    private readonly TextBox _atMsBox = new() { Width = 64, PlaceholderText = "atMs" };
    private readonly TextBox _stationBox = new() { Width = 86, PlaceholderText = "站台号" };
    private readonly TextBox _barcodeBox = new() { Width = 128, PlaceholderText = "条码/规则名" };
    private readonly TextBox _taskBox = new() { Width = 80, PlaceholderText = "任务号" };
    private readonly TextBox _toStationBox = new() { Width = 84, PlaceholderText = "目标站台" };
    private readonly TextBox _timeoutOrDelayBox = new() { Width = 78, PlaceholderText = "超时/延时" };
    private readonly TextBox _noteBox = new() { Width = 160, PlaceholderText = "备注（可选）" };
    private readonly Button _addStepButton = new() { Text = "添加步骤", Width = 84, Height = 26 };

    private readonly CardPanel _reportCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _reportHeader = new() { Dock = DockStyle.Top, Height = 30, Padding = new Padding(10, 5, 8, 4) };
    private readonly Label _reportTitle = new() { Text = "执行报告与实时输出", AutoSize = true, Dock = DockStyle.Left };
    private readonly Label _reportSummary = new() { AutoSize = true, Dock = DockStyle.Right };
    private readonly TextBox _reportBox = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        BorderStyle = BorderStyle.None,
    };

    private readonly Panel _apiHost = new() { Dock = DockStyle.Bottom, Height = 82, Padding = new Padding(8, 4, 8, 6) };
    private readonly CardPanel _apiCard = new() { Dock = DockStyle.Fill, Padding = new Padding(10, 6, 10, 6) };
    private readonly CheckBox _apiEnableCheck = new() { Text = "启用本地 HTTP 控制 API（仅 127.0.0.1 回环）", AutoSize = true };
    private readonly NumericUpDown _apiPortInput = new() { Minimum = 1024, Maximum = 65535, Value = ControlApiOptions.DefaultPort, Width = 78 };
    private readonly TextBox _apiUrlBox = new() { ReadOnly = true, Width = 220 };
    private readonly Button _copyUrlButton = new() { Text = "复制 URL", Width = 82, Height = 26, Enabled = false };
    private readonly Label _apiStatusLabel = new() { AutoSize = true };
    private readonly Label _apiEndpointsHint = new()
    {
        Text = "端点：GET /health · GET /snapshots · POST /stations/{no}/load · POST /stations/{no}/manual · POST /faults/toggle",
        AutoSize = true,
    };

    private readonly StatusStrip _statusStrip = new();
    private readonly ToolStripStatusLabel _statusLabel = new("就绪：可加载示例剧本直接运行，或按需启用本地回环 HTTP API") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

    private readonly List<SimulatorSession> _sessions = [];
    private ScenarioDefinition _scenario = new();
    private ScenarioRunReport? _lastReport;
    private CancellationTokenSource? _runCts;
    private bool _running;
    private bool _splitInitialized;
    private bool _updatingApiControls;

    public ScenarioRunnerForm(
        Func<IReadOnlyList<SimulatorSession>> sessionsProvider,
        LocalControlApiServer controlApi)
    {
        _sessionsProvider = sessionsProvider ?? throw new ArgumentNullException(nameof(sessionsProvider));
        _controlApi = controlApi ?? throw new ArgumentNullException(nameof(controlApi));

        Text = "测试剧本引擎与本地 HTTP 控制 API";
        Font = UiTheme.UiFont;
        MinimumSize = new Size(920, 620);
        Size = new Size(1160, 760);
        StartPosition = FormStartPosition.CenterParent;

        BuildToolbar();
        BuildStepsArea();
        BuildReportArea();
        BuildControlApiCard();
        BuildLayout();

        UiTheme.Changed += OnThemeChanged;
        ApplyTheme();
        SyncSessions();
        LoadSampleScenario();
        RefreshControlApiState();
    }

    public void SyncSessions()
    {
        if (IsDisposed)
        {
            return;
        }

        string? previousPath = SelectedSession()?.Path;
        _sessions.Clear();
        _sessions.AddRange(_sessionsProvider());

        _sessionCombo.Items.Clear();
        foreach (SimulatorSession session in _sessions)
        {
            _sessionCombo.Items.Add(session.DisplayName);
        }

        if (_sessions.Count > 0)
        {
            int idx = previousPath is null
                ? 0
                : _sessions.FindIndex(s => string.Equals(s.Path, previousPath, StringComparison.OrdinalIgnoreCase));
            _sessionCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }

        UpdateRunButtons();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);

        if (UiTheme.ApplySafeSplit(_split, 220, 140, ratio: 0.62, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_runCts is not null)
        {
            try
            {
                _runCts.Cancel();
            }
            catch
            {
            }
        }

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
            _runCts?.Dispose();
            _runCts = null;
        }

        base.Dispose(disposing);
    }

    private void BuildToolbar()
    {
        _sampleButton.Click += (_, _) => LoadSampleScenario();
        _loadJsonButton.Click += OnLoadJsonClick;
        _saveJsonButton.Click += OnSaveJsonClick;
        _runButton.Click += OnRunScenarioClick;
        _stopButton.Click += (_, _) => _runCts?.Cancel();
        _exportReportButton.Click += OnExportReportClick;

        _toolStrip.Items.Add(new ToolStripLabel("目标会话"));
        _toolStrip.Items.Add(_sessionCombo);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_sampleButton);
        _toolStrip.Items.Add(_loadJsonButton);
        _toolStrip.Items.Add(_saveJsonButton);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_runButton);
        _toolStrip.Items.Add(_stopButton);
        _toolStrip.Items.Add(_exportReportButton);
    }

    private void BuildStepsArea()
    {
        _scenarioNameLabel.Text = "剧本名称：";
        _scenarioNameBox.TextChanged += (_, _) => _scenario.Name = _scenarioNameBox.Text.Trim();

        _moveUpButton.Click += (_, _) => MoveSelectedStep(-1);
        _moveDownButton.Click += (_, _) => MoveSelectedStep(1);
        _removeStepButton.Click += (_, _) => RemoveSelectedStep();

        var sp1 = new Panel { Dock = DockStyle.Right, Width = 6 };
        var sp2 = new Panel { Dock = DockStyle.Right, Width = 6 };
        _stepsHeader.Controls.Add(_scenarioNameBox);
        _stepsHeader.Controls.Add(_scenarioNameLabel);
        _stepsHeader.Controls.Add(_removeStepButton);
        _stepsHeader.Controls.Add(sp1);
        _stepsHeader.Controls.Add(_moveDownButton);
        _stepsHeader.Controls.Add(sp2);
        _stepsHeader.Controls.Add(_moveUpButton);

        _stepsGrid.Dock = DockStyle.Fill;
        _stepsGrid.AllowUserToAddRows = false;
        _stepsGrid.AllowUserToDeleteRows = false;
        _stepsGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _stepsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _stepsGrid.MultiSelect = false;
        _stepsGrid.ReadOnly = true;
        _stepsGrid.RowHeadersVisible = false;

        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "#", FillWeight = 34 });
        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "时刻(ms)", FillWeight = 66 });
        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "动作", FillWeight = 86 });
        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "目标", FillWeight = 86 });
        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "参数与说明", FillWeight = 230 });
        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态", FillWeight = 64 });
        _stepsGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "耗时与实测结果", FillWeight = 240 });
        _stepsGrid.DataError += (_, e) => e.ThrowException = false;

        // 底部新增步骤编辑器
        foreach (string action in ScenarioAction.All)
        {
            _actionCombo.Items.Add(action);
        }

        _actionCombo.SelectedIndex = 0;
        _addStepButton.Click += OnAddStepClick;

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = true,
            AutoScroll = true,
        };
        flow.Controls.AddRange(
        [
            _actionCombo,
            _atMsBox,
            _stationBox,
            _barcodeBox,
            _taskBox,
            _toStationBox,
            _timeoutOrDelayBox,
            _noteBox,
            _addStepButton,
        ]);
        _stepEditorBar.Controls.Add(flow);

        _stepsCard.Controls.Add(_stepsGrid);
        _stepsCard.Controls.Add(_stepEditorBar);
        _stepsCard.Controls.Add(_stepsHeader);
    }

    private void BuildReportArea()
    {
        _reportBox.Font = UiTheme.MonoFont;
        _reportHeader.Controls.Add(_reportSummary);
        _reportHeader.Controls.Add(_reportTitle);

        _reportCard.Controls.Add(_reportBox);
        _reportCard.Controls.Add(_reportHeader);
    }

    private void BuildControlApiCard()
    {
        _apiUrlBox.Font = UiTheme.MonoFont;
        _apiEnableCheck.CheckedChanged += OnApiEnableCheckedChanged;
        _copyUrlButton.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_apiUrlBox.Text))
            {
                Clipboard.SetText(_apiUrlBox.Text);
                SetStatus($"已复制本地 API 地址：{_apiUrlBox.Text}");
            }
        };

        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 32,
            WrapContents = false,
        };
        _apiEnableCheck.Margin = new Padding(0, 5, 14, 0);
        var portLbl = new Label { Text = "端口", AutoSize = true, Margin = new Padding(0, 6, 4, 0) };
        _apiPortInput.Margin = new Padding(0, 2, 12, 0);
        _apiUrlBox.Margin = new Padding(0, 2, 6, 0);
        _copyUrlButton.Margin = new Padding(0, 1, 12, 0);
        _apiStatusLabel.Margin = new Padding(0, 6, 0, 0);

        row1.Controls.AddRange([_apiEnableCheck, portLbl, _apiPortInput, _apiUrlBox, _copyUrlButton, _apiStatusLabel]);

        _apiEndpointsHint.Dock = DockStyle.Bottom;
        _apiCard.Controls.Add(_apiEndpointsHint);
        _apiCard.Controls.Add(row1);
        _apiHost.Controls.Add(_apiCard);
    }

    private void BuildLayout()
    {
        _split.Panel1.Padding = new Padding(8, 6, 8, 2);
        _split.Panel2.Padding = new Padding(8, 2, 8, 4);
        _split.Panel1.Controls.Add(_stepsCard);
        _split.Panel2.Controls.Add(_reportCard);

        _statusStrip.Items.Add(_statusLabel);

        Controls.Add(_split);
        Controls.Add(_apiHost);
        Controls.Add(_toolStrip);
        Controls.Add(_statusStrip);
    }

    private SimulatorSession? SelectedSession()
    {
        int idx = _sessionCombo.SelectedIndex;
        return idx >= 0 && idx < _sessions.Count ? _sessions[idx] : null;
    }

    private void LoadSampleScenario()
    {
        SimulatorSession? session = SelectedSession();
        string[] stationNos = session?.Host.Devices
            .SelectMany(static d => d.Stations)
            .Select(static s => s.StationNo)
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];

        string loadSt = stationNos.Length > 0 ? stationNos[0] : "1001";
        string manualSt = stationNos.Length > 2 ? stationNos[1] : (stationNos.Length > 1 ? stationNos[1] : "1004");
        string assertSt = stationNos.Length > 1 ? stationNos[^1] : "1017";

        _scenario = ScenarioDefinition.CreateSample(loadSt, manualSt, assertSt);
        _scenarioNameBox.Text = _scenario.Name;
        _lastReport = null;
        _exportReportButton.Enabled = false;
        _reportBox.Text = _scenario.Description;
        _reportSummary.Text = $"共 {_scenario.Steps.Count} 步（未执行）";
        RebuildStepsGrid();
        SetStatus("已填充内置示例剧本，可点击「运行剧本」或按需编辑步骤");
    }

    private void RebuildStepsGrid()
    {
        _stepsGrid.SuspendLayout();
        try
        {
            _stepsGrid.Rows.Clear();
            for (int i = 0; i < _scenario.Steps.Count; i++)
            {
                ScenarioStep step = _scenario.Steps[i];
                int rowIdx = _stepsGrid.Rows.Add();
                DataGridViewRow row = _stepsGrid.Rows[rowIdx];
                row.Cells[ColIndex].Value = (i + 1).ToString(CultureInfo.InvariantCulture);
                row.Cells[ColAtMs].Value = step.AtMs.HasValue ? $"T+{step.AtMs.Value}" : "顺序";
                row.Cells[ColAction].Value = step.Action;
                row.Cells[ColTarget].Value = string.IsNullOrWhiteSpace(step.StationNo)
                    ? (string.IsNullOrWhiteSpace(step.RuleName) ? "全局" : step.RuleName)
                    : step.StationNo;
                row.Cells[ColParams].Value = step.FormatParameterSummary();
                row.Cells[ColStatus].Value = "待运行";
                row.Cells[ColResult].Value = string.Empty;
            }
        }
        finally
        {
            _stepsGrid.ResumeLayout();
        }
    }

    private void OnAddStepClick(object? sender, EventArgs e)
    {
        string action = _actionCombo.SelectedItem?.ToString() ?? ScenarioAction.Load;
        int? atMs = int.TryParse(_atMsBox.Text.Trim(), out int parsedAt) && parsedAt >= 0 ? parsedAt : null;
        int? timeParam = int.TryParse(_timeoutOrDelayBox.Text.Trim(), out int parsedTime) && parsedTime >= 0 ? parsedTime : null;

        var step = new ScenarioStep
        {
            Action = action,
            AtMs = atMs,
            StationNo = NullIfEmpty(_stationBox.Text),
            Note = NullIfEmpty(_noteBox.Text),
        };

        switch (action)
        {
            case ScenarioAction.Load:
                step.Barcode = NullIfEmpty(_barcodeBox.Text);
                step.TaskCode = NullIfEmpty(_taskBox.Text);
                step.ToStationNo = NullIfEmpty(_toStationBox.Text);
                step.GoodsType = step.Barcode is not null || step.TaskCode is not null ? 1 : null;
                break;
            case ScenarioAction.Wait:
                step.DelayMs = timeParam ?? 1000;
                break;
            case ScenarioAction.FaultToggle:
                step.RuleName = NullIfEmpty(_barcodeBox.Text);
                break;
            case ScenarioAction.AssertStation:
                step.ExpectLoaded = true;
                step.ExpectBarcode = NullIfEmpty(_barcodeBox.Text);
                step.ExpectTaskCode = NullIfEmpty(_taskBox.Text);
                step.TimeoutMs = timeParam ?? 5000;
                break;
        }

        _scenario.Steps.Add(step);
        RebuildStepsGrid();
        SetStatus($"已添加第 {_scenario.Steps.Count} 步：{action}");
    }

    private void MoveSelectedStep(int delta)
    {
        if (_running || _stepsGrid.SelectedRows.Count == 0)
        {
            return;
        }

        int idx = _stepsGrid.SelectedRows[0].Index;
        int next = idx + delta;
        if (next < 0 || next >= _scenario.Steps.Count)
        {
            return;
        }

        (_scenario.Steps[idx], _scenario.Steps[next]) = (_scenario.Steps[next], _scenario.Steps[idx]);
        RebuildStepsGrid();
        _stepsGrid.Rows[next].Selected = true;
    }

    private void RemoveSelectedStep()
    {
        if (_running || _stepsGrid.SelectedRows.Count == 0)
        {
            return;
        }

        int idx = _stepsGrid.SelectedRows[0].Index;
        if (idx >= 0 && idx < _scenario.Steps.Count)
        {
            _scenario.Steps.RemoveAt(idx);
            RebuildStepsGrid();
        }
    }

    private void OnLoadJsonClick(object? sender, EventArgs e)
    {
        if (_running)
        {
            return;
        }

        using OpenFileDialog dialog = FileDialogs.Open("导入测试剧本 JSON", "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*");
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            _scenario = ScenarioDefinition.ParseJson(File.ReadAllText(dialog.FileName));
            _scenarioNameBox.Text = _scenario.Name;
            _lastReport = null;
            _exportReportButton.Enabled = false;
            RebuildStepsGrid();
            SetStatus($"已导入剧本：{Path.GetFileName(dialog.FileName)}（{_scenario.Steps.Count} 步）");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法解析剧本 JSON：{ex.Message}", "导入失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnSaveJsonClick(object? sender, EventArgs e)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出测试剧本 JSON",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = "scenario.json",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        File.WriteAllText(dialog.FileName, _scenario.ToJson());
        SetStatus($"已保存剧本：{dialog.FileName}");
    }

    private void OnExportReportClick(object? sender, EventArgs e)
    {
        if (_lastReport is null)
        {
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Title = "导出剧本执行报告",
            Filter = "JSON 报告 (*.json)|*.json|文本报告 (*.txt)|*.txt",
            FileName = "scenario-report.json",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string content = dialog.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? _lastReport.ToTextReport()
            : _lastReport.ToJson();
        File.WriteAllText(dialog.FileName, content);
        SetStatus($"已导出执行报告：{dialog.FileName}");
    }

    private async void OnRunScenarioClick(object? sender, EventArgs e)
    {
        if (_running)
        {
            return;
        }

        SimulatorSession? session = SelectedSession();
        if (session is null)
        {
            MessageBox.Show(this, "当前没有可用的模拟会话，请先在主窗口加载一份配置。", "无法运行剧本", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (_scenario.Steps.Count == 0)
        {
            MessageBox.Show(this, "剧本中还没有任何步骤，请先添加步骤或点击「示例剧本」。", "无法运行剧本", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _running = true;
        _lastReport = null;
        _exportReportButton.Enabled = false;
        RebuildStepsGrid();
        UpdateRunButtons();

        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        CancellationToken ct = _runCts.Token;

        _reportBox.Text = $"正在执行剧本「{_scenario.Name}」（目标会话：{session.DisplayName}）…{Environment.NewLine}";
        SetStatus($"正在运行剧本：{_scenario.Name} …");

        try
        {
            ScenarioRunReport report = await _runner.RunAsync(
                session.Host,
                _scenario,
                onStepStarting: (idx, _) => PostUi(() => MarkStepRunning(idx)),
                onStepCompleted: (idx, res) => PostUi(() => MarkStepCompleted(idx, res)),
                cancellationToken: ct).ConfigureAwait(true);

            _lastReport = report;
            _exportReportButton.Enabled = true;
            _reportBox.Text = report.ToTextReport();
            _reportSummary.Text = report.AllPassed
                ? $"全部通过 {report.PassedCount}/{report.TotalSteps}（{report.TotalElapsedMs} ms）"
                : $"通过 {report.PassedCount} · 失败 {report.FailedCount} · 中止 {report.CancelledCount}（{report.TotalElapsedMs} ms）";
            SetStatus(report.AllPassed
                ? $"剧本执行完成：全部通过（{report.TotalElapsedMs} ms）"
                : $"剧本执行结束：存在失败或中止（失败 {report.FailedCount}，中止 {report.CancelledCount}）");
        }
        finally
        {
            _running = false;
            UpdateRunButtons();
        }
    }

    private void MarkStepRunning(int index)
    {
        if (index < 0 || index >= _stepsGrid.Rows.Count)
        {
            return;
        }

        DataGridViewRow row = _stepsGrid.Rows[index];
        row.Cells[ColStatus].Value = "运行中…";
        UiTheme.Colors.Active.Apply(row.Cells[ColStatus].Style);
    }

    private void MarkStepCompleted(int index, ScenarioStepResult result)
    {
        if (index < 0 || index >= _stepsGrid.Rows.Count)
        {
            return;
        }

        DataGridViewRow row = _stepsGrid.Rows[index];
        row.Cells[ColStatus].Value = result.Outcome switch
        {
            ScenarioStepOutcome.Passed => "通过",
            ScenarioStepOutcome.Failed => "失败",
            ScenarioStepOutcome.Cancelled => "已中止",
            _ => "跳过",
        };
        row.Cells[ColResult].Value = $"{result.ElapsedMs} ms · {result.Message}";

        UiTheme.Tone tone = result.Outcome switch
        {
            ScenarioStepOutcome.Passed => UiTheme.Colors.Ready,
            ScenarioStepOutcome.Failed => UiTheme.Colors.Error,
            ScenarioStepOutcome.Cancelled => UiTheme.Colors.Warning,
            _ => new UiTheme.Tone(UiTheme.Colors.Panel, UiTheme.Colors.Muted),
        };
        tone.Apply(row.Cells[ColStatus].Style);
    }

    private async void OnApiEnableCheckedChanged(object? sender, EventArgs e)
    {
        if (_updatingApiControls)
        {
            return;
        }

        _apiEnableCheck.Enabled = false;
        try
        {
            if (_apiEnableCheck.Checked)
            {
                int port = (int)_apiPortInput.Value;
                _controlApi.Options.Port = port;
                _controlApi.Options.Enabled = true;
                await _controlApi.StartAsync(portOverride: port, forceStart: true).ConfigureAwait(true);
                SetStatus($"本地 HTTP 控制 API 已启动：{_controlApi.BaseUrl}（仅 127.0.0.1 回环）");
            }
            else
            {
                _controlApi.Options.Enabled = false;
                await _controlApi.StopAsync().ConfigureAwait(true);
                SetStatus("本地 HTTP 控制 API 已停止");
            }
        }
        catch (Exception ex)
        {
            _controlApi.Options.Enabled = false;
            MessageBox.Show(this, $"无法启动本地 HTTP 控制 API（端口 {(int)_apiPortInput.Value}）：{ex.Message}", "HTTP API 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus($"HTTP API 启动失败：{ex.Message}");
        }
        finally
        {
            _apiEnableCheck.Enabled = true;
            RefreshControlApiState();
        }
    }

    private void RefreshControlApiState()
    {
        _updatingApiControls = true;
        try
        {
            bool running = _controlApi.IsRunning;
            _apiEnableCheck.Checked = running;
            _apiPortInput.Enabled = !running;
            if (running && _controlApi.BoundPort >= (int)_apiPortInput.Minimum && _controlApi.BoundPort <= (int)_apiPortInput.Maximum)
            {
                _apiPortInput.Value = _controlApi.BoundPort;
            }

            _apiUrlBox.Text = running ? _controlApi.BaseUrl : $"http://127.0.0.1:{(int)_apiPortInput.Value}（未启动）";
            _copyUrlButton.Enabled = running;
            _apiStatusLabel.Text = running ? "● 监听中（仅回环）" : "● 已关闭（默认）";
            _apiStatusLabel.ForeColor = running ? UiTheme.Colors.Ready.Fore : UiTheme.Colors.Muted;
        }
        finally
        {
            _updatingApiControls = false;
        }
    }

    private void UpdateRunButtons()
    {
        bool hasSession = SelectedSession() is not null;
        _runButton.Enabled = !_running && hasSession;
        _stopButton.Enabled = _running;
        _sampleButton.Enabled = !_running;
        _loadJsonButton.Enabled = !_running;
        _addStepButton.Enabled = !_running;
        _moveUpButton.Enabled = !_running;
        _moveDownButton.Enabled = !_running;
        _removeStepButton.Enabled = !_running;
        _sessionCombo.Enabled = !_running;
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
        UiTheme.SectionTitle(_reportTitle);
        UiTheme.MutedLabel(_reportSummary);
        UiTheme.MutedLabel(_apiEndpointsHint);
        UiTheme.AccentButton(_addStepButton);

        _stepsHeader.BackColor = UiTheme.Colors.Header;
        _scenarioNameLabel.BackColor = UiTheme.Colors.Header;
        _reportHeader.BackColor = UiTheme.Colors.Header;
        _reportTitle.BackColor = UiTheme.Colors.Header;
        _reportSummary.BackColor = UiTheme.Colors.Header;
        _stepEditorBar.BackColor = UiTheme.Colors.Panel;

        RefreshControlApiState();
    }

    private void PostUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(action);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void SetStatus(string message) => _statusLabel.Text = message;

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
