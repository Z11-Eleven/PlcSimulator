using System.Globalization;
using System.Text;
using System.Text.Json;
using PlcSimulator.Core.ByteOrder;
using PlcSimulator.Core.Configuration;
using PlcSimulator.Core.Protocols;

using PlcSimulator.App.Shared.Help;

namespace PlcSimulator.App.Shared.Protocols;

/// <summary>
/// 协议模板管理与可视化编辑窗口：支持浏览内置预设、搜索筛选、新建/复制自定义协议、配置字节/位映射与语义码表、
/// 实时校验字节冲突与 16 字节网格联动预览，并保存到协议库或导入导出 JSON。
/// </summary>
public sealed class ProtocolManagerForm : Form
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _libraryDirectory;
    private readonly SimulatorConfig _libraryLookupConfig;
    private readonly List<ProtocolDefinition> _allProtocols = [];

    private readonly Label _libraryTitleLabel = new() { Text = "协议库", AutoSize = true };
    private readonly Label _libraryCountLabel = new() { AutoSize = true };
    private readonly TextBox _protocolSearchBox = new() { Dock = DockStyle.Fill, PlaceholderText = "搜索协议名、说明或设备类型…" };
    private readonly ListBox _protocolList = new() { Dock = DockStyle.Fill, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 42 };
    private readonly Button _newButton = new() { Text = "新建", Height = 30 };
    private readonly Button _cloneButton = new() { Text = "复制", Height = 30 };
    private readonly Button _importButton = new() { Text = "导入…", Height = 30 };
    private readonly Button _exportButton = new() { Text = "导出…", Height = 30 };
    private readonly Button _deleteButton = new() { Text = "删除", Height = 30 };

    private readonly Panel _readOnlyBanner = new() { Dock = DockStyle.Top, Height = 38, Visible = false, Padding = new Padding(12, 4, 12, 4) };
    private readonly Label _readOnlyBannerLabel = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        Text = "内置预设只读，无法直接修改；可一键复制为自定义协议后编辑。",
    };
    private readonly Button _bannerCloneButton = new() { Text = "复制为自定义", Dock = DockStyle.Right, Width = 112 };

    private readonly CardPanel _metadataCard = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 10, 12, 10), Margin = new Padding(0, 0, 0, 8) };
    private readonly TextBox _nameBox = new();
    private readonly TextBox _displayNameBox = new();
    private readonly ComboBox _deviceKindBox = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _descriptionBox = new();

    private readonly CardPanel _areaBarCard = new() { Dock = DockStyle.Top, AutoSize = true, UseSurfaceBackground = false, Padding = new Padding(10, 6, 10, 6), Margin = new Padding(0, 0, 0, 8) };
    private readonly ComboBox _areaSelector = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 115 };
    private readonly NumericUpDown _minBytesInput = new() { Minimum = 0, Maximum = 4096, Width = 74 };
    private readonly NumericUpDown _payloadOffsetInput = new() { Minimum = 0, Maximum = 512, Width = 70 };
    private readonly CheckBox _sharedWithReadBox = new() { Text = "与读区共用同一片字节", AutoSize = true, Margin = new Padding(10, 5, 6, 0) };
    private readonly Label _triggerModeLabel = new() { Text = "触发模式", AutoSize = true };
    private readonly ComboBox _triggerModeBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 124 };
    private readonly Label _triggerFieldLabel = new() { Text = "触发字段", AutoSize = true };
    private readonly TextBox _triggerFieldBox = new() { Width = 115 };

    private readonly ThemedTabControl _editorTabs = new() { Dock = DockStyle.Fill };
    private readonly BufferedDataGridView _fieldsGrid = new() { Dock = DockStyle.Fill };
    private readonly Button _addFieldButton = new() { Text = "+ 新增字段", Width = 96, Height = 28 };
    private readonly Button _removeFieldButton = new() { Text = "删除字段", Width = 84, Height = 28 };
    private readonly Button _moveUpButton = new() { Text = "↑ 上移", Width = 72, Height = 28 };
    private readonly Button _moveDownButton = new() { Text = "↓ 下移", Width = 72, Height = 28 };
    private readonly Label _fieldsHintLabel = new()
    {
        Text = "选中字段后切换「字节布局预览」可同步高亮；双击网格字节可快速定位编辑。",
        AutoSize = true,
        Margin = new Padding(12, 6, 0, 0),
    };

    private readonly Panel _semanticsScrollPanel = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly List<Label> _semanticSectionHeaders = [];
    private readonly Dictionary<string, TextBox> _conveyorSemanticBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBox> _srmSemanticBoxes = new(StringComparer.OrdinalIgnoreCase);

    private readonly ComboBox _previewPolicyBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 185 };
    private readonly Label _previewHintLabel = new()
    {
        Text = "7..0 表示有效 Bit；虚线为只读视图；红色为冲突；单击高亮字段、双击跳转编辑。",
        AutoSize = true,
        Margin = new Padding(12, 6, 0, 0),
    };
    private readonly ByteLayoutGridControl _layoutGrid = new() { Dock = DockStyle.Fill };

    private readonly ListBox _diagnosticsList = new() { Dock = DockStyle.Fill, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 24 };
    private readonly Label _validationSummaryLabel = new() { AutoSize = true };
    private readonly Button _saveButton = new() { Text = "保存到协议库 (Ctrl+S)", Width = 156, Height = 32 };
    private readonly Button _closeButton = new() { Text = "关闭", Width = 86, Height = 32 };

    private ProtocolDefinition? _current;
    private string _currentArea = "read";
    private bool _suppressEvents;
    private ValidationVisualState _validationState = ValidationVisualState.None;

    private enum ValidationVisualState { None, Valid, Warning, Error }

    public ProtocolManagerForm(string? libraryDirectory = null)
    {
        _libraryDirectory = string.IsNullOrWhiteSpace(libraryDirectory)
            ? ProtocolCatalog.GetDefaultLibraryDirectory()
            : Path.GetFullPath(libraryDirectory);
        _libraryLookupConfig = new SimulatorConfig { ProtocolDirectory = _libraryDirectory };

        Text = $"协议管理 — {_libraryDirectory}";
        Width = 1280;
        Height = 840;
        MinimumSize = new Size(1040, 680);
        StartPosition = FormStartPosition.CenterParent;
        Font = UiTheme.UiFont;
        KeyPreview = true;
        UiIcons.ApplyAppIcon(this);

        BuildLayout();
        ApplyTheme();
        UiTheme.Changed += OnThemeChanged;
        LoadProtocolList();
    }

    /// <summary>打开期间是否保存、导入或删除过自定义协议。</summary>
    public bool HasChanges { get; private set; }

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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Control && e.KeyCode == Keys.S && _saveButton.Enabled)
        {
            e.SuppressKeyPress = true;
            OnSaveClick(this, EventArgs.Empty);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F1)
        {
            HelpCenter.Open(this, _editorTabs.SelectedTab?.Tag is HelpTopic topic ? topic : HelpTopic.ProtocolFields);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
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
        UiTheme.SectionTitle(_libraryTitleLabel);
        UiTheme.MutedLabel(_libraryCountLabel);
        UiTheme.MutedLabel(_fieldsHintLabel);
        UiTheme.MutedLabel(_previewHintLabel);
        UiTheme.Banner(_readOnlyBanner, _readOnlyBannerLabel);
        UiTheme.AccentButton(_bannerCloneButton);
        UiTheme.AccentButton(_saveButton);
        UiTheme.DangerButton(_deleteButton);

        foreach (Label header in _semanticSectionHeaders)
        {
            UiTheme.SectionTitle(header);
        }

        _validationSummaryLabel.Font = UiTheme.UiFontBold;
        ApplyValidationSummaryColor();
        _layoutGrid.ApplyTheme();
        _protocolList.Invalidate();
        _diagnosticsList.Invalidate();
    }

    private void BuildLayout()
    {
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel1,
        };

        bool splitInitialized = false;
        split.Layout += (_, _) =>
        {
            if (UiTheme.ApplySafeSplit(split, 240, 260, ratio: 0.25, applyRatio: !splitInitialized))
            {
                splitInitialized = true;
            }
        };

        BuildLeftPanel(split.Panel1);
        BuildRightPanel(split.Panel2);
        Controls.Add(split);
    }

    private void BuildLeftPanel(SplitterPanel panel)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headerRow = new Panel { Dock = DockStyle.Fill, Height = 24, Margin = new Padding(0, 0, 0, 6) };
        _libraryTitleLabel.Dock = DockStyle.Left;
        _libraryCountLabel.Dock = DockStyle.Right;
        _libraryCountLabel.TextAlign = ContentAlignment.MiddleRight;
        headerRow.Controls.Add(_libraryTitleLabel);
        headerRow.Controls.Add(_libraryCountLabel);
        root.Controls.Add(headerRow, 0, 0);

        _protocolSearchBox.Margin = new Padding(0, 0, 0, 8);
        _protocolSearchBox.TextChanged += (_, _) => RebuildFilteredProtocolList(_current?.Name);
        _protocolSearchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _protocolSearchBox.TextLength > 0)
            {
                _protocolSearchBox.Clear();
                e.SuppressKeyPress = true;
            }
        };
        root.Controls.Add(_protocolSearchBox, 0, 1);

        _protocolList.SelectedIndexChanged += OnSelectedProtocolChanged;
        _protocolList.DrawItem += OnDrawProtocolListItem;
        root.Controls.Add(_protocolList, 0, 2);

        var buttonGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 3,
            RowCount = 2,
            Margin = new Padding(0, 8, 0, 0),
        };
        buttonGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        buttonGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        buttonGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));

        foreach (Button btn in new[] { _newButton, _cloneButton, _deleteButton, _importButton, _exportButton })
        {
            btn.Dock = DockStyle.Fill;
            btn.Margin = new Padding(3);
        }

        _newButton.Click += OnNewClick;
        _cloneButton.Click += OnCloneClick;
        _importButton.Click += OnImportClick;
        _exportButton.Click += OnExportClick;
        _deleteButton.Click += OnDeleteClick;

        buttonGrid.Controls.Add(_newButton, 0, 0);
        buttonGrid.Controls.Add(_cloneButton, 1, 0);
        buttonGrid.Controls.Add(_deleteButton, 2, 0);
        buttonGrid.Controls.Add(_importButton, 0, 1);
        buttonGrid.Controls.Add(_exportButton, 1, 1);
        buttonGrid.SetColumnSpan(_exportButton, 2);
        root.Controls.Add(buttonGrid, 0, 3);

        panel.Controls.Add(root);
    }

    private void BuildRightPanel(SplitterPanel panel)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(10),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 148));

        _bannerCloneButton.Click += OnCloneClick;
        _readOnlyBanner.Margin = new Padding(0, 0, 0, 8);
        _readOnlyBanner.Controls.Add(_readOnlyBannerLabel);
        _readOnlyBanner.Controls.Add(_bannerCloneButton);

        root.Controls.Add(_readOnlyBanner, 0, 0);
        root.Controls.Add(BuildMetadataPanel(), 0, 1);
        root.Controls.Add(BuildAreaBar(), 0, 2);
        root.Controls.Add(BuildEditorTabs(), 0, 3);
        root.Controls.Add(BuildBottomDiagnosticsPanel(), 0, 4);

        panel.Controls.Add(root);
    }

    private Control BuildMetadataPanel()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 6,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));

        _deviceKindBox.Items.AddRange([ProtocolDeviceKind.Conveyor, ProtocolDeviceKind.Srm, ProtocolDeviceKind.Custom]);
        _nameBox.Dock = DockStyle.Fill;
        _displayNameBox.Dock = DockStyle.Fill;
        _deviceKindBox.Dock = DockStyle.Fill;
        _descriptionBox.Dock = DockStyle.Fill;
        _nameBox.Margin = new Padding(4, 3, 10, 4);
        _displayNameBox.Margin = new Padding(4, 3, 10, 4);
        _deviceKindBox.Margin = new Padding(4, 3, 0, 4);
        _descriptionBox.Margin = new Padding(4, 3, 0, 0);

        _nameBox.TextChanged += OnMetadataChanged;
        _displayNameBox.TextChanged += OnMetadataChanged;
        _descriptionBox.TextChanged += OnMetadataChanged;
        _deviceKindBox.SelectedIndexChanged += OnDeviceKindChanged;

        table.Controls.Add(MakeCaption("协议名"), 0, 0);
        table.Controls.Add(_nameBox, 1, 0);
        table.Controls.Add(MakeCaption("显示名"), 2, 0);
        table.Controls.Add(_displayNameBox, 3, 0);
        table.Controls.Add(MakeCaption("设备类型"), 4, 0);
        table.Controls.Add(_deviceKindBox, 5, 0);

        table.Controls.Add(MakeCaption("说明"), 0, 1);
        table.Controls.Add(_descriptionBox, 1, 1);
        table.SetColumnSpan(_descriptionBox, 5);

        _metadataCard.Controls.Add(table);
        return _metadataCard;
    }

    private Control BuildAreaBar()
    {
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
        };

        _areaSelector.SelectedIndexChanged += OnAreaSelected;
        _minBytesInput.ValueChanged += OnAreaConfigChanged;
        _payloadOffsetInput.ValueChanged += OnAreaConfigChanged;
        _sharedWithReadBox.CheckedChanged += OnAreaConfigChanged;
        _triggerModeBox.Items.AddRange([CommandTriggerMode.FullPayload, CommandTriggerMode.OnFieldWrite]);
        _triggerModeBox.SelectedIndexChanged += OnAreaConfigChanged;
        _triggerFieldBox.TextChanged += OnAreaConfigChanged;

        flow.Controls.Add(MakeCaption("逻辑区"));
        flow.Controls.Add(_areaSelector);
        flow.Controls.Add(MakeCaption("最小字节"));
        flow.Controls.Add(_minBytesInput);
        flow.Controls.Add(MakeCaption("前导偏移"));
        flow.Controls.Add(_payloadOffsetInput);
        flow.Controls.Add(_sharedWithReadBox);
        flow.Controls.Add(_triggerModeLabel);
        flow.Controls.Add(_triggerModeBox);
        flow.Controls.Add(_triggerFieldLabel);
        flow.Controls.Add(_triggerFieldBox);

        _areaBarCard.Controls.Add(flow);
        return _areaBarCard;
    }

    private Control BuildEditorTabs()
    {
        var fieldsTab = new TabPage("字段映射") { Padding = new Padding(4), Tag = HelpTopic.ProtocolFields };
        fieldsTab.Controls.Add(BuildFieldsTabContent());

        var semanticsTab = new TabPage("语义与码值") { Padding = new Padding(4), Tag = HelpTopic.ProtocolSemantics };
        semanticsTab.Controls.Add(_semanticsScrollPanel);

        var previewTab = new TabPage("字节布局预览") { Padding = new Padding(4), Tag = HelpTopic.ProtocolLayout };
        previewTab.Controls.Add(BuildPreviewTabContent());

        _editorTabs.TabPages.AddRange([fieldsTab, semanticsTab, previewTab]);
        _editorTabs.SelectedIndexChanged += (_, _) =>
        {
            if (_editorTabs.SelectedIndex == 2)
            {
                RefreshBytePreview();
            }
        };
        return _editorTabs;
    }

    private Control BuildFieldsTabContent()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
        };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(4, 4, 4, 6) };
        _addFieldButton.Click += OnAddFieldClick;
        _removeFieldButton.Click += OnRemoveFieldClick;
        _moveUpButton.Click += (_, _) => MoveSelectedField(-1);
        _moveDownButton.Click += (_, _) => MoveSelectedField(1);
        bar.Controls.AddRange([_addFieldButton, _removeFieldButton, _moveUpButton, _moveDownButton, _fieldsHintLabel]);

        ConfigureFieldsGrid();
        panel.Controls.Add(bar, 0, 0);
        panel.Controls.Add(_fieldsGrid, 0, 1);
        return panel;
    }

    private void ConfigureFieldsGrid()
    {
        _fieldsGrid.AllowUserToAddRows = false;
        _fieldsGrid.AllowUserToDeleteRows = false;
        _fieldsGrid.AutoGenerateColumns = false;
        _fieldsGrid.MultiSelect = false;
        _fieldsGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _fieldsGrid.EditMode = DataGridViewEditMode.EditOnEnter;

        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "字段名", Width = 120 });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "DisplayName", HeaderText = "中文说明", Width = 120 });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "ByteOffset", HeaderText = "ByteOffset", Width = 84 });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "ByteIndices", HeaderText = "离散字节(如 5,4)", Width = 120 });
        _fieldsGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "DataType",
            HeaderText = "数据类型",
            Width = 88,
            DataSource = Enum.GetValues<FieldKind>(),
        });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Length", HeaderText = "长度", Width = 58 });
        _fieldsGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "BitContainer",
            HeaderText = "位容器",
            Width = 80,
            DataSource = Enum.GetValues<BitContainerKind>(),
        });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "BitIndex", HeaderText = "BitIndex", Width = 72 });
        _fieldsGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "ByteOrder",
            HeaderText = "字节序",
            Width = 104,
            DataSource = Enum.GetValues<FieldByteOrder>(),
        });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "TrueValue", HeaderText = "TrueValue", Width = 78 });
        _fieldsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "FalseValue", HeaderText = "FalseValue", Width = 78 });
        _fieldsGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "IsViewOnly", HeaderText = "只读视图", Width = 72 });

        _fieldsGrid.CellValueChanged += OnFieldCellValueChanged;
        _fieldsGrid.SelectionChanged += OnFieldSelectionChanged;
        _fieldsGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_fieldsGrid.IsCurrentCellDirty && _fieldsGrid.CurrentCell is DataGridViewComboBoxCell or DataGridViewCheckBoxCell)
            {
                _fieldsGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
        _fieldsGrid.DataError += (_, e) => e.ThrowException = false;
    }

    private Control BuildPreviewTabContent()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
        };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(6, 5, 6, 6) };
        _previewPolicyBox.Items.AddRange(["Identity (不改字节序)", "PairReverse (低字两两互换)"]);
        _previewPolicyBox.SelectedIndex = 0;
        _previewPolicyBox.SelectedIndexChanged += (_, _) => RefreshBytePreview();

        bar.Controls.Add(MakeCaption("设备字节序预览策略"));
        bar.Controls.Add(_previewPolicyBox);
        bar.Controls.Add(_previewHintLabel);

        _layoutGrid.FieldActivated += (_, fieldName) => JumpToField(fieldName);

        panel.Controls.Add(bar, 0, 0);
        panel.Controls.Add(_layoutGrid, 0, 1);
        return panel;
    }

    private Control BuildBottomDiagnosticsPanel()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(0, 6, 0, 0),
        };
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _validationSummaryLabel.Margin = new Padding(0, 0, 0, 4);
        _diagnosticsList.DrawItem += OnDrawDiagnosticItem;

        table.Controls.Add(_validationSummaryLabel, 0, 0);
        table.Controls.Add(_diagnosticsList, 0, 1);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(0, 8, 0, 0),
        };
        _saveButton.Click += OnSaveClick;
        _closeButton.Click += (_, _) => Close();
        actions.Controls.Add(_closeButton);
        actions.Controls.Add(_saveButton);
        table.Controls.Add(actions, 0, 2);

        return table;
    }

    private void OnDrawProtocolListItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _protocolList.Items.Count)
        {
            return;
        }

        UiTheme.Palette palette = UiTheme.Colors;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Color back = selected ? palette.Selection : palette.Surface;
        using var backBrush = new SolidBrush(back);
        using var linePen = new Pen(palette.Line);
        e.Graphics.FillRectangle(backBrush, e.Bounds);
        e.Graphics.DrawLine(linePen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);

        if (_protocolList.Items[e.Index] is not ProtocolListEntry entry)
        {
            return;
        }

        ProtocolDefinition p = entry.Protocol;
        string kindText = p.DeviceKind switch
        {
            ProtocolDeviceKind.Conveyor => "输送机",
            ProtocolDeviceKind.Srm => "堆垛机",
            _ => "通用",
        };

        Rectangle badgeSlot = new(e.Bounds.Right - 66, e.Bounds.Top + 4, 60, e.Bounds.Height - 8);
        UiTheme.Tone badgeTone = p.IsBuiltIn ? palette.Active : palette.Ready;
        UiTheme.DrawPillBadge(e.Graphics, badgeSlot, p.IsBuiltIn ? "内置" : "自定义", UiTheme.SmallFont, badgeTone.Back, badgeTone.Fore, HorizontalAlignment.Center);

        int textWidth = Math.Max(40, e.Bounds.Width - 76);
        Rectangle titleRect = new(e.Bounds.X + 10, e.Bounds.Y + 4, textWidth, 18);
        Rectangle subRect = new(e.Bounds.X + 10, e.Bounds.Y + 22, textWidth, 16);

        TextRenderer.DrawText(e.Graphics, p.Name, UiTheme.UiFontBold, titleRect, palette.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        string subtitle = string.IsNullOrWhiteSpace(p.DisplayName) || string.Equals(p.DisplayName, p.Name, StringComparison.OrdinalIgnoreCase)
            ? kindText
            : $"{kindText} · {p.DisplayName}";
        TextRenderer.DrawText(e.Graphics, subtitle, UiTheme.SmallFont, subRect, palette.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void OnDrawDiagnosticItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _diagnosticsList.Items.Count)
        {
            return;
        }

        UiTheme.Palette palette = UiTheme.Colors;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Color back = selected ? palette.Selection : palette.Surface;
        using var brush = new SolidBrush(back);
        e.Graphics.FillRectangle(brush, e.Bounds);

        string text = _diagnosticsList.Items[e.Index]?.ToString() ?? string.Empty;
        Color fore = text.StartsWith("[错误]", StringComparison.Ordinal)
            ? palette.Error.Fore
            : (text.StartsWith("[警告]", StringComparison.Ordinal) ? palette.Warning.Fore : palette.Text);

        Rectangle rect = new(e.Bounds.X + 8, e.Bounds.Y, Math.Max(1, e.Bounds.Width - 16), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, text, Font, rect, fore,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void LoadProtocolList(string? selectName = null)
    {
        List<string> loadErrors = [];
        IReadOnlyList<ProtocolDefinition> all = ProtocolCatalog.ListAll(config: _libraryLookupConfig, loadErrors: loadErrors);
        _allProtocols.Clear();
        _allProtocols.AddRange(all);

        RebuildFilteredProtocolList(selectName);

        if (loadErrors.Count > 0)
        {
            MessageBox.Show(this, string.Join("\n", loadErrors), "部分协议文件加载失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void RebuildFilteredProtocolList(string? selectName = null)
    {
        string query = _protocolSearchBox.Text.Trim();
        List<ProtocolDefinition> filtered = query.Length == 0
            ? _allProtocols
            : _allProtocols.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.DeviceKind.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        _suppressEvents = true;
        _protocolList.Items.Clear();
        int targetIndex = -1;
        for (int i = 0; i < filtered.Count; i++)
        {
            ProtocolDefinition p = filtered[i];
            _protocolList.Items.Add(new ProtocolListEntry(p));
            if (selectName is not null && p.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase))
            {
                targetIndex = i;
            }
        }
        _suppressEvents = false;

        _libraryCountLabel.Text = query.Length == 0
            ? $"共 {_allProtocols.Count} 个"
            : $"{filtered.Count} / {_allProtocols.Count}";

        if (_protocolList.Items.Count > 0)
        {
            _protocolList.SelectedIndex = targetIndex >= 0 ? targetIndex : 0;
        }
        else
        {
            BindProtocol(null);
        }
    }

    private void OnSelectedProtocolChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents)
        {
            return;
        }

        if (_protocolList.SelectedItem is ProtocolListEntry entry)
        {
            ProtocolDefinition editable = entry.Protocol.IsBuiltIn ? entry.Protocol : entry.Protocol.Clone();
            if (!entry.Protocol.IsBuiltIn)
            {
                editable.SourcePath = entry.Protocol.SourcePath;
            }

            BindProtocol(editable);
        }
    }

    private void BindProtocol(ProtocolDefinition? protocol)
    {
        _current = protocol;
        _suppressEvents = true;

        bool hasProtocol = protocol is not null;
        bool readOnly = protocol?.IsBuiltIn ?? true;
        _readOnlyBanner.Visible = hasProtocol && readOnly;

        _nameBox.Text = protocol?.Name ?? string.Empty;
        _displayNameBox.Text = protocol?.DisplayName ?? string.Empty;
        _descriptionBox.Text = protocol?.Description ?? string.Empty;
        _deviceKindBox.SelectedItem = protocol?.DeviceKind ?? ProtocolDeviceKind.Conveyor;

        _nameBox.ReadOnly = readOnly;
        _displayNameBox.ReadOnly = readOnly;
        _descriptionBox.ReadOnly = readOnly;
        _deviceKindBox.Enabled = !readOnly;

        _deleteButton.Enabled = hasProtocol && !readOnly && !string.IsNullOrWhiteSpace(protocol!.SourcePath);
        _exportButton.Enabled = hasProtocol;
        _cloneButton.Enabled = hasProtocol;

        PopulateAreaSelector(protocol);
        BindSemanticsPanel(protocol);
        ApplyAreaEditableState(readOnly);
        BindAreaFieldsGrid();

        _suppressEvents = false;
        RefreshValidation();
        RefreshBytePreview();
    }

    private void PopulateAreaSelector(ProtocolDefinition? protocol)
    {
        _areaSelector.Items.Clear();
        if (protocol is null)
        {
            _currentArea = string.Empty;
            return;
        }

        foreach (string area in protocol.Areas.Keys)
        {
            _areaSelector.Items.Add(area);
        }

        if (_areaSelector.Items.Count == 0)
        {
            string fallback = protocol.DeviceKind == ProtocolDeviceKind.Srm ? "command" : "read";
            protocol.Areas[fallback] = new ProtocolAreaConfig();
            _areaSelector.Items.Add(fallback);
        }

        if (string.IsNullOrWhiteSpace(_currentArea) || !protocol.Areas.ContainsKey(_currentArea))
        {
            _currentArea = _areaSelector.Items[0]?.ToString() ?? string.Empty;
        }

        _areaSelector.SelectedItem = _currentArea;
        SyncAreaControls();
    }

    private void SyncAreaControls()
    {
        if (_current is null || !_current.Areas.TryGetValue(_currentArea, out ProtocolAreaConfig? area))
        {
            _minBytesInput.Value = 0;
            _payloadOffsetInput.Value = 0;
            _sharedWithReadBox.Visible = false;
            _triggerModeLabel.Visible = false;
            _triggerModeBox.Visible = false;
            _triggerFieldLabel.Visible = false;
            _triggerFieldBox.Visible = false;
            return;
        }

        _minBytesInput.Value = Math.Clamp(area.MinLengthBytes, 0, (int)_minBytesInput.Maximum);
        _payloadOffsetInput.Value = Math.Clamp(area.PayloadOffset, 0, (int)_payloadOffsetInput.Maximum);

        bool showShared = _currentArea.Equals("write", StringComparison.OrdinalIgnoreCase) && _current.Areas.ContainsKey("read");
        _sharedWithReadBox.Visible = showShared;
        _sharedWithReadBox.Checked = string.Equals(area.SharedWith, "read", StringComparison.OrdinalIgnoreCase);

        bool showTrigger = _currentArea.Equals("command", StringComparison.OrdinalIgnoreCase);
        _triggerModeLabel.Visible = showTrigger;
        _triggerModeBox.Visible = showTrigger;
        _triggerModeBox.SelectedItem = area.TriggerMode;
        _triggerFieldLabel.Visible = showTrigger;
        _triggerFieldBox.Visible = showTrigger;
        _triggerFieldBox.Text = area.TriggerField ?? string.Empty;
    }

    private void ApplyAreaEditableState(bool readOnly)
    {
        _minBytesInput.Enabled = !readOnly && _current is not null;
        _payloadOffsetInput.Enabled = !readOnly && _current is not null;
        _sharedWithReadBox.Enabled = !readOnly;
        _triggerModeBox.Enabled = !readOnly;
        _triggerFieldBox.ReadOnly = readOnly;

        _fieldsGrid.ReadOnly = readOnly;
        _addFieldButton.Enabled = !readOnly && _current is not null;
        _removeFieldButton.Enabled = !readOnly && _current is not null;
        _moveUpButton.Enabled = !readOnly && _current is not null;
        _moveDownButton.Enabled = !readOnly && _current is not null;
    }

    private void BindAreaFieldsGrid()
    {
        _fieldsGrid.Rows.Clear();
        if (_current is null || string.IsNullOrWhiteSpace(_currentArea))
        {
            _layoutGrid.HighlightField(null);
            return;
        }

        foreach (ProtocolFieldConfig field in _current.Fields.Where(f => f.Area.Equals(_currentArea, StringComparison.OrdinalIgnoreCase)))
        {
            int idx = _fieldsGrid.Rows.Add(
                field.Name,
                field.DisplayName,
                field.ByteOffset.ToString(CultureInfo.InvariantCulture),
                field.ByteIndices is { Count: > 0 } ? string.Join(",", field.ByteIndices) : string.Empty,
                field.DataType,
                field.Length.ToString(CultureInfo.InvariantCulture),
                field.BitContainer,
                field.BitIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                field.ByteOrder,
                field.TrueValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                field.FalseValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                field.IsViewOnly);
            _fieldsGrid.Rows[idx].Tag = field;
            _fieldsGrid.Rows[idx].Height = 30;
        }

        SyncSelectedFieldHighlight();
    }

    private void OnFieldSelectionChanged(object? sender, EventArgs e)
    {
        if (!_suppressEvents)
        {
            SyncSelectedFieldHighlight();
        }
    }

    private void SyncSelectedFieldHighlight()
    {
        string? name = _fieldsGrid.CurrentRow?.Tag is ProtocolFieldConfig field ? field.Name : null;
        _layoutGrid.HighlightField(name);
    }

    private void JumpToField(string fieldName)
    {
        for (int i = 0; i < _fieldsGrid.Rows.Count; i++)
        {
            if (_fieldsGrid.Rows[i].Tag is ProtocolFieldConfig field
                && field.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
            {
                _editorTabs.SelectedIndex = 0;
                _fieldsGrid.ClearSelection();
                _fieldsGrid.Rows[i].Selected = true;
                _fieldsGrid.CurrentCell = _fieldsGrid.Rows[i].Cells[0];
                _fieldsGrid.FirstDisplayedScrollingRowIndex = Math.Max(0, i - 2);
                _fieldsGrid.Focus();
                return;
            }
        }
    }

    private void BindSemanticsPanel(ProtocolDefinition? protocol)
    {
        _semanticsScrollPanel.SuspendLayout();
        _semanticsScrollPanel.Controls.Clear();
        _semanticSectionHeaders.Clear();
        _conveyorSemanticBoxes.Clear();
        _srmSemanticBoxes.Clear();

        if (protocol is null)
        {
            _semanticsScrollPanel.ResumeLayout();
            return;
        }

        bool readOnly = protocol.IsBuiltIn;
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 4,
            Padding = new Padding(12),
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        if (protocol.DeviceKind != ProtocolDeviceKind.Srm)
        {
            protocol.ConveyorSemantics ??= new ConveyorSemanticsConfig();
            ConveyorSemanticsConfig sem = protocol.ConveyorSemantics;
            AddSectionHeader(table, "输送机语义与默认码值");
            AddSemanticPair(table, _conveyorSemanticBoxes, readOnly,
                ("HandshakeField", "握手字段名", sem.HandshakeField),
                ("TaskNumField", "任务号字段名", sem.TaskNumField),
                ("DefaultSetValue", "握手置位值", sem.DefaultSetValue.ToString(CultureInfo.InvariantCulture)),
                ("DefaultClearValue", "握手清除值", sem.DefaultClearValue.ToString(CultureInfo.InvariantCulture)),
                ("LoadedField", "载货状态字段", sem.LoadedField),
                ("AutoField", "自动状态字段", sem.AutoField),
                ("FaultField", "故障状态字段", sem.FaultField),
                ("GoodsTypeField", "货物类型字段", sem.GoodsTypeField),
                ("FromField", "起始站台字段", sem.FromField),
                ("ToField", "目的站台字段", sem.ToField),
                ("BarcodeField", "条码字段", sem.BarcodeField));
        }

        if (protocol.DeviceKind != ProtocolDeviceKind.Conveyor)
        {
            protocol.SrmSemantics ??= new SrmSemanticsConfig();
            SrmSemanticsConfig sem = protocol.SrmSemantics;
            AddSectionHeader(table, "堆垛机指令码 / 状态回报码 / 模式位 / 字段映射");
            AddSemanticPair(table, _srmSemanticBoxes, readOnly,
                ("NoFunc", "空指令码 NoFunc", sem.NoFunc.ToString(CultureInfo.InvariantCulture)),
                ("PosGet", "定位/空车移动 PosGet", sem.PosGet.ToString(CultureInfo.InvariantCulture)),
                ("Stock", "盘点指令 Stock", sem.Stock.ToString(CultureInfo.InvariantCulture)),
                ("GetC", "取货指令 GetC", sem.GetC.ToString(CultureInfo.InvariantCulture)),
                ("PutC", "放货指令 PutC", sem.PutC.ToString(CultureInfo.InvariantCulture)),
                ("AvoidanceTaskNum", "避让任务号", sem.AvoidanceTaskNum),
                ("Idle", "回报 Idle", sem.Idle.ToString(CultureInfo.InvariantCulture)),
                ("PosGetRunning", "回报 移动中", sem.PosGetRunning.ToString(CultureInfo.InvariantCulture)),
                ("PosGetDone", "回报 移动完成", sem.PosGetDone.ToString(CultureInfo.InvariantCulture)),
                ("StockRunning", "回报 盘点中", sem.StockRunning.ToString(CultureInfo.InvariantCulture)),
                ("StockDone", "回报 盘点完成", sem.StockDone.ToString(CultureInfo.InvariantCulture)),
                ("GetPosRunning", "回报 取货中", sem.GetPosRunning.ToString(CultureInfo.InvariantCulture)),
                ("GetDone", "回报 取货完成", sem.GetDone.ToString(CultureInfo.InvariantCulture)),
                ("PutPosRunning", "回报 放货中", sem.PutPosRunning.ToString(CultureInfo.InvariantCulture)),
                ("PutDone", "回报 放货完成", sem.PutDone.ToString(CultureInfo.InvariantCulture)),
                ("ModeAutoBit", "模式位 Auto", sem.ModeAutoBit.ToString(CultureInfo.InvariantCulture)),
                ("ModeManual", "模式值 Manual", sem.ModeManual.ToString(CultureInfo.InvariantCulture)),
                ("ModeReadyBit", "模式位 Ready", sem.ModeReadyBit.ToString(CultureInfo.InvariantCulture)),
                ("ModeStandby", "模式值 Standby", sem.ModeStandby.ToString(CultureInfo.InvariantCulture)),
                ("ModeFault", "模式值 Fault", sem.ModeFault.ToString(CultureInfo.InvariantCulture)),
                ("Fork1LoadedMask", "货叉1载货掩码", sem.Fork1LoadedMask.ToString(CultureInfo.InvariantCulture)),
                ("Fork2LoadedMask", "货叉2载货掩码", sem.Fork2LoadedMask.ToString(CultureInfo.InvariantCulture)),
                ("CommandTypeField", "指令码字段(cmd)", sem.CommandTypeField),
                ("CommandForkNoField", "货叉号字段(cmd)", sem.CommandForkNoField),
                ("CommandFork1TaskField", "叉1任务号(cmd)", sem.CommandFork1TaskField),
                ("CommandFork2TaskField", "叉2任务号(cmd)", sem.CommandFork2TaskField),
                ("CommandActionPointField", "动作点(cmd)", sem.CommandActionPointField),
                ("CommandAisleField", "巷道(cmd)", sem.CommandAisleField),
                ("CommandRowField", "排(cmd)", sem.CommandRowField),
                ("CommandColumnField", "列(cmd)", sem.CommandColumnField),
                ("CommandCellField", "格(cmd)", sem.CommandCellField),
                ("CommandLevelField", "层(cmd)", sem.CommandLevelField),
                ("CommandDepthField", "深(cmd)", sem.CommandDepthField),
                ("StatusReportField", "回报码字段(status)", sem.StatusReportField),
                ("StatusModeField", "模式字段(status)", sem.StatusModeField),
                ("StatusForkStatusField", "货叉载货字(status)", sem.StatusForkStatusField),
                ("StatusActiveForkField", "当前货叉(status)", sem.StatusActiveForkField),
                ("StatusFork1TaskField", "叉1任务号(status)", sem.StatusFork1TaskField),
                ("StatusFork2TaskField", "叉2任务号(status)", sem.StatusFork2TaskField),
                ("StatusModeAutoField", "独立自动位(可选)", sem.StatusModeAutoField),
                ("StatusModeManualField", "独立手动位(可选)", sem.StatusModeManualField),
                ("StatusModeReadyField", "独立就绪位(可选)", sem.StatusModeReadyField),
                ("StatusModeFaultField", "独立故障位(可选)", sem.StatusModeFaultField),
                ("StatusFork1LoadedField", "独立叉1载货位(可选)", sem.StatusFork1LoadedField),
                ("StatusFork2LoadedField", "独立叉2载货位(可选)", sem.StatusFork2LoadedField));
        }

        _semanticsScrollPanel.Controls.Add(table);
        UiTheme.Apply(_semanticsScrollPanel);
        foreach (Label header in _semanticSectionHeaders)
        {
            UiTheme.SectionTitle(header);
        }

        _semanticsScrollPanel.ResumeLayout();
    }

    private void AddSectionHeader(TableLayoutPanel table, string title)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = new Label
        {
            Text = title,
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 8),
        };
        _semanticSectionHeaders.Add(label);
        table.Controls.Add(label, 0, row);
        table.SetColumnSpan(label, 4);
    }

    private void AddSemanticPair(
        TableLayoutPanel table,
        Dictionary<string, TextBox> targetMap,
        bool readOnly,
        params (string Key, string Caption, string? Value)[] entries)
    {
        for (int i = 0; i < entries.Length; i += 2)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            AddSemanticCell(table, row, 0, entries[i], targetMap, readOnly);
            if (i + 1 < entries.Length)
            {
                AddSemanticCell(table, row, 2, entries[i + 1], targetMap, readOnly);
            }
        }
    }

    private void AddSemanticCell(
        TableLayoutPanel table,
        int row,
        int column,
        (string Key, string Caption, string? Value) entry,
        Dictionary<string, TextBox> targetMap,
        bool readOnly)
    {
        table.Controls.Add(new Label
        {
            Text = entry.Caption,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(column > 0 ? 14 : 0, 5, 6, 5),
        }, column, row);

        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            Text = entry.Value ?? string.Empty,
            ReadOnly = readOnly,
            Tag = entry.Key,
            Margin = new Padding(0, 3, 0, 3),
        };
        box.TextChanged += OnSemanticTextChanged;
        targetMap[entry.Key] = box;
        table.Controls.Add(box, column + 1, row);
    }

    private void OnMetadataChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents || _current is null || _current.IsBuiltIn)
        {
            return;
        }

        _current.Name = _nameBox.Text.Trim();
        _current.DisplayName = _displayNameBox.Text.Trim();
        _current.Description = _descriptionBox.Text.Trim();
        RefreshValidation();
    }

    private void OnDeviceKindChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents || _current is null || _current.IsBuiltIn)
        {
            return;
        }

        if (_deviceKindBox.SelectedItem is not ProtocolDeviceKind kind)
        {
            return;
        }

        _current.DeviceKind = kind;
        EnsureDefaultAreas(_current);
        _suppressEvents = true;
        PopulateAreaSelector(_current);
        BindSemanticsPanel(_current);
        BindAreaFieldsGrid();
        _suppressEvents = false;

        RefreshValidation();
        RefreshBytePreview();
    }

    private void OnAreaSelected(object? sender, EventArgs e)
    {
        if (_suppressEvents || _current is null)
        {
            return;
        }

        _currentArea = _areaSelector.SelectedItem?.ToString() ?? _currentArea;
        _suppressEvents = true;
        SyncAreaControls();
        BindAreaFieldsGrid();
        _suppressEvents = false;
        RefreshBytePreview();
    }

    private void OnAreaConfigChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents || _current is null || _current.IsBuiltIn)
        {
            return;
        }

        if (!_current.Areas.TryGetValue(_currentArea, out ProtocolAreaConfig? area))
        {
            return;
        }

        area.MinLengthBytes = (int)_minBytesInput.Value;
        area.PayloadOffset = (int)_payloadOffsetInput.Value;
        if (_sharedWithReadBox.Visible)
        {
            area.SharedWith = _sharedWithReadBox.Checked ? "read" : null;
        }

        if (_triggerModeBox.Visible && _triggerModeBox.SelectedItem is CommandTriggerMode mode)
        {
            area.TriggerMode = mode;
            area.TriggerField = string.IsNullOrWhiteSpace(_triggerFieldBox.Text) ? null : _triggerFieldBox.Text.Trim();
        }

        RefreshValidation();
        RefreshBytePreview();
    }

    private void OnFieldCellValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (_suppressEvents || _current is null || _current.IsBuiltIn || e.RowIndex < 0)
        {
            return;
        }

        DataGridViewRow row = _fieldsGrid.Rows[e.RowIndex];
        if (row.Tag is not ProtocolFieldConfig field)
        {
            return;
        }

        field.Name = CellString(row, "Name").Trim();
        field.DisplayName = CellString(row, "DisplayName").Trim();
        field.ByteOffset = ParseIntOrDefault(CellString(row, "ByteOffset"), field.ByteOffset);
        field.ByteIndices = ParseByteIndices(CellString(row, "ByteIndices"));
        field.DataType = row.Cells["DataType"].Value is FieldKind fk ? fk : field.DataType;
        field.Length = ParseIntOrDefault(CellString(row, "Length"), 0);
        field.BitContainer = row.Cells["BitContainer"].Value is BitContainerKind bc ? bc : field.BitContainer;
        field.BitIndex = ParseNullableInt(CellString(row, "BitIndex"));
        field.ByteOrder = row.Cells["ByteOrder"].Value is FieldByteOrder bo ? bo : field.ByteOrder;
        field.TrueValue = ParseNullableLong(CellString(row, "TrueValue"));
        field.FalseValue = ParseNullableLong(CellString(row, "FalseValue"));
        field.IsViewOnly = row.Cells["IsViewOnly"].Value is bool b && b;

        SyncSelectedFieldHighlight();
        RefreshValidation();
        RefreshBytePreview();
    }

    private void OnSemanticTextChanged(object? sender, EventArgs e)
    {
        if (_suppressEvents || _current is null || _current.IsBuiltIn || sender is not TextBox box || box.Tag is not string key)
        {
            return;
        }

        string text = box.Text.Trim();
        if (_conveyorSemanticBoxes.ContainsKey(key))
        {
            ConveyorSemanticsConfig sem = _current.ConveyorSemantics ??= new ConveyorSemanticsConfig();
            switch (key)
            {
                case "HandshakeField": sem.HandshakeField = NullIfEmpty(text); break;
                case "TaskNumField": sem.TaskNumField = NullIfEmpty(text); break;
                case "DefaultSetValue": sem.DefaultSetValue = ParseIntOrDefault(text, sem.DefaultSetValue); break;
                case "DefaultClearValue": sem.DefaultClearValue = ParseIntOrDefault(text, sem.DefaultClearValue); break;
                case "LoadedField": sem.LoadedField = NullIfEmpty(text); break;
                case "AutoField": sem.AutoField = NullIfEmpty(text); break;
                case "FaultField": sem.FaultField = NullIfEmpty(text); break;
                case "GoodsTypeField": sem.GoodsTypeField = NullIfEmpty(text); break;
                case "FromField": sem.FromField = NullIfEmpty(text); break;
                case "ToField": sem.ToField = NullIfEmpty(text); break;
                case "BarcodeField": sem.BarcodeField = NullIfEmpty(text); break;
            }
        }
        else if (_srmSemanticBoxes.ContainsKey(key))
        {
            SrmSemanticsConfig sem = _current.SrmSemantics ??= new SrmSemanticsConfig();
            switch (key)
            {
                case "NoFunc": sem.NoFunc = ParseIntOrDefault(text, sem.NoFunc); break;
                case "PosGet": sem.PosGet = ParseIntOrDefault(text, sem.PosGet); break;
                case "Stock": sem.Stock = ParseIntOrDefault(text, sem.Stock); break;
                case "GetC": sem.GetC = ParseIntOrDefault(text, sem.GetC); break;
                case "PutC": sem.PutC = ParseIntOrDefault(text, sem.PutC); break;
                case "AvoidanceTaskNum": sem.AvoidanceTaskNum = text; break;
                case "Idle": sem.Idle = ParseIntOrDefault(text, sem.Idle); break;
                case "PosGetRunning": sem.PosGetRunning = ParseIntOrDefault(text, sem.PosGetRunning); break;
                case "PosGetDone": sem.PosGetDone = ParseIntOrDefault(text, sem.PosGetDone); break;
                case "StockRunning": sem.StockRunning = ParseIntOrDefault(text, sem.StockRunning); break;
                case "StockDone": sem.StockDone = ParseIntOrDefault(text, sem.StockDone); break;
                case "GetPosRunning": sem.GetPosRunning = ParseIntOrDefault(text, sem.GetPosRunning); break;
                case "GetDone": sem.GetDone = ParseIntOrDefault(text, sem.GetDone); break;
                case "PutPosRunning": sem.PutPosRunning = ParseIntOrDefault(text, sem.PutPosRunning); break;
                case "PutDone": sem.PutDone = ParseIntOrDefault(text, sem.PutDone); break;
                case "ModeAutoBit": sem.ModeAutoBit = ParseIntOrDefault(text, sem.ModeAutoBit); break;
                case "ModeManual": sem.ModeManual = ParseIntOrDefault(text, sem.ModeManual); break;
                case "ModeReadyBit": sem.ModeReadyBit = ParseIntOrDefault(text, sem.ModeReadyBit); break;
                case "ModeStandby": sem.ModeStandby = ParseIntOrDefault(text, sem.ModeStandby); break;
                case "ModeFault": sem.ModeFault = ParseIntOrDefault(text, sem.ModeFault); break;
                case "Fork1LoadedMask": sem.Fork1LoadedMask = ParseIntOrDefault(text, sem.Fork1LoadedMask); break;
                case "Fork2LoadedMask": sem.Fork2LoadedMask = ParseIntOrDefault(text, sem.Fork2LoadedMask); break;
                case "CommandTypeField": sem.CommandTypeField = NullIfEmpty(text); break;
                case "CommandForkNoField": sem.CommandForkNoField = NullIfEmpty(text); break;
                case "CommandFork1TaskField": sem.CommandFork1TaskField = NullIfEmpty(text); break;
                case "CommandFork2TaskField": sem.CommandFork2TaskField = NullIfEmpty(text); break;
                case "CommandActionPointField": sem.CommandActionPointField = NullIfEmpty(text); break;
                case "CommandAisleField": sem.CommandAisleField = NullIfEmpty(text); break;
                case "CommandRowField": sem.CommandRowField = NullIfEmpty(text); break;
                case "CommandColumnField": sem.CommandColumnField = NullIfEmpty(text); break;
                case "CommandCellField": sem.CommandCellField = NullIfEmpty(text); break;
                case "CommandLevelField": sem.CommandLevelField = NullIfEmpty(text); break;
                case "CommandDepthField": sem.CommandDepthField = NullIfEmpty(text); break;
                case "StatusReportField": sem.StatusReportField = NullIfEmpty(text); break;
                case "StatusModeField": sem.StatusModeField = NullIfEmpty(text); break;
                case "StatusForkStatusField": sem.StatusForkStatusField = NullIfEmpty(text); break;
                case "StatusActiveForkField": sem.StatusActiveForkField = NullIfEmpty(text); break;
                case "StatusFork1TaskField": sem.StatusFork1TaskField = NullIfEmpty(text); break;
                case "StatusFork2TaskField": sem.StatusFork2TaskField = NullIfEmpty(text); break;
                case "StatusModeAutoField": sem.StatusModeAutoField = NullIfEmpty(text); break;
                case "StatusModeManualField": sem.StatusModeManualField = NullIfEmpty(text); break;
                case "StatusModeReadyField": sem.StatusModeReadyField = NullIfEmpty(text); break;
                case "StatusModeFaultField": sem.StatusModeFaultField = NullIfEmpty(text); break;
                case "StatusFork1LoadedField": sem.StatusFork1LoadedField = NullIfEmpty(text); break;
                case "StatusFork2LoadedField": sem.StatusFork2LoadedField = NullIfEmpty(text); break;
            }
        }

        RefreshValidation();
    }

    private void OnAddFieldClick(object? sender, EventArgs e)
    {
        if (_current is null || _current.IsBuiltIn || string.IsNullOrWhiteSpace(_currentArea))
        {
            return;
        }

        int nextOffset = 0;
        foreach (ProtocolFieldConfig existing in _current.GetFields(_currentArea))
        {
            nextOffset = Math.Max(nextOffset, existing.MaxEndByteOffset);
        }

        int suffix = _current.Fields.Count + 1;
        _current.Fields.Add(new ProtocolFieldConfig
        {
            Area = _currentArea,
            Name = $"field_{suffix}",
            DisplayName = $"自定义字段{suffix}",
            ByteOffset = nextOffset,
            DataType = FieldKind.U16,
        });

        _suppressEvents = true;
        BindAreaFieldsGrid();
        if (_fieldsGrid.Rows.Count > 0)
        {
            int last = _fieldsGrid.Rows.Count - 1;
            _fieldsGrid.ClearSelection();
            _fieldsGrid.Rows[last].Selected = true;
            _fieldsGrid.CurrentCell = _fieldsGrid.Rows[last].Cells[0];
        }
        _suppressEvents = false;
        SyncSelectedFieldHighlight();
        RefreshValidation();
        RefreshBytePreview();
    }

    private void OnRemoveFieldClick(object? sender, EventArgs e)
    {
        if (_current is null || _current.IsBuiltIn || _fieldsGrid.CurrentRow?.Tag is not ProtocolFieldConfig field)
        {
            return;
        }

        _current.Fields.Remove(field);
        _suppressEvents = true;
        BindAreaFieldsGrid();
        _suppressEvents = false;
        RefreshValidation();
        RefreshBytePreview();
    }

    private void MoveSelectedField(int delta)
    {
        if (_current is null || _current.IsBuiltIn || _fieldsGrid.CurrentRow is null)
        {
            return;
        }

        int rowIndex = _fieldsGrid.CurrentRow.Index;
        int targetRow = rowIndex + delta;
        if (targetRow < 0 || targetRow >= _fieldsGrid.Rows.Count)
        {
            return;
        }

        if (_fieldsGrid.Rows[rowIndex].Tag is not ProtocolFieldConfig a
            || _fieldsGrid.Rows[targetRow].Tag is not ProtocolFieldConfig b)
        {
            return;
        }

        int indexA = _current.Fields.IndexOf(a);
        int indexB = _current.Fields.IndexOf(b);
        if (indexA < 0 || indexB < 0)
        {
            return;
        }

        (_current.Fields[indexA], _current.Fields[indexB]) = (_current.Fields[indexB], _current.Fields[indexA]);
        _suppressEvents = true;
        BindAreaFieldsGrid();
        _fieldsGrid.ClearSelection();
        _fieldsGrid.Rows[targetRow].Selected = true;
        _fieldsGrid.CurrentCell = _fieldsGrid.Rows[targetRow].Cells[0];
        _suppressEvents = false;
        SyncSelectedFieldHighlight();
    }

    private void OnNewClick(object? sender, EventArgs e)
    {
        string uniqueName = GenerateUniqueName("CustomProtocol");
        ProtocolDefinition created = new()
        {
            Name = uniqueName,
            DisplayName = uniqueName,
            DeviceKind = ProtocolDeviceKind.Conveyor,
            Description = "新建自定义协议",
        };
        EnsureDefaultAreas(created);
        created.ConveyorSemantics = new ConveyorSemanticsConfig();

        _currentArea = "read";
        BindProtocol(created);
        _nameBox.Focus();
        _nameBox.SelectAll();
    }

    private void OnCloneClick(object? sender, EventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        string uniqueName = GenerateUniqueName($"{_current.Name}_Custom");
        ProtocolDefinition cloned = _current.Clone(uniqueName);
        cloned.SourcePath = null;
        BindProtocol(cloned);
        _nameBox.Focus();
        _nameBox.SelectAll();
    }

    private void OnImportClick(object? sender, EventArgs e)
    {
        using OpenFileDialog dialog = FileDialogs.Open(
            "导入协议 JSON 文件",
            "协议 JSON (*.json)|*.json|所有文件 (*.*)|*.*");

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            ProtocolDefinition loaded = ProtocolCatalog.LoadFromFile(dialog.FileName);
            ProtocolValidationResult validation = ProtocolValidator.Validate(loaded);
            if (!validation.IsValid)
            {
                MessageBox.Show(this, string.Join("\n", validation.Errors), "协议校验未通过", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            ProtocolCatalog.SaveToLibrary(loaded, _libraryDirectory);
            HasChanges = true;
            LoadProtocolList(loaded.Name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导入协议失败：{ex.Message}", "导入失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnExportClick(object? sender, EventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        CommitPendingEdits();
        using SaveFileDialog dialog = FileDialogs.Save(
            "导出协议为 JSON",
            "协议 JSON (*.json)|*.json");
        dialog.FileName = $"{_current.Name}.json";

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            ProtocolDefinition snapshot = _current.Clone();
            string json = JsonSerializer.Serialize(snapshot, ProtocolDefinition.SerializerOptions);
            File.WriteAllText(dialog.FileName, json, Utf8NoBom);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnDeleteClick(object? sender, EventArgs e)
    {
        if (_current is null || _current.IsBuiltIn)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_current.SourcePath) || !File.Exists(_current.SourcePath))
        {
            LoadProtocolList();
            return;
        }

        DialogResult confirm = MessageBox.Show(
            this,
            $"确认从协议库删除自定义协议「{_current.Name}」？\n（文件：{_current.SourcePath}）",
            "删除协议",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (confirm != DialogResult.Yes)
        {
            return;
        }

        if (ProtocolCatalog.DeleteFromLibrary(_current))
        {
            HasChanges = true;
            LoadProtocolList();
        }
    }

    private void OnSaveClick(object? sender, EventArgs e)
    {
        if (_current is null || _current.IsBuiltIn)
        {
            return;
        }

        CommitPendingEdits();
        ProtocolValidationResult validation = ProtocolValidator.Validate(_current);
        if (!validation.IsValid)
        {
            RefreshValidation();
            MessageBox.Show(this, string.Join("\n", validation.Errors), "协议校验存在错误，无法保存", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (BuiltInProtocols.All.Any(b => b.Name.Equals(_current.Name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, $"名称「{_current.Name}」与内置预设冲突，请更换自定义协议名称。", "名称冲突", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            string? oldPath = _current.SourcePath;
            string savedPath = ProtocolCatalog.SaveToLibrary(_current, _libraryDirectory);
            if (!string.IsNullOrWhiteSpace(oldPath)
                && !oldPath.Equals(savedPath, StringComparison.OrdinalIgnoreCase)
                && File.Exists(oldPath))
            {
                File.Delete(oldPath);
            }

            HasChanges = true;
            LoadProtocolList(_current.Name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"保存失败：{ex.Message}", "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void CommitPendingEdits()
    {
        if (_fieldsGrid.IsCurrentCellInEditMode)
        {
            _fieldsGrid.EndEdit();
        }
    }

    private void RefreshValidation()
    {
        _diagnosticsList.Items.Clear();

        if (_current is null)
        {
            _validationSummaryLabel.Text = "未选择协议";
            _validationState = ValidationVisualState.None;
            ApplyValidationSummaryColor();
            _saveButton.Enabled = false;
            return;
        }

        ProtocolValidationResult validation = ProtocolValidator.Validate(_current);
        foreach (string err in validation.Errors)
        {
            _diagnosticsList.Items.Add($"[错误] {err}");
        }

        foreach (string warn in validation.Warnings)
        {
            _diagnosticsList.Items.Add($"[警告] {warn}");
        }

        if (!validation.IsValid)
        {
            _validationSummaryLabel.Text = $"校验未通过：{validation.Errors.Count} 个错误，{validation.Warnings.Count} 个警告";
            _validationState = ValidationVisualState.Error;
        }
        else if (validation.Warnings.Count > 0)
        {
            _validationSummaryLabel.Text = $"校验通过（含 {validation.Warnings.Count} 条警告）";
            _validationState = ValidationVisualState.Warning;
        }
        else
        {
            _validationSummaryLabel.Text = "校验通过：无字节冲突或配置错误";
            _validationState = ValidationVisualState.Valid;
        }

        ApplyValidationSummaryColor();
        _saveButton.Enabled = !_current.IsBuiltIn && validation.IsValid;
    }

    private void ApplyValidationSummaryColor()
    {
        _validationSummaryLabel.ForeColor = _validationState switch
        {
            ValidationVisualState.Error => UiTheme.Colors.Error.Fore,
            ValidationVisualState.Warning => UiTheme.Colors.Warning.Fore,
            ValidationVisualState.Valid => UiTheme.Colors.Ready.Fore,
            _ => UiTheme.Colors.Muted,
        };
    }

    private void RefreshBytePreview()
    {
        if (_current is null || string.IsNullOrWhiteSpace(_currentArea))
        {
            _layoutGrid.SetData(null, string.Empty);
            return;
        }

        ByteOrderPolicy? policy = _previewPolicyBox.SelectedIndex == 1
            ? new ByteOrderPolicy { Name = "LittleEndian", WordByteOrder = WordByteOrder.LittleEndian, SwapFromByteOffset = 0 }
            : null;
        _layoutGrid.SetData(_current, _currentArea, policy);
    }

    private string GenerateUniqueName(string baseName)
    {
        HashSet<string> existing = ProtocolCatalog.ListAll(config: _libraryLookupConfig)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!existing.Contains(baseName))
        {
            return baseName;
        }

        int i = 2;
        while (existing.Contains($"{baseName}_{i}"))
        {
            i++;
        }

        return $"{baseName}_{i}";
    }

    private static void EnsureDefaultAreas(ProtocolDefinition protocol)
    {
        if (protocol.DeviceKind == ProtocolDeviceKind.Srm)
        {
            protocol.Areas.TryAdd("command", new ProtocolAreaConfig { MinLengthBytes = 23, PayloadOffset = 0 });
            protocol.Areas.TryAdd("status", new ProtocolAreaConfig { MinLengthBytes = 23, PayloadOffset = 0 });
            protocol.Areas.TryAdd("alarm", new ProtocolAreaConfig { MinLengthBytes = 4, PayloadOffset = 0 });
            protocol.SrmSemantics ??= new SrmSemanticsConfig();
        }
        else
        {
            protocol.Areas.TryAdd("read", new ProtocolAreaConfig { MinLengthBytes = 20 });
            protocol.Areas.TryAdd("write", new ProtocolAreaConfig { MinLengthBytes = 20, SharedWith = "read" });
            protocol.ConveyorSemantics ??= new ConveyorSemanticsConfig();
        }
    }

    private static Label MakeCaption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(6, 5, 4, 4),
    };

    private static string CellString(DataGridViewRow row, string columnName)
        => Convert.ToString(row.Cells[columnName].Value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static int ParseIntOrDefault(string text, int fallback)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

    private static int? ParseNullableInt(string text)
        => string.IsNullOrWhiteSpace(text) ? null : int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

    private static long? ParseNullableLong(string text)
        => string.IsNullOrWhiteSpace(text) ? null : long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : null;

    private static List<int>? ParseByteIndices(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        List<int> list = [];
        foreach (string part in text.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            {
                list.Add(index);
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static string? NullIfEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private sealed record ProtocolListEntry(ProtocolDefinition Protocol);
}
