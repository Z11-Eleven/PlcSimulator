using System.Globalization;
using System.Runtime.InteropServices;
using PlcSimulator.App.Shared;
using PlcSimulator.App.Shared.Help;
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
    private readonly ToolStripComboBox _sessionCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 260 };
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

    private readonly Panel _stepEditorBar = new() { Dock = DockStyle.Bottom, Height = 104, Padding = new Padding(8, 6, 8, 6) };
    private readonly ComboBox _actionCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
    private readonly TextBox _atMsBox = new() { Width = 72, PlaceholderText = "时刻(ms)" };
    private readonly TextBox _stationBox = new() { Width = 78, PlaceholderText = "如 1001" };
    private readonly TextBox _barcodeBox = new() { Width = 118, PlaceholderText = "如 PLT-001" };
    private readonly TextBox _taskBox = new() { Width = 76, PlaceholderText = "如 9001" };
    private readonly TextBox _toStationBox = new() { Width = 76, PlaceholderText = "如 1017" };
    private readonly TextBox _ruleNameBox = new() { Width = 116, PlaceholderText = "留空=全局" };
    private readonly ComboBox _faultModeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 96 };
    private readonly ComboBox _expectLoadedCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 68 };
    private readonly ComboBox _expectManualCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 68 };
    private readonly Label _timeParamLabel = new() { Text = "延时/超时：", AutoSize = true, Margin = new Padding(8, 6, 2, 0) };
    private readonly TextBox _timeoutOrDelayBox = new() { Width = 70, PlaceholderText = "ms" };
    private readonly TextBox _noteBox = new() { Width = 156, PlaceholderText = "备注（可选）" };
    private readonly Button _addStepButton = new() { Text = "添加步骤", Width = 84, Height = 26 };
    private readonly Button _cancelEditButton = new() { Text = "取消编辑", Width = 80, Height = 26, Visible = false };
    private readonly Label _editorHintLabel = new() { Text = "提示：双击上方步骤行可回填编辑并原地保存", AutoSize = true, Margin = new Padding(10, 6, 0, 0) };

    private readonly CardPanel _reportCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly Panel _reportHeader = new() { Dock = DockStyle.Top, Height = 30, Padding = new Padding(10, 5, 8, 4) };
    private readonly Label _reportTitle = new() { Text = "执行报告与实时输出", AutoSize = true, Dock = DockStyle.Left };
    private readonly Label _reportSummary = new() { AutoSize = true, Dock = DockStyle.Right };
    private readonly TextBox _reportBox = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        WordWrap = false,
        BorderStyle = BorderStyle.None,
    };

    private readonly Panel _apiHost = new() { Dock = DockStyle.Bottom, Height = 98, Padding = new Padding(8, 4, 8, 6) };
    private readonly CardPanel _apiCard = new() { Dock = DockStyle.Fill, Padding = new Padding(10, 6, 10, 6) };
    private readonly CheckBox _apiEnableCheck = new() { Text = "启用本地 HTTP 控制 API（仅 127.0.0.1 回环）", AutoSize = true };
    private readonly NumericUpDown _apiPortInput = new() { Minimum = 1024, Maximum = 65535, Value = ControlApiOptions.DefaultPort, Width = 78 };
    private readonly TextBox _apiUrlBox = new() { ReadOnly = true, Width = 220 };
    private readonly Button _copyUrlButton = new() { Text = "复制 URL", Width = 82, Height = 26, Enabled = false };
    private readonly Label _apiStatusLabel = new() { AutoSize = true };
    private readonly Label _apiSecurityHint = new()
    {
        Text = "安全提示：仅限受控本机调试环境开启，强制绑定 127.0.0.1（不对局域网开放）。",
        AutoSize = true,
    };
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
    private int? _editingStepIndex;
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
        UiIcons.ApplyAppIcon(this);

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

        if (UiTheme.ApplySafeSplit(_split, 280, 110, ratio: 0.72, applyRatio: !_splitInitialized))
        {
            _splitInitialized = true;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F1)
        {
            HelpCenter.Open(this, HelpTopic.ScenarioAndApi);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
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
        _sessionCombo.AutoSize = false;
        _sessionCombo.Width = UiTheme.Scale(260, this);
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
        _stepsGrid.CellDoubleClick += OnStepsGridCellDoubleClick;

        // 底部步骤编辑器（清晰标签 + 独立控件 + 按动作联动）
        foreach (string action in ScenarioAction.All)
        {
            _actionCombo.Items.Add(action);
        }

        _faultModeCombo.Items.AddRange(["翻转（默认）", "开启", "关闭"]);
        _expectLoadedCombo.Items.AddRange(["不限", "有货", "无货"]);
        _expectManualCombo.Items.AddRange(["不限", "手动", "自动"]);

        _actionCombo.SelectedIndex = 0;
        _faultModeCombo.SelectedIndex = 0;
        _expectLoadedCombo.SelectedIndex = 0;
        _expectManualCombo.SelectedIndex = 0;

        _actionCombo.SelectedIndexChanged += (_, _) => UpdateEditorFieldStates();
        _addStepButton.Click += OnAddOrSaveStepClick;
        _cancelEditButton.Click += (_, _) =>
        {
            CancelEditMode(clearInputs: true);
            SetStatus("已取消步骤编辑，切换回新增模式");
        };

        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 31,
            WrapContents = false,
            AutoScroll = true,
            Margin = Padding.Empty,
        };
        row1.Controls.AddRange(
        [
            EditorLabel("动作：", leftMargin: 0),
            _actionCombo,
            EditorLabel("时刻(ms)："),
            _atMsBox,
            EditorLabel("站台号："),
            _stationBox,
            EditorLabel("条码："),
            _barcodeBox,
            EditorLabel("任务号："),
            _taskBox,
            EditorLabel("目标站台："),
            _toStationBox,
        ]);

        var row2 = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 31,
            WrapContents = false,
            AutoScroll = true,
            Margin = Padding.Empty,
        };
        row2.Controls.AddRange(
        [
            EditorLabel("规则名：", leftMargin: 0),
            _ruleNameBox,
            EditorLabel("故障开关："),
            _faultModeCombo,
            EditorLabel("期望载货："),
            _expectLoadedCombo,
            EditorLabel("期望手自动："),
            _expectManualCombo,
            _timeParamLabel,
            _timeoutOrDelayBox,
        ]);

        var row3 = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 31,
            WrapContents = false,
            AutoScroll = true,
            Margin = Padding.Empty,
        };
        _addStepButton.Margin = new Padding(8, 1, 0, 0);
        _cancelEditButton.Margin = new Padding(6, 1, 0, 0);
        row3.Controls.AddRange(
        [
            EditorLabel("备注：", leftMargin: 0),
            _noteBox,
            _addStepButton,
            _cancelEditButton,
            _editorHintLabel,
        ]);

        // Dock.Top 按后加入的靠上排列
        _stepEditorBar.Controls.Add(row3);
        _stepEditorBar.Controls.Add(row2);
        _stepEditorBar.Controls.Add(row1);

        UpdateEditorFieldStates();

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
            if (string.IsNullOrWhiteSpace(_apiUrlBox.Text))
            {
                return;
            }

            try
            {
                Clipboard.SetText(_apiUrlBox.Text);
                SetStatus($"已复制本地 API 地址：{_apiUrlBox.Text}");
            }
            catch (ExternalException ex)
            {
                MessageBox.Show(this, $"剪贴板当前被其他程序占用，请稍后重试：{ex.Message}", "复制失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                SetStatus($"复制 API 地址失败：{ex.Message}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"无法复制 API 地址：{ex.Message}", "复制失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus($"复制 API 地址失败：{ex.Message}");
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

        var hintPanel = new Panel { Dock = DockStyle.Bottom, Height = 38 };
        _apiSecurityHint.Dock = DockStyle.Top;
        _apiSecurityHint.Height = 19;
        _apiEndpointsHint.Dock = DockStyle.Bottom;
        _apiEndpointsHint.Height = 19;
        hintPanel.Controls.Add(_apiSecurityHint);
        hintPanel.Controls.Add(_apiEndpointsHint);

        _apiCard.Controls.Add(hintPanel);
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
        CancelEditMode(clearInputs: false);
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

    private void OnStepsGridCellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (_running || e.RowIndex < 0 || e.RowIndex >= _scenario.Steps.Count)
        {
            return;
        }

        LoadStepIntoEditor(e.RowIndex, _scenario.Steps[e.RowIndex]);
    }

    private void LoadStepIntoEditor(int index, ScenarioStep step)
    {
        _editingStepIndex = index;
        int actionIdx = _actionCombo.Items.IndexOf(step.Action);
        _actionCombo.SelectedIndex = actionIdx >= 0 ? actionIdx : 0;

        _atMsBox.Text = step.AtMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        _stationBox.Text = step.StationNo ?? string.Empty;
        _noteBox.Text = step.Note ?? string.Empty;

        _barcodeBox.Text = string.Equals(step.Action, ScenarioAction.AssertStation, StringComparison.OrdinalIgnoreCase)
            ? (step.ExpectBarcode ?? string.Empty)
            : (step.Barcode ?? string.Empty);
        _taskBox.Text = string.Equals(step.Action, ScenarioAction.AssertStation, StringComparison.OrdinalIgnoreCase)
            ? (step.ExpectTaskCode ?? string.Empty)
            : (step.TaskCode ?? string.Empty);
        _toStationBox.Text = step.ToStationNo ?? string.Empty;
        _ruleNameBox.Text = step.RuleName ?? string.Empty;

        _faultModeCombo.SelectedIndex = step.Enabled switch
        {
            true => 1,
            false => 2,
            null => 0,
        };
        _expectLoadedCombo.SelectedIndex = step.ExpectLoaded switch
        {
            true => 1,
            false => 2,
            null => 0,
        };
        _expectManualCombo.SelectedIndex = step.ExpectManual switch
        {
            true => 1,
            false => 2,
            null => 0,
        };

        _timeoutOrDelayBox.Text = string.Equals(step.Action, ScenarioAction.Wait, StringComparison.OrdinalIgnoreCase)
            ? (step.DelayMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
            : string.Equals(step.Action, ScenarioAction.AssertStation, StringComparison.OrdinalIgnoreCase)
                ? (step.TimeoutMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
                : string.Empty;

        UpdateEditorFieldStates();
        _addStepButton.Text = "保存修改";
        _cancelEditButton.Visible = true;
        _editorHintLabel.Text = $"正在编辑第 {index + 1} 步（点击「保存修改」原地更新）";
        SetStatus($"已加载第 {index + 1} 步到编辑区：{step.Action}");
    }

    private void CancelEditMode(bool clearInputs)
    {
        _editingStepIndex = null;
        _addStepButton.Text = "添加步骤";
        _cancelEditButton.Visible = false;
        _editorHintLabel.Text = "提示：双击上方步骤行可回填编辑并原地保存";

        if (clearInputs)
        {
            _atMsBox.Clear();
            _stationBox.Clear();
            _barcodeBox.Clear();
            _taskBox.Clear();
            _toStationBox.Clear();
            _ruleNameBox.Clear();
            _timeoutOrDelayBox.Clear();
            _noteBox.Clear();
            _faultModeCombo.SelectedIndex = 0;
            _expectLoadedCombo.SelectedIndex = 0;
            _expectManualCombo.SelectedIndex = 0;
        }
    }

    private void UpdateEditorFieldStates()
    {
        string action = _actionCombo.SelectedItem?.ToString() ?? ScenarioAction.Load;
        bool isLoad = string.Equals(action, ScenarioAction.Load, StringComparison.OrdinalIgnoreCase);
        bool isWait = string.Equals(action, ScenarioAction.Wait, StringComparison.OrdinalIgnoreCase);
        bool isFault = string.Equals(action, ScenarioAction.FaultToggle, StringComparison.OrdinalIgnoreCase);
        bool isAssert = string.Equals(action, ScenarioAction.AssertStation, StringComparison.OrdinalIgnoreCase);
        bool usesStation = !isWait && !isFault;

        _stationBox.Enabled = usesStation;
        _barcodeBox.Enabled = isLoad || isAssert;
        _taskBox.Enabled = isLoad || isAssert;
        _toStationBox.Enabled = isLoad;
        _ruleNameBox.Enabled = isFault;
        _faultModeCombo.Enabled = isFault;
        _expectLoadedCombo.Enabled = isAssert;
        _expectManualCombo.Enabled = isAssert;
        _timeoutOrDelayBox.Enabled = isWait || isAssert;
        _timeParamLabel.Text = isWait ? "等待(ms)：" : (isAssert ? "超时(ms)：" : "延时/超时：");
        _timeoutOrDelayBox.PlaceholderText = isWait ? "默认 1000" : (isAssert ? "默认 5000" : "—");
    }

    private void OnAddOrSaveStepClick(object? sender, EventArgs e)
    {
        string action = _actionCombo.SelectedItem?.ToString() ?? ScenarioAction.Load;

        if (!TryParseOptionalNonNegativeInt(_atMsBox.Text, "时刻(ms)", out int? atMs, out string atError))
        {
            MessageBox.Show(this, atError, "输入无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _atMsBox.Focus();
            return;
        }

        int? timeParam = null;
        if (_timeoutOrDelayBox.Enabled)
        {
            string timeLabel = string.Equals(action, ScenarioAction.Wait, StringComparison.OrdinalIgnoreCase)
                ? "等待(ms)"
                : "超时(ms)";
            if (!TryParseOptionalNonNegativeInt(_timeoutOrDelayBox.Text, timeLabel, out timeParam, out string timeError))
            {
                MessageBox.Show(this, timeError, "输入无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _timeoutOrDelayBox.Focus();
                return;
            }
        }

        bool isEditing = _editingStepIndex is int editIdx && editIdx >= 0 && editIdx < _scenario.Steps.Count;
        ScenarioStep? existing = isEditing ? _scenario.Steps[_editingStepIndex!.Value] : null;

        var step = new ScenarioStep
        {
            Action = action,
            AtMs = atMs,
            DeviceId = existing?.DeviceId,
            Note = NullIfEmpty(_noteBox.Text),
        };

        switch (action)
        {
            case ScenarioAction.Load:
                step.StationNo = NullIfEmpty(_stationBox.Text);
                step.Barcode = NullIfEmpty(_barcodeBox.Text);
                step.TaskCode = NullIfEmpty(_taskBox.Text);
                step.ToStationNo = NullIfEmpty(_toStationBox.Text);
                step.GoodsType = existing?.GoodsType ?? (step.Barcode is not null || step.TaskCode is not null ? 1 : null);
                break;
            case ScenarioAction.Clear:
            case ScenarioAction.Manual:
            case ScenarioAction.Auto:
            case ScenarioAction.Reset:
                step.StationNo = NullIfEmpty(_stationBox.Text);
                break;
            case ScenarioAction.Wait:
                step.DelayMs = timeParam ?? 1000;
                break;
            case ScenarioAction.FaultToggle:
                step.RuleName = NullIfEmpty(_ruleNameBox.Text);
                step.Enabled = _faultModeCombo.SelectedIndex switch
                {
                    1 => true,
                    2 => false,
                    _ => null,
                };
                break;
            case ScenarioAction.AssertStation:
                step.StationNo = NullIfEmpty(_stationBox.Text);
                step.ExpectLoaded = _expectLoadedCombo.SelectedIndex switch
                {
                    1 => true,
                    2 => false,
                    _ => null,
                };
                step.ExpectManual = _expectManualCombo.SelectedIndex switch
                {
                    1 => true,
                    2 => false,
                    _ => null,
                };
                step.ExpectState = existing?.ExpectState;
                step.ExpectBarcode = NullIfEmpty(_barcodeBox.Text);
                step.ExpectTaskCode = NullIfEmpty(_taskBox.Text);
                step.TimeoutMs = timeParam ?? 5000;
                break;
        }

        if (isEditing)
        {
            int idx = _editingStepIndex!.Value;
            _scenario.Steps[idx] = step;
            CancelEditMode(clearInputs: false);
            RebuildStepsGrid();
            if (idx >= 0 && idx < _stepsGrid.Rows.Count)
            {
                _stepsGrid.Rows[idx].Selected = true;
            }
            SetStatus($"已更新第 {idx + 1} 步：{action}");
        }
        else
        {
            _scenario.Steps.Add(step);
            RebuildStepsGrid();
            SetStatus($"已添加第 {_scenario.Steps.Count} 步：{action}");
        }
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
        if (_editingStepIndex == idx)
        {
            _editingStepIndex = next;
            _editorHintLabel.Text = $"正在编辑第 {next + 1} 步（点击「保存修改」原地更新）";
        }
        else if (_editingStepIndex == next)
        {
            _editingStepIndex = idx;
            _editorHintLabel.Text = $"正在编辑第 {idx + 1} 步（点击「保存修改」原地更新）";
        }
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
            if (_editingStepIndex == idx)
            {
                CancelEditMode(clearInputs: false);
            }
            else if (_editingStepIndex is int editIdx && editIdx > idx)
            {
                _editingStepIndex = editIdx - 1;
                _editorHintLabel.Text = $"正在编辑第 {editIdx} 步（点击「保存修改」原地更新）";
            }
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
            CancelEditMode(clearInputs: false);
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

        try
        {
            File.WriteAllText(dialog.FileName, _scenario.ToJson());
            SetStatus($"已保存剧本：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法保存剧本 JSON：{ex.Message}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus($"保存剧本失败：{ex.Message}");
        }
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

        try
        {
            string content = dialog.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                ? _lastReport.ToTextReport()
                : _lastReport.ToJson();
            File.WriteAllText(dialog.FileName, content);
            SetStatus($"已导出执行报告：{dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法导出执行报告：{ex.Message}", "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus($"导出报告失败：{ex.Message}");
        }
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
        CancelEditMode(clearInputs: false);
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
        _cancelEditButton.Enabled = !_running;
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
        UiTheme.MutedLabel(_editorHintLabel);
        UiTheme.MutedLabel(_apiEndpointsHint);
        _apiSecurityHint.ForeColor = UiTheme.Colors.Warning.Fore;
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

    private static Label EditorLabel(string text, int leftMargin = 8) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(leftMargin, 6, 2, 0),
    };

    private static bool TryParseOptionalNonNegativeInt(string raw, string fieldName, out int? value, out string error)
    {
        value = null;
        error = string.Empty;
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
        {
            error = $"「{fieldName}」必须为大于或等于 0 的整数（或留空）。";
            return false;
        }

        value = parsed;
        return true;
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
