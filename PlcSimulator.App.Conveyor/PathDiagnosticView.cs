using System.Text;
using PlcSimulator.App.Shared;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Stations;
using PlcSimulator.Devices.Topology;
using PlcSimulator.Hosting;

namespace PlcSimulator.App.Conveyor;

/// <summary>
/// 「路径诊断」页：填起点与目标站台号，把寻路过程摊开 —— 逐跳选了哪个邻居、
/// 其它候选为什么没选、按配置要花多久、当前状态下会停在哪、走不通时断在哪一环。
/// <para>
/// 与命令行的 <c>path --detail</c> 共用同一套诊断代码（<see cref="PathDiagnostics"/>），
/// 因此两边结论必然一致。**只读**：不下发任务、不碰数据区，随时可反复查。
/// </para>
/// </summary>
public sealed class PathDiagnosticView : UserControl
{
    private const int Pad = 14;
    private const int RowHeight = 28;
    private const int Gap = 8;
    private const int InputWidth = 120;
    private const int ButtonWidth = 88;

    private readonly CardPanel _formCard = new() { Dock = DockStyle.Top, Padding = new Padding(2) };
    private readonly Panel _form = new() { Dock = DockStyle.Fill };
    private readonly Panel _outputHost = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0) };
    private readonly CardPanel _outputCard = new() { Dock = DockStyle.Fill, Padding = new Padding(1) };
    private readonly TextBox _output = new();

    private readonly Label _fromLabel = new() { Text = "起点站台", AutoSize = true };
    private readonly TextBox _from = new() { PlaceholderText = "如 9001" };
    private readonly Label _toLabel = new() { Text = "目标站台", AutoSize = true };
    private readonly TextBox _to = new() { PlaceholderText = "如 9004" };
    private readonly Button _diagnose = new() { Text = "诊断" };
    private readonly Button _locateInTopology = new() { Text = "在 2D 拓扑中定位高亮", Enabled = false };
    private readonly Button _clear = new() { Text = "清空" };

    private readonly Label _hint = new()
    {
        Text = "填站台号后回车或点「诊断」。只读分析，不会下发任务、不改动现场状态。",
        AutoSize = true,
    };

    private SimulatorHost? _host;
    private TopologyHighlightOverlay? _lastHighlight;
    private bool _layingOut;

    public PathDiagnosticView()
    {
        Dock = DockStyle.Fill;
        Padding = new Padding(10);
        Font = UiTheme.UiFont;

        _output.Multiline = true;
        _output.ReadOnly = true;
        _output.ScrollBars = ScrollBars.Both;
        _output.WordWrap = false;
        _output.Font = UiTheme.MonoFont;
        _output.Dock = DockStyle.Fill;

        _from.KeyDown += OnInputKeyDown;
        _to.KeyDown += OnInputKeyDown;
        _diagnose.Click += (_, _) => Diagnose();
        _locateInTopology.Click += (_, _) =>
        {
            if (_lastHighlight is { IsEmpty: false } overlay)
            {
                LocateInTopologyRequested?.Invoke(this, overlay);
            }
        };
        _clear.Click += (_, _) =>
        {
            _output.Clear();
            _lastHighlight = null;
            _locateInTopology.Enabled = false;
        };

        foreach (Control control in new Control[] { _fromLabel, _from, _toLabel, _to, _diagnose, _locateInTopology, _clear, _hint })
        {
            _form.Controls.Add(control);
        }

        _formCard.Controls.Add(_form);
        _outputCard.Controls.Add(_output);
        _outputHost.Controls.Add(_outputCard);

        // Dock 布局按 z 序从后往前处理：先加 Fill 的输出区，再加 Dock=Top 的输入卡片。
        Controls.Add(_outputHost);
        Controls.Add(_formCard);

        _form.Layout += (_, _) => LayoutForm();
        LayoutForm();
    }

    /// <summary>用户点击「在 2D 拓扑中定位高亮」时触发，携带路径诊断高亮模型。</summary>
    public event EventHandler<TopologyHighlightOverlay>? LocateInTopologyRequested;

    /// <summary>换配置后由主窗体重新调用；诊断本身不再依赖旧的 host。</summary>
    public void Bind(SimulatorHost host)
    {
        _host = host;
        _lastHighlight = null;
        _locateInTopology.Enabled = false;
        _output.Clear();
    }

    public void ApplyTheme()
    {
        UiTheme.Apply(this);
        UiTheme.MutedLabel(_hint);
        UiTheme.AccentButton(_diagnose);
        _output.BorderStyle = BorderStyle.None;
    }

    private void LayoutForm()
    {
        if (_layingOut)
        {
            return;
        }

        _layingOut = true;

        try
        {
            int y = Pad;
            int x = Pad;

            _fromLabel.Location = new Point(x, y + 5);
            x += _fromLabel.PreferredWidth + Gap;

            _from.SetBounds(x, y + 1, InputWidth, 26);
            x += _from.Width + Gap * 3;

            _toLabel.Location = new Point(x, y + 5);
            x += _toLabel.PreferredWidth + Gap;

            _to.SetBounds(x, y + 1, InputWidth, 26);
            x += _to.Width + Gap * 3;

            _diagnose.SetBounds(x, y, ButtonWidth, 28);
            x += _diagnose.Width + Gap;

            _locateInTopology.SetBounds(x, y, 168, 28);
            x += _locateInTopology.Width + Gap;

            _clear.SetBounds(x, y, 72, 28);

            _hint.Location = new Point(Pad, y + RowHeight + 8);

            _formCard.Height = Pad + RowHeight + _hint.PreferredHeight + Pad + 6;
        }
        finally
        {
            _layingOut = false;
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter)
        {
            return;
        }

        // 否则会响一声系统提示音。
        e.SuppressKeyPress = true;
        Diagnose();
    }

    private void Diagnose()
    {
        if (_host is null)
        {
            _output.Text = "还没有加载配置。先在工具栏「打开配置…」里选一份。"
                + Environment.NewLine;
            return;
        }

        string from = _from.Text.Trim();
        string to = _to.Text.Trim();

        if (from.Length == 0 || to.Length == 0)
        {
            _output.Text = "请先填起点与目标站台号。"
                + Environment.NewLine;
            return;
        }

        var text = new StringBuilder();

        if (!_host.IsRunning)
        {
            text.AppendLine("（服务未启动：实时状态取自初值，不代表真实运行）");
            text.AppendLine();
        }

        IReadOnlyList<StationSnapshot> snapshots = _host.Engine.Snapshots();
        TopologyHighlightOverlay? bestOverlay = null;
        int bestScore = -1;

        foreach (DeviceRuntime device in _host.Devices)
        {
            Dictionary<string, StationSnapshot> lookup =
                PathDiagnostics.BuildSnapshotLookup(device, snapshots);

            PathDiagnosticReport report = PathDiagnostics.Analyze(
                device.Config,
                device.Topology,
                from,
                to,
                lookup,
                _host.Engine.TickInterval);

            text.Append(report.ToText());

            TopologyHighlightOverlay overlay = TopologyHighlightOverlay.FromReport(report);
            if (overlay.IsEmpty)
            {
                continue;
            }

            int score = ScoreHighlightCandidate(device, from, to, report, overlay);
            if (score > bestScore)
            {
                bestScore = score;
                bestOverlay = overlay;
            }
        }

        _lastHighlight = bestOverlay;
        _locateInTopology.Enabled = bestOverlay is { IsEmpty: false };

        if (_host.Devices.Count == 0)
        {
            text.AppendLine("当前配置里没有启用的设备。");
        }

        _output.Text = text.ToString();
        _output.SelectionStart = 0;
        _output.ScrollToCaret();
    }

    private static int ScoreHighlightCandidate(
        DeviceRuntime device,
        string from,
        string to,
        PathDiagnosticReport report,
        TopologyHighlightOverlay overlay)
    {
        bool hasFrom = device.Stations.Any(s => string.Equals(s.StationNo, from, StringComparison.Ordinal));
        bool hasTo = device.Stations.Any(s => string.Equals(s.StationNo, to, StringComparison.Ordinal));
        int matchBonus = (hasFrom ? 10 : 0) + (hasTo ? 10 : 0);

        int outcomeScore = report.Outcome switch
        {
            PathDiagnosticOutcome.Found => 100,
            PathDiagnosticOutcome.SameNode => 80,
            PathDiagnosticOutcome.NoPath when overlay.BrokenEdges.Count > 0 => 60,
            PathDiagnosticOutcome.NoPath => 40,
            PathDiagnosticOutcome.FromNotInTopology or PathDiagnosticOutcome.ToNotInTopology => 20,
            _ => 0,
        };

        return outcomeScore + matchBonus;
    }
}
