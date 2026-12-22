using System.Windows;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Serilog;

namespace FinTally.App.Helpers;

/// <summary>数据库从备份恢复或全量清空后广播，通知所有单例 ViewModel 立即丢弃旧库状态并刷新（P1-4）。</summary>
public sealed record DatabaseRestoredMessage(string BackupFileName, bool IsFullDataCleared = false);

/// <summary>询问主窗口当前是否存在任何模块正在执行后台任务，防止高危维护操作与导入/核算并发冲突。</summary>
public sealed class QueryAnyOperationBusyMessage : RequestMessage<bool>;

/// <summary>采购导入完成后一键跳转至财务核算中心并选中目标批次（P2-7）。</summary>
public sealed record NavigateToAccountingBatchMessage(long BatchId);

/// <summary>跨模块跳转消息（例如从看板一键前往「设置与备份」迁移账套目录）。</summary>
public sealed record NavigateToModuleMessage(string ModuleKey);

/// <summary>系统托盘菜单修改开机自启动等持久化配置后广播，保持设置页状态实时同步。</summary>
public sealed record TraySettingsChangedMessage;

/// <summary>物料价格规则发生导入、编辑、作废、删除或供应商合并后广播，驱动已打开的价格走势窗即时同步刷新。</summary>
public sealed record MaterialPriceRulesChangedMessage(long? MaterialId = null);

/// <summary>
/// 替代裸 fire-and-forget (`_ = Task`)，统一捕获异步异常并写入 Serilog 与界面提示（P1-10）。
/// </summary>
public static class TaskSafeRunner
{
    public static async void FireAndForget(
        Task task,
        string operationName,
        Action<string>? onErrorDisplay = null)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // 正常取消不报错
        }
        catch (Exception ex)
        {
            Log.Error(ex, "异步操作失败：{Operation}", operationName);
            onErrorDisplay?.Invoke($"{operationName}失败：{ex.Message}");
        }
    }
}

/// <summary>轻量作用域回调释放器（用于 ViewModel 批量更新筛选条件时成对抑制自动查询）。</summary>
public sealed class DeferScope(Action onDispose) : IDisposable
{
    private Action? _onDispose = onDispose;

    public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
}

/// <summary>
/// 应用发行形态与可见模块白名单策略（由编译符号 FINTALLY_TEST_LITE 统一控制）。
/// </summary>
public static class AppEditionPolicy
{
#if FINTALLY_TEST_LITE
    public static bool IsTestLite => true;
#else
    public static bool IsTestLite => false;
#endif

    private static readonly HashSet<string> AllowedModuleKeys = IsTestLite
        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dashboard",
            "purchase",
            "material"
        }
        : new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dashboard",
            "purchase",
            "material",
            "accounting",
            "reconcile",
            "settings",
            "system"
        };

    public static bool ShowDashboardQuickBackup => !IsTestLite;

    public static bool AllowTrayAutoStartToggle => !IsTestLite;

    public static bool IsModuleEnabled(string? moduleKey)
        => !string.IsNullOrWhiteSpace(moduleKey) && AllowedModuleKeys.Contains(moduleKey.Trim());
}
