namespace PlcSimulator.App.Shared.Help;

public sealed class HelpCenter : Form
{
    private readonly Form _source;
    private readonly TextBox _search = new() { Dock = DockStyle.Top, PlaceholderText = "操作、术语或问题", AccessibleName = "搜索帮助" };
    private readonly Label _searchLabel = new() { Dock = DockStyle.Top, Height = 20, Text = "搜索帮助（Ctrl+F）" };
    private readonly ListBox _topics = new() { Dock = DockStyle.Fill, IntegralHeight = false, DisplayMember = nameof(HelpArticle.Title), AccessibleName = "帮助章节" };
    private readonly Label _title = new() { Dock = DockStyle.Top, Height = 32, TextAlign = ContentAlignment.MiddleLeft };
    private readonly RichTextBox _body = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        DetectUrls = false,
        ScrollBars = RichTextBoxScrollBars.Vertical,
        AccessibleName = "帮助正文",
    };
    private readonly Label _result = new() { Dock = DockStyle.Bottom, Height = 24, TextAlign = ContentAlignment.MiddleLeft };

    private HelpCenter(Form source)
    {
        _source = source;
        Text = "PLC 模拟器 · 帮助中心";
        Font = UiTheme.UiFont;
        MinimumSize = new Size(560, 380);
        Size = new Size(690, 510);
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(9) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 208));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var navigation = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0) };
        var searchArea = new Panel { Dock = DockStyle.Top, Height = 50 };
        searchArea.Controls.Add(_search);
        searchArea.Controls.Add(_searchLabel);
        navigation.Controls.Add(_topics);
        navigation.Controls.Add(_result);
        navigation.Controls.Add(searchArea);
        layout.Controls.Add(navigation, 0, 0);

        var article = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10), Margin = Padding.Empty };
        article.Controls.Add(_body);
        article.Controls.Add(_title);
        layout.Controls.Add(article, 1, 0);
        Controls.Add(layout);

        _topics.DrawMode = DrawMode.OwnerDrawFixed;
        _topics.ItemHeight = Font.Height + 8;
        _topics.DrawItem += DrawTopic;
        _topics.SelectedIndexChanged += (_, _) => DisplayArticle();
        _search.TextChanged += (_, _) => FilterTopics((_topics.SelectedItem as HelpArticle)?.Topic);
        ApplyTheme();
        _source.FormClosed += OnSourceClosed;
        UiTheme.Changed += OnThemeChanged;
    }

    public static void Open(Form owner, HelpTopic topic)
    {
        if (owner.OwnedForms.OfType<HelpCenter>().FirstOrDefault() is HelpCenter existing)
        {
            existing.ShowTopic(topic);
            existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }

        var help = new HelpCenter(owner);
        help.ShowTopic(topic);
        help.PlaceBeside(owner);
        help.Show(owner);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F))
        {
            _search.Focus();
            _search.SelectAll();
            return true;
        }

        if (keyData == Keys.Escape)
        {
            if (_search.TextLength > 0)
            {
                _search.Clear();
            }
            else
            {
                Close();
            }
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiTheme.ApplyWindowChrome(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _source.FormClosed -= OnSourceClosed;
            UiTheme.Changed -= OnThemeChanged;
        }
        base.Dispose(disposing);
    }

    private void ShowTopic(HelpTopic topic)
    {
        _search.Clear();
        FilterTopics(topic);
        ActiveControl = _topics;
    }

    private void FilterTopics(HelpTopic? preferred)
    {
        string[] terms = _search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        HelpArticle[] matches = [.. HelpTopics.Articles.Where(article => article.Matches(terms))];

        _topics.BeginUpdate();
        _topics.Items.Clear();
        _topics.Items.AddRange(matches);
        int selected = Array.FindIndex(matches, article => article.Topic == preferred);
        _topics.SelectedIndex = matches.Length == 0 ? -1 : Math.Max(0, selected);
        _topics.EndUpdate();

        _result.Text = $"共 {matches.Length} 个章节";
        if (matches.Length == 0)
        {
            DisplayArticle();
        }
    }

    private void DisplayArticle()
    {
        var article = _topics.SelectedItem as HelpArticle;
        _title.Text = article?.Title ?? "未找到匹配章节";
        string bodyText = article?.Body ?? "试试更短的关键词，或按 Esc 清除搜索。";
        RenderStyledBody(bodyText);
        _body.Select(0, 0);
        _body.ScrollToCaret();
    }

    private void RenderStyledBody(string text)
    {
        UiTheme.Palette palette = UiTheme.Colors;
        _body.SuspendLayout();
        try
        {
            _body.Clear();
            string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int start = _body.TextLength;
                _body.AppendText(line);
                if (i < lines.Length - 1)
                {
                    _body.AppendText(Environment.NewLine);
                }

                string trimmed = line.TrimStart();
                bool isStepLine = trimmed.Length >= 3
                    && char.IsAsciiDigit(trimmed[0])
                    && (trimmed[1] == '.' || (char.IsAsciiDigit(trimmed[1]) && trimmed[2] == '.'));
                bool isSubHeading = trimmed.EndsWith('：') && trimmed.Length <= 24;

                _body.Select(start, line.Length);
                if (isSubHeading)
                {
                    _body.SelectionFont = UiTheme.UiFontBold;
                    _body.SelectionColor = palette.Accent;
                }
                else if (isStepLine)
                {
                    int dotIdx = line.IndexOf('.');
                    if (dotIdx > 0 && dotIdx <= 3)
                    {
                        _body.Select(start, dotIdx + 1);
                        _body.SelectionFont = UiTheme.UiFontBold;
                        _body.SelectionColor = palette.Accent;
                        _body.Select(start + dotIdx + 1, Math.Max(0, line.Length - dotIdx - 1));
                        _body.SelectionFont = UiTheme.UiFont;
                        _body.SelectionColor = palette.Text;
                    }
                    else
                    {
                        _body.SelectionFont = UiTheme.UiFont;
                        _body.SelectionColor = palette.Text;
                    }
                }
                else
                {
                    _body.SelectionFont = UiTheme.UiFont;
                    _body.SelectionColor = string.IsNullOrWhiteSpace(trimmed) ? palette.Muted : palette.Text;
                }
            }
        }
        finally
        {
            _body.ResumeLayout();
        }
    }

    private void DrawTopic(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _topics.Items.Count || _topics.Items[e.Index] is not HelpArticle article)
        {
            return;
        }

        bool selected = (e.State & DrawItemState.Selected) != 0;
        UiTheme.Palette palette = UiTheme.Colors;
        using var background = new SolidBrush(selected ? palette.Selection : palette.Surface);
        e.Graphics.FillRectangle(background, e.Bounds);

        if (selected)
        {
            using var barBrush = new SolidBrush(palette.Accent);
            e.Graphics.FillRectangle(barBrush, e.Bounds.X, e.Bounds.Y + 2, 3, Math.Max(4, e.Bounds.Height - 4));
        }

        Rectangle textBounds = new(e.Bounds.X + 10, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 14), e.Bounds.Height);
        TextRenderer.DrawText(
            e.Graphics,
            article.Title,
            selected ? UiTheme.UiFontBold : _topics.Font,
            textBounds,
            selected ? palette.Accent : palette.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    private void OnSourceClosed(object? sender, FormClosedEventArgs e) => Close();

    private void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.SectionTitle(_title);
        UiTheme.MutedLabel(_searchLabel);
        UiTheme.MutedLabel(_result);
        _body.BorderStyle = BorderStyle.None;
        if (_topics.SelectedItem is HelpArticle)
        {
            DisplayArticle();
        }
    }

    private void PlaceBeside(Form owner)
    {
        Rectangle screen = Screen.FromControl(owner).WorkingArea;
        int x = owner.Right + 8;
        if (x + Width > screen.Right)
        {
            x = owner.Left - Width - 8;
            if (x < screen.Left)
            {
                x = screen.Right - Width;
            }
        }

        Location = new Point(Math.Max(screen.Left, x),
            Math.Clamp(owner.Top, screen.Top, Math.Max(screen.Top, screen.Bottom - Height)));
    }
}
