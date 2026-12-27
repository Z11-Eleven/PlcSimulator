using PlcSimulator.App.Shared;
using PlcSimulator.App.Shared.Help;

namespace PlcSimulator.App.Srm;

/// <summary>
/// 堆垛机模拟器窗口：只有堆垛机自己的东西——面板与报文日志。
/// 输送机的点位监视、流程状态机、路径诊断、故障注入都不在这里，它们在
/// <c>PlcSimulator.App.Conveyor</c> 的窗口里。
/// </summary>
public sealed class SrmSimulatorForm : SimulatorWindowBase
{
    private readonly SrmStateView _stateView = new();
    private readonly SrmPointMonitorView _pointView = new();
    private readonly SrmAlarmInjectionView _alarmView = new();
    private readonly SrmSelfTestView _selfTestView = new();

    public SrmSimulatorForm(SimulatorSession session)
        : base(session)
    {
        AddTab("堆垛机面板", _stateView, HelpTopic.SrmState);
        AddTab("点位监视", _pointView, HelpTopic.SrmPoints);
        AddTab("报警注入", _alarmView, HelpTopic.SrmState);
        AddTab("模拟 WCS 自测", _selfTestView, HelpTopic.SrmState);

        if (session.Composition == DeviceComposition.Empty)
        {
            ShowBanner("这份配置里没有启用的堆垛机：检查 devices[].enabled 与 protocol 是否为 \"Socket\"、\"S7\" 或 \"Modbus\"。");
        }
    }

    protected override string WindowKind => "堆垛机模拟器";

    protected override void BindSession()
    {
        _stateView.Bind(Session.Host);
        _pointView.Bind(Session.Host);
        _alarmView.Bind(Session.Host);
        _selfTestView.Bind(Session.Host);
        SelectTab("堆垛机面板");
    }

    protected override void RefreshSession()
    {
        _stateView.UpdateMachines();
        _pointView.RefreshDirty();
        _alarmView.RefreshAlarms();
        _selfTestView.RefreshState();
    }

    protected override void ApplyTheme()
    {
        base.ApplyTheme();
        _stateView.ApplyTheme();
        _pointView.ApplyTheme();
        _alarmView.ApplyTheme();
        _selfTestView.ApplyTheme();
    }
}
