using PlcSimulator.App.Shared;
using PlcSimulator.App.Shared.Help;
using PlcSimulator.App.Views;

namespace PlcSimulator.App;

/// <summary>
/// 「配置生成」的对话框壳。
/// <para>
/// 可读取 wcs_opcitem（输送线点位表）或 wcs_equipmentinfo（堆垛机设备表），入口放在主窗口：
/// 头一次上手时一份配置都还没有，而子窗口是以已有配置为前提才能开的——放在子窗口里的话，
/// 最需要它的时候反而用不上。顺带输送机项目也不必去引用 Import 这个 Exe 项目。
/// </para>
/// </summary>
internal sealed class ConfigGeneratorForm : Form
{
    private readonly ConfigImportView _view = new();

    public ConfigGeneratorForm(string csvPath, string outputPath, bool autoPreview = false)
    {
        Text = "配置生成";
        Font = UiTheme.UiFont;
        MinimumSize = new Size(860, 620);
        Size = new Size(1000, 760);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        UiIcons.ApplyAppIcon(this);

        _view.Dock = DockStyle.Fill;
        _view.PrefillPaths(csvPath, outputPath, autoDetectDeviceKind: autoPreview);
        _view.ConfigGenerated += (_, path) => ConfigGenerated?.Invoke(this, path);

        Controls.Add(_view);
        ApplyTheme();
        UiTheme.Changed += OnThemeChanged;

        if (autoPreview || (!string.IsNullOrWhiteSpace(csvPath) && File.Exists(csvPath)))
        {
            Shown += (_, _) => _view.TriggerPreviewNow();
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
            HelpCenter.Open(this, HelpTopic.ConfigImport);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        UiTheme.Changed -= OnThemeChanged;
        base.OnFormClosed(e);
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
        _view.ApplyTheme();
    }

    /// <summary>生成完成时触发，参数是生成出来的配置路径。</summary>
    public event EventHandler<string>? ConfigGenerated;

    /// <summary>最近一次生成附带产出的数据库 PLC IP 更新 SQL 路径；未生成时为 <see langword="null"/>。</summary>
    public string? LastGeneratedSqlPath => _view.LastGeneratedSqlPath;

    /// <summary>当前填的输入/输出路径，主窗口据此记住上次的选择。</summary>
    public (string CsvPath, string OutputPath) ReadPaths() => _view.ReadPaths();
}
