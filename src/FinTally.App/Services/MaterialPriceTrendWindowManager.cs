using System.Windows;
using FinTally.App.Helpers;
using FinTally.App.Helpers;
using FinTally.App.ViewModels;
using FinTally.App.Views;
using FinTally.Application.Services;

namespace FinTally.App.Services;

public interface IMaterialPriceTrendWindowManager
{
    void OpenOrFocusMaterial(long? materialId);
    void NotifyMainTableMaterialSelected(long materialId);
    void CloseAll();
}

/// <summary>
/// 非模态物料价格走势子窗口生命周期与跟随联动协调器：
/// 1. 存在未锁定窗口时，主表点击不同物料自动静默跟随刷新（不抢占主表焦点）；
/// 2. 已打开窗口点击「📌 锁定物料」后，从主表再次打开走势图将新建第二个非模态窗，支持多物料并排对比；
/// 3. 不绑定 WPF Owner，确保主窗口与走势窗口可自由并排贴靠与独立切换前后层级，应用退出时统一安全关闭。
/// </summary>
public sealed class MaterialPriceTrendWindowManager : IMaterialPriceTrendWindowManager
{
    private readonly MaterialPriceTrendService _trendService;
    private readonly IExportedFileOpener _fileOpener;
    private readonly List<MaterialPriceTrendWindow> _openWindows = [];

    public MaterialPriceTrendWindowManager(
        MaterialPriceTrendService trendService,
        IExportedFileOpener fileOpener)
    {
        _trendService = trendService;
        _fileOpener = fileOpener;
    }

    public void OpenOrFocusMaterial(long? materialId)
    {
        PruneClosedWindows();

        MaterialPriceTrendWindow? unpinned = _openWindows.LastOrDefault(w => !w.ViewModel.IsPinned);
        if (unpinned is not null)
        {
            if (materialId.HasValue)
            {
                TaskSafeRunner.FireAndForget(
                    unpinned.ViewModel.SwitchToMaterialAsync(materialId.Value),
                    "切换走势窗物料",
                    err => unpinned.ViewModel.StatusMessage = err);
            }

            if (unpinned.WindowState == WindowState.Minimized)
            {
                unpinned.WindowState = WindowState.Normal;
            }

            unpinned.Show();
            unpinned.Activate();
            return;
        }

        var vm = new MaterialPriceTrendViewModel(_trendService);
        var win = new MaterialPriceTrendWindow(vm, _fileOpener);
        PositionNewWindow(win);

        win.Closed += (_, _) => _openWindows.Remove(win);
        _openWindows.Add(win);
        win.Show();

        TaskSafeRunner.FireAndForget(
            vm.InitializeAsync(materialId),
            "加载物料价格走势",
            err => vm.StatusMessage = err);
    }

    public void NotifyMainTableMaterialSelected(long materialId)
    {
        PruneClosedWindows();

        // 仅通知未锁定的走势窗自动跟随切换，不激活窗口以免打断主表键盘/鼠标浏览
        MaterialPriceTrendWindow? unpinned = _openWindows.LastOrDefault(w => !w.ViewModel.IsPinned);
        if (unpinned is null)
        {
            return;
        }

        TaskSafeRunner.FireAndForget(
            unpinned.ViewModel.FollowMaterialAsync(materialId),
            "跟随主表切换物料走势",
            err => unpinned.ViewModel.StatusMessage = err);
    }

    public void CloseAll()
    {
        foreach (MaterialPriceTrendWindow win in _openWindows.ToList())
        {
            try
            {
                if (win.IsLoaded)
                {
                    win.Close();
                }
            }
            catch
            {
                // 忽略退出阶段窗口已关闭异常
            }
        }

        _openWindows.Clear();
    }

    private void PositionNewWindow(MaterialPriceTrendWindow win)
    {
        WindowBoundsHelper.ApplyWorkAreaSafeBounds(win, margin: 24);
        Rect workArea = SystemParameters.WorkArea;
        double targetW = Math.Min(win.Width, Math.Max(320, workArea.Width - 40));
        double targetH = Math.Min(win.Height, Math.Max(240, workArea.Height - 40));
        win.Width = targetW;
        win.Height = targetH;

        win.WindowStartupLocation = WindowStartupLocation.Manual;

        if (_openWindows.Count > 0)
        {
            MaterialPriceTrendWindow last = _openWindows[^1];
            double nextLeft = last.Left + 34;
            double nextTop = last.Top + 28;
            if (nextLeft + targetW > workArea.Right) nextLeft = workArea.Left + 24;
            if (nextTop + targetH > workArea.Bottom) nextTop = workArea.Top + 24;
            win.Left = nextLeft;
            win.Top = nextTop;
            return;
        }

        Window? main = System.Windows.Application.Current?.MainWindow;
        if (main is not null && main.IsLoaded && main.WindowState == WindowState.Normal)
        {
            // 若主窗体右侧有足够空间（如宽屏/双屏），默认紧邻右侧展开便于并排查看
            double rightRoom = workArea.Right - (main.Left + main.Width);
            if (rightRoom >= targetW * 0.65)
            {
                win.Left = Math.Min(main.Left + main.Width + 12, workArea.Right - targetW);
                win.Top = Math.Clamp(main.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - targetH));
                return;
            }
        }

        // 单屏常规布局：靠工作区右侧略偏下展开，与左侧主表形成自然错位
        win.Left = Math.Max(workArea.Left + 20, workArea.Right - targetW - 24);
        win.Top = Math.Max(workArea.Top + 20, workArea.Top + (workArea.Height - targetH) / 2.0);
    }

    private void PruneClosedWindows()
    {
        _openWindows.RemoveAll(w => !w.IsLoaded);
    }
}
