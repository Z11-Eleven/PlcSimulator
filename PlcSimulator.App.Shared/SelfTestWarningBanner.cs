using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace PlcSimulator.App.Shared;

/// <summary>
/// 模拟 WCS 自测防误触警示横幅（设备无关）。
/// 使用 <see cref="UiTheme.Colors"/> 警告色系，兼容 3 套深浅主题并在主题切换时同步刷新。
/// </summary>
public sealed class SelfTestWarningBanner : Panel
{
    public const string DefaultTitle = "模拟 WCS 下发（自测模式）";
    public const string DefaultDescription = "当前操作直接写入设备指令区模拟 WCS 下发，请仅在无真实 WCS 介入或确认隔离时使用。";

    private readonly Panel _accentBar = new() { Dock = DockStyle.Left, Width = 5 };
    private readonly Panel _contentHost = new() { Dock = DockStyle.Fill, Padding = new Padding(10, 6, 12, 6) };
    private readonly Label _titleLabel = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        Text = DefaultTitle,
    };
    private readonly Label _detailLabel = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        Padding = new Padding(0, 2, 0, 0),
        Text = DefaultDescription,
    };

    public SelfTestWarningBanner()
    {
        Dock = DockStyle.Top;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Margin = new Padding(0, 0, 0, 6);
        Height = 52;

        _titleLabel.Font = UiTheme.UiFontBold;
        _detailLabel.Font = UiTheme.SmallFont;

        // Dock=Top 后添加的在上方，因此先加详情、再加标题。
        _contentHost.Controls.Add(_detailLabel);
        _contentHost.Controls.Add(_titleLabel);

        Controls.Add(_contentHost);
        Controls.Add(_accentBar);

        ApplyTheme();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string TitleText
    {
        get => _titleLabel.Text;
        set
        {
            _titleLabel.Text = value;
            UpdatePreferredHeight();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string DescriptionText
    {
        get => _detailLabel.Text;
        set
        {
            _detailLabel.Text = value;
            UpdatePreferredHeight();
        }
    }

    public void ApplyTheme()
    {
        UiTheme.Tone warning = UiTheme.Colors.Warning;
        BackColor = warning.Back;
        ForeColor = warning.Fore;

        _accentBar.BackColor = warning.Fore;
        _contentHost.BackColor = warning.Back;
        _contentHost.ForeColor = warning.Fore;

        _titleLabel.BackColor = warning.Back;
        _titleLabel.ForeColor = warning.Fore;

        _detailLabel.BackColor = warning.Back;
        _detailLabel.ForeColor = warning.Fore;

        UpdatePreferredHeight();
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdatePreferredHeight();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Color borderColor = UiTheme.Blend(UiTheme.Colors.Warning.Fore, UiTheme.Colors.Line, 0.55f);
        using var pen = new Pen(borderColor);
        e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
    }

    private void UpdatePreferredHeight()
    {
        int availableWidth = Math.Max(220, ClientSize.Width - _accentBar.Width - _contentHost.Padding.Horizontal);
        _titleLabel.MaximumSize = new Size(availableWidth, 0);
        _detailLabel.MaximumSize = new Size(availableWidth, 0);

        int needed = _contentHost.Padding.Vertical
            + _titleLabel.PreferredHeight
            + _detailLabel.PreferredHeight
            + 4;
        int targetHeight = Math.Max(50, needed);
        if (Height != targetHeight)
        {
            Height = targetHeight;
        }
    }
}
