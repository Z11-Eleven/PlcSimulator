using System.Runtime.InteropServices;

namespace PlcSimulator.App.Shared;

public enum AppTheme
{
    ClassicBlue,
    LightGreen,
    DarkWatch,
}

public static class UiTheme
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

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
        Color Surface, Color Panel, Color Header, Color Line, Color Text, Color Muted,
        Color Accent, Color Selection, Color OnAccent, Tone Ready, Tone Active, Tone Warning, Tone Error);

    private static readonly Palette ClassicBlue = new(
        Rgb(0xffffff), Rgb(0xf5f8fc), Rgb(0xeaf1f9), Rgb(0xdbe5ef), Rgb(0x18273c), Rgb(0x566882),
        Rgb(0x255792), Rgb(0xe4eef9), Color.White,
        new(Rgb(0xe3f3ea), Rgb(0x24674b)), new(Rgb(0xe3edf9), Rgb(0x27598a)),
        new(Rgb(0xfff0d6), Rgb(0x855016)), new(Rgb(0xfbe8e9), Rgb(0x9f383d)));

    private static readonly Palette LightGreen = ClassicBlue with
    {
        Surface = Rgb(0xfdfefa), Panel = Rgb(0xf5f7f1), Header = Rgb(0xedf2e9), Line = Rgb(0xdbe4d9),
        Text = Rgb(0x20312a), Muted = Rgb(0x52675c), Accent = Rgb(0x285d48), Selection = Rgb(0xe4efe5),
    };

    private static readonly Palette DarkWatch = new(
        Rgb(0x111c26), Rgb(0x182631), Rgb(0x1b2c37), Rgb(0x334651), Rgb(0xedf4f7), Rgb(0xa9bcc7),
        Rgb(0x86dfcd), Rgb(0x25404b), Rgb(0x102d2b),
        new(Rgb(0x213a34), Rgb(0xa0dfb9)), new(Rgb(0x263f48), Rgb(0x91d9d0)),
        new(Rgb(0x413528), Rgb(0xffd390)), new(Rgb(0x412e33), Rgb(0xffb5ac)));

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
            ToolStripDropDown => palette.Panel,
            ToolStrip or TabControl => palette.Header,
            TextBoxBase or ComboBox or UpDownBase or ListView or DataGridView or Button => palette.Surface,
            Form or Panel or UserControl or TabPage => palette.Panel,
            _ => control.Parent?.BackColor ?? palette.Panel,
        };

        switch (control)
        {
            case Form form:
                ApplyWindowChrome(form);
                break;
            case ToolStripDropDown dropDown:
                dropDown.Renderer = _renderer;
                ApplyItems(dropDown.Items, palette.Panel);
                break;
            case ToolStrip strip:
                strip.Renderer = _renderer;
                ApplyItems(strip.Items, palette.Header);
                break;
            case TabPage page:
                page.UseVisualStyleBackColor = false;
                break;
            case DataGridView grid:
                ApplyGrid(grid);
                break;
            case TextBoxBase textBox:
                textBox.BorderStyle = BorderStyle.FixedSingle;
                break;
            case NumericUpDown upDown:
                upDown.BorderStyle = BorderStyle.FixedSingle;
                break;
            case Button button:
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderSize = 1;
                button.FlatAppearance.BorderColor = palette.Line;
                button.FlatAppearance.MouseOverBackColor = palette.Selection;
                button.FlatAppearance.MouseDownBackColor = palette.Selection;
                break;
            case ComboBox combo:
                combo.FlatStyle = FlatStyle.Flat;
                break;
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
    }

    public static void AccentButton(Button button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.BackColor = Colors.Accent;
        button.ForeColor = Colors.OnAccent;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = Colors.Accent;
        button.FlatAppearance.MouseOverBackColor = Colors.Accent;
        button.FlatAppearance.MouseDownBackColor = Colors.Accent;
    }

    public static void MutedLabel(Label label) => label.ForeColor = Colors.Muted;

    public static void Banner(Panel banner, Label label)
    {
        banner.BackColor = Colors.Warning.Back;
        label.BackColor = Colors.Warning.Back;
        label.ForeColor = Colors.Warning.Fore;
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
        grid.EnableHeadersVisualStyles = false;

        SetColors(grid.DefaultCellStyle, palette.Surface, palette.Text, palette.Selection, palette.Text);
        SetColors(grid.ColumnHeadersDefaultCellStyle, palette.Header, palette.Muted, palette.Header, palette.Muted);
        SetColors(grid.RowHeadersDefaultCellStyle, palette.Panel, palette.Muted, palette.Selection, palette.Text);

        foreach (DataGridViewColumn column in grid.Columns)
        {
            if (column is DataGridViewButtonColumn button)
            {
                button.FlatStyle = FlatStyle.Flat;
                SetColors(button.DefaultCellStyle, palette.Panel, palette.Text, palette.Selection, palette.Text);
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
                host.Control.BackColor = palette.Surface;
                host.Control.ForeColor = palette.Text;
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

    private sealed class ThemedToolStripRenderer : ToolStripProfessionalRenderer
    {
        private readonly Palette _palette;

        public ThemedToolStripRenderer(Palette palette)
            : base(new StripColors(palette))
        {
            _palette = palette;
            RoundedEdges = false;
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
