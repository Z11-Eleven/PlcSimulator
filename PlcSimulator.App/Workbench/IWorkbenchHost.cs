using PlcSimulator.App.Shared;

namespace PlcSimulator.App.Workbench;

/// <summary>
/// 工作台与主窗口（<see cref="MainForm"/>）之间的最小协作契约：
/// 确保配置集合、启停/重载/卸载与独立弹窗保持单一数据源同步。
/// </summary>
internal interface IWorkbenchHost
{
    IReadOnlyList<SimulatorSession> Sessions { get; }

    bool IsBusy { get; }

    SimulatorWindowBase CreateSessionWindow(SimulatorSession session);

    /// <summary>若该会话当前以独立窗口打开，将其摘出交给工作台嵌入；否则返回 null。</summary>
    SimulatorWindowBase? DetachStandaloneWindow(SimulatorSession session);

    /// <summary>接收从工作台弹出的窗体并纳入独立窗口管理。</summary>
    void AttachPoppedOutWindow(SimulatorSession session, SimulatorWindowBase window);

    /// <summary>如果会话尚未打开独立窗口，直接新建独立窗口展示。</summary>
    void OpenStandaloneWindow(SimulatorSession session);

    Point AllocateNextWindowLocation();

    Task ToggleSessionAsync(SimulatorSession session, IWin32Window owner, Action<string> report);

    Task ReloadSessionAsync(SimulatorSession session, IWin32Window owner, Action<string> report);

    Task UnloadSessionAsync(SimulatorSession session, Action<string> report);

    Task StartAllAsync(IWin32Window owner, Action<string> report);

    Task StopAllAsync(Action<string> report);

    SimulatorSession? PromptOpenConfig(IWin32Window owner);

    void SelectTheme(AppTheme theme);

    void ActivateOverview();

    void OpenScenarioAndApiWindow();
}
