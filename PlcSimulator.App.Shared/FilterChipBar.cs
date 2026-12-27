using System.ComponentModel;

namespace PlcSimulator.App.Shared;

public enum ChipToneKind
{
    Neutral,
    Ready,
    Active,
    Warning,
    Error,
}

/// <summary>
/// 设备无关的轻量胶囊/筛选芯片栏：
/// 既可作为顶部 KPI 摘要胶囊条（每枚胶囊独立语义色 + 点击联动），
/// 也可作为单选快捷筛选芯片栏（选中态高亮，支持动态更新计数文案），
/// 全程自动适配 3 套 <see cref="UiTheme"/> 深浅主题。
/// </summary>
public sealed class FilterChipBar : UserControl
{
    private readonly FlowLayoutPanel _flow = new()
    {
        Dock = DockStyle.Fill,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        WrapContents = true,
        Margin = Padding.Empty,
        Padding = new Padding(4, 3, 4, 3),
    };

    private readonly Dictionary<string, ChipEntry> _chips = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ChipEntry> _ordered = [];
    private readonly ToolTip _toolTip = new();
    private string? _selectedKey;

    public FilterChipBar()
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Top;
        Font = UiTheme.UiFont;
        Controls.Add(_flow);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>是否处于单选高亮模式（筛选芯片）；false 表示纯 KPI 摘要胶囊。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool SelectionMode { get; set; } = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? SelectedKey
    {
        get => _selectedKey;
        set => SelectChip(value, raiseEvent: false);
    }

    public event EventHandler<string>? ChipClicked;

    public event EventHandler<string>? SelectionChanged;

    public void AddChip(
        string key,
        string text,
        ChipToneKind tone = ChipToneKind.Neutral,
        string? toolTip = null,
        bool clickable = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (_chips.ContainsKey(key))
        {
            UpdateChip(key, text, tone);
            return;
        }

        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 26),
            Padding = new Padding(8, 2, 8, 2),
            Margin = new Padding(0, 1, 6, 1),
            FlatStyle = FlatStyle.Flat,
            Font = UiTheme.SmallFont,
            Cursor = clickable ? Cursors.Hand : Cursors.Default,
            TabStop = clickable,
            Tag = key,
        };

        button.FlatAppearance.BorderSize = 1;

        if (!string.IsNullOrWhiteSpace(toolTip))
        {
            _toolTip.SetToolTip(button, toolTip);
        }

        var entry = new ChipEntry(key, button, tone, clickable);
        button.Click += (_, _) => OnChipButtonClick(entry);

        _chips[key] = entry;
        _ordered.Add(entry);
        _flow.Controls.Add(button);

        if (SelectionMode && _selectedKey is null)
        {
            _selectedKey = key;
        }

        ApplyChipStyle(entry);
    }

    public void UpdateChip(string key, string text, ChipToneKind? tone = null)
    {
        if (!_chips.TryGetValue(key, out ChipEntry? entry))
        {
            return;
        }

        if (!string.Equals(entry.Button.Text, text, StringComparison.Ordinal))
        {
            entry.Button.Text = text;
        }

        if (tone.HasValue && entry.Tone != tone.Value)
        {
            entry.Tone = tone.Value;
            ApplyChipStyle(entry);
        }
    }

    public void SelectChip(string? key, bool raiseEvent = true)
    {
        if (!SelectionMode)
        {
            return;
        }

        if (key is not null && !_chips.ContainsKey(key))
        {
            return;
        }

        bool changed = !string.Equals(_selectedKey, key, StringComparison.OrdinalIgnoreCase);
        _selectedKey = key;

        foreach (ChipEntry entry in _ordered)
        {
            ApplyChipStyle(entry);
        }

        if (changed && raiseEvent && key is not null)
        {
            SelectionChanged?.Invoke(this, key);
        }
    }

    public void ApplyTheme()
    {
        BackColor = UiTheme.Colors.Panel;
        ForeColor = UiTheme.Colors.Text;
        _flow.BackColor = UiTheme.Colors.Panel;

        foreach (ChipEntry entry in _ordered)
        {
            ApplyChipStyle(entry);
        }
    }

    private void OnChipButtonClick(ChipEntry entry)
    {
        if (!entry.Clickable)
        {
            return;
        }

        if (SelectionMode)
        {
            SelectChip(entry.Key, raiseEvent: true);
        }

        ChipClicked?.Invoke(this, entry.Key);
    }

    private void ApplyChipStyle(ChipEntry entry)
    {
        Button btn = entry.Button;
        UiTheme.Palette p = UiTheme.Colors;

        bool selected = SelectionMode
            && _selectedKey is not null
            && string.Equals(_selectedKey, entry.Key, StringComparison.OrdinalIgnoreCase);

        if (selected)
        {
            btn.BackColor = p.Accent;
            btn.ForeColor = p.OnAccent;
            btn.FlatAppearance.BorderColor = p.Accent;
            btn.FlatAppearance.MouseOverBackColor = UiTheme.Blend(p.Accent, p.OnAccent, 0.12f);
            btn.FlatAppearance.MouseDownBackColor = UiTheme.Blend(p.Accent, p.Surface, 0.18f);
            return;
        }

        (Color back, Color fore, Color border) = entry.Tone switch
        {
            ChipToneKind.Ready => (p.Ready.Back, p.Ready.Fore, UiTheme.Blend(p.Ready.Fore, p.Line, 0.55f)),
            ChipToneKind.Active => (p.Active.Back, p.Active.Fore, UiTheme.Blend(p.Active.Fore, p.Line, 0.55f)),
            ChipToneKind.Warning => (p.Warning.Back, p.Warning.Fore, UiTheme.Blend(p.Warning.Fore, p.Line, 0.55f)),
            ChipToneKind.Error => (p.Error.Back, p.Error.Fore, UiTheme.Blend(p.Error.Fore, p.Line, 0.55f)),
            _ => (p.Surface, p.Text, p.Line),
        };

        btn.BackColor = back;
        btn.ForeColor = fore;
        btn.FlatAppearance.BorderColor = border;
        btn.FlatAppearance.MouseOverBackColor = entry.Clickable ? UiTheme.Blend(back, p.Selection, 0.55f) : back;
        btn.FlatAppearance.MouseDownBackColor = entry.Clickable ? p.Selection : back;
    }

    private sealed class ChipEntry(string key, Button button, ChipToneKind tone, bool clickable)
    {
        public string Key { get; } = key;
        public Button Button { get; } = button;
        public ChipToneKind Tone { get; set; } = tone;
        public bool Clickable { get; } = clickable;
    }
}
