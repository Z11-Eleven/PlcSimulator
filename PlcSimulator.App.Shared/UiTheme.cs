using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PlcSimulator.App.Shared;

public enum AppTheme
{
    ClassicBlue,
    LightGreen,
    DarkWatch,
}

/// <summary>
/// 带细线边框的轻量卡片容器，跟随 <see cref="UiTheme"/> 自动切换底色与边框色。
/// </summary>
public sealed class CardPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseSurfaceBackground { get; set; } = true;

    public CardPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(UiTheme.Colors.Line);
        e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
    }
}

public static class UiTheme
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

    public static Font UiFont { get; } = new("Microsoft YaHei UI", 9f, FontStyle.Regular);
    public static Font UiFontBold { get; } = new("Microsoft YaHei UI", 9f, FontStyle.Bold);
    public static Font SectionFont { get; } = new("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
    public static Font SmallFont { get; } = new("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
    public static Font MonoFont { get; } = new("Consolas", 9f, FontStyle.Regular);

    /// <summary>按当前控件 DPI（基准 96 DPI）缩放像素值。</summary>
    public static int Scale(int px, Control? control = null)
    {
        float dpi = control is { IsDisposed: false, DeviceDpi: > 0 } ? control.DeviceDpi : 96f;
        return (int)Math.Round(px * (dpi / 96f));
    }

    public readonly record struct Tone(Color Back, Color Fore)
    {
        public void Apply(DataGridViewCellStyle style)
        {
            style.BackColor = Back;
            style.ForeColor = Fore;
            style.SelectionBackColor = Back;
            style.SelectionForeColor = Fore;
        }
    }

    public sealed record Palette(
        Color Surface,
        Color Panel,
        Color Header,
        Color Line,
        Color BorderStrong,
        Color Text,
        Color Muted,
        Color Accent,
        Color Selection,
        Color OnAccent,
        Color DisabledBack,
        Color DisabledFore,
        Color ScrollTrack,
        Color ScrollThumb,
        Tone Ready,
        Tone Active,
        Tone Warning,
        Tone Error);

    private static readonly Palette ClassicBlue = new(
        Surface: Rgb(0xFFFFFF),
        Panel: Rgb(0xF2F6FB),
        Header: Rgb(0xE6EEF7),
        Line: Rgb(0xCEDAEA),
        BorderStrong: Rgb(0xB6C6DA),
        Text: Rgb(0x16253A),
        Muted: Rgb(0x52647D),
        Accent: Rgb(0x1F5696),
        Selection: Rgb(0xDDE9F8),
        OnAccent: Rgb(0xFFFFFF),
        DisabledBack: Rgb(0xE6ECF3),
        DisabledFore: Rgb(0x68788E),
        ScrollTrack: Rgb(0xEDF2F7),
        ScrollThumb: Rgb(0xB8C5D4),
        Ready: new(Rgb(0xE3F3EA), Rgb(0x206346)),
        Active: new(Rgb(0xE3EDF9), Rgb(0x225488)),
        Warning: new(Rgb(0xFFF0D6), Rgb(0x8A5114)),
        Error: new(Rgb(0xFBE8E9), Rgb(0xA33238)));

    private static readonly Palette LightGreen = ClassicBlue with
    {
        Surface = Rgb(0xFCFDF9),
        Panel = Rgb(0xF1F5EE),
        Header = Rgb(0xE6EDE1),
        Line = Rgb(0xCDD9CA),
        BorderStrong = Rgb(0xB4C5B0),
        Text = Rgb(0x1C2E26),
        Muted = Rgb(0x4E6257),
        Accent = Rgb(0x1E5A43),
        OnAccent = Rgb(0xFFFFFF),
        Selection = Rgb(0xDCEAE0),
        DisabledBack = Rgb(0xE6ECE4),
        DisabledFore = Rgb(0x64766B),
        ScrollTrack = Rgb(0xEDF2EA),
        ScrollThumb = Rgb(0xB6C4B2),
    };

    private static readonly Palette DarkWatch = new(
        Surface: Rgb(0x0F1922),
        Panel: Rgb(0x16232D),
        Header: Rgb(0x1B2A36),
        Line: Rgb(0x2C404E),
        BorderStrong: Rgb(0x3E5869),
        Text: Rgb(0xEAF2F6),
        Muted: Rgb(0x94ACBA),
        Accent: Rgb(0x5ED4BE),
        Selection: Rgb(0x213D49),
        OnAccent: Rgb(0x0A221F),
        DisabledBack: Rgb(0x1B2A35),
        DisabledFore: Rgb(0x6A8291),
        ScrollTrack: Rgb(0x16232D),
        ScrollThumb: Rgb(0x466070),
        Ready: new(Rgb(0x1D3932), Rgb(0x9CE0B7)),
        Active: new(Rgb(0x213D48), Rgb(0x8ED8D2)),
        Warning: new(Rgb(0x3F3324), Rgb(0xFFD28B)),
        Error: new(Rgb(0x422A30), Rgb(0xFFB2A8)));

    private enum ButtonRole
    {
        Accent,
        Danger,
    }

    private sealed class ButtonRoleState(ButtonRole role)
    {
        public ButtonRole Role { get; set; } = role;
    }

    private sealed class NativeThemeHookState;

    private sealed class ComboBoxThemeState
    {
        public DrawMode OriginalDrawMode { get; init; }
        public bool Hooked { get; set; }
        public ComboBoxBorderPainter? Painter { get; set; }
    }

    private static readonly ConditionalWeakTable<Button, ButtonRoleState> ButtonRoles = new();
    private static readonly ConditionalWeakTable<Control, NativeThemeHookState> NativeThemeHooks = new();
    private static readonly ConditionalWeakTable<ComboBox, ComboBoxThemeState> ComboStates = new();

    public static AppTheme Current { get; private set; } = AppTheme.ClassicBlue;

    public static bool IsDark => Current == AppTheme.DarkWatch;

    public static Palette Colors { get; private set; } = ClassicBlue;

    public static event EventHandler? Changed;

    private static ToolStripRenderer _renderer = CreateRenderer(ClassicBlue);

    public static string DisplayName(AppTheme theme) => theme switch
    {
        AppTheme.LightGreen => "浅色绿",
        AppTheme.DarkWatch => "深色值守",
        _ => "经典蓝",
    };

    public static AppTheme ParseOrDefault(string? value)
        => Enum.TryParse(value, ignoreCase: true, out AppTheme parsed) && Enum.IsDefined(parsed)
            ? parsed
            : AppTheme.ClassicBlue;

    public static void Select(AppTheme theme)
    {
        if (!Enum.IsDefined(theme))
        {
            theme = AppTheme.ClassicBlue;
        }

        Current = theme;
        Colors = theme switch
        {
            AppTheme.LightGreen => LightGreen,
            AppTheme.DarkWatch => DarkWatch,
            _ => ClassicBlue,
        };
        _renderer = CreateRenderer(Colors);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Apply(Control control)
    {
        Palette palette = Colors;
        control.ForeColor = palette.Text;
        control.BackColor = control switch
        {
            CardPanel card => card.UseSurfaceBackground ? palette.Surface : palette.Panel,
            SplitContainer => palette.Line,
            ToolStripDropDown => palette.Panel,
            ToolStrip or TabControl => palette.Header,
            TextBoxBase or ComboBox or UpDownBase or ListView or ListBox or DataGridView or Button => palette.Surface,
            Form or Panel or UserControl or TabPage => palette.Panel,
            _ => control.Parent?.BackColor ?? palette.Panel,
        };

        switch (control)
        {
            case Form form:
                ApplyWindowChrome(form);
                break;
            case SplitContainer split:
                split.SplitterWidth = 5;
                split.Panel1.BackColor = palette.Panel;
                split.Panel2.BackColor = palette.Panel;
                break;
            case ToolStripDropDown dropDown:
                dropDown.Renderer = _renderer;
                ApplyItems(dropDown.Items, palette.Panel);
                break;
            case StatusStrip statusStrip:
                statusStrip.Renderer = _renderer;
                statusStrip.Padding = new Padding(8, 3, 8, 3);
                ApplyItems(statusStrip.Items, palette.Header);
                break;
            case ToolStrip strip:
                strip.Renderer = _renderer;
                strip.Padding = new Padding(6, 4, 6, 4);
                ApplyItems(strip.Items, palette.Header);
                break;
            case TabPage page:
                page.UseVisualStyleBackColor = false;
                break;
            case DataGridView grid:
                ApplyGrid(grid);
                EnsureNativeTheme(grid);
                break;
            case ListView listView:
                EnsureNativeTheme(listView);
                break;
            case TreeView treeView:
                EnsureNativeTheme(treeView);
                break;
            case ListBox listBox:
                listBox.BorderStyle = BorderStyle.FixedSingle;
                EnsureNativeTheme(listBox);
                break;
            case TextBoxBase textBox:
                textBox.BorderStyle = BorderStyle.FixedSingle;
                EnsureNativeTheme(textBox);
                break;
            case NumericUpDown upDown:
                upDown.BorderStyle = BorderStyle.FixedSingle;
                break;
            case ScrollableControl scrollable:
                EnsureNativeTheme(scrollable);
                break;
            case Button button:
                if (ButtonRoles.TryGetValue(button, out ButtonRoleState? roleState))
                {
                    ApplyButtonRoleVisual(button, roleState.Role);
                }
                else
                {
                    button.FlatStyle = FlatStyle.Flat;
                    button.Cursor = Cursors.Hand;
                    button.FlatAppearance.BorderSize = 1;
                    button.FlatAppearance.BorderColor = palette.Line;
                    button.FlatAppearance.MouseOverBackColor = palette.Selection;
                    button.FlatAppearance.MouseDownBackColor = palette.Selection;
                    if (!button.Enabled)
                    {
                        button.BackColor = palette.DisabledBack;
                        button.ForeColor = palette.DisabledFore;
                    }
                }
                break;
            case ComboBox combo:
                ApplyComboBoxTheme(combo);
                break;
        }

        if (control is ScrollBar scrollBar)
        {
            EnsureNativeTheme(scrollBar);
        }

        if (control.ContextMenuStrip is ContextMenuStrip contextMenu)
        {
            Apply(contextMenu);
        }

        foreach (Control child in control.Controls)
        {
            Apply(child);
        }

        control.Invalidate();
    }

    public static void ApplyWindowChrome(Form form)
    {
        if (!form.IsHandleCreated || form.IsDisposed)
        {
            return;
        }

        int useDark = IsDark ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 非 Windows 10/11 环境忽略深色标题栏设置。
        }

        ApplyNativeTheme(form);
    }

    public static void AccentButton(Button button)
        => AttachButtonRole(button, ButtonRole.Accent);

    public static void DangerButton(Button button)
        => AttachButtonRole(button, ButtonRole.Danger);

    private static void AttachButtonRole(Button button, ButtonRole role)
    {
        ArgumentNullException.ThrowIfNull(button);

        if (ButtonRoles.TryGetValue(button, out ButtonRoleState? existing))
        {
            existing.Role = role;
        }
        else
        {
            var state = new ButtonRoleState(role);
            ButtonRoles.Add(button, state);
            button.EnabledChanged += OnRoleButtonEnabledChanged;
            button.Paint += OnRoleButtonPaint;
        }

        ApplyButtonRoleVisual(button, role);
    }

    private static void OnRoleButtonEnabledChanged(object? sender, EventArgs e)
    {
        if (sender is Button button && !button.IsDisposed && ButtonRoles.TryGetValue(button, out ButtonRoleState? state))
        {
            ApplyButtonRoleVisual(button, state.Role);
            button.Invalidate();
        }
    }

    private static void OnRoleButtonPaint(object? sender, PaintEventArgs e)
    {
        if (sender is not Button button || button.Enabled || button.IsDisposed)
        {
            return;
        }

        // WinForms FlatStyle.Flat 在禁用态会忽略 ForeColor 绘制暗灰/黑字，此处用 Token 显式重绘保证可读。
        Palette palette = Colors;
        Rectangle rect = button.ClientRectangle;
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        using var backBrush = new SolidBrush(palette.DisabledBack);
        using var borderPen = new Pen(palette.Line);
        e.Graphics.FillRectangle(backBrush, rect);
        e.Graphics.DrawRectangle(borderPen, 0, 0, Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1));

        TextRenderer.DrawText(
            e.Graphics,
            button.Text,
            button.Font,
            rect,
            palette.DisabledFore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static void ApplyButtonRoleVisual(Button button, ButtonRole role)
    {
        Palette palette = Colors;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 1;

        if (!button.Enabled)
        {
            button.Cursor = Cursors.Default;
            button.BackColor = palette.DisabledBack;
            button.ForeColor = palette.DisabledFore;
            button.FlatAppearance.BorderColor = palette.Line;
            button.FlatAppearance.MouseOverBackColor = palette.DisabledBack;
            button.FlatAppearance.MouseDownBackColor = palette.DisabledBack;
            return;
        }

        button.Cursor = Cursors.Hand;
        if (role == ButtonRole.Accent)
        {
            button.BackColor = palette.Accent;
            button.ForeColor = palette.OnAccent;
            button.FlatAppearance.BorderColor = palette.Accent;
            button.FlatAppearance.MouseOverBackColor = Blend(palette.Accent, palette.OnAccent, 0.12f);
            button.FlatAppearance.MouseDownBackColor = Blend(palette.Accent, palette.Surface, 0.18f);
        }
        else
        {
            button.BackColor = palette.Error.Back;
            button.ForeColor = palette.Error.Fore;
            button.FlatAppearance.BorderColor = Blend(palette.Error.Fore, palette.Line, 0.55f);
            button.FlatAppearance.MouseOverBackColor = Blend(palette.Error.Back, palette.Error.Fore, 0.12f);
            button.FlatAppearance.MouseDownBackColor = Blend(palette.Error.Back, palette.Error.Fore, 0.2f);
        }
    }

    private static void EnsureNativeTheme(Control control)
    {
        if (!NativeThemeHooks.TryGetValue(control, out _))
        {
            NativeThemeHooks.Add(control, new NativeThemeHookState());
            control.HandleCreated += OnControlHandleCreatedForTheme;
        }

        if (control.IsHandleCreated && !control.IsDisposed)
        {
            ApplyNativeTheme(control);
        }
    }

    private static void OnControlHandleCreatedForTheme(object? sender, EventArgs e)
    {
        if (sender is Control control && !control.IsDisposed)
        {
            ApplyNativeTheme(control);
        }
    }

    private static void ApplyNativeTheme(Control control)
    {
        if (!control.IsHandleCreated || control.IsDisposed)
        {
            return;
        }

        try
        {
            _ = SetWindowTheme(control.Handle, IsDark ? "DarkMode_Explorer" : null, null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ObjectDisposedException)
        {
            // 非 Windows 或控件销毁中时安全忽略。
        }
    }

    private static void ApplyComboBoxTheme(ComboBox combo)
    {
        Palette palette = Colors;
        combo.FlatStyle = FlatStyle.Flat;
        combo.BackColor = palette.Surface;
        combo.ForeColor = combo.Enabled ? palette.Text : palette.DisabledFore;

        if (combo.DropDownStyle != ComboBoxStyle.DropDownList)
        {
            return;
        }

        ComboBoxThemeState state = ComboStates.GetValue(combo, static c => new ComboBoxThemeState
        {
            OriginalDrawMode = c.DrawMode,
        });

        if (!state.Hooked && state.OriginalDrawMode == DrawMode.Normal)
        {
            state.Hooked = true;
            combo.DrawItem += OnThemedComboDrawItem;
            combo.HandleCreated += OnThemedComboHandleChanged;
            combo.HandleDestroyed += OnThemedComboHandleDestroyed;
            combo.EnabledChanged += OnThemedComboEnabledChanged;
        }

        if (state.OriginalDrawMode == DrawMode.Normal)
        {
            combo.DrawMode = IsDark ? DrawMode.OwnerDrawFixed : DrawMode.Normal;
        }

        AttachOrUpdateComboPainter(combo, state);
    }

    private static void OnThemedComboHandleChanged(object? sender, EventArgs e)
    {
        if (sender is ComboBox combo && !combo.IsDisposed && ComboStates.TryGetValue(combo, out ComboBoxThemeState? state))
        {
            AttachOrUpdateComboPainter(combo, state);
        }
    }

    private static void OnThemedComboHandleDestroyed(object? sender, EventArgs e)
    {
        if (sender is ComboBox combo && ComboStates.TryGetValue(combo, out ComboBoxThemeState? state))
        {
            state.Painter?.Detach();
            state.Painter = null;
        }
    }

    private static void OnThemedComboEnabledChanged(object? sender, EventArgs e)
    {
        if (sender is ComboBox combo && !combo.IsDisposed)
        {
            combo.ForeColor = combo.Enabled ? Colors.Text : Colors.DisabledFore;
            combo.Invalidate();
        }
    }

    private static void AttachOrUpdateComboPainter(ComboBox combo, ComboBoxThemeState state)
    {
        if (!combo.IsHandleCreated || combo.IsDisposed)
        {
            return;
        }

        if (IsDark)
        {
            if (state.Painter is null)
            {
                state.Painter = new ComboBoxBorderPainter(combo);
            }
            ApplyNativeTheme(combo);
        }
        else
        {
            state.Painter?.Detach();
            state.Painter = null;
            ApplyNativeTheme(combo);
        }
    }

    private static void OnThemedComboDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (sender is not ComboBox combo || combo.IsDisposed)
        {
            return;
        }

        Palette palette = Colors;
        bool isDisabled = !combo.Enabled;
        bool isSelected = (e.State & DrawItemState.Selected) != 0 && !isDisabled;

        Color back = isDisabled
            ? palette.DisabledBack
            : isSelected
                ? palette.Selection
                : palette.Surface;
        Color fore = isDisabled ? palette.DisabledFore : palette.Text;

        using var backBrush = new SolidBrush(back);
        e.Graphics.FillRectangle(backBrush, e.Bounds);

        if (e.Index >= 0 && e.Index < combo.Items.Count)
        {
            string text = combo.GetItemText(combo.Items[e.Index]) ?? string.Empty;
            Rectangle textBounds = new(e.Bounds.X + 4, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 8), e.Bounds.Height);
            TextRenderer.DrawText(
                e.Graphics,
                text,
                combo.Font,
                textBounds,
                fore,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private sealed class ComboBoxBorderPainter : NativeWindow
    {
        private const int WmPaint = 0x000F;
        private readonly ComboBox _combo;

        public ComboBoxBorderPainter(ComboBox combo)
        {
            _combo = combo;
            AssignHandle(combo.Handle);
        }

        public void Detach()
        {
            if (Handle != 0)
            {
                ReleaseHandle();
            }
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);

            if (m.Msg != WmPaint || !IsDark || _combo.IsDisposed || !_combo.IsHandleCreated)
            {
                return;
            }

            try
            {
                Palette palette = Colors;
                int w = _combo.Width;
                int h = _combo.Height;
                if (w <= 4 || h <= 4)
                {
                    return;
                }

                using Graphics g = Graphics.FromHwnd(_combo.Handle);
                int btnWidth = Math.Min(SystemInformation.VerticalScrollBarWidth, Math.Max(16, w / 4));
                var btnRect = new Rectangle(w - btnWidth - 1, 1, btnWidth, h - 2);
                Color btnBack = _combo.Enabled ? palette.Header : palette.DisabledBack;
                Color arrowColor = _combo.Enabled ? palette.Text : palette.DisabledFore;

                using (var btnBrush = new SolidBrush(btnBack))
                {
                    g.FillRectangle(btnBrush, btnRect);
                }

                int cx = btnRect.X + btnRect.Width / 2;
                int cy = btnRect.Y + btnRect.Height / 2;
                Point[] triangle =
                [
                    new(cx - 4, cy - 2),
                    new(cx + 4, cy - 2),
                    new(cx, cy + 3),
                ];
                SmoothingMode prev = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var arrowBrush = new SolidBrush(arrowColor))
                {
                    g.FillPolygon(arrowBrush, triangle);
                }
                g.SmoothingMode = prev;

                Color borderColor = !_combo.Enabled
                    ? palette.Line
                    : (_combo.Focused ? palette.Accent : palette.BorderStrong);
                using var borderPen = new Pen(borderColor);
                g.DrawRectangle(borderPen, 0, 0, w - 1, h - 1);
            }
            catch
            {
                // 控件句柄状态瞬变时忽略重绘覆盖。
            }
        }
    }

    public static void MutedLabel(Label label) => label.ForeColor = Colors.Muted;

    public static void SectionTitle(Label label)
    {
        label.Font = SectionFont;
        label.ForeColor = Colors.Accent;
    }

    public static void Banner(Control banner, Label? label = null)
    {
        banner.BackColor = Colors.Warning.Back;
        banner.ForeColor = Colors.Warning.Fore;
        if (label is not null)
        {
            label.BackColor = Colors.Warning.Back;
            label.ForeColor = Colors.Warning.Fore;
        }
    }

    /// <summary>
    /// 安全设置 <see cref="SplitContainer"/> 的最小面板尺寸与分隔位置，
    /// 彻底规避控件默认 150×100 尺寸或缩小时抛出 <see cref="InvalidOperationException"/>。
    /// 返回 true 表示容器已满足期望尺寸并完成初始化。
    /// </summary>
    public static bool ApplySafeSplit(
        SplitContainer split,
        int desiredPanel1Min,
        int desiredPanel2Min,
        double ratio,
        bool applyRatio)
    {
        ArgumentNullException.ThrowIfNull(split);

        int total = split.Orientation == Orientation.Horizontal ? split.Height : split.Width;
        int splitter = Math.Max(1, split.SplitterWidth);
        int available = total - splitter;

        if (available <= 4)
        {
            return false;
        }

        int min1 = Math.Max(0, desiredPanel1Min);
        int min2 = Math.Max(0, desiredPanel2Min);
        bool fitsDesired = available >= min1 + min2;

        if (!fitsDesired)
        {
            min1 = Math.Max(0, Math.Min(min1, available / 3));
            min2 = Math.Max(0, Math.Min(min2, available / 3));
        }

        split.Panel1MinSize = 0;
        split.Panel2MinSize = 0;

        int maxDistance = Math.Max(min1, available - min2);
        int target = applyRatio
            ? (int)Math.Round(total * Math.Clamp(ratio, 0.1, 0.9))
            : split.SplitterDistance;
        target = Math.Clamp(target, min1, maxDistance);

        if (target >= 0 && target <= available)
        {
            split.SplitterDistance = target;
        }

        split.Panel1MinSize = min1;
        split.Panel2MinSize = min2;
        return fitsDesired;
    }

    public static Color Blend(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        int r = (int)Math.Round(from.R + (to.R - from.R) * amount);
        int g = (int)Math.Round(from.G + (to.G - from.G) * amount);
        int b = (int)Math.Round(from.B + (to.B - from.B) * amount);
        return Color.FromArgb(255, r, g, b);
    }

    public static void DrawPillBadge(
        Graphics graphics,
        Rectangle cellBounds,
        string text,
        Font font,
        Color backColor,
        Color foreColor,
        HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        if (string.IsNullOrEmpty(text) || cellBounds.Width <= 8 || cellBounds.Height <= 8)
        {
            return;
        }

        Size textSize = TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
        int pillWidth = Math.Min(cellBounds.Width - 10, textSize.Width + 16);
        int pillHeight = Math.Min(cellBounds.Height - 6, Math.Max(20, textSize.Height + 6));
        int x = alignment switch
        {
            HorizontalAlignment.Center => cellBounds.X + (cellBounds.Width - pillWidth) / 2,
            HorizontalAlignment.Right => cellBounds.Right - pillWidth - 6,
            _ => cellBounds.X + 6,
        };
        int y = cellBounds.Y + (cellBounds.Height - pillHeight) / 2;
        Rectangle pillRect = new(x, y, Math.Max(12, pillWidth), Math.Max(14, pillHeight));

        SmoothingMode prevSmoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (GraphicsPath path = CreateRoundedRect(pillRect, pillRect.Height / 2))
        using (var brush = new SolidBrush(backColor))
        {
            graphics.FillPath(brush, path);
        }
        graphics.SmoothingMode = prevSmoothing;

        TextRenderer.DrawText(
            graphics,
            text,
            font,
            pillRect,
            foreColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    public static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int diameter = Math.Min(Math.Max(2, radius * 2), Math.Min(bounds.Width, bounds.Height));
        Rectangle arc = new(bounds.Location, new Size(diameter, diameter));

        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void ApplyGrid(DataGridView grid)
    {
        Palette palette = Colors;
        grid.BackgroundColor = palette.Surface;
        grid.GridColor = palette.Line;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.RowHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.RowHeadersVisible = false;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersHeight = Scale(32, grid);
        grid.RowTemplate.Height = 30;

        SetColors(grid.DefaultCellStyle, palette.Surface, palette.Text, palette.Selection, palette.Text);
        grid.DefaultCellStyle.Padding = new Padding(6, 2, 6, 2);

        SetColors(grid.ColumnHeadersDefaultCellStyle, palette.Header, palette.Muted, palette.Header, palette.Muted);
        grid.ColumnHeadersDefaultCellStyle.Font = UiFontBold;
        grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 6, 0);

        SetColors(grid.RowHeadersDefaultCellStyle, palette.Panel, palette.Muted, palette.Selection, palette.Text);

        foreach (DataGridViewColumn column in grid.Columns)
        {
            if (column is DataGridViewButtonColumn button)
            {
                button.FlatStyle = FlatStyle.Flat;
                SetColors(button.DefaultCellStyle, palette.Panel, palette.Text, palette.Selection, palette.Text);
            }
            else if (column is DataGridViewComboBoxColumn combo)
            {
                combo.FlatStyle = FlatStyle.Flat;
                combo.DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton;
                SetColors(combo.DefaultCellStyle, palette.Surface, palette.Text, palette.Selection, palette.Text);
            }
        }

        if (!grid.VirtualMode)
        {
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.Height < 30)
                {
                    row.Height = 30;
                }
            }
        }

        static void SetColors(
            DataGridViewCellStyle style,
            Color back,
            Color fore,
            Color selectionBack,
            Color selectionFore)
        {
            style.BackColor = back;
            style.ForeColor = fore;
            style.SelectionBackColor = selectionBack;
            style.SelectionForeColor = selectionFore;
        }
    }

    private static void ApplyItems(ToolStripItemCollection items, Color itemBack)
    {
        Palette palette = Colors;
        foreach (ToolStripItem item in items)
        {
            item.ForeColor = palette.Text;
            item.BackColor = itemBack;

            if (item is ToolStripButton or ToolStripDropDownButton)
            {
                item.Padding = new Padding(6, 3, 6, 3);
            }

            if (item is ToolStripTextBox textBox)
            {
                textBox.BorderStyle = BorderStyle.FixedSingle;
                textBox.BackColor = palette.Surface;
                textBox.ForeColor = palette.Text;
                textBox.TextBox.BackColor = palette.Surface;
                textBox.TextBox.ForeColor = palette.Text;
            }
            else if (item is ToolStripControlHost host)
            {
                if (host.Control is ComboBox hostCombo)
                {
                    ApplyComboBoxTheme(hostCombo);
                }
                else
                {
                    host.Control.BackColor = palette.Surface;
                    host.Control.ForeColor = palette.Text;
                }
            }

            if (item is ToolStripDropDownItem dropDown && dropDown.HasDropDownItems)
            {
                Apply(dropDown.DropDown);
            }
        }
    }

    private static ToolStripRenderer CreateRenderer(Palette palette)
        => new ThemedToolStripRenderer(palette);

    private static Color Rgb(int rgb) => Color.FromArgb(rgb | unchecked((int)0xff000000));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint hwnd, string? pszSubAppName, string? pszSubIdList);

    private sealed class ThemedToolStripRenderer : ToolStripProfessionalRenderer
    {
        private readonly Palette _palette;

        public ThemedToolStripRenderer(Palette palette)
            : base(new StripColors(palette))
        {
            _palette = palette;
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(_palette.Line);
            if (e.ToolStrip is StatusStrip)
            {
                e.Graphics.DrawLine(pen, 0, 0, e.ToolStrip.Width, 0);
            }
            else if (e.ToolStrip is ToolStripDropDown)
            {
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
            else
            {
                e.Graphics.DrawLine(pen, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? e.Item.ForeColor : _palette.Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle rect = e.ImageRectangle;
            using var back = new SolidBrush(_palette.Selection);
            using var border = new Pen(_palette.Accent);
            e.Graphics.FillRectangle(back, rect);
            e.Graphics.DrawRectangle(border, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);

            using var checkPen = new Pen(_palette.Accent, 1.8f);
            e.Graphics.DrawLines(checkPen,
            [
                new Point(rect.Left + 3, rect.Top + rect.Height / 2),
                new Point(rect.Left + rect.Width / 2 - 1, rect.Bottom - 4),
                new Point(rect.Right - 3, rect.Top + 4),
            ]);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item is { Enabled: false } ? _palette.Muted : _palette.Text;
            base.OnRenderArrow(e);
        }
    }

    private sealed class StripColors(Palette palette) : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => palette.Header;
        public override Color ToolStripGradientMiddle => palette.Header;
        public override Color ToolStripGradientEnd => palette.Header;
        public override Color ToolStripBorder => palette.Line;
        public override Color StatusStripGradientBegin => palette.Header;
        public override Color StatusStripGradientEnd => palette.Header;
        public override Color ToolStripDropDownBackground => palette.Panel;
        public override Color ImageMarginGradientBegin => palette.Panel;
        public override Color ImageMarginGradientMiddle => palette.Panel;
        public override Color ImageMarginGradientEnd => palette.Panel;
        public override Color MenuBorder => palette.Line;
        public override Color MenuItemBorder => palette.Line;
        public override Color MenuItemSelected => palette.Selection;
        public override Color MenuItemSelectedGradientBegin => palette.Selection;
        public override Color MenuItemSelectedGradientEnd => palette.Selection;
        public override Color MenuItemPressedGradientBegin => palette.Selection;
        public override Color MenuItemPressedGradientMiddle => palette.Selection;
        public override Color MenuItemPressedGradientEnd => palette.Selection;
        public override Color ButtonSelectedHighlight => palette.Selection;
        public override Color ButtonSelectedBorder => palette.Line;
        public override Color ButtonSelectedGradientBegin => palette.Selection;
        public override Color ButtonSelectedGradientMiddle => palette.Selection;
        public override Color ButtonSelectedGradientEnd => palette.Selection;
        public override Color ButtonPressedHighlight => palette.Selection;
        public override Color ButtonPressedGradientBegin => palette.Selection;
        public override Color ButtonPressedGradientMiddle => palette.Selection;
        public override Color ButtonPressedGradientEnd => palette.Selection;
        public override Color ButtonCheckedGradientBegin => palette.Selection;
        public override Color ButtonCheckedGradientMiddle => palette.Selection;
        public override Color ButtonCheckedGradientEnd => palette.Selection;
        public override Color CheckBackground => palette.Selection;
        public override Color CheckSelectedBackground => palette.Selection;
        public override Color SeparatorDark => palette.Line;
        public override Color SeparatorLight => palette.Header;
    }
}
