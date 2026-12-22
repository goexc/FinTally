using System.ComponentModel;
using System.Windows;
using FinTally.App.ViewModels;
using Wpf.Ui.Controls;

namespace FinTally.App;

public partial class MainWindow : FluentWindow
{
    private WindowState _lastNonMinimizedWindowState = WindowState.Normal;
    private Func<bool>? _shouldHideOnClose;
    private Action? _onHideToTrayRequested;
    private Action? _onExitAfterCloseRequested;

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        ApplyWorkAreaSafeBounds();
        DataContext = viewModel;
    }

    public void ConfigureTrayLifecycle(
        Func<bool> shouldHideOnClose,
        Action onHideToTrayRequested,
        Action onExitAfterCloseRequested)
    {
        _shouldHideOnClose = shouldHideOnClose;
        _onHideToTrayRequested = onHideToTrayRequested;
        _onExitAfterCloseRequested = onExitAfterCloseRequested;
    }

    public void ShowAndRestore()
    {
        ShowInTaskbar = true;

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = _lastNonMinimizedWindowState;
        }

        Activate();

        // 短暂切换 Topmost 以绕过 Windows 前台窗口锁，确保从托盘或二次启动可靠置顶
        bool previousTopmost = Topmost;
        Topmost = true;
        Topmost = previousTopmost;
        Focus();
    }

    public void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (WindowState == WindowState.Minimized)
        {
            // 最小化时始终保留任务栏图标，避免用户必须从任务栏托盘重新打开窗口
            if (IsVisible && !ShowInTaskbar)
            {
                ShowInTaskbar = true;
            }

            return;
        }

        _lastNonMinimizedWindowState = WindowState;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_shouldHideOnClose?.Invoke() == true)
        {
            e.Cancel = true;
            _onHideToTrayRequested?.Invoke();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _onExitAfterCloseRequested?.Invoke();
    }

    private void ApplyWorkAreaSafeBounds()
    {
        Rect workArea = SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0)
        {
            return;
        }

        // 在极小逻辑分辨率/高缩放屏幕下保护下限不超出可见工作区，同时常规屏幕严格保持 1220x720 最小尺寸
        double maxUsableWidth = Math.Max(960, workArea.Width - 16);
        double maxUsableHeight = Math.Max(600, workArea.Height - 16);

        if (MinWidth > maxUsableWidth)
        {
            MinWidth = maxUsableWidth;
        }

        if (MinHeight > maxUsableHeight)
        {
            MinHeight = maxUsableHeight;
        }

        if (Width > workArea.Width - 24)
        {
            Width = Math.Max(MinWidth, workArea.Width - 24);
        }

        if (Height > workArea.Height - 24)
        {
            Height = Math.Max(MinHeight, workArea.Height - 24);
        }
    }
}
